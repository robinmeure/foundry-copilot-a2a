#requires -Version 5.1

<#
.SYNOPSIS
Checks whether a Copilot Studio custom connector is configured for silent on-behalf-of (OBO) sign-in.

.DESCRIPTION
Run as an administrator to investigate why an end user sees a connection prompt.
The administrator signs in through the browser. The affected user is identified by
-UserId and does not need to sign in to this script.

The report lists the connector's endpoint and operations, checks its authentication
definition and OBO setting, and shows matching user connections. It checks effective
Dataverse ReadAccess for solution connectors or direct sharing for other connectors.
It also checks the Entra application, callback, preauthorization, service principals
and tenant-wide delegated consent. Reports password expiry metadata, not secret values.
Supply -BotId to check agent consent, authoring references and publication timing.

The script resolves Power Platform text variables such as @environmentVariables("publisher_ClientId")
from Dataverse. These are not local shell variables. Secret variables are not resolved.
If a variable changed after the connector was saved, its current value may differ
from the value in use until the connector is saved again.

This is a read-only configuration check. It does not invoke Search, send a message,
create or repair connections, grant permissions, or change the agent.

Numbered stages show elapsed time and the current task. Use -Verbose to see silent
sign-in attempts, API request labels and timings without request URLs or tokens.

.PARAMETER TenantId
Required GUID. The Microsoft Entra directory (tenant) ID of the target Power Platform
environment. Find it in the Microsoft Entra admin center under Overview > Tenant ID.
Use the target directory, not the administrator's home directory if they differ.

.PARAMETER AdminClientId
Required GUID. The Application (client) ID of the public client app registered for
this diagnostic. Find it under Entra ID > App registrations > your diagnostic app >
Overview. Do not use the app's Object ID, the connector's OAuth client ID, the
administrator's user ID, or a client secret. See NOTES for required permissions.

.PARAMETER EnvironmentId
Required GUID. The Power Platform environment ID containing the custom connector.
Find it in the Power Platform admin center under Environments > select environment >
Details. Do not supply the environment display name, Dataverse URL or organization ID.

.PARAMETER UserId
Required GUID. The Object ID of the affected end user in the target tenant, found
under Entra ID > Users > select user > Overview. This identifies whose connector
access and connections to inspect. It is not an email address, Dataverse system
user ID or connection ID. For a guest, use the guest object's ID in the target tenant.

.PARAMETER DisplayName
The custom connector's display name in Power Apps in the selected environment.
Use the connector name, not the Copilot Studio agent, APIM API or Search index name.
The name must match exactly one custom connector. Quote names containing spaces.
Supply exactly one of -DisplayName or -ConnectorName.

.PARAMETER ConnectorName
The Power Platform connector resource name, for example shared_example_search.
Use this instead of -DisplayName when display names are duplicated. Supply the
shared_ name only, not the full API resource path or an individual connection ID.
The prefix must be followed by 1-200 letters, digits, periods, underscores or hyphens.

.PARAMETER BotId
Optional GUID. The Dataverse bot ID of the Copilot Studio agent that calls this
connector, in the same environment. Use the agent ID from its details or the botid
column in the Dataverse bots table, not the agent schema name or app registration ID.
Requires Dataverse read access to Agent, Agent Component and Connection Reference.
Checks recognized connector actions for Invoker and explicit isSSOSupported flags.
Publication dates are not a published-content comparison. The browser cache and
per-user channel binding still require manual verification. Omit to skip agent reads.

.INPUTS
None. The script does not accept pipeline input. Supply parameters by name or splat
a hashtable. Interactive browser sign-in is required.

.OUTPUTS
System.String. The success stream contains one line per diagnostic result:
  [INFO]  Observed metadata, operation names, connection count, creation times and statuses.
  [PASS]  The named automated check succeeded.
  [FAIL]  A prerequisite failed or could not be validated, such as an invalid client ID.
  [CHECK] Manual verification is needed. This can indicate missing access, an optional
          check that was skipped, or a setting the script cannot verify.

The final [INFO] line counts automated passes and failures and shows total elapsed time.
Manual [CHECK] items are not counted as passes or failures. Stage announcements and
sign-in instructions use the information stream. The script has no output parameters
and does not write a report file by default. After a completed run, inspect $LASTEXITCODE:
  0  No automated failures. Review any [CHECK] lines before drawing conclusions.
  1  At least one [FAIL] line was reported.
A terminating error means the report is incomplete. Handle it with try/catch rather
than relying on a previous value of $LASTEXITCODE.

.EXAMPLE
.\Test-SearchObo.ps1 -TenantId $tenant -AdminClientId $app -EnvironmentId $envId -UserId $user -DisplayName 'Kamervragen Knowledge OBO v3'

