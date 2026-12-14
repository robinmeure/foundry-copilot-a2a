#requires -Version 5.1

<#
.SYNOPSIS
Checks a Copilot Studio Search connector's silent sign-in prerequisites without changing connections.
.DESCRIPTION
Use the diagnostic public client's ID, not the connector OAuth client ID. Register http://localhost
as a desktop redirect and grant PowerApps Service > User and Microsoft Graph > Directory.Read.All
(delegated). Sign in to both browser prompts as the same administrator. UserId is the affected
user's Entra object ID. No SDK, Azure CLI, external module or client secret is required.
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
    [Parameter(Mandatory, ParameterSetName = 'Display')][ValidateNotNullOrEmpty()][string]$DisplayName,
    [Parameter(Mandatory, ParameterSetName = 'Name')][ValidatePattern('^shared_[A-Za-z0-9._-]{1,200}$')][string]$ConnectorName
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$failed = $false

function Write-Check([bool]$Passed, [string]$Label) {
    if ($Passed) { "[PASS] $Label" }
    else {
        $script:failed = $true
        "[FAIL] $Label"
    }
}

function ConvertTo-Base64Url([byte[]]$Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Get-InteractiveToken([string]$Resource) {
    # Authorization code + PKCE. Each resource gets its own sign-in; no refresh tokens or cache.
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    $sha = [Security.Cryptography.SHA256]::Create()
    $listener = New-Object System.Net.HttpListener
    try {
        $bytes = New-Object byte[] 32
        $random.GetBytes($bytes)
        $verifier = ConvertTo-Base64Url $bytes
        $challenge = ConvertTo-Base64Url ($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))
        $random.GetBytes($bytes)
        $state = ConvertTo-Base64Url $bytes
        $redirect = "http://localhost:$(Get-Random -Minimum 49152 -Maximum 65536)/"
        $listener.Prefixes.Add($redirect)
        $listener.Start()
        $authority = "https://login.microsoftonline.com/$TenantId/oauth2/v2.0"
        $scope = "$Resource/.default"
        $url = "$authority/authorize?client_id=$AdminClientId&response_type=code&response_mode=query" +
            "&redirect_uri=$([uri]::EscapeDataString($redirect))&scope=$([uri]::EscapeDataString($scope))" +
            "&state=$state&code_challenge=$challenge&code_challenge_method=S256&prompt=select_account"
        Write-Host "Sign in as the same administrator for $Resource in your browser."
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
            throw "Browser sign-in failed for $Resource. $reason Check app permissions and sign-in logs."
        }
    }
    finally {
        $listener.Close()
        $random.Dispose()
        $sha.Dispose()
    }
    $body = @{
        client_id = $AdminClientId.ToString()
        grant_type = 'authorization_code'
        code = $query['code']
        code_verifier = $verifier
        redirect_uri = $redirect
        scope = $scope
    }
    try {
        $result = Invoke-RestMethod -UseBasicParsing -Method Post -Uri "$authority/token" -Body $body `
            -ContentType 'application/x-www-form-urlencoded' -MaximumRedirection 0 -TimeoutSec 60 -Verbose:$false
    }
    catch {
        $reason = [regex]::Match([string]$_.ErrorDetails.Message, 'AADSTS\d+').Value
        throw "Token request failed for $Resource. $reason Check the desktop redirect and delegated permissions."
    }
    if (-not $result.access_token) { throw "No access token returned for $Resource." }
    $result.access_token
}

function Get-Metadata([uri]$Uri, [string]$Service, [string]$Label) {
    $headers = @{}
    $allowed = switch ($Service) {
        'PowerApps' {
            $headers['Authorization'] = "Bearer $powerToken"
            $headers['x-ms-origin'] = 'paconn-cli'
            $Uri.Host -eq 'api.powerapps.com'
        }
        'Graph' {
            $headers['Authorization'] = "Bearer $graphToken"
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
        throw "Unable to read $Label ($Service $status). Check network access and administrator permissions."
    }
}

function Get-Items([string]$Url, [string]$Service, [string]$Label) {
    do {
        $page = Get-Metadata $Url $Service $Label
        if ($null -eq $page.value) { throw "Missing collection in $Label response." }
        $page.value
        $next = $page.'@odata.nextLink'
        if (-not $next) { $next = $page.nextLink }
        if ($next -and $next -eq $Url) { throw "Repeated page in $Label." }
        $Url = $next
    } while ($Url)
}

$root = 'https://api.powerapps.com/providers/Microsoft.PowerApps'
$filter = [uri]::EscapeDataString("environment eq '$EnvironmentId'")
$query = "?api-version=2016-11-01&`$filter=$filter"
$powerToken = Get-InteractiveToken 'https://service.powerapps.com/'
if ($PSCmdlet.ParameterSetName -eq 'Display') {
    $connectors = @(Get-Items "$root/apis$query" PowerApps 'custom connectors' | Where-Object {
        $_.properties.isCustomApi -eq $true -and $_.properties.displayName -eq $DisplayName
    })
    if ($connectors.Count -ne 1) {
        throw "Found $($connectors.Count) matching connectors. Check the environment or specify -ConnectorName shared_... instead."
    }
    $ConnectorName = $connectors[0].name
}
$url = "$root/apis/$ConnectorName"
$properties = (Get-Metadata "$url$query" PowerApps 'connector settings').properties
if (-not $properties.apiDefinitions.originalSwaggerUrl) { throw 'Missing authored connector definition URL.' }
$swagger = Get-Metadata $properties.apiDefinitions.originalSwaggerUrl Definition 'authored connector definition'
if ($swagger -is [string]) { $swagger = $swagger | ConvertFrom-Json }
$oauth = $properties.connectionParameters.token.oAuthSettings
"[INFO] $($properties.displayName) -> $($swagger.host)$($swagger.basePath)"
Write-Check ($swagger.paths.'/search'.get.operationId -ceq 'SearchDocuments') 'SearchDocuments GET /search'
Write-Check ($null -ne $swagger.securityDefinitions -and @($swagger.securityDefinitions.PSObject.Properties.Name).Count -eq 1 -and
    -not $properties.connectionParameterSets.values -and $oauth.identityProvider -eq 'aad') 'Single Entra authentication definition'
Write-Check ([string]$oauth.customParameters.enableOnbehalfOfLogin.value -eq 'true') 'On-behalf-of login enabled'

if ($properties.almMode -eq 'Solution') {
    '[CHECK] Verify Dataverse ReadAccess on this solution connector.'
}
else {
    $direct = Get-Items "$url/permissions$query" PowerApps 'connector permissions' | Where-Object {
        $_.properties.principal.id -eq $UserId.ToString() -and $_.properties.roleName -in 'CanView','CanEdit','Owner'
    }
    if ($direct) { '[PASS] Direct connector access' }
    else { '[CHECK] No direct grant found. Check group or inherited access to this connector.' }
}

$connections = @(Get-Items "$root/scopes/admin/environments/$EnvironmentId/connections?api-version=2016-11-01" PowerApps 'user connections' |
    Where-Object {
        $_.properties.createdBy.id -eq $UserId.ToString() -and
        ([string]$_.properties.apiId).Split('/')[-1] -eq $ConnectorName
    })
if (-not $connections.Count) { '[INFO] No matching user connection found.' }
foreach ($connection in $connections) {
    $p = $connection.properties
    "[INFO] User connection created $($p.createdTime); statuses: $($p.statuses.status -join ', ')"
}

if (-not $oauth.clientId) { throw 'Missing connector OAuth client ID.' }
$client = [guid]$oauth.clientId
$graphToken = Get-InteractiveToken 'https://graph.microsoft.com'
$graph = 'https://graph.microsoft.com/v1.0'
$app = Get-Metadata "$graph/applications(appId='$client')?`$select=identifierUris,api,web" Graph 'connector application'
$scope = $app.api.oauth2PermissionScopes | Where-Object { $_.isEnabled -and $_.value -ceq 'access_as_user' }
$preauthorized = $app.api.preAuthorizedApplications | Where-Object {
    $_.appId -eq 'fe053c5f-3692-4f14-aef2-ee34fc081cae' -and $_.delegatedPermissionIds -contains $scope.id
}
Write-Check ($app.identifierUris -contains "api://$client" -and $scope -and $preauthorized) 'Entra OBO client and Azure API Connections preauthorization'
Write-Check ($oauth.redirectUrl -and $app.web.redirectUris -ccontains $oauth.redirectUrl) 'Connector callback registered on client'
$apiScopes = @($oauth.scopes | Where-Object { $_ -cmatch '^api://[a-fA-F0-9-]{36}/access_as_user$' })
if ($apiScopes.Count -eq 1) {
    $api = [guid]([uri]$apiScopes[0]).Host
    $clientSp = Get-Metadata "$graph/servicePrincipals(appId='$client')?`$select=id" Graph 'client service principal'
    $apiSp = Get-Metadata "$graph/servicePrincipals(appId='$api')?`$select=id" Graph 'Search API service principal'
    if (-not $clientSp.id -or -not $apiSp.id) { throw 'Missing service principal ID.' }
    $grant = Get-Items "$graph/servicePrincipals/$($clientSp.id)/oauth2PermissionGrants" Graph 'delegated grants' |
        Where-Object {
            $_.consentType -eq 'AllPrincipals' -and $_.resourceId -eq $apiSp.id -and
            ($_.scope -split '\s+') -ccontains 'access_as_user'
        }
    Write-Check ([bool]$grant) 'AllPrincipals access_as_user grant for the Search API'
}
else { '[CHECK] Verify delegated consent manually; expected one api://<guid>/access_as_user scope.' }
'[CHECK] Verify Invoker, stored isSSOSupported=true, agent consent bypass and test-pane (pva-studio) binding.'
if ($failed) { exit 1 }
exit 0
