# Azure AI Search as Copilot Studio knowledge: findings and how-to

Last verified: 2026-12-04

This document records what we learned exposing an existing Azure AI Search index to
standard-harness Copilot Studio agents through APIM and a Power Platform enhanced connector.
It ends with a step-by-step guide for the setup that performed best: calling the
connector's **Search documents** action from a custom knowledge topic.

The measurements come from one development environment and a single Dutch question
("Welke Kamervragen gaan over stikstofdepositie? Geef de bron.") against the Kamervragen
index. Treat them as indicative, not as a benchmark. The CLI reference for every command
used here is in the [operational CLI README](../src/FoundryCopilotA2A.Cli/README.md#search-as-a-power-platform-knowledge-connector-preview).

## From Orchestrator Chat to the Kamervragen index

This is the **API Hub frontend + per-agent A2A callback + Search documents** path.
The dev registration display names and their declared permissions below were checked in
Entra on 2026-12-10. This is a configuration map, not a trace of a particular request.
The three APIM visits use **different policies and token audiences**; they are not
three exchanges performed by the same app.

| Hop | Who acts, and what is called | Access token presented to the destination |
| --- | --- | --- |
| 1. Browser -> APIM `/hub` | The signed-in user opens Orchestrator Chat. MSAL authenticates as `fca2a-dev-frontend-spa` (authorization code + PKCE, SPA redirect URI, no secret) and requests the **hub** scope. | Audience: `fca2a-dev-hub-api`; delegated `access_as_user`. The browser never needs a Power Platform or Search token. |
| 2. APIM hub -> entry handler | APIM validates the hub token. Acting as `fca2a-dev-hub-api`, it exchanges that user assertion on behalf of the user (OBO) for a handler token and forwards the request. APIM's managed identity authenticates the hub through a federated credential; it does not replace the user. | Audience: `fca2a-dev-handler-api`; client: hub; delegated `access_as_user`. |
| 3. Entry handler -> Copilot Studio orchestrator | The handler validates its token. Acting as `fca2a-dev-handler-api`, it performs OBO for `https://api.powerplatform.com/.default` and calls the orchestrator's Direct Connect endpoint. | Audience: Power Platform API; delegated `CopilotStudio.Copilots.Invoke`, same user. The endpoint selects the bot; the bot name is not an OAuth audience. |
| 4. Orchestrator -> Vragen A2A connection -> per-agent APIM route | If the orchestrator selects the Vragen specialist, **Azure API Connections** first obtains a user token for `fca2a-dev-agent-ai-search-vragen-obo-connector`. That confidential connector client exchanges it OBO for the **specialist adapter** scope, then calls `/<api-path>/a2a-agents/<agent-id>/a2a`. | First audience: the A2A connector. Token reaching APIM: audience **`Copilot`**, client **Vragen OBO connector**, delegated `access_as_user`. This is a new per-user connection, not the browser token. |
| 5. Per-agent APIM route -> specialist adapter -> Vragen agent | Unlike the hub in hop 2, this APIM policy validates and **forwards the same token**. The specialist adapter validates it, authenticates as the `Copilot` backend registration, performs OBO for Power Platform, and calls the Vragen agent via Direct Connect. | APIM -> adapter: unchanged `Copilot` audience. Adapter -> specialist: Power Platform API audience, delegated `CopilotStudio.Copilots.Invoke`, same user. |
| 6. Vragen agent -> knowledge connector -> knowledge APIM route | The specialist's knowledge topic invokes **Search documents** with end-user credentials. Azure API Connections gets a user token for `fca2a-dev-kamervragen-knowledge-connector`. This connector exchanges it OBO for the **knowledge API** scope and calls `GET /search`. | First audience: the knowledge connector. Token reaching APIM: audience `fca2a-dev-kamervragen-knowledge-api`, client `fca2a-dev-kamervragen-knowledge-connector`, delegated `access_as_user`. APIM checks tenant, audience, allowed client and scope. |
| 7. Knowledge APIM route -> Azure AI Search | APIM replaces the delegated token with a token for its **own system-assigned managed identity** and queries the configured index. No connector secret or user token is sent to Search. | Audience: `https://search.azure.com`; principal: APIM, **not the user**. Authorization is Azure RBAC: **Search Index Data Reader** at Search service scope. The route restricts the index; it does not enforce per-user document ACLs. |

Search results return to the specialist topic, which maps content, titles and citation
URLs into `System.SearchResults`. The specialist's answer returns through the A2A
callback to the orchestrator, and the orchestrator's reply returns to the browser. The
reply does not carry downstream access tokens.

### Design: native document ACLs with the APIM/OBO path

Research checked 2026-12-10. This is a proposed extension, not a feature currently
implemented by the CLI or the deployed knowledge API. The current flow authenticates the
Search request as APIM's managed identity, so all callers can retrieve the same indexed
content. Native Search permission filtering can add per-user document authorization without
changing the Copilot Studio topic contract.

```text
Copilot Studio signed-in user
  -> Azure API Connections gets a connector token and exchanges it for the knowledge API
  -> APIM validates the knowledge API audience, connector client and access_as_user scope
  -> APIM's OBO policy (or a trusted OBO-capable backend) exchanges the assertion
     for a delegated Azure AI Search token
  -> trusted Search caller sends two distinct credentials:
       Authorization: Bearer <APIM managed-identity token>
       x-ms-query-source-authorization: <delegated user Search token>
  -> Search authorizes APIM's Search role and filters documents by the user's permissions
  -> only authorized results and citations return to the topic
```

The two Search headers represent different identities and are both required:

- `Authorization` authenticates the Search data-plane caller. Keep the existing APIM
  system-assigned managed identity and its **Search Index Data Reader** role.
- `x-ms-query-source-authorization` identifies the delegated user whose document permissions
  Search evaluates. For ACL-protected queries, this must be a user token for Azure AI Search,
  not the incoming token whose audience is the knowledge API.

The Search request can otherwise keep its existing text, semantic and vector query shape.
Search applies its native permission filter internally; do not build a client-controlled
ACL filter or accept user/group IDs as query parameters.

### Index permission fields

Enable `permissionFilterOption` and add top-level, filterable permission fields. For example:

```json
{
  "permissionFilterOption": "enabled",
  "fields": [
    {
      "name": "allowedUserIds",
      "type": "Collection(Edm.String)",
      "filterable": true,
      "retrievable": false,
      "permissionFilter": "userIds"
    },
    {
      "name": "allowedGroupIds",
      "type": "Collection(Edm.String)",
      "filterable": true,
      "retrievable": false,
      "permissionFilter": "groupIds"
    }
  ]
}
```

For custom ingestion, populate these fields with Microsoft Entra **object IDs** (GUIDs), not
UPNs or email addresses. A matching user grant **or** group grant is sufficient. When content
is chunked, every searchable chunk must carry the correct permissions; permission changes
must be propagated to all affected chunks. Keep permission fields non-retrievable in
production, and ensure the ingestion pipeline derives grants from a trusted source rather
than ordinary document content.

### OBO and APIM implications

The existing connector OBO exchange ends with a token for the knowledge API. Search's
`x-ms-query-source-authorization` requires a delegated token for the Search resource
(`https://search.azure.com/.default` in the current Microsoft guidance). The knowledge API
path must therefore perform a second, server-side OBO exchange using the incoming user
assertion and a confidential-client credential, with the appropriate delegated permission
and consent. This can be an APIM OBO policy or a trusted backend that performs the exchange
and Search call itself. Do not return the exchanged bearer token to Copilot Studio or another
untrusted caller. The API registration created for this repo currently defines the inbound
`access_as_user` scope and does not create the credential or downstream permission needed
for this second exchange.

The current APIM `authentication-managed-identity` policy only obtains the identity used to
call the Search backend; it does not exchange the incoming user's token on their behalf.
Implement the second exchange in a trusted middle-tier component or explicitly design and
secure an APIM token-exchange policy, including confidential-client credential storage and
token handling. Do not assume the managed-identity backend policy performs OBO. Before
implementation, prove that the tenant's Search resource and consent configuration support
issuing the required delegated token and that the direct index Search endpoint accepts it
for permission evaluation.

The Search API version used by the current policy is `2024-07-01`. The native ACL query
documentation reviewed for this design identifies REST API `2026-10-01` as the GA version
for permission-filtered queries. Update the policy version and validate the index schema and
query against that version as part of the proof of concept.

### Repository changes if this design is adopted

1. Add trusted ACL ingestion and refresh for every document/chunk in the index.
2. Extend the knowledge API's Entra registration and secure credential handling to support
   the delegated OBO exchange for Search; obtain the required delegated consent.
3. Implement a secure OBO exchange from the validated incoming knowledge API token to a
   Search-scoped user token.
4. Update the APIM/Search caller so every Search operation (including `GetItems` and
   `SearchDocuments`) sends the user token in `x-ms-query-source-authorization` while
   retaining managed identity in `Authorization`.
5. Upgrade to the documented Search API version and test allowed and denied users, groups,
   missing/invalid tokens, permission revocation, and chunk-level ACL propagation.

Continue using end-user connector credentials, connector sharing and the consent-card
bypass described below. Maker credentials would cause Search to evaluate the maker's
permissions, not the requesting user's. Strip or overwrite any caller-supplied
`x-ms-query-source-authorization` and elevated-read headers. If the user token is missing,
invalid or cannot be exchanged, fail the request; never retry unfiltered or with elevated
read. Secure citation URLs independently because an ACL-filtered Search response does not
secure the linked document itself.

For sources without a suitable native permission model, application-managed security
trimming is an alternative, but then the application must authenticate the user, resolve
trusted grants and enforce a security filter on every query. A filterable field or
`retrievable: false` alone is not authorization.

### Entra portal checklist for this path

**Expose an API** defines what *incoming* clients may request. **API permissions**
defines what the registration may request from a *downstream* resource. Each custom
`access_as_user` below is a different scope: its full name is
`api://<that-resource-app-client-id>/access_as_user`. The arrows below denote delegated
permissions, not application permissions. Declaring a permission is not itself consent.

| Registration / identity | Expose an API (inbound) | API permissions / authorization (outbound) |
| --- | --- | --- |
| `fca2a-dev-frontend-spa` | None. | Hub -> `access_as_user`. |
| `fca2a-dev-hub-api` | `access_as_user`; frontend SPA is a preauthorized client. | Handler API -> `access_as_user`. APIM managed identity is the hub's federated credential. |
| `fca2a-dev-handler-api` | `access_as_user`; preauthorizes the hub. | Power Platform API -> `CopilotStudio.Copilots.Invoke`. The Azure handler uses a federated workload credential. |
| `fca2a-dev-agent-ai-search-vragen-obo-connector` | Own `access_as_user`; preauthorizes Microsoft **Azure API Connections**. | `Copilot` -> `access_as_user`. Configure this client ID, its credential, callback and OBO login on the orchestrator's A2A connector. |
| `Copilot` (specialist adapter backend, **not** the Microsoft Power Platform API) | `access_as_user`; preauthorizes the Vragen OBO connector. | Power Platform API -> `CopilotStudio.Copilots.Invoke`. Other declared permissions are not used by this flow. |
| `fca2a-dev-kamervragen-knowledge-connector` | Own `access_as_user`; preauthorizes **Azure API Connections** for OBO login. | Knowledge API -> `access_as_user`, with admin consent in the documented setup. Its credential and callback belong to the specialist's Power Platform connector. |
| `fca2a-dev-kamervragen-knowledge-api` | Admin-consent `access_as_user`; the knowledge APIM policy accepts the knowledge connector as a caller. Azure CLI preauthorization is for smoke tests, not runtime. | None. This registration defines the protected resource; it neither performs OBO nor queries Search. |
| APIM system-assigned managed identity | No customer app registration or delegated scope to expose. | **Search Index Data Reader** via Search **Access control (IAM)**, not the Entra **API permissions** blade. |

Neither bot needs a separate custom *inbound* scope for Direct Connect: both are
invoked using Microsoft's Power Platform API. In particular,
`fca2a-dev-orchestrator-oauth-client` being preauthorized on the hub does **not** make
it the identity that invokes the orchestrator or the client for this Vragen callback.
If another deployment routes the callback through `/hub` instead of the per-agent
pass-through policy, its connector must request the hub audience and hop 2 applies
again. Check the connected agent's endpoint and resource URI before copying grants.

For silent per-user calls, configure the [A2A connection](copilot-studio-a2a-connections.md#tested-flow)
on the orchestrator and the [knowledge connection](#7-end-user-credentials-and-agent-to-agent-calls)
on the specialist. Each connector must be shared with its users, and the consent-card
bypass belongs on the agent that invokes it. These Power Platform settings are separate
from Entra consent and Search RBAC. See also the [hub exchange policy](../infra/policies/citadel-hub-exchange.xml)
and [knowledge API policy builder](../src/FoundryCopilotA2A.Cli/SearchKnowledgeContract.cs).

## Summary

| Finding | Consequence |
| --- | --- |
| A custom knowledge topic (`OnKnowledgeRequested`) calling `SearchDocuments` answered in about **10 s**, against about **65 s** for native table knowledge. | Prefer the topic when answers come from relevance-ranked search rather than structured filters. |
| About 85% of the native-knowledge time is spent inside Copilot Studio: query refinement, Power Fx generation, and re-planning after a failed search. | Faster APIM or Search hardly matters for native knowledge; removing the Power Fx step does. |
| Native knowledge returned no sources while the connector preview worked. Cause: the hyphenated table name `kamervragen-openai` doesn't compile as a Power Fx identifier. | The connector now exposes index names as identifiers (`kamervragen_openai`). |
| Copilot Studio stores a connector's action list the first time it is used and never refreshes it. | To add or change actions, publish a connector under a **new display name** and migrate to it. |
| A topic that calls the connector with end-user credentials answers A2A and Direct Connect callers with a "Connect to continue" card, and a user without a connection can't connect from there. | Enable on-behalf-of login on the connector, **share the connector with the agent's users**, and enable the consent-card bypass on the agent. Copilot Studio then creates each user's connection silently. |
| The index needs no specific field names. The connector needs a key column, searchable text columns, a semantic configuration named `semantic`, and a field of public HTTPS document links for citations. | Check the citation field's contents before exposing it. |

## The two retrieval paths

```text
Native table knowledge (Add knowledge > Advanced > connector table)
  Copilot Studio knowledge planner
    -> refines the query and generates a Power Fx query over the table
    -> enhanced connector CDP routes: 6 metadata calls, then GetItems
    -> APIM -> Azure AI Search ($filter / $search with the semantic configuration)

Custom knowledge topic (OnKnowledgeRequested)
  Copilot Studio rewrites the question once (System.SearchQuery)
    -> topic: InvokeConnectorAction SearchDocuments
    -> APIM GET /search -> Azure AI Search (semantic + vector hybrid query)
    -> topic maps results to System.SearchResults (Content, ContentLocation, Title)
```

In both paths the user's connector token reaches APIM. With on-behalf-of login (finding 7)
Copilot Studio derives it from the user's sign-in; otherwise it comes from a connection the
user created interactively. APIM validates the delegated token, then calls Search with its own
managed identity. Every user therefore sees the same index content: this is shared index
access, not per-user document security.

## Findings

### 1. What the index needs

No specific field names are required. Copilot Studio treats a custom enhanced connector as
a federated table, so what matters is the table contract the connector advertises:

- **A key column.** The index key is marked `x-ms-keyType: primary` and is always returned,
  so every row has a stable identity.
- **Searchable text columns with text functions.** The knowledge planner expresses topic
  questions as `contains` / `startswith`. APIM rewrites them to `search.ismatch` (analyzed
  full-text matching), so text fields don't need to be filterable.
- **A semantic configuration named `semantic`.** Both `$search` and the search action use it.
  The search action also adds a vector query for each vector field whose profile has a
  vectorizer.
- **A citation field.** `--citation-field` exposes it as the **Source URL** column and as the
  action's `url`. Check the data first: in the Kamervragen index every one of 40,380 chunks
  (3,699 documents) had a public `https://www.tweedekamer.nl/downloads/document?id=<guid>`
  in `metadata_storage_path`, but that field name guarantees nothing by itself. Declaring
  `format: uri` doesn't help, because Power Fx maps it to a plain string.

The enhanced connector protocol has no documented citation annotation. The native planner may
or may not cite the Source URL column; the custom topic cites it explicitly through
`ContentLocation`.

### 2. "No supporting sources": the table name broke Power Fx generation

**Symptom.** The agent said it found no supporting sources. The connector preview returned
rows, and the gateway logs showed only metadata calls, never `GetItems`.

**Diagnosis.** In the test pane, choose **More > Save snapshot** and open `dialog.json` in the
downloaded archive (it sometimes downloads as a `.tmp` file that is a zip). Every
`UniversalSearchToolTraceData` event had a `searchErrors` entry with
`GeneratedPowerFxCompileError`.

**Cause.** Copilot Studio writes the table name into the generated Power Fx query without
quotes. `kamervragen-openai` parses as a subtraction, so the query never compiles and
`GetItems` is never sent.

**Fix.** The connector now exposes each index under a name with every character outside
`[A-Za-z0-9_]` replaced by `_` (`kamervragen_openai`). APIM still calls the real index.
Existing knowledge sources keep the old table: open the source, choose **Edit > Select items**,
select the new table and clear the old one, or remove and re-add the source. A regression test
(`ExposesSearchIndexUnderPowerFxIdentifierTableName`) covers the naming rule.

We confirmed the cause with a throwaway harness: the public `Microsoft.PowerFx.Connectors`
package plus the Power Fx Dataverse delegation engine, run against the live connector
metadata. It also showed that generated queries using `Search()` or `Lower()` never delegate
(see the next finding).

### 3. Where the native-knowledge latency goes

From gateway logs and test-pane snapshots of one roughly 65-second native turn:

| Stage | Time | Notes |
| --- | --- | --- |
| Query refinement and Power Fx generation | 13–30 s per search attempt | The largest single cost. |
| Six sequential metadata calls (datasets, tables, table schema) | 1–5.5 s in total | APIM itself took 0–1 ms per call; the rest is the connector runtime round trip. |
| `GetItems` | 0.3–2.1 s per call | |
| Failed first search and re-plan | One extra search cycle | See below. |
| Answer generation | The remainder | |

The first search was wasted. The generated query used `Search()` / `Lower()`, which don't
delegate to the connector, so Copilot Studio fetched the first 1,000 rows unfiltered
(1.8 MB), filtered them locally, got `search_result: null` and planned again. Power Fx field
functions that do delegate are limited to `Year`, `Month` and `Hour`.

The services were spread across regions (APIM in East US, Copilot Studio in Switzerland,
Search in Sweden Central). Moving them closer would save at most a few seconds; it doesn't
address the Copilot Studio stages.

### 4. The custom knowledge topic removes most of that time

| Path | Measured | Calls to APIM |
| --- | --- | --- |
| Native table knowledge, test pane (before) | about 65 s | 6 metadata calls plus 1–2 `GetItems`, one unfiltered (1.8 MB) |
| **Custom knowledge topic, test pane** | **about 10 s** | **1 `GET /search` (0.9 s at APIM)** |
| Native knowledge agent, test pane "knowledge retrieval" step | 27 s | |
| Native knowledge agent through APIM A2A (`message/send`) | 66 s | |
| Custom-topic agent through APIM A2A (`message/send`) | 28 s | 1 `GET /search` |
| Orchestrator calling the custom-topic agent (adapter span) | 31 s | |

The A2A rows add OBO sign-in, a Direct Connect conversation and longer generated answers, so
they are slower than the test pane. Each row is a single run.

**Why it's faster.** Copilot Studio rewrites the question once, then the topic makes one
HTTP call. There's no Power Fx generation, no metadata discovery and no re-planning, and
Search does the relevance ranking with a hybrid semantic and vector query.

**Trade-offs.**

- Native table knowledge can apply structured filters (dates, minister, year). The search
  action only ranks by relevance, with `query` and `top` as its inputs.
- Copilot Studio uses at most 15 results across all knowledge topics.
- The `OnKnowledgeRequested` trigger is available only in the topic code editor and only on
  the standard harness.
- In this project we removed the native knowledge source so a knowledge turn uses only the
  topic. We didn't measure a configuration with both.

### 5. Copilot Studio keeps a stale copy of a connector's actions

**Symptom.** After adding **Search documents** to an already used connector, every topic node
that called it showed `ConnectorActionNotSupported`. The `ForAll` mapping then reported
`PowerFxError` and "Identifier not recognized", because the result variable had no type.

**Evidence.**

- The browser's `ConnectorDefinitionStore` (IndexedDB) and the bot content sync response
  (`content/botcomponents`, `ConnectorDefinitionInsert`) both returned the connector
  definition dated from before the action existed, with no operations.
- That copy survived connector republishing, clearing the browser cache, deleting the
  IndexedDB databases, and removing and re-adding the action.
- New connectors with the identical OpenAPI definition worked immediately with the same
  topic YAML, including one with exactly the same capabilities.

**Fix.** Publish a connector under a new display name, which creates a new resource name and
a fresh definition. Create its connection, move knowledge sources and topics to it, then
delete the old connector, its connection and orphaned connection references. Native table
knowledge isn't affected, because its metadata is read at query time.

Red herring: the maker's `apiOperations/<operationId>` call returned `409 InvalidSwagger` for
both the stale and the working connectors, so it isn't the cause.

### 6. Power Platform connector API quirks

- **Updating capabilities.** `PATCH` rejects a capabilities array that contains
  `federatedKnowledgeSource` with `ApiDefinitionCapabilitiesInvalid` ("not a string array"),
  although it accepts `["tabular"]` or `["actions","tabular"]`. `POST` accepts all of them.
  The CLI therefore sets `capabilities` and `interfaces` only on creation and omits them on
  update; Power Platform keeps the created values.
- **Display name.** It can't be changed by `PATCH` (`CannotUpdateApiDisplayName`).
- **`actions` capability.** It isn't needed: a connector with only `tabular` and
  `federatedKnowledgeSource` still offers its visible action in the topic tool picker.
- **Shared OAuth client.** Several connectors can share one OAuth client.
  `publish-search-connector` names each secret
  `Power Platform connector <display name> (<environment id>)` and revokes only that
  connector's earlier secrets, so publishing a second connector doesn't break the first.

### 7. End-user credentials and agent-to-agent calls

The topic's action runs with end-user (Invoker) credentials. In the test pane the maker
clicks **Allow** once. An A2A or Direct Connect caller can't, so every call returned
"Connect to continue … Kamervragen Knowledge Enhanced v2 … Search documents" instead of an
answer. Three settings together make the action work for every signed-in user:

- **Connector consent-card bypass** on the agent that owns the topic. See
  [the consent bypass guide](copilot-studio-a2a-connections.md#connector-consent-card-bypass).
  It suppresses the card but doesn't create connections.
- **On-behalf-of login on the connector.** Without it, a user who never created a connection
  interactively has none, and the bypass alone can't help. With it, Copilot Studio creates the
  user's connection from their sign-in:

  ```text
  user's Copilot Studio sign-in
    -> Azure API Connections gets a token for api://<connector-client-id>/access_as_user (preauthorized)
    -> connector client OBO -> token for api://<knowledge-api-client-id>/access_as_user, same user
    -> APIM validates audience, scope and connector client, then calls Search as itself
  ```

  `enable-connector-obo` prepares the connector's OAuth client and
  `publish-search-connector --on-behalf-of-login` switches the connector. Because only the
  OAuth settings change, the connector is republished in place: connection references and the
  stale action snapshot (finding 5) are unaffected, and existing connections keep working.
- **Connector shared with the user (view only).** Copilot Studio creates the on-behalf-of
  connection only for a user who can view the connector. Otherwise the user gets the
  standard-harness connection card, "Kamervragen Knowledge Enhanced v2 — Connect your account,
  then select Continue", even with on-behalf-of login and the consent-card bypass in place.
  `share-connector` grants the access (step 4).

Verified with a user who had never used either agent. Before sharing, the user got the
connection card at both connector hops, and its **Connect** link failed with "Connector
information unavailable". After `share-connector` on the orchestrator's A2A connector and on
this connector, the chain answered with citations in 36 s with no card. Copilot Studio created
a `shared-…` connection for that user on each connector. An earlier validation of the A2A
connector (September 2026) did get silent connections without sharing, so don't rely on that
behavior.

The alternative is **maker credentials** on the action: every user then searches through the
maker's connection. Because APIM already calls Search with a shared managed identity, that
changes no data access, but APIM no longer sees which user asked.

### 8. Operational gotchas

- **Azure CLI tokens after policy changes.** Azure CLI can keep serving a stale 24-hour
  Graph token under continuous access evaluation. Run `az logout`, then
  `az login --tenant <tenant-id> --use-device-code`.
- **OAuth connection pop-ups.** Creating a connection opens a sign-in pop-up, which embedded
  or automated browsers may block. Create it in a normal browser at make.powerapps.com >
  **Connections** > **New connection**.
- **Deleting knowledge sources.** Deletion affects the published agent immediately. Add the
  replacement source first, wait for **Ready**, then delete the old one and publish.
- **Topic code editor.** Saving YAML with validation errors asks "Save topic with errors?".
  Choose **Cancel** and open **Topic checker** for the details.

## How-to: Azure AI Search as a tool in a custom knowledge topic

### Prerequisites

- A standard-harness Copilot Studio agent with generative orchestration.
- An Azure AI Search index with a key field, a semantic configuration named `semantic`, a
  vectorizer on each vector profile you want used, and a field of public HTTPS document links.
- An APIM service with a system-assigned managed identity.
- Azure CLI signed in to the tenant, with permission to register applications and grant
  admin consent, and maker access to the Power Platform environment.

Run every command from the repository root with
`dotnet run --project .\src\FoundryCopilotA2A.Cli -- <command>`. Keep the generated connector
files outside source control, because they contain environment-specific addresses.

### 1. Register the API audience and the connector's OAuth client

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-knowledge-api `
  --display-name <prefix>-knowledge-api --preauthorize-azure-cli

dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-oauth-client `
  --api-client-id <knowledge-api-client-id> --display-name <prefix>-knowledge-connector --admin-consent

dotnet run --project .\src\FoundryCopilotA2A.Cli -- enable-connector-obo `
  --client-id <connector-client-id>
```

The last command prepares the connector client for on-behalf-of login (finding 7). It needs
the Azure API Connections service principal in the tenant.

### 2. Publish the APIM API

Preview first, then repeat with `--apply`:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-search-knowledge `
  --subscription-id <subscription-id> --resource-group <apim-rg> --service-name <apim> `
  --search-resource-group <search-rg> --search-service <search> --index <index> `
  --fields "<key>,<text-field>,<other-scalar-fields>" --citation-field <public-url-field> `
  --tenant-id <tenant-id> --api-client-id <knowledge-api-client-id> `
  --oauth-client-id <connector-client-id> --output-directory <new-folder-outside-repo>
```

This creates the CDP routes and the `GET /search` route, grants APIM's identity
**Search Index Data Reader**, and exports `apiDefinition.json` and `apiProperties.json`.
For an API this command created earlier, add `--update-policies`.

### 3. Smoke-test the API

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-search-knowledge `
  --gateway-url https://<apim>.azure-api.net/<api-path> `
  --api-client-id <knowledge-api-client-id> --index <index>
```

It checks OAuth rejection, all routes, projection, and that `/search` returns distinct HTTPS
citation URLs.

### 4. Publish the connector

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- publish-search-connector `
  --directory <export-folder> --environment-id <environment-id> `
  --display-name "<connector display name>" --on-behalf-of-login
```

Use a display name that has never been used in the environment if an earlier connector
without the action was ever referenced by an agent (finding 5). The command creates the
connector secret, verifies the capabilities and on-behalf-of setting, and registers the OAuth
callback. To switch an existing connector to on-behalf-of login, add
`--existing-connector-name <resource-name>` and keep its display name.

Share the connector with the agent's users (view only), as Microsoft's
[on-behalf-of guide](https://learn.microsoft.com/microsoft-copilot-studio/advanced-custom-connector-on-behalf-of#step-4-share-the-custom-connector-with-end-users)
requires. Without it, users get a connection card instead of a silent connection (finding 7).
Use a Microsoft Entra group for production:

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- share-connector `
  --environment-id <environment-id> --display-name "<connector display name>" `
  --principal-id <entra-user-or-group-object-id> --principal-type Group
```

### 5. Create the maker connection

The designer in step 6 needs a connection for the maker; users get theirs from on-behalf-of
login. In a normal browser, open make.powerapps.com for the environment, then
**Connections** > **New connection**. Pick the connector, choose **Create**, sign in and
confirm the status is **Connected**.

### 6. Create the topic and add the action through the designer

The designer creates the agent's connection reference, which the YAML must name.

1. In the agent, open **Topics** > **Add a topic** > **From blank**.
2. Choose **Add node** > **Add a tool** > **Connector**, search for the connector, and select
   **Search documents**.
3. Pick the connection from step 5 and choose **Submit**.
4. Open **More** > **Open code editor** and copy the generated `connectionReference` value.

### 7. Replace the topic YAML

In the code editor, replace everything with the following, keeping your `connectionReference`:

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
      connectionReference: <connection reference from step 6>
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

- `System.SearchQuery` is the rewritten, context-aware question, which suits semantic and
  vector search. `System.KeywordSearchQuery` is the keyword variant.
- `top` can be 1–15. Copilot Studio uses at most 15 results across all knowledge topics.
- `mode: Invoker` uses each user's connection, which on-behalf-of login creates from their
  sign-in. To use the maker's connection instead, change the action's credentials in the
  designer (finding 7).

Close the code editor, open **Topic checker** and confirm **Errors (0)**. Give the topic a
clear name, then **Save**.

### 8. Decide about the native knowledge source

If the agent also has the connector's table as a knowledge source, remove it so knowledge
turns use only the topic. Add the replacement first if the agent is published (finding 8).

### 9. Test and verify

1. Start a new test session and ask a question the index can answer. Choose **Allow** if the
   consent card appears.
2. Check that the answer cites the document links.
3. Confirm the call pattern in the APIM gateway logs: one `GET /search` per knowledge turn and
   no metadata or `GetItems` calls.

   ```kusto
   AzureDiagnostics
   | where Category == "GatewayLogs" and url_s has "<api-path>"
   | project TimeGenerated, path = tostring(split(url_s, "?")[0]), responseCode_d,
       DurationMs, backendTime_d, responseSize_d
   | order by TimeGenerated asc
   ```

4. For per-step timings, save a test-pane snapshot and read the plan steps in `dialog.json`.

### 10. Publish and expose the agent

Publish the agent. To call it from another agent through APIM A2A, add it to the adapter
catalog and publish a specialist API as described in
[the local Citadel guide](citadel-local.md#publish-an-existing-agent-as-a-separate-apim-a2a-api).
Then enable the consent-card bypass on this agent (finding 7), and share the agent with its
users. Share the calling agent's A2A connector with the same users too
([setup step 10](copilot-studio-a2a-connections.md#setup)). With on-behalf-of login and
shared connectors, a user who never connected gets a connection on first use without any
card.

## Troubleshooting

| Symptom | Cause | Fix |
| --- | --- | --- |
| `ConnectorActionNotSupported` on the connector node, plus `PowerFxError` / "Identifier not recognized" on the `SetVariable` node | Stale connector snapshot without the action | Publish a connector under a new display name and move to it (finding 5) |
| "Connect to continue" card instead of an answer through A2A or Direct Connect | The action uses end-user credentials | Consent-card bypass on the agent plus on-behalf-of login on the connector, or maker credentials (finding 7) |
| "&lt;connector&gt; — Connect your account, then select Continue" for a new user, although on-behalf-of login and the bypass are on; its **Connect** link shows "Connector information unavailable" | The user can't view the connector, so Copilot Studio doesn't create the connection | `share-connector` for that user or their group, on every connector in the chain (finding 7) |
| `publish-search-connector --on-behalf-of-login` reports the client isn't prepared | The connector client doesn't expose `access_as_user` to Azure API Connections | Run `enable-connector-obo --client-id <connector-client-id>` |
| Native knowledge: "no supporting sources", gateway shows metadata calls but no `GetItems` | Table name isn't a Power Fx identifier | Expose an identifier table name and re-select the table (finding 2) |
| Snapshot `searchErrors` shows `GeneratedPowerFxCompileError` | Same as above | Same as above |
| Native knowledge is slow and one `GetItems` returns about 1.8 MB | Generated query didn't delegate, so 1,000 rows were fetched unfiltered | Use the custom knowledge topic (finding 4) |
| `ApiDefinitionCapabilitiesInvalid` when updating a connector | `PATCH` with `federatedKnowledgeSource` | Use `publish-search-connector`, which omits capabilities on update |
| "Connection test failed" or a blocked pop-up when creating a connection | Browser blocked the OAuth pop-up | Create the connection in a normal browser |
| Graph or Power Platform calls fail with an old token after a policy change | Azure CLI cached a stale token | `az logout`, then `az login --use-device-code` |

## References

- [Connect to custom knowledge sources (`OnKnowledgeRequested`)](https://learn.microsoft.com/microsoft-copilot-studio/guidance/custom-knowledge-sources)
- [Enhanced connectors](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connectors)
  and the [enhanced connector sample](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connector-sample)
- [Native Azure AI Search knowledge and citations](https://learn.microsoft.com/microsoft-copilot-studio/knowledge-azure-ai-search#return-citations)
- [Query-time ACL and RBAC enforcement in Azure AI Search](https://learn.microsoft.com/azure/search/search-query-access-control-rbac-enforcement)
- [Index document ACLs with the push REST APIs](https://learn.microsoft.com/azure/search/search-index-access-control-lists-and-rbac-push-api)
- [Document-level access control overview](https://learn.microsoft.com/azure/search/search-document-level-access-overview)
- [Security filters for trimming Azure AI Search results](https://learn.microsoft.com/azure/search/search-security-trimming-for-azure-search)
- [Microsoft identity platform OBO flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow)
- [Edit topics in the code editor](https://learn.microsoft.com/microsoft-copilot-studio/authoring-create-edit-topics#edit-topics-by-using-the-code-editor)
- [`x-ms-visibility`](https://learn.microsoft.com/connectors/custom-connectors/openapi-extensions#x-ms-visibility)
- [Copilot Studio A2A connection lifecycle and consent](copilot-studio-a2a-connections.md)
