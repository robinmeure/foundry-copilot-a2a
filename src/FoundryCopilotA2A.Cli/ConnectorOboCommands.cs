using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FoundryCopilotA2A.Cli;

// The Copilot Studio A2A wizard emits an extra client-credentials security definition. The Power Apps
// Security tab turns it into a second connection parameter set, after which Copilot Studio shows each
// user a connection card instead of creating the on-behalf-of connection silently. That parameter set
// cannot be removed from a solution connector's Dataverse record, so the conversion is done here instead.
internal static class ConnectorOboCommands
{
    internal const string PrimarySecurityDefinition = "oauth2-auth";
    private const string ApiRoot = "https://api.powerapps.com/providers/Microsoft.PowerApps";

    public static async Task<int> ConvertAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("environment-id", "connector-name", "display-name", "tenant-id", "help");
        var environmentId = RequireGuid(args, "environment-id");
        var tenantId = RequireGuid(args, "tenant-id");
        var filter = Uri.EscapeDataString($"environment eq '{environmentId}'");
        var powerApps = await SearchKnowledgeCommands.TokenAsync(context, "https://service.powerapps.com/", ct);
        var connectorName = await ConnectorNameAsync(context, args, powerApps, filter, ct);
        var connectorUrl = $"{ApiRoot}/apis/{Uri.EscapeDataString(connectorName)}?api-version=2016-11-01&$filter={filter}";
        var current = (await SearchKnowledgeCommands.RestAsync(
            context, powerApps, HttpMethod.Get, connectorUrl, null, ct))!["properties"]!.AsObject();
        if (HasParameterSets(current))
            throw new CliException(
                "The connector has more than one authentication type, usually added by converting it in the Power Apps " +
                "Security tab. Copilot Studio then asks every user to connect, and the solution record keeps the extra " +
                "type. Recreate the A2A connected agent and convert the new connector with this command instead.");
        var displayName = current["displayName"]!.GetValue<string>();
        var swagger = await DownloadDefinitionAsync(context, current, ct);
        var clientId = current["connectionParameters"]?["token"]?["oAuthSettings"]?["clientId"]?.GetValue<string>();
        if (!Guid.TryParse(clientId, out _))
            throw new CliException("The connector has no OAuth client ID.");

