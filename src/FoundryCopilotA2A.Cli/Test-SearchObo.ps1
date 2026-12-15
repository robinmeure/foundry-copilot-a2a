#requires -Version 5.1

<#
.SYNOPSIS
Checks a Copilot Studio Search connector's silent sign-in prerequisites without changing connections.
.DESCRIPTION
Use the diagnostic public client's ID, not the connector OAuth client ID. Register http://localhost
as a desktop redirect and grant PowerApps Service > User and Microsoft Graph > Directory.Read.All
(delegated). Solution access and text variables require Dynamics CRM > user_impersonation.
Supply BotId to read the agent setting with Power Platform > CopilotStudio.AdminActions.Invoke.
Sign in once per run. If Entra requires additional interaction, use the same administrator.
UserId is the affected user's Entra object ID. No SDK, Azure CLI, external module or client secret is required.
.EXAMPLE
.\Test-SearchObo.ps1 -TenantId $tenant -AdminClientId $app -EnvironmentId $envId -UserId $user -DisplayName 'Kamervragen Knowledge OBO v3'
.NOTES
Run before and after a test-pane question without clicking Create. CHECK means manual review.
Exit 0: no automated failures. Exit 1: failed check. A terminating error means the run is incomplete.
#>
[CmdletBinding(DefaultParameterSetName = 'Display')]
param(
    [Parameter(Mandatory)][guid]$TenantId,
    [Parameter(Mandatory)][guid]$AdminClientId,
    [Parameter(Mandatory)][guid]$EnvironmentId,
    [Parameter(Mandatory)][guid]$UserId,
    [guid]$BotId,
    [Parameter(Mandatory, ParameterSetName = 'Display')][ValidateNotNullOrEmpty()][string]$DisplayName,
    [Parameter(Mandatory, ParameterSetName = 'Name')][ValidatePattern('^shared_[A-Za-z0-9._-]{1,200}$')][string]$ConnectorName
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$authority = "https://login.microsoftonline.com/$TenantId/oauth2/v2.0"
$powerAppsRoot = 'https://api.powerapps.com/providers/Microsoft.PowerApps'
$graphRoot = 'https://graph.microsoft.com/v1.0'
$environmentFilter = [uri]::EscapeDataString("environment eq '$EnvironmentId'")
$connectorQuery = "?api-version=2016-11-01&`$filter=$environmentFilter"
$azureApiConnectionsId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'
$affectedUserId = $UserId.ToString()

$failed = $false
$tokens = @{ ClientId = $AdminClientId.ToString() }

function Write-Check([bool]$Passed, [string]$Label) {
    if ($Passed) { "[PASS] $Label" }
    else {
        $script:failed = $true
        "[FAIL] $Label"
    }
}

#region Browser authentication
function ConvertTo-Base64Url([byte[]]$Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Get-CallbackListener {
    $portConflicts = 32, 183, 10048
    for ($attempt = 1; $attempt -le 8; $attempt++) {
        $listener = New-Object System.Net.HttpListener
        $port = Get-Random -Minimum 49152 -Maximum 65536
        $listener.Prefixes.Add("http://localhost:$port/")
        try {
            $listener.Start()
            return $listener
        }
        catch [System.Net.HttpListenerException] {
            $listener.Close()
            if ($_.Exception.NativeErrorCode -notin $portConflicts -or $attempt -eq 8) { throw }
        }
    }
}

function Get-AuthorizationBody([string]$Resource, [string]$Scope) {
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    $sha = [Security.Cryptography.SHA256]::Create()
    $listener = $null
    try {
        $bytes = New-Object byte[] 32
        $random.GetBytes($bytes)
        $verifier = ConvertTo-Base64Url $bytes
        $challenge = ConvertTo-Base64Url ($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))
        $random.GetBytes($bytes)
        $state = ConvertTo-Base64Url $bytes
        $listener = Get-CallbackListener
        $redirect = @($listener.Prefixes)[0]
        $url = "$authority/authorize?client_id=$($tokens.ClientId)&response_type=code&response_mode=query" +
            "&redirect_uri=$([uri]::EscapeDataString($redirect))&scope=$([uri]::EscapeDataString($scope))" +
            "&state=$state&code_challenge=$challenge&code_challenge_method=S256&prompt=select_account"
        Write-Information "Sign in as an administrator for $Resource in your browser." -InformationAction Continue
        Start-Process -FilePath $url
        $pending = $listener.GetContextAsync()
        if (-not $pending.Wait(300000)) { throw 'Sign-in timed out after five minutes.' }
        $callback = $pending.GetAwaiter().GetResult()
        $query = $callback.Request.QueryString
        $valid = $callback.Request.IsLocal -and $query['state'] -ceq $state
        $message = [Text.Encoding]::UTF8.GetBytes('Return to PowerShell for the sign-in result. You can close this tab.')
        $callback.Response.ContentType = 'text/plain'
        $callback.Response.Close($message, $false)
        if (-not $valid) { throw 'Invalid sign-in callback. Retry the diagnostic.' }
        if (-not $query['code']) {
            $reason = [regex]::Match([string]$query['error_description'], 'AADSTS\d+').Value
            throw [InvalidOperationException]::new("Browser sign-in failed for $Resource. $reason Check app permissions and sign-in logs.")
        }
    }
    finally {
        if ($listener) { $listener.Close() }
        $random.Dispose()
        $sha.Dispose()
    }
    return @{
        client_id = $tokens.ClientId
        grant_type = 'authorization_code'
        code = $query['code']
        code_verifier = $verifier
        redirect_uri = $redirect
        scope = $scope
    }
}

function Get-ResourceToken([string]$Resource, [string]$Permission = '.default') {
    # One sign-in per run, but each API must receive a token for its own audience.
    $scope = "$Resource/$Permission offline_access"
    $silent = [bool]$tokens.Refresh
    while ($true) {
        if ($silent) {
            $body = @{
                client_id = $tokens.ClientId
                grant_type = 'refresh_token'
                refresh_token = $tokens.Refresh
                scope = $scope
            }
        }
        else { $body = Get-AuthorizationBody $Resource $scope }
        try {
            $result = Invoke-RestMethod -UseBasicParsing -Method Post -Uri "$authority/token" -Body $body `
                -ContentType 'application/x-www-form-urlencoded' -MaximumRedirection 0 -TimeoutSec 60 -Verbose:$false
            break
        }
        catch {
            $detail = "$($_.ErrorDetails.Message) $($_.Exception.Message)"
            $reason = [regex]::Match($detail, 'AADSTS\d+').Value
            if ($silent -and $detail -match '"error"\s*:\s*"(interaction_required|login_required|consent_required|invalid_grant)"') {
                Write-Information "Entra requires another sign-in for $Resource ($($Matches[1]) $reason). Use the same administrator." -InformationAction Continue
                $silent = $false
                continue
            }
            throw [InvalidOperationException]::new("Token request failed for $Resource. $reason Check the desktop redirect and delegated permissions.")
        }
    }
    if (-not $result.access_token) { throw "No access token returned for $Resource." }
    if ($result.refresh_token) { $tokens.Refresh = $result.refresh_token }
    elseif (-not $silent) {
        $tokens.Refresh = $null
        Write-Information 'Entra did not return a refresh token. Further API checks will require browser sign-in.' -InformationAction Continue
    }
    $result.access_token
}

#endregion

#region Read-only API requests
function Get-ApiResponse([uri]$Uri, [string]$Service, [string]$Label) {
    $headers = @{}
    $allowed = switch ($Service) {
        'PowerApps' {
            $headers['Authorization'] = "Bearer $($tokens.PowerApps)"
            $headers['x-ms-origin'] = 'paconn-cli'
            $Uri.Host -eq 'api.powerapps.com'
        }
        'Environment' {
            $headers['Authorization'] = "Bearer $($tokens.PowerApps)"
            $Uri.Host -eq 'api.bap.microsoft.com'
        }
        'Dataverse' {
            $headers['Authorization'] = "Bearer $($tokens.Dataverse)"
            $Uri.Host -eq $tokens.DataverseHost
        }
        'Agent' {
            $headers['Authorization'] = "Bearer $($tokens.Agent)"
            $Uri.Host -eq 'api.powerplatform.com'
        }
        'Graph' {
            $headers['Authorization'] = "Bearer $($tokens.Graph)"
            $Uri.Host -eq 'graph.microsoft.com'
        }
        'Definition' { $Uri.Host.EndsWith('.blob.core.windows.net') }
    }
    if (-not $allowed -or $Uri.Scheme -ne 'https' -or -not $Uri.IsDefaultPort -or $Uri.UserInfo) {
        throw "Unexpected endpoint for $Label."
    }
    try {
        Invoke-RestMethod -UseBasicParsing -Method Get -Uri $Uri -Headers $headers `
            -MaximumRedirection 0 -TimeoutSec 60 -Verbose:$false
    }
    catch {
        $status = $_.Exception.Response.StatusCode
        throw [InvalidOperationException]::new("Unable to read $Label ($Service $status). Check network access and administrator permissions.")
    }
}

function Get-ApiCollection([string]$Url, [string]$Service, [string]$Label) {
    do {
        $page = Get-ApiResponse -Uri $Url -Service $Service -Label $Label
        if ($null -eq $page.value) { throw "Missing collection in $Label response." }
        $page.value
        $next = $page.'@odata.nextLink'
        if (-not $next) { $next = $page.nextLink }
        if ($next -and $next -eq $Url) { throw "Repeated page in $Label." }
        $Url = $next
    } while ($Url)
}

#endregion

#region Dataverse and connector settings
function Connect-Dataverse {
    $url = "https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/environments/${EnvironmentId}?api-version=2020-10-01"
    try {
        $environment = Get-ApiResponse -Uri $url -Service Environment -Label 'environment metadata'
        $instance = $environment.properties.linkedEnvironmentMetadata.instanceUrl -as [uri]
        if ($instance.Scheme -ne 'https' -or $instance.Host -notmatch '^[a-z0-9-]+\.crm\d*\.dynamics\.com$' -or
            -not $instance.IsDefaultPort -or $instance.UserInfo) {
            throw 'Missing or unexpected Dataverse instance URL.'
        }
        $tokens.DataverseHost = $instance.Host
        $tokens.Dataverse = Get-ResourceToken "https://$($instance.Host)" 'user_impersonation'
    }
    catch [InvalidOperationException] {
        "[CHECK] Dataverse checks unavailable. $($_.Exception.Message)"
    }
}

function Get-TextVariable([string]$Schema, $Resolution) {
    if ($Resolution.Values.ContainsKey($Schema)) { return $Resolution.Values[$Schema] }
    if (-not $tokens.Dataverse) { return $null }

    $textType = 100000000
    try {
        $url = "$($Resolution.Root)/environmentvariabledefinitions?`$select=type&`$filter=schemaname%20eq%20'$Schema'"
        $definition = Get-ApiCollection -Url $url -Service Dataverse -Label 'environment variable type'
        if ($definition.type -ne $textType) {
            $Resolution.Messages += "[CHECK] $Schema is missing or not a text variable. Value not requested."
            return $null
        }
        $url = "$($Resolution.Root)/RetrieveEnvironmentVariableValue(DefinitionSchemaName='$Schema')"
        $result = Get-ApiResponse -Uri $url -Service Dataverse -Label 'environment variable value'
    }
    catch [InvalidOperationException] {
        $Resolution.Messages += "[CHECK] ${Schema}: $($_.Exception.Message)"
        return $null
    }
    if ([string]::IsNullOrWhiteSpace($result.Value)) {
        $Resolution.Messages += "[CHECK] $Schema has no effective text value."
        return $null
    }
    $Resolution.Values[$Schema] = $result.Value
    $Resolution.Messages += "[INFO] Resolved text variable $Schema. Re-save the connector if its value changed."
    return $result.Value
}

function Resolve-ConnectorSetting([string]$Value, $Resolution) {
    if ($Value -notmatch '@environmentVariables') { return $Value.Trim() }
    $pattern = '@environmentVariables\(\s*(["''])([A-Za-z0-9_]+)\1\s*\)'
    foreach ($reference in [regex]::Matches($Value, $pattern, 'IgnoreCase')) {
        $replacement = Get-TextVariable $reference.Groups[2].Value $Resolution
        if ($null -eq $replacement) { return $null }
        $Value = $Value.Replace($reference.Value, $replacement)
    }
    if ($Value -match '@environmentVariables') {
        $Resolution.Messages += '[CHECK] Unsupported or nested environment variable reference.'
        return $null
    }
    return $Value.Trim()
}

function Get-SearchConnector([string]$Name, [string]$Display) {
    if (-not $Name) {
        $apis = Get-ApiCollection -Url "$powerAppsRoot/apis$connectorQuery" -Service PowerApps -Label 'custom connectors'
        $connectors = @($apis | Where-Object {
            $_.properties.isCustomApi -eq $true -and $_.properties.displayName -eq $Display
        })
        if ($connectors.Count -ne 1) {
            throw "Found $($connectors.Count) matching connectors. Check the environment or specify -ConnectorName shared_... instead."
        }
        $Name = $connectors[0].name
    }

    $url = "$powerAppsRoot/apis/$Name"
    $response = Get-ApiResponse -Uri "$url$connectorQuery" -Service PowerApps -Label 'connector settings'
    $properties = $response.properties
    $definitionUrl = $properties.apiDefinitions.originalSwaggerUrl
    if (-not $definitionUrl) { throw 'Missing authored connector definition URL.' }
    $swagger = Get-ApiResponse -Uri $definitionUrl -Service Definition -Label 'authored connector definition'
    if ($swagger -is [string]) { $swagger = $swagger | ConvertFrom-Json }

    $oauth = $properties.connectionParameters.token.oAuthSettings
    $resource = $oauth.customParameters.resourceUri.value
    if (-not $resource) { $resource = $oauth.properties.AzureActiveDirectoryResourceId }

    # Only resolve the non-secret fields used by the checks.
    $fields = [ordered]@{
        ClientId = $oauth.clientId
        RedirectUrl = $oauth.redirectUrl
        Resource = $resource
        Obo = $oauth.customParameters.enableOnbehalfOfLogin.value
        ApiHost = $swagger.host
        BasePath = $swagger.basePath
    }
    return @{
        Name = $Name
        Url = $url
        Properties = $properties
        Swagger = $swagger
        Fields = $fields
        Scopes = $oauth.scopes
        IsSolution = $properties.almMode -eq 'Solution'
        UsesVariables = [bool]((@($fields.Values) + @($oauth.scopes)) -match '@environmentVariables')
    }
}

function Resolve-ConnectorConfiguration($Connector, [string]$DataverseRoot) {
    $resolution = @{ Root = $DataverseRoot; Values = @{}; Messages = @() }
    $settings = @{}
    foreach ($key in $Connector.Fields.Keys) {
        $settings[$key] = Resolve-ConnectorSetting $Connector.Fields[$key] $resolution
    }
    $settings.ClientId = $settings.ClientId -as [guid]
    $settings.ScopeLookupIncomplete = $Connector.Fields.Resource -and -not $settings.Resource
    $settings.Scopes = foreach ($raw in $Connector.Scopes) {
        $resolved = Resolve-ConnectorSetting $raw $resolution
        if ($resolved) { $resolved -split '\s+' }
        elseif ($raw) { $settings.ScopeLookupIncomplete = $true }
    }
    $settings.Messages = $resolution.Messages
    return $settings
}
#endregion

#region Entra application and delegated permissions
function Get-ApiPrincipal([string]$Resource) {
    $fields = 'id,accountEnabled,oauth2PermissionScopes,appId'
    $label = 'Search API service principal'
    $api = ($Resource.TrimEnd('/') -replace '^api://', '') -as [guid]
    if ($api) {
        $url = "$graphRoot/servicePrincipals(appId='$api')?`$select=$fields"
        return Get-ApiResponse -Uri $url -Service Graph -Label $label
    }

    $identifier = $Resource.Replace("'", "''")
    $filter = [uri]::EscapeDataString("servicePrincipalNames/any(s:s eq '$identifier')")
    $url = "$graphRoot/servicePrincipals?`$select=$fields&`$filter=$filter"
    $principals = @(Get-ApiCollection -Url $url -Service Graph -Label $label)
    if ($principals.Count -eq 1) { return $principals[0] }
}

function Test-DelegatedConsent($Application, $ClientSp, [string]$Resource, [string[]]$Scopes) {
    $permissions = @()
    foreach ($item in $Scopes) {
        if ($item -in 'openid','profile','offline_access','email') { continue }
        if ($item -match '^((?:api|https)://.+)/([^/]+)$') {
            $target = $Matches[1]
            $permission = $Matches[2]
            if ($Resource -and $Resource.TrimEnd('/') -ne $target.TrimEnd('/')) {
                '[CHECK] Multiple or conflicting resource identifiers. Verify delegated consent for each API.'
                return
            }
            $Resource = $target
        }
        else { $permission = $item }
        $permissions += $permission
    }
    if (-not $Resource) {
        '[CHECK] Cannot identify the downstream API. Verify the connector resource and delegated scopes.'
        return
    }
    $apiSp = Get-ApiPrincipal $Resource
    if (-not $apiSp) {
        '[CHECK] Cannot uniquely identify the downstream service principal. Verify the API resource URI.'
        return
    }
    if (-not $apiSp.id) { throw 'Missing Search API service principal ID.' }
    if ($null -ne $apiSp.accountEnabled) { Write-Check $apiSp.accountEnabled 'Downstream API service principal enabled' }
    if (-not $permissions.Count -or $permissions -contains '.default') {
        $required = $Application.requiredResourceAccess | Where-Object { $_.resourceAppId -eq $apiSp.appId }
        $ids = @($required.resourceAccess | Where-Object { $_.type -eq 'Scope' } | ForEach-Object { $_.id })
        $declared = @($apiSp.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.id -in $ids })
        if (-not $ids.Count -or $declared.Count -ne $ids.Count) {
            '[CHECK] No complete set of enabled static delegated scopes found for this resource.'
            return
        }
        $permissions = @($permissions | Where-Object { $_ -ne '.default' }) + @($declared.value)
    }
    $url = "$graphRoot/servicePrincipals/$($ClientSp.id)/oauth2PermissionGrants"
    $grants = Get-ApiCollection -Url $url -Service Graph -Label 'delegated grants' |
        Where-Object { $_.consentType -eq 'AllPrincipals' -and $_.resourceId -eq $apiSp.id }
    $granted = @($grants | ForEach-Object { $_.scope -split '\s+' })
    foreach ($permission in $permissions | Sort-Object -Unique -CaseSensitive) {
        Write-Check ($granted -ccontains $permission) "AllPrincipals $permission grant for the downstream API"
    }
}

function Test-EntraConfiguration($Settings) {
    $client = $Settings.ClientId
    if (-not $client -or $client -eq [guid]::Empty) {
        Write-Check $false 'Connector OAuth client ID is missing, unresolved or not a GUID. Graph checks skipped.'
        return
    }

    $tokens.Graph = Get-ResourceToken 'https://graph.microsoft.com'
    $url = "$graphRoot/applications(appId='$client')?`$select=identifierUris,api,web,requiredResourceAccess"
    $app = Get-ApiResponse -Uri $url -Service Graph -Label 'connector application'
    $scope = $app.api.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -ceq 'access_as_user' }
    $preauthorized = $app.api.preAuthorizedApplications | Where-Object {
        $_.appId -eq $azureApiConnectionsId -and $_.delegatedPermissionIds -contains $scope.id
    }
    $oboReady = $app.identifierUris -contains "api://$client" -and $scope -and $preauthorized
    Write-Check $oboReady 'Entra OBO client and Azure API Connections preauthorization'
    $registered = $Settings.RedirectUrl -and $app.web.redirectUris -ccontains $Settings.RedirectUrl
    Write-Check $registered 'Connector callback registered on client'

    $url = "$graphRoot/servicePrincipals(appId='$client')?`$select=id,accountEnabled"
    $clientSp = Get-ApiResponse -Uri $url -Service Graph -Label 'client service principal'
    if (-not $clientSp.id) { throw 'Missing connector service principal ID.' }
    if ($null -ne $clientSp.accountEnabled) { Write-Check $clientSp.accountEnabled 'Connector service principal enabled' }
    if ($Settings.ScopeLookupIncomplete) {
        '[CHECK] Resource or scope is unresolved; delegated consent not verified.'
        return
    }
    Test-DelegatedConsent -Application $app -ClientSp $clientSp -Resource $Settings.Resource -Scopes $Settings.Scopes
}
#endregion

