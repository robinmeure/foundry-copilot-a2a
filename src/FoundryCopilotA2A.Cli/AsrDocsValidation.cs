using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static FoundryCopilotA2A.Cli.SearchKnowledgeCommands;

namespace FoundryCopilotA2A.Cli;

internal static partial class AsrDocsCommands
{
    private const string GraphRoot = "https://graph.microsoft.com/v1.0";
    private const string TesterGroup = "ASR Docs ACL Testers";

    public static async Task<int> ConfigureValidationAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("subscription-id", "tenant-id", "resource-group", "service-name", "api-client-id",
            "connector-client-id", "spa-client-id", "admin-upn", "rmeure-upn", "admin-baseline", "rmeure-baseline",
            "disable", "apply", "help");
        string Id(string key) => GuidOption(args.Require(key), key);
        string Name(string key) => Identifier(args.Require(key), key);
        var tenant = Id("tenant-id");
        var api = Id("api-client-id");
        var connector = Id("connector-client-id");
        var subscription = Id("subscription-id");
        var url = $"https://management.azure.com/subscriptions/{subscription}/resourceGroups/{Name("resource-group")}/providers/Microsoft.ApiManagement/service/{Name("service-name")}/apis/asrdocs-knowledge";
        const string version = "?api-version=2024-05-01";
        var account = JsonNode.Parse((await context.Processes.CaptureAsync("az", ["account", "show", "-o", "json"], ct)).StandardOutput)!;
        if ((string?)account["tenantId"] != tenant || (string?)account["id"] != subscription)
            throw new CliException("Select the target tenant and subscription in Azure CLI first.");
        var arm = await TokenAsync(context, "https://management.azure.com", ct);
        var properties = (await RestAsync(context, arm, HttpMethod.Get, url + version, null, ct))!["properties"]!;
        if ((string?)properties["description"] != "Managed by FoundryCopilotA2A.Cli configure-asrdocs-knowledge." ||
            (string?)properties["path"] != "asrdocs-knowledge")
            throw new CliException("Expected the existing CLI-managed ASR Docs API.");
        async Task<XElement> Policy() => XElement.Parse((await RestAsync(context, arm, HttpMethod.Get,
            url + "/policies/policy" + version, null, ct))!["properties"]!["value"]!.GetValue<string>());
        var current = await Policy();
        var callers = SearchKnowledgeContract.AcceptedCallers(current.ToString());
        if (!callers.Audiences.SequenceEqual([api]) || callers.ClientIds.FirstOrDefault() != connector ||
            (string?)current.Descendants("validate-azure-ad-token").Single().Attribute("tenant-id") != tenant)
            throw new CliException("Tenant, API or connector does not match the deployed ASR Docs policy.");
        SearchKnowledgeContract.ValidationClient? client = null;
        var apply = args.Flag("apply");
        if (!args.Flag("disable"))
        {
            var spa = Id("spa-client-id");
            if (spa == connector || spa == api) throw new CliException("A distinct SPA registration is required.");
            string Digest(string key)
            {
                var value = args.Require(key);
                return Regex.IsMatch(value, @"\A[1-9][0-9]{0,3}:[a-f0-9]{64}\z") ? value
                    : throw new CliException($"Invalid --{key}. Use baseline-asrdocs output.");
            }
            var adminDigest = Digest("admin-baseline");
            var rmeureDigest = Digest("rmeure-baseline");
            if (adminDigest == rmeureDigest) throw new CliException("Expected distinct baselines.");
            var graph = await TokenAsync(context, "https://graph.microsoft.com", ct);
            async Task<string> Member(string alias)
            {
                var upn = args.Require(alias + "-upn");
                var user = (await RestAsync(context, graph, HttpMethod.Get,
                    $"{GraphRoot}/users/{Uri.EscapeDataString(upn)}?$select=id,userPrincipalName,userType,accountEnabled", null, ct))!;
                if (!upn.StartsWith(alias + "@", StringComparison.OrdinalIgnoreCase) ||
                    !upn.Equals((string?)user["userPrincipalName"], StringComparison.OrdinalIgnoreCase) ||
                    (string?)user["userType"] != "Member" || (bool?)user["accountEnabled"] != true)
                    throw new CliException($"Expected the enabled local {alias} member.");
                return GuidOption(user["id"]!.GetValue<string>(), alias);
            }
            var admin = await Member("admin");
            var rmeure = await Member("rmeure");
            context.Out.WriteLine($"Enable {SearchKnowledgeContract.ValidationOrigin} for the two named members of {TesterGroup}.");
            if (apply)
            {
                var group = await EnsureTestersAsync(context, graph, admin, rmeure, ct);
                await ConfigureValidationAppsAsync(context, graph, api, spa, ct);
                client = new(spa, group, admin, rmeure, adminDigest, rmeureDigest);
            }
        }
        else context.Out.WriteLine("Restore connector-only access. Keep Entra objects.");
        if (!apply)
        {
            context.Out.WriteLine("Preview only. Add --apply to persist.");
            return 0;
        }
        await PutPolicyAsync(context, arm, url, SearchKnowledgeContract.AclApiPolicy(tenant, api, connector, client), ct);
        var saved = await Policy();
        if (!SearchKnowledgeContract.AcceptedCallers(saved.ToString()).ClientIds.SequenceEqual(
                client is null ? [connector] : new[] { connector, client.Spa }) ||
            (client != null && !saved.ToString().Contains(client.Group)))
            throw new CliException("Saved validation policy did not match expected callers or group.");
        context.Out.WriteLine("Verified ASR Docs API policy callers.");
        return 0;
    }

    private static async Task<string> EnsureTestersAsync(CliContext context, string token, string admin, string rmeure, CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"displayName eq '{TesterGroup}'");
        var result = (await RestAsync(context, token, HttpMethod.Get, $"{GraphRoot}/groups?$filter={filter}", null, ct))!;
        var groups = result["value"]!.AsArray();
        if (groups.Count > 1 || result["@odata.nextLink"] != null) throw new CliException("Ambiguous tester group.");
        const string marker = "Managed by FoundryCopilotA2A.Cli configure-asrdocs-validation.";
        var group = groups.Count == 1 ? groups[0]! : (await RestAsync(context, token, HttpMethod.Post,
            $"{GraphRoot}/groups", new JsonObject
            {
                ["displayName"] = TesterGroup, ["description"] = marker, ["mailEnabled"] = false,
                ["securityEnabled"] = true, ["mailNickname"] = "asrdocs-acl-testers",
                ["members@odata.bind"] = new JsonArray($"{GraphRoot}/users/{admin}", $"{GraphRoot}/users/{rmeure}")
            }, ct))!;
        if ((string?)group["description"] != marker || (bool?)group["securityEnabled"] != true ||
            group["groupTypes"]?.AsArray().Count != 0 || (bool?)group["mailEnabled"] != false)
            throw new CliException("Refusing an unrelated or non-static tester group.");
        var id = GuidOption(group["id"]!.GetValue<string>(), "group");
        var members = (await RestAsync(context, token, HttpMethod.Get, $"{GraphRoot}/groups/{id}/members?$select=id", null, ct))!;
        if (members["@odata.nextLink"] != null || !members["value"]!.AsArray().Select(m => (string?)m!["id"])
            .ToHashSet().SetEquals([admin, rmeure]))
            throw new CliException("Tester membership is not exactly admin and rmeure. Verify propagation and retry.");
        context.Out.WriteLine("Verified static tester group and both members.");
        return id;
    }

    private static async Task ConfigureValidationAppsAsync(CliContext context, string token, string api, string spa, CancellationToken ct)
    {
        var apiUrl = $"{GraphRoot}/applications(appId='{api}')";
        var spaUrl = $"{GraphRoot}/applications(appId='{spa}')";
        for (var pass = 0; pass < 2; pass++)
        {
            var resource = (await RestAsync(context, token, HttpMethod.Get, apiUrl + "?$select=api,groupMembershipClaims", null, ct))!;
            var frontend = (await RestAsync(context, token, HttpMethod.Get, spaUrl + "?$select=spa,displayName", null, ct))!;
            if ((string?)frontend["displayName"] != "CopilotFE" ||
                (string?)resource["groupMembershipClaims"] is not (null or "SecurityGroup"))
                throw new CliException("Unexpected SPA name or existing group claim configuration.");
            var scope = resource["api"]!["oauth2PermissionScopes"]!.AsArray().SingleOrDefault(s =>
                (string?)s!["value"] == "access_as_user" && (bool?)s["isEnabled"] == true)?["id"]?.GetValue<string>()
                ?? throw new CliException("Missing active ASR access_as_user scope.");
            var clients = resource["api"]!["preAuthorizedApplications"]!.DeepClone().AsArray();
            var entry = clients.SingleOrDefault(c => (string?)c!["appId"] == spa);
            var granted = entry?["delegatedPermissionIds"]?.AsArray().Any(s => (string?)s == scope) == true;
            var redirects = frontend["spa"]!["redirectUris"]!.DeepClone().AsArray();
            const string origin = SearchKnowledgeContract.ValidationOrigin;
            var missing = new[] { origin, origin + "/auth-redirect.html" }
                .Where(uri => !redirects.Any(r => ((string?)r)?.TrimEnd('/') == uri)).ToArray();
            var updateApi = !granted || resource["groupMembershipClaims"] == null;
            if (!updateApi && missing.Length == 0) return;
            if (pass != 0) throw new CliException("Entra changes not visible yet. Verify application settings and retry.");
            if (missing.Length > 0)
            {
                foreach (var uri in missing) redirects.Add(uri);
                await RestAsync(context, token, HttpMethod.Patch, spaUrl,
                    new JsonObject { ["spa"] = new JsonObject { ["redirectUris"] = redirects } }, ct);
            }
            if (!updateApi) continue;
            if (entry == null)
                clients.Add(new JsonObject { ["appId"] = spa, ["delegatedPermissionIds"] = new JsonArray(scope) });
            else if (!granted) entry["delegatedPermissionIds"]!.AsArray().Add(scope);
            await RestAsync(context, token, HttpMethod.Patch, apiUrl, new JsonObject
            {
                ["groupMembershipClaims"] = "SecurityGroup",
                ["api"] = new JsonObject { ["preAuthorizedApplications"] = clients }
            }, ct);
        }
    }
}