Checks the custom connector by display name for the specified user. The agent-level
check is skipped. Set the four variables to the corresponding GUIDs before running.

.EXAMPLE
$parameters = @{
    TenantId        = $tenant
    AdminClientId   = $app
    EnvironmentId   = $envId
    UserId          = $user
    ConnectorName   = 'shared_example_search'
    BotId           = $bot
}
.\Test-SearchObo.ps1 @parameters -Verbose | Tee-Object -FilePath .\SearchObo-report.txt
$LASTEXITCODE

Checks the connector by resource name and the calling agent by bot ID. Displays the
report and saves a copy without the progress or verbose messages. Replace the example
connector name and set the GUID variables.
Review the report for internal endpoint names and connection metadata before sharing.

.NOTES
Requires Windows PowerShell 5.1 or PowerShell 7 on Windows, a browser and network access.
No SDK, Azure CLI, external module or client secret is required.

Register http://localhost as a mobile and desktop redirect on the diagnostic public
client. Grant admin consent to these delegated permissions:
  PowerApps Service > User             Connector metadata and connection inventory.
  Microsoft Graph > Directory.Read.All Application, service principal and grant checks.
  Dynamics CRM > user_impersonation    Solution connectors, variables or -BotId.
  Power Platform API > CopilotStudio.AdminActions.Invoke  Only when using -BotId.

The operator also needs rights to read the relevant environment, connections and
directory grants. Agent consent requires Power Platform Administrator, AI Administrator
or Global Administrator. App consent does not assign administrator roles. Sign in once per
run and use the same administrator if Entra requests additional interaction. Tokens
are kept in memory only for the run.

To test silent creation, compare reports before and after a non-maker with no existing
connection asks a test-pane question without clicking Create. A new connection during
a successful turn without a prompt is evidence of silent creation. Connected alone
does not prove which connection the agent uses. Never delete connections to retest.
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
$authority = "https://login.microsoftonline.com/$TenantId/oauth2/v2.0"
$powerAppsRoot = 'https://api.powerapps.com/providers/Microsoft.PowerApps'
$graphRoot = 'https://graph.microsoft.com/v1.0'
$environmentFilter = [uri]::EscapeDataString("environment eq '$EnvironmentId'")
$connectorQuery = "?api-version=2016-11-01&`$filter=$environmentFilter"
$azureApiConnectionsId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'
$affectedUserId = $UserId.ToString()

$runTimer = [Diagnostics.Stopwatch]::StartNew()
$activity = 'Search connector OBO diagnostics'
$stageCount = if ($BotId) { 7 } else { 6 }
$checks = @{ Passed = 0; Failed = 0 }
$tokens = @{ ClientId = $AdminClientId.ToString() }

function Write-Stage([int]$Number, [string]$Task) {
    $status = "[$Number/$stageCount] $Task"
    Write-Information "$($runTimer.Elapsed.ToString('hh\:mm\:ss')) $status" -InformationAction Continue
    Write-Progress -Id 1 -Activity $activity -Status $status -PercentComplete (100 * ($Number - 1) / $stageCount)
}

