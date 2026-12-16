using System.Text.Json.Nodes;

namespace FoundryCopilotA2A.Cli;

internal static partial class EntraCommands
{
    internal static string KnowledgeScope(CommandArguments args)
    {
        var scope = args.Optional("api-scope", "access_as_user")!;
        return System.Text.RegularExpressions.Regex.IsMatch(scope, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,255}\z")
            ? scope : throw new CliException("--api-scope must be a bare delegated scope name.");
    }

    public static async Task<int> GrantKnowledgeConsentAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("api-client-id", "oauth-client-id", "api-scope", "help");
        var scope = KnowledgeScope(args);
        var apiId = RequireGuid(args, "api-client-id");
        var clientId = RequireGuid(args, "oauth-client-id");
        await ValidateKnowledgeClientAsync(context, apiId, clientId, ct, scope);
        await GrantVerifiedAdminConsentAsync(context, clientId, apiId, ct, scope);
        context.Out.WriteLine("Granted consent for only the dedicated knowledge API scope.");
        return 0;
    }

    internal static async Task ValidateKnowledgeClientAsync(CliContext context, string apiId, string clientId, CancellationToken ct, string scope = "access_as_user")
    {
        var scopeId = await ResolveAccessAsUserScopeIdAsync(context, apiId, ct, scope);
        var result = await AzAsync(context, ct, "ad", "app", "show", "--id", clientId, "-o", "json");
        var app = JsonNode.Parse(result.StandardOutput)!;
        var access = app["requiredResourceAccess"] as JsonArray;
        if (app["signInAudience"]?.GetValue<string>() != "AzureADMyOrg" || access is not { Count: 1 } ||
            access[0]?["resourceAppId"]?.GetValue<string>() != apiId ||
            access[0]?["resourceAccess"]?.AsArray().Count != 1 ||
            access[0]?["resourceAccess"]?[0]?["id"]?.GetValue<string>() != scopeId ||
            access[0]?["resourceAccess"]?[0]?["type"]?.GetValue<string>() != "Scope")
            throw new CliException("Consent is allowed only for a single-tenant client requesting just this API's delegated scope.");
    }

    // Right after the service principals are created, admin-consent can succeed without storing a grant.
    internal static async Task GrantVerifiedAdminConsentAsync(CliContext context, string clientId, string apiClientId,
        CancellationToken ct, string scope = "access_as_user")
    {
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        for (var attempt = 1; ; attempt++)
        {
            await AzAsync(context, ct, "ad", "app", "permission", "admin-consent", "--id", clientId, "--only-show-errors");
            var client = await ServicePrincipalIdAsync(context, token, clientId, ct);
            var api = await ServicePrincipalIdAsync(context, token, apiClientId, ct);
            if (client is not null && api is not null && HasAdminGrant((await SearchKnowledgeCommands.RestAsync(context, token,
                    HttpMethod.Get, $"https://graph.microsoft.com/v1.0/servicePrincipals/{client}/oauth2PermissionGrants",
                    null, ct))!, api, scope))
                return;
            if (attempt == 6)
                throw new CliException($"Admin consent reported success but no tenant-wide {scope} grant appeared. " +
                    $"Rerun grant-knowledge-consent --api-client-id {apiClientId} --oauth-client-id {clientId} --api-scope {scope}.");
            context.Out.WriteLine("Admin consent is not visible yet; retrying in 10 seconds...");
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    internal static async Task<string?> ServicePrincipalIdAsync(CliContext context, string token, string appId, CancellationToken ct) =>
        (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/servicePrincipals(appId='{appId}')?$select=id", null, ct, allowMissing: true))
        ?["id"]?.GetValue<string>();

    internal static bool HasAdminGrant(JsonNode grants, string apiServicePrincipalId, string scope = "access_as_user") =>
        grants["value"]?.AsArray().Any(g =>
            g?["consentType"]?.GetValue<string>() == "AllPrincipals" &&
            string.Equals(g?["resourceId"]?.GetValue<string>(), apiServicePrincipalId, StringComparison.OrdinalIgnoreCase) &&
            g?["scope"]?.GetValue<string>().Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(scope) == true) == true;

    public static async Task<int> RegisterKnowledgeApiAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        await CreateKnowledgeApiAsync(context, args, ct);
        return 0;
    }

    internal static async Task<string> CreateKnowledgeApiAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("display-name", "preauthorize-azure-cli", "resume-client-id", "api-scope", "help");
        var scope = KnowledgeScope(args);
        var name = args.Require("display-name");
        var existing = await AzAsync(context, ct, "ad", "app", "list", "--display-name", name, "--query", "[].appId", "-o", "tsv");
        var resume = args.Optional("resume-client-id");
        if (!string.IsNullOrWhiteSpace(existing.StandardOutput) && resume != existing.StandardOutput.Trim())
            throw new CliException("An application with this name already exists. Refusing to duplicate it.");
        if (resume is not null && (!Guid.TryParse(resume, out _) || resume != existing.StandardOutput.Trim()))
            throw new CliException("--resume-client-id must identify the existing application with this exact display name.");
        var clientId = resume ?? (await AzAsync(context, ct, "ad", "app", "create", "--display-name", name,
            "--sign-in-audience", "AzureADMyOrg", "--query", "appId", "-o", "tsv")).StandardOutput.Trim();
        var scopeId = Guid.NewGuid().ToString();
        context.Out.WriteLine($"Created knowledge API registration {clientId}.");
        var api = new JsonObject
        {
            ["requestedAccessTokenVersion"] = 2,
            ["oauth2PermissionScopes"] = new JsonArray(new JsonObject
            {
                ["id"] = scopeId, ["value"] = scope, ["type"] = "Admin", ["isEnabled"] = true,
                ["adminConsentDisplayName"] = "Read Search knowledge",
                ["adminConsentDescription"] = "Read the Search index through API Management as the signed-in user."
            })
        };
        var patch = new JsonObject
        {
            ["identifierUris"] = new JsonArray($"api://{clientId}"), ["api"] = api
        };
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var url = $"https://graph.microsoft.com/v1.0/applications(appId='{clientId}')";
        if (resume is not null)
        {
            var incomplete = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!;
            if (incomplete["api"]?["oauth2PermissionScopes"]?.AsArray().Count > 0 ||
                incomplete["identifierUris"]?.AsArray().Count > 0 ||
                incomplete["signInAudience"]?.GetValue<string>() != "AzureADMyOrg")
                throw new CliException("Only an incomplete single-tenant registration with no audience or scopes can be resumed.");
        }
        await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Patch, url, patch, ct);
        if (args.Flag("preauthorize-azure-cli"))
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Patch, url,
                new JsonObject
                {
                    ["api"] = new JsonObject
                    {
                        ["preAuthorizedApplications"] = new JsonArray(new JsonObject
                        {
                            ["appId"] = SearchKnowledgeContract.AzureCliClientId,
                            ["delegatedPermissionIds"] = new JsonArray(scopeId)
                        })
                    }
                }, ct);
        await AzAsync(context, ct, "ad", "sp", "create", "--id", clientId, "--output", "none");
        var saved = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!;
        if (saved["api"]?["oauth2PermissionScopes"]?.AsArray().Any(s => s?["id"]?.GetValue<string>() == scopeId) != true)
            throw new CliException($"Scope verification failed. Registration {clientId} remains for inspection.");
        context.Out.WriteLine($"Verified API audience api://{clientId}; scope {scope}. No secret or public-client flow was created.");
        return clientId;
    }

    // Microsoft's Azure API Connections service obtains tokens for an on-behalf-of connector client.
    internal const string AzureApiConnectionsClientId = "fe053c5f-3692-4f14-aef2-ee34fc081cae";

    public static async Task<int> EnableConnectorOboAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("client-id", "admin-only-scope", "help");
        var clientId = RequireGuid(args, "client-id");
        await EnableConnectorOboAsync(context, clientId, ct, args.Flag("admin-only-scope"));
        context.Out.WriteLine("Next: republish the connector with publish-search-connector --on-behalf-of-login.");
        return 0;
    }

    internal static async Task EnableConnectorOboAsync(CliContext context, string clientId, CancellationToken ct, bool adminOnly = false)
    {
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var url = $"https://graph.microsoft.com/v1.0/applications(appId='{clientId}')";
        var app = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!;
        if (app["signInAudience"]?.GetValue<string>() != "AzureADMyOrg")
            throw new CliException("On-behalf-of login is configured only for a single-tenant connector client.");
        if (app["requiredResourceAccess"]?.AsArray().Any(r => r?["resourceAccess"]?.AsArray()
                .Any(a => a?["type"]?.GetValue<string>() == "Scope") == true) != true)
            throw new CliException("The connector client has no delegated API permission to exchange the user's token for.");
        if (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                $"https://graph.microsoft.com/v1.0/servicePrincipals(appId='{AzureApiConnectionsClientId}')?$select=id",
                null, ct, allowMissing: true) is null)
            throw new CliException(
                $"The Azure API Connections service principal ({AzureApiConnectionsClientId}) is not provisioned in this tenant. " +
                "A tenant administrator must provision it first: " +
                "https://learn.microsoft.com/power-apps/maker/canvas-apps/add-manage-connections");

        var patch = BuildOnBehalfOfScopePatch(app, clientId, Guid.NewGuid().ToString(), adminOnly);
        if (patch is not null)
        {
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Patch, url, patch, ct);
            context.Out.WriteLine($"Exposed api://{clientId}/access_as_user on the connector client.");
            // Graph rejects preauthorizing a scope that is not yet readable.
            for (var attempt = 0; attempt < 12 && OnBehalfOfScopeId(
                     (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!) is null; attempt++)
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        await PreauthorizeClientAsync(context,
            CommandArguments.Parse(["--api-client-id", clientId, "--client-id", AzureApiConnectionsClientId]), ct);
        var saved = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!;
        if (!IsOnBehalfOfReady(saved, clientId))
            throw new CliException("On-behalf-of verification failed; inspect the connector client's exposed API.");
        context.Out.WriteLine("Verified: Azure API Connections can obtain connector tokens for signed-in users.");
    }

    internal static JsonObject? BuildOnBehalfOfScopePatch(JsonNode app, string clientId, string scopeId, bool adminOnly = false)
    {
        var uri = $"api://{clientId}";
        var uris = app["identifierUris"]?.AsArray().Select(u => u!.GetValue<string>()).ToList() ?? [];
        var scopes = app["api"]?["oauth2PermissionScopes"]?.AsArray() ?? [];
        if (scopes.Any(s => s?["value"]?.GetValue<string>() == "access_as_user") && OnBehalfOfScopeId(app) is null)
            throw new CliException("The connector client has a disabled access_as_user scope. Enable or remove it first.");
        if (adminOnly && scopes.Any(s => s?["value"]?.GetValue<string>() == "access_as_user" && s["type"]?.GetValue<string>() != "Admin"))
            throw new CliException("The existing access_as_user scope is not Admin-only. Refusing to change its consent type.");
        var patch = new JsonObject();
        if (!uris.Contains(uri, StringComparer.OrdinalIgnoreCase))
            patch["identifierUris"] = new JsonArray([.. uris.Append(uri).Select(u => (JsonNode)u)]);
        if (OnBehalfOfScopeId(app) is null)
        {
            // Graph replaces the whole collection, so every existing scope is kept unchanged.
            var all = scopes.DeepClone().AsArray();
            all.Add(new JsonObject
            {
                ["id"] = scopeId, ["value"] = "access_as_user", ["type"] = adminOnly ? "Admin" : "User", ["isEnabled"] = true,
                ["adminConsentDisplayName"] = "Allow Azure API Connections to obtain tokens on behalf of users",
                ["adminConsentDescription"] = "Allows the Azure API Connections service to obtain connector tokens on behalf of the signed-in user.",
                ["userConsentDisplayName"] = "Allow the connector to act on your behalf",
                ["userConsentDescription"] = "Allows the connector to call its API on your behalf."
            });
            patch["api"] = new JsonObject { ["oauth2PermissionScopes"] = all };
        }
        return patch.Count == 0 ? null : patch;
    }

    internal static string? OnBehalfOfScopeId(JsonNode app) =>
        app["api"]?["oauth2PermissionScopes"]?.AsArray()
            .FirstOrDefault(s => s?["value"]?.GetValue<string>() == "access_as_user" &&
                                 s?["isEnabled"]?.GetValue<bool>() == true)?["id"]?.GetValue<string>();

    internal static bool IsOnBehalfOfReady(JsonNode app, string clientId) =>
        OnBehalfOfScopeId(app) is { } scopeId &&
        app["identifierUris"]?.AsArray().Any(u => string.Equals(
            u?.GetValue<string>(), $"api://{clientId}", StringComparison.OrdinalIgnoreCase)) == true &&
        app["api"]?["preAuthorizedApplications"]?.AsArray().Any(p =>
            string.Equals(p?["appId"]?.GetValue<string>(), AzureApiConnectionsClientId, StringComparison.OrdinalIgnoreCase) &&
            p?["delegatedPermissionIds"]?.AsArray().Any(id => string.Equals(
                id?.GetValue<string>(), scopeId, StringComparison.OrdinalIgnoreCase)) == true) == true;
}
