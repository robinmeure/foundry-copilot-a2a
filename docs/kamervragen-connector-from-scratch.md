# Kamervragen knowledge connector from scratch: runbook and log

This is the record of building a second, independent copy of the Kamervragen knowledge
chain: new app registrations, a new on-behalf-of (OBO) Power Platform connector, and a new
Copilot Studio test agent with a custom knowledge topic. The existing APIM API was reused and
only changed so it accepts the new callers. The live v2 chain kept working throughout.

It follows [Azure AI Search as Copilot Studio knowledge](copilot-studio-ai-search-knowledge.md)
and records what differed, what went wrong, and how each problem was fixed. Environment
identifiers are placeholders. Keep the real values outside source control.

## Result

```text
User ── Copilot Studio test agent "Kamervragen Knowledge v3 Test"
          │  topic "Kamervragen search" (OnKnowledgeRequested, mode: Invoker)
          ▼
        Power Platform connector "Kamervragen Knowledge OBO v3"
          │  user's OBO token, audience api://<v3-api-app-id>
          ▼
        APIM API kamervragen-knowledge  (validate-azure-ad-token: v2 + v3 callers)
          │  APIM managed identity
          ▼
        Azure AI Search index kamervragen-openai
```

| Item | Value |
| --- | --- |
| Knowledge API app | `<prefix>-kamervragen-knowledge-v3-api` (`<v3-api-app-id>`) |
| Connector OAuth client app | `<prefix>-kamervragen-knowledge-v3-connector` (`<v3-connector-app-id>`) |
| Connector | `Kamervragen Knowledge OBO v3`, OBO login on, shared view-only with test users |
| APIM | Existing `kamervragen-knowledge` API; policy now accepts v2 **and** v3 callers |
| Agent | `Kamervragen Knowledge v3 Test`, created from a template with `pac copilot create` |
| Verified | Test pane answer with 5 `tweedekamer.nl` citations; gateway logs show `SearchDocuments` 200s |
| A2A | Adapter agent `kamervragen-knowledge-v3`, APIM route `copilot-studio-local/a2a-agents/kamervragen-knowledge-v3`, Orchestrator connected agent `Kamervragen Knowledge v3 OBO` (steps 9 to 14) |

## Prerequisites

- Azure CLI signed in as a user who can register applications and grant tenant-wide admin
  consent.
- Maker (System Administrator) access to the Power Platform environment.
- Power Platform CLI (`pac`) with an auth profile for the environment (`pac auth list`).
- The APIM API from the knowledge guide, steps 2 and 3, already deployed.

Run CLI commands from the repository root:
`dotnet run --project .\src\FoundryCopilotA2A.Cli -- <command>`.

## Step 1: Knowledge API app registration

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-knowledge-api `
  --display-name <prefix>-kamervragen-knowledge-v3-api --preauthorize-azure-cli
```

What it configures. This is the audience APIM validates:

| Setting | Value |
| --- | --- |
| Supported account types | Single tenant |
| Application ID URI | `api://<v3-api-app-id>` |
| Access token version | `requestedAccessTokenVersion: 2` |
| Exposed scope | `access_as_user`, admin consent type |
| Preauthorized clients | Azure CLI `04b07795-8ddb-461a-bbee-02f9e1bf7b46` (used by `test-search-knowledge`) |
| Service principal | Created |
| Secrets, redirect URIs, owners | None |

The Azure CLI preauthorization only exists to smoke-test the API with `az account
get-access-token`. Drop the flag if you don't need that.

## Step 2: Connector OAuth client app registration

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-oauth-client `
  --api-client-id <v3-api-app-id> `
  --display-name <prefix>-kamervragen-knowledge-v3-connector --admin-consent

dotnet run --project .\src\FoundryCopilotA2A.Cli -- enable-connector-obo `
  --client-id <v3-connector-app-id>
```

What the two commands configure, plus what `publish-search-connector` (step 5) adds:

