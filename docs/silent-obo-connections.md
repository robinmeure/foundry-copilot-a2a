# Silent on-behalf-of connections for end users

How to make Copilot Studio create a user's connector connection silently, so that a
non-maker user gets an answer instead of a "Connect your account" card. It also explains how
to prove it works, and how to repeat the setup for every new connector. It is based on the
Kamervragen v3 chain in [the from-scratch runbook](kamervragen-connector-from-scratch.md),
where it was verified on 2026-12-11 with a non-maker test user.

## What "silent" means

A user signs in to the web UI and asks a question. Copilot Studio calls connectors on the
user's behalf ("end user credentials"). For each connector the user has no connection to
yet, Copilot Studio either:

- creates the connection itself from the user's sign-in, using on-behalf-of (OBO) token
  exchange. That is "silent": the user sees only the answer; or
- returns a "Connect your account" / "Connect to continue" card. Through A2A, Direct Connect
  or the web UI the user can't act on that card (the adapter flattens it to text), so the
  chain stops.

In the verified run, one question created the user's connections on both hops, 16 seconds
apart, without any prompt:

| Hop | Connector | Created by | Created (UTC) |
| --- | --- | --- | --- |
| Orchestrator → specialist (A2A) | `Kamervragen Knowledge v3 A2A` | test user | 13:59:56 |
| Specialist → APIM → AI Search | `Kamervragen Knowledge OBO v3` | test user | 14:00:12 |

```text
User (web UI, MSAL sign-in)
  └─ APIM hub ─ adapter ─ Direct Connect (user token) ─ Orchestrator
       └─ A2A connector "Kamervragen Knowledge v3 A2A"   ← silent connection #1
            └─ APIM ─ Dev Tunnel ─ adapter ─ Direct Connect (OBO token) ─ v3 specialist agent
                 └─ connector "Kamervragen Knowledge OBO v3"  ← silent connection #2
                      └─ APIM kamervragen-knowledge ─ AI Search
```

## The conditions

The user's connection is created silently only if **all** of these hold for the connector.
Missing any one of them produces a card or an error, and most of them fail silently at setup
time.

| # | Condition | Why | Set with | Verify |
| --- | --- | --- | --- | --- |
| 1 | The backend API app exposes `access_as_user` | OBO exchanges the user's token for one with this audience | `register-knowledge-api` (knowledge) or the existing adapter app (A2A) | App registration > **Expose an API** |
| 2 | The connector app has a delegated permission on that scope **with a tenant-wide (`AllPrincipals`) admin-consent grant** | Without it, OBO fails with `AADSTS65001` and no user can consent interactively | `register-oauth-client --admin-consent` or `register-hub --admin-consent`; repair with `grant-knowledge-consent` | The command prints "Granted and verified administrator consent"; Graph `servicePrincipals/<sp-id>/oauth2PermissionGrants` shows `consentType AllPrincipals`, scope `access_as_user` |
| 3 | The connector app exposes its own scope and preauthorizes Azure API Connections (`fe053c5f-3692-4f14-aef2-ee34fc081cae`) | Power Platform's token service must be allowed to exchange tokens for the app | `enable-connector-obo` (knowledge) or `register-hub --preauthorize-client-ids fe053c5f-…` (A2A) | **Expose an API** > **Authorized client applications** |
| 4 | For A2A: the backend API preauthorizes the connector app | The adapter API otherwise expects user consent for the connector app | `preauthorize-client --api-client-id <backend> --client-id <connector-app>` | **Expose an API** on the backend app |
| 5 | The connector has **one** security definition: Microsoft Entra ID with **OBO login on**, resource `api://<backend-app-id>` | A second (client-credentials) definition or generic OAuth 2.0 makes Copilot Studio treat it as a normal OAuth connector | Knowledge: `publish-search-connector --on-behalf-of-login`. A2A: `convert-connector-obo` | Both commands verify the Power Platform and Dataverse definitions; `enableOnbehalfOfLogin: true` |
| 6 | The connector's redirect URL and its own secret are on the connector app | Needed for the maker connection and token exchange | `publish-search-connector` / `convert-connector-obo` | Web redirect `https://global.consent.azure-apim.net/redirect/<connector-name-without-shared_>` |
| 7 | **Copilot Studio's stored copy of the connector has `isSSOSupported: true`** | This flag, not the connector itself, decides between silent creation and a connect card. Copilot Studio copies the connector definition when an agent first loads it, and no maker action refreshes that copy | Make the connector OBO **before** any agent loads it (see [Order of operations](#order-of-operations)) | [Check the stored copy](#check-the-stored-connector-copy) |
| 8 | The user can view the connector | Copilot Studio only creates connections on connectors the user may use | `share-connector --principal-id <user-or-group> --principal-type User\|Group` | The command verifies the access |
| 9 | The agent calls the connector with **end user credentials** | Maker credentials share one connection; no user connection is involved | Knowledge topic: `mode: Invoker`. Connected agent: **Credentials to use** = **End user credentials** | Topic YAML / connected-agent details |
| 10 | The connector consent card bypass is on for **every agent** that calls a connector with end user credentials | Otherwise the user gets an **Allow** / "Connect to continue" card even when OBO works | `set-connector-consent-bypass --bot-id <bot-id> --enabled true` for the orchestrator and every specialist | Rerun the command; it reports the current value |
| 11 | Every agent is published after its last change | Direct Connect and A2A only reach the published version | `pac copilot publish --bot <bot-id>` or **Publish** | Dataverse `bots(<bot-id>)?$select=publishedon` is later than the change |
| 12 | The user has **no existing broken binding** for that connector | Copilot Studio remembers each user's connection ID and doesn't create a new one when that connection disappears | Never delete user connections behind Copilot Studio's back (see [Retesting](#retesting-without-breaking-the-user)) | No "CONNECTION REPAIR REQUIRED" error |

