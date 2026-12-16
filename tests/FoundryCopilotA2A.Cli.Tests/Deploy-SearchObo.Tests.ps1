#requires -Version 7.4
Describe 'Standalone Search OBO deployment' {
    $scriptFile = Join-Path $PSScriptRoot '..\..\src\FoundryCopilotA2A.Cli\Deploy-SearchObo.ps1'
    $folder = (Get-Item TestDrive:\).FullName
    $configPath = Join-Path $folder 'test.json'
    $settings = @{connectorConsentType='Admin';exportDirectory='.';displayName='Test';previousConnectorName='shared_old';endpoint='https://gateway.example.org/docs'}
    foreach ($field in 'tenantId','environmentId','apiClientId','oauthClientId','botId','testUserId') { $settings[$field]=[guid]::NewGuid().ToString() }
    $operatorId = [guid]::NewGuid().ToString()
    $orgId = [guid]::NewGuid().ToString()
    $redirect = 'https://global.consent.azure-apim.net/redirect/test'
    $oldTopic = "  - kind: InvokeConnectorAction`n    connectionReference: cr123_old.ref`n    connectionProperties:`n      name: cr123_old.ref`n      mode: Invoker`n    operationId: SearchDocuments`n"
    $template = @{
        capabilities=@('tabular','federatedKnowledgeSource'); interfaces=@{CDPTabular1=@{revisions=@{'1'=@{baseUrl='/docs'}}}}
        connectionParameters=@{token=@{oAuthSettings=@{identityProvider='aad'}}}
    }
    @{properties=$template} | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $folder 'apiProperties.json')
    @{swagger='2.0';schemes=@('https');host='gateway.example.org';basePath='/docs';info=@{description='Documents'}
      paths=@{'/search'=@{get=@{operationId='SearchDocuments'}}};securityDefinitions=@{oauth2=@{flow='accessCode'}}} |
        ConvertTo-Json -Depth 10 | Set-Content (Join-Path $folder 'apiDefinition.json')
    BeforeEach {
        $settings.Remove('connectorName')
        $settings.Remove('apiScope')
        $settings.Remove('connectorScope')
        $settings | ConvertTo-Json | Set-Content $configPath
        $run = @{writes=@(); topic=$oldTopic; shared=$false; reference=$false; canWrite=$true; type='Admin'; redirect=$redirect
            apiScope='access_as_user'; connectorScope='access_as_user'; grant='access_as_user'; bypass=$true}
    }
    function az {
        $global:LASTEXITCODE = 0
        if ($args[1] -eq 'show') { return (@{tenantId=$settings.tenantId;user=@{type='user'}} | ConvertTo-Json) }
        if ($args[1] -eq 'get-access-token') { return 'fake-access' }
        throw 'Unexpected Azure command'
    }
    function pac {
        if ($run.connectorOnly) { throw 'PAC is not required for connector-only creation' }
        $global:LASTEXITCODE = 0
        switch ($args[1]) {
            'who' { return (@{EnvironmentId=$settings.environmentId;OrgUrl='https://test.crm.dynamics.com';UserId=$operatorId;OrgId=$orgId} | ConvertTo-Json) }
            'clone' {
                $run.project = Join-Path $args[-1] 'Agent'
                $null = New-Item -Path (Join-Path $run.project 'topics') -ItemType Directory -Force
                $run.topic | Set-Content (Join-Path $run.project 'topics\Search.mcs.yml')
                "connectionReferences:`n  - connectionReferenceLogicalName: cr123_old.ref`n    connectorId: /providers/Microsoft.PowerApps/apis/shared_old" |
                    Set-Content (Join-Path $run.project 'connectionreferences.mcs.yml')
            }
            'push' {
                $run.writes += 'push'
                $run.topic = Get-Content (Join-Path $run.project 'topics\Search.mcs.yml') -Raw
            }
            'publish' { $run.writes += 'publish' }
            default { throw 'Unexpected PAC invocation' }
        }
    }
    function Read-Host([string]$Prompt,[switch]$AsSecureString) {
        if (!$AsSecureString) {
            if ($run.registerRedirect) { $run.redirect=$redirect }
            return 'VERIFY'
        }
        $run.prompted=$true
        ConvertTo-SecureString 'fixture-password' -AsPlainText -Force
    }
    function Invoke-RestMethod {
        param([uri]$Uri,$Method,$Body,$ContentType,$Headers,$TimeoutSec,$MaximumRedirection,$Verbose,$Debug)
        if ($Method -eq 'Post') {
            $run.writes += $Uri.Segments[-1]
            if ($run.deny) {
                $exception = [InvalidOperationException]::new('fixture-password')
                $exception | Add-Member NoteProperty Response @{StatusCode=[Net.HttpStatusCode]::Forbidden}
                throw $exception
            }
            $payload = $Body | ConvertFrom-Json -AsHashtable
            switch ($Uri.Segments[-1]) {
                'apis' {
                    $run.saved = $payload.properties
                    $run.saved.connectionParameters.token.oAuthSettings.redirectUrl = $redirect
                    return @{name='shared_new'}
                }
                'modifyPermissions' { $run.shared = $payload.put[0].properties.roleName -eq 'CanView'; return }
                'connectionreferences' {
                    if ($payload.connectionreferencelogicalname -notmatch '^cr123_') { throw 'Invalid customization prefix' }
                    $run.reference=$true
                    return
                }
                default { throw 'Unexpected write' }
            }
        }
        switch -Wildcard ($Uri.AbsolutePath) {
            '*/Microsoft.BusinessAppPlatform/environments/*' { return @{name=$settings.environmentId} }
            '*/WhoAmI' { return @{UserId=$operatorId;OrganizationId=$orgId} }
            '*/applications(*' {
                return @{signInAudience='AzureADMyOrg';identifierUris=@("api://$($settings.oauthClientId)")
                    web=@{redirectUris=@($run.redirect)};passwordCredentials=@(@{startDateTime=[datetime]::UtcNow.AddDays(-1);endDateTime=[datetime]::UtcNow.AddDays(1)})
                    api=@{oauth2PermissionScopes=@(@{value=$run.connectorScope;type=$run.type;isEnabled=$true;id='scope'})
                        preAuthorizedApplications=@(@{appId='fe053c5f-3692-4f14-aef2-ee34fc081cae';delegatedPermissionIds=@('scope')})}
                    requiredResourceAccess=@(@{resourceAppId=$settings.apiClientId;resourceAccess=@(@{type='Scope';id='permission'})})}
            }
            '*/servicePrincipals(*' { return @{id='sp';accountEnabled=$true;servicePrincipalNames=@("api://$($settings.apiClientId)");oauth2PermissionScopes=@(@{isEnabled=$true;value=$run.apiScope;id='permission'})} }
            '*/oauth2PermissionGrants' { return @{value=@(@{consentType='AllPrincipals';scope=$run.grant;resourceId='sp'})} }
            '*/servicePrincipals' { return @{value=@(@{appId='fe053c5f-3692-4f14-aef2-ee34fc081cae';accountEnabled=$false})} }
            '*/connectorConsentBypass' {
                if ($run.denyBypass) {
                    $exception = [InvalidOperationException]::new('fixture-password')
                    $exception | Add-Member NoteProperty Response @{StatusCode=[Net.HttpStatusCode]::Forbidden}
                    throw $exception
                }
                return @{adminConsentBypass=$run.bypass}
            }
            '*/connections' { return @{value=@(
                @{properties=@{createdBy=@{id=$settings.testUserId};apiId='/apis/shared_new2'}}
                @{properties=@{createdBy=@{id='other'};apiId='/apis/shared_new'}}
                if ($run.connected) { @{properties=@{createdBy=@{id=$settings.testUserId};apiId='/apis/shared_new';createdTime='2026-12-16T13:49:02Z';statuses=@(@{status='Connected'})}} }
            )} }
            '*/auditLogs/signIns' {
                $query = [uri]::UnescapeDataString($Uri.Query)
                if (!$query.Contains("userId eq '$($settings.testUserId)'") -or !$query.Contains('createdDateTime ge 2026-12-16T13:44:02Z and createdDateTime le 2026-12-16T13:54:02Z')) { throw 'Unexpected filter' }
                if ($query.Contains("'nonInteractiveUser'")) { return @{value=$run.events} }
                return @{value=$run.interactive}
            }
            '*/users/*' { return @{accountEnabled=$true} }
            '*/botcomponents' { return @{value=@(@{data=$run.topic;modifiedon='2025-01-01T00:00:00Z'})} }
            '*/bots(*)' { return @{publishedon=$(if ($run.writes -contains 'publish') {'2025-01-02T00:00:00Z'} else {'2024-12-31T00:00:00Z'})} }
            '*RetrievePrincipalAccess*' { return @{AccessRights=$(if ($run.canWrite) {'ReadAccess, WriteAccess'} else {'ReadAccess'})} }
            '*RetrieveUserPrivileges*' { return @{RolePrivileges=@(@{PrivilegeName='prvWritebotcomponent'},@{PrivilegeName='prvCreateconnectionreference'})} }
            '*/connectionreferences' {
                if ($Uri.Query.Contains('old.ref')) { return @{value=@(@{connectorid='/providers/Microsoft.PowerApps/apis/shared_old'})} }
                if ($run.reference) { return @{value=@(@{connectorid='/providers/Microsoft.PowerApps/apis/shared_new'})} }
                return @{value=@()}
            }
            '*/apis' {
                if ($run.saved) { return @{value=@(@{name='shared_new';properties=$run.saved})} }
                return @{value=@()}
            }
            '*/apis/shared_new' { return @{properties=$run.saved} }
            '*/permissions' {
                if ($run.shared) { return @{value=@(@{properties=@{roleName='CanView';principal=@{id=$settings.testUserId}}})} }
                return @{value=@()}
            }
            default { throw 'Unexpected request' }
        }
    }
    It 'previews and creates only the environment connector without PAC, agent or user details' {
        $run.connectorOnly=$true
        $minimal=$settings.Clone()
        foreach ($field in 'botId','testUserId','previousConnectorName') { $minimal.Remove($field) }
        $minimal | ConvertTo-Json | Set-Content $configPath
        $preview=(& $scriptFile -Config $configPath -ConnectorOnly 6>&1) -join "`n"
        $preview | Should Match 'Preview only'
        & $scriptFile -Config $configPath -ConnectorOnly -Apply -WhatIf
        $run.writes.Count | Should Be 0
        $run.prompted | Should BeNullOrEmpty
        $result=(& $scriptFile -Config $configPath -ConnectorOnly -Apply -Confirm:$false 6>&1) -join "`n"
        $result | Should Match ([regex]::Escape($redirect))
        $result | Should Not Match 'fixture-password'
        { & $scriptFile -Config $configPath -ConnectorOnly -Apply -Confirm:$false } | Should Throw 'Display name exists'
        ($run.writes -join ',') | Should Be 'apis'
    }
    It 'refuses agent publication and pinned resources in creation-only mode' {
        { & $scriptFile -Config $configPath -ConnectorOnly -Apply -Publish -Confirm:$false } | Should Throw 'ConnectorOnly'
        $settings.connectorName='shared_existing'
        $settings | ConvertTo-Json | Set-Content $configPath
        { & $scriptFile -Config $configPath -ConnectorOnly -Apply -Confirm:$false } | Should Throw 'ConnectorOnly'
        $run.writes.Count | Should Be 0
    }
    It 'creates and switches in one run only after the administrator registers the callback' {
        $run.redirect='https://example.org/previous'
        $run.registerRedirect=$true
        $preview=(& $scriptFile -Config $configPath -CreateAndSwitch 6>&1) -join "`n"
        $preview | Should Match 'Switch to new connector'
        { & $scriptFile -Config $configPath -CreateAndSwitch -Apply -Confirm:$false } | Should Throw 'GatewayReady'
        $run.writes.Count | Should Be 0
        $run.prompted | Should BeNullOrEmpty
        & $scriptFile -Config $configPath -CreateAndSwitch -Apply -GatewayReady -Confirm:$false
        ($run.writes -join ',') | Should Be 'apis,modifyPermissions,connectionreferences,push'
        $run.topic | Should Match 'cr123_searchobo\.shared_new'
    }
    It 'does not share, switch or publish if the new callback cannot be verified' {
        $run.redirect='https://example.org/previous'
        { & $scriptFile -Config $configPath -CreateAndSwitch -Apply -GatewayReady -Publish -Confirm:$false } | Should Throw 'Web redirect not verified'
        ($run.writes -join ',') | Should Be 'apis'
    }
    It 'validates distinct connector and backend scopes and publishes only the consented API scope' {
        $settings.connectorScope=$run.connectorScope='Connector.Invoke'
        $settings.apiScope=$run.apiScope='Search.Query.All'
        $settings | ConvertTo-Json | Set-Content $configPath
        $run.grant='Search.Query.AllExtra search.query.all'
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'tenant-wide consent'
        $run.writes.Count | Should Be 0
        $run.grant='read Search.Query.All'
        & $scriptFile -Config $configPath -Apply -Confirm:$false
        $expected="api://$($settings.apiClientId)/Search.Query.All"
        $run.saved.connectionParameters.token.oAuthSettings.scopes[0] | Should Be $expected
        $run.saved.openApiDefinition.security[0].oauth2[0] | Should Be $expected
        $run.saved.openApiDefinition.securityDefinitions.oauth2.scopes.Contains($expected) | Should Be $true
    }
    It 'compares ordered user sign-ins and reports optional checks without conflating access denial with disabled bypass' {
        & $scriptFile -Config $configPath -Apply -Confirm:$false
        $settings.connectorName='shared_new'
        $settings | ConvertTo-Json | Set-Content $configPath
        $run.denyBypass=$true
        $run.events=@(
            @{appId='96ff4394-9197-43aa-b393-6a41652e21f8';resourceId='8578e004-a5c6-46e7-913e-12f58912df43'}
            @{appId='59534ab2-0027-4a45-b9ec-61d1b6b871c9';resourceId='fe053c5f-3692-4f14-aef2-ee34fc081cae'}
            @{appId='fe053c5f-3692-4f14-aef2-ee34fc081cae';resourceId=$settings.oauthClientId}
            @{appId=$settings.oauthClientId;resourceId=$settings.apiClientId}
        )
        foreach ($row in $run.events) {
            $row.status=@{errorCode=0}
            $row.sessionId='private-session'
            $row.createdDateTime='2026-12-16T13:49:02Z'
        }
        $run.interactive=@()
        $at='2026-12-16T13:49:02Z'
        { & $scriptFile -Config $configPath -Apply -SignInAtUtc $at -Confirm:$false } | Should Throw 'preview mode'
        $report=(& $scriptFile -Config $configPath -SignInAtUtc $at 6>&1) -join "`n"
        $report | Should Match 'All four hops observed'
        $report | Should Match 'No existing test-user connections'
        $report | Should Match 'Azure API Connections: disabled'
        $report | Should Match 'Agent consent bypass unknown.*HTTP 403'
        $report | Should Not Match 'private-session|fixture-password|consent bypass: disabled'
        $run.events[1].sessionId='other'
        (& $scriptFile -Config $configPath -SignInAtUtc $at 6>&1) -join "`n" | Should Match 'No complete single-session'
        $run.denyBypass=$false
        $run.bypass=$false
        $run.connected=$true
        $run.events[1].resourceId='other'
        $run.interactive=@($run.events[3])
        $report=(& $scriptFile -Config $configPath -SignInAtUtc $at 6>&1) -join "`n"
        $report | Should Match 'Agent consent bypass: disabled'
        $report | Should Match 'Existing test-user connections: 1'
        $report | Should Match 'First missing step\s+: Connector Management'
        $report | Should Match 'Interactive then backend authentication'
        ($run.writes -join ',') | Should Be 'apis'
    }
    It 'blocks missing agent write access before creation' {
        $run.canWrite=$false
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'WriteAccess'
        $run.writes.Count | Should Be 0
    }
    It 'refuses a different scope consent type' {
        $run.type='User'
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'preauthorization'
        $run.writes.Count | Should Be 0
    }
    It 'stops on a rejected create without echoing service data' {
        $run.deny=$true
        try { & $scriptFile -Config $configPath -Apply -Confirm:$false } catch { $failure=$_.Exception.Message }
        $failure | Should Match 'Environment Maker'
        $failure | Should Match 'HTTP 403'
        $failure | Should Not Match 'fixture-password'
        ($run.writes -join ',') | Should Be 'apis'
    }
    It 'previews without writes, stops for callback, and switches only after explicit verification' {
        $preview = (& $scriptFile -Config $configPath 6>&1) -join "`n"
        $preview | Should Match 'Connector\s+: Create with OBO'
        $preview | Should Match 'Stop for Web callback registration'
        $run.writes.Count | Should Be 0
        $output = & $scriptFile -Config $configPath -Apply -Confirm:$false 6>&1
        ($output -join ' ') | Should Not Match 'fixture-password'
        ($run.writes -join ',') | Should Be 'apis'
        $run.saved.connectionParameters.token.oAuthSettings.clientId | Should Be $settings.oauthClientId
        $run.saved.connectionParameters.token.oAuthSettings.properties.IsOnbehalfofLoginSupported | Should Be $true
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'Display name exists'
        $settings.connectorName='shared_new'
        $settings | ConvertTo-Json | Set-Content $configPath
        $run.redirect='https://example.org/wrong'
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'Web redirect'
        $run.redirect=$redirect
        { & $scriptFile -Config $configPath -Apply -Confirm:$false } | Should Throw 'GatewayReady'
        ($run.writes -join ',') | Should Be 'apis'
        & $scriptFile -Config $configPath -Apply -GatewayReady -Publish -Confirm:$false
        ($run.writes -join ',') | Should Be 'apis,modifyPermissions,connectionreferences,push,publish'
        $run.topic | Should Match 'cr123_searchobo\.shared_new'
        $run.topic | Should Not Match 'old.ref'
        $preview = (& $scriptFile -Config $configPath -Apply -GatewayReady -WhatIf 6>&1) -join "`n"
        $preview | Should Match 'SearchDocuments\s+: Already bound'
        $preview | Should Match 'Publication\s+: Skip'
        ($run.writes -join ',') | Should Be 'apis,modifyPermissions,connectionreferences,push,publish'
    }
}