| Setting | Value | Set by |
| --- | --- | --- |
| Supported account types | Single tenant | `register-oauth-client` |
| API permission | `<v3-api>` / `access_as_user` (delegated) | `register-oauth-client` |
| Admin consent | Tenant-wide (`AllPrincipals`) grant on the API's service principal | `register-oauth-client --admin-consent` |
| Application ID URI | `api://<v3-connector-app-id>` | `enable-connector-obo` |
| Exposed scope | `access_as_user`, user consent type | `enable-connector-obo` |
| Preauthorized client | Azure API Connections `fe053c5f-3692-4f14-aef2-ee34fc081cae` | `enable-connector-obo` |
| Client secret | `Power Platform connector Kamervragen Knowledge OBO v3 (<environment-id>)`, 1 year | `publish-search-connector` |
| Web redirect URI | `https://global.consent.azure-apim.net/redirect/<connector-resource-name-without-shared_>` | `publish-search-connector` |

### Issue: admin consent reported success but stored no grant

`register-oauth-client --admin-consent` printed "Granted administrator consent", but the
client's service principal had no `oauth2PermissionGrants`. The v2 client had an
`AllPrincipals` grant for `access_as_user`, so the new chain would have failed at OBO token
exchange (`AADSTS65001`).

- Cause: a race. `az ad app permission admin-consent` ran seconds after the service principal
  was created. It returned success but stored nothing. Running it again a minute later worked.
- Immediate fix: `grant-knowledge-consent --api-client-id <v3-api-app-id>
  --oauth-client-id <v3-connector-app-id>`.
- Permanent fix: `register-oauth-client --admin-consent` and `grant-knowledge-consent` now
  verify the grant through Microsoft Graph. They require `consentType AllPrincipals`, the
  API's service principal as `resourceId`, and `access_as_user` in `scope`. They retry
  admin consent up to six times, 10 seconds apart, and fail with a rerun hint otherwise.
  The command now prints "Granted and verified administrator consent".

Verify by hand:

```powershell
$sp = az ad sp show --id <v3-connector-app-id> -o json | ConvertFrom-Json
az rest --url "https://graph.microsoft.com/v1.0/servicePrincipals/$($sp.id)/oauth2PermissionGrants" -o json
```

### Issue: `az` argument quoting on Windows

`az rest --url "...servicePrincipals(appId='...')?$select=..."` and `--query` expressions
with commas or braces failed with "was unexpected at this time": `az.cmd` re-parses them
through `cmd.exe`. Use `-o json | ConvertFrom-Json` and project in PowerShell, or use
`servicePrincipals/{id}/...` URLs, as above.

## Step 3: Let the existing APIM API accept the new caller

The API policy accepted exactly one audience and one client application, which were v2's.
Running `configure-search-knowledge` with the v3 IDs would have replaced them and broken the
v2 chain.

- Fix: `configure-search-knowledge` now has `--also-accept <api-app-id>:<connector-app-id>[,...]`.
  The primary `--api-client-id`/`--oauth-client-id` pair plus every `--also-accept` pair go
  into one `validate-azure-ad-token` policy. Azure CLI stays an allowed client application.
- Safety net: with `--update-policies`, the command reads the current API policy first. It
  warns about every audience or client the new policy would drop, so you see in the preview
  that v2 would be cut off.

Preview (no `--apply`) and check that there is no drop warning, then apply:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-search-knowledge `
  --subscription-id <subscription-id> --resource-group <apim-rg> --service-name <apim> `
  --search-resource-group <search-rg> --search-service <search> --index kamervragen-openai `
  --fields "id,content,onderwerp,samenvatting,thema,minister,ministerie,vergaderjaar,soort,kamer,datum,documentNummer,aanhangselnummer" `
  --citation-field metadata_storage_path --tenant-id <tenant-id> `
  --api-client-id <v3-api-app-id> --oauth-client-id <v3-connector-app-id> `
  --also-accept <v2-api-app-id>:<v2-connector-app-id> `
  --update-policies --output-directory <new-folder-outside-repo> --apply
```

Evidence: the API and all six operation policies were saved before and after the change.
The only diff was two added lines in the API policy, the v3 `application-id` and the v3
`audience`. Operation policies were unchanged.

Notes:

