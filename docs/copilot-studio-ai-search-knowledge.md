# How to connect Copilot Studio to Azure AI Search through APIM with OBO and document ACLs

Use this guide to publish an Azure AI Search index as a Power Platform enhanced connector,
call it from a Copilot Studio knowledge topic, and verify what each signed-in user can see.
The two worked examples share an Azure AI Search service, **not** an authorization policy.
The development deployment was tested on 2026-12-14. This guide uses the current
**ACL Docs** names throughout; renaming the examples did not rename deployed resources.

## Choose your access model

| Decision | Shared index: Kamervragen | Per-document access: ACL Docs |
| --- | --- | --- |
| Who can read a result? | Every authorized caller sees the same corpus. | Search checks the user's or group's access control list (ACL) grant on each chunk. |
| What reaches Search? | APIM managed identity only | APIM managed identity **and** a delegated user token obtained on behalf of the user (OBO) |
| What does the topic cite? | Verified public HTTPS link and title | Filename and page, no download URL |
| Where to start | [Prerequisites](#prerequisites), then [shared step 1](#1-register-the-api-audience-and-the-connectors-oauth-client) | [Prerequisites](#prerequisites), then [ACL steps A-C](#set-up-native-document-acls-for-acl-docs) **instead of** shared steps 1-3 |

Both paths continue at [step 4: publish the connector](#4-publish-the-connector).
Then [attach the specialist to the orchestrator](#orchestrator-integration) if needed,
[verify the ACLs](#verify-document-access), and review [production and rollback](#production-and-rollback).
For diagnostics, see [troubleshooting](#troubleshooting) and the [findings](#findings).

**Do not use the shared route for restricted documents.** Signing into a connector
identifies the caller to APIM. It does not, by itself, tell Search whose grants to check.
Do not expose a restricted index through another route that omits the user check.

The performance measurements below come from one development environment and a single Dutch question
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

For ACL Docs, use separate registrations and replace the last hop with the
[two-identity Search request](#how-search-enforces-document-access). The table above
describes the shared example, not the permissions to copy for private PDFs.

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
| Both examples use a key, searchable text and a semantic configuration named `semantic`. | Verify public links for Kamervragen; omit the URL field for ACL Docs. |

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
    -> APIM GET /search -> Azure AI Search (semantic, plus vectors when configured)
    -> topic maps results to System.SearchResults (Content, ContentLocation, Title)
```

In both paths the user's connector token reaches APIM. With on-behalf-of login (finding 7)
Copilot Studio derives it from the user's sign-in; otherwise it comes from a connection the
user created interactively. The choice of retrieval path does not determine access.
Kamervragen uses shared access for both operations. ACL Docs applies native ACLs to both.

## How Search enforces document access

```text
Signed-in user -> ACL Docs Knowledge (Invoker)
  -> Azure API Connections -> knowledge connector OBO -> token for ACL Docs Knowledge API
  -> APIM /acldocs-knowledge (validate tenant, audience, client and delegated scope)
  -> knowledge API OBO -> delegated token for https://search.azure.com/.default
  -> Search /indexes/acldocs/docs/search?api-version=2026-10-01
       Authorization: Bearer <APIM managed-identity token for Search>
       x-ms-query-source-authorization: <delegated user token for Search>
  -> authorized chunks only -> topic -> answer with filename and page
```

The first token answers **may APIM query the index?** APIM has **Search Index Data Reader**
through Azure RBAC. The second answers **which chunks may this user see?** Do not assign
end users Search roles just to identify them. A knowledge API token has the wrong audience
for the query-source header. Managed-identity authentication alone cannot exchange it.

The dedicated knowledge API acts as a confidential client using a federated credential
bound to APIM's managed identity. It needs delegated Search `user_impersonation` and
consent, not a new API secret. This is separate from the connector's OAuth credential.
The [policy generator](../src/FoundryCopilotA2A.Cli/SearchKnowledgeContract.cs) uses
`2026-10-01` for ACL queries and `2024-07-01` for shared queries. It fixes the target
index, removes caller-supplied API keys and elevated-read headers, and supplies its own
query-source token. If OBO fails, deny the request; never retry without user filtering.

If a trusted backend replaces APIM for OBO, it should also call Search with its own
authorized identity. Never return the exchanged token to the caller. Application-managed
security trimming is a different design: it must derive permissions from a trusted
identity source and enforce them on every operation. A caller-supplied filter, a
filterable column or `retrievable: false` is not authorization.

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
- **A citation field for public links only.** `--citation-field` exposes it as the **Source URL** column and as the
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
    -> APIM validates audience, scope and connector client, then applies the index-specific policy
  ```

  `enable-connector-obo` prepares the connector's OAuth client and
  `publish-search-connector --on-behalf-of-login` switches the connector. Because only the
  OAuth settings change, the connector can be republished in place. This does not refresh
  an agent's stored action or SSO snapshot. Configure OBO before the first agent loads it.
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

**Never use maker credentials for ACL Docs.** Search would evaluate the maker's permissions
for every caller. Even on a shared index, this would hide the requesting user's identity.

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
- An Azure AI Search service with RBAC and semantic ranking. For the shared path, supply
  an existing index as described in [finding 1](#1-what-the-index-needs). For ACL Docs,
  verify support for native permission filters and the ACL API version before uploading.
- An APIM service with a system-assigned managed identity.
- Azure CLI signed into the intended tenant and subscription, the repository's .NET SDK,
  maker access, and operators authorized to manage app registrations, delegated consent,
  APIM policies and Search role assignments. Confirm the Azure API Connections service
  principal exists. ACL ingestion additionally needs group management, index creation,
  document upload/read and access to an approved Document Intelligence resource.

Run every command from the repository root with
`dotnet run --project .\src\FoundryCopilotA2A.Cli -- <command>`. Keep the generated connector
files outside source control, because they contain environment-specific addresses.
Replace `<placeholders>` before running examples. Use application **client IDs** for
OAuth, the APIM identity's **principal ID** for federation, and user/group **object IDs**
for grants. Keep identifiers, source PDFs, extracted text and credentials out of Git.
Commands with `--apply` support preview where noted; registration and publishing commands
make changes immediately. Inventory existing resources before creating replacements.

## Set up native document ACLs for ACL Docs

**Existing deployment:** The examples use `acldocs` for new resources. To keep an
existing deployment, follow the [local naming overrides](../src/FoundryCopilotA2A.Cli/README.md#existing-deployment-names)
before running any commands. Keep using the actual registered application IDs, agent
schema, group and connector names. Do not create replacement resources just to rename them.

This path creates a separate `acldocs` index, API, connector and specialist. It does not
modify Kamervragen. The [ingestion command](../src/FoundryCopilotA2A.Cli/AclDocsCommands.cs)
is specific to the four filenames below, not a general-purpose folder indexer.

### A. Define the source grants and create the audience group

Place exactly these PDFs in `search_docs` at the repository root. Verify both local UPNs
in Entra, not just their display names. `admin` is a named account, not a privileged role.
The 50/25/25 split is by **source PDF**, not by pages, bytes or chunk count.

| Source | Grant | admin | rmeure | Other audience member |
| --- | --- | --- | --- | --- |
| `HCHW+Spelregelboekje+V11-9.25.pdf` | Audience | Yes | Yes | Yes |
| `Spelreglement-veld-vanaf-1-augustus-2024-1.pdf` | Audience | Yes | Yes | Yes |
| `AGNZTC29.pdf` | rmeure only | No | Yes | No |
| `SKO2026-08 Prijslijst Elroq per 1 oktober 2024 V7.pdf` | admin only | Yes | No | No |

The dynamic **ACL Docs Users** group uses `user.accountEnabled -eq true`. That includes
enabled guest accounts. It is neither anonymous access nor an employees-only rule. Stop
if that scope is not approved. Check dynamic membership licensing and wait for both users
to appear after creation. Agent sharing is a separate decision.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- ensure-acldocs-audience-group
dotnet run --project .\src\FoundryCopilotA2A.Cli -- ensure-acldocs-audience-group --apply
```

Record the group object ID locally. The CLI creates the following permission fields
alongside `id`, source, title, content, filename, page and chunk metadata:

```json
{
  "permissionFilterOption": "enabled",
  "fields": [
    { "name": "allowedUserIds", "type": "Collection(Edm.String)",
      "filterable": true, "retrievable": false, "permissionFilter": "userIds" },
    { "name": "allowedGroupIds", "type": "Collection(Edm.String)",
      "filterable": true, "retrievable": false, "permissionFilter": "groupIds" }
  ]
}
```

A matching user **or** group grant permits a chunk. Give shared chunks the group object
ID and no user grant. Give private chunks only the named user object ID and an empty
group list. Never use a UPN, an `"all"` wildcard, a grant inferred from PDF text or an
additional storage grant that independently authorizes the private documents.

### B. Extract and index the PDFs

Preview first. Check the service, folder and source count. Repeat with `--apply` only
after approval to send the PDFs to the specified billable cloud service. The example
deployment used Sweden Central.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- provision-acldocs `
  --directory .\search_docs --search-endpoint https://<search>.search.windows.net `
  --document-intelligence-endpoint https://<resource>.cognitiveservices.azure.com `
  --rmeure-upn <rmeure-upn> --admin-upn <admin-upn> --audience-group-id <group-object-id>
```

The CLI resolves the users, creates or verifies its owned index and runs `prebuilt-read`.
It splits each page into chunks of up to 8,000 characters with 500 characters of overlap.
Each chunk inherits its source grant. The key is lowercase SHA-256 of the UTF-8 filename,
page number and chunk index separated by NULs. Check extraction counts, every upload
result and the admin verification. The original four PDFs produced **93 chunks**.
An admin query is not an inventory of the entire index.

**Do not treat `mergeOrUpload` as synchronization.** Replaying unchanged inputs uses
stable IDs, but a shortened, renamed or deleted PDF can leave old chunks searchable.
Before changing the corpus, reconcile owned IDs and grants, remove obsolete chunks and
test revocation. Never rebuild the shared index as a workaround.

### C. Register the two applications and deploy the restricted API

Create dedicated single-tenant registrations. Use the output of each command in the
next. Do not preauthorize Azure CLI for ACL Docs or reuse the shared connector client.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-knowledge-api `
  --display-name "ACL Docs Knowledge API"

dotnet run --project .\src\FoundryCopilotA2A.Cli -- register-oauth-client `
  --api-client-id <acl-api-id> --display-name "ACL Docs Connector" --admin-consent

dotnet run --project .\src\FoundryCopilotA2A.Cli -- enable-connector-obo `
  --client-id <acl-connector-id>
```

Verify the connector's delegated `access_as_user` grant, not just the list of requested
permissions. In APIM **Identity > System assigned**, copy the principal ID. Preview and
then repeat **each** command below with `--apply`, completing federation before the API.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-acldocs-obo `
  --api-client-id <acl-api-id> --managed-identity-principal-id <apim-principal-id>

dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-acldocs-knowledge `
  --subscription-id <subscription-id> --resource-group <apim-rg> --service-name <apim> `
  --search-resource-group <search-rg> --search-service <search> --tenant-id <tenant-id> `
  --api-client-id <acl-api-id> --connector-client-id <acl-connector-id> `
  --output-directory "<new-folder-outside-repo>"
```

Check that Search delegated consent and federation were verified, APIM has its reader
role, and `/acldocs-knowledge` targets only `acldocs`. The connector requests
`api://<acl-api-id>/access_as_user`, but APIM validates the v2 `aud` claim against the
API **GUID**, not its `api://` URI. The API normally accepts only the dedicated connector.
Both `SearchDocuments` and `GetItems` use the same OBO policy. The export directory
must not contain earlier `apiDefinition.json` or `apiProperties.json` files.

**Continue at [step 4](#4-publish-the-connector)** using that export. The shared
`test-search-knowledge` command expects an Azure CLI caller and public HTTPS citations;
use [the delegated ACL validation](#verify-document-access) instead.

## Set up a shared index such as Kamervragen

Steps 1-3 below are for the shared model only. Skip them if you completed A-C.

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

`--admin-consent` verifies the tenant-wide grant through Microsoft Graph and retries, because
admin consent given right after the service principal is created can report success without
storing a grant. For an existing client, run `grant-knowledge-consent --api-client-id
<knowledge-api-client-id> --oauth-client-id <connector-client-id>`.
[Building the connector from scratch](kamervragen-connector-from-scratch.md) is a complete
worked run of these steps, with every issue found along the way.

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
For an API this command created earlier, add `--update-policies`. The policy accepts one
audience and connector client pair; to keep other connectors working, list their pairs with
`--also-accept <api-client-id>:<connector-client-id>[,...]`. The update reads the current
policy and warns about every caller it would drop.

### 3. Smoke-test the API

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- test-search-knowledge `
  --gateway-url https://<apim>.azure-api.net/<api-path> `
  --api-client-id <knowledge-api-client-id> --index <index>
```

It checks OAuth rejection, all routes, projection, and that `/search` returns distinct HTTPS
citation URLs.

## Publish the connector and configure Copilot Studio

### 4. Publish the connector

Use the export and registrations from **one** path. For the ACL example, use
`ACL Docs Knowledge` as the connector display name and create a separate specialist
agent with that name. Do not change the existing Kamervragen agent.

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
  --principal-id <entra-group-object-id> --principal-type Group
```

For ACL Docs the knowledge connector was shared with **ACL Docs Users**; the agent
itself was limited to admin and rmeure. For individual sharing use a user object ID
and `--principal-type User`. Confirm the saved connector has OBO enabled **before**
adding it to any agent. Sharing is not a document grant.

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

In the new topic's code editor use this template, keeping your `connectionReference`.
The mapping shown is for **ACL Docs**. For public URLs use the replacement below.

```yaml
kind: AdaptiveDialog
beginDialog:
  kind: OnKnowledgeRequested
  id: main
  intent: {}
  actions:
    - kind: InvokeConnectorAction
      id: searchDocuments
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
      value: =ForAll(Topic.SearchDocuments.value, {Content: content, Title: title})
inputType: {}
outputType: {}
```

For **Kamervragen** only, replace the `value` line with:

```yaml
      value: =ForAll(Topic.SearchDocuments.value, {Content: content, ContentLocation: url, Title: title})
```

ACL Docs has no `url` field. Use `Search ACL Docs` as the topic name and ask the agent
to cite the returned filename and page, use only retrieved evidence and say when a source
is unavailable. Search ACLs do not protect a linked file. Any later download endpoint
must independently authorize the user; do not add anonymous URLs or long-lived SAS links.

- `System.SearchQuery` is the rewritten, context-aware question, which suits semantic and
  vector search. `System.KeywordSearchQuery` is the keyword variant.
- `top` can be 1–15. Copilot Studio uses at most 15 results across all knowledge topics.
- `mode: Invoker` uses each user's connection, which on-behalf-of login creates from their
  sign-in. Keep **End user credentials** selected (finding 7).

Close the code editor, open **Topic checker** and confirm **Errors (0)**. Give the topic a
clear name, then **Save**.

### 8. Decide about the native knowledge source

If the agent also has the connector's table as a knowledge source, remove it so knowledge
turns use only the topic. Add the replacement first if the agent is published (finding 8).

### 9. Test and verify

1. Start a new test session and ask a question the index can answer. Choose **Allow** if the
   consent card appears.
2. Check that the answer cites the public links or, for ACL, filenames and page numbers
   without download links. Reopen the saved topic and verify `Invoker` and the mapping.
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

For non-interactive calls, an authorized administrator must enable and verify the
connector consent-card bypass on the **agent invoking the connector**. Use the Dataverse
bot ID from its Overview URL, not the schema name. This suppresses a prompt, not Entra
authentication, connector sharing or Search authorization.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- set-connector-consent-bypass `
  --tenant-id <tenant-id> --admin-client-id <admin-app-id> `
  --environment-id <environment-id> --bot-id <specialist-bot-id> --enabled true

dotnet run --project .\src\FoundryCopilotA2A.Cli -- get-connector-consent-bypass `
  --tenant-id <tenant-id> --admin-client-id <admin-app-id> `
  --environment-id <environment-id> --bot-id <specialist-bot-id>
```

Publish the specialist and share it with the intended users as end users. Confirm
organization-wide access remains off for the pilot. Test a **published** channel in
a new conversation. Teams is optional: the ACL agent was published to Teams, but the
second tester had no Teams license. Web evidence below is not a Teams test.

## Orchestrator integration

Skip this section for a standalone agent. For the existing web orchestrator, keep the
**A2A connector** separate from the **knowledge connector** created in step 4.

```text
Orchestrator Chat -> APIM /hub -> handler -> Copilot Studio orchestrator
  -> A2A connector -> APIM /copilot-studio-local/a2a-agents/acldocs/a2a
  -> adapter -> ACL Docs Knowledge -> knowledge connector
  -> APIM /acldocs-knowledge/search -> Search native ACLs
```

1. Check connected-agent entitlement and the [local adapter prerequisites](citadel-local.md#publish-an-existing-agent-as-a-separate-apim-a2a-api).
   In the specialist's **Settings > Advanced > Metadata**, copy the environment ID and
   schema name. Set both `AclDocsEnvironmentId` and `AclDocsSchemaName` in AppHost user
   secrets. Append `acldocs` to `CopilotStudioChainTargetAgent` without removing other
   targets. Leave the two ACL settings unset for the existing mock setup.
2. Start or restart the live AppHost. Verify the adapter, tunnel and `acldocs` catalog
   entry. Publish the target-specific APIM API using the **adapter** application ID:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-citadel `
     --resource-group <apim-rg> --service-name <apim> --backend-url <https-adapter-base-url> `
     --tenant-id <tenant-id> --api-client-id <adapter-api-id> `
     --allowed-origins "<existing-approved-origins>" --agent-ids acldocs
   ```

   For an existing CLI-owned root API, review its backend, path and origins before
   adding `--replace`: it refreshes the root as well. Preserve custom `--api-id` and
   `--api-path` values. Verify the card at
   `https://<apim>.azure-api.net/<api-path>/a2a-agents/acldocs/.well-known/agent-card.json`
   advertises the target-specific runtime, not the hub or Search URL.
3. Follow the [A2A registration and wizard steps](copilot-studio-a2a-connections.md#setup).
   Create a dedicated **ACL Docs A2A** OAuth client, authorize it on the adapter API
   and verify delegated consent. In the orchestrator's external Agent2Agent wizard
   use the advertised endpoint and `api://<adapter-api-id>/access_as_user`.
4. Select **Create**, then **stop before Next**. Run:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- convert-connector-obo `
     --environment-id <environment-id> --tenant-id <tenant-id> --display-name "ACL Docs A2A"
   ```

   Verify the single Entra authentication type and registered callback. Only then
   select **Next**. The wizard snapshots SSO support; a late conversion may leave
   `isSSOSupported: false`. See [the required order](silent-obo-connections.md#order-of-operations).
5. Complete the maker connection, choose **End user credentials**, enable the connected
   agent and share the A2A connector view-only as in step 4. A solution connector needs
   a Dataverse group team for group sharing. In the pilot the two users were granted
   view access individually. Verify the orchestrator's bypass using its own bot ID.
6. Preserve existing routing instructions. Route only questions about the ACL corpus to
   this specialist and preserve filename/page references in its replies. Republish the
   specialist after topic edits and publish the orchestrator. Test in a fresh web chat.
   Look for `POST /a2a-agents/acldocs/a2a` and delegated Power Platform exchanges for
   both agents in the same trace. These establish delegation, not document access.

## Verify document access

Use two independent checks. The topic calls `SearchDocuments` for a ranked subset.
The validation panel calls `GetItems` directly to enumerate **all** accessible metadata.
Neither check substitutes for the other.

### Check the published agent

Use separate signed-in sessions. Ask a natural-language question about the hockey rules,
then one about the Elroq battery warranty and one specific to the Audi document. Require
the correct filename and page for positive answers. Check that the other user's private
source contributes no text or citation. A generic fallback is not proof of denial.

In the December 14 web test, admin received both hockey sources (pages 9-10 and 22)
and the Elroq warranty (page 3), with no Audi citation. The trace confirmed the native
callback and two Power Platform OBO exchanges. The second tester reported hockey and
Audi answers but no Skoda information. An earlier maker answer mixed in general knowledge;
evaluate grounding separately from successful retrieval.

### Build a trusted baseline without reindexing

Use the same four original PDFs and extraction endpoint, not results from the index
being tested. Preview, then repeat with `--apply` to authorize billable re-extraction.
This command does not read or write Search.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- baseline-acldocs `
  --directory .\search_docs --document-intelligence-endpoint https://<resource>.cognitiveservices.azure.com
```

Keep the two labeled `count:sha256` values separate. The CLI selects each user's two
shared PDFs and one private PDF, sorts by chunk ID and hashes UTF-8 rows of
`id<TAB>fileName<TAB>pageNumber` separated by LF. Matching this digest checks the
complete metadata set, not the integrity of the text. Regenerate only after reviewing
approved changes to the source corpus or chunking.

### Enable the restricted dev check

Use the existing CopilotFE SPA. Preview, review the two local accounts and repeat with
`--apply`. This changes the ACL API policy and Entra configuration, not the index.

```powershell
dotnet run --project .\src\FoundryCopilotA2A.Cli -- configure-acldocs-validation `
  --subscription-id <subscription-id> --tenant-id <tenant-id> `
  --resource-group <apim-rg> --service-name <apim> `
  --api-client-id <acl-api-id> --connector-client-id <acl-connector-id> `
  --spa-client-id <copilotfe-id> --admin-upn <admin-upn> --rmeure-upn <rmeure-upn> `
  --admin-baseline "<admin-count:sha256>" --rmeure-baseline "<rmeure-count:sha256>"
```

The CLI creates or verifies **ACL Docs Testers**, a static two-member group.
Do not substitute the broad document audience. It preserves existing redirects, adds
the localhost:5175 SPA redirects, preauthorizes the SPA for the ACL scope and enables
security group claims on the resource. APIM requires both membership and one of the
two object IDs for this client. Missing group claims, including overage, fail closed.
The connector continues to use its own policy branch.

Set `VITE_ACL_APIM_SERVICE=<apim-service-name>` and `VITE_ACL_API_CLIENT_ID=<acl-api-id>`
in Knowledge Chat's ignored `.env.development.local`. Restart Vite if necessary. Use
Entra mode at `http://localhost:5175`, not Orchestrator Chat on port 5174. MSAL requests
a separate ACL token; neither the hub nor the normal chat token is valid for ACL.

### Enumerate every page and interpret the report

1. Sign in, open **Settings > General > ACL Docs access check**, choose page size **5**
   and select **Run validation**. Keep the panel open. The only allowed SPA operation
   is the metadata query below, with an approved page size and numeric offset:

   ```http
   GET /acldocs-knowledge/datasets/default/tables/acldocs/items?$top=5&$skip=0&$select=id,fileName,pageNumber&$orderby=id%20asc
   ```

2. The client checks each `@odata.nextLink` against the trusted origin, path, projection,
   sort and next offset. Full pages require a continuation, even when the next page is
   empty. Redirects, duplicates, unexpected fields, changed baselines and HTTP errors
   cannot produce a pass. APIM returns only the signed-in tester's baseline.
3. Require `passed: true`, three sources, matching counts and equal `digest` and
   `expectedDigest`. Compare with the independent CLI output. **Download JSON** before
   changing page size. Repeat with 1, 10, 25 and 100 on an unchanged index. Repeat under
   the other account. Reports are client-generated evidence, not signed audit records.

| Page size | Admin requests (Playwright) | Rmeure requests (user report) |
| ---: | ---: | ---: |
| 1 | 82, including an empty final page | Not verified |
| 5 | 17 | 16 |
| 10 | 9 | Not verified |
| 25 | 4 | Not verified |
| 100 | 1 | Not verified |

**Results on 2026-12-14:** admin matched **81/81 chunks** across all five runs (two
hockey PDFs and Elroq, no Audi). The `rmeure` JSON report at 10:23:04 UTC matched
**77/77 chunks** (two hockey PDFs and Audi, no Elroq). Each matched its independent
digest. These results cover `GetItems` for these accounts, not every user, every
channel or every retrieval operation.

## Production and rollback

- **Before wider rollout:** verify direct `SearchDocuments` evidence for both private
  sources, a third audience member with shared-only access through the normal connector,
  and live denial of non-testers on the dev route. Missing-token requests to `/datasets`
  and `/search` returned 401. Verify other authentication failures and failed OBO
  independently; an error is not an empty authorized result.
- **Lifecycle:** test grant removal and restoration on an isolated fixture, including
  all chunks and group propagation. Check for cross-user caching. Retest by using a
  different user, not by deleting existing connection bindings. Regression-test the
  shared route and Azure-free mock.
- **Operations:** replace the development tunnel with managed hosting. Local AppHost
  settings do not update App Service. Review guest membership, least privilege, connector
  credential rotation, capacity, recovery and answer grounding. Exclude tokens, private
  text and sensitive queries from diagnostics and retained test evidence.
- **Disable validation:** repeat `configure-acldocs-validation` with only the subscription,
  tenant, resource group, service name, API and connector IDs plus `--disable --apply`.
  Remove the two local ACL variables. This restores connector-only APIM access, not
  the original Entra settings. Review the group, preauthorization, group claims and
  shared redirects separately. Redeploying `configure-acldocs-knowledge` also resets
  the API policy to connector-only.
- **Roll back the specialist:** inventory the resources and grants first. Detach the
  connected agent, restore routing and republish. With explicit approval, remove only
  owned ACL resources and grants no longer needed. Preserve Kamervragen, shared APIM
  identities and roles, unrelated registrations, and user connection bindings.

## Troubleshooting

| Symptom | Cause | Fix |
| --- | --- | --- |
| `ConnectorActionNotSupported` on the connector node, plus `PowerFxError` / "Identifier not recognized" on the `SetVariable` node | Stale connector snapshot without the action | Publish a connector under a new display name and move to it (finding 5) |
| "Connect to continue" card instead of an answer through A2A or Direct Connect | Incomplete end-user connection setup | Verify OBO, connector sharing and the invoking agent's consent-card bypass at both hops (finding 7); keep Invoker |
| ACL connector gets 401 | Wrong audience, scope, tenant or client | Check the API GUID for v2 `aud`, the connector client ID and delegated `access_as_user` |
| ACL validation fails or returns 403 | Missing tester claims, stale sign-in, wrong origin, policy reset or failed OBO | Verify group membership, sign in again, check the ACL policy and sanitized gateway status; never retry unfiltered |
| No ACL panel | Wrong frontend, anonymous mode, production build or missing dev settings | Use the signed-in Knowledge Chat dev origin and verify both local variables |
| Count or digest differs | Wrong baseline, stale chunks, changed grants or inconsistent pages | Stop acceptance; compare the approved source manifest, grants and ingestion history before changing the baseline |
| Maker succeeds but published web chat falls back | Unpublished topic edits or a weak retrieval query | Republish the specialist, start a fresh chat and ask a natural-language question with a known answer |
| "&lt;connector&gt; — Connect your account, then select Continue" for a new user, although on-behalf-of login and the bypass are on; its **Connect** link shows "Connector information unavailable" | The user can't view the connector, so Copilot Studio doesn't create the connection | `share-connector` for that user or their group, on every connector in the chain (finding 7) |
| `publish-search-connector --on-behalf-of-login` reports the client isn't prepared | The connector client doesn't expose `access_as_user` to Azure API Connections | Run `enable-connector-obo --client-id <connector-client-id>` |
| Native knowledge: "no supporting sources", gateway shows metadata calls but no `GetItems` | Table name isn't a Power Fx identifier | Expose an identifier table name and re-select the table (finding 2) |
| Snapshot `searchErrors` shows `GeneratedPowerFxCompileError` | Same as above | Same as above |
| Native knowledge is slow and one `GetItems` returns about 1.8 MB | Generated query didn't delegate, so 1,000 rows were fetched unfiltered | Use the custom knowledge topic (finding 4) |
| `ApiDefinitionCapabilitiesInvalid` when updating a connector | `PATCH` with `federatedKnowledgeSource` | Use `publish-search-connector`, which omits capabilities on update |
| "Connection test failed" or a blocked pop-up when creating a connection | Browser blocked the OAuth pop-up | Create the connection in a normal browser |
| Graph or Power Platform calls fail with an old token after a policy change | Azure CLI cached a stale token | `az logout`, then `az login --use-device-code` |

## References

- [Query-time ACL and RBAC enforcement](https://learn.microsoft.com/azure/search/search-query-access-control-rbac-enforcement)
- [Index document ACLs with the push REST APIs](https://learn.microsoft.com/azure/search/search-index-access-control-lists-and-rbac-push-api)
- [Document-level access control overview](https://learn.microsoft.com/azure/search/search-document-level-access-overview)
- [Application-managed security filters](https://learn.microsoft.com/azure/search/search-security-trimming-for-azure-search)
- [Microsoft identity platform OBO flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow)
- [Silent per-user OBO connections](silent-obo-connections.md)
- [Knowledge Chat validation](../src/FoundryCopilotA2A.KnowledgeChat/README.md#acl-docs-access-check)

- [Connect to custom knowledge sources (`OnKnowledgeRequested`)](https://learn.microsoft.com/microsoft-copilot-studio/guidance/custom-knowledge-sources)
- [Enhanced connectors](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connectors)
  and the [enhanced connector sample](https://learn.microsoft.com/connectors/custom-connectors/enhanced-connector-sample)
- [Native Azure AI Search knowledge and citations](https://learn.microsoft.com/microsoft-copilot-studio/knowledge-azure-ai-search#return-citations)
- [Edit topics in the code editor](https://learn.microsoft.com/microsoft-copilot-studio/authoring-create-edit-topics#edit-topics-by-using-the-code-editor)
- [`x-ms-visibility`](https://learn.microsoft.com/connectors/custom-connectors/openapi-extensions#x-ms-visibility)
- [Copilot Studio A2A connection lifecycle and consent](copilot-studio-a2a-connections.md)
