# Implementation plan: asrdocs document ACLs through APIM and OBO

Date: 2026-12-11.

**Status:** `asrdocs` contains 93 page chunks from the four PDFs. The dynamic Entra audience
group, dedicated app registrations, APIM API, and **ASR Docs Knowledge** OBO connector are
provisioned. The connector is shared view-only with the audience group. The full CLI suite
passed 362 tests before the APIM audience fix; 34 focused tests passed after it.

**Verified:** a direct Azure AI Search query with the admin identity returned both shared
PDFs and the admin-only PDF, but not `AGNZTC29.pdf`. The maker connection is **Connected**,
and APIM logged `GetDataSets` returning HTTP 200 after the v2 token audience fix. The
**Search ASR Docs** knowledge topic was saved and reopened, with `Errors (0)` from the
topic checker. The admin maker smoke test then exercised the delegated Search path:
APIM's `SearchDocuments` and its Search backend returned HTTP 200, and the agent cited a
shared PDF by filename and page without a download link or consent card.

**Remaining:** finish the [live acceptance checks](#phase-6-live-acceptance-and-regression-checks).
The standalone agent is published to Microsoft Teams. Admin owns it and `rmeure` has
end-user access. Organization-wide permissions remain off. The successful admin shared-PDF
test on December 11 returned a filename/page citation through APIM. A new admin-only PDF
test on December 13 eventually completed in the maker pane: it cited the Elroq PDF on page
14, while a targeted `AGNZTC29.pdf` query returned "No information was found" and no
citation. This is a useful admin positive/negative ACL check, but it does not verify the
published Teams channel, the `rmeure` ACL, or paginated `GetItems`. A prior empty APIM log
query was taken while the reply was still processing, so it does not establish whether the
completed request reached APIM. `rmeure` has no Teams license, so that user cannot verify
the Teams channel. On December 14 the requested integration changed to the existing web
interface's orchestrator and A2A path; see [Orchestrator integration](#orchestrator-integration).
Later on December 14, the user confirmed a successful manual `rmeure` ACL test: hockey
and Audi information was returned, but no Skoda information. Separately, paginated
`GetItems` matched independent metadata baselines for both named users (admin 81/81,
`rmeure` 77/77). See Phase 6 for evidence and outstanding production checks.

## Confirmed scope

- Create index **`asrdocs`** on the existing Azure AI Search service used by Kamervragen.
- Use the four PDFs in [search_docs](../search_docs).
- Interpret "everyone" as authenticated users of the configured Entra tenant, not anonymous
  users or users from other tenants.
- Use a new dynamic Entra security group for enabled tenant users as the shared-document grant.
  The user approved this after Microsoft Search's native ACL guidance showed no documented
  wildcard `userIds` grant. Shared chunks use the group's object ID in `groupIds`.
- Resolve the two user accounts supplied in this conversation to Entra object IDs at runtime.
  Below, `rmeure` and `admin` denote those specific accounts, not roles or display-name matches.
  Keep their UPNs, object IDs and other environment identifiers out of committed configuration.
- Create a separate APIM API, knowledge API app registration, connector app registration and
  Power Platform knowledge connector. Do not repoint or modify the Kamervragen resources.
- Prepare and validate the new Copilot Studio knowledge path without changing existing
  Kamervragen routing. Select the destination agent before attaching the new connector.
- Execute operational steps through [FoundryCopilotA2A.Cli](../src/FoundryCopilotA2A.Cli).
  Extend its commands as needed; do not introduce provisioning or smoke-test shell scripts.
- User approved implementation with the decisions in this plan and the follow-up group approval.

## Document allocation and expected access

The percentages apply to **source PDFs**, not chunks, pages, bytes or result counts.
All chunks inherit the complete ACL of their source PDF.

| Source PDF | Allocation | rmeure | admin | Other authenticated tenant user |
| --- | --- | --- | --- | --- |
| `HCHW+Spelregelboekje+V11-9.25.pdf` | Everyone (25%) | Yes | Yes | Yes |
| `Spelreglement-veld-vanaf-1-augustus-2024-1.pdf` | Everyone (25%) | Yes | Yes | Yes |
| `AGNZTC29.pdf` | rmeure only (25%) | Yes | No | No |
| `SKO2026-08 Prijslijst Elroq per 1 oktober 2024 V7.pdf` | admin only (25%) | No | Yes | No |

Expected source counts: **2 shared + 1 rmeure-only + 1 admin-only = 4**.
The admin account has no automatic application-level bypass to rmeure's PDF.
Administrative Search credentials remain privileged and are not an end-user access path.

## Target architecture

```text
Signed-in Copilot Studio user
  -> dedicated asrdocs connector, with end-user credentials and OBO login
  -> APIM /asrdocs-knowledge/search
       validate tenant, dedicated API audience, allowed connector client and delegated scope
       exchange user assertion OBO for a delegated Search token
       authenticate the Search call as APIM's managed identity
  -> existing Search endpoint, index asrdocs
       Authorization: Bearer <APIM Search token>
       x-ms-query-source-authorization: <delegated user Search token>
       native permission filtering enabled
  -> permitted chunks, titles and safe citations only
```

Use the existing [APIM hub exchange policy](../infra/policies/citadel-hub-exchange.xml) as
prior art for managed-identity-backed confidential-client federation, not as a policy to
copy unchanged. Prefer an APIM federated credential on the dedicated knowledge API app over
a new app secret. The incoming assertion must target the app performing the OBO exchange.
Do not use a literal `"all"` in a `userIds` permission field. The documented ACL values are
Entra object IDs (or `none` for no user grant); shared access is represented by the approved
dynamic group and the `groupIds` permission field.

Do not grant end users Search query roles merely to identify them in the query-source
header. APIM's managed identity independently supplies operation authorization.

## Phase 1: discovery and proof-of-concept gates

1. Read the current CLI registration, federation, consent, Search policy and connector
   publishing implementations. Reuse shared helpers without changing existing defaults.
2. Resolve the existing Search endpoint, APIM service, tenant and Power Platform environment
   from the current deployment configuration. Read only necessary values; do not print
   credentials or copy environment-specific identifiers into this plan.
3. Resolve both supplied UPNs through Graph, verify they are distinct users in the expected
   tenant and retain their immutable object IDs in local, untracked deployment inputs.
4. Check whether `asrdocs` already exists. Refuse to overwrite an unrelated index or API;
   resume only resources verifiably owned by this setup.
5. Recheck native ACL support and the documented Search API version against the live service.
   The design note currently targets `2026-10-01`; do not assume availability from the date.
6. Prove the delegated Search token exchange and query-source header acceptance using a
   minimal, explicitly owned fixture. Verify required delegated permissions and tenant-wide
   consent grants, including successful token issuance, not merely declared API permissions.
7. Represent tenant-wide access with the approved dynamic Entra group and `groupIds` ACL.
   Verify Search group resolution with a real delegated user token before publishing.
8. Resolve the citation strategy and destination Copilot Studio agent before their deployment
   phases. Private files must not acquire anonymous Blob URLs or long-lived SAS links.

Gate: stop and report incompatibilities before continuing. Do not silently substitute
application-managed filters, weaken token validation or change the shared access boundary.

## Phase 2: CLI implementation and local tests — complete

1. Add explicit opt-in native-ACL support to the Search knowledge configuration workflow.
   Preserve existing shared-index behavior and API versions for callers not opting in.
2. Add CLI support for this four-document ingestion workflow: source directory, index name,
   runtime user identities, dry-run, explicit apply, and ownership-aware resume.
3. Add only the missing app-registration/federation/verified-consent operations. Reuse the
   existing managed-identity federation pattern and connector secret lifecycle.
4. Generate the dedicated APIM validation/OBO/Search policies and connector contract.
   Keep both `SearchDocuments` and `GetItems` permission-aware.
5. Keep generated credentials, identity maps, extracted text and deployment state untracked.
   Preserve the Azure-free mock backend.
6. Add focused tests in the existing CLI test project for:
   - Exact four-source ACL assignment and inheritance on every chunk.
   - Unknown files or unresolved identities failing before upload.
   - Opt-in policy generation, header protection, index restriction and legacy defaults.
   - OBO failures never triggering an unfiltered or elevated retry.
   - Safe retries, partial indexing failures and ownership checks.

Run the smallest relevant existing test selections, then build the affected projects.
Add dependencies only if the selected PDF extraction approach requires them.

## Phase 3: index and ingestion — initial load complete

1. Extract text through the existing Sweden Central Document Intelligence `prebuilt-read`
   operation. The user approved cloud processing and its possible cost. Fail visibly for
   extraction errors or empty documents; never log extracted text.
2. Use deterministic source and chunk IDs; preserve source filename, page information and
   chunk order. Choose bounded, overlapping text chunks and record the extraction settings.
3. Create `asrdocs` with key, source ID, title, content, filename and page/chunk metadata,
   semantic configuration `semantic`, and non-retrievable top-level permission fields:
   `allowedUserIds` (`permissionFilter: userIds`) and, only if needed, `allowedGroupIds`
   (`permissionFilter: groupIds`). Set `permissionFilterOption: enabled` explicitly.
4. Do not add a storage `rbacScope` grant that could independently authorize restricted files.
   Use the approved audience group's `groupIds` value only on shared-source chunks.
5. Reuse a compatible existing vectorizer/embedding deployment for hybrid retrieval if
   available and permitted. Do not copy resource-specific vector configuration blindly or
   provision a new model without reporting the requirement and cost.
6. Preview the source-to-ACL mapping, then upload bounded batches. Inspect every indexing
   result, retry transient failures and report permanent failures explicitly.
7. Verify four distinct sources and the 2/1/1 split using the trusted ingestion manifest
   and an authorized administrative check. Verify complete chunk ACL inheritance separately;
   do not infer source percentages from the number of indexed chunks.
8. Before reingesting changed PDFs, implement reconciliation of stale chunks of these owned
   sources, including ACL changes. The current `mergeOrUpload` workflow does not remove stale
   chunk IDs. Never delete unrelated documents or rebuild the existing Kamervragen index.

## Phase 4: isolated app registrations and APIM API — complete

1. Create dedicated single-tenant knowledge API and connector registrations using new,
   descriptive names; discover collisions before creation.
2. Expose the knowledge API delegated scope, grant the connector access and verify the
   actual `AllPrincipals` consent grant. Prepare connector OBO and Azure API Connections
   preauthorization before publishing the connector.
3. Configure and verify the knowledge API's federated confidential-client credential and
   downstream delegated Search grant established in phase 1.
4. Create only the new `/asrdocs-knowledge` API, fixed to index `asrdocs`.
   Reuse APIM's Search reader assignment if already sufficient.
5. Validate tenant, audience, allowed connector client, delegated scope and user identity.
   Reject app-only calls and wrong-tenant or wrong-audience assertions.
   The dedicated API issues v2 tokens, so APIM validates the API's application GUID as
   `aud`; the connector still requests `api://<knowledge-api-id>/access_as_user`.
6. Overwrite the query-source header from the trusted OBO result, remove caller-supplied
   elevated-read/API-key headers, and retain managed identity in `Authorization`.
7. Scope any token cache by tenant, user, client, audience and scope; expire before token
   expiry. Do not share Search response caches between users or retain revoked results.
8. Surface sanitized delegation/authorization failures without tokens or private text.
   Restrict logging and APIM diagnostics so they do not capture bearer tokens or PDF content.
9. Implement the phase-1 citation choice. If private download endpoints are required, enforce
   the same source ACLs there; do not mistake Search filtering for document-download security.

## Phase 5: Copilot Studio setup (remaining)

The connector's saved OBO setting and audience sharing were verified before any agent used it.
Resume agent setup in this order:

1. **Done: create the agent.** The separate **ASR Docs Knowledge** agent was created in the
   existing Power Platform environment and its topic designer is accessible in the
   administrator's maker session. Keep its knowledge topic and ACL boundary separate from
   Kamervragen. The December 14 request additionally authorizes attaching this specialist to
   the existing orchestrator. Use the Dataverse bot ID from its Overview URL for the admin command.
2. **Done: create the maker connection.** The shared browser blocked the consent pop-up,
   but the maker created the connection from Power Apps in a normal browser. After the
   APIM audience fix, the connection showed **Connected**. This connection is for authoring
   the topic reference, not for answering queries on behalf of all users.
3. **Done: bind the connector as the signed-in user.** **Search ASR Docs** follows the
   [custom knowledge topic walkthrough](copilot-studio-ai-search-knowledge.md#6-create-the-topic-and-add-the-action-through-the-designer).
   The saved `OnKnowledgeRequested` topic uses the generated connection reference and
   `mode: Invoker`, passes `System.SearchQuery` to `SearchDocuments`, and maps `content`
   and `title` to `System.SearchResults`. The connector has no `url` field, so the mapping
   omits `ContentLocation`. Reopening the topic confirmed the bindings and `Errors (0)`.
   Do not add the same connector as a second, native-table knowledge source.
4. **Done: enable and verify consent-card bypass** on the new agent only. With the authorized
   administrator session, use the [CLI](../src/FoundryCopilotA2A.Cli) command
   `set-connector-consent-bypass --tenant-id <tenant-id> --admin-client-id <admin-app-id>
   --environment-id <environment-id> --bot-id <new-bot-id> --enabled true`, then verify with
   `get-connector-consent-bypass` using the same identifiers. This skips the connector prompt;
   it does not bypass Entra authentication or Search ACLs.
5. **Done: smoke-test, publish, and grant agent access.** The admin test pane returned a
   filename/page reference to the shared field-hockey rules without a consent card. The reply
   noted that part of the answer came from general knowledge because the retrieved page was
   incomplete; this verifies retrieval and citation rendering, not full answer grounding.
   Copilot Studio confirmed publication and saved `rmeure`'s end-user access. Admin is the
   owner. Organization-wide agent permissions remain off. A December 13 maker-pane check
   also cited the admin-only Elroq PDF (page 14) and returned no result for the `rmeure`-only
   `AGNZTC29.pdf`; this check does not replace the published Teams-channel test.
6. **Done: add Microsoft Teams and republish.** Added the Microsoft Teams channel and
   republished without selecting **Force newest version**. In the Teams link's sharing
   settings, the existing users were the admin owner and `rmeure` with end-user access;
   **Everyone in organization** remains **No permissions, unless specified**. Do not enable
   Microsoft 365 Copilot availability or organization-wide store distribution as part of
   this test. The **See agent in Teams** action did not launch a browser page in this
   session; use the Teams link to test from a signed-in Teams user session.
7. **User-confirmed manual pass: `rmeure` without Teams.** On 2026-12-14 the user reported
   receiving hockey and Audi information, but no Skoda information, consistent with the
   intended shared plus `AGNZTC29.pdf` access and Elroq exclusion. This was reported by the
   user, not independently observed by the assistant. Phase 6 records the separate
   check of the exact permitted metadata set across all `GetItems` pages; the generic
   `test-search-knowledge` smoke command does not assert that full ACL boundary.
   Follow the [silent OBO setup](silent-obo-connections.md#knowledge-connector-published-from-the-cli);
   don't delete connections to force a clean test.

## Orchestrator integration

Requested on 2026-12-14: use the existing web interface and Copilot Studio orchestrator,
not a new Direct Line integration or a Teams-dependent user test.

```text
Signed-in web user -> APIM hub -> adapter -> Copilot Studio orchestrator
  -> native end-user A2A connection -> APIM /copilot-studio-local/a2a-agents/asrdocs/a2a
  -> adapter -> ASR Docs Knowledge -> Invoker knowledge connector
  -> APIM /asrdocs-knowledge -> Search asrdocs with the same user's ACL token
```

- **Done:** added optional `AsrDocsEnvironmentId` and `AsrDocsSchemaName` AppHost settings.
  Supply both from local user secrets using the specialist's displayed metadata. When neither
  is set, existing catalogs and Azure-free mock behavior are unchanged. No environment IDs
  or credentials are embedded in source.
- **Done:** started the existing AppHost and verified healthy adapter and tunnel resources.
  The tunnel resumed the backend already used by APIM, so no gateway backend migration was
  necessary. The local adapter catalog exposes `asrdocs` as a supported standard-harness agent.
- **Done:** used `configure-citadel --agent-ids asrdocs --replace` with the existing gateway
  configuration and CORS origins. Its root API was refreshed and the new specialist API
  created; existing specialist APIs were not republished. The public ASR Docs agent card
  advertises its target-specific APIM runtime.
- **Partial runtime evidence:** the direct specialist `test-citadel --specialist-route
  --require-obo` invocation completed a delegated Power Platform OBO exchange and SDK turn.
  It did not match the expected Elroq filename/page citation, so the smoke test failed.
  This does not establish correct retrieval or a complete ACL boundary.
- **Resolved:** the initial **"Upgrade your license to start using child agents"** view
  disappeared after reloading. The normal connected-agent wizard became available; no
  licensing gate was bypassed.
- **Done:** created **ASR Docs A2A** through the normal wizard, using a dedicated OAuth
  registration and the advertised `asrdocs` runtime. Prepared backend preauthorization and
  delegated consent, then ran `convert-connector-obo` after **Create**, before **Next**.
  The CLI verified a single Entra OBO authentication type and registered the real callback.
  Copilot Studio's stored connector copy has `isSSOSupported: true`.
- **Done:** the maker connection was created after the user resolved the browser's blocked
  consent popup. Attached and enabled the connected agent with **End user credentials**.
  Existing agents and connection bindings were preserved. Shared connector view-only
  access directly with `admin` and `rmeure`; the audience group cannot be used for this
  solution connector until it has a Dataverse group team.
- **Done:** appended `asrdocs` to local `CopilotStudioChainTargetAgent`, restarted the
  AppHost and verified healthy adapter/tunnel resources. The catalog advertises the native
  orchestrator target. Added bounded ASR routing and filename/page citation instructions,
  preserving existing guidance, and verified the orchestrator's consent bypass is enabled.
- **Done:** published the orchestrator and verified the refreshed overview reports today's
  publication and still lists **ASR Docs A2A**.
- **Verified admin web positives:** initial published requests returned fallback text,
  although the same question retrieved sources in the specialist maker pane. Republished
  the specialist's saved `OnKnowledgeRequested`/`Invoker` configuration and verified
  publication. A fresh web chat then returned both shared hockey filenames with pages
  9-10 and 22. A separate natural-language Elroq battery-warranty question returned the
  admin-only Elroq filename and page 3. No download links were exposed.
- **Verified native callback:** the successful shared-document web trace contains one
  `POST /a2a-agents/asrdocs/a2a` callback and two delegated OBO exchanges (orchestrator
  and specialist). This is actual native delegation, not an inferred routing claim.
- **Observed admin negative:** a fresh web chat targeting `AGNZTC29.pdf` returned no
  accessible source or page citation. Because fallback text can also occur on permitted
  citation-only queries, this is not independent proof of Search ACL enforcement.
- **User-confirmed manual pass:** after the earlier deferral, the user tested `rmeure`
  on 2026-12-14 and reported hockey and Audi information only, with no Skoda information.
  This matches the intended ACL behavior. Exact prompts, source pages and correlated
  telemetry were not independently inspected for this manual run.
- **Remaining:** correlate targeted private-document `SearchDocuments` queries with
  APIM evidence for both users. Phase 6 covers `GetItems` separately.
  Citation-only prompts still sometimes return fallback text, including a direct
  specialist CLI test after republishing. Do not treat those fallbacks as ACL denials;
  natural-language positive questions are required to distinguish retrieval from access.
- **Local verification:** AppHost restart and adapter/tunnel readiness passed; 34 focused
  ASR ingestion and Search knowledge tests passed.

The AppHost settings above cover local/tunnel hosting only. They do not update the separate
App Service deployment; extend its secure infrastructure configuration before moving this
specialist to that backend.

## Phase 6: live acceptance and regression checks

Use separate, genuinely signed-in `admin` and `rmeure` sessions. Verify the published channel
even if the maker test pane succeeds. If a connection already exists, record that the run
verified reuse, not silent first-use creation. The third-user test was explicitly skipped;
membership in the dynamic group is not an independent end-to-end shared-only test.

| Check | Expected result | Status |
| --- | --- | --- |
| Agent publication and sharing | The latest standalone agent version is published; only the named test users can chat with it. | Specialist and orchestrator published on 2026-12-14; specialist sharing remains limited to the named users. ASR A2A attached with end-user credentials and verified SSO support. |
| `rmeure` through APIM OBO | Both shared PDFs and `AGNZTC29.pdf`; no Elroq result, excerpt or citation; all `GetItems` pages match the same set | User-confirmed conversational pass on 2026-12-14. User-supplied JSON matched the independent baseline: 77/77 chunks, 3 sources, 16 requests at page size 5. |
| `admin` through APIM and the published agent | Both shared PDFs and Elroq; no `AGNZTC29.pdf` result, excerpt or citation | Published web-orchestrator flow returned both shared hockey sources and Elroq page 3 on 2026-12-14, with a real A2A callback and OBO spans. Targeted `AGNZTC29.pdf` query returned no accessible source. Complete metadata enumeration passed for all five page sizes. |
| Third ordinary tenant user | Only the two shared PDFs | Skipped by user choice |
| `SearchDocuments` and paginated `GetItems` | Both enforce the same ACL boundary. Enumerate all metadata and use targeted queries for both private PDFs on `SearchDocuments`. | Conversational checks recorded for admin and user-reported `rmeure`. Direct `GetItems` passed for both. The direct check does not call `SearchDocuments`. |
| Requests without valid delegated authentication; OBO failure | APIM rejects missing or invalid tokens, including wrong tenant/client/audience and app-only tokens. A failed OBO exchange yields 403 and no Search content. Caller-supplied query-source or elevated-read headers cannot alter the evaluated identity. | Missing-token rejection verified: `/datasets` and `/search` returned 401. Remaining live checks pending. |
| Same queries in both sessions | No cross-user result reuse, unexpected connection or consent card, or disclosure of restricted titles or text. Citations show filenames/pages for authorized results only, without download links. | Pending |
| ACL grant removal and restoration | Revoked chunks disappear and reappear after restoration for the intended user only. Use an isolated fixture if testing this lifecycle; don't change the approved PDF grants during acceptance. | Follow-up, not required for initial rollout |
| Existing Kamervragen and Azure-free mock | Existing query and mock flows still work without changing routing or configuration. | Regression smoke checks pending |

### Complete source enumeration (dev, 2026-12-14)

The [CLI validation workflow](../src/FoundryCopilotA2A.Cli/README.md#asr-docs-validation-in-dev)
re-extracted all four original PDFs without reading or writing Search. The resulting 93 chunks
give independent per-user SHA-256 baselines over ordered chunk IDs, filenames and page numbers.
This checks metadata membership, not document body integrity, and assumes a stable index.

Knowledge Chat uses CopilotFE with a separate delegated ASR scope. APIM checks both the
static **ASR Docs ACL Testers** group and the two named object IDs, then permits only metadata
`GetItems` from the approved dev origin. This exercises APIM OBO and Search permission
filtering, not the Power Platform connection, agent routing or answer generation.

| Page size | Admin requests (observed) | Rmeure requests (reported) |
| ---: | ---: | ---: |
| 1 | 82 | Not run |
| 5 | 17 | 16 |
| 10 | 9 | Not run |
| 25 | 4 | Not run |
| 100 | 1 | Not run |

All five Playwright runs for admin matched 81/81 chunks across the three permitted PDFs,
excluding Audi. Page size 1 includes an empty terminal page. The user-supplied `rmeure`
[JSON report](../src/FoundryCopilotA2A.KnowledgeChat/README.md#asr-docs-access-check)
at 10:23:04 UTC matched the independently calculated SHA-256 digest for both hockey PDFs
and Audi, excluding Elroq. This is client-reported evidence, not a signed audit record.
Other page sizes for `rmeure` and live non-tester denial remain unverified.

## Completion and rollback

Close the initial rollout only when the dedicated agent is published and the live APIM and
agent checks pass for both named users. Record sanitized results and any deviations in this
plan and the directly related docs. Keep credentials, private excerpts and deployment IDs
out of committed evidence.

Keep a local inventory of newly created resources and consent grants. Rollback removes only
this setup's connector/agent attachment, APIM API, app registrations and owned index/resources
after explicit confirmation. Do not remove shared managed identities, existing role
assignments, Kamervragen resources or user connection bindings.

## References

- [ACL/OBO architecture research](azure-ai-search-acl-obo.md)
- [Silent per-user OBO connection setup](silent-obo-connections.md)
- [Current Search knowledge workflow](copilot-studio-ai-search-knowledge.md)
- [Push API permission fields and access rules](https://learn.microsoft.com/azure/search/search-index-access-control-lists-and-rbac-push-api)
- [Query-time enforcement](https://learn.microsoft.com/azure/search/search-query-access-control-rbac-enforcement)
