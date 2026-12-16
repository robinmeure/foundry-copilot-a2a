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

.PARAMETER AgentYamlPath
Local UTF-8 Copilot Studio agent YAML export. Requires -BotId. Supply the
full export with cdsBotId, components, connectionReferences and connectorDefinitions,
not a single topic. Checks the task action, reference, Invoker and stored SSO flag.
The script does not download the export. No additional API permission reads this file.

.PARAMETER SnapshotPath
Local UTF-8 dialog.json from a single pva-studio test. Requires -AgentYamlPath.
In the Copilot Studio test pane use More > Save snapshot and extract dialog.json.
Reading this file requires no additional API permission.
For -WatchFirstUse specify a new path and save the snapshot there during the test.

.PARAMETER WatchFirstUse
Monitor a user with no existing connection. Wait for the prompt before asking
one question. Do not create a connection or click Retry. Requires -SnapshotPath.

.PARAMETER TimeoutSeconds
First-use observation window, 10-900 seconds (default 120).

.PARAMETER CheckSignInLogs
Read interactive and non-interactive Graph beta sign-ins around the snapshot or
live test. Compare the silent OBO chain with interactive fallback. Requires
delegated Microsoft Graph AuditLog.Read.All, sign-in log reader rights and
appropriate Entra licensing. Requires -BotId, -AgentYamlPath and -SnapshotPath.
See NOTES for optional Conditional Access permissions. Advisory only.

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
  2  Requested first-use test was inconclusive (no automated failures).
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

.EXAMPLE
.\Test-SearchObo.ps1 -TenantId $tenant -AdminClientId $app -EnvironmentId $envId -UserId $user -ConnectorName 'shared_example_search' -BotId $bot -AgentYamlPath .\agent.yml -SnapshotPath .\dialog.json -CheckSignInLogs

Correlates a saved test-pane conversation with the affected user's Entra sign-ins
within five minutes either side of the first matching action. Export both files
before running. Keep them private: snapshots may contain returned documents.

.NOTES
Requires Windows PowerShell 5.1 or PowerShell 7 on Windows, a browser and network access.
No SDK, Azure CLI, external module or client secret is required.

Use a dedicated diagnostic public client (-AdminClientId), not the connector
OAuth app or the backend API app. Register http://localhost as a mobile and
desktop redirect. In Entra ID > App registrations > diagnostic app > API permissions
> Add a permission, choose Delegated permissions, not Application permissions.
Have a tenant administrator grant consent for the checks you need:
  PowerApps Service > User             Connector metadata and connection inventory.
  Microsoft Graph > Directory.Read.All Application, service principal and grant checks.
  Dynamics CRM > user_impersonation    Solution connectors, variables or -BotId.
  Power Platform API > CopilotStudio.AdminActions.Invoke  Only when using -BotId.
  Microsoft Graph > AuditLog.Read.All  Sign-in events for -CheckSignInLogs.
  Microsoft Graph > Policy.Read.ConditionalAccess  Optional applied policy counts.
    Policy.Read.All is a broader alternative; both are not required.

For sign-ins, the operator needs Reports Reader or another supported role and
appropriate Entra licensing. Applied policy details also require a role such
as Security Reader. The script uses Microsoft Graph .default; start a new run
after consent to request a fresh token. No Search API permission is required.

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
    [string]$AgentYamlPath,
    [string]$SnapshotPath,
    [switch]$WatchFirstUse,
    [ValidateRange(10,900)][int]$TimeoutSeconds = 120,
    [switch]$CheckSignInLogs,
    [Parameter(Mandatory, ParameterSetName = 'Display')][ValidateNotNullOrEmpty()][string]$DisplayName,
    [Parameter(Mandatory, ParameterSetName = 'Name')][ValidatePattern('^shared_[A-Za-z0-9._-]{1,200}$')][string]$ConnectorName
)

