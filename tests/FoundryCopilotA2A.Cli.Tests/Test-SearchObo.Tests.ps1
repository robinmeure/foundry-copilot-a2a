Describe 'Standalone Search OBO diagnostic' {
    $diagnostic = Join-Path $PSScriptRoot '..\..\src\FoundryCopilotA2A.Cli\Test-SearchObo.ps1'
    $options = @{
        TenantId = [guid]::NewGuid()
        AdminClientId = [guid]::NewGuid()
        EnvironmentId = [guid]::NewGuid()
        UserId = [guid]::NewGuid()
        DisplayName = 'Test Search'
    }
    $connectorClient = [guid]::NewGuid()
    $apiClient = [guid]::NewGuid()

    # Simulate a browser returning to the real loopback listener. No external requests.
    function Start-Process([string]$FilePath) {
        $redirect = [uri]::UnescapeDataString([regex]::Match($FilePath, 'redirect_uri=([^&]+)').Groups[1].Value)
        if ($redirect -notmatch '^http://localhost:\d+/$') { throw 'Unexpected redirect' }
        $state = [regex]::Match($FilePath, 'state=([^&]+)').Groups[1].Value
        $browser = New-Object Net.WebClient
        $browser.Proxy = $null
        $null = $browser.DownloadStringTaskAsync("${redirect}?state=$state&code=fixture")
    }

    function Invoke-RestMethod {
        [CmdletBinding()]
        param([uri]$Uri, $Headers, $Method, $Body, $ContentType, $TimeoutSec, $MaximumRedirection, [switch]$UseBasicParsing)
        if ($Uri.Host -eq 'login.microsoftonline.com' -and $Method -eq 'Post' -and $Body.code -eq 'fixture') {
            return @{ access_token = 'fixture' }
        }
        if ($Method -ne 'Get') { throw 'Unexpected write' }
        switch ($Uri.AbsolutePath) {
            '/providers/Microsoft.PowerApps/apis' {
                return @{ value = @(@{ name = 'shared_test'; properties = @{ isCustomApi = $true; displayName = 'Test Search' } }) }
            }
            '/providers/Microsoft.PowerApps/apis/shared_test' {
                return @{ properties = @{
                    displayName = 'Test Search'
                    apiDefinitions = @{ originalSwaggerUrl = 'https://fixture.blob.core.windows.net/swagger' }
                    connectionParameters = @{ token = @{ oAuthSettings = @{
                        identityProvider = 'aad'; clientId = "$connectorClient"; redirectUrl = 'https://example.org/redirect'
                        scopes = @("api://$apiClient/access_as_user")
                        customParameters = @{ enableOnbehalfOfLogin = @{ value = 'true' } }
                    } } }
                } }
            }
            '/swagger' {
                if ($Headers.Authorization) { throw 'Unexpected authorization header on definition download' }
                return '{"paths":{"/search":{"get":{"operationId":"SearchDocuments"}}},"securityDefinitions":{"oauth":{}}}'
            }
            '/providers/Microsoft.PowerApps/apis/shared_test/permissions' { return @{ value = @() } }
            "/providers/Microsoft.PowerApps/scopes/admin/environments/$($options.EnvironmentId)/connections" {
                return @{ nextLink = $nextPage; value = @(
                    @{ properties = @{ createdBy = @{ id = 'maker' }; apiId = '/apis/shared_test'; createdTime = 'wrong-user' } }
                    @{ properties = @{ createdBy = @{ id = "$($options.UserId)" }; apiId = '/apis/shared_test2'; createdTime = 'wrong-version' } }
                ) }
            }
            '/next' {
                return @{ value = @(@{ properties = @{
                    createdBy = @{ id = "$($options.UserId)" }; apiId = '/apis/shared_test'; createdTime = 'first-use'
                    statuses = @(@{ status = 'Connected' })
                } }) }
            }
            "/v1.0/applications(appId='$connectorClient')" {
                return @{
                    identifierUris = @("api://$connectorClient")
                    web = @{ redirectUris = @('https://example.org/redirect') }
                    api = @{
                        oauth2PermissionScopes = @(@{ isEnabled = $true; value = 'access_as_user'; id = 'scope' })
                        preAuthorizedApplications = @(@{ appId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'; delegatedPermissionIds = @('scope') })
                    }
                }
            }
            "/v1.0/servicePrincipals(appId='$connectorClient')" { return @{ id = 'client' } }
            "/v1.0/servicePrincipals(appId='$apiClient')" { return @{ id = 'resource' } }
            '/v1.0/servicePrincipals/client/oauth2PermissionGrants' {
                return @{ value = @(@{ consentType = $consent; resourceId = 'resource'; scope = 'read access_as_user' }) }
            }
            default { throw "Unexpected endpoint: $($Uri.AbsolutePath)" }
        }
    }

    It 'finds the correct user and version across pages without reporting unrelated connections' {
        $nextPage = 'https://api.powerapps.com/next'
        $consent = 'AllPrincipals'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 0
        $report | Should Match 'first-use; statuses: Connected'
        $report | Should Not Match 'wrong-|fixture'
        $report | Should Match '\[PASS\] AllPrincipals'
    }

    It 'rejects individual consent as evidence of tenant consent' {
        $nextPage = $null
        $consent = 'Principal'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[FAIL\] AllPrincipals'
        $report | Should Match 'No matching user connection'
    }

    It 'rejects a cross-service pagination link' {
        $nextPage = 'https://graph.microsoft.com/next'
        { & $diagnostic @options } | Should Throw 'Unexpected endpoint'
    }
}
