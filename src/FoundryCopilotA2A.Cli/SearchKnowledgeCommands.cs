using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FoundryCopilotA2A.Cli;

internal static class SearchKnowledgeCommands
{
    private const string Arm = "https://management.azure.com";
    private const string Version = "?api-version=2024-05-01";
    private const string Owner = "Managed by FoundryCopilotA2A.Cli configure-search-knowledge.";

    public static async Task<int> ConfigureAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("subscription-id", "resource-group", "service-name", "search-resource-group",
            "search-service", "index", "fields", "citation-field", "api-id", "tenant-id", "api-client-id",
            "oauth-client-id", "also-accept", "output-directory", "apply", "update-policies", "help");
        var updatePolicies = args.Flag("update-policies");
        var subscription = GuidOption(args, "subscription-id");
        var tenant = GuidOption(args, "tenant-id");
        var audience = GuidOption(args, "api-client-id");
        var oauth = GuidOption(args, "oauth-client-id");
        var callers = Callers(audience, oauth, args.Optional("also-accept"));
        var group = Identifier(args.Require("resource-group"));
        var service = Identifier(args.Require("service-name"));
        var searchGroup = Identifier(args.Require("search-resource-group"));
        var searchService = Identifier(args.Require("search-service"));
        var index = Identifier(args.Require("index"));
        var citation = args.Optional("citation-field") is { } field ? Identifier(field) : null;
        var api = Identifier(args.Optional("api-id", "kamervragen-knowledge")!);
        // Update mode exports connector files only when asked; creation always exports them.
        var output = updatePolicies && args.Optional("output-directory") is null
            ? null
            : Path.GetFullPath(args.Require("output-directory"));
        if (output is not null &&
            (File.Exists(Path.Combine(output, "apiDefinition.json")) || File.Exists(Path.Combine(output, "apiProperties.json"))))
            throw new CliException("Output files already exist. Choose a new output directory.");
        var endpoint = $"https://{searchService}.search.windows.net";
        var armToken = await TokenAsync(context, Arm, ct);
        var searchToken = await TokenAsync(context, "https://search.azure.com", ct);
        var serviceUrl = $"{Arm}/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.ApiManagement/service/{service}";
        var searchResource = $"/subscriptions/{subscription}/resourceGroups/{searchGroup}/providers/Microsoft.Search/searchServices/{searchService}";
        var gateway = (await RestAsync(context, armToken, HttpMethod.Get, serviceUrl + Version, null, ct))!;
        var principal = gateway["identity"]?["principalId"]?.GetValue<string>()
            ?? throw new CliException("The selected APIM needs an existing system-assigned identity.");
        var gatewayUrl = gateway["properties"]!["gatewayUrl"]!.GetValue<string>();
        var schema = (await RestAsync(context, searchToken, HttpMethod.Get,
            $"{endpoint}/indexes/{index}?api-version=2024-07-01", null, ct))!;
        var columns = SearchKnowledgeContract.ReadColumns(schema, args.Require("fields"), citation);
        var profile = SearchKnowledgeContract.ReadSearchProfile(schema, columns);
        var apiUrl = $"{serviceUrl}/apis/{api}";
        var existing = await RestAsync(context, armToken, HttpMethod.Get, apiUrl + Version, null, ct, allowMissing: true);
        var summary = $"Target: {gatewayUrl}/{api}; index: {index}; fields: {string.Join(",", columns.Select(c => c.Name))}; " +
            $"citation: {profile.Url ?? "none"}; vector search: {(profile.VectorFields.Length > 0 ? string.Join(",", profile.VectorFields) : "none")}.";
        if (updatePolicies)
        {
            if (existing?["properties"]?["description"]?.GetValue<string>() != Owner)
                throw new CliException("--update-policies requires an existing API created by configure-search-knowledge.");
            context.Out.WriteLine(summary);
            var current = await RestAsync(context, armToken, HttpMethod.Get,
                apiUrl + "/policies/policy" + Version + "&format=rawxml", null, ct, allowMissing: true);
            var dropped = current?["properties"]?["value"]?.GetValue<string>() is { } xml ? DroppedCallers(xml, callers) : [];
            if (dropped.Length > 0)
                context.Out.WriteLine($"Warning: the API will stop accepting {string.Join(", ", dropped)}. " +
                    "Connectors using them will get 401. Keep them with --also-accept <api-client-id>:<oauth-client-id>.");
            if (!args.Flag("apply"))
            {
                context.Out.WriteLine("Preview only. Add --apply to upsert the operations and replace the API and operation policies.");
                return 0;
            }
            await PutPolicyAsync(context, armToken, apiUrl,
                SearchKnowledgeContract.ApiPolicy(tenant, callers), ct);
            foreach (var route in SearchKnowledgeContract.Routes)
                await PutOperationAsync(context, armToken, apiUrl, route,
                    SearchKnowledgeContract.OperationPolicy(route.Id, endpoint, index, columns, profile), ct);
            context.Out.WriteLine("Upserted and verified the API operations and policies.");
            if (output is null)
            {
                context.Out.WriteLine("The connector definition is unchanged. Add --output-directory to export a matching definition.");
                return 0;
            }
            await WriteConnectorFilesAsync(output, gatewayUrl, api, tenant, audience, oauth, columns, ct);
            context.Out.WriteLine($"Secretless connector files: {output}. Republish them with publish-search-connector.");
            return 0;
        }
        if (existing is not null)
            throw new CliException("The APIM API already exists; use --update-policies to refresh its policies.");
        var allApis = (await RestAsync(context, armToken, HttpMethod.Get, serviceUrl + "/apis" + Version, null, ct))!;
        if (allApis["value"]!.AsArray().Any(a => a?["properties"]?["path"]?.GetValue<string>() == api))
            throw new CliException("Another APIM API already uses the selected path.");
        context.Out.WriteLine(summary);
        context.Out.WriteLine("Only scalar allowlisted columns are exposed. Metadata filters use Search OData; $search uses semantic ranking.");
        if (!args.Flag("apply"))
        {
            context.Out.WriteLine("Preview only. Add --apply to grant Search read access, create the APIM API and export connector files.");
            return 0;
        }