#region Connector, user and agent checks
function Test-ConnectorDefinition($Connector, $Settings) {
    $properties = $Connector.Properties
    $swagger = $Connector.Swagger
    $Settings.Messages
    "[INFO] $($properties.displayName) -> $($Settings.ApiHost)$($Settings.BasePath)"
    foreach ($path in $swagger.paths.PSObject.Properties) {
        foreach ($method in $path.Value.PSObject.Properties) {
            if ($method.Value.operationId) {
                "[INFO] $($method.Value.operationId) $($method.Name.ToUpperInvariant()) $($path.Name)"
            }
        }
    }
    $singleEntra = $null -ne $swagger.securityDefinitions -and
        @($swagger.securityDefinitions.PSObject.Properties.Name).Count -eq 1 -and
        -not $properties.connectionParameterSets.values -and
        $properties.connectionParameters.token.oAuthSettings.identityProvider -eq 'aad'
    Write-Check $singleEntra 'Single Entra authentication definition'
    Write-Check ($Settings.Obo -eq 'true') 'On-behalf-of login enabled'
}

function Test-SolutionAccess($RecordId, [string]$DataverseRoot) {
    if (-not $RecordId -or -not $tokens.Dataverse) {
        '[CHECK] No connector record ID or Dataverse access. Verify Dataverse ReadAccess manually.'
        return
    }
    try {
        $url = "$DataverseRoot/systemusers?`$select=systemuserid&`$filter=azureactivedirectoryobjectid%20eq%20$affectedUserId"
        $users = @(Get-ApiCollection -Url $url -Service Dataverse -Label 'affected environment user')
        $principal = $users[0].systemuserid -as [guid]
        if ($users.Count -ne 1 -or -not $principal) {
            '[CHECK] Verify the affected user exists in this Dataverse environment.'
            return
        }
        $target = [uri]::EscapeDataString("{'@odata.id':'connectors($RecordId)'}")
        $url = "$DataverseRoot/systemusers($principal)/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)?@t=$target"
        $rights = Get-ApiResponse -Uri $url -Service Dataverse -Label 'effective connector permissions'
        Write-Check ($rights.AccessRights -match '\bReadAccess\b') 'Dataverse ReadAccess on the solution connector'
    }
    catch [InvalidOperationException] { "[CHECK] $($_.Exception.Message)" }
}

