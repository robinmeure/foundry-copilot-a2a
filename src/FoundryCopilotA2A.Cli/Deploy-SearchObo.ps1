#requires -Version 7.4
<#
.SYNOPSIS
Preflight, create or reuse an environment Search connector and switch a PAC agent.
.DESCRIPTION
Requires Azure CLI and Power Platform CLI signed in as the same operator.
Default is read-only. An administrator supplies the two consented applications
and prepares APIM. No app registrations, grants or gateway policies are modified.
.PARAMETER Config
Path to local JSON. Export paths are relative to this file.
.PARAMETER Apply
Allow changes. Without connectorName, create only and report the callback.
With connectorName, verify the callback, share and switch the Search action.
.PARAMETER Publish
With Apply and connectorName, also publish the entire agent after draft verification.
.PARAMETER GatewayReady
Confirm the gateway accepts this exact audience/client pair and preserves user ACLs.
.EXAMPLE
.\Deploy-SearchObo.ps1 -Config .\config.json
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact='High')]
param(
    [Parameter(Mandatory)][string]$Config,
    [switch]$Apply,
    [switch]$Publish,
    [switch]$GatewayReady
)

$ErrorActionPreference = 'Stop'
$InformationPreference = 'Continue'
$tokens = @{}
$graph = 'https://graph.microsoft.com'
$power = 'https://api.powerapps.com/providers/Microsoft.PowerApps'
$apis = "$power/apis"
$apiConnections = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'

function Invoke-Tool([string]$Tool, [string[]]$Arguments, [string]$HelpText) {
    if (!(Get-Command $Tool -ErrorAction SilentlyContinue)) { throw "Missing $Tool. $HelpText" }
    $result = & $Tool @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Tool failed (exit $LASTEXITCODE). $HelpText" }
    ($result | Where-Object { $_ -is [string] }) -join "`n"
}

function Invoke-Cloud([string]$Url, [string]$Task, [string]$Access, [hashtable]$Body) {
    $uri = [uri]$Url
    if ($uri.Scheme -ne 'https' -or !$uri.IsDefaultPort -or $uri.UserInfo) { throw "Unexpected URL for $Task." }
    $resource = switch ($uri.Host) {
        'graph.microsoft.com' { $graph }
        'api.powerapps.com' { 'https://service.powerapps.com/' }
        'api.bap.microsoft.com' { 'https://service.powerapps.com/' }
        default {
            if (!$org -or $uri.GetLeftPart('Authority') -ne $org) { throw "Unexpected host for $Task." }
            $org
        }
    }
    if (!$tokens.ContainsKey($resource)) {
        $argsList = @('account','get-access-token','--resource',$resource,'--query','accessToken','-o','tsv','--only-show-errors')
        $raw = Invoke-Tool -Tool az -Arguments $argsList -HelpText "Sign in to the target tenant. Required for ${Task}: $Access."
        $tokens[$resource] = $raw
    }
    $request = @{
        Uri = $uri; Headers = @{Authorization="Bearer $($tokens[$resource])"}
        MaximumRedirection = 0; TimeoutSec = 90; Verbose = $false; Debug = $false
    }
    if ($null -ne $Body) {
        $request.Method = 'Post'
        $request.ContentType = 'application/json'
        $request.Body = ConvertTo-Json $Body -Depth 100 -Compress -WarningAction Stop
    }
    try { Invoke-RestMethod @request }
    catch {
        $code = [int]$_.Exception.Response.StatusCode
        $reason = switch ($code) {
            401 { 'Refresh Azure CLI sign-in.' }
            403 { 'Access denied. Ask the administrator to check role activation and permissions.' }
            404 { 'Missing or inaccessible resource. Check the IDs and environment.' }
            409 { 'A conflicting resource already exists. Verify its identity.' }
            429 { 'Service throttled the request. Wait before checking the result.' }
            default { 'Check connectivity, service status and request configuration.' }
        }
        throw "$Task failed (HTTP $code). $reason Required: $Access. Inspect current state before retrying; prior writes are not rolled back."
    }
}