Condition 7 is the one that silently broke the first v3 A2A setup: all other conditions held,
the maker's test pane worked, and only non-maker users got "Connect your account".

## Order of operations

The order matters because of condition 7. Copilot Studio's stored copy is taken from the
connector as it is at that moment. None of these refreshed it: reconverting the connector,
publishing, saving the connected agent, **Refresh agent card**, or clearing the browser
cache.

The service did refresh it once on its own. The first v3 A2A connector's copy changed from
`false` to `true` at 14:01, about 50 minutes after the copy was taken and 3 minutes after an
orchestrator publish. The connector itself last changed 17 minutes earlier. The trigger is
unknown (a cache lifetime or a delayed effect of publishing), so don't plan on it: get the
order right, or check the copy and recreate.

### A2A connected agent (connector generated by the wizard)

1. Register the connector app: `register-hub … --preauthorize-client-ids
   fe053c5f-3692-4f14-aef2-ee34fc081cae --admin-consent`, then `preauthorize-client`
   (conditions 1–4).
2. In the orchestrator: **Agents** > **Add an agent** > **Connect to an external agent** >
   **Agent2Agent**. Enter the APIM `/a2a` URL, retype the name and description (the form
   refills them from the agent card), choose **OAuth 2.0** > **Manual** with the connector
   app's client ID, a placeholder secret and the scopes
   `api://<backend-app-id>/access_as_user offline_access`. Select **Create**.
