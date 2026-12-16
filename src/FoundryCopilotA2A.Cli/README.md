# Foundry Copilot A2A operational CLI

`FoundryCopilotA2A.Cli` is the repository's versioned operational control plane for setting up,
running, connecting, and validating the A2A sample. It turns the multi-service procedures used
by this repo into repeatable commands with input validation, ownership checks, and automated
post-change verification.

Run it from the repository root:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- <command> [options]
```

Use `--help` to list commands and `<command> --help` for command-specific arguments.

## Why this project exists in the repository

This sample crosses several independent control planes:

- Microsoft Entra app registrations, delegated permissions, consent, and redirect URIs
- Read-only Azure AI Search request replay with `test-knowledge-search --endpoint <search-root> --index <index> --request-file <json-path>`.
  It uses Azure CLI authentication, displays upstream errors or a success/result count (not documents or tokens),
  and never creates or modifies an index. Use non-sensitive queries because errors can echo request values.
- Copilot Studio direct-connect and delegated OBO authentication
- Microsoft Foundry agent cards, A2A endpoints, connections, and tools
- Azure API Management APIs, operations, and policies
- local adapter processes, Dev Tunnels, and end-to-end smoke tests

A successful setup requires these resources to agree on audiences, scopes, callback URLs, agent
IDs, A2A routes, and authentication modes. Performing those steps manually in portals or with
unrelated shell snippets is difficult to review and easy to leave partially configured.

The CLI lives beside the adapter and infrastructure because it:

1. **Versions operations with the contract.** When routes, cards, policies, or authentication
   requirements change, the matching operation changes in the same repository.
2. **Provides safe, repeatable mutations.** Commands validate URLs and identifiers, preserve
   unrelated settings, refuse unsafe replacements, and verify important changes after writing.
3. **Keeps one supported workflow.** Contributors use the same implementation in local
   development, documentation, and troubleshooting instead of accumulating one-off scripts.
4. **Makes behavior testable.** Parsing, generated policies, resource payloads, ownership
   checks, and smoke-test assertions have automated tests.
5. **Protects secrets.** Secret values and delegated tokens are read from named environment
   variables rather than accepted as command-line arguments. They are not written to source.
6. **Preserves the mock path.** The adapter can still be started and tested without Azure
   resources.

The CLI is not a general replacement for Azure CLI, Bicep, the Foundry SDK, or the provider
portals. It coordinates only the operations needed by this repository's A2A architecture.
Long-lived infrastructure remains declarative under `infra/`.

## Code organization

[Identity](Identity) groups Entra application registration, permissions and shared command
helpers. [Foundry](Foundry) separates orchestration commands, connection operations and agent
definition construction. These are stateless partial command classes, not extra service layers:
dispatch and help remain explicit in [CliApplication.cs](CliApplication.cs).

Keep side effects in visible order and build payloads separately. Small operation-specific
records can group related input, but do not add command buses, generic workflows or interfaces
for individual steps. Tests use local HTTP handlers and pure payload/input builders; no Azure
resources are needed. Run CLI tests with outputs under the repository because preview tests
locate repository assets relative to the built executable.

## What the commands do

### Identity and consent

| Command | What it does | Why it is here |
| --- | --- | --- |
| `register-app` | Creates the single-tenant backend API registration, exposes `access_as_user`, and adds the Copilot Studio delegated permission. It creates a local-development secret by default; `--no-client-secret` leaves the registration ready for managed-identity federation. | Establishes the adapter's protected API audience and same-user token exchange. |
| `register-spa` | Creates a secretless SPA registration and grants delegated access to the backend's `access_as_user` scope. | Gives the browser the minimum registration needed to call the adapter or APIM facade. |
| `register-oauth-client` | Creates a single-tenant confidential OAuth client and grants the API's `access_as_user` scope without creating a credential or callback. | Creates an isolated Copilot Studio client boundary before the platform-generated callback and approved secret store are available. |
| `enable-connector-obo` | Exposes `api://<client-id>/access_as_user` on an existing connector OAuth client, keeping its other scopes, and preauthorizes the Azure API Connections service principal on it. Idempotent; creates no credential. | Lets Copilot Studio create each user's connector connection from their sign-in (on-behalf-of login) instead of an interactive connection. |
| `convert-connector-obo` | Converts a connector generated by the Copilot Studio A2A wizard to Microsoft Entra ID with on-behalf-of login through the Power Platform API. Removes the wizard's client-credentials security definition, rotates the connector's own secret, registers its callback, and verifies the Power Platform and Dataverse definitions. | Replaces the Power Apps Security tab, which leaves a second authentication type in the solution record that can't be removed afterwards. |
| `share-connector` | Gives a user or Microsoft Entra group view-only access to a custom connector: Dataverse read access for solution connectors, the `CanView` role for environment connectors. Verifies the result. | Copilot Studio creates a user's on-behalf-of connection silently only when the user can view the connector; otherwise the user gets a "Connect your account" card. |
| `register-spa-redirect` | Adds and verifies a SPA redirect URI on an existing frontend registration, preserving other redirects and settings. | Connects a dedicated chatbot SPA to its local origin without creating another app or changing permissions. |
| `register-hub` | Creates the secretless API Hub registration, exposes its own `access_as_user` scope, grants it delegated access to the adapter API, optionally preauthorizes frontends, and optionally binds the gateway managed identity as a federated credential. | Gives the gateway its own audience so browser tokens are never valid against the adapter directly. |
| `add-federated-credential` | Adds or verifies the exact managed-identity issuer, subject, and token-exchange audience on an existing registration. | Lets the Azure-hosted handler authenticate as its API registration without a password or certificate. |
| `grant-hub-access` | Grants an existing frontend registration delegated access to the hub's `access_as_user` scope and prints the frontend setting to use. | Repoints a browser client at the hub audience without creating another registration. |
| `preauthorize-client` | Preauthorizes a client application for an API's delegated scope, preserving existing entries. | Lets a middle tier receive a scope in the OBO flow without a privileged tenant-wide consent operation. |
| `register-web-redirect` | Adds one exact HTTPS Web callback while preserving existing callbacks. | Completes a Copilot Studio OAuth client after the platform generates its callback URL. |
| `consent` | Uses device-code authentication to record a per-user delegated Copilot Studio grant. | Supports development tenants where tenant-wide admin consent is not used. |
| `grant-foundry-consent` | Adds only Foundry's `https://ai.azure.com/user_impersonation` delegated permission to the existing backend registration and grants tenant-wide consent. | Allows the adapter to exchange the caller token for a same-user Foundry token without broad application permissions. |
| `register-foundry-redirect` | Adds the exact generated Azure APIM consent callback as a Web redirect on the existing backend registration. | Completes the redirect prerequisite for a native Foundry OAuth A2A connection while preserving existing redirects. |
| `delete-app` | Deletes a temporary app registration and service principal by client ID. | Provides explicit cleanup for registrations created during the repro. |

### Local runtime

For an existing dedicated chatbot registration:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-spa-redirect `
  --tenant-id <tenant-id> --client-id <chatbot-spa-client-id> `
  --redirect-uri http://localhost:5174/auth-redirect.html