function Get-Collection([string]$Url, [string]$Task, [string]$Access) {
    $origin = ([uri]$Url).GetLeftPart('Authority')
    $seen = @{}
    while ($Url) {
        if (([uri]$Url).GetLeftPart('Authority') -ne $origin -or $seen[$Url]) { throw "Invalid pagination for $Task." }
        $seen[$Url] = $true
        $page = Invoke-Cloud -Url $Url -Task $Task -Access $Access
        if ($null -eq $page.value) { throw "No collection returned for $Task." }
        $page.value
        $Url = $page.'@odata.nextLink' ?? $page.nextLink
    }
}

function Test-Identity {
    $read = 'Entra application, service principal and delegated grant read access'
    $app = Invoke-Cloud -Url "$graph/v1.0/applications(appId='$client')?`$select=api,identifierUris,web,requiredResourceAccess,signInAudience,passwordCredentials" -Task 'Read connector registration' -Access $read
    $scopes = @($app.api.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -ceq 'access_as_user' })
    $authorized = $app.api.preAuthorizedApplications | Where-Object { $_.appId -eq $apiConnections -and $_.delegatedPermissionIds -contains $scopes[0].id }
    if ($app.signInAudience -ne 'AzureADMyOrg' -or $app.identifierUris -notcontains "api://$client" -or
        $scopes.Count -ne 1 -or $scopes[0].type -cne $cfg.connectorConsentType -or !$authorized) {
        throw "Administrator: verify single tenant, api://$client, enabled access_as_user ($($cfg.connectorConsentType)) and Azure API Connections preauthorization on that scope GUID."
    }
    $now = [DateTimeOffset]::UtcNow
    if (!($app.passwordCredentials | Where-Object { [DateTimeOffset]$_.startDateTime -le $now -and [DateTimeOffset]$_.endDateTime -gt $now })) {
        throw 'Administrator: provide a currently valid connector app password through an approved secure channel.'
    }
    $sp = Invoke-Cloud -Url "$graph/v1.0/servicePrincipals(appId='$client')?`$select=id,accountEnabled" -Task 'Read OAuth enterprise app' -Access $read
    $backend = Invoke-Cloud -Url "$graph/v1.0/servicePrincipals(appId='$api')?`$select=id,accountEnabled,oauth2PermissionScopes,servicePrincipalNames" -Task 'Read API enterprise app' -Access $read
    $scope = $backend.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -ceq 'access_as_user' }
    $permission = $app.requiredResourceAccess | Where-Object { $_.resourceAppId -eq $api }
    if (!$sp.accountEnabled -or !$backend.accountEnabled -or $backend.servicePrincipalNames -notcontains "api://$api" -or
        !$scope.id -or !($permission.resourceAccess | Where-Object { $_.type -eq 'Scope' -and $_.id -eq $scope.id })) {
        throw 'Administrator: verify both enterprise apps are enabled and the OAuth app requests the API delegated access_as_user permission.'
    }
    $grants = Get-Collection -Url "$graph/v1.0/servicePrincipals/$($sp.id)/oauth2PermissionGrants" -Task 'Verify delegated consent' -Access $read
    if (!($grants | Where-Object { $_.resourceId -eq $backend.id -and $_.consentType -eq 'AllPrincipals' -and ($_.scope -split ' ') -ccontains 'access_as_user' })) {
        throw 'Administrator: grant tenant-wide consent for the OAuth client to the selected API access_as_user scope. No grant was made.'
    }
    $app.web.redirectUris
}