function Write-Check([bool]$Passed, [string]$Label) {
    if ($Passed) {
        $checks.Passed++
        "[PASS] $Label"
    }
    else {
        $checks.Failed++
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
    $ProgressPreference = 'SilentlyContinue'
    $scope = "$Resource/$Permission offline_access"
    $silent = [bool]$tokens.Refresh
    while ($true) {
        if ($silent) {
            Write-Verbose "Requesting access to $Resource using the current administrator sign-in."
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
    Write-Verbose "Authentication completed for $Resource."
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
    # Suppress web transfer bars, not the script's overall progress.
    $ProgressPreference = 'SilentlyContinue'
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
    Write-Verbose "[$Service] Reading $Label..."
    $requestTimer = [Diagnostics.Stopwatch]::StartNew()
    try {
        Invoke-RestMethod -UseBasicParsing -Method Get -Uri $Uri -Headers $headers `
            -MaximumRedirection 0 -TimeoutSec 60 -Verbose:$false
        Write-Verbose "[$Service] Read $Label in $($requestTimer.ElapsedMilliseconds) ms."
    }
    catch {
        $status = $_.Exception.Response.StatusCode
        if ($Service -eq 'Agent' -and [int]$status -eq 403) {
            throw [InvalidOperationException]::new('HTTP 403: verify Power Platform API delegated CopilotStudio.AdminActions.Invoke with admin consent, an active Power Platform Administrator, AI Administrator or Global Administrator role, and the bot/environment IDs. Forbidden does not mean bypass is disabled.')
        }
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

function Write-CredentialReport($Metadata) {
    $now = [DateTimeOffset]::UtcNow
    $active = @($Metadata | Where-Object {
        $_.endDateTime -and ([DateTimeOffset]$_.endDateTime -gt $now) -and
            (-not $_.startDateTime -or [DateTimeOffset]$_.startDateTime -le $now)
    })
    if (-not $active.Count) {
        '[CHECK] No currently valid OAuth client password visible. Check expiry and the connector authentication method.'
        return
    }
    foreach ($credential in $active) {
        $expiry = [DateTimeOffset]$credential.endDateTime
        $level = if ($expiry -le $now.AddDays(30)) { 'CHECK' } else { 'INFO' }
        "[$level] OAuth client password expires $($expiry.UtcDateTime.ToString('u'))."
    }
    '[INFO] Graph cannot confirm which password the connector uses.'
}

function Test-EntraConfiguration($Settings) {
    $client = $Settings.ClientId
    if (-not $client -or $client -eq [guid]::Empty) {
        Write-Check $false 'Connector OAuth client ID is missing, unresolved or not a GUID. Graph checks skipped.'
        return
    }

    $tokens.Graph = Get-ResourceToken 'https://graph.microsoft.com'
    $url = "$graphRoot/applications(appId='$client')?`$select=identifierUris,api,web,requiredResourceAccess,passwordCredentials"
    $app = Get-ApiResponse -Uri $url -Service Graph -Label 'connector application'
    $scope = $app.api.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -ceq 'access_as_user' }
    $preauthorized = $app.api.preAuthorizedApplications | Where-Object {
        $_.appId -eq $azureApiConnectionsId -and $_.delegatedPermissionIds -contains $scope.id
    }
    $oboReady = $app.identifierUris -contains "api://$client" -and $scope -and $preauthorized
    Write-Check $oboReady 'Entra OBO client and Azure API Connections preauthorization'
    $registered = $Settings.RedirectUrl -and $app.web.redirectUris -ccontains $Settings.RedirectUrl
    Write-Check $registered 'Connector callback registered on client'
    Write-CredentialReport $app.passwordCredentials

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
    if ($direct) { Write-Check $true 'Direct connector access' }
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

function Get-JsonAction($Node) {
    if ($Node -is [array]) {
        foreach ($item in $Node) { Get-JsonAction $item }
    }
    elseif ($Node -is [pscustomobject]) {
        if ($Node.connectionReference -is [string]) { $Node }
        foreach ($field in $Node.PSObject.Properties) { Get-JsonAction $field.Value }
    }
}

function Get-ComponentAction([string]$Text) {
    if ($Text -notmatch 'connectionReference') { return }
    if ($Text.TrimStart() -match '^[\[{]') {
        try { $document = ConvertFrom-Json -InputObject $Text -ErrorAction Stop }
        catch [ArgumentException] { return }
        Get-JsonAction $document
        return
    }
    # Only recognize the designer's block format. Never borrow a mode from another action.
    $lines = $Text -split '\r?\n'
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '^(\s*)(?:- )?kind:\s*InvokeConnectorAction\s*$') { continue }
        $indent = $lines[$i].IndexOf('kind:')
        $action = @{ connectionProperties = @{} }
        $inProperties = $false
        for ($j = $i + 1; $j -lt $lines.Count; $j++) {
            $line = $lines[$j]
            if ($line -match '^\s*(#|$)') { continue }
            $depth = $line.Length - $line.TrimStart().Length
            if ($depth -lt $indent -or ($depth -eq $indent -and $line.TrimStart().StartsWith('- '))) { break }
            if ($depth -eq $indent) {
                $inProperties = $line -match '^\s*connectionProperties:\s*$'
                if ($line -match '^\s*connectionReference:\s*[''"]?([\w.-]+)[''"]?\s*$') { $action.connectionReference = $Matches[1] }
                if ($line -match '^\s*isSSOSupported:\s*(true|false)\s*$') { $action.isSSOSupported = $Matches[1] }
            }
            elseif ($inProperties -and $depth -eq $indent + 2) {
                if ($line -match '^\s*mode:\s*(\w+)\s*$') { $action.connectionProperties.mode = $Matches[1] }
                if ($line -match '^\s*isSSOSupported:\s*(true|false)\s*$') { $action.isSSOSupported = $Matches[1] }
            }
        }
        if ($action.connectionReference) { $action }
    }
}

function Test-AgentReference([guid]$AgentId, $Connector, [string]$Root) {
    if (-not $Root) {
        '[CHECK] Agent references unavailable. Verify Dynamics CRM user_impersonation and Dataverse read access.'
        return
    }
    try {
        $publication = Get-ApiResponse -Uri "$Root/bots($AgentId)?`$select=publishedon" -Service Dataverse -Label 'agent publication'
        if ($publication.publishedon) { "[INFO] Agent last published: $($publication.publishedon)." }
        else { '[CHECK] No agent publication timestamp available.' }
        $filter = [uri]::EscapeDataString("_parentbotid_value eq $AgentId and statecode eq 0")
        $url = "$Root/botcomponents?`$select=data,content,modifiedon&`$filter=$filter"
        $components = Get-ApiCollection -Url $url -Service Dataverse -Label 'agent components'
        $references = @{}
        $found = 0
        foreach ($component in $components) {
            foreach ($text in @($component.data, $component.content)) {
                foreach ($action in (Get-ComponentAction $text)) {
                    $name = $action.connectionReference
                    if ($name -notmatch '^[\w.-]+$') { continue }
                    if (-not $references.ContainsKey($name)) {
                        $filter = [uri]::EscapeDataString("connectionreferencelogicalname eq '$name'")
                        $url = "$Root/connectionreferences?`$select=connectorid,_customconnectorid_value&`$filter=$filter"
                        $references[$name] = @(Get-ApiCollection -Url $url -Service Dataverse -Label 'connection reference')
                    }
                    $rows = $references[$name]
                    if ($rows.Count -ne 1) { continue }
                    $row = $rows[0]
                    $resource = ("$($row.connectorid)").TrimEnd('/').Split('/')[-1]
                    if ($row._customconnectorid_value -and $Connector.Properties.xrmConnectorId) {
                        if ($row._customconnectorid_value -ne $Connector.Properties.xrmConnectorId) { continue }
                    }
                    elseif ($resource -ne $Connector.Name) { continue }
                    $found++
                    "[INFO] Agent reference $name matches the selected connector (authoring data)."
                    $mode = $action.connectionProperties.mode
                    if ($mode -in 'Invoker','Maker','Embedded') {
                        Write-Check ($mode -eq 'Invoker') "Agent reference $name uses Invoker (observed: $mode)"
                    }
                    else { "[CHECK] Verify Invoker manually for $name; mode missing or unrecognized." }
                    $sso = $action.isSSOSupported
                    if ($null -eq $sso) { $sso = $action.connectionProperties.isSSOSupported }
                    if ("$sso" -in 'true','false') { Write-Check ("$sso" -eq 'true') "Agent reference $name has isSSOSupported=true" }
                    else { "[CHECK] No explicit isSSOSupported flag for $name. Inspect the stored connector copy." }
                    if ($publication.publishedon -and $component.modifiedon -and
                        [DateTimeOffset]$component.modifiedon -gt [DateTimeOffset]$publication.publishedon) {
                        "[CHECK] Component using $name changed after last publication. Compare the draft and published agent."
                    }
                }
            }
        }
        if (-not $found) { '[CHECK] No readable action matched this connector. Verify the agent, connector version, connection reference and Invoker manually.' }
    }
    catch [InvalidOperationException] { "[CHECK] Agent reference checks incomplete. $($_.Exception.Message) Verify Dataverse read privileges on Agent, Agent Component and Connection Reference." }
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

try {
    Write-Stage 1 'Signing in to Power Apps'
    $tokens.PowerApps = Get-ResourceToken 'https://service.powerapps.com/'

    Write-Stage 2 'Finding the custom connector and reading its API definition'
    $connector = Get-SearchConnector -Name $ConnectorName -Display $DisplayName

    Write-Stage 3 'Resolving connector settings and checking OBO authentication'
    if ($connector.IsSolution -or $connector.UsesVariables -or $BotId) { Connect-Dataverse }
    $dataverseRoot = if ($tokens.Dataverse) { "https://$($tokens.DataverseHost)/api/data/v9.2" }
    $settings = Resolve-ConnectorConfiguration $connector $dataverseRoot
    Test-ConnectorDefinition $connector $settings

    Write-Stage 4 'Checking the affected user''s connector access'
    Test-ConnectorAccess $connector $dataverseRoot

    Write-Stage 5 'Looking up the affected user''s connections'
    Write-UserConnectionReport $connector.Name

    if ($BotId) {
        Write-Stage 6 'Reading the Copilot Studio agent consent and connector references'
        Test-AgentConsent $BotId
        Test-AgentReference -AgentId $BotId -Connector $connector -Root $dataverseRoot
    }
    else { '[CHECK] Supply -BotId to check agent connector consent bypass and Invoker.' }
    '[CHECK] Verify the browser-stored isSSOSupported=true and the affected user''s test-pane (pva-studio) binding.'

    Write-Stage $stageCount 'Checking Entra application settings and delegated consent'
    Test-EntraConfiguration $settings
}
finally {
    $runTimer.Stop()
    Write-Progress -Id 1 -Activity $activity -Completed
}

"[INFO] Automated checks: $($checks.Passed) passed, $($checks.Failed) failed. Elapsed: $($runTimer.Elapsed.ToString('hh\:mm\:ss')). Review [CHECK] items separately."
if ($checks.Failed) { exit 1 }
exit 0