```

The operation is idempotent, verifies the saved redirect list, and uses the Azure CLI identity
in the explicitly selected tenant. No client secret or new consent grant is created.

| Command | What it does | Why it is here |
| --- | --- | --- |
| `run-mock` | Starts the adapter with the deterministic mock backend and explicit anonymous-development mode. | Exercises the A2A contract and frontend without Azure resources or credentials. |
| `run-knowledge` | Starts the separate Knowledge WebAPI with `--backend Mock` or `Azure` and an explicit loopback binding. | Exercises app-owned uploads, delegated SharePoint imports, and Responses API chat. See the [Knowledge API guide](../FoundryCopilotA2A.KnowledgeApi/README.md). |
| `create-knowledge-index` | Previews the RAG index schema; `--apply` creates only an absent index and verifies it. Omit the flag or use `--apply=false` to keep preview mode. | Sets up Search without overwriting an existing index or committing service credentials. |
| `new-skill` | Scaffolds a Knowledge API skill folder for an APIM agent (`--connector apim-a2a --agent-id`), an Azure AI Search index (`azure-ai-search`), a Graph source (`graph --source`) or Word/PowerPoint generation (`office-documents`), then validates the whole skills folder. Never overwrites a folder and rolls back on conflicts. | Makes adding a knowledge source a reviewed folder instead of code. See the [skills authoring guide](../../skills/README.md). |
| `validate-skills` | Validates every skill folder (default: the repository's `skills`) with the same rules as Knowledge API startup and lists name, connector and source or agent id. | Catches invalid skills before deployment; exits with code 2 on errors. |
| `run-adapter` | Starts the adapter against a live standard-harness Copilot Studio direct-connect URL with authentication and OBO settings. | Provides a concise local live-backend workflow without putting secrets on the command line. |
| `start-tunnel` | Runs an anonymous Dev Tunnel for the selected local adapter port, optionally reusing a persistent tunnel ID. | Gives APIM and hosted agents a stable reachable HTTPS transport endpoint; the adapter runtime itself remains authenticated. |

### Provider and gateway configuration

#### Search as a Power Platform knowledge connector (preview)

##### Standalone deployment to an existing agent (PowerShell + az + PAC)

For a Windows operator without this repository or its CLI, distribute
[Deploy-SearchObo.ps1](./Deploy-SearchObo.ps1), [SearchObo.example.json](./SearchObo.example.json)
and a trusted, secretless enhanced Search connector export. Use PowerShell 7.4+,
Azure CLI and Power Platform CLI with `pac org who --json`, `copilot clone`,
`push` and `publish` (tested with PAC 2.12.2). No repository build, custom
executable, SDK or PowerShell modules are required. Use a private local folder
outside source control: PAC clones agent content and retains rollback files.

This workflow targets a **non-solution environment connector** in the commercial
cloud and one existing agent with a single connection reference and one
`InvokeConnectorAction` using `SearchDocuments`, `Invoker` and an explicit
`connectionProperties.name`. It is not a generic Swagger importer, solution
deployment or `InvokeConnectorTaskAction` migration.

**Create only the environment connector**

Use `-ConnectorOnly` with PowerShell 7.4+ and Azure CLI. This mode needs no
PAC, Dataverse, agent or test-user access. Copy the example JSON, omit
`botId`, `testUserId`, `previousConnectorName` and `connectorName`, and
choose a unique `displayName`. Point `exportDirectory` at the trusted enhanced
Search export. Use the two existing, consented registrations described below.

```powershell
$config = '.\ConnectorOnly.json'
az login --tenant (Get-Content $config -Raw | ConvertFrom-Json).tenantId
.\Deploy-SearchObo.ps1 -Config $config -ConnectorOnly
```

Preview checks the tenant, environment, Entra configuration and display name
without prompting for a secret. To create later, add `-Apply`, confirm and
enter the existing **OAuth app** secret at the secure prompt. The script
creates and verifies one connector and prints its unique callback. Register
that exact **Web** redirect URI on the OAuth app before use. It does not
update existing connectors, change app registrations, share the connector,
create user connections or modify agents. If creation succeeded but verification
failed, inspect the returned resource name before retrying.

**Create and switch in one run**

With PAC signed in, use the full example including `botId`, `testUserId` and
`previousConnectorName`, but omit `connectorName`. Choose a new display name.
This replaces the existing Invoker `SearchDocuments` binding, not a second
knowledge source. Preview first:

```powershell
.\Deploy-SearchObo.ps1 -Config .\CreateAndSwitch.json -CreateAndSwitch
# After verifying the gateway prerequisites below:
.\Deploy-SearchObo.ps1 -Config .\CreateAndSwitch.json -CreateAndSwitch -Apply -GatewayReady
```

Enter the OAuth app secret at the secure prompt. Keep the script open while
an administrator adds the returned **Web** redirect to the OAuth app without
removing existing URIs. Type `VERIFY` to recheck Entra and the agent binding,
share CanView, create the Dataverse reference and switch the draft. Add
`-Publish` only to publish the entire verified draft. If interrupted after
creation, set `connectorName` to the printed resource name, omit
`-CreateAndSwitch` and follow the pinned connector workflow below.

**Which client ID goes where?**

For both JSON fields, copy **Application (client) ID** from the app registration's
**Overview** in Microsoft Entra ID, not the object ID.

| JSON field | App registration | Where it is used |
| --- | --- | --- |
| `apiClientId` | Backend API protected by APIM | The connector's Resource URL is `api://<apiClientId>`. This app exposes `apiScope`. |
| `oauthClientId` | Custom connector OAuth app | The connector's **Client ID**. This app owns the client secret and Web redirect URI, requests the API's delegated permission, and exposes `connectorScope`. |

**Azure API Connections** is a third, Microsoft-owned client. Enter its ID
under **Expose an API > Authorized client applications** on the **connector
OAuth app** for `connectorScope` (step 2 below), not in either JSON field.

**Administrator handoff before running the script**

1. Follow [Microsoft's OBO registration instructions](https://learn.microsoft.com/microsoft-copilot-studio/advanced-custom-connector-on-behalf-of).
   Create two dedicated single-tenant registrations or verify an existing pair.
   For the API expose enabled delegated `api://<apiClientId>/<apiScope>`
   with admin consent and v2 access tokens. On the connector app request that
   delegated permission and grant tenant-wide admin consent, not an application role.
   For existing apps, review **all** requested permissions before granting consent.
2. On the connector app expose `api://<oauthClientId>/<connectorScope>`. Set
   `connectorConsentType` to `Admin` for the Admins-only experiment, `User`
   for the documented Admins-and-users control. Under **Authorized client
   applications** authorize Azure API Connections
   (`fe053c5f-3692-4f14-aef2-ee34fc081cae`) for this exact scope. Create a
   client password and deliver it securely. Never put credentials in the export,
   config, command line or transcript. The script checks for a valid password
   date, not whether a particular password is correct.
3. For a new identity pair, have the gateway owner back up the policies and
   authorize the exact new API audience and OAuth caller together, preserving
   existing pairs, tenant, scope and document ACL checks. For a second OBO hop
   to Azure AI Search, grant the **API app** delegated Search `user_impersonation`
   with admin consent, configure federated trust for APIM's managed identity
   (tenant issuer, identity principal ID as subject, `api://AzureADTokenExchange`
   audience), and route both SearchDocuments and GetItems exchanges to the API
   app matching the validated audience. Do not just append two independent
   allowlists. Verify the policies before acknowledging `-GatewayReady`.
4. Grant the operator the rights below. Do not assign administrator roles to
   the end-user test account. Resolve unknown agent consent bypass with an administrator;
   this script **does not change consent**, app registrations, APIM or agent sharing.

| Operator check or write | Access to request if blocked |
| --- | --- |
| Read app, enterprise app, grants and enabled test user | Azure CLI access to Graph and a directory role permitted to read applications, service principals, users and delegated grants |
| Create or share connector | Environment Maker with connector creation allowed by environment policies; owner/share rights on a reused connector |
| Read and switch binding | Dataverse organization membership, self privilege lookup, Agent read/write, Agent Component read/write and Connection Reference read/create, plus any required append privileges |
| Clone, push and publish | PAC signed in as the same operator, Copilot Studio authoring license and Editor on the agent |

**Operator steps**

Copy the sample to `config.json`. Fill in the GUIDs (client IDs for apps,
object ID for the test user), APIM HTTPS base URL including the API path, and
the agent's current connector **resource name**, not its display name. Place
`apiDefinition.json` and `apiProperties.json` in `export` beside the config.
Use the target gateway's enhanced GET `/search` export, not a production secret
or a file with environment-variable placeholders. Use a distinct display name
for each experiment. To reuse an existing connector, add `"connectorName":
"shared_..."` before starting and skip creation.

`connectorScope` and `apiScope` independently default to `access_as_user`.
Use bare, case-sensitive delegated names, not URIs or `.default`. For example,
keep `connectorScope` as `access_as_user` for Azure API Connections
preauthorization and set `apiScope` to `Search.Query.All` if the backend
exposes that permission and APIM validates it. The latter is checked against
the requested permission and tenant-wide grant and used in Swagger and OAuth.
Changing the config does not update registrations or a pinned connector.

For a fresh pair, pass the same `--api-scope Search.Query.All` to
`register-knowledge-api`, `register-oauth-client` and, if retrying consent,
`grant-knowledge-consent`. Omit the option for `access_as_user`. For the
Admin-only experiment use `enable-connector-obo --client-id <oauthClientId>
--admin-only-scope`; this keeps the connector scope name `access_as_user`
and refuses to convert an existing User scope. The gateway must validate the
custom scope for this caller/audience pair, not for other clients.

```powershell
$config = '.\config.json'
$c = Get-Content $config -Raw | ConvertFrom-Json
az login --tenant $c.tenantId
pac auth create --environment $c.environmentId
pac org who
.\Deploy-SearchObo.ps1 -Config $config
```

Preview makes authenticated reads only. The deployment plan distinguishes
existing access, references and bindings from changes and shows whether the
entire agent would be published. It checks the tenant, PAC environment
and Dataverse identity, enabled scopes, preauthorization, delegated grant,
current agent binding, effective agent write access, relevant Dataverse
privileges and name collisions. Read access cannot prove every write will be
authorized. On denial, stop and have the indicated owner grant the minimum
missing rights or take over with the same config. Refresh sign-in after PIM
activation. There is no automatic elevation.

**Silent OBO readiness** is advisory, not a write authorization check.
The script reads the four first-party enterprise apps, agent consent bypass
(Power Platform API `CopilotStudio.AdminActions.Invoke` and an active admin
role), and, for a pinned connector, the test user's connections (Power Platform
administrator). A 403 means unknown, not disabled. Use another unconnected
user for a fresh test; never delete connections to repeat it.