        await context.Processes.CaptureAsync("az",
            ["role", "assignment", "create", "--assignee-object-id", principal, "--assignee-principal-type", "ServicePrincipal",
                "--role", "Search Index Data Reader", "--scope", searchResource, "--output", "none"], ct);
        context.Out.WriteLine("Granted APIM Search Index Data Reader on the selected Search service.");
        var properties = new JsonObject
        {
            ["displayName"] = "Kamervragen Knowledge", ["description"] = Owner,
            ["path"] = api, ["protocols"] = new JsonArray("https"),
            ["serviceUrl"] = endpoint, ["subscriptionRequired"] = true
        };
        await RestAsync(context, armToken, HttpMethod.Put, apiUrl + Version,
            new JsonObject { ["properties"] = properties.DeepClone() }, ct, createOnly: true);
        await PutPolicyAsync(context, armToken, apiUrl,
            SearchKnowledgeContract.ApiPolicy(tenant, callers), ct);
        foreach (var route in SearchKnowledgeContract.Routes)
            await PutOperationAsync(context, armToken, apiUrl, route,
                SearchKnowledgeContract.OperationPolicy(route.Id, endpoint, index, columns, profile), ct);
        properties["subscriptionRequired"] = false;
        await RestAsync(context, armToken, HttpMethod.Put, apiUrl + Version,
            new JsonObject { ["properties"] = properties }, ct);
        var saved = (await RestAsync(context, armToken, HttpMethod.Get, apiUrl + Version, null, ct))!;
        if (saved["properties"]?["description"]?.GetValue<string>() != Owner ||
            saved["properties"]?["subscriptionRequired"]?.GetValue<bool>() != false)
            throw new CliException("APIM configuration verification failed.");
        await WriteConnectorFilesAsync(output!, gatewayUrl, api, tenant, audience, oauth, columns, ct);
        context.Out.WriteLine($"Created and verified API {gatewayUrl}/{api}. Secretless connector files: {output}");
        context.Out.WriteLine("Search role propagation can take several minutes. Use publish-search-connector to create the enhanced connector.");
        return 0;
    }

    internal static async Task PutOperationAsync(CliContext context, string token, string apiUrl,
        (string Id, string Path) route, string policy, CancellationToken ct)
    {
        var parameters = new JsonArray();
        foreach (var name in new[] { "dataset", "table" }.Where(n => route.Path.Contains("{" + n + "}")))
            parameters.Add(new JsonObject { ["name"] = name, ["type"] = "string", ["required"] = true });
        var operationUrl = apiUrl + "/operations/" + route.Id;
        await RestAsync(context, token, HttpMethod.Put, operationUrl + Version,
            new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["displayName"] = route.Id, ["method"] = "GET", ["urlTemplate"] = route.Path,
                    ["templateParameters"] = parameters,
                    ["responses"] = new JsonArray()
                }
            }, ct);
        await PutPolicyAsync(context, token, operationUrl, policy, ct);
    }

    private static async Task WriteConnectorFilesAsync(string output, string gatewayUrl, string api, string tenant,
        string audience, string oauth, SearchKnowledgeColumn[] columns, CancellationToken ct)
    {
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "apiDefinition.json"),
            SearchKnowledgeContract.Definition(gatewayUrl, api, tenant, audience, columns).ToJsonString(), ct);
        await File.WriteAllTextAsync(Path.Combine(output, "apiProperties.json"),
            SearchKnowledgeContract.Properties(api, tenant, audience, oauth).ToJsonString(), ct);
    }

    public static async Task<int> PublishAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("directory", "environment-id", "existing-connector-name", "display-name", "on-behalf-of-login", "help");
        var directory = Path.GetFullPath(args.Require("directory"));
        var environmentId = GuidOption(args, "environment-id");
        var onBehalfOf = args.Flag("on-behalf-of-login");
        var definition = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "apiDefinition.json"), ct))!.AsObject();
        var properties = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "apiProperties.json"), ct))!.AsObject();
        await PublishConnectorAsync(context, definition, properties, environmentId, args.Optional("display-name"),
            args.Optional("existing-connector-name"), onBehalfOf, ct);
        return 0;
    }

    internal static async Task<string> PublishConnectorAsync(CliContext context, JsonObject definition,
        JsonObject properties, string environmentId, string? displayName, string? existingName, bool onBehalfOf,
        CancellationToken ct, Func<string, Task>? recordCreation = null)
    {
        var settings = properties["properties"]!["connectionParameters"]!["token"]!["oAuthSettings"]!;
        var clientId = settings["clientId"]!.GetValue<string>();
        if (!Guid.TryParse(clientId, out _)) throw new CliException("Invalid OAuth client ID.");
        var graphToken = await TokenAsync(context, "https://graph.microsoft.com", ct);
        var application = (await RestAsync(context, graphToken, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/applications(appId='{clientId}')", null, ct))!;
        if (onBehalfOf && !EntraCommands.IsOnBehalfOfReady(application, clientId))
            throw new CliException($"The OAuth client is not prepared for on-behalf-of login. Run enable-connector-obo --client-id {clientId} first.");
        var title = displayName ?? definition["info"]!["title"]!.GetValue<string>();
        var powerAppsToken = await TokenAsync(context, "https://service.powerapps.com/", ct);
        var apiRoot = "https://api.powerapps.com/providers/Microsoft.PowerApps";
        var filter = Uri.EscapeDataString($"environment eq '{environmentId}'");
        var listUrl = $"{apiRoot}/apis?api-version=2016-11-01&$filter={filter}";
        var connectors = (await RestAsync(context, powerAppsToken, HttpMethod.Get, listUrl, null, ct))!["value"]!.AsArray();
        var matching = connectors.Where(item => item?["properties"]?["displayName"]?.GetValue<string>() == title).ToArray();
        JsonNode? existing = null;
        if (existingName is not null)
        {
            if (matching.Length != 1 || matching[0]?["name"]?.GetValue<string>() != existingName)
                throw new CliException("--existing-connector-name must identify the only connector with this exact display name in the selected environment.");
            existing = matching[0];
        }
        else if (matching.Length != 0)
        {
            throw new CliException("A connector with this display name already exists. Supply its exact Power Platform resource name to update it.");
        }
        var appUrl = $"https://graph.microsoft.com/v1.0/applications/{application["id"]!.GetValue<string>()}";
        var credentialName = CredentialName(environmentId, title!);
        var priorCredentials = PriorCredentialKeys(application, credentialName);
        var password = (await RestAsync(context, graphToken, HttpMethod.Post, appUrl + "/addPassword",
            new JsonObject
            {
                ["passwordCredential"] = new JsonObject
                {
                    ["displayName"] = credentialName,
                    ["endDateTime"] = DateTimeOffset.UtcNow.AddMonths(6).ToString("O")
                }
            }, ct))!;
        var secret = password["secretText"]!.GetValue<string>();
        var connectorPayload = BuildConnectorPayload(
            definition, properties, environmentId, secret, existing is null, title, onBehalfOf);
        var connectorUrl = existingName is null
            ? $"{apiRoot}/apis?api-version=2016-11-01&$filter={filter}"
            : $"{apiRoot}/apis/{Uri.EscapeDataString(existingName)}?api-version=2016-11-01&$filter={filter}";
        JsonObject saved;
        try
        {
            saved = (await RestAsync(context, powerAppsToken,
                existing is null ? HttpMethod.Post : HttpMethod.Patch,
                connectorUrl, connectorPayload, ct))!;
        }
        catch (CliException exception)
        {
            await RestAsync(context, graphToken, HttpMethod.Post, appUrl + "/removePassword",
                new JsonObject { ["keyId"] = password["keyId"]!.DeepClone() }, ct);
            throw new CliException(
                $"Power Platform connector publication failed; the new OAuth credential was revoked. {exception.Message}");
        }
        var connectorName = saved["name"]?.GetValue<string>() ?? existingName
            ?? throw new CliException("Power Platform did not return the created connector's resource name.");
        if (recordCreation is not null)
            await recordCreation(connectorName);
        var savedResponse = (await RestAsync(context, powerAppsToken, HttpMethod.Get,
            $"{apiRoot}/apis/{Uri.EscapeDataString(connectorName)}?api-version=2016-11-01&$filter={filter}", null, ct))!;
        var savedProperties = savedResponse["properties"]
            ?? throw new CliException("The saved connector has no properties.");
        var callback = VerifyPublishedConnector(savedProperties, onBehalfOf);
        await EntraCommands.RegisterWebRedirectAsync(context,
            CommandArguments.Parse(["--client-id", clientId, "--redirect-uri", callback.AbsoluteUri]), ct);
        foreach (var key in priorCredentials)
            await RestAsync(context, graphToken, HttpMethod.Post, appUrl + "/removePassword",
                new JsonObject { ["keyId"] = key }, ct);
        context.Out.WriteLine($"{(existing is null ? "Created" : "Updated")} verified enhanced connector: {savedProperties["displayName"]!.GetValue<string>()} (resource {connectorName}).");
        context.Out.WriteLine($"OAuth callback registered. Credential expires {password["endDateTime"]}.");
        if (recordCreation is null)
            context.Out.WriteLine(onBehalfOf
                ? "On-behalf-of login is enabled: Copilot Studio creates each user's connection from their sign-in. Run share-connector for its users; users who can't view the connector get a connection card instead."
                : "Create a user connection in Power Platform, then select the connector under Copilot Studio > Add knowledge > Advanced.");
        return connectorName;
    }

    internal static Uri VerifyPublishedConnector(JsonNode savedProperties, bool onBehalfOf)
    {
        var capabilities = savedProperties["capabilities"]?.AsArray()
            .Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (capabilities is null || !capabilities.Contains("tabular") || !capabilities.Contains("federatedKnowledgeSource"))
            throw new CliException("The saved connector is not registered as a federated knowledge source.");
        if (savedProperties["interfaces"]?["CDPTabular1"]?["revisions"]?["1"] is null)
            throw new CliException("The saved connector is missing the enhanced tabular interface.");
        var savedOAuth = savedProperties["connectionParameters"]?["token"]?["oAuthSettings"]
            ?? throw new CliException("The saved connector has no OAuth settings.");
        if (OnBehalfOfLoginEnabled(savedOAuth) != onBehalfOf)
            throw new CliException($"The saved connector did not persist on-behalf-of login={onBehalfOf.ToString().ToLowerInvariant()}.");
        var redirect = savedOAuth["redirectUrl"]?.GetValue<string>();
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var callback) || callback.Scheme != "https" ||
            !callback.Host.EndsWith(".consent.azure-apim.net", StringComparison.OrdinalIgnoreCase) ||
            callback.AbsolutePath == "/redirect")
            throw new CliException("The connector was published, but its unique OAuth callback could not be verified.");
        return callback;
    }

    // Several connectors can share one OAuth client; each rotates only its own secret.
    internal static string CredentialName(string environmentId, string connectorDisplayName) =>
        $"Power Platform connector {connectorDisplayName} ({environmentId})";

    internal static string[] PriorCredentialKeys(JsonNode application, string credentialName) =>
        application["passwordCredentials"]?.AsArray()
            .Where(item => item?["displayName"]?.GetValue<string>() == credentialName)
            .Select(item => item!["keyId"]!.GetValue<string>())
            .ToArray() ?? [];

    internal static JsonObject BuildConnectorPayload(
        JsonObject definition, JsonObject connectorTemplate, string environmentId,
        string clientSecret, bool isCreate, string? displayName = null, bool onBehalfOfLogin = false)
    {
        var properties = connectorTemplate["properties"]!.DeepClone().AsObject();
        var oauth = properties["connectionParameters"]!["token"]!["oAuthSettings"]!;
        oauth["clientSecret"] = clientSecret;
        oauth["properties"]!["IsOnbehalfofLoginSupported"] = onBehalfOfLogin;
        var custom = oauth["customParameters"]!.AsObject();
        var key = custom.Select(p => p.Key).FirstOrDefault(k =>
            k.Equals("enableOnbehalfOfLogin", StringComparison.OrdinalIgnoreCase)) ?? "enableOnbehalfOfLogin";
        custom[key] = new JsonObject { ["value"] = onBehalfOfLogin ? "true" : "false" };
        properties["openApiDefinition"] = definition.DeepClone();
        properties["backendService"] = new JsonObject
        {
            ["serviceUrl"] = $"{definition["schemes"]![0]!.GetValue<string>()}://{definition["host"]!.GetValue<string>()}{definition["basePath"]!.GetValue<string>()}"
        };
        properties["environment"] = new JsonObject { ["name"] = environmentId };
        properties["description"] = definition["info"]!["description"]!.GetValue<string>();
        properties["scriptDefinitionUrl"] = "";
        if (isCreate) properties["displayName"] = displayName ?? definition["info"]!["title"]!.GetValue<string>();
        else
        {
            // Power Platform rejects these on PATCH (ApiDefinitionCapabilitiesInvalid) and keeps the values set at creation.
            properties.Remove("capabilities");
            properties.Remove("interfaces");
        }
        return new JsonObject { ["properties"] = properties };
    }

    internal static bool OnBehalfOfLoginEnabled(JsonNode oAuthSettings) =>
        oAuthSettings["customParameters"]?.AsObject()
            .FirstOrDefault(p => p.Key.Equals("enableOnbehalfOfLogin", StringComparison.OrdinalIgnoreCase))
            .Value?["value"]?.GetValue<string>() is { } value &&
        value.Equals("true", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> TestAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("gateway-url", "api-client-id", "index", "help");
        var gateway = args.AbsoluteHttpUri("gateway-url");
        if (gateway.Scheme != "https" || !gateway.Host.EndsWith(".azure-api.net", StringComparison.OrdinalIgnoreCase) ||
            gateway.Query.Length > 0 || gateway.UserInfo.Length > 0 || gateway.Fragment.Length > 0)
            throw new CliException("--gateway-url must be an APIM HTTPS API base URL.");
        var audience = GuidOption(args, "api-client-id");
        var index = Identifier(args.Require("index"));
        var root = gateway.AbsoluteUri.TrimEnd('/');
        var auth = await context.Processes.CaptureAsync("az",
            ["account", "get-access-token", "--scope", $"api://{audience}/access_as_user",
                "--query", "accessToken", "--output", "tsv"], ct);
        var token = auth.StandardOutput.Trim();
        if (token.Length == 0) throw new CliException("No delegated test token was returned.");
        async Task<JsonObject?> Check(string path, HttpStatusCode expected, bool authenticated = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, root + path);
            if (authenticated) request.Headers.Authorization = new("Bearer", token);
            using var response = await context.HttpClient.SendAsync(request, ct);
            if (response.StatusCode != expected)
                throw new CliException($"Gateway verification {path} returned {(int)response.StatusCode}; expected {(int)expected}.");
            if (expected != HttpStatusCode.OK) return null;
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
        }
        await Check("/datasets", HttpStatusCode.Unauthorized, authenticated: false);
        var metadata = (await Check("/$metadata.json/datasets", HttpStatusCode.OK))!;
        if (metadata["tabular"] is null) throw new CliException("Dataset metadata is missing.");
        var datasets = (await Check("/datasets", HttpStatusCode.OK))!;
        if (datasets["value"]?[0]?["Name"]?.GetValue<string>() != "default")
            throw new CliException("Dataset discovery returned the wrong dataset.");
        var tables = (await Check("/datasets/default/tables", HttpStatusCode.OK))!;
        var name = SearchKnowledgeContract.TableName(index);
        if (tables["value"]?[0]?["Name"]?.GetValue<string>() != name)
            throw new CliException("Table discovery returned the wrong table.");
        var table = (await Check($"/$metadata.json/datasets/default/tables/{name}", HttpStatusCode.OK))!;
        if (table["x-ms-permission"]?.GetValue<string>() != "read-only" || table["schema"]?["items"]?["properties"] is not JsonObject)
            throw new CliException("Read-only table metadata verification failed.");
        var items = (await Check($"/datasets/default/tables/{name}/items?$top=2&$select=id,content", HttpStatusCode.OK))!;
        if (items["value"] is not JsonArray rows || rows.Count == 0 ||
            rows.Any(row => row?.AsObject().Any(p => p.Key is not ("id" or "content")) != false))
            throw new CliException("Query result shape or projection verification failed.");
        var search = (await Check($"/datasets/default/tables/{name}/items?$top=3&$search=zorg", HttpStatusCode.OK))!;
        if (search["value"] is not JsonArray hits || hits.Count == 0)
            throw new CliException("Semantic search returned no documents for the Dutch smoke query.");
        var text = (await Check($"/datasets/default/tables/{name}/items?$top=3&$select=id&$filter=" +
            Uri.EscapeDataString("contains(content,'zorg')"), HttpStatusCode.OK))!;
        if (text["value"] is not JsonArray textHits || textHits.Count == 0)
            throw new CliException("The contains() text filter returned no documents for the Dutch smoke query.");
        await Check($"/datasets/default/tables/{name}/items?$select=__unknown_column__", HttpStatusCode.BadRequest);
        await Check($"/datasets/default/tables/{name}/items?$top=-1", HttpStatusCode.BadRequest);
        await Check("/datasets/other/tables", HttpStatusCode.NotFound);
        var found = (await Check("/search?query=zorg&top=3", HttpStatusCode.OK))!;
        if (found["value"] is not JsonArray results || results.Count is 0 or > 3 ||
            results.Any(r => string.IsNullOrWhiteSpace(r?["content"]?.GetValue<string>())))
            throw new CliException("The search action returned no passages or more than requested.");
        var urls = results.Select(r => r?["url"]?.GetValue<string>()).OfType<string>().ToArray();
        if (urls.Any(u => !u.StartsWith("https://", StringComparison.Ordinal)) || urls.Distinct().Count() != urls.Length)
            throw new CliException("Search action citations must be distinct HTTPS URLs.");
        await Check("/search?top=3", HttpStatusCode.BadRequest);
        await Check($"/search?query=zorg&top={SearchKnowledgeContract.MaxSearchResults + 1}", HttpStatusCode.BadRequest);
        context.Out.WriteLine("Verified OAuth rejection, all five enhanced endpoints, projected rows, Dutch semantic and contains() search, query bounds and dataset isolation.");
        context.Out.WriteLine($"Verified the search action: {results.Count} distinct results, {urls.Length} with an HTTPS citation URL.");
        context.Out.WriteLine("Document contents and bearer tokens were not displayed. Power Platform user connection still needs interactive sign-in.");
        return 0;
    }

    internal static async Task<string> TokenAsync(CliContext context, string resource, CancellationToken ct)
    {
        var result = await context.Processes.CaptureAsync("az",
            ["account", "get-access-token", "--resource", resource, "--query", "accessToken", "--output", "tsv"], ct);
        return string.IsNullOrWhiteSpace(result.StandardOutput)
            ? throw new CliException("Azure CLI returned no access token.")
            : result.StandardOutput.Trim();
    }

    internal static async Task PutPolicyAsync(CliContext context, string token, string url, string xml, CancellationToken ct)
    {
        await RestAsync(context, token, HttpMethod.Put, url + "/policies/policy" + Version,
            new JsonObject { ["properties"] = new JsonObject { ["format"] = "rawxml", ["value"] = xml } }, ct);
        var saved = (await RestAsync(context, token, HttpMethod.Get, url + "/policies/policy" + Version, null, ct))!;
        if (string.IsNullOrWhiteSpace(saved["properties"]?["value"]?.GetValue<string>()))
            throw new CliException("APIM did not persist the policy.");
    }

    internal static async Task<JsonObject?> RestAsync(CliContext context, string token, HttpMethod method, string url,
        JsonObject? body, CancellationToken ct, bool allowMissing = false, bool createOnly = false)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (new Uri(url).Host == "api.powerapps.com")
            request.Headers.Add("x-ms-origin", "paconn-cli");
        if (createOnly) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await context.HttpClient.SendAsync(request, ct);
        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            // These control-plane calls never submit credential values; Dataverse errors stay private.
            var detail = new Uri(url).Host is "management.azure.com" or "graph.microsoft.com"
                ? error[..Math.Min(error.Length, 4000)]
                : new Uri(url).Host == "api.powerapps.com"
                    ? FormatPlatformError(error, body)
                    : response.ReasonPhrase;
            throw new CliException($"{method} {new Uri(url).GetLeftPart(UriPartial.Path)} failed: HTTP {(int)response.StatusCode}. {detail}");
        }
        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
    }

    private static string FormatPlatformError(string response, JsonObject? request)
    {
        try
        {
            var error = JsonNode.Parse(response)?["error"];
            var code = error?["code"]?.ToString();
            var message = error?["message"]?.ToString() ?? error?.ToString() ?? "Request rejected.";
            foreach (var secret in SensitiveValues(request))
                message = message.Replace(secret, "<redacted>", StringComparison.Ordinal);
            return $"{code}: {message}"[..Math.Min($"{code}: {message}".Length, 2000)];
        }
        catch (JsonException)
        {
            return "The Power Platform API rejected the request.";
        }
    }

    private static IEnumerable<string> SensitiveValues(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (name, value) in obj)
            {
                if (value is JsonValue scalar && (name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("token", StringComparison.OrdinalIgnoreCase)))
                {
                    if (scalar.TryGetValue<string>(out var text) &&
                        !string.IsNullOrEmpty(text))
                        yield return text;
                }
                else
                {
                    foreach (var nested in SensitiveValues(value)) yield return nested;
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var value in array)
                foreach (var nested in SensitiveValues(value)) yield return nested;
        }
    }

    private static string GuidOption(CommandArguments args, string name) =>
        Guid.TryParse(args.Require(name), out var value) ? value.ToString() : throw new CliException($"--{name} must be a GUID.");

    internal static List<(string Audience, string ClientId)> Callers(string audience, string oauth, string? alsoAccept)
    {
        var callers = new List<(string, string)> { (audience, oauth) };
        foreach (var pair in (alsoAccept ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = pair.Split(':');
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var api) || !Guid.TryParse(parts[1], out var client))
                throw new CliException("--also-accept takes <api-client-id>:<oauth-client-id> pairs separated by commas.");
            callers.Add((api.ToString(), client.ToString()));
        }
        return callers;
    }

    internal static string[] DroppedCallers(string currentPolicy, IReadOnlyList<(string Audience, string ClientId)> callers)
    {
        var (audiences, clients) = SearchKnowledgeContract.AcceptedCallers(currentPolicy);
        return audiences.Where(a => !callers.Any(c => string.Equals(c.Audience, a, StringComparison.OrdinalIgnoreCase)))
            .Select(a => $"audience {a}")
            .Concat(clients.Where(id => !callers.Any(c => string.Equals(c.ClientId, id, StringComparison.OrdinalIgnoreCase)))
                .Select(id => $"client {id}"))
            .ToArray();
    }

    private static string Identifier(string value) =>
        Regex.IsMatch(value, "^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)
            ? value : throw new CliException("Resource names must be nonempty identifiers of at most 128 characters.");
}
