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
    $solutionId = [guid]::NewGuid()
    $bot = [guid]::NewGuid()
    $clientSetting = "$connectorClient"
    $scopeSetting = "api://$apiClient/access_as_user"
    $variableType = 100000000
    $variableValue = "$connectorClient"
    $solution = $false
    $access = 'ReadAccess, WriteAccess'
    $bypass = $true
    $grantedScopes = 'read access_as_user'
    BeforeEach {
        $auth = @{ prompts = 0; scopes = @(); requireInteraction = $false; rotation = 0 }
        $componentText = ''
        $passwordDates = @()
        $denyAgent = $false
        $runtime = @{ polls = 0; simulate = $false; logs = 0; denied = $false }
        $runtimeArgs = @{ BotId = $bot; AgentYamlPath = "$TestDrive\agent.yml"; SnapshotPath = "$TestDrive\$([guid]::NewGuid()).json" }
    }

    function New-RuntimeFixture {
        @"
entity:
  cdsBotId: $bot
components:
  - kind: DialogComponent
    schemaName: demo.action.SearchDocuments
    dialog:
      action:
        kind: InvokeConnectorTaskAction
        connectionReference: docs_ref
        connectionProperties:
          mode: Invoker
        operationId: SearchDocuments
connectionReferences:
  - version: 1
    connectorId: /providers/Microsoft.PowerApps/apis/shared_test
    connectionReferenceLogicalName: docs_ref
connectorDefinitions:
  - connectorId: /providers/Microsoft.PowerApps/apis/shared_test2
    isSSOSupported: false
  - connectorId: /providers/Microsoft.PowerApps/apis/shared_test
    isSSOSupported: true
"@ | Set-Content -LiteralPath $runtimeArgs.AgentYamlPath -Encoding UTF8
    }

    function New-TurnFixture([switch]$Prompt) {
        $time = [DateTimeOffset]::UtcNow.ToString('o')
        $activities = foreach ($name in 'DynamicPlanStepTriggered','connectors/connectionManagerCard','DynamicPlanStepFinished') {
            if (-not $Prompt -and $name -like 'connectors/*') { continue }
            @{
                timestamp = $time; channelId = 'pva-studio'; name = $name
                from = @{ id = "bot-$bot" }; recipient = @{ aadObjectId = "$($options.UserId)" }
                value = @{
                    planIdentifier = 'plan'; stepId = 'step'; taskDialogId = 'demo.action.SearchDocuments'
                    state = 'completed'; observation = @{ value = @(@{ content = 'private document' }) }
                }
            }
        }
        @{ activities = $activities } | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $runtimeArgs.SnapshotPath -Encoding UTF8
    }

    # Simulate a browser returning to the real loopback listener. No external requests.
    function Start-Process([string]$FilePath) {
        $auth.prompts++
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
        if ($Uri.Host -eq 'login.microsoftonline.com' -and $Method -eq 'Post') {
            if ($Body.grant_type -eq 'refresh_token') {
                if ($Body.refresh_token -ne "fixture-$($auth.rotation)") { throw 'Wrong refresh token' }
                if ($auth.requireInteraction) {
                    $auth.requireInteraction = $false
                    $PSCmdlet.ThrowTerminatingError([Management.Automation.ErrorRecord]::new(
                        [InvalidOperationException]::new('{"error":"interaction_required"}'),
                        'InvalidGrant', 'AuthenticationError', $null))
                }
            }
            elseif ($Body.code -ne 'fixture') { throw 'Invalid authorization code' }
            $auth.scopes += $Body.scope
            $auth.rotation++
            return @{ access_token = 'fixture'; refresh_token = "fixture-$($auth.rotation)" }
        }
        if ($Method -ne 'Get') { throw 'Unexpected write' }
        switch ($Uri.AbsolutePath) {
            '/providers/Microsoft.PowerApps/apis' {
                return @{ value = @(@{ name = 'shared_test'; properties = @{ isCustomApi = $true; displayName = 'Test Search' } }) }
            }
            '/providers/Microsoft.PowerApps/apis/shared_test' {
                return @{ properties = @{
                    displayName = 'Test Search'
                    almMode = $(if ($solution) { 'Solution' } else { 'Environment' })
                    xrmConnectorId = "$solutionId"
                    apiDefinitions = @{ originalSwaggerUrl = 'https://fixture.blob.core.windows.net/swagger' }
                    connectionParameters = @{ token = @{ oAuthSettings = @{
                        identityProvider = 'aad'; clientId = $clientSetting; redirectUrl = 'https://example.org/redirect'
                        scopes = @($scopeSetting)
                        customParameters = @{ enableOnbehalfOfLogin = @{ value = 'true' } }
                    } } }
                } }
            }
            '/swagger' {
                if ($Headers.Authorization) { throw 'Unexpected authorization header on definition download' }
                if ($solution) {
                    return '{"paths":{"/documents":{"post":{"operationId":"QueryDocs"}}},"securityDefinitions":{"oauth":{}}}'
                }
                return '{"paths":{"/search":{"get":{"operationId":"SearchDocuments"}}},"securityDefinitions":{"oauth":{}}}'
            }
            '/providers/Microsoft.PowerApps/apis/shared_test/permissions' { return @{ value = @() } }
            "/providers/Microsoft.BusinessAppPlatform/environments/$($options.EnvironmentId)" {
                return @{ properties = @{ linkedEnvironmentMetadata = @{ instanceUrl = 'https://test.crm.dynamics.com/' } } }
            }
            '/api/data/v9.2/environmentvariabledefinitions' {
                return @{ value = @(@{ type = $variableType }) }
            }
            "/api/data/v9.2/RetrieveEnvironmentVariableValue(DefinitionSchemaName='test_Client')" {
                return @{ Value = $variableValue }
            }
            "/api/data/v9.2/RetrieveEnvironmentVariableValue(DefinitionSchemaName='test_Resource')" {
                return @{ Value = "api://$apiClient" }
            }
            '/api/data/v9.2/systemusers' {
                return @{ value = @(@{ systemuserid = "$($options.UserId)" }) }
            }
            "/api/data/v9.2/systemusers($($options.UserId))/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)" {
                if ([uri]::UnescapeDataString($Uri.Query) -notlike "*connectors($solutionId)*") { throw 'Wrong connector' }
                return @{ AccessRights = $access }
            }
            "/copilotstudio/environments/$($options.EnvironmentId)/bots/$bot/api/connectorConsentBypass" {
                if ($denyAgent) {
                    $exception = [InvalidOperationException]::new('private error')
                    $exception | Add-Member NoteProperty Response @{ StatusCode = [Net.HttpStatusCode]::Forbidden }
                    throw $exception
                }
                return @{ adminConsentBypass = $bypass }
            }
            "/api/data/v9.2/bots($bot)" { return @{ publishedon = '2025-01-01T00:00:00Z' } }
            '/api/data/v9.2/botcomponents' {
                if ([uri]::UnescapeDataString($Uri.Query) -notlike "*_parentbotid_value eq $bot*") { throw 'Wrong bot' }
                return @{ value = @(@{ data = $componentText; modifiedon = '2025-01-02T00:00:00Z' }) }
            }
            '/api/data/v9.2/connectionreferences' {
                if ([uri]::UnescapeDataString($Uri.Query) -like "*eq 'docs_ref'*") {
                    return @{ value = @(@{ connectorid = '/apis/shared_test' }) }
                }
                return @{ value = @(@{ connectorid = '/apis/shared_test2' }) }
            }
            '/v1.0/servicePrincipals' {
                if ([uri]::UnescapeDataString($Uri.Query) -notlike '*https://api.example.org*') { throw 'Wrong resource' }
                return @{ value = @(@{ id = 'resource' }) }
            }
            "/providers/Microsoft.PowerApps/scopes/admin/environments/$($options.EnvironmentId)/connections" {
                $runtime.polls++
                if ($runtime.simulate -and $runtime.polls -eq 3) {
                    New-TurnFixture
                    return @{ value = @(@{ properties = @{
                        createdBy = @{ id = "$($options.UserId)" }; apiId = '/apis/shared_test'
                        createdTime = [DateTimeOffset]::UtcNow.ToString('o'); statuses = @(@{ status = 'Connected' })
                    } }) }
                }
                return @{ nextLink = $nextPage; value = @(
                    @{ properties = @{ createdBy = @{ id = 'maker' }; apiId = '/apis/shared_test'; createdTime = 'wrong-user' } }
                    @{ properties = @{ createdBy = @{ id = "$($options.UserId)" }; apiId = '/apis/shared_test2'; createdTime = 'wrong-version' } }
                ) }
            }
            '/beta/auditLogs/signIns' {
                $runtime.logs++
                if ($runtime.denied) { throw 'private error' }
                $query = [uri]::UnescapeDataString($Uri.Query)
                if ($query -notlike "*userId eq '$($options.UserId)'*" -or $query -notmatch 'createdDateTime ge .*createdDateTime le .*signInEventTypes/any') { throw 'Missing filter' }
                if ($runtime.events) {
                    if ($query -match "'nonInteractiveUser'") { return @{ value = $runtime.events } }
                    return @{ value = @($runtime.interactive) }
                }
                return @{ value = @(
                    @{ appId = "$connectorClient"; status = @{ errorCode = 53003 }; conditionalAccessStatus = 'failure' }
                    @{ appId = 'unrelated'; status = @{ errorCode = 99999 } }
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
                    passwordCredentials = $passwordDates
                    requiredResourceAccess = @(@{
                        resourceAppId = "$apiClient"
                        resourceAccess = @(@{ type = 'Scope'; id = 'read-id' }, @{ type = 'Role'; id = 'role-id' })
                    })
                    identifierUris = @("api://$connectorClient")
                    web = @{ redirectUris = @('https://example.org/redirect') }
                    api = @{
                        oauth2PermissionScopes = @(@{ isEnabled = $true; value = 'access_as_user'; id = 'scope' })
                        preAuthorizedApplications = @(@{ appId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'; delegatedPermissionIds = @('scope') })
                    }
                }
            }
            "/v1.0/servicePrincipals(appId='$connectorClient')" { return @{ id = 'client' } }
            "/v1.0/servicePrincipals(appId='$apiClient')" {
                return @{ id = 'resource'; appId = "$apiClient"; accountEnabled = $true
                    oauth2PermissionScopes = @(@{ id = 'read-id'; value = 'read'; isEnabled = $true }) }
            }
            '/v1.0/servicePrincipals/client/oauth2PermissionGrants' {
                return @{ value = @(@{ consentType = $consent; resourceId = 'resource'; scope = $grantedScopes }) }
            }
            default { throw "Unexpected endpoint: $($Uri.AbsolutePath)" }
        }
    }

    function New-ChainFixture {
        New-RuntimeFixture
        New-TurnFixture
        $runtime.interactive = @()
        $runtime.events = @(
            @{ appId = '96ff4394-9197-43aa-b393-6a41652e21f8'; resourceId = '8578e004-a5c6-46e7-913e-12f58912df43' }
            @{ appId = '59534ab2-0027-4a45-b9ec-61d1b6b871c9'; resourceId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae' }
            @{ appId = 'fe053c5f-3692-4f14-aef2-ee34fc081cae'; resourceId = "$connectorClient" }
            @{ appId = "$connectorClient"; resourceId = "$apiClient" }
        )
        foreach ($row in $runtime.events) {
            $row.status = @{ errorCode = 0 }
            $row.sessionId = 'private-session'
            $row.createdDateTime = '2026-12-16T13:49:03Z'
        }
    }

    It 'requires ordered successes in the same session even when every pair is present' {
        $consent = 'AllPrincipals'
        New-ChainFixture
        $report = (& $diagnostic @options @runtimeArgs -CheckSignInLogs) -join "`n"
        $report | Should Match 'All four hops observed'
        $report | Should Not Match 'private-session|First missing step'
        $runtime.events[2].sessionId = 'other'
        (& $diagnostic @options @runtimeArgs -CheckSignInLogs) -join "`n" | Should Match 'No complete single-session'
        $runtime.events[2].sessionId = 'private-session'
        $runtime.events[2].createdDateTime = '2026-12-16T13:49:01Z'
        (& $diagnostic @options @runtimeArgs -CheckSignInLogs) -join "`n" | Should Match 'No complete single-session'
    }

    It 'distinguishes interactive fallback from an unrelated management request and a rejected hop' {
        $consent = 'AllPrincipals'
        New-ChainFixture
        $runtime.events[1].resourceId = 'other'
        $runtime.events[2].conditionalAccessStatus = 'failure'
        $runtime.interactive = @($runtime.events[3].Clone())
        $runtime.interactive[0].createdDateTime = '2026-12-16T13:49:02Z'
        $report = (& $diagnostic @options @runtimeArgs -CheckSignInLogs) -join "`n"
        $report | Should Match 'First missing step\s+: Connector Management'
        $report | Should Match '\[CHECK\] Azure API Connections -> Connector OAuth app'
        $report | Should Match 'Interactive then backend authentication in one session'
        $report | Should Not Match 'All four hops observed'
    }

    It 'detects a prompt despite successful retry and correlates only relevant sign-ins' {
        $consent = 'AllPrincipals'
        New-RuntimeFixture
        New-TurnFixture -Prompt
        $report = (& $diagnostic @options @runtimeArgs -CheckSignInLogs) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match 'Connection manager card'
        $report | Should Match '1 document'
        $report | Should Match '53003'
        $report | Should Not Match '99999|private document|Silent first-use evidence'
        $runtime.logs | Should Be 2
    }

    It 'requires fresh connection and unprompted completed turn even when logs are denied' {
        $consent = 'AllPrincipals'
        $nextPage = $null
        New-RuntimeFixture
        $runtime.simulate = $true
        $runtime.denied = $true
        $report = (& $diagnostic @options @runtimeArgs -WatchFirstUse -CheckSignInLogs -TimeoutSeconds 10) -join "`n"
        $LASTEXITCODE | Should Be 0
        $report | Should Match '\[PASS\] Silent first-use evidence'
        $report | Should Match 'logs unavailable'
        $report | Should Match 'Non-interactive chain\s+: Inconclusive'
        $report | Should Not Match '\[MISS\]'
        $report | Should Not Match 'private error|private document'
    }

    It 'refuses to certify first use for an already connected user' {
        $consent = 'AllPrincipals'
        $nextPage = 'https://api.powerapps.com/next'
        New-RuntimeFixture
        $report = (& $diagnostic @options @runtimeArgs -WatchFirstUse) -join "`n"
        $LASTEXITCODE | Should Be 2
        $report | Should Match 'Existing connection'
        $report | Should Not Match 'Silent first-use evidence'
    }

    It 'checks only the selected action and flags changes after publication despite consent HTTP 403' {
        $consent = 'AllPrincipals'
        $denyAgent = $true
        $componentText = @'
actions:
  - kind: InvokeConnectorAction
    connectionReference: docs_ref
    connectionProperties:
      mode: Invoker
  - kind: InvokeConnectorAction
    connectionReference: wrong_ref
    connectionProperties:
      mode: Maker
    isSSOSupported: false
'@
        $report = (& $diagnostic @options -BotId $bot) -join "`n"
        $report | Should Match 'HTTP 403.*CopilotStudio.AdminActions.Invoke'
        $report | Should Match '\[PASS\] Agent reference docs_ref uses Invoker'
        $report | Should Match 'No explicit isSSOSupported'
        $report | Should Match 'changed after last publication'
        $report | Should Match '\[PASS\] AllPrincipals'
        $report | Should Not Match 'private error|wrong_ref|\[FAIL\]'
    }

    It 'detects explicit non-Invoker and disabled SSO in JSON without exposing component content' {
        $consent = 'AllPrincipals'
        $componentText = '{"actions":[{"connectionReference":"docs_ref","connectionProperties":{"mode":"Maker"},"isSSOSupported":false,"description":"private text"}]}'
        $report = (& $diagnostic @options -BotId $bot) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[FAIL\].*observed: Maker'
        $report | Should Match '\[FAIL\].*isSSOSupported=true'
        $report | Should Not Match 'private text'
    }

    It 'reports expiring client password metadata without printing hints' {
        $consent = 'AllPrincipals'
        $passwordDates = @(@{ endDateTime = [DateTimeOffset]::UtcNow.AddDays(3); hint = 'private hint' })
        $report = (& $diagnostic @options) -join "`n"
        $report | Should Match '\[CHECK\] OAuth client password expires'
        $report | Should Not Match 'private hint'
    }

    It 'finds the correct user and version across pages without reporting unrelated connections' {
        $nextPage = 'https://api.powerapps.com/next'
        $consent = 'AllPrincipals'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 0
        $report | Should Match 'first-use; statuses: Connected'
        $report | Should Not Match 'wrong-|fixture'
        $report | Should Match '\[PASS\] AllPrincipals'
        $report | Should Match 'Automated checks: 6 passed, 0 failed'
        $report | Should Not Match '\[1/6\]|Reading custom connectors'
    }

    It 'shows the optional agent stage and safe API timings outside the report' {
        $consent = 'AllPrincipals'
        $output = & $diagnostic @options -BotId $bot -Verbose 6>&1 4>&1
        $stages = @($output | Where-Object { $_ -is [System.Management.Automation.InformationRecord] -and "$_" -match '\[\d/7\]' })
        $stages.Count | Should Be 7
        "$($stages[5])" | Should Match 'Reading the Copilot Studio agent'
        $details = ($output | Where-Object { $_ -is [System.Management.Automation.VerboseRecord] }) -join "`n"
        $details | Should Match 'Read connector settings in \d+ ms'
        $details | Should Not Match 'fixture|Bearer|authorization_code|refresh_token'
    }

    It 'rejects individual consent as evidence of tenant consent' {
        $nextPage = $null
        $consent = 'Principal'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[FAIL\] AllPrincipals'
        $report | Should Match 'Automated checks: 5 passed, 1 failed'
        $report | Should Match 'No matching user connection'
    }

    It 'rejects a cross-service pagination link' {
        $nextPage = 'https://graph.microsoft.com/next'
        { & $diagnostic @options } | Should Throw 'Unexpected endpoint'
    }

    It 'resolves a solution variable, checks effective access and agent consent, and accepts custom operations and scopes' {
        $solution = $true
        $clientSetting = '@environmentVariables("test_Client")'
        $scopeSetting = 'https://api.example.org/read'
        $consent = 'AllPrincipals'
        $report = (& $diagnostic @options -BotId $bot) -join "`n"
        $LASTEXITCODE | Should Be 0
        $report | Should Match '\[PASS\] Dataverse ReadAccess'
        $report | Should Match '\[PASS\] Agent connector consent bypass'
        $report | Should Match '\[PASS\] AllPrincipals read'
        $report | Should Match 'QueryDocs'
        $report | Should Not Match "$connectorClient"
        $auth.prompts | Should Be 1
        $auth.scopes.Count | Should Be 4
        $auth.scopes[0] | Should Match 'offline_access'
        $auth.scopes[1] | Should Match 'test.crm.dynamics.com/user_impersonation'
        $auth.scopes[2] | Should Match 'api.powerplatform.com/copilotstudio.adminactions.invoke'
        $auth.scopes[3] | Should Match 'graph.microsoft.com/.default'
    }

    It 'prompts again only for the resource requiring interaction and resumes silent acquisition' {
        $auth.requireInteraction = $true
        $consent = 'AllPrincipals'
        $report = (& $diagnostic @options -BotId $bot) -join "`n"
        $LASTEXITCODE | Should Be 0
        $auth.prompts | Should Be 2
        $auth.scopes.Count | Should Be 4
        $report | Should Match '\[PASS\] Agent connector consent bypass'
        $report | Should Not Match 'fixture'
    }

    It 'reports denied access and disabled bypass even when the client ID is invalid' {
        $solution = $true
        $access = 'None'
        $bypass = $false
        $clientSetting = 'not-a-guid'
        $report = (& $diagnostic @options -BotId $bot) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[FAIL\] Dataverse ReadAccess'
        $report | Should Match '\[FAIL\] Agent connector consent bypass'
        $report | Should Match '\[FAIL\] Connector OAuth client ID'
        $report | Should Not Match 'not-a-guid'
    }

    It 'skips secret variable values without requesting them or making a Graph lookup' {
        $variableType = 100000005
        $clientSetting = "@environmentVariables('test_Secret')"
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match 'text variable'
        $report | Should Not Match 'preauthorization'
    }

    It 'checks static delegated scopes for .default and does not count unrelated consent' {
        $consent = 'AllPrincipals'
        $scopeSetting = "api://$apiClient/.default"
        $grantedScopes = 'access_as_user read.all'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[FAIL\] AllPrincipals read grant'
        $report | Should Not Match 'AllPrincipals .default'
    }

    It 'resolves a resource reference inside multiple scopes and verifies each permission' {
        $consent = 'AllPrincipals'
        $scopeSetting = '@environmentVariables("test_Resource")/read @environmentVariables("test_Resource")/write'
        $report = (& $diagnostic @options) -join "`n"
        $LASTEXITCODE | Should Be 1
        $report | Should Match '\[PASS\] AllPrincipals read grant'
        $report | Should Match '\[FAIL\] AllPrincipals write grant'
    }

    It 'continues independent checks if Dataverse denies access to a referenced scope' {
        $scopeSetting = '@environmentVariables("test_Inaccessible")'
        $report = (& $diagnostic @options) -join "`n"
        $report | Should Match 'Unable to read environment variable value'
        $report | Should Match '\[PASS\] Connector callback'
        $report | Should Match 'delegated consent not verified'
        $report | Should Not Match '\[PASS\] AllPrincipals'
    }
}