After a test, compare the [authentication chain](../../docs/silent-obo-connections.md#interpreting-entra-sign-ins)
using the UTC question or connection creation time. This optional preview
requires `connectorName`, Graph `AuditLog.Read.All`, Reports Reader or
equivalent and sign-in log licensing. It cannot be combined with `-Apply`.

```powershell
.\Deploy-SearchObo.ps1 -Config $config -SignInAtUtc '2026-01-15T09:30:00Z'
```

This checks the configured user within five minutes either side of the timestamp,
using Azure CLI and Graph beta directly. No diagnostic script or snapshot is
required. A matching session is supporting evidence, not proof of silent creation.

```powershell
# Only when connectorName is omitted: confirm creation, then enter the secret.
.\Deploy-SearchObo.ps1 -Config $config -Apply
```

Without `-CreateAndSwitch`, creation stops before sharing or switching. Pin the returned `shared_...` name
as `connectorName` in the config. Have the administrator add the printed exact
callback as a **Web** redirect on the connector OAuth app. If the run stops
after creation, look up the resource in Power Apps and verify its identity;
do not create another connector. New Dataverse connection references inherit
the publisher prefix from the existing logical name (for example `cr123_`).
A reused connector is never republished and
does not require entering a password.

```powershell
# Check the pinned resource and callback. Review every planned change.
.\Deploy-SearchObo.ps1 -Config $config -Apply -GatewayReady -WhatIf
# Grant direct CanView if needed, create the reference if missing and push the draft.
.\Deploy-SearchObo.ps1 -Config $config -Apply -GatewayReady
# Review the entire draft first. This publishes ALL pending changes to the agent.
.\Deploy-SearchObo.ps1 -Config $config -Apply -GatewayReady -Publish
```

All writes require `-Apply` and prompt for confirmation by default. The
script does not create a user connection. Verify silent creation separately
using the [first-use procedure](../../docs/silent-obo-connections.md#monitor-silent-first-use-for-a-search-connector).
For an A/B comparison record the exact connector, consent type and channel,
and use a test account without a prior connection for each trial.

**Partial failure:** Completed changes persist. Check Power Apps and the agent
draft before retrying. With the same pinned configuration the script checks
existing direct rights, reference and binding before writing. If PAC reports a
publish error, check `publishedon` before republishing. To revert the binding,
review the two saved originals beside the cloned project, restore the reference
file and original topic in a fresh clone after checking for concurrent edits,
then push and publish with PAC. This does not revoke access or remove resources.

##### Provision from PowerShell using an existing enhanced export

Use a managed Windows machine with the .NET 10 SDK (or compatible SDK and
.NET 10 runtime) and Azure CLI. Run from the repository root. Unlike the
read-only diagnostic below, this workflow runs the provisioning CLI.

1. Create `.azure\search-connector.local\export` and copy in the secretless
   `apiDefinition.json` and `apiProperties.json` produced by `configure-search-knowledge`.
   Use a trusted export for the **target** HTTPS APIM endpoint. It must include the
   five tabular discovery/data operations and `SearchDocuments` (`GET /search`).
   Generic Swagger, solution imports and environment-variable substitution are not supported.
2. Save this as `.azure\search-connector.local\config.json`, replacing the placeholders:

```json
{
  "tenantId": "<Entra tenant GUID>",
  "environmentId": "<Power Platform environment GUID>",
  "exportDirectory": ".\\export",
  "displayName": "Documents Knowledge",
  "apiDisplayName": "Documents Knowledge API",
  "oauthDisplayName": "Documents Knowledge OAuth",
  "groupIds": ["<Entra security group object GUID>"]
}
```

`exportDirectory` is relative to the configuration file. `displayName` names the
custom connector; the other names identify two new, dedicated single-tenant apps.
Supply one or more distinct security groups for connector view access. Never put
credentials in the configuration or export.

3. Preview locally. Check the tenant, environment, APIM destination, names and
   groups. Preview does not check live permissions, name availability or APIM.

```powershell
$cli = '.\src\FoundryCopilotA2A.Cli'
$config = '.\.azure\search-connector.local\config.json'
dotnet run --project $cli -- provision-search-connector --config $config
```

4. To apply, sign in with rights to read groups, organization and grants, manage
   app registrations and service principals, grant tenant-wide delegated consent,
   and create and share connectors in the target environment. The Azure API
   Connections service principal must already exist. Do not switch Azure CLI
   accounts during the run.

```powershell
az login --tenant (Get-Content $config -Raw | ConvertFrom-Json).tenantId
if ($LASTEXITCODE -eq 0) {
    dotnet run --project $cli -- provision-search-connector --config $config --apply
}
```

Apply creates both apps and service principals, verifies tenant-wide `access_as_user`
consent, preauthorizes Azure API Connections, and binds the export in memory.
It publishes an environment connector with OBO enabled, registers its unique
callback and grants `CanView` to the groups. The six-month credential is sent
to Power Platform, not saved in the export or state. Plan renewal separately.

**Recovery:** Keep `config.json.state.json` with the original inputs in the
Git-ignored local directory. It records IDs and an input fingerprint. Rerun the
same command to resume recorded resources without republishing or rotating the
credential. Changed inputs (including group membership in the list), missing
recorded resources and unrelated name collisions stop the run. This is not a
transaction: if creation failed before an ID was recorded, inspect the resource
and resolve the collision before retrying. Do not discard state to force a retry.

**Before first use:** APIM and agents are unchanged. Have the APIM administrator
verify the printed audience and OAuth caller against the API policy. Add the
connector to the agent with end-user credentials (`Invoker`), configure agent
consent bypass, publish and test with a non-maker who has no existing connection.
See [silent OBO connections](../../docs/silent-obo-connections.md).

##### PowerShell-only diagnostic (no executable download)

Send just [Test-SearchObo.ps1](./Test-SearchObo.ps1) through an approved channel.
It runs on Windows PowerShell 5.1 or PowerShell 7 on Windows with a browser and
network access. No modules, SDK, Azure CLI, executable download or client secret
are needed. Use your organization's normal script approval/signing process.

Complete the [tenant setup](#one-time-tenant-setup) once. In the folder containing
the script, run the following with the actual **connector**, not agent, display name:

```powershell
.\Test-SearchObo.ps1 -TenantId "<tenant-guid>" `
  -AdminClientId "<diagnostic-app-client-guid>" `
  -EnvironmentId "<environment-guid>" `
  -UserId "<affected-user-Entra-object-guid>" `
  -DisplayName "Kamervragen Knowledge OBO v3" `
  -BotId "<optional-dataverse-bot-guid>"
```

For duplicate display names
substitute `-ConnectorName "shared_..."` for `-DisplayName`. Omit `-BotId` to skip
agent consent and Dataverse agent checks. Sign in **once per run** as an administrator.
The script requests `offline_access` at sign-in and uses the refresh token in memory
to obtain separate access tokens for PowerApps Service, Dataverse, Power Platform and
Microsoft Graph as needed. It uses a temporary localhost callback and writes no token
cache. If Entra requires interaction (for example MFA or consent), or doesn't issue a
refresh token, use the same administrator for any additional browser prompt.
It reads configuration and connection metadata, not conversations or Search data.

The script shows numbered stages with elapsed time and a progress bar in supported
hosts. Add `-Verbose` to see sign-in attempts and timings for each API request.
The final report counts automated passes and failures; review `[CHECK]` items
separately. Pipe to `Tee-Object -FilePath .\SearchObo-report.txt` to save the report
without the progress messages.

Run once before and once after the affected non-maker asks a question in the test
pane, **without clicking Create**. Compare the user connection timestamps and
statuses. If a new connection appears without a prompt and the query succeeds,
that is evidence of silent creation. Don't delete existing connections to retest.
`[FAIL]` sets `$LASTEXITCODE` to 1. An inconclusive `-WatchFirstUse` with no
failures exits 2. A terminating error means the check is incomplete.
Even with exit 0, follow `[CHECK]` items: direct grants don't cover group membership,
and the browser cache and test-pane binding require
[separate verification](../../docs/silent-obo-connections.md#verify).

With `-BotId`, the script reads the agent's `publishedon` timestamp and active
[agent components](https://learn.microsoft.com/power-apps/developer/data-platform/webapi/reference/botcomponent).
It recognizes JSON actions and the designer's block-style `InvokeConnectorAction` and `InvokeConnectorTaskAction`
YAML, resolves logical names through [connection references](https://learn.microsoft.com/power-apps/developer/data-platform/webapi/reference/connectionreference),
and checks only actions matching the selected connector. It reports `Invoker`
versus maker credentials and any explicit `isSSOSupported` flag on the action.
No match or missing metadata is inconclusive, not a failed SSO check. Component
bodies are processed in memory and not printed. A component modified after
publication is a reason to compare versions, not proof of a runtime difference.
The script cannot read a published runtime snapshot or the maker's browser
[stored connector copy](../../docs/silent-obo-connections.md#check-the-stored-connector-copy).

Graph password metadata is checked for current validity and expiry within 30 days.
No active password is a `[CHECK]`, not proof of an expired connector credential.
Graph does not identify which password the connector uses. No password values
or hints are printed.

The script lists the actual connector operations rather than requiring `GET /search`.
It checks tenant-wide grants for the configured API and delegated scopes. For
`.default` or an empty scope list it checks static delegated permissions for the
identified resource. A missing or ambiguous resource is **not** evidence of consent.

For solution connectors it checks effective Dataverse `ReadAccess` for the user.
It resolves [Power Platform text variables](https://learn.microsoft.com/connectors/custom-connectors/environment-variables)
such as `@environmentVariables("publisher_ClientId")` in the client ID, resource,
scopes, callback, OBO flag, host and base path. These are **not** local shell
variables. Secret variables and client secrets are not requested. Values are
current Dataverse values; resave the connector after changing one to update the
runtime configuration. If the client ID cannot be resolved to a GUID, the script
reports a failure and skips Graph checks rather than throwing a conversion error.

##### Optional runtime evidence

See the [first-use procedure and PowerShell example](../../docs/silent-obo-connections.md#monitor-silent-first-use-for-a-search-connector).
`-AgentYamlPath` with `-BotId` checks the exported task against the selected
connector and reads its definition-level SSO flag. The reader targets the
designer's plain block format, not arbitrary YAML. `-SnapshotPath` adds local
analysis of the original test-pane `dialog.json` for that bot, user and task.
`-WatchFirstUse` polls every three seconds for up to `-TimeoutSeconds` (default
120). These options extend the regular signed-in diagnostic; no export, query
or document content is uploaded. A successful snapshot alone does not prove
automatic creation.

`-CheckSignInLogs` queries [Microsoft Graph beta sign-ins](https://learn.microsoft.com/graph/api/signin-list?view=graph-rest-beta)
for the affected user within five minutes either side of the first matched
action (or live test start). It checks interactive and non-interactive events
for the [silent OBO chain and interactive fallback](../../docs/silent-obo-connections.md#interpreting-entra-sign-ins).
Results include UTC times, credential types, error codes and Conditional Access
status where available. Session IDs are compared in memory, never printed.
Events can be delayed, aggregated or outside retention. Missing events and
unavailable policy details are not evidence of successful authentication.

##### One-time tenant setup

Use a dedicated single-tenant public client app registration, not the Search
connector's confidential client. Under Authentication, add the **Mobile and desktop
applications** platform with redirect URI `http://localhost`. In **Entra ID >
App registrations > diagnostic app > API permissions > Add a permission**, select
**Delegated permissions** (not application permissions) and grant tenant admin
consent. A run with `-BotId` uses the first four rows; the last two apply only
to optional sign-in diagnostics. No client secret, Search
query permission or APIM subscription key is needed by the diagnostic app.

| API | Delegated permission | When needed | Signed-in operator access |
| --- | --- | --- | --- |
| PowerApps Service | `User` | Always: connector, environment and user connection inventory | Inspect the connector and list environment connections as administrator |
| Microsoft Graph | `Directory.Read.All` | Always: application, password metadata, service principals and delegated grants | A [role that can read delegated grants](https://learn.microsoft.com/graph/api/serviceprincipal-list-oauth2permissiongrants?view=graph-rest-1.0#permissions) |
| Dynamics CRM | `user_impersonation` | Solution connectors, environment variables **or** `-BotId` | Dataverse read privileges for relevant records: Connector, User and effective access, environment variable definitions/values, and for `-BotId`, Agent, Agent Component and Connection Reference |
| Power Platform API | `CopilotStudio.AdminActions.Invoke` | `-BotId`: read connector consent bypass | Active Power Platform Administrator, AI Administrator or Global Administrator role |
| Microsoft Graph | `AuditLog.Read.All` | Only for `-CheckSignInLogs` | Reports Reader or another supported role and appropriate Entra licensing |
| Microsoft Graph | `Policy.Read.ConditionalAccess` or `Policy.Read.All` | Optional: applied policy counts in sign-in events | Security Reader or another supported Conditional Access reader role |

Grant these permissions to the **diagnostic public client** (`-AdminClientId`),
not `oauthClientId` or `apiClientId`. Prefer `Policy.Read.ConditionalAccess`
over the broader `Policy.Read.All`; you do not need both. Restart the script
after consent so its Graph `.default` request picks up the new grant.

**Agent export and snapshot:** No additional delegated permission is needed
to read these local files. The script does not download them. Supply a full
UTF-8 agent YAML export containing `cdsBotId`, `components`, `connectionReferences`
and `connectorDefinitions`, not a topic file. In the Copilot Studio test pane
choose **More > Save snapshot**, then extract `dialog.json`. Keep both private.
For a saved conversation, use the [first-use parameter example](../../docs/silent-obo-connections.md)
with `-CheckSignInLogs` instead of `-WatchFirstUse`. The live `-BotId` checks
still require the Dataverse and Power Platform permissions above.

**Agent HTTP 403:** Check the diagnostic app's delegated Power Platform API
permission and admin consent, activate the operator's role if eligible through
PIM, verify the bot and environment IDs, then sign in again. App consent does
not grant the operator a role. A 403 means **unknown**, not disabled. The
Dataverse and Graph checks run independently of this result. The diagnostic
never changes consent or the agent.

##### Standalone Windows x64 diagnostic

The build machine needs a .NET 10 compatible SDK. From the repository root:

```powershell
dotnet publish src\FoundryCopilotA2A.Cli -c Release -p:SearchDiagnostics=true -o src\FoundryCopilotA2A.Cli\bin\portable
```

Distribute only `SearchOboDiagnostics.exe` through an approved channel. The executable
bundles .NET, exposes only the read-only Search diagnostic and uses browser sign-in
instead of Azure CLI. The recipient needs a Windows x64 laptop with a browser, network
access, permission to run the executable and writable temporary storage for .NET's
native libraries. No SDK, shared runtime, PowerShell modules or local admin install is
required. The build is unsigned unless your organization signs it.

After the same [tenant setup](#one-time-tenant-setup), run from the executable's folder:

```powershell
.\SearchOboDiagnostics.exe --tenant-id "<tenant-guid>" `
  --admin-client-id "<diagnostic-app-client-guid>" `
  --environment-id "<environment-guid>" `
  --user-id "<affected-user-Entra-object-guid>" `
  --display-name "Kamervragen Knowledge OBO v3"
```

Sign in as the same administrator if the browser opens twice. The affected user is
identified by `--user-id`, not by the administrator's sign-in. Follow the before/after
test below. The normal CLI also accepts `--tenant-id` and `--admin-client-id` together
for browser authentication.

##### Running from source with Azure CLI

To troubleshoot a test-pane connection prompt in another environment, sign in with
`az login --tenant <tenant-id>` as an administrator with Power Platform environment
connection-list access, connector read access and Graph application/grant read access.
Use the **connector** display name from the agent's Search topic, not the agent name.
Run from the repo root, once per connector:

```powershell
dotnet run --project src\FoundryCopilotA2A.Cli -- diagnose-search-obo `
  --environment-id <environment-guid> --user-id <affected-user-Entra-object-guid> `
  --display-name "Kamervragen Knowledge OBO v3"
```

Use the connector's actual display name in the target environment.
For duplicate names use `--connector-name shared_...` instead of `--display-name`.
The command only reads metadata; it does not invoke Search or change connections.
`[FAIL]` or an API error returns nonzero. `[CHECK]` requires manual verification even
on exit 0. In particular, a missing direct grant does not rule out group access.

Run before and after a non-maker asks a Search question in the test pane without
clicking **Create**. A new user-owned connection during the turn plus a successful
answer without a prompt is evidence of silent creation. An existing connection
does not establish this. Never delete it to retest. Check the agent's `Invoker`
setting, [stored SSO flag](../../docs/silent-obo-connections.md#check-the-stored-connector-copy),
`get-connector-consent-bypass` and **More > Manage connections** (`pva-studio`)
separately. Use a fresh test user if a connection already exists.

Use the CLI to expose an existing Azure AI Search index as an **enhanced/tabular**
connector, rather than an action-only connector. It implements the five CDP discovery
and query routes and exports `tabular` / `federatedKnowledgeSource` capabilities.
The same connector also exposes one visible **Search documents** action for explicit
retrieval with citations (see below). No new compute is deployed and the mock backend is unchanged.

1. Run `register-knowledge-api --display-name <name> --preauthorize-azure-cli`.
   This creates a dedicated single-tenant API audience with an admin-only delegated
   `access_as_user` scope. The optional CLI preauthorization permits delegated smoke tests.
2. Run `register-oauth-client --api-client-id <id> --display-name <name> --admin-consent`.
   This creates a separate confidential client and grants consent for that API scope only.
   The consent is verified through Microsoft Graph and retried: consent given right after
   the service principal is created can report success without storing a grant. Repair an
   existing client with `grant-knowledge-consent --api-client-id <id> --oauth-client-id <id>`.
3. Run `configure-search-knowledge --subscription-id <id> --resource-group <apim-rg>
   --service-name <apim> --search-resource-group <search-rg> --search-service <search>
   --index <index> --fields <comma-separated-scalar-fields> [--citation-field <public-url-field>]
   --tenant-id <id> --api-client-id <id> --oauth-client-id <id> --output-directory <new-directory>`.
   Inspect the preview, then repeat with `--apply`. The output directory should be outside
   source control: these files contain deployment-specific addresses and application IDs.
4. Run `test-search-knowledge --gateway-url <https-apim-api-base> --api-client-id <id>
   --index <index>` after RBAC propagation. It checks OAuth rejection, all five routes,
   result projection, semantic search, invalid query rejection, dataset isolation and
   the search action (distinct HTTPS citation URLs, parameter bounds).
5. Run `publish-search-connector --directory <export-directory> --environment-id <guid>`.
   Azure CLI must be signed into the intended tenant. To update the connector this
   workflow already created, supply its exact Power Platform resource name with
   `--existing-connector-name`. To create a separate connector, use `--display-name <name>`.
   The command publishes the OpenAPI definition and enhanced
   capabilities through the Power Platform resource provider, creates a six-month client
   secret in memory, verifies `federatedKnowledgeSource` and `CDPTabular1`, then registers
   the generated per-connector OAuth callback. It never prints or writes the secret.
   Each connector gets its own secret on the shared OAuth client, named
   `Power Platform connector <display name> (<environment id>)`; republishing revokes only that
   connector's earlier secrets. Rotate the credential before expiry. The export itself remains
   secretless.
   Add `--on-behalf-of-login` (after `enable-connector-obo --client-id <oauth-client-id>`) so
   Copilot Studio creates each user's connection from their sign-in. The command refuses the
   flag until the OAuth client is prepared, and verifies the saved setting. Without the flag the
   connector is saved with on-behalf-of login disabled and every user needs an interactive
   connection. The setting only changes OAuth, so republish in place with
   `--existing-connector-name`; existing connections keep working. Then run `share-connector`
   for the agent's users or their group: Copilot Studio creates the connection silently only
   for users who can view the connector.
6. Create a user connection in Power Platform. In a standard-harness Copilot Studio agent,
   choose **Add knowledge > Advanced**, select the connector, dataset `default` and the
   index table. Preview availability, DLP policy and environment settings can affect discovery.
   Adding knowledge to a particular agent and publishing that agent are separate actions.

The APIM service must already have a system-assigned identity. Deployment grants it
**Search Index Data Reader at Search service scope** (all indexes in that service); only
the configured index is reachable through this API. Every route validates the dedicated
tenant, audience, delegated scope and connector/CLI client IDs. Backend calls replace the
user token with APIM's managed identity: **this is shared index access, not per-user Search
document security**. Do not use this model for an index requiring document-level user ACLs.

The query route supports `$filter`, `$select`, `$orderby`, `$top`, `$skip`
(0..100000) and optional `$search`. `$top` above 1000 (Search's page limit) is clamped,
and the remainder is paged through `@odata.nextLink`. Query keys and values are URL-decoded
once before validation. Unsupported query options and projections return errors, not empty
success results. Only explicitly allowlisted retrievable scalar columns are exposed; do not
include private storage paths. Filters use Azure AI Search OData semantics, and metadata
advertises only the index's actual filterable/sortable fields. Searchable string columns
also advertise `contains` and `startswith`, because the Copilot Studio knowledge planner
expresses topic questions as these text functions. APIM rewrites them to
`search.ismatch('<terms>', '<column>', 'simple', 'all')` (`startswith` uses a prefix term)
and reuses the terms as the semantic query for ranking. This is analyzed full-text matching,
not exact substring semantics. Without these functions, an index whose text fields are
searchable but not filterable offers the planner no way to search by topic.
Include the Search index key column in the field allowlist: metadata then marks it as the
required primary key (`x-ms-keyType: primary`), and every result row includes it even when
`$select` omits it, so each row has a stable identity.
The connector exposes the index as a table named after it with every character outside
`[A-Za-z0-9_]` replaced by `_` (for example `kamervragen-openai` becomes `kamervragen_openai`);
backend calls still use the real index. Copilot Studio turns each knowledge question into a
generated Power Fx query that names the table unquoted, so a name such as `kamervragen-openai`
fails to compile (`GeneratedPowerFxCompileError` in the test pane's saved snapshot) and no
`GetItems` request is ever sent. After changing the exposed table name, remove and re-add the
knowledge source.
`$search` uses the existing `semantic`
configuration and Dutch query text; the preview knowledge planner decides which supported
query options to issue. Native tabular grounding is not a guarantee of hybrid/vector
retrieval. The index must already contain a semantic configuration named `semantic`.

##### ACL Docs native ACL path

The `acldocs` workflow is isolated from Kamervragen and uses native `userIds`/`groupIds`
permission filters. Microsoft Search documents object-ID ACLs and `none`, but no wildcard
`"all"` grant, so shared PDFs use an approved dynamic Entra security group for enabled tenant
users. Every chunk from a shared PDF receives the group ID; the two private PDFs receive only
their named user's object ID. User IDs, group IDs and extracted PDF text are not written to
source files.

1. Preview then create the tenant audience:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- ensure-acldocs-audience-group
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- ensure-acldocs-audience-group --apply
   ```

   Save the returned group object ID as local deployment input and wait for dynamic
   membership processing before the ACL query verification.
2. Preview and explicitly apply the four-PDF ingestion. Supply the existing Search and
   Sweden Central Document Intelligence resource endpoints plus the two user UPNs:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- provision-acldocs `
     --search-endpoint <https-search-root> `
     --document-intelligence-endpoint <https-document-intelligence-root> `
     --rmeure-upn <rmeure-upn> --admin-upn <admin-upn> `
     --audience-group-id <group-object-id>
   ```

   Add `--apply` only after reviewing the preview. Extraction uses `prebuilt-read`; the
   command prints filenames and page counts, never PDF text. It creates or resumes only an
   index bearing this workflow's ownership marker, uses deterministic page-chunk IDs and
   `mergeOrUpload`, checks every indexing response, and verifies the admin user's shared and
   private access before reporting success.
3. Create isolated identity registrations with `register-knowledge-api`, then
   `register-oauth-client --api-client-id <knowledge-api-id> --display-name "ACL Docs Connector"
   --admin-consent`. Prepare the connector with `enable-connector-obo --client-id
   <connector-client-id>`.
4. Preview/apply `configure-acldocs-obo --api-client-id <knowledge-api-id>
   --managed-identity-principal-id <apim-system-identity-object-id>`. It adds only the
   delegated Search `user_impersonation` permission, verifies tenant-wide consent and binds
   the APIM managed identity with a federated credential; it creates no secret.
5. Preview/apply `configure-acldocs-knowledge` with the existing APIM, Search, tenant and
   app IDs plus a new connector export directory. It verifies the OBO app grants and
   federation, configures only `/acldocs-knowledge`, and applies the Search OBO policy to both
   `SearchDocuments` and `GetItems`. The gateway validates the v2 token's audience against
   the knowledge API application ID (GUID); the connector still requests
   `api://<knowledge-api-id>/access_as_user`. The APIM managed identity authenticates the Search
   caller while the delegated Search token is kept in the query-source header. Caller-supplied
   query-source and elevated-read headers are deleted/overwritten; OBO failures are denied.
6. Publish the distinct connector with `publish-search-connector --directory <export-dir>
   --environment-id <environment-id> --display-name "ACL Docs Knowledge"
   --on-behalf-of-login`, then share it with the dynamic audience group using
   `share-connector --environment-id <environment-id> --display-name "ACL Docs Knowledge"
   --principal-id <group-object-id> --principal-type Group`. Attach it to the new Copilot
   Studio agent with invoker credentials and consent-card bypass; keep Kamervragen routing
   unchanged. Do not remove users' existing connection bindings to test this path.

###### Existing deployment names

New deployments use `acldocs` and `acldocs-knowledge`. For an existing deployment
following the same naming scheme, set `ACL_DOCS_PREFIX` to its three lowercase prefix
letters in the CLI process environment or an ignored `Properties/launchSettings.json`
profile. For example, `dev` selects `devdocs`, `devdocs-knowledge`, the corresponding
ownership markers, groups, federated credential and `X-DEV-Baseline` header. Command
names remain `*-acldocs*`. Check the preview before `--apply`. Use `--no-launch-profile`
with `dotnet run` to skip a local profile.

Set `VITE_ACL_DOCS_PREFIX` to the same prefix in Knowledge Chat's ignored dev settings.
In AppHost user secrets, set `AclDocsAgentId` to the deployed **full** agent ID, keep
`CopilotStudioChainTargetAgent` aligned, and supply `AclDocsEnvironmentId` and
`AclDocsSchemaName`. For the separate local RAG index, the new default is `localrag`;
retain an existing name via AppHost `Parameters:search-index`, standalone Knowledge API
`Search:Index` and the CLI's `create-knowledge-index --index` option.

###### ACL Docs validation in dev

Optional, after `configure-acldocs-knowledge`. Use the existing CopilotFE SPA, not an Azure
CLI token. Run each command without `--apply` first to preview. The first command uses
billable Document Intelligence extraction against the original PDFs, never Search.

```text
baseline-acldocs --directory search_docs --document-intelligence-endpoint <approved-endpoint> --apply

configure-acldocs-validation --subscription-id <subscription> --tenant-id <tenant>
  --resource-group <apim-rg> --service-name <apim> --api-client-id <acl-api-id>
  --connector-client-id <acl-connector-id> --spa-client-id <copilotfe-id>
  --admin-upn <admin-upn> --rmeure-upn <rmeure-upn>
  --admin-baseline <admin-count:sha256> --rmeure-baseline <rmeure-count:sha256> --apply
```

Use each labeled `count:sha256` from the first command. Regenerate after approved source or
chunking changes. The second command creates or verifies **ACL Docs Testers** with
exactly the two enabled local members, adds localhost:5175 SPA redirects, preauthorizes
`access_as_user` on the ACL API and requests security group claims for that resource.
APIM requires the group and matching user ID for the SPA. Missing claims (including group
overage) fail closed. Membership changes may require token renewal. The connector retains
its own access. No Search roles, connector exports or operation policies are changed.
See [Knowledge Chat](../FoundryCopilotA2A.KnowledgeChat/README.md#acl-docs-access-check).

To disable, repeat `configure-acldocs-validation` with the first six target arguments
(through `--connector-client-id`) and `--disable --apply`, then remove the two local ACL
settings. This restores connector-only APIM access even for existing tokens; it leaves
the group, preauthorization, group claims and shared SPA redirects intact. Review those
separately before removing shared configuration. Reapplying `configure-acldocs-knowledge`
also resets the API to connector-only.

To expose that agent through the existing web orchestrator, configure both
`AclDocsEnvironmentId` and `AclDocsSchemaName` in AppHost user secrets using the agent's
**Settings > Advanced > Metadata** values. This adds the optional `acldocs` standard-harness
catalog entry in live mode; neither value is needed in mock mode. Start the AppHost, publish
the target-specific API with `configure-citadel --agent-ids acldocs` (use `--replace` only
for an existing owned root API, preserving its backend and allowed origins), and attach its
`/a2a-agents/acldocs/a2a` runtime to the Copilot Studio orchestrator as an end-user A2A tool.
Follow the [OBO wizard order](../../docs/silent-obo-connections.md#order-of-operations):
convert the generated connector before selecting **Next**. Append `acldocs` to the existing
`CopilotStudioChainTargetAgent` setting and preserve other targets. Share connector view
access with the intended users; a solution connector requires a Dataverse group team for
group sharing, or use `--principal-type User` for each named user. Verify consent bypass on
both agents and publish both the specialist's latest knowledge configuration and the orchestrator.
This requires the normal Copilot Studio connected-agent entitlement; APIM does not remove
that requirement. See [orchestrator integration](../../docs/copilot-studio-ai-search-knowledge.md#orchestrator-integration)
and [live ACL checks](../../docs/copilot-studio-ai-search-knowledge.md#verify-document-access).
Local AppHost settings do not update the separate App Service deployment.

The admin verification does not prove rmeure or a third tenant user's result set. Verify
those through real delegated connector sessions after publication. The requested third-user
test was explicitly skipped, so do not claim independent tenant-wide validation.

##### Citation URLs and the search action

`--citation-field <field>` adds a retrievable string field to the allowlist and advertises it
as the read-only **Source URL** column. Choose only a field whose every value is a public
HTTPS link that agent users can open; check the index contents first, because the name
`metadata_storage_path` alone does not guarantee that. The enhanced connector protocol has no
documented annotation for a citation column, so whether the native knowledge planner cites
it is not guaranteed.

For explicit control, the connector also has a visible **Search documents** action
(`SearchDocuments`, `GET /search?query=<text>&top=<1..15>`, default 5). APIM runs a semantic
query with the semantic configuration's title and first content field, adds a text vector
query for every vector field whose profile has a vectorizer, over-fetches, and returns at most
`top` results with one passage per citation URL (chunks of one document collapse).
Each result has `id`, `title`, `content` and, with a citation field, `url`; values that are not
HTTPS become `null`. The CDP routes stay `internal`. In a standard-harness agent, call it from a
topic using the
[`OnKnowledgeRequested` trigger](https://learn.microsoft.com/microsoft-copilot-studio/guidance/custom-knowledge-sources).
That trigger is only available in the topic code editor. Add the action once through
**Add node > Add a tool > Connector** to create the agent's connection reference, then replace
the topic YAML:

```yaml
kind: AdaptiveDialog
beginDialog:
  kind: OnKnowledgeRequested
  id: main
  intent: {}
  actions:
    - kind: InvokeConnectorAction
      id: searchKamervragen
      input:
        binding:
          query: =System.SearchQuery
          top: 5
      output:
        kind: SingleVariableOutputBinding
        variable: Topic.SearchDocuments
      connectionReference: <connection reference logical name created by the designer>
      connectionProperties:
        mode: Invoker
      operationId: SearchDocuments
    - kind: SetVariable
      id: setSearchResults
      variable: System.SearchResults
      value: =ForAll(Topic.SearchDocuments.value, {Content: content, ContentLocation: url, Title: title})
inputType: {}
outputType: {}
```

Copilot Studio uses at most 15 results across all such topics. In this project the topic
replaced the native table knowledge source: one `GET /search` call (under 1 s at APIM) and a
cited answer in about 10 s, instead of six metadata calls and a generated Power Fx query.
[Azure AI Search as Copilot Studio knowledge](../../docs/copilot-studio-ai-search-knowledge.md)
has the measurements, all findings and a step-by-step guide.

> **Copilot Studio snapshots a connector's action list and does not refresh it.** The
> first time an agent in the environment references a connector, Copilot Studio stores its
> operations, and later connector updates are not picked up: not by republishing, clearing
> the browser cache, or removing and re-adding the action. A connector first used before
> `SearchDocuments` existed keeps a snapshot without actions, so every topic node fails with
> `ConnectorActionNotSupported` and the result variable is untyped (Power Fx "identifier not
> recognized" errors). To add or change actions, publish a connector under a **new display
> name** (`publish-search-connector --display-name <new name>`), then move knowledge sources
> and topics to it and delete the old connector. Table knowledge is unaffected, because its
> metadata is fetched at query time.

Deployment refuses an existing API or connector instead of replacing unrelated resources.
To roll out changes to an API this workflow created, rerun `configure-search-knowledge`
with `--update-policies --apply`. It upserts every operation (adding new routes such as
`/search`) and its policy. The registered connector is unchanged unless you also pass a new
`--output-directory` and republish those files with `publish-search-connector
--existing-connector-name`. Copilot Studio indexes table metadata when knowledge is added,
so remove and re-add an existing knowledge source to pick up new columns.
The API policy accepts the `--api-client-id`/`--oauth-client-id` pair plus every
`--also-accept <api-client-id>:<oauth-client-id>[,...]` pair, so several connectors with their
own app registrations can share one API. With `--update-policies`, the command reads the
current policy and warns about each audience or client the new policy would drop. See
[building the connector from scratch](../../docs/kamervragen-connector-from-scratch.md).
If deployment fails partway, inspect the reported API/app/connector before retrying;
there is no automatic broad rollback. During APIM configuration subscription protection
remains enabled until OAuth and all operation policies have been written.

Protocol references: [enhanced connectors](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connectors)
and [enhanced connector sample](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connector-sample).

For an existing deployment, use `update-a2a-cors --subscription-id <id> --resource-group <rg>
--service-name <apim> --api-ids <comma-separated-api-ids>` to preview the extension-header update.
Add `--apply` only after checking the preview. This command adds `A2A-Extensions` and
`X-A2A-Extensions` to allowed/exposed CORS headers in the live API policies. It preserves
origins, JWT/OBO rules, backend routing and operation policies, uses ETag concurrency checks,
and verifies each saved policy. It does not create APIs, create missing API policies, or
alter inherited CORS. Every selected API must already have its own CORS policy; all targets
are checked before any writes. XML-escaped ARM policy format preserves policy expressions.
If a batch fails, earlier verified changes remain applied; rerun preview before retrying.

| Command | What it does | Why it is here |
| --- | --- | --- |
| `enable-foundry-a2a` | Adds or replaces the agent card on an existing Foundry prompt agent, enables its incoming A2A protocol, validates the published card, and can run a smoke prompt. | Makes a Foundry prompt agent callable through the same A2A boundary used by the adapter. |
| `configure-foundry-chain` | Creates or reuses the Foundry project connection for a target-specific adapter A2A route, attaches it as an authenticated A2A tool, updates the bounded instruction block, and supports safe connection migration. | Configures native provider orchestration without moving orchestration logic into the adapter. |
| `configure-citadel` | Publishes a separately owned API in an existing APIM service, applies CORS/JWT/rate-limit/payload policies, and optionally creates one card/runtime API per configured Copilot Studio or Foundry agent. | Keeps APIM governance consistent with the adapter's A2A and delegated-token contract. |
| `configure-hub` | Publishes the API Hub API, whose runtime operations validate a hub-audience token and exchange it on-behalf-of the same user for an adapter-audience token before forwarding. It can configure one backend or a switchable App Service/Dev Tunnel pair. | Gives the gateway its own audience so a browser token is never valid against the adapter, without storing a gateway secret. |
| `set-hub-backend` | Switches an owned hub API between its preconfigured App Service and Dev Tunnel origins by changing one APIM named value. | Supports local debugging without republishing policy or weakening the hub token contract. |

`configure-citadel` does not provision APIM, create app registrations, store a subscription key,
or import arbitrary provider credentials. It forwards the existing delegated backend token and
only replaces APIs carrying its ownership marker. The Bicep equivalent is
[`infra/modules/citadel.bicep`](../../infra/modules/citadel.bicep).

### Contract and end-to-end validation

| Command | What it does | Why it is here |
| --- | --- | --- |
| `test-adapter` | Reads the agent card and sends an A2A 1.0 message directly to the adapter, using device code or a token read from an environment variable when authentication is enabled. | Verifies the direct A2A contract and actual answer, not only process health. |
| `test-copilot-file-upload` | Sends a synthetic TXT data-URI attachment directly through Copilot Studio Client 1.8.77, with a separate no-file control and a follow-up requiring facts only present in the file. | Investigates actual file reading on the existing SDK channel, independently of the adapter's text-only A2A input. |
| `test-adaptive-cards` | Checks a deterministic card fixture through the direct SDK and/or all four A2A 1.0/0.3 JSON/SSE combinations, including text and card-envelope fallbacks. | Separates real attachment delivery from text echoes and optionally verifies that the adapter or transparent APIM route preserves SDK card content. |
| `test-foundry` | Validates the adapter card, force-creates or updates a named anonymous `remote-a2a` Foundry connection, creates a new version of the named test prompt agent, invokes it with required tool use, and checks the returned answer. | Provides a disposable mock/repro cloud smoke test that proves Foundry can discover and invoke a reachable adapter. It is not the secured native-chain setup. |
| `test-citadel` | Checks APIM card discovery, CORS, unauthenticated rejection, JSON-RPC/SSE behavior, answer content, caller-scoped traces, and optional OBO evidence. | Verifies the complete browser/APIM/adapter contract rather than treating HTTP 200 as success. |

### Investigating Copilot Studio file input

Confirm the selected published agent's orchestration mode and **Settings > Generative AI >
File processing capabilities > File uploads** setting before testing. The probe does not
read or change those settings. With an existing delegated Copilot Studio token and direct-connect
URL securely populated in environment variables:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-copilot-file-upload `
  --direct-connect-url-env COPILOT_STUDIO_DIRECT_CONNECT_URL `
  --bearer-token-env COPILOT_STUDIO_BEARER_TOKEN
```

Add `--obo` to exchange an existing adapter-audience delegated token using
`COPILOT_STUDIO_TENANT_ID`, `COPILOT_STUDIO_CLIENT_ID`, and `COPILOT_STUDIO_CLIENT_SECRET`.
If the bearer-token variable is empty in OBO mode, the existing backend registration is used
for device-code sign-in before exchange. This requires its existing public-client configuration
and permissions; the probe does not create registrations or grant consent. Variable names can
be overridden; see command help. App-only tokens are rejected.

The command creates two conversations and an in-memory fictional shipment fixture. It requires
the cargo and unique identifiers in the summary response, then a different hidden identifier in
a follow-up without reattaching the file. It never prints connection URLs, tokens, file contents,
or provider responses. Ctrl+C cancels execution; `--timeout-seconds` bounds the SDK probe
(default 300, range 10-600, excluding initial sign-in).
The shared SDK probe transport buffers each response under a 2 MiB limit and cancellation
before the SDK deserializes it, including conversation-start responses.

Success establishes only that the tested agent read this small TXT payload through
`ExecuteAsync`; it does not certify other formats/limits, other agents, or A2A forwarding.
The Activity attachment schema alone does not establish server-side support. A failed candidate
payload, sign-in card, request failure, or ungrounded answer is not universal proof that file input
is unsupported. The Direct Line `/upload` endpoint is a different API, not a substitute used here.

### Verifying Adaptive Card delivery

Publish a dedicated Copilot Studio test topic triggered by `show adaptive card test`. Use
a **message that sends a card**, not an input-collecting form or a request for model-generated
JSON. The card should be static, contain no personal data/actions, and use this fixture:

```json
{
  "type": "AdaptiveCard",
  "version": "1.5",
  "fallbackText": "Adaptive card test: A2A-CARD-PROBE-001",
  "body": [
    { "type": "TextBlock", "text": "A2A-CARD-PROBE-001", "wrap": true }
  ]
}
```

Point the SDK and adapter at the same published agent/topic. Set
`Adapter__AdaptiveCardsEnabled=true` in the adapter process environment and restart your
test instance (or set `Adapter:AdaptiveCardsEnabled` in its local configuration).
Use the CLI's `run-adapter`/`run-mock` commands for startup; no new shell scripts are needed.

With existing credentials and URLs securely populated in environment variables:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-adaptive-cards `
  --direct-connect-url-env COPILOT_STUDIO_DIRECT_CONNECT_URL `
  --bearer-token-env COPILOT_STUDIO_BEARER_TOKEN `
  --a2a-url-env ADAPTIVE_CARD_A2A_URL `
  --a2a-bearer-token-env ADAPTER_BEARER_TOKEN
```

`ADAPTIVE_CARD_A2A_URL` is the **full runtime URL**, for example
`https://adapter.example/a2a-agents/test-agent/a2a`, not an Agent Card discovery URL.
For the router endpoint, add `--agent-id <configured-agent-id>` when needed.
SDK and A2A bearer tokens have different audiences; the command never forwards the SDK
token to the adapter. A gateway route must use its own appropriately scoped token.
`--obo` and backend-credential options work as in the file probe above. These apply only
to SDK authentication; `--a2a-bearer-token-env` remains separate.

Either URL option can be omitted to test just the other path:

- **SDK only:** starts a fresh conversation, sends the topic trigger via the existing
  string `AskQuestionAsync` overload, and requires a normal card attachment with the marker
  in a visible TextBlock. Startup/welcome cards, text echoes, JSON in text, user messages,
  hidden markers and sign-in cards do not pass.
- **A2A only:** sends four isolated requests (1.0/0.3, nonstreaming/streaming). Requires the
  keyed card envelope, identity/revision/content type, usable fallback and an ordinary
  text answer. Drains SSE through EOF, including late cards/errors; nonterminal tasks fail.
- **Both:** also compares marker-card JSON against the direct SDK result, ignoring object
  property order. Keep the fixture deterministic across conversations.

`--prompt` and `--expected-marker` override the synthetic topic/marker defaults.
`--timeout-seconds` bounds the entire card command, including authentication and SSE
body reads (default 300, range 10-600). Ctrl+C cancels. Responses are capped at 2 MiB,
cards at 64 KiB/depth 32, with five cards/256 KiB per accumulated A2A answer. Redirects
are rejected; A2A HTTP is permitted only on loopback. The SDK transport buffers each
response under the same byte limit and cancellation, including conversation startup,
so synchronous SDK JSON deserialization cannot bypass the deadline. Success prints assertions/counts,
not card contents, answers, URLs, conversation IDs or credentials. Interactive device-code
sign-in may display its required sign-in instructions.

For a local **mock-only** wire check, first run the mock with the feature enabled:

```powershell
$env:Adapter__AdaptiveCardsEnabled = 'true'
dotnet run --project .\src\FoundryCopilotA2A.Cli -- run-mock
```

In another terminal:

```powershell
$env:ADAPTIVE_CARD_A2A_URL = 'http://localhost:5099/a2a/copilot-studio'
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-adaptive-cards `
  --a2a-url-env ADAPTIVE_CARD_A2A_URL `
  --prompt 'show card example' --expected-marker 'Mock order status'
```

Repeat the live wire check using the transparent APIM runtime URL/token if configured.
A wire pass against the mock is **not** proof of live Copilot Studio delivery.
The command does not publish topics, change consent/settings, execute card actions or test
browser rendering. To finish Phase 3, send the fixture trigger in **Orchestrator Chat**
against the live route, verify the card is rendered rather than printed as JSON, and check
the usable text fallback. Live delivery remains experimental until those checks and the
live SDK/wire probes pass. Native Foundry/Copilot Studio delegation and `Action.Submit`
remain separately gated.

## Safety and ownership model

- The CLI uses the current Azure CLI login for authorized management operations. It does not
  perform `az login` on the user's behalf.
- Client secrets and existing bearer tokens must come from environment variables. Commands that
  need them intentionally reject command-line secret values.
- APIM replacement is opt-in through `--replace`. Only APIs marked as owned by
  `configure-citadel` can be replaced; unrelated and pre-existing hosted APIs are left alone.
- APIM APIs remain closed while a configuration update is incomplete, preventing a failed update
  from leaving an unprotected runtime.
- Foundry card replacement is opt-in through `--replace-card`.
- Foundry connection reuse or migration must be explicit. A changed tunnel URL does not silently
  retarget an existing provider-managed connection.
- `test-foundry` is intentionally mutating: it force-updates the named test connection and creates
  a version of the named test agent. Use unique disposable names; use `configure-foundry-chain`
  for the secured OAuth workflow.
- Smoke tests inspect cards, payloads, answers, and traces where applicable. They do not report
  success merely because an endpoint returned a successful HTTP status.

## Typical workflows

### Azure-independent development

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- run-mock
```

In another terminal:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-adapter `
  --base-url http://localhost:5099 `
  --expected-output-pattern "mock"
```

### Local adapter behind an existing APIM service

1. Start the adapter with `run-adapter` or the Aspire AppHost.
2. Expose its port with `start-tunnel`.
3. Run `configure-citadel` against the existing APIM service.
4. Run `test-citadel` with a delegated token stored in an environment variable.

See the [local Citadel guide](../../docs/citadel-local.md) for the complete command template.

### Native Foundry orchestration

1. Use `enable-foundry-a2a` if the existing Foundry prompt agent does not yet expose incoming A2A.
2. Publish the approved specialist route with `configure-citadel --agent-ids ...` when APIM is
   required on that leg.
3. Use `grant-foundry-consent` and `register-foundry-redirect` for the backend registration.
4. Use `configure-foundry-chain` to create or migrate the target-specific A2A connection and tool.
5. Validate the direct adapter, Foundry, and APIM legs with the matching `test-*` commands.

The CLI configures the provider-managed connection and tool, but the Foundry or Copilot Studio
agent remains the orchestrator. The adapter does not implement a hidden local Agent A-to-Agent B
sequence.

## Exit behavior

| Exit code | Meaning |
| --- | --- |
| `0` | Command completed successfully. |
| `1` | External process, HTTP, JSON, or unexpected operational failure. |
| `2` | Invalid input or a refused unsafe operation. |
| `130` | The user canceled the command. |