        var graph = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var application = (await SearchKnowledgeCommands.RestAsync(context, graph, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/applications(appId='{clientId}')", null, ct))!;
        if (!EntraCommands.IsOnBehalfOfReady(application, clientId!))
            throw new CliException(
                $"The OAuth client is not prepared for on-behalf-of login. Run enable-connector-obo --client-id {clientId} first.");
        var appUrl = $"https://graph.microsoft.com/v1.0/applications/{application["id"]!.GetValue<string>()}";
        var credentialName = SearchKnowledgeCommands.CredentialName(environmentId, displayName);
        var priorCredentials = SearchKnowledgeCommands.PriorCredentialKeys(application, credentialName);
        var password = (await SearchKnowledgeCommands.RestAsync(context, graph, HttpMethod.Post, appUrl + "/addPassword",
            new JsonObject
            {
                ["passwordCredential"] = new JsonObject
                {
                    ["displayName"] = credentialName,
                    ["endDateTime"] = DateTimeOffset.UtcNow.AddMonths(6).ToString("O")
                }
            }, ct))!;
        string resource;
        try
        {
            var payload = BuildConversionPayload(
                current, swagger, environmentId, tenantId, password["secretText"]!.GetValue<string>(), out resource);
            await SearchKnowledgeCommands.RestAsync(context, powerApps, HttpMethod.Patch, connectorUrl, payload, ct);
        }
        catch (CliException exception)
        {
            await SearchKnowledgeCommands.RestAsync(context, graph, HttpMethod.Post, appUrl + "/removePassword",
                new JsonObject { ["keyId"] = password["keyId"]!.DeepClone() }, ct);
            throw new CliException($"Connector conversion failed; the new OAuth credential was revoked. {exception.Message}");
        }

        var saved = (await SearchKnowledgeCommands.RestAsync(
            context, powerApps, HttpMethod.Get, connectorUrl, null, ct))!["properties"]!.AsObject();
        var oauth = saved["connectionParameters"]?["token"]?["oAuthSettings"];
        if (oauth?["identityProvider"]?.GetValue<string>() != "aad" ||
            !SearchKnowledgeCommands.OnBehalfOfLoginEnabled(oauth) ||
            oauth["customParameters"]?["ResourceUri"]?["value"]?.GetValue<string>() != resource ||
            HasParameterSets(saved) ||
            SecurityDefinitionCount(await DownloadDefinitionAsync(context, saved, ct)) != 1)
            throw new CliException("The saved connector does not show a single Microsoft Entra ID on-behalf-of authentication type.");
        var redirect = oauth["redirectUrl"]?.GetValue<string>();
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var callback) || callback.Scheme != "https" ||
            !callback.Host.EndsWith(".consent.azure-apim.net", StringComparison.OrdinalIgnoreCase) ||
            callback.AbsolutePath == "/redirect")
            throw new CliException("The connector was converted, but its OAuth callback could not be verified.");
        await EntraCommands.RegisterWebRedirectAsync(context,
            CommandArguments.Parse(["--client-id", clientId!, "--redirect-uri", callback.AbsoluteUri]), ct);
        foreach (var key in priorCredentials)
            await SearchKnowledgeCommands.RestAsync(context, graph, HttpMethod.Post, appUrl + "/removePassword",
                new JsonObject { ["keyId"] = key }, ct);
        context.Out.WriteLine($"Converted {displayName} to Microsoft Entra ID on-behalf-of login for {resource}.");
        context.Out.WriteLine($"OAuth callback registered. Credential expires {password["endDateTime"]}.");

