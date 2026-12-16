using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FoundryCopilotA2A.Cli;

internal static class SearchConnectorProvisioning
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Apis = "https://api.powerapps.com/providers/Microsoft.PowerApps/apis";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    private sealed record Configuration(Guid TenantId, Guid EnvironmentId, string ExportDirectory,
        string DisplayName, string ApiDisplayName, string OAuthDisplayName, Guid[] GroupIds);

    private sealed record State(string Fingerprint, Guid? ApiClientId = null, Guid? OAuthClientId = null,
        string? ConnectorName = null);

    public static async Task<int> RunAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("config", "apply", "help");
        var path = Path.GetFullPath(args.Require("config"));
        try
        {
            return await ProvisionAsync(context, path, args.Flag("apply"), ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Unable to read provisioning inputs or save progress: {error.Message}");
        }
    }

    private static async Task<int> ProvisionAsync(CliContext context, string path, bool apply, CancellationToken ct)
    {
        var config = JsonSerializer.Deserialize<Configuration>(await File.ReadAllTextAsync(path, ct), Json)
            ?? throw new CliException("Expected a JSON provisioning configuration.");
        if (config.TenantId == Guid.Empty || config.EnvironmentId == Guid.Empty ||
            string.IsNullOrWhiteSpace(config.ExportDirectory) || config.GroupIds is not { Length: > 0 } ||
            config.GroupIds.Contains(Guid.Empty) || config.GroupIds.Distinct().Count() != config.GroupIds.Length)
            throw new CliException("Supply tenantId, environmentId, exportDirectory and distinct, nonempty groupIds.");
        foreach (var name in new[] { config.DisplayName, config.ApiDisplayName, config.OAuthDisplayName })
            if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, @"\A[\p{L}\p{N}][\p{L}\p{N} ._-]{0,99}\z") || name != name.Trim())
                throw new CliException("Display names must start with a letter or digit and use up to 100 letters, digits, spaces, dots, underscores or hyphens.");
        if (config.ApiDisplayName.Equals(config.OAuthDisplayName, StringComparison.OrdinalIgnoreCase))
            throw new CliException("Use different display names for the API and OAuth applications.");

        var directory = Path.GetFullPath(config.ExportDirectory, Path.GetDirectoryName(path)!);
        var definition = await ReadExportAsync(directory, "apiDefinition.json", ct);
        var properties = await ReadExportAsync(directory, "apiProperties.json", ct);
        try
        {
            ValidateExport(definition, properties);
        }
        catch (InvalidOperationException)
        {
            throw new CliException("Invalid field type in the enhanced connector export.");
        }
        var statePath = path + ".state.json";
        using var deploymentLock = apply ? new FileStream(statePath + ".lock", FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose) : null;
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(config, Json) + definition.ToJsonString() + properties.ToJsonString())));
        var state = File.Exists(statePath)
            ? JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(statePath, ct), Json)
            : new State(fingerprint);
        if (state is null || state.Fingerprint != fingerprint || state.ApiClientId == Guid.Empty ||
            state.OAuthClientId == Guid.Empty ||
            state.OAuthClientId != null && state.ApiClientId == null ||
            state.ConnectorName != null && (state.OAuthClientId == null ||
                !Regex.IsMatch(state.ConnectorName, @"\Ashared_[A-Za-z0-9._-]{1,200}\z")))
            throw new CliException("Provisioning state does not match this configuration and export. Restore the original inputs or use a new configuration for a separate deployment.");

        var environment = config.EnvironmentId.ToString();
        var tenant = config.TenantId.ToString();
        context.Out.WriteLine($"{(apply ? "Apply" : "Offline preview")}: tenant {tenant}, environment {environment}");
        context.Out.WriteLine($"Existing APIM: https://{definition["host"]}{definition["basePath"]} (unchanged)");
        context.Out.WriteLine($"API: {config.ApiDisplayName} ({state.ApiClientId?.ToString() ?? "create"})");
        context.Out.WriteLine($"OAuth: {config.OAuthDisplayName} ({state.OAuthClientId?.ToString() ?? "create"}); verify tenant-wide access_as_user and enable OBO.");
        context.Out.WriteLine($"Connector: {config.DisplayName} ({state.ConnectorName ?? "create"}); verify OAuth callback.");
        context.Out.WriteLine($"CanView groups: {string.Join(", ", config.GroupIds)}");
        if (!apply)
        {
            context.Out.WriteLine("No network calls or changes. Review the destination and consent scope, then rerun with --apply.");
            return 0;
        }

        if (!string.Equals(await EntraCommands.ResolveTenantIdAsync(context, ct), tenant, StringComparison.OrdinalIgnoreCase))
            throw new CliException("Azure CLI is signed into a different tenant. Sign in to the configured tenant first.");
        var graph = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var power = await SearchKnowledgeCommands.TokenAsync(context, "https://service.powerapps.com/", ct);
        var query = "?api-version=2016-11-01&$filter=" + Uri.EscapeDataString($"environment eq '{environment}'");
        async Task<JsonObject> Get(string token, string url) =>
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct)
            ?? throw new CliException("Missing provisioning response.");

        foreach (var group in config.GroupIds)
            if ((await Get(graph, $"{Graph}/groups/{group}?$select=securityEnabled"))["securityEnabled"]?.GetValue<bool>() != true)
                throw new CliException($"Group {group} is not security-enabled.");
        if (await EntraCommands.ServicePrincipalIdAsync(context, graph, EntraCommands.AzureApiConnectionsClientId, ct) is null)
            throw new CliException("Azure API Connections is not provisioned in the configured tenant.");
        var list = await Get(power, Apis + query);
        var matches = list["value"]!.AsArray().Where(c => string.Equals(
            c?["properties"]?["displayName"]?.GetValue<string>(), config.DisplayName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (state.ConnectorName is null ? matches.Length != 0 :
            matches.Length != 1 || matches[0]?["name"]?.GetValue<string>() != state.ConnectorName)
            throw new CliException("Connector name collision or missing recorded connector. Refusing to adopt or replace a connector.");

        async Task CheckApp(string name, Guid? expected)
        {
            var filter = Uri.EscapeDataString($"displayName eq '{name}'");
            var apps = (await Get(graph, $"{Graph}/applications?$filter={filter}&$select=appId,signInAudience"))["value"]!.AsArray();
            if (expected is null ? apps.Count != 0 : apps.Count != 1 ||
                apps[0]?["appId"]?.GetValue<string>() != expected.ToString() ||
                apps[0]?["signInAudience"]?.GetValue<string>() != "AzureADMyOrg")
                throw new CliException($"Application '{name}' conflicts with the saved state. Refusing to adopt or replace it.");
        }
        await CheckApp(config.ApiDisplayName, state.ApiClientId);
        await CheckApp(config.OAuthDisplayName, state.OAuthClientId);

        async Task SaveAsync(State updated)
        {
            var temporary = statePath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(updated, Json), ct);
            File.Move(temporary, statePath, overwrite: true);
            state = updated;
        }

        if (state.ApiClientId is null)
        {
            await SaveAsync(state);
            var id = await EntraCommands.CreateKnowledgeApiAsync(context,
                CommandArguments.Parse(["--display-name", config.ApiDisplayName]), ct);
            await SaveAsync(state with { ApiClientId = Guid.Parse(id) });
        }
        var apiId = state.ApiClientId!.Value.ToString();
        if (state.OAuthClientId is null)
        {
            var id = await EntraCommands.CreateOAuthClientAsync(context,
                CommandArguments.Parse(["--api-client-id", apiId, "--display-name", config.OAuthDisplayName]), ct);
            await SaveAsync(state with { OAuthClientId = Guid.Parse(id) });
        }
        var clientId = state.OAuthClientId!.Value.ToString();
        await EntraCommands.ValidateKnowledgeClientAsync(context, apiId, clientId, ct);
        var clientSp = await EntraCommands.ServicePrincipalIdAsync(context, graph, clientId, ct);
        var apiSp = await EntraCommands.ServicePrincipalIdAsync(context, graph, apiId, ct);
        if (clientSp is null || apiSp is null || !EntraCommands.HasAdminGrant(
            await Get(graph, $"{Graph}/servicePrincipals/{clientSp}/oauth2PermissionGrants"), apiSp))
            await EntraCommands.GrantVerifiedAdminConsentAsync(context, clientId, apiId, ct);
        context.Out.WriteLine("Verified tenant-wide consent for the dedicated knowledge API scope.");
        var client = await Get(graph, $"{Graph}/applications(appId='{clientId}')");
        if (!EntraCommands.IsOnBehalfOfReady(client, clientId))
            await EntraCommands.EnableConnectorOboAsync(context, clientId, ct);

        var resumeConnector = state.ConnectorName is not null;
        if (!resumeConnector)
        {
            BindIdentity(definition, properties, tenant, apiId, clientId);
            await SearchKnowledgeCommands.PublishConnectorAsync(context, definition, properties,
                environment, config.DisplayName, null, true, ct, name => SaveAsync(state with { ConnectorName = name }));
        }
        var connectorUrl = $"{Apis}/{state.ConnectorName}";
        var saved = (await Get(power, connectorUrl + query))["properties"] as JsonObject
            ?? throw new CliException("The saved connector has no properties.");
        var callback = SearchKnowledgeCommands.VerifyPublishedConnector(saved, true);
        var oauth = saved["connectionParameters"]!["token"]!["oAuthSettings"]!;
        if (oauth["clientId"]?.GetValue<string>() != clientId ||
            oauth["customParameters"]?["tenantId"]?["value"]?.GetValue<string>() != tenant ||
            oauth["customParameters"]?["resourceUri"]?["value"]?.GetValue<string>() != $"api://{apiId}" ||
            !JsonNode.DeepEquals(oauth["scopes"], new JsonArray($"api://{apiId}/access_as_user")))
            throw new CliException("Published connector identity differs from the recorded applications. Sharing stopped.");
        if (resumeConnector)
        {
            var original = await ConnectorOboCommands.DownloadDefinitionAsync(context, saved, ct);
            if (!JsonNode.DeepEquals(original["schemes"], definition["schemes"]) ||
                !JsonNode.DeepEquals(original["host"], definition["host"]) ||
                !JsonNode.DeepEquals(original["basePath"], definition["basePath"]))
                throw new CliException("The recorded connector targets another endpoint. Sharing stopped.");
            await EntraCommands.RegisterWebRedirectAsync(context,
                CommandArguments.Parse(["--client-id", clientId, "--redirect-uri", callback.AbsoluteUri]), ct);
        }

        var permissions = (await Get(power, connectorUrl + "/permissions" + query))["value"]!.AsArray();
        foreach (var group in config.GroupIds)
        {
            if (permissions.Any(p => p?["properties"]?["principal"]?["id"]?.GetValue<string>() == group.ToString() &&
                p["properties"]?["roleName"]?.GetValue<string>() is "CanView" or "CanEdit" or "Owner"))
                continue;
            await ConnectorOboCommands.ShareAsync(context, CommandArguments.Parse([
                "--environment-id", environment, "--connector-name", state.ConnectorName!,
                "--principal-type", "Group", "--principal-id", group.ToString()]), ct);
        }
        context.Out.WriteLine($"Provisioned {state.ConnectorName}. Keep {statePath} for reruns.");
        context.Out.WriteLine($"APIM unchanged: verify audience api://{apiId} and OAuth caller {clientId} before binding the agent.");
        return 0;
    }

    private static async Task<JsonObject> ReadExportAsync(string directory, string name, CancellationToken ct) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, name), ct)) as JsonObject
        ?? throw new CliException($"Expected a JSON object in {name}.");

    internal static void ValidateExport(JsonObject definition, JsonObject properties)
    {
        var host = definition["host"]?.GetValue<string>();
        var path = definition["basePath"]?.GetValue<string>();
        if (definition["swagger"]?.GetValue<string>() != "2.0" ||
            !JsonNode.DeepEquals(definition["schemes"], new JsonArray("https")) ||
            Uri.CheckHostName(host) != UriHostNameType.Dns || path is null ||
            !Regex.IsMatch(path, @"\A/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*\z") ||
            string.IsNullOrWhiteSpace(definition["info"]?["description"]?.GetValue<string>()) ||
            definition["securityDefinitions"] is not JsonObject { Count: 1 } security ||
            security["oauth2"]?["type"]?.GetValue<string>() != "oauth2" ||
            SearchKnowledgeContract.Routes.Any(route =>
                definition["paths"]?[route.Path]?["get"]?["operationId"]?.GetValue<string>() != route.Id))
            throw new CliException("Expected the enhanced HTTPS Swagger 2.0 export from configure-search-knowledge.");
        var capabilities = properties["properties"]?["capabilities"]?.AsArray();
        var oauth = properties["properties"]?["connectionParameters"]?["token"]?["oAuthSettings"];
        if (oauth is null || oauth["identityProvider"]?.GetValue<string>() != "aad" ||
            capabilities?.Any(c => c?.GetValue<string>() == "tabular") != true ||
            !capabilities.Any(c => c?.GetValue<string>() == "federatedKnowledgeSource") ||
            oauth["clientSecret"] != null || properties["properties"]?["connectionParameters"] is not JsonObject { Count: 1 } ||
            properties["properties"]?["interfaces"]?["CDPTabular1"]?["revisions"]?["1"]?["baseUrl"]?.GetValue<string>() != path)
            throw new CliException("Expected matching secretless enhanced apiProperties.json with one Entra authentication type.");
    }

    internal static void BindIdentity(JsonObject definition, JsonObject properties, string tenant, string apiId, string clientId)
    {
        var path = definition["basePath"]!.GetValue<string>().TrimStart('/');
        var template = SearchKnowledgeContract.Properties(path, tenant, apiId, clientId);
        if (properties["properties"]?["iconBrandColor"] is JsonValue color)
            template["properties"]!["iconBrandColor"] = color.DeepClone();
        properties["properties"] = template["properties"]!.DeepClone();
        var scope = $"api://{apiId}/access_as_user";
        var oauth = definition["securityDefinitions"]!["oauth2"]!;
        oauth["authorizationUrl"] = $"https://login.microsoftonline.com/{tenant}/oauth2/authorize";
        oauth["tokenUrl"] = $"https://login.microsoftonline.com/{tenant}/oauth2/token";
        oauth["scopes"] = new JsonObject { [scope] = "Read knowledge through API Management" };
        definition["security"] = new JsonArray(new JsonObject { ["oauth2"] = new JsonArray(scope) });
    }
}