- `validate-azure-ad-token` checks the audience list and the client list independently. A v2
  client token for the v3 audience would pass the policy. In practice a client only gets
  tokens for APIs it has consent for, so keep the consent grants tight.
- Allow about 20 seconds for APIM to apply the policy before testing.
- To retire a chain later, rerun the command without its pair; the preview warns about the
  removal.

## Step 4: Smoke-test both audiences

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-search-knowledge `
  --gateway-url https://<apim>.azure-api.net/kamervragen-knowledge `
  --api-client-id <v3-api-app-id> --index kamervragen-openai

dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-search-knowledge `
  --gateway-url https://<apim>.azure-api.net/kamervragen-knowledge `
  --api-client-id <v2-api-app-id> --index kamervragen-openai
```

Both passed: unauthenticated rejection, all CDP routes, projection, and three distinct HTTPS
citations from `/search`. The expected negative checks show up as 400/404 in the gateway logs.

## Step 5: Publish and share the connector

`configure-search-knowledge` exported `apiDefinition.json` and `apiProperties.json` for the v3
client. Publish them under a display name never used before in the environment, so Copilot
Studio has no stale action snapshot (knowledge guide, finding 5):

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- publish-search-connector `
  --directory <export-folder> --environment-id <environment-id> `
  --display-name "Kamervragen Knowledge OBO v3" --on-behalf-of-login

dotnet run --project .\src\FoundryCopilotA2A.Cli -- share-connector `
  --environment-id <environment-id> --display-name "Kamervragen Knowledge OBO v3" `
  --principal-id <user-or-group-object-id> --principal-type User
```

Checked on the stored connector:

- Capabilities are `tabular` and `federatedKnowledgeSource`.
- The OAuth identity provider is `aad`, with redirect mode `GlobalPerConnector`.
- `enableOnbehalfOfLogin` is `true` and the resource URI is `api://<v3-api-app-id>`.
- The client secret and redirect URI are on the v3 connector app.

Quirk: the export sends `IsFirstParty: "False"` and the resource provider stores `"True"`. The
v2 connector shows the same and works, so this can be ignored.

## Step 6: Create the test agent

### Issue: the new Copilot Studio home can't create a standard agent

The current home page offers **Agent**, **Workflow**, and **App (preview)**. The topic-based
("standard orchestration") agent sits under **Explore what else is possible with agents**,
where **Agent – Standard** was disabled: "This build option isn't included in your current
license". The custom knowledge topic needs a standard-harness agent.

Fix: create the agent from a template of the working agent with `pac`:

```powershell
# Work in a scratch folder: extract-template also writes kickStartTemplate-1.0.0.json to the
# current directory, which must not end up in the repository.
Set-Location <scratch-folder>
pac copilot extract-template --bot <existing-agent-bot-id> `
  --templateFileName .\agent.template.yaml --overwrite
```

In a copy of the template:

1. Replace the old connector id
   (`shared_kamervragen-20knowledge-20enhanced-20v2-...`) with the new one
   (`shared_kamervragen-20knowledge-20obo-20v3-...`) in both `connectionReferences` and
   `connectorDefinitions`.
2. Give the connection reference a new logical name, for example
   `template-content.connectionreference.new_KamervragenKnowledgeV3.shared_kamervragen20knowledge20obo20v3`,
   and use it in the topic's `connectionReference` and `connectionProperties.name`.
3. Give the connection reference a readable `displayName`.

Then create the agent:

```powershell
pac copilot create --schemaName new_KamervragenKnowledgeV3 `
  --templateFileName .\kamervragen-v3.template.yaml `
  --displayName "Kamervragen Knowledge v3 Test" --solution Default
```

This brings the `Kamervragen search` topic (`OnKnowledgeRequested`, `InvokeConnectorAction
SearchDocuments`, `mode: Invoker`, and `SetVariable System.SearchResults`) along already bound
to the new connector. It replaces the guide's designer steps 5–7 (maker connection, add the
action, paste YAML). The designer then shows the node as **Kamervragen Knowledge OBO v3 –
Search documents** with **Query** and **Number of results** inputs.

Other `pac` findings:

- `pac copilot list` lists the new agent; the "Published" column there is the record state, not
  channel publishing. The agent wasn't published.
- `pac copilot status` fails in pac 2.12.2 with
  `'bot' entity doesn't contain attribute with Name = 'componentstate_Property'`. Use
  `pac copilot list` or reload the agent page. For the first minute or so the agent page
  shows "This feature isn't available until your agent has finished setting up."