3. **Stop on "Your agent was created successfully!". Don't select Next yet.** Run:

   ```powershell
   dotnet run --project .\src\FoundryCopilotA2A.Cli -- convert-connector-obo `
     --environment-id <environment-id> --tenant-id <tenant-id> --display-name "<agent name>"
   ```

   (conditions 5 and 6). **Next** is the moment Copilot Studio copies the connector.
4. Select **Next** > **Not connected** > **Create new connection** > **Create**. The dialog
   shows only a display name, no sign-in, which is already a sign that the connector is
   OBO. Under browser automation the first **Create** may report a blocked pop-up; click it
   again.
5. **Add and configure**, keeping **End user credentials** (condition 9).
6. [Check the stored copy](#check-the-stored-connector-copy): `isSSOSupported` must be
   `true`. If it's `false`, delete this connected agent and start again at step 2 with a
   **new name** (the connector ID is derived from the name). Waiting may also fix it, but
   the timing is unknown.
7. `share-connector` for the users or their group (condition 8).
8. `set-connector-consent-bypass` on the orchestrator, if not already on (condition 10).
9. Publish the orchestrator (condition 11).

The specialist behind the A2A route needs conditions 1–11 for its own connectors as well.

### Knowledge connector (published from the CLI)

1. `register-knowledge-api`, `register-oauth-client --admin-consent`,
   `enable-connector-obo` (conditions 1–3).
2. `publish-search-connector --on-behalf-of-login` under a display name **never used
   before** in the environment (conditions 5–6). The connector is OBO from creation, so
   condition 7 is met automatically, as long as no agent used an earlier non-OBO version
   with the same name.
3. `share-connector` (condition 8).
4. Bind it in the agent with end user credentials (`mode: Invoker`), turn on the consent
   bypass, publish (conditions 9–11).

Never switch an existing connector from OAuth to OBO after an agent has used it. Publish a
new connector under a new name instead and repoint the agent.

## Verify

### Check the stored connector copy

In Copilot Studio, open the agent that calls the connector (for A2A, the orchestrator), open
the browser's developer tools console, and run:

```javascript
(async () => {
  for (const { name } of await indexedDB.databases()) {
    if (!name.startsWith('BotContent/')) continue;
    const db = await new Promise(r => { const q = indexedDB.open(name); q.onsuccess = () => r(q.result); });
    if (!db.objectStoreNames.contains('ConnectorDefinitionStore')) { db.close(); continue; }
    const store = db.transaction('ConnectorDefinitionStore').objectStore('ConnectorDefinitionStore');
    const [keys, values] = await Promise.all([store.getAllKeys(), store.getAll()].map(q => new Promise(r => q.onsuccess = () => r(q.result))));
    keys.forEach((k, i) => console.log(String(k).split('/').pop(), JSON.stringify(values[i]).match(/"isSSOSupported":(true|false)/)?.[1], JSON.stringify(values[i]).match(/"changedTime":"([^"]+)"/)?.[1]));
    db.close();
  }
})();
```

Expected for every OBO connector: `true`. A copy taken before the conversion shows `false`
and a `changedTime` equal to the connector's creation time. The browser cache is filled from
the server, so this shows the server's copy; deleting it changes nothing.

### Monitor silent first use for a Search connector

Use the standalone [PowerShell diagnostic](../src/FoundryCopilotA2A.Cli/Test-SearchObo.ps1)
with the [diagnostic app permissions](../src/FoundryCopilotA2A.Cli/README.md#one-time-tenant-setup).
This test is for **one Search task in the Copilot Studio test pane** (`pva-studio`).
It works with an existing or newly published connector. Use its exact resource
name, not a display name shared by multiple deployments.

1. Export the calling agent YAML from the same environment. Use the designer
   export with `components`, `connectionReferences` and `connectorDefinitions`.
   Pick a non-maker who has no connection to this connector. Never delete a
   working connection to prepare the test.
2. Start the diagnostic as an administrator. Choose a **new** snapshot path
   in a private directory outside source control. The test user must be able
   to provide the completed snapshot within the observation window.

```powershell
$test = @{
    TenantId      = '<tenant-guid>'
    AdminClientId = '<diagnostic-public-client-guid>'
    EnvironmentId = '<environment-guid>'
    UserId        = '<test-user-entra-object-guid>'
    BotId         = '<dataverse-bot-guid>'
    ConnectorName = 'shared_<exact-resource-name>'
    AgentYamlPath = '.\agent.yml'
    SnapshotPath  = '.\dialog.json'
}
.\Test-SearchObo.ps1 @test -WatchFirstUse -TimeoutSeconds 300 |
    Tee-Object -FilePath .\first-use-report.txt
```

3. Wait for `[WAIT]`. In a fresh test-pane conversation, the test user asks
   **one** question known to return documents. Do not click Create, Allow or
   Retry, or create a connection elsewhere. On either a prompt or an answer,
   use **More > Save snapshot**. Extract the original `dialog.json` and move
   the complete file into the specified location before timeout.
4. Review the report. A positive first-use result needs an empty baseline, one
   new user-owned `Connected` record during the window, and matching completed
   Search task steps with nonempty results and no recognized card. A connection
   manager card followed by a successful manual retry **still fails**. A missing
   snapshot or existing connection is inconclusive, not a pass. The test cannot
   detect manual creation outside the captured conversation or prove which
   connection ID the service used.

For historical analysis, omit `-WatchFirstUse` and use an existing snapshot.
Add `-CheckSignInLogs` for optional Graph beta correlation (rerun after log
ingestion). Historical results cannot prove the zero-connection baseline.
Keep exports and snapshots private: they can include user IDs, prompts and
entire returned documents. Only summary evidence belongs in shared reports.

### Interpreting Entra sign-ins

With `-CheckSignInLogs`, compare these non-interactive application/resource
pairs against the working reference:

1. Copilot Studio (Power Virtual Agents) -> Power Platform API
2. Power Platform Connector Management Service -> Azure API Connections
3. Azure API Connections -> the selected connector's OAuth app
4. Connector OAuth app -> the configured backend API

`[PASS]` means at least one successful sign-in for that pair. `[MISS]` means
no matching event was visible, not that Entra rejected the request. `[CHECK]`
indicates unavailable evidence or no confirmed success; inspect the event codes
and Conditional Access results. The first missing step is a starting point,
not a root cause. Caching, aggregation and ingestion delays can hide events.

The assessment requires all four successful steps in order in one session
(equal timestamps are allowed). It separately checks whether an interactive
connector-to-API sign-in was followed by a successful non-interactive sign-in
for that pair in the same session. A retry can therefore explain step 4 even
when steps 2 and 3 are missing. Neither pattern proves who created a connection.
Use the snapshot and connection baseline for that; log findings do not change
the first-use verdict or exit code.

### Check the user's connections

The test user must not have had connections before the test. After one question, both
connections exist, are created by the test user, and were created during the request:

```powershell
$t = az account get-access-token --resource https://service.powerapps.com/ --query accessToken -o tsv
$r = Invoke-RestMethod -Headers @{ Authorization = "Bearer $t" } `
  "https://api.powerapps.com/providers/Microsoft.PowerApps/scopes/admin/environments/<environment-id>/connections?api-version=2016-11-01"
$r.value | Where-Object { $_.properties.createdBy.id -eq '<user-object-id>' } |
  ForEach-Object { [pscustomobject]@{
    Connector = $_.properties.apiId.Split('/')[-1]
    Created   = $_.properties.createdTime
    Status    = $_.properties.statuses.status -join ',' } }
```

Requires a Power Platform administrator. The maker's own connections (created in the wizard
or with **Allow** in the test pane) are not evidence of silent creation; only the test
user's are.