$ErrorActionPreference = 'Stop'
if ($AgentYamlPath -and -not $BotId) { throw '-AgentYamlPath requires -BotId.' }
if ($SnapshotPath -and -not $AgentYamlPath) { throw '-SnapshotPath requires -AgentYamlPath.' }
if (($WatchFirstUse -or $CheckSignInLogs) -and -not $SnapshotPath) { throw 'Specify -SnapshotPath for runtime checks.' }
if ($WatchFirstUse -and (Test-Path -LiteralPath $SnapshotPath)) { throw 'Use a new snapshot path for each first-use test.' }
$evidence = @{ Verified = $false }
$authority = "https://login.microsoftonline.com/$TenantId/oauth2/v2.0"
$powerAppsRoot = 'https://api.powerapps.com/providers/Microsoft.PowerApps'
$graphRoot = 'https://graph.microsoft.com/v1.0'
$environmentFilter = [uri]::EscapeDataString("environment eq '$EnvironmentId'")
$connectorQuery = "?api-version=2016-11-01&`$filter=$environmentFilter"
$azureApiConnectionsId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'
$copilotStudioId = '96ff4394-9197-43aa-b393-6a41652e21f8'
$powerPlatformApiId = '8578e004-a5c6-46e7-913e-12f58912df43'
$connectorManagementId = '59534ab2-0027-4a45-b9ec-61d1b6b871c9'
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
    $evidence.ResourceAppId = $apiSp.appId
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

function Get-UserConnection([string]$Name) {
    $url = "$powerAppsRoot/scopes/admin/environments/$EnvironmentId/connections?api-version=2016-11-01"
    Get-ApiCollection -Url $url -Service PowerApps -Label 'user connections' |
        Where-Object {
            $_.properties.createdBy.id -eq $affectedUserId -and
            ([string]$_.properties.apiId).Split('/')[-1] -eq $Name
        }
}