## Step 7: Test and create the maker connection

In the agent's test pane, ask
`Welke Kamervragen gaan over stikstofdepositie? Geef de bron.`

1. The first answer is a **Connect to continue** card for *Kamervragen Knowledge OBO v3*,
   because the maker has no connection yet.
2. Choose **Allow**. No sign-in pop-up appeared: OBO login created the connection from the
   maker's session, so no separate connection was needed in make.powerapps.com.
3. The agent answered with five references, all `https://www.tweedekamer.nl/downloads/document?id=...`.
4. The APIM gateway logs showed two `SearchDocuments` calls with response code 200 at that
   time, and no metadata or `GetItems` calls:

   ```kusto
   AzureDiagnostics
   | where TimeGenerated > ago(1h) and Category == "GatewayLogs"
       and apiId_s == "kamervragen-knowledge"
   | project TimeGenerated, operationId_s, responseCode_d
   | order by TimeGenerated desc
   ```

   If `az monitor log-analytics query` asks to install an extension and fails with "EOF when
   reading a line", call `https://api.loganalytics.io/v1/workspaces/<workspace-id>/query` with a
   token from `az account get-access-token --resource https://api.loganalytics.io`. Rows
   appear after a few minutes of ingestion delay.

## Step 8: Remove the consent card for users

Users calling through A2A or Direct Connect can't click **Allow**. Enable the consent-card
bypass on the new agent:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- set-connector-consent-bypass `
  --tenant-id <tenant-id> --admin-client-id <consent-bypass-admin-client-id> `
  --environment-id <environment-id> --bot-id <v3-agent-bot-id> --enabled true
```

The `botid` is the GUID in the agent's URL (or from `pac copilot list`). The command needs an
interactive administrator sign-in in the system browser.

## Step 9: Publish the v3 agent

Direct Connect, which the A2A adapter uses, only reaches published agents. Run pac from a
scratch folder:

```powershell
pac copilot publish --bot <v3-agent-bot-id>
```

### Issue: `pac copilot publish` crashes while polling the status

- Seen: pac 2.12.2 sent the publish request and then stopped with
  `System.ArgumentException: Invalid response format (Parameter 'rawResponse')` in
  `CopilotPublishStatus.FromJsonString`. It returned exit code 1 without console output; the
  stack trace is in the pac `logs\pac-log.txt`.
- Cause: a pac bug parsing the publish-status response, not a failed publish.
- Check: read `publishedon` of the bot record through the Dataverse Web API
  (`GET <org-url>/api/data/v9.2/bots(<bot-id>)?$select=publishedon`). It showed the new
  publish time. Publishing the Orchestrator later with the same pac version succeeded normally.

## Step 10: Add the agent to the A2A adapter catalog

The adapter needs a catalog entry with the agent's Direct Connect URL. The pattern matches
`agent-ai-search-vragen`:

- `AppHost.cs`: secret parameter `copilot-studio-kamervragen-knowledge-v3-direct-connect-url`
  and `CopilotStudio__Agents__kamervragen-knowledge-v3__DisplayName` / `__DirectConnectUrl`.
- Bicep: `kamervragenKnowledgeV3DirectConnectUrl` in `main.bicep`, the Key Vault secret
  `kamervragen-knowledge-v3-direct-connect-url` in `adapter-secrets.bicep`, the app settings in
  `adapter-hosting.bicep`, the `COPILOT_STUDIO_KAMERVRAGEN_KNOWLEDGE_V3_URL` variable and the
  `specialistAgentIds` entry in `main.dev.bicepparam`. Regenerate `main.json`.

Set the AppHost user secrets. The Direct Connect URL is that of an existing agent in the same
environment, with the schema name `new_KamervragenKnowledgeV3`. The APIM discovery list gets
the specialist API that step 11 creates (the next free index):

```powershell
dotnet user-secrets set Parameters:copilot-studio-kamervragen-knowledge-v3-direct-connect-url `
  "https://<environment-host>.environment.api.powerplatform.com/copilotstudio/dataverse-backed/authenticated/bots/new_KamervragenKnowledgeV3/conversations?api-version=2022-03-01-preview" `
  --project .\src\FoundryCopilotA2A.AppHost
