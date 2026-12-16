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
    $oldTopic = "  - kind: InvokeConnectorAction`n    connectionReference: old.ref`n    connectionProperties:`n      name: old.ref`n      mode: Invoker`n    operationId: SearchDocuments`n"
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
        $settings | ConvertTo-Json | Set-Content $configPath
        $run = @{writes=@(); topic=$oldTopic; shared=$false; reference=$false; canWrite=$true; type='Admin'; redirect=$redirect}
    }
    function az {
        $global:LASTEXITCODE = 0
        if ($args[1] -eq 'show') { return (@{tenantId=$settings.tenantId;user=@{type='user'}} | ConvertTo-Json) }
        if ($args[1] -eq 'get-access-token') { return 'fake-access' }
        throw 'Unexpected Azure command'
    }
    function pac {
        $global:LASTEXITCODE = 0
        switch ($args[1]) {
            'who' { return (@{EnvironmentId=$settings.environmentId;OrgUrl='https://test.crm.dynamics.com';UserId=$operatorId;OrgId=$orgId} | ConvertTo-Json) }
            'clone' {
                $run.project = Join-Path $args[-1] 'Agent'
                $null = New-Item -Path (Join-Path $run.project 'topics') -ItemType Directory -Force
                $run.topic | Set-Content (Join-Path $run.project 'topics\Search.mcs.yml')
                "connectionReferences:`n  - connectionReferenceLogicalName: old.ref`n    connectorId: /providers/Microsoft.PowerApps/apis/shared_old" |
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
    function Read-Host { ConvertTo-SecureString 'fixture-password' -AsPlainText -Force }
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
                'connectionreferences' { $run.reference=$true; return }
                default { throw 'Unexpected write' }
            }
        }
        switch -Wildcard ($Uri.AbsolutePath) {
            '*/WhoAmI' { return @{UserId=$operatorId;OrganizationId=$orgId} }
            '*/applications(*' {
                return @{signInAudience='AzureADMyOrg';identifierUris=@("api://$($settings.oauthClientId)")
                    web=@{redirectUris=@($run.redirect)};passwordCredentials=@(@{startDateTime=[datetime]::UtcNow.AddDays(-1);endDateTime=[datetime]::UtcNow.AddDays(1)})
                    api=@{oauth2PermissionScopes=@(@{value='access_as_user';type=$run.type;isEnabled=$true;id='scope'})
                        preAuthorizedApplications=@(@{appId='fe053c5f-3692-4f14-aef2-ee34fc081cae';delegatedPermissionIds=@('scope')})}
                    requiredResourceAccess=@(@{resourceAppId=$settings.apiClientId;resourceAccess=@(@{type='Scope';id='permission'})})}
            }
            '*/servicePrincipals(*' { return @{id='sp';accountEnabled=$true;servicePrincipalNames=@("api://$($settings.apiClientId)");oauth2PermissionScopes=@(@{isEnabled=$true;value='access_as_user';id='permission'})} }
            '*/oauth2PermissionGrants' { return @{value=@(@{consentType='AllPrincipals';scope='access_as_user';resourceId='sp'})} }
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
        $run.topic | Should Match 'searchobo.shared_new'
        $run.topic | Should Not Match 'old.ref'
        $preview = (& $scriptFile -Config $configPath -Apply -GatewayReady -WhatIf 6>&1) -join "`n"
        $preview | Should Match 'SearchDocuments\s+: Already bound'
        $preview | Should Match 'Publication\s+: Skip'
        ($run.writes -join ',') | Should Be 'apis,modifyPermissions,connectionreferences,push,publish'
    }
}