function Get-Connector([string]$Name) {
    if ($Name -notmatch '^shared_[\w.-]+$') { throw 'Missing or invalid connector resource name. Inspect Power Apps before retrying.' }
    $saved = (Invoke-Cloud -Url "$apis/$Name$query" -Task 'Read saved connector' -Access 'Power Apps connector read').properties
    $auth = $saved.connectionParameters.token.oAuthSettings
    $callback = $auth.redirectUrl -as [uri]
    if ($saved.displayName -cne $cfg.displayName -or $saved.almMode -eq 'Solution' -or
        ([string]$saved.backendService.serviceUrl).TrimEnd('/') -cne $endpoint.TrimEnd('/') -or
        $auth.clientId -ne $client -or $auth.identityProvider -ne 'aad' -or
        $auth.customParameters.tenantId.value -ne $tenant -or $auth.customParameters.resourceUri.value -ne "api://$api" -or
        $auth.customParameters.enableOnbehalfOfLogin.value -ne 'true' -or ($auth.scopes -join ' ') -cne $fullScope -or
        $saved.capabilities -notcontains 'federatedKnowledgeSource' -or $saved.capabilities -notcontains 'tabular' -or
        !$saved.interfaces.CDPTabular1.revisions.'1' -or $callback.Scheme -ne 'https' -or
        !$callback.Host.EndsWith('.consent.azure-apim.net') -or !$callback.IsDefaultPort -or $callback.UserInfo -or
        $callback.AbsolutePath -notlike '/redirect/?*') {
        throw 'Connector identity, endpoint, enhanced metadata, OBO or unique callback mismatch. Do not switch the agent.'
    }
    $callback.AbsoluteUri
}

function Invoke-ConnectorCreation {
    $secret = Read-Host 'Connector OAuth client secret (not the secret ID)' -AsSecureString
    if (!$secret.Length) { throw 'A nonempty secret is required.' }
    try {
        $auth.clientSecret = [Net.NetworkCredential]::new('', $secret).Password
        $result = Invoke-Cloud -Url "$apis$query" -Task 'Create environment connector' -Access 'Environment Maker and permission to create custom connectors under environment policies' -Body @{properties=$props}
        $result.name
    }
    finally {
        $auth.Remove('clientSecret')
        $secret.Dispose()
    }
}

function Get-UserAccess {
    $roles = Get-Collection -Url "$apis/$name/permissions$query" -Task 'Read connector permissions' -Access 'connector owner or sharing administrator'
    $roles | Where-Object { $_.properties.principal.id -eq $user -and $_.properties.roleName -in 'CanView','CanEdit','Owner' }
}

function Get-ReferenceTarget {
    $filter = [uri]::EscapeDataString("connectionreferencelogicalname eq '$logical'")
    $refs = @(Get-Collection -Url "$dv/connectionreferences?`$select=connectorid&`$filter=$filter" -Task 'Read connection reference' -Access 'Dataverse Connection Reference read')
    if ($refs.Count -gt 1 -or ($refs.Count -eq 1 -and !$refs[0].connectorid)) { throw 'Ambiguous connection reference. Inspect Dataverse.' }
    if ($refs.Count) { $refs[0].connectorid }
}

function Test-Reference {
    $targetId = Get-ReferenceTarget
    if ($targetId -and $targetId -ne $connectorId) { throw 'Conflicting connection reference. Refusing to replace it.' }
    [bool]$targetId
}

function Get-SearchTopic {
    $filter = [uri]::EscapeDataString("_parentbotid_value eq $bot and statecode eq 0")
    $topics = @(Get-Collection -Url "$dv/botcomponents?`$select=data,modifiedon&`$filter=$filter" -Task 'Read Search action' -Access 'Dataverse Agent Component read' |
        Where-Object { $_.data -match 'SearchDocuments' -and $_.data -match 'InvokeConnectorAction' })
    if ($topics.Count -ne 1 -or !$topics[0].data.Contains('Invoker')) { throw 'Expected one active SearchDocuments topic using Invoker. Inspect the agent before continuing.' }
    $topics[0]
}