### End-to-end test

Sign in to the web UI as a user who is **not** a maker of any agent in the chain and has no
connections to its connectors. Ask a question that names the connected agent, for example
"Gebruik de agent <connected agent name>: <question>. Geef de bron." Pass: an answer with
sources, no connect card, and new connections for that user (above).

## Retesting without breaking the user

Each user gets the silent creation exactly once per connector. To test again:

- **Use another test user** (or a group of test users) that has never used the connector.
  This is the only clean way to repeat the test.
- **Or publish a fresh connector** under a new name, following the order above. This also
  exercises the setup itself, which is what usually goes wrong.

**Don't delete the user's connections in Power Platform** (admin API, Power Automate,
make.powerapps.com) to "reset" a user. Verified 2026-12-11: after deleting the test user's
two connections, every following question returned:

```text
Error code: ConnectorRequestFailure
Failure details: The connector 'Kamervragen Knowledge v3 A2A' returned an HTTP error with code 404.
CONNECTION REPAIR REQUIRED
Revalidate the end-user connection, then send your request again.
```

Copilot Studio still had the user bound to the deleted connection ID and didn't create a new
one, not even in a new conversation. An administrator can't repair this for the user; the
user does it themselves, as described below.

### Repairing a user's broken binding

Copilot Studio stores each user's connection binding **per agent and per channel**. The web
UI and the adapter talk to Copilot Studio over the Direct Connect API, whose channel is
`pva-published-engine-direct`. The maker test pane uses `pva-studio`. Repairing one channel
does not repair the other. Check the `channelId` in the `conversationtranscripts` table if
you aren't sure which channel a client uses.