        if (string.Equals(saved["almMode"]?.GetValue<string>(), "Solution", StringComparison.OrdinalIgnoreCase))
            await VerifySolutionRecordAsync(context, powerApps, environmentId,
                saved["xrmConnectorId"]!.GetValue<string>(), ct);
        context.Out.WriteLine(
            "Next: create the maker connection on the connected agent, keep End user credentials, and publish the agent. " +
            "Don't save this connector from the Power Apps Security tab afterwards.");
        return 0;
    }

    internal static JsonObject BuildConversionPayload(JsonObject current, JsonObject swagger, string environmentId,
        string tenantId, string clientSecret, out string resource) =>
        new()
        {
            ["properties"] = new JsonObject
            {
                ["connectionParameters"] = BuildOnBehalfOfConnectionParameters(
                    current["connectionParameters"]!.AsObject(), tenantId, clientSecret, out resource),
                ["openApiDefinition"] = SingleSecurityDefinition(swagger),
                ["backendService"] = current["backendService"]?.DeepClone(),
                ["environment"] = new JsonObject { ["name"] = environmentId },
                ["description"] = current["description"]?.DeepClone(),
                ["iconBrandColor"] = current["iconBrandColor"]?.DeepClone(),
                ["policyTemplateInstances"] = current["policyTemplateInstances"]?.DeepClone() ?? new JsonArray()
            }
        };

    internal static JsonObject BuildOnBehalfOfConnectionParameters(
        JsonObject current, string tenantId, string clientSecret, out string resource)
    {
        var token = current["token"]?.AsObject() ?? throw new CliException("The connector has no OAuth connection parameter.");
        var settings = token["oAuthSettings"]!.AsObject();
        var provider = settings["identityProvider"]?.GetValue<string>();
        if (provider is not ("oauth2" or "aad"))
            throw new CliException($"Identity provider '{provider}' is not generic OAuth 2.0 or Microsoft Entra ID.");
        var clientId = settings["clientId"]!.GetValue<string>();
        var scopes = settings["scopes"]?.AsArray().Select(scope => scope!.GetValue<string>()).ToArray() ?? [];
        resource = ResourceFromScopes(scopes, clientId);
        var oauth = new JsonObject
        {
            ["identityProvider"] = "aad",
            ["clientId"] = clientId,
            ["clientSecret"] = clientSecret,
            ["scopes"] = new JsonArray([.. scopes.Select(scope => (JsonNode)scope)]),
            ["redirectMode"] = settings["redirectMode"]?.DeepClone() ?? "GlobalPerConnector",
            ["properties"] = new JsonObject
            {
                ["IsFirstParty"] = settings["properties"]?["IsFirstParty"]?.DeepClone() ?? "False",
                ["AzureActiveDirectoryResourceId"] = resource,
                ["IsOnbehalfofLoginSupported"] = true
            },
            ["customParameters"] = new JsonObject
            {
                ["LoginUri"] = new JsonObject { ["value"] = "https://login.microsoftonline.com" },
                ["TenantId"] = new JsonObject { ["value"] = tenantId },
                ["ResourceUri"] = new JsonObject { ["value"] = resource },
                ["EnableOnbehalfOfLogin"] = new JsonObject { ["value"] = "true" }
            }
        };
        if (settings["redirectUrl"] is { } redirect) oauth["redirectUrl"] = redirect.DeepClone();
        return new JsonObject
        {
            ["token"] = new JsonObject
            {
                ["type"] = "oauthSetting",
                ["oAuthSettings"] = oauth,
                ["uiDefinition"] = token["uiDefinition"]?.DeepClone()
            },
            // Saved by the Power Apps editor for every Microsoft Entra ID connector.
            ["token:TenantId"] = new JsonObject
            {
                ["type"] = "string",
                ["metadata"] = new JsonObject { ["sourceType"] = "AzureActiveDirectoryTenant" },
                ["uiDefinition"] = new JsonObject
                {
                    ["constraints"] = new JsonObject { ["required"] = "false", ["hidden"] = "true" }
                }
            }
        };
    }

    internal static string ResourceFromScopes(IEnumerable<string> scopes, string clientId)
    {
        var resources = scopes
            .SelectMany(scope => scope.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(scope => scope.StartsWith("api://", StringComparison.OrdinalIgnoreCase) &&
                            scope.LastIndexOf('/') > "api://".Length)
            .Select(scope => scope[..scope.LastIndexOf('/')])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (resources.Length != 1)
            throw new CliException("The connector scopes must name exactly one api://<backend-client-id>/<scope> resource.");
        if (string.Equals(resources[0], $"api://{clientId}", StringComparison.OrdinalIgnoreCase))
            throw new CliException("The connector scope names the connector's own client; it must name the backend API.");
        return resources[0];
    }

    internal static JsonObject SingleSecurityDefinition(JsonObject swagger)
    {
        var copy = swagger.DeepClone().AsObject();
        var primary = copy["securityDefinitions"]?[PrimarySecurityDefinition]?.DeepClone()
            ?? throw new CliException($"The connector definition has no '{PrimarySecurityDefinition}' security definition.");
        copy["securityDefinitions"] = new JsonObject { [PrimarySecurityDefinition] = primary };
        var scopes = primary["scopes"]?.AsObject().Select(scope => (JsonNode)scope.Key).ToArray() ?? [];
        copy["security"] = new JsonArray(new JsonObject { [PrimarySecurityDefinition] = new JsonArray(scopes) });
        var operations = (copy["paths"] as JsonObject ?? [])
            .Select(path => path.Value).OfType<JsonObject>()
            .SelectMany(path => path.Select(operation => operation.Value).OfType<JsonObject>());
        foreach (var operation in operations)
        {
            if (operation["security"] is not JsonArray requirements) continue;
            foreach (var requirement in requirements.OfType<JsonObject>()
                         .Where(item => item.Any(entry => entry.Key != PrimarySecurityDefinition)).ToArray())
                requirements.Remove(requirement);
        }
        return copy;
    }

    internal static bool HasParameterSets(JsonNode properties) =>
        properties["connectionParameterSets"]?["values"] is JsonArray { Count: > 0 };

    internal static int SecurityDefinitionCount(JsonNode swagger) =>
        swagger["securityDefinitions"] is JsonObject definitions ? definitions.Count : 0;

    internal static async Task<JsonObject> DownloadDefinitionAsync(CliContext context, JsonObject properties, CancellationToken ct)
    {
        // A read-only SAS link to the definition as authored; the runtime copy rewrites host and base path.
        var link = properties["apiDefinitions"]?["originalSwaggerUrl"]?.GetValue<string>();
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase))
            throw new CliException("The connector's original API definition link is missing or unexpected.");
        using var response = await context.HttpClient.GetAsync(uri, ct);
        if (!response.IsSuccessStatusCode)
            throw new CliException($"Downloading the connector's API definition failed: HTTP {(int)response.StatusCode}.");
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
    }

    private static async Task VerifySolutionRecordAsync(
        CliContext context, string powerAppsToken, string environmentId, string connectorId, CancellationToken ct)
    {
        var instance = await DataverseInstanceAsync(context, powerAppsToken, environmentId, ct);
        var token = await SearchKnowledgeCommands.TokenAsync(context, instance, ct);
        var url = $"{instance}/api/data/v9.2/connectors({Guid.Parse(connectorId)})" +
                  "?$select=connectionparameters,connectionparametersets,openapidefinition";
        for (var attempt = 0; ; attempt++)
        {
            var record = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!;
            var parameters = JsonNode.Parse(record["connectionparameters"]?.GetValue<string>() ?? "{}")!;
            if (parameters["token"]?["oAuthSettings"]?["identityProvider"]?.GetValue<string>() == "aad")
            {
                var sets = record["connectionparametersets"]?.GetValue<string>();
                if ((!string.IsNullOrWhiteSpace(sets) && HasParameterSets(new JsonObject { ["connectionParameterSets"] = JsonNode.Parse(sets) })) ||
                    SecurityDefinitionCount(JsonNode.Parse(record["openapidefinition"]?.GetValue<string>() ?? "{}")!) != 1)
                    throw new CliException(
                        "The connector's Dataverse solution record still lists more than one authentication type. " +
                        "Recreate the A2A connected agent and convert the new connector with this command.");
                context.Out.WriteLine("Verified a single authentication type in the Power Platform and Dataverse definitions.");
                return;
            }
            if (attempt == 11)
                throw new CliException("The Dataverse solution record did not pick up the conversion within one minute.");
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private static string RequireGuid(CommandArguments args, string name) =>
        Guid.TryParse(args.Require(name), out var value) ? value.ToString() : throw new CliException($"--{name} must be a GUID.");

    // Copilot Studio creates a user's on-behalf-of connection silently only when that user can view the
    // connector; otherwise it shows a connection card. Solution connectors are Dataverse records and are
    // shared there; environment connectors are shared through the Power Platform API.
    public static async Task<int> ShareAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("environment-id", "connector-name", "display-name", "principal-id", "principal-type", "help");
        var environmentId = RequireGuid(args, "environment-id");
        var principalId = RequireGuid(args, "principal-id");
        var principalType = args.Optional("principal-type", "User")!;
        if (principalType is not ("User" or "Group"))
            throw new CliException("--principal-type must be User or Group.");
        var filter = Uri.EscapeDataString($"environment eq '{environmentId}'");
        var powerApps = await SearchKnowledgeCommands.TokenAsync(context, "https://service.powerapps.com/", ct);
        var connectorName = await ConnectorNameAsync(context, args, powerApps, filter, ct);
        var connectorUrl = $"{ApiRoot}/apis/{Uri.EscapeDataString(connectorName)}";
        var properties = (await SearchKnowledgeCommands.RestAsync(context, powerApps, HttpMethod.Get,
            $"{connectorUrl}?api-version=2016-11-01&$filter={filter}", null, ct))!["properties"]!;
        var displayName = properties["displayName"]!.GetValue<string>();

        if (string.Equals(properties["almMode"]?.GetValue<string>(), "Solution", StringComparison.OrdinalIgnoreCase))
        {
            var instance = await DataverseInstanceAsync(context, powerApps, environmentId, ct);
            var token = await SearchKnowledgeCommands.TokenAsync(context, instance, ct);
            var (set, key, type) = principalType == "User"
                ? ("systemusers", "systemuserid", "systemuser")
                : ("teams", "teamid", "team");
            var principal = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                    $"{instance}/api/data/v9.2/{set}?$select={key}&$filter=azureactivedirectoryobjectid eq {principalId}",
                    null, ct))!["value"]!.AsArray().SingleOrDefault()?[key]?.GetValue<string>()
                ?? throw new CliException(principalType == "User"
                    ? "The user is not a member of the environment's Dataverse. Share the agent with the user first."
                    : "The group has no Dataverse team in this environment. Create a Microsoft Entra group team for it first.");
            var connectorId = properties["xrmConnectorId"]!.GetValue<string>();
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Post, $"{instance}/api/data/v9.2/GrantAccess",
                new JsonObject
                {
                    ["Target"] = new JsonObject
                    {
                        ["connectorid"] = connectorId, ["@odata.type"] = "Microsoft.Dynamics.CRM.connector"
                    },
                    ["PrincipalAccess"] = new JsonObject
                    {
                        ["Principal"] = new JsonObject { [key] = principal, ["@odata.type"] = $"Microsoft.Dynamics.CRM.{type}" },
                        ["AccessMask"] = "ReadAccess"
                    }
                }, ct);
            var access = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                $"{instance}/api/data/v9.2/{set}({principal})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(Target=@t)" +
                $"?@t={{'@odata.id':'connectors({connectorId})'}}", null, ct))!["AccessRights"]?.GetValue<string>() ?? "";
            if (!access.Contains("ReadAccess", StringComparison.Ordinal))
                throw new CliException("Dataverse did not report read access to the connector after sharing.");
        }
        else
        {
            var tenantId = (await SearchKnowledgeCommands.RestAsync(context,
                await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct), HttpMethod.Get,
                "https://graph.microsoft.com/v1.0/organization?$select=id", null, ct))!["value"]![0]!["id"]!.GetValue<string>();
            await SearchKnowledgeCommands.RestAsync(context, powerApps, HttpMethod.Post,
                $"{connectorUrl}/modifyPermissions?api-version=2016-11-01&$filter={filter}",
                new JsonObject
                {
                    ["put"] = new JsonArray(new JsonObject
                    {
                        ["properties"] = new JsonObject
                        {
                            ["roleName"] = "CanView",
                            ["principal"] = new JsonObject
                            {
                                ["id"] = principalId, ["type"] = principalType, ["tenantId"] = tenantId
                            },
                            ["NotifyShareTargetOption"] = "DoNotNotify"
                        }
                    }),
                    ["delete"] = new JsonArray()
                }, ct);
            var permissions = (await SearchKnowledgeCommands.RestAsync(context, powerApps, HttpMethod.Get,
                $"{connectorUrl}/permissions?api-version=2016-11-01&$filter={filter}", null, ct))!["value"]!.AsArray();
            if (!permissions.Any(p => string.Equals(p?["properties"]?["principal"]?["id"]?.GetValue<string>(), principalId,
                    StringComparison.OrdinalIgnoreCase)))
                throw new CliException("The Power Platform API did not report the new connector permission.");
        }
        context.Out.WriteLine($"Shared {displayName} with {principalType.ToLowerInvariant()} {principalId} (view only).");
        return 0;
    }

    public static async Task<int> DiagnoseSearchAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("environment-id", "connector-name", "display-name", "user-id", "tenant-id", "admin-client-id", "help");
        var environment = RequireGuid(args, "environment-id");
        var user = RequireGuid(args, "user-id");
        ValidateConnectorSelector(args);
        var filter = Uri.EscapeDataString($"environment eq '{environment}'");
        string powerApps;
        string? graph = null;