function Write-UserConnectionReport([string]$Name) {
    $connections = @(Get-UserConnection $Name)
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
        if ($lines[$i] -notmatch '^(\s*)(?:- )?kind:\s*InvokeConnector(?:Task)?Action\s*$') { continue }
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

# Read only plain scalar fields in the designer export, not arbitrary YAML.
function Get-ExportField([string]$Block, [string]$Field) {
    $values = [regex]::Matches($Block, "(?m)^ *(?:- )?${Field}: +['`"]?([a-zA-Z0-9_./-]+)['`"]? *\r?$")
    if ($values.Count -eq 1) { $values[0].Groups[1].Value }
}

function Test-AgentExport($Connector) {
    $yaml = (Get-Content -LiteralPath $AgentYamlPath -Raw -Encoding UTF8).TrimStart([char]0x200b)
    if ((Get-ExportField $yaml 'cdsBotId') -ne "$BotId") { throw 'Agent YAML bot ID missing or different from -BotId.' }
    $sections = [regex]::Split($yaml, '(?m)^(?:components|connectionReferences|connectorDefinitions):\s*$')
    if ($sections.Count -lt 4) { throw 'Expected components, connectionReferences and connectorDefinitions in the agent export.' }
    $refs = @{}
    foreach ($block in ($sections[2] -split '(?m)(?=^  - )')) {
        $name = Get-ExportField $block 'connectionReferenceLogicalName'
        if ($name -and (Get-ExportField $block 'connectorId') -eq "/providers/Microsoft.PowerApps/apis/$($Connector.Name)") {
            $refs[$name] = $true
        }
    }
    $evidence.Tasks = @()
    foreach ($block in ($sections[1] -split '(?m)(?=^  - )')) {
        $schema = Get-ExportField $block 'schemaName'
        if (-not $schema -or $block -notmatch '(?m)^ +kind: InvokeConnectorTaskAction\s*$') { continue }
        $reference = Get-ExportField $block 'connectionReference'
        if (-not $reference -or -not $refs.ContainsKey($reference)) { continue }
        $evidence.Tasks += $schema
        Write-Check ((Get-ExportField $block 'mode') -eq 'Invoker') 'Exported task uses Invoker'
    }
    Write-Check ($evidence.Tasks.Count -gt 0) "Exported task references $($Connector.Name)"
    $definitions = @($sections[3] -split '(?m)(?=^  - )' | Where-Object {
        (Get-ExportField $_ 'connectorId') -eq "/providers/Microsoft.PowerApps/apis/$($Connector.Name)"
    })
    if ($definitions.Count -eq 1 -and (Get-ExportField $definitions[0] 'isSSOSupported') -in 'true','false') {
        $evidence.Sso = (Get-ExportField $definitions[0] 'isSSOSupported') -eq 'true'
        Write-Check $evidence.Sso 'Exported connector definition has isSSOSupported=true'
    }
    else { '[CHECK] Cannot determine SSO from this connector definition.' }
}

function Test-TurnSnapshot {
    try {
        $raw = (Get-Content -LiteralPath $SnapshotPath -Encoding UTF8 -Raw).TrimStart([char]0x200b)
        $snapshot = ConvertFrom-Json -InputObject $raw -ErrorAction Stop
    }
    catch [ArgumentException] { throw 'Invalid snapshot JSON. Use the original dialog.json, not formatted chat text.' }
    $events = @($snapshot.activities | Where-Object { $_.channelId -eq 'pva-studio' -and $_.timestamp })
    $steps = @($events | Where-Object {
        $_.name -eq 'DynamicPlanStepTriggered' -and $_.value.taskDialogId -in $evidence.Tasks -and
        $_.recipient.aadObjectId -eq $affectedUserId -and $_.from.id -like "*$BotId*" -and
        $_.value.stepId -and $_.value.planIdentifier
    })
    if (-not $steps.Count) {
        '[CHECK] No matching test-pane step for this user, bot and exported task.'
        return
    }
    $start = [DateTimeOffset]$steps[0].timestamp
    $end = [DateTimeOffset]$events[-1].timestamp
    if ($WatchFirstUse -and ($start -lt $evidence.Start -or $end -gt $evidence.End)) {
        '[CHECK] Snapshot is outside the observation window.'
        return
    }
    "[INFO] First matching action: $($start.UtcDateTime.ToString('u')); channel pva-studio."
    $evidence.Anchor = $start
    $cards = @($events | Where-Object {
        $_.name -match '^connectors/.*(card|consent|auth)' -or
        $_.attachments.contentType -match 'microsoft.card.(oauth|signin)' -or
        $_.attachments.content.actions.type -contains 'Action.Signin'
    })
    foreach ($card in $cards) {
        $kind = if ($card.name -eq 'connectors/connectionManagerCard') { 'Connection manager' } else { 'Connector consent or sign-in' }
        Write-Check $false "$kind card at $(([DateTimeOffset]$card.timestamp).UtcDateTime.ToString('u')); not silent"
    }
    $completed = 0
    foreach ($step in $steps) {
        $finished = @($events | Where-Object {
            $_.name -eq 'DynamicPlanStepFinished' -and $_.value.stepId -eq $step.value.stepId -and
            $_.recipient.aadObjectId -eq $affectedUserId -and $_.from.id -like "*$BotId*" -and
            $_.value.planIdentifier -eq $step.value.planIdentifier -and $_.value.taskDialogId -eq $step.value.taskDialogId -and
            $_.value.state -eq 'completed' -and [DateTimeOffset]$_.timestamp -ge [DateTimeOffset]$step.timestamp
        })
        if ($finished.Count -ne 1 -or $finished[0].value.observation.value -isnot [array]) {
            '[CHECK] No matching completed action with a Search value array.'
            continue
        }
        $count = $finished[0].value.observation.value.Count
        "[INFO] Search action completed at $(([DateTimeOffset]$finished[0].timestamp).UtcDateTime.ToString('u')); $count document(s)."
        if ($count -gt 0) { $completed++ }
        else { '[CHECK] Use a test query known to return documents.' }
    }
    $evidence.SilentTurn = -not $cards.Count -and $completed -eq $steps.Count
    if ($evidence.SilentTurn) { '[INFO] Search completed without a recognized prompt. Snapshot alone cannot prove first use.' }
}

function Watch-FirstUse($Connector, [int]$Seconds) {
    if (-not $evidence.Tasks.Count -or -not $evidence.Sso -or $checks.Failed) {
        '[CHECK] First-use test skipped: resolve export or configuration checks first.'
        return
    }
    if (@(Get-UserConnection $Connector.Name).Count) {
        '[CHECK] Existing connection: use another unconnected user. Never delete a connection to retest.'
        return
    }
    $evidence.Start = [DateTimeOffset]::UtcNow
    $evidence.Anchor = $evidence.Start
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $readSnapshot = $false
    "[WAIT] Baseline empty at $($evidence.Start.UtcDateTime.ToString('u')). Ask one test-pane question now. Do not click Create or Retry. Save dialog.json to the specified path within $Seconds seconds."
    do {
        $rows = @(Get-UserConnection $Connector.Name)
        $evidence.End = [DateTimeOffset]::UtcNow
        $connected = $rows.Count -eq 1 -and $rows[0].properties.createdTime -and
            [DateTimeOffset]$rows[0].properties.createdTime -ge $evidence.Start -and
            [DateTimeOffset]$rows[0].properties.createdTime -le $evidence.End -and
            $rows[0].properties.statuses.status -contains 'Connected'
        if (Test-Path -LiteralPath $SnapshotPath -PathType Leaf) {
            if (-not $readSnapshot) {
                Test-TurnSnapshot
                $readSnapshot = $true
            }
            if ($connected -or -not $evidence.SilentTurn) { break }
        }
        Start-Sleep -Seconds 3
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    if (-not $readSnapshot) { '[CHECK] No snapshot supplied during the observation window.' }
    if ($connected) { '[INFO] One new connected user-owned connection observed.' }
    elseif ($evidence.SilentTurn) { Write-Check $false 'No unique new Connected user connection verified during the test.' }
    else { '[CHECK] No unique new Connected user connection verified.' }
    if ($connected -and $evidence.SilentTurn) {
        $evidence.Verified = $true
        Write-Check $true 'Silent first-use evidence: new user connection, completed Search results and no recognized prompt.'
    }
}

function Test-SignInSuccess($EventRecord) {
    "$($EventRecord.status.errorCode)" -eq '0' -and $EventRecord.conditionalAccessStatus -ne 'failure'
}

function Write-SignInChain($Settings, $Logs) {
    $client = "$($Settings.ClientId)"
    $api = $evidence.ResourceAppId
    $steps = @(
        @{ Label = 'Copilot Studio -> Power Platform API'; App = $copilotStudioId; Resource = $powerPlatformApiId }
        @{ Label = 'Connector Management -> Azure API Connections'; App = $connectorManagementId; Resource = $azureApiConnectionsId }
        @{ Label = 'Azure API Connections -> Connector OAuth app'; App = $azureApiConnectionsId; Resource = $client }
        @{ Label = 'Connector OAuth app -> Backend API'; App = $client; Resource = $api }
    )
    $firstGap = $null
    $sessions = @{}
    "`nSilent OBO authentication chain (non-interactive)"
    foreach ($step in $steps) {
        if (-not $Logs.ContainsKey('nonInteractiveUser') -or -not $step.Resource) {
            "[CHECK] $($step.Label): logs or resource ID unavailable"
            continue
        }
        $matchesForStep = @($Logs.nonInteractiveUser | Where-Object {
            $_.appId -eq $step.App -and $_.resourceId -eq $step.Resource
        })
        $successes = @($matchesForStep | Where-Object { Test-SignInSuccess $_ })
        if (-not $matchesForStep.Count) {
            "[MISS] $($step.Label)"
            if (-not $firstGap) { $firstGap = $step.Label }
        }
        elseif (-not $successes.Count) { "[CHECK] $($step.Label): no confirmed success" }
        else { "[PASS] $($step.Label)" }

        # Keep the earliest viable event per session. Graph can report adjacent hops in the same second.
        $next = @{}
        foreach ($eventRecord in $successes) {
            $id = $eventRecord.sessionId
            if (-not $id -or -not $eventRecord.createdDateTime) { continue }
            $time = [DateTimeOffset]$eventRecord.createdDateTime
            if ($step -ne $steps[0] -and (-not $sessions.ContainsKey($id) -or $sessions[$id] -gt $time)) { continue }
            if (-not $next.ContainsKey($id) -or $next[$id] -gt $time) { $next[$id] = $time }
        }
        $sessions = $next
    }

    "`nInteractive fallback"
    $fallback = 'Inconclusive'
    if ($api -and $Logs.ContainsKey('interactiveUser')) {
        $interactive = @($Logs.interactiveUser | Where-Object { $_.appId -eq $client -and $_.resourceId -eq $api })
        $signIns = @($interactive | Where-Object { Test-SignInSuccess $_ })
        if (-not $interactive.Count) {
            '[MISS] Interactive connector authentication'
            $fallback = 'Not observed'
        }
        elseif (-not $signIns.Count) { '[CHECK] Interactive connector authentication: no confirmed success' }
        else {
            '[PASS] Interactive connector authentication'
            foreach ($signIn in $signIns) {
                if (-not $signIn.sessionId -or -not $signIn.createdDateTime) { continue }
                if ($Logs.nonInteractiveUser | Where-Object {
                    $_.appId -eq $client -and $_.resourceId -eq $api -and $_.sessionId -eq $signIn.sessionId -and
                    $_.createdDateTime -and [DateTimeOffset]$_.createdDateTime -ge [DateTimeOffset]$signIn.createdDateTime -and
                    (Test-SignInSuccess $_)
                }) { $fallback = 'Interactive then backend authentication in one session'; break }
            }
        }
    }
    else { '[CHECK] Interactive logs or backend resource ID unavailable' }

    $chain = if (-not $api -or -not $Logs.ContainsKey('nonInteractiveUser')) { 'Inconclusive' }
        elseif ($sessions.Count) { 'All four hops observed in order in one session' }
        else { 'No complete single-session sequence confirmed' }
    "`nAssessment (sign-ins alone cannot prove connection creation)"
    "  Non-interactive chain : $chain"
    "  Interactive fallback  : $fallback"
    if ($firstGap) { "  First missing step    : $firstGap" }
    '[INFO] Missing events can reflect caching, aggregation or ingestion delays. Recheck after ingestion.'
}

function Write-SignInReport($Settings) {
    if (-not $evidence.Anchor -or -not $tokens.Graph) { '[CHECK] No matching runtime time or Graph access for sign-in correlation.'; return }
    $from = $evidence.Anchor.UtcDateTime.AddMinutes(-5).ToString('yyyy-MM-ddTHH:mm:ssZ')
    $until = $evidence.Anchor.UtcDateTime.AddMinutes(5).ToString('yyyy-MM-ddTHH:mm:ssZ')
    "[INFO] Entra correlation window $from to $until. Events can arrive late; timing alone does not establish cause."
    $logs = @{}
    foreach ($type in 'nonInteractiveUser','interactiveUser') {
        $filter = [uri]::EscapeDataString("userId eq '$affectedUserId' and createdDateTime ge $from and createdDateTime le $until and signInEventTypes/any(t: t eq '$type')")
        $url = "https://graph.microsoft.com/beta/auditLogs/signIns?`$filter=$filter"
        try {
            $logs[$type] = @(Get-ApiCollection -Url $url -Service Graph -Label 'sign-in logs')
            $events = @($logs[$type] | Where-Object {
                $_.appId -in "$($Settings.ClientId)",$azureApiConnectionsId -or $_.resourceId -in "$($Settings.ClientId)",$azureApiConnectionsId -or
                    ($_.appId -eq $copilotStudioId -and $_.resourceId -eq $powerPlatformApiId) -or
                    ($evidence.ResourceAppId -and $_.resourceId -eq $evidence.ResourceAppId)
            })
            if (-not $events.Count) { "[CHECK] No matching $type events visible. Recheck after log ingestion." }
            foreach ($signIn in ($events | Sort-Object createdDateTime)) {
                $level = if (Test-SignInSuccess $signIn) { 'INFO' } else { 'CHECK' }
                $app = if ($signIn.appId -eq $azureApiConnectionsId) { 'Azure API Connections' }
                    elseif ($signIn.appId -eq $copilotStudioId) { 'Copilot Studio' }
                    elseif ($signIn.appId -eq $connectorManagementId) { 'Connector Management' }
                    elseif ($signIn.appId -eq "$($Settings.ClientId)") { 'Connector OAuth client' }
                    else { 'Related resource' }
                $policies = if ($null -eq $signIn.appliedConditionalAccessPolicies) { 'unavailable' } else { $signIn.appliedConditionalAccessPolicies.Count }
                $stamp = if ($signIn.createdDateTime) { ([DateTimeOffset]$signIn.createdDateTime).UtcDateTime.ToString('u') } else { 'time unavailable' }
                "[$level] $type $stamp $app code=$($signIn.status.errorCode) ConditionalAccess=$($signIn.conditionalAccessStatus) appliedPolicies=$policies credential=$($signIn.clientCredentialType)"
            }
        }
        catch [InvalidOperationException] { "[CHECK] $type logs unavailable. Verify AuditLog.Read.All, Reports Reader and licensing. $($_.Exception.Message)" }
    }
    Write-SignInChain $Settings $logs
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
    if ($AgentYamlPath) { Test-AgentExport $connector }
    else { '[CHECK] Verify the browser-stored isSSOSupported=true and the affected user''s test-pane (pva-studio) binding.' }

    Write-Stage $stageCount 'Checking Entra application settings and delegated consent'
    Test-EntraConfiguration $settings
    if ($WatchFirstUse) { Watch-FirstUse $connector $TimeoutSeconds }
    elseif ($SnapshotPath) { Test-TurnSnapshot }
    if ($CheckSignInLogs) { Write-SignInReport $settings }
}
finally {
    $runTimer.Stop()
    Write-Progress -Id 1 -Activity $activity -Completed
}

"[INFO] Automated checks: $($checks.Passed) passed, $($checks.Failed) failed. Elapsed: $($runTimer.Elapsed.ToString('hh\:mm\:ss')). Review [CHECK] items separately."
if ($checks.Failed) { exit 1 }
if ($WatchFirstUse -and -not $evidence.Verified) { exit 2 }
exit 0