The user opens Copilot Studio's end-user connection manager, signed in as **themselves**,
once for each agent in the chain whose connection was deleted:

```text
https://copilotstudio.microsoft.com/c2/tenants/<tenant-id>/environments/<environment-id>/bots/<agent-schema-name>/channels/pva-published-engine-direct/conversations/00000000-0000-0000-0000-000000000001/user-connections
```

- `<agent-schema-name>` is the agent's `schemaname` in the Dataverse `bots` table, for
  example `cr5c9_Orchestrator` for the orchestrator (A2A connector) and
  `new_KamervragenKnowledgeV3` for the specialist (knowledge connector).
- Use the schema name, not the bot ID GUID, and keep the `tenants/<tenant-id>` segment. A
  GUID in the `bots` segment makes the bindings call return 404; dropping the tenant segment
  shows Copilot Studio's 404 page.
- Any conversation ID works; the page lists the signed-in user's bindings for that agent and
  channel.
- The broken row shows **Stale** or **Not Connected**. Select **Review**, **Manage** or
  **Connect**, then pick the user's existing connection to that connector, or create one.
  An OBO connector doesn't open a sign-in dialog.

The page is the same one as the test pane's **More** > **Manage connections**, except that it
names the channel explicitly. The maker page
`https://copilotstudio.microsoft.com/environments/<environment-id>/bots/<bot-id>/settings/connections`
redirects end users to the agent's Overview page and doesn't help.

Verified 2026-12-11, in this order:
1. The test user repaired the `pva-studio` bindings for both agents. The web UI still returned
   404, and the adapter received no call on the specialist's A2A route.
2. The user then repaired the `pva-published-engine-direct` bindings for the orchestrator and
   the specialist.
3. The next web UI question returned an answer with sources. The adapter logged the A2A call
   from `CopilotStudio PowerFx` (HTTP 200, no OAuth card), and no additional connections were
   created.

## Troubleshooting

| Symptom (as the end user) | Likely cause | Fix |
| --- | --- | --- |
| "<connector> — Connect your account, then select Continue" | Stored copy has `isSSOSupported: false` (7), or the user can't view the connector (8) | Check the stored copy; if `false`, recreate with a new name in the right order (or wait, timing unknown). Otherwise `share-connector` |
| "Connect to continue" / **Allow** card | Consent bypass off on that agent (10) | `set-connector-consent-bypass --enabled true`, publish |
| Connect dialog asks the maker to sign in in a pop-up | Connector isn't OBO yet (5) | Run `convert-connector-obo` before **Next** |
| `AADSTS65001` in the connector's error | No `AllPrincipals` grant (2) | `grant-knowledge-consent` (knowledge) or `register-hub --admin-consent` again |
| `ConnectorRequestFailure`, HTTP 404, "CONNECTION REPAIR REQUIRED", and the adapter never receives the A2A call | The user's connection was deleted (12) | The user repairs the binding for the client's channel ([Repairing a user's broken binding](#repairing-a-users-broken-binding)) |
| Still 404 after repairing in the test pane's **Manage connections** | That repaired the `pva-studio` binding only | Repair the `pva-published-engine-direct` binding as well |
| Old behaviour after a fix | Agent not republished (11) | Publish and check `publishedon` |
| Maker test pane works, end users don't | The maker connection hides conditions 7, 8 and 12 | Always test as a non-maker user |