dotnet user-secrets set "ApiManagementDiscovery:ApiIds:<next-index>" `
  copilot-studio-local-kamervragen-knowledge-v3 --project .\src\FoundryCopilotA2A.AppHost
```

Restart the AppHost (`aspire start`) and note the Dev Tunnel URL of
`adapter-dev-tunnel-adapter-http`.

### Issue: `/api/agents` fails until the APIM API exists

- Seen: `GET /api/agents` returned `APIM API IDs were not found:
  copilot-studio-local-kamervragen-knowledge-v3`.
- Cause: APIM discovery requires every configured API ID to exist.
- Fix: none needed; step 11 creates the API, after which the catalog lists both
  `kamervragen-knowledge-v3` and `apim-copilot-studio-local-kamervragen-knowledge-v3`. Run step
  11 straight after the restart, or add the discovery ID only after step 11.

## Step 11: Publish the specialist route in APIM

`configure-citadel --replace` rewrites the set of per-agent APIs, so pass the complete list:
the existing agents plus the new one.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-citadel `
  --subscription-id <subscription-id> --resource-group <apim-rg> --service-name <apim> `
  --api-id copilot-studio-local --api-path copilot-studio-local `
  --backend-url https://<dev-tunnel-host> --tenant-id <tenant-id> `
  --api-client-id <backend-client-id> --allowed-origin http://localhost:5174 `
  --agent-ids <existing-agent-ids>,kamervragen-knowledge-v3 --replace
```

Check the public card at
`https://<apim>.azure-api.net/copilot-studio-local/a2a-agents/kamervragen-knowledge-v3/.well-known/agent-card.json`:
it returned `protocolVersion 0.3.0`, `JSONRPC`, and the APIM `/a2a` URL.

## Step 12: OBO connector app for the Orchestrator

One connector app per trusted A2A integration, following
[OBO setup steps 1 to 3](copilot-studio-a2a-connections.md):

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-hub `
  --api-client-id <backend-client-id> `
  --display-name <prefix>-kamervragen-knowledge-v3-obo-connector `
  --preauthorize-client-ids fe053c5f-3692-4f14-aef2-ee34fc081cae --admin-consent
dotnet run --project .\src\FoundryCopilotA2A.Cli -- preauthorize-client `
  --api-client-id <backend-client-id> --client-id <v3-obo-connector-app-id>
```

`fe053c5f-3692-4f14-aef2-ee34fc081cae` is Microsoft's Azure API Connections app. A Graph query
on `oauth2PermissionGrants` for the new service principal confirmed an `AllPrincipals` grant
for `access_as_user` on the adapter. `register-hub` creates no secret; step 13 does.

## Step 13: Add the A2A agent to the Orchestrator

1. In the Orchestrator: **Agents** > **Add an agent** > **Connect to an external agent** >
   **Agent2Agent**.
2. Endpoint URL `https://<apim>.azure-api.net/copilot-studio-local/a2a-agents/kamervragen-knowledge-v3/a2a`,
   name `Kamervragen Knowledge v3 A2A`, and a description of what the specialist answers. The
   form refills name and description from the agent card after the URL is entered; retype them.
3. Authentication **OAuth 2.0**, type **Manual**. The tenant-specific authorization, token, and
   refresh URLs were pre-filled from the agent card. Client ID `<v3-obo-connector-app-id>`, any
   placeholder client secret, scopes
   `api://<backend-client-id>/access_as_user offline_access`. Select **Create**.