function Test-ConnectorAccess($Connector, [string]$DataverseRoot) {
    if ($Connector.IsSolution) {
        Test-SolutionAccess ($Connector.Properties.xrmConnectorId -as [guid]) $DataverseRoot
        return
    }
    $url = "$($Connector.Url)/permissions$connectorQuery"
    $direct = Get-ApiCollection -Url $url -Service PowerApps -Label 'connector permissions' | Where-Object {
        $_.properties.principal.id -eq $affectedUserId -and $_.properties.roleName -in 'CanView','CanEdit','Owner'
    }
    if ($direct) { '[PASS] Direct connector access' }
    else { '[CHECK] No direct grant found. Check group or inherited access to this connector.' }
}

function Write-UserConnectionReport([string]$Name) {
    $url = "$powerAppsRoot/scopes/admin/environments/$EnvironmentId/connections?api-version=2016-11-01"
    $connections = @(Get-ApiCollection -Url $url -Service PowerApps -Label 'user connections' |
        Where-Object {
            $_.properties.createdBy.id -eq $affectedUserId -and
            ([string]$_.properties.apiId).Split('/')[-1] -eq $Name
        })
    if (-not $connections.Count) { '[INFO] No matching user connection found.' }
    "[INFO] Found $($connections.Count) matching user connection(s)."
    if ($connections.Count -gt 1) {
        '[CHECK] Multiple connections: verify the test-pane binding. Do not delete connections to retest.'
    }
    foreach ($connection in $connections) {
        $properties = $connection.properties
        "[INFO] User connection created $($properties.createdTime); statuses: $($properties.statuses.status -join ', ')"
    }
}