function Switch-SearchTopic {
    $work = Join-Path $dir ("agent-backup-" + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $work
    Write-Information "Private agent workspace: $work"
    $null = Invoke-Tool -Tool pac -Arguments @('copilot','clone','--bot',$bot,'--environment',$environment,'--output-dir',$work) -HelpText 'Verify PAC sign-in, authoring license and agent read access.'
    $projects = @(Get-ChildItem -LiteralPath $work -Directory)
    if ($projects.Count -ne 1) { throw 'Expected one PAC project.' }
    $project = $projects[0].FullName
    $referenceFile = Join-Path $project 'connectionreferences.mcs.yml'
    $refs = Get-Content -LiteralPath $referenceFile -Raw
    $files = @(Get-ChildItem -LiteralPath (Join-Path $project 'topics') -Filter '*.mcs.yml' -File -Recurse |
        Where-Object { Select-String -LiteralPath $_.FullName -Pattern '^\s*operationId: SearchDocuments\s*$' -Quiet })
    if ($files.Count -ne 1) { throw 'Expected one SearchDocuments topic file.' }
    $file = $files[0].FullName
    $text = Get-Content -LiteralPath $file -Raw
    $binding = [regex]::Matches($text, '(?m)^ +connectionReference: ([\w.-]+)\s*connectionProperties:\s*name: \1\s*mode: Invoker\s*operationId: SearchDocuments\s*$')
    if ($binding.Count -ne 1 -or [regex]::Matches($text,'(?m)^\s*connectionReference:').Count -ne 1) { throw 'Unsupported PAC action layout. No automatic edit.' }
    $old = $binding[0].Groups[1].Value
    $expected = if ($old -eq $logical) { $name } else { $cfg.previousConnectorName }
    $pattern = '\AconnectionReferences:\s+- connectionReferenceLogicalName: ' + [regex]::Escape($old) + '\s+connectorId: /providers/Microsoft.PowerApps/apis/' + [regex]::Escape($expected) + '\s*\z'
    if ($refs -cnotmatch $pattern -or $old -cne $current) { throw 'Unexpected source binding or multiple references. Refusing to modify this agent.' }
    if ($old -ne $logical) {
        $others = Get-ChildItem -LiteralPath $project -Filter '*.mcs.yml' -File -Recurse |
            Where-Object { $_.FullName -notin $file,$referenceFile -and (Select-String -LiteralPath $_.FullName -SimpleMatch $old -Quiet) }
        if ($others) { throw 'Another component uses this binding. Refusing to switch it.' }
        Copy-Item -LiteralPath $file,$referenceFile -Destination $work
        Set-Content -LiteralPath $file -Value $text.Replace($old,$logical) -NoNewline
        Set-Content -LiteralPath $referenceFile -Value $refs.Replace($old,$logical).Replace("/apis/$expected","/apis/$name") -NoNewline
    }
    if (!(Get-UserAccess)) {
        $role = @{roleName='CanView';principal=@{type='User';id=$user;tenantId=$tenant};NotifyShareTargetOption='DoNotNotify'}
        $null = Invoke-Cloud -Url "$apis/$name/modifyPermissions$query" -Task 'Share connector' -Access 'Power Apps connector owner/share permission' -Body @{put=@(@{properties=$role});delete=@()}
        if (!(Get-UserAccess)) { throw 'CanView not verified; stopped before switching the agent.' }
    }
    if (!(Test-Reference)) {
        $body = @{connectionreferencelogicalname=$logical;connectionreferencedisplayname=$cfg.displayName;connectorid=$connectorId}
        $null = Invoke-Cloud -Url "$dv/connectionreferences" -Task 'Create connection reference' -Access 'Dataverse Connection Reference create' -Body $body
        if (!(Test-Reference)) { throw 'Connection reference not verified. Stopping before push.' }
    }
    if ($old -ne $logical) {
        if ((Get-SearchTopic).data -cne $topic.data) { throw 'Search topic changed concurrently. Review the draft and rerun.' }
        $null = Invoke-Tool -Tool pac -Arguments @('copilot','push','--project-dir',$project) -HelpText 'Check Editor, Environment Maker and Agent Component write access. Inspect the draft before retrying.'
    }
    $draft = Get-SearchTopic
    if (!$draft.data.Contains($logical)) { throw 'Draft did not retain the intended reference. Not publishing.' }
    Write-Information '[PASS] Draft uses the intended Invoker reference.'
    if (!$Publish) { Write-Information 'Not published. Review the draft before rerunning with -Apply -GatewayReady -Publish.'; return }
    $before = Get-Publication
    $null = Invoke-Tool -Tool pac -Arguments @('copilot','publish','--environment',$environment,'--bot',$bot) -HelpText 'Check agent publish privileges and solution validation. Check publication history before retrying.'
    for ($i=0; $i -lt 24; $i++) {
        $published = Get-Publication
        if ($published -gt $before -and $published -ge [DateTimeOffset]$draft.modifiedon) {
            Write-Information "[PASS] Publication timestamp advanced to $published. Silent first use still requires a user test."
            return
        }
        Start-Sleep -Seconds 5
    }
    throw 'Publication not confirmed within two minutes. Check publication history before retrying.'
}

function Get-Publication {
    $record = Invoke-Cloud -Url "$dv/bots($bot)?`$select=publishedon" -Task 'Read publication' -Access 'Dataverse Agent read'
    if (!$record.publishedon) { return [DateTimeOffset]::MinValue }
    [DateTimeOffset]$record.publishedon
}

$dir = Split-Path -Parent (Resolve-Path -LiteralPath $Config).Path
$cfg = Get-Content -LiteralPath $Config -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
$ids = 'tenantId','environmentId','apiClientId','oauthClientId','botId','testUserId'
$allowed = $ids + @('displayName','exportDirectory','endpoint','connectorConsentType','connectorName','previousConnectorName')
if ($cfg -isnot [hashtable] -or @($cfg.Keys | Where-Object { $_ -cnotin $allowed }).Count) { throw 'Unexpected configuration fields. Never include secrets.' }
foreach ($key in $ids) {
    if (!($cfg[$key] -as [guid]) -or [guid]$cfg[$key] -eq [guid]::Empty) { throw "Provide a valid $key GUID." }
}
$tenant,$environment,$api,$client,$bot,$user = $ids | ForEach-Object { ([guid]$cfg[$_]).ToString() }
$name = $cfg.connectorName
$endpoint = $cfg.endpoint
if ($api -eq $client -or $cfg.connectorConsentType -cnotin 'Admin','User' -or
    ($cfg.Contains('connectorName') -and !$name) -or
    $cfg.displayName -notmatch '^[a-z0-9][a-z0-9 ._-]{0,99}$' -or !$cfg.exportDirectory -or
    $cfg.previousConnectorName -notmatch '^shared_[\w.-]+$' -or ($name -and $name -notmatch '^shared_[\w.-]+$') -or
    $endpoint -notmatch '^https://[a-z0-9.-]+(/[a-z0-9_-]+)+$') { throw 'Invalid configuration. Check names, consent type, distinct app IDs and HTTPS endpoint.' }
if ($Publish -and (!$Apply -or !$name)) { throw 'Publishing requires -Apply and a pinned connectorName.' }
$folder = [IO.Path]::GetFullPath($cfg.exportDirectory,$dir)
$definition = Get-Content -LiteralPath (Join-Path $folder 'apiDefinition.json') -Raw | ConvertFrom-Json -AsHashtable
$props = (Get-Content -LiteralPath (Join-Path $folder 'apiProperties.json') -Raw | ConvertFrom-Json -AsHashtable).properties
$auth = $props.connectionParameters.token.oAuthSettings
if ($definition.swagger -ne '2.0' -or ($definition.schemes -join ',') -ne 'https' -or
    "https://$($definition.host)$($definition.basePath)" -cne $endpoint -or
    $definition.paths.'/search'.get.operationId -cne 'SearchDocuments' -or $definition.securityDefinitions.Count -ne 1 -or
    $definition.securityDefinitions.oauth2.flow -ne 'accessCode' -or $props.connectionParameters.Count -ne 1 -or
    $auth.identityProvider -ne 'aad' -or $auth.ContainsKey('clientSecret') -or $props.connectionParameterSets -or
    $props.policyTemplateInstances -or $definition.paths.'/search'.get.Contains('security') -or
    $props.capabilities -notcontains 'tabular' -or $props.capabilities -notcontains 'federatedKnowledgeSource' -or
    $props.interfaces.CDPTabular1.revisions.'1'.baseUrl -cne $definition.basePath) { throw 'Expected a trusted, secretless enhanced SearchDocuments export matching endpoint.' }
$fullScope = "api://$api/access_as_user"
$definition.securityDefinitions.oauth2 = @{type='oauth2';flow='accessCode';authorizationUrl="https://login.microsoftonline.com/$tenant/oauth2/authorize";tokenUrl="https://login.microsoftonline.com/$tenant/oauth2/token";scopes=@{$fullScope='Read documents'}}
$definition.security = @(@{oauth2=@($fullScope)})
$auth = @{identityProvider='aad';clientId=$client}
$props = @{capabilities=$props.capabilities;interfaces=$props.interfaces;iconBrandColor=$props.iconBrandColor
    connectionParameters=@{token=@{type='oauthSetting';oAuthSettings=$auth}}}
$auth.scopes = @($fullScope)
$auth.redirectMode = 'GlobalPerConnector'
$auth.properties = @{IsFirstParty='False';AzureActiveDirectoryResourceId="api://$api";IsOnbehalfofLoginSupported=$true}
$auth.customParameters = @{loginUri=@{value='https://login.microsoftonline.com'};tenantId=@{value=$tenant};resourceUri=@{value="api://$api"};enableOnbehalfOfLogin=@{value='true'}}
$props.openApiDefinition = $definition
$props.environment = @{name=$environment}
$props.displayName = $cfg.displayName
$props.description = $definition.info.description
$props.backendService = @{serviceUrl=$endpoint}
$props.scriptDefinitionUrl = ''

$query = '?api-version=2016-11-01&$filter=' + [uri]::EscapeDataString("environment eq '$environment'")
$mode = if (!$Apply) { 'Preview' } elseif ($WhatIfPreference) { 'WhatIf' } else { 'Apply' }
Write-Information "`nSearch OBO | $mode"
Write-Information "  Connector     : $($cfg.displayName)"
if ($name) { Write-Information "  Resource      : $name" }
Write-Information "  Endpoint      : $endpoint"
Write-Information "  Tenant        : $tenant"
Write-Information "  Environment   : $environment"
Write-Information "  Agent         : $bot"
Write-Information "  Test user     : $user"
Write-Information "`nPreflight"
Write-Information '  [1/4] Azure CLI, PAC and Dataverse identity'
$account = Invoke-Tool -Tool az -Arguments @('account','show','-o','json','--only-show-errors') -HelpText 'Install Azure CLI and run az login.' | ConvertFrom-Json
if ($account.tenantId -ne $tenant -or $account.user.type -ne 'user') { throw "Use az login --tenant $tenant with an interactive user." }
$pac = Invoke-Tool -Tool pac -Arguments @('org','who','--json') -HelpText 'Install PAC and select the target environment.' | ConvertFrom-Json
$org = ([string]$pac.OrgUrl).TrimEnd('/')
if ($pac.EnvironmentId -ne $environment -or $org -notmatch '^https://[a-z0-9-]+\.crm\d*\.dynamics\.com$') { throw 'PAC environment or Dataverse URL mismatch. Check pac org who.' }
$dv = "$org/api/data/v9.2"
$who = Invoke-Cloud -Url "$dv/WhoAmI" -Task 'Check Dataverse operator' -Access 'environment membership and Dataverse access'
if (!$who.UserId -or $who.UserId -ne $pac.UserId -or $who.OrganizationId -ne $pac.OrgId) { throw 'PAC and Azure CLI must use the same Dataverse operator and organization.' }
Write-Information "  [2/4] $($cfg.connectorConsentType) scope, preauthorization, API consent and test user"
$redirects = @(Test-Identity)
$target = Invoke-Cloud -Url "$graph/v1.0/users/$user`?`$select=id,accountEnabled" -Task 'Check test user' -Access 'Entra user read'
if (!$target.accountEnabled) { throw 'The selected test user is not enabled.' }
Write-Information '  [3/4] Agent write access and SearchDocuments binding'
$topic = Get-SearchTopic
$targetUrl = [uri]::EscapeDataString("{`"@odata.id`":`"bots($bot)`"}")
$rights = Invoke-Cloud -Url "$dv/systemusers($($who.UserId))/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t=$targetUrl" -Task 'Read agent rights' -Access 'Dataverse Agent access'
if ($rights.AccessRights -notmatch '\bWriteAccess\b') { throw 'Missing agent WriteAccess. Request Environment Maker and Editor on this agent.' }
$privileges = (Invoke-Cloud -Url "$dv/systemusers($($who.UserId))/Microsoft.Dynamics.CRM.RetrieveUserPrivileges()" -Task 'Read effective privileges' -Access 'Dataverse user privilege read').RolePrivileges.PrivilegeName
$bindings = [regex]::Matches($topic.data,'(?m)^ +connectionReference: ([\w.-]+)\s*connectionProperties:\s*name: \1\s*mode: Invoker\s*operationId: SearchDocuments\s*$')
if ($bindings.Count -ne 1) { throw 'Expected one explicit Invoker SearchDocuments binding in the draft.' }
$current = $bindings[0].Groups[1].Value
$logical = $current
$currentTarget = Get-ReferenceTarget
$connectorId = "/providers/Microsoft.PowerApps/apis/$name"
$alreadyBound = $name -and $currentTarget -eq $connectorId
if (!$alreadyBound) {
    if ($currentTarget -ne "/providers/Microsoft.PowerApps/apis/$($cfg.previousConnectorName)") {
        throw 'Draft source differs from previousConnectorName. Verify the agent and its current connection reference.'
    }
    if ($privileges -notcontains 'prvWritebotcomponent') { throw 'Request Dataverse Agent Component write access before changing this agent.' }
}
Write-Information '  [4/4] Connector and connection reference prerequisites'
$existing = @(Get-Collection -Url "$apis$query" -Task 'List connectors' -Access 'Power Apps environment and connector read' | Where-Object { $_.properties.displayName -eq $cfg.displayName })
if (!$name -and $existing.Count) { throw "Display name exists. Inspect Power Apps and set connectorName explicitly. Found: $($existing.name -join ', ')" }
if ($name) {
    if ($existing.Count -ne 1 -or $existing[0].name -ne $name) { throw 'Pinned connector missing or ambiguous. Check the environment and exact resource name.' }
    $callback = Get-Connector $name
    if ($redirects -cnotcontains $callback) { throw "Administrator: register this exact Web redirect on OAuth app $client then retry: $callback" }
    if (!$alreadyBound) { $logical = "searchobo.$name.$($client.Replace('-',''))" }
    $hasReference = Test-Reference
    $hasAccess = [bool](Get-UserAccess)
    $plan = @(
        '  Connector       : Reuse existing'
        if ($hasAccess) { '  Test user       : Already has direct access' } else { '  Test user       : Grant CanView' }
        if ($hasReference) { '  Reference       : Reuse existing' } else { '  Reference       : Create' }
        if ($alreadyBound) { '  SearchDocuments : Already bound' } else { '  SearchDocuments : Switch to target connector' }
        if ($Publish) { '  Publication     : Publish entire agent' } else { '  Publication     : Skip' }
    ) -join "`n"
}
else {
    $hasReference = $false
    $plan = "  Connector     : Create with OBO for $client`n  Next step     : Stop for Web callback registration`n  Agent         : No changes"
}
if (!$hasReference -and $privileges -notcontains 'prvCreateconnectionreference') { throw 'Request Dataverse Connection Reference create access before deployment.' }
Write-Information '  [PASS] Read checks passed. Create, share and publish rights remain untested.'
Write-Information "`nDeployment plan`n$plan`n"
if (!$Apply) { Write-Information 'Preview only. No changes.'; return }
if ($name -and !$GatewayReady) { throw 'Confirm APIM configuration first. Use -GatewayReady only after verifying audience, caller and downstream delegation.' }
$confirmation = "Environment: $environment`nAgent: $bot`nEndpoint: $endpoint`nTest user: $user`n$plan"
if (!$PSCmdlet.ShouldProcess("Apply the plan for $($cfg.displayName).",$confirmation,"Deploy $($cfg.displayName)")) { return }
if (!$name) {
    $created = Invoke-ConnectorCreation
    Write-Information "Created connector. Pin connectorName in the config before rerunning: $created"
    $callback = Get-Connector $created
    Write-Information "Administrator: add Web redirect $callback on OAuth app $client. Agent unchanged."
    return
}
Switch-SearchTopic