4. Stay on the "Your agent was created successfully!" screen. Before selecting **Next**,
   convert the generated connector:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- convert-connector-obo `
     --environment-id <environment-id> --tenant-id <tenant-id> `
     --display-name "Kamervragen Knowledge v3 A2A"
   ```

   The order matters: **Next** loads the connector definition that the Orchestrator keeps for
   good (see the stale `isSSOSupported` issue below).

   It registered the redirect URL on the connector app, switched the connector to Microsoft
   Entra ID with OBO login, replaced the placeholder secret with its own six-month secret, and
   verified one authentication type in both the Power Platform and Dataverse definitions.
5. Back in the wizard: **Next** > **Not connected** > **Create new connection** > **Create**,
   then **Add and configure**. The connect dialog shows only a display name and **Create**; no
   sign-in prompt. **Credentials to use** stays on **End user credentials**.
6. Share the connector with test users:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- share-connector `
     --environment-id <environment-id> --display-name "Kamervragen Knowledge v3 A2A" `
     --principal-id <user-or-group-object-id> --principal-type User
   ```

7. Publish the Orchestrator. Its connector consent bypass was already on; a new orchestrator
   also needs `set-connector-consent-bypass` (step 8).

### Issue: **Add and configure** needs a connection first

- Seen: in this wizard version, **Add and configure** stays disabled until a connection exists.
- Cause: the wizard requires a maker connection, but the connector's redirect URL isn't
  registered on the app until `convert-connector-obo` runs.
- First fix: on the connection screen, run `convert-connector-obo`, then create the
  connection. That worked for the maker but caused the next issue. Convert before **Next**
  instead (step 4).

### Issue: users got "Connect your account" through the Orchestrator

- Seen: the maker's test pane worked, but a non-maker user (web UI → Orchestrator) got
  "Kamervragen Knowledge v3 OBO — Connect your account, then select Continue". The specialist
  connector one hop further on never got a call.
- Cause: the Orchestrator stores its own copy of each connector definition, including
  `isSSOSupported`. That copy was taken when **Next** opened the connection screen, while the
  connector still had the wizard's generic OAuth 2.0 definition, so `isSSOSupported` was
  `false`. With `false`, Copilot Studio asks the user to connect instead of creating an OBO
  connection silently.
- How it was found: in Copilot Studio's IndexedDB (`BotContent/<bot-id>/<environment-id>`,
  store `ConnectorDefinitionStore`), the A2A connector had `isSSOSupported: false` and a
  `changedTime` equal to its creation time, one minute before the conversion. Every working
  OBO connector had `true`. Connector resource, Dataverse record and app registrations were
  identical apart from IDs.
- Not fixed by: rerunning `convert-connector-obo`, publishing, saving the connected agent,
  **Refresh agent card**, or clearing the browser's IndexedDB. The copy lives server-side.
  **Refresh agent card** also overwrites the connected agent's name and description.
- Fix: recreate the connected agent with the order in step 4: **Create**, convert, then
  **Next**. The new connector (`Kamervragen Knowledge v3 A2A`) was stored with
  `isSSOSupported: true` and the conversion time as `changedTime`. Then turn off the old
  connected agent and publish.
- Later: the old connector's copy changed to `true` at 14:01 on its own, about 50 minutes
  after it was taken and 3 minutes after the orchestrator publish. The trigger is unknown;
  don't rely on it. Details and a reusable checklist:
  [Silent on-behalf-of connections](silent-obo-connections.md).

### Issue: the connection consent pop-up was blocked

- Seen: "The connection consent pop-up window has been blocked by the browser" when
  **Create** was clicked through browser automation.
- Fix: click **Create** again (the second click created the connection without a pop-up), or
  click it by hand in the same tab.

## Step 14: Verify the chain

In the Orchestrator test pane, "Gebruik de agent Kamervragen Knowledge v3 OBO: welke Kamervragen
gaan over stikstofdepositie? Geef de bron." answered with **Responding agent: Kamervragen
Knowledge v3** and three `tweedekamer.nl` references. The adapter log shows the Direct Connect
call to `bots/new_KamervragenKnowledgeV3`. The full chain:

```text
User ── Orchestrator ── A2A connector "Kamervragen Knowledge v3 OBO" (OBO, api://<backend-client-id>)
     ── APIM copilot-studio-local/a2a-agents/kamervragen-knowledge-v3 ── Dev Tunnel ── adapter
     ── Direct Connect (user's OBO token) ── "Kamervragen Knowledge v3 Test"
     ── connector "Kamervragen Knowledge OBO v3" (OBO) ── APIM kamervragen-knowledge ── AI Search
```