function Test-AgentConsent([guid]$AgentId) {
    try {
        $tokens.Agent = Get-ResourceToken 'https://api.powerplatform.com' 'copilotstudio.adminactions.invoke'
        $url = "https://api.powerplatform.com/copilotstudio/environments/$EnvironmentId/bots/$AgentId/api/connectorConsentBypass?api-version=2022-03-01-preview"
        $setting = Get-ApiResponse -Uri $url -Service Agent -Label 'agent consent setting'
        if ($setting.adminConsentBypass -isnot [bool]) { throw 'Invalid agent consent bypass response.' }
        Write-Check $setting.adminConsentBypass 'Agent connector consent bypass enabled'
    }
    catch [InvalidOperationException] { "[CHECK] Agent consent bypass not verified. $($_.Exception.Message)" }
}
#endregion

$tokens.PowerApps = Get-ResourceToken 'https://service.powerapps.com/'
$connector = Get-SearchConnector -Name $ConnectorName -Display $DisplayName
if ($connector.IsSolution -or $connector.UsesVariables) { Connect-Dataverse }
$dataverseRoot = if ($tokens.Dataverse) { "https://$($tokens.DataverseHost)/api/data/v9.2" }
$settings = Resolve-ConnectorConfiguration $connector $dataverseRoot

Test-ConnectorDefinition $connector $settings
Test-ConnectorAccess $connector $dataverseRoot
Write-UserConnectionReport $connector.Name
if ($BotId) { Test-AgentConsent $BotId }
else { '[CHECK] Supply -BotId to check agent connector consent bypass.' }
'[CHECK] Verify Invoker, stored isSSOSupported=true and the affected user''s test-pane (pva-studio) binding.'
Test-EntraConfiguration $settings

if ($failed) { exit 1 }
exit 0