#if !SEARCH_DIAGNOSTICS
        if (!args.Has("tenant-id") && !args.Has("admin-client-id"))
            powerApps = await SearchKnowledgeCommands.TokenAsync(context, "https://service.powerapps.com/", ct);
        else
#endif
            (powerApps, graph) = await InteractiveAuth.AcquireDiagnosticTokensAsync(context,
                RequireGuid(args, "tenant-id"), RequireGuid(args, "admin-client-id"), ct);
        var name = await ConnectorNameAsync(context, args, powerApps, filter, ct);
        var url = $"{ApiRoot}/apis/{name}";
        var query = $"?api-version=2016-11-01&$filter={filter}";
        var failed = false;
        void Check(bool ok, string label)
        {
            context.Out.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {label}");
            failed |= !ok;
        }

        async Task<JsonObject> Get(string token, string address) =>
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, address, null, ct)
            ?? throw new CliException("Missing diagnostic response.");

        var properties = (await Get(powerApps, url + query))["properties"]!.AsObject();
        var swagger = await DownloadDefinitionAsync(context, properties, ct);
        context.Out.WriteLine($"{properties["displayName"]} -> {swagger["host"]}{swagger["basePath"]}");
        Check(swagger["paths"]?["/search"]?["get"]?["operationId"]?.GetValue<string>()
            == SearchKnowledgeContract.SearchOperation, "SearchDocuments GET /search in authored connector");
        Check(SecurityDefinitionCount(swagger) == 1 && !HasParameterSets(properties), "Single authentication definition");
        var oauth = properties["connectionParameters"]?["token"]?["oAuthSettings"];
        Check(oauth is not null && SearchKnowledgeCommands.OnBehalfOfLoginEnabled(oauth), "On-behalf-of login enabled");

        if (properties["almMode"]?.GetValue<string>() == "Solution")
            context.Out.WriteLine("[CHECK] Verify Dataverse ReadAccess on this solution connector.");
        else
        {
            var permissions = await Get(powerApps, url + "/permissions" + query);
            var direct = permissions["value"]!.AsArray().Any(p =>
                string.Equals(p?["properties"]?["principal"]?["id"]?.GetValue<string>(), user, StringComparison.OrdinalIgnoreCase)
                && p?["properties"]?["roleName"]?.GetValue<string>() is "CanView" or "CanEdit" or "Owner");
            context.Out.WriteLine(direct ? "[PASS] Direct connector access" :
                "[CHECK] No direct grant observed. Verify group or inherited access before sharing.");
        }

        var connections = await Get(powerApps, $"{ApiRoot}/scopes/admin/environments/{environment}/connections?api-version=2016-11-01");
        var found = false;
        foreach (var connection in UserConnections(connections, name, user))
        {
            found = true;
            context.Out.WriteLine($"[INFO] User connection created {connection["createdTime"]}; statuses: " +
                string.Join(", ", connection["statuses"]?.AsArray().Select(s => s?["status"]?.ToString()) ?? []));
        }
        if (!found) context.Out.WriteLine("[INFO] No matching user connection observed on this page.");
        if (connections["nextLink"] != null || connections["@odata.nextLink"] != null)
            context.Out.WriteLine("[CHECK] Connection list truncated; results are incomplete.");

        if (!Guid.TryParse(oauth?["clientId"]?.GetValue<string>(), out var client))
            throw new CliException("Missing or invalid connector OAuth client ID.");
        graph ??= await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var app = await Get(graph, $"https://graph.microsoft.com/v1.0/applications(appId='{client}')");
        Check(EntraCommands.IsOnBehalfOfReady(app, client.ToString()), "Entra OBO client and preauthorization");
        var redirect = oauth?["redirectUrl"]?.GetValue<string>();
        Check(!string.IsNullOrEmpty(redirect) && app["web"]?["redirectUris"]?.AsArray()
            .Any(uri => uri?.GetValue<string>() == redirect) == true, "Connector callback registered on client");
        var scope = oauth?["scopes"]?.AsArray().Select(s => s?.GetValue<string>())
            .FirstOrDefault(s => s?.EndsWith("/access_as_user", StringComparison.Ordinal) == true);
        if (Uri.TryCreate(scope, UriKind.Absolute, out var resource) && resource.Scheme == "api"
            && resource.AbsolutePath == "/access_as_user" && Guid.TryParse(resource.Host, out var api))
        {
            var clientSp = await EntraCommands.ServicePrincipalIdAsync(context, graph, client.ToString(), ct);
            var apiSp = await EntraCommands.ServicePrincipalIdAsync(context, graph, api.ToString(), ct);
            Check(clientSp != null && apiSp != null && EntraCommands.HasAdminGrant(
                await Get(graph, $"https://graph.microsoft.com/v1.0/servicePrincipals/{clientSp}/oauth2PermissionGrants"), apiSp),
                "AllPrincipals access_as_user grant for the Search API");
        }
        else context.Out.WriteLine("[CHECK] Verify delegated admin consent manually; expected api://<guid>/access_as_user.");
        context.Out.WriteLine("[CHECK] In the calling agent verify Invoker, stored isSSOSupported=true, consent bypass and pva-studio binding.");
        return failed ? 1 : 0;
    }

    internal static IEnumerable<JsonNode> UserConnections(JsonObject response, string name, string user) =>
        response["value"]!.AsArray().Select(item => item!["properties"]!).Where(p =>
            string.Equals(p["apiId"]?.GetValue<string>().Split('/').Last(), name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p["createdBy"]?["id"]?.GetValue<string>(), user, StringComparison.OrdinalIgnoreCase));

    private static string ValidateConnectorSelector(CommandArguments args)
    {
        if (args.Has("connector-name") == args.Has("display-name"))
            throw new CliException("Supply either --connector-name or --display-name.");
        if (args.Has("connector-name"))
        {
            var name = args.Require("connector-name");
            return Regex.IsMatch(name, "^shared_[A-Za-z0-9._-]{1,200}$", RegexOptions.CultureInvariant)
                ? name
                : throw new CliException("--connector-name must be the connector's Power Platform resource name (shared_...).");
        }
        return args.Require("display-name");
    }

    private static async Task<string> ConnectorNameAsync(
        CliContext context, CommandArguments args, string powerAppsToken, string filter, CancellationToken ct)
    {
        var displayName = ValidateConnectorSelector(args);
        if (args.Has("connector-name")) return displayName;
        var matches = (await SearchKnowledgeCommands.RestAsync(context, powerAppsToken, HttpMethod.Get,
                $"{ApiRoot}/apis?api-version=2016-11-01&$filter={filter}", null, ct))!["value"]!.AsArray()
            .Where(api => api?["properties"]?["isCustomApi"]?.GetValue<bool>() == true &&
                          api["properties"]?["displayName"]?.GetValue<string>() == displayName)
            .Select(api => api!["name"]!.GetValue<string>())
            .ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new CliException(matches.Length == 0
                ? $"No custom connector named '{displayName}' exists in the environment."
                : $"Several custom connectors are named '{displayName}'; use --connector-name.");
    }

    private static async Task<string> DataverseInstanceAsync(
        CliContext context, string powerAppsToken, string environmentId, CancellationToken ct)
    {
        var environment = (await SearchKnowledgeCommands.RestAsync(context, powerAppsToken, HttpMethod.Get,
            $"https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/environments/{environmentId}?api-version=2020-10-01",
            null, ct))!;
        return environment["properties"]?["linkedEnvironmentMetadata"]?["instanceUrl"]?.GetValue<string>()?.TrimEnd('/')
            ?? throw new CliException("The environment has no Dataverse instance URL.");
    }
}