Gateway logs reach Log Analytics several minutes late. An empty result right after a test is
expected.

As a non-maker user (`rmeure`, web UI → APIM hub → adapter → Orchestrator), "Gebruik de agent
Kamervragen Knowledge v3 A2A: welke Kamervragen gaan over stikstofdepositie? Geef de bron."
answered with three `tweedekamer.nl` sources in about 50 seconds, with no connect card. That
one request silently created the user's OBO connections on both the A2A connector and
"Kamervragen Knowledge OBO v3" (the admin connections list shows them created by the user).

## Clean up

To remove the v3 chain without touching v2:

1. In the Orchestrator, remove the connected agents "Kamervragen Knowledge v3 A2A" and the
   turned-off "Kamervragen Knowledge v3 OBO", and publish. Delete both connectors, then
   `delete-app --client-id <v3-obo-connector-app-id>`.
2. Rerun `configure-citadel --replace` without `kamervragen-knowledge-v3`, remove the
   `ApiManagementDiscovery:ApiIds` entry and the Direct Connect user secret.
3. Delete the test agent: `pac copilot delete --bot <v3-agent-bot-id> --confirm`.
4. Delete the connector "Kamervragen Knowledge OBO v3" (make.powerapps.com > **Custom
   connectors**) after removing the agent that references it.
5. Rerun `configure-search-knowledge` with the v2 pair as primary and without `--also-accept`
   for v3. The preview must warn only about the v3 audience and client.
6. Delete both apps with `delete-app --client-id <v3-connector-app-id>` and
   `delete-app --client-id <v3-api-app-id>`.

## Summary of issues and fixes

| # | Issue | Fix |
| --- | --- | --- |
| 1 | Admin consent right after service principal creation reported success but created no grant | CLI now verifies the grant through Graph and retries; `grant-knowledge-consent` repairs existing apps |
| 2 | APIM policy accepted one caller; adding v3 would cut off v2 | `--also-accept` for multiple callers, plus a drop warning when updating |
| 3 | `az.cmd` breaks on `(...)`, `$select` and `--query` with commas | Use `-o json` + PowerShell, or id-based Graph URLs |
| 4 | Resource provider stores `IsFirstParty: "True"` | Harmless, same as v2 |
| 5 | Standard agent creation disabled by license in the new home page | `pac copilot extract-template` + `pac copilot create` |
| 6 | `extract-template` writes a JSON file into the current folder | Run it from a scratch folder outside the repository |
| 7 | `pac copilot status` throws a Dataverse attribute error | Use `pac copilot list` |
| 8 | Maker connection | **Allow** on the test-pane card created it silently through OBO |
| 9 | `az monitor log-analytics` extension prompt fails non-interactively | Query the Log Analytics REST API directly |
| 10 | Integrated browser sign-in redirect was aborted | Sign in once manually in that tab, then continue |
| 11 | `pac copilot publish` crashed with `Invalid response format` after publishing | Check `publishedon` through the Dataverse Web API |
| 12 | `/api/agents` failed: APIM API ID not found | Expected until `configure-citadel` creates the specialist API |
| 13 | A2A wizard's **Add and configure** needs a connection before the redirect is registered | Run `convert-connector-obo` after **Create** and before **Next** |
| 14 | Connection consent pop-up blocked under browser automation | Click **Create** again, or by hand |
| 15 | Non-maker users got "Connect your account": the Orchestrator kept `isSSOSupported: false` from before the conversion | Recreate the connected agent, converting before **Next**; no maker action refreshes the stored copy |
| 16 | Deleting the test user's connections to retest left them with "CONNECTION REPAIR REQUIRED" (HTTP 404) | Don't delete user connections; retest with another user. To recover, the user repairs the binding for each agent on the `pva-published-engine-direct` channel's connection manager page; repairing in the test pane (`pva-studio`) isn't enough. See [Repairing a user's broken binding](silent-obo-connections.md#repairing-a-users-broken-binding) |
