using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FoundryCopilotA2A.Cli;

internal static partial class AclDocsCommands
{
    private const string SearchApiVersion = "2026-10-01";
    internal static string ResourcePrefix
    {
        get
        {
            var prefix = Environment.GetEnvironmentVariable("ACL_DOCS_PREFIX") ?? "acl";
            return Regex.IsMatch(prefix, @"\A[a-z]{3}\z") ? prefix
                : throw new CliException("ACL_DOCS_PREFIX must be three lowercase letters.");
        }
    }
    internal static string IndexName => ResourcePrefix + "docs";
    private static string IndexOwner => $"Managed by FoundryCopilotA2A.Cli provision-{IndexName}.";
    private static string ApiId => $"{IndexName}-knowledge";
    private static string ApiOwner => $"Managed by FoundryCopilotA2A.Cli configure-{ApiId}.";
    private static string DisplayName => $"{ResourcePrefix.ToUpperInvariant()} Docs";
    private static string AudienceName => $"{DisplayName} Users";
    private static string CredentialName => $"apim-{IndexName}-obo";
    private const string AudienceRule = "user.accountEnabled -eq true";
    private const int MaxBatchSize = 500;
    private const int MaxChunkCharacters = 8000;
    private const int ChunkOverlapCharacters = 500;
    private static readonly TimeSpan AnalyzeTimeout = TimeSpan.FromMinutes(8);
    private static readonly string[] SharedFiles =
    [
        "HCHW+Spelregelboekje+V11-9.25.pdf",
        "Spelreglement-veld-vanaf-1-augustus-2024-1.pdf"
    ];
    private const string RmeureFile = "AGNZTC29.pdf";
    private const string AdminFile = "SKO2026-08 Prijslijst Elroq per 1 oktober 2024 V7.pdf";

    public static async Task<int> BaselineAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("directory", "document-intelligence-endpoint", "apply", "help");
        var endpoint = Endpoint(args.Require("document-intelligence-endpoint"), "cognitiveservices.azure.com", "Document Intelligence");
        var files = ResolveFiles(Path.GetFullPath(args.Optional("directory", "search_docs")!));
        context.Out.WriteLine($"Extract {files.Length} PDFs at {endpoint.Host} without contacting Search. Add --apply to run.");
        if (!args.Flag("apply")) return 0;
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://cognitiveservices.azure.com", ct);
        var documents = new List<JsonObject>();
        foreach (var file in files)
        {
            var pages = await AnalyzePdfAsync(context, endpoint, token, file, ct);
            foreach (var page in pages)
                documents.AddRange(CreatePageDocuments(file.Name, page.PageNumber, page.Text, [], []));
        }
        context.Out.WriteLine($"Total chunks: {documents.Count}");
        context.Out.WriteLine($"admin: {Baseline(documents, true)}");
        context.Out.WriteLine($"rmeure: {Baseline(documents, false)}");
        return 0;
    }

    internal static string Baseline(IEnumerable<JsonObject> documents, bool admin)
    {
        var files = SharedFiles.Append(admin ? AdminFile : RmeureFile).ToHashSet(StringComparer.Ordinal);
        var rows = documents.Where(d => files.Contains(d["fileName"]!.GetValue<string>()))
            .OrderBy(d => d["id"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        if (!files.SetEquals(rows.Select(d => d["fileName"]!.GetValue<string>())) ||
            rows.Select(d => d["id"]!.GetValue<string>()).Distinct().Count() != rows.Length)
            throw new CliException("Incomplete or duplicate ACL baseline.");
        var metadata = string.Join("\n", rows.Select(d => $"{d["id"]}\t{d["fileName"]}\t{d["pageNumber"]}"));
        return $"{rows.Length}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(metadata)))}";
    }

    public static async Task<int> ProvisionIndexAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("search-endpoint", "document-intelligence-endpoint", "audience-group-id", "directory",
            "rmeure-upn", "admin-upn", "apply", "help");
        var searchEndpoint = Endpoint(args.Require("search-endpoint"), "search.windows.net", "Search");
        var documentIntelligenceEndpoint = Endpoint(
            args.Require("document-intelligence-endpoint"), "cognitiveservices.azure.com", "Document Intelligence");
        var sourceDirectory = Path.GetFullPath(args.Optional("directory", "search_docs")!);
        var rmeureUpn = args.Require("rmeure-upn");
        var adminUpn = args.Require("admin-upn");
        if (string.Equals(rmeureUpn, adminUpn, StringComparison.OrdinalIgnoreCase))
            throw new CliException("--rmeure-upn and --admin-upn must identify different users.");

        var files = ResolveFiles(sourceDirectory);
        context.Out.WriteLine($"Target: {searchEndpoint.AbsoluteUri.TrimEnd('/')}/indexes/{IndexName}");
        context.Out.WriteLine($"Document Intelligence: {documentIntelligenceEndpoint.Host}");
        context.Out.WriteLine($"Sources: 2 tenant-wide, 1 rmeure-only, 1 admin-only. PDFs: {files.Length}.");
        if (!args.Flag("apply"))
        {
            context.Out.WriteLine("Preview only. Add --apply --audience-group-id <group-object-id> to resolve the users, extract text, create the ACL index and upload the documents.");
            return 0;
        }

        var audienceGroupId = GuidOption(args.Require("audience-group-id"), "audience-group-id");
        await VerifyAudienceGroupIdAsync(context, audienceGroupId, ct);
        var rmeureId = await ResolveUserIdAsync(context, rmeureUpn, ct);
        var adminId = await ResolveUserIdAsync(context, adminUpn, ct);
        if (string.Equals(rmeureId, adminId, StringComparison.OrdinalIgnoreCase))
            throw new CliException("The selected UPNs resolve to the same Entra object ID.");

        var searchToken = await SearchKnowledgeCommands.TokenAsync(context, "https://search.azure.com", ct);
        var indexUrl = $"{searchEndpoint.AbsoluteUri.TrimEnd('/')}/indexes/{IndexName}?api-version={SearchApiVersion}";
        var existing = await SendSearchAsync(context, searchToken, HttpMethod.Get, indexUrl, null, ct, allowNotFound: true);
        if (existing is null)
        {
            var created = await SendSearchAsync(context, searchToken, HttpMethod.Put, indexUrl, IndexSchema(), ct, createOnly: true);
            if (created is null)
                throw new CliException("Azure AI Search did not confirm index creation.");
        }
        else
        {
            VerifyOwnedIndex(existing);
        }

        var documentIntelligenceToken = await SearchKnowledgeCommands.TokenAsync(
            context, "https://cognitiveservices.azure.com", ct);
        var documents = new List<JsonObject>();
        foreach (var file in files)
        {
            var permissions = ResolvePermissions(file.Name, rmeureId, adminId, audienceGroupId);
            var pages = await AnalyzePdfAsync(
                context, documentIntelligenceEndpoint, documentIntelligenceToken, file, ct);
            foreach (var page in pages)
                documents.AddRange(CreatePageDocuments(file.Name, page.PageNumber, page.Text,
                    permissions.UserIds, permissions.GroupIds));
            context.Out.WriteLine($"Extracted {file.Name}: {pages.Length} non-empty pages.");
        }

        if (documents.Count == 0)
            throw new CliException("Document Intelligence extracted no searchable text from the PDF files.");

        var indexed = 0;
        var failed = 0;
        foreach (var batch in documents.Chunk(MaxBatchSize))
        {
            var payload = new JsonObject
            {
                ["value"] = new JsonArray(batch.Select(document =>
                {
                    var item = document.DeepClone().AsObject();
                    item["@search.action"] = "mergeOrUpload";
                    return (JsonNode)item;
                }).ToArray())
            };
            var response = await SendSearchAsync(context, searchToken, HttpMethod.Post,
                $"{searchEndpoint.AbsoluteUri.TrimEnd('/')}/indexes/{IndexName}/docs/search.index?api-version={SearchApiVersion}",
                payload, ct);
            foreach (var result in response!["value"]!.AsArray())
            {
                if (result?["status"]?.GetValue<bool>() == true) indexed++;
                else failed++;
            }
        }

        if (failed > 0)
            throw new CliException($"Search accepted {indexed} document pages but rejected {failed}. The owned index remains for inspection; rerun --apply to retry the deterministic document IDs.");

        var adminFiles = await QuerySourceFilesAsync(context, searchEndpoint, searchToken, searchToken, ct);
        var expectedAdminFiles = SharedFiles.Append(AdminFile).ToHashSet(StringComparer.Ordinal);
        if (!adminFiles.SetEquals(expectedAdminFiles) || adminFiles.Contains(RmeureFile))
            throw new CliException("The admin-token ACL verification did not match the expected shared and admin-only source set.");

        context.Out.WriteLine($"Created or resumed the owned '{IndexName}' index and verified {indexed} page chunks.");
        context.Out.WriteLine("Verified admin access includes both tenant-wide documents and the admin-only PDF, without rmeure-only content.");
        context.Out.WriteLine("Verify dynamic group membership has finished before publishing the connector.");
        context.Out.WriteLine("The rmeure delegated-user query must be verified through the OBO connector after it is published.");
        return 0;
    }

    private static async Task VerifyAudienceGroupIdAsync(CliContext context, string groupId, CancellationToken ct)
    {
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var group = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/groups/{Uri.EscapeDataString(groupId)}?$select=id,displayName,groupTypes,securityEnabled,mailEnabled,membershipRule,membershipRuleProcessingState",
            null, ct))!;
        VerifyAudienceGroup(group);
    }

    public static async Task<int> EnsureAudienceGroupAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("apply", "help");
        var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var filter = Uri.EscapeDataString($"displayName eq '{AudienceName}'");
        var url = $"https://graph.microsoft.com/v1.0/groups?$filter={filter}&$select=id,displayName,groupTypes,securityEnabled,mailEnabled,membershipRule,membershipRuleProcessingState";
        var existing = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get, url, null, ct))!["value"]!.AsArray();
        if (existing.Count > 1)
            throw new CliException($"More than one Entra group is named '{AudienceName}'. Refusing to choose one.");
        if (existing.Count == 1)
        {
            VerifyAudienceGroup(existing[0]!);
            context.Out.WriteLine($"Verified the existing dynamic '{AudienceName}' tenant-user group.");
            context.Out.WriteLine($"Group object ID: {existing[0]!["id"]!.GetValue<string>()}");
            return 0;
        }

        context.Out.WriteLine($"Audience: all enabled tenant user accounts via dynamic group '{AudienceName}' ({AudienceRule}).");
        if (!args.Flag("apply"))
        {
            context.Out.WriteLine("Preview only. Add --apply to create and verify the Entra group.");
            return 0;
        }

        var body = new JsonObject
        {
            ["displayName"] = AudienceName,
            ["description"] = "All enabled member and guest user accounts for the ACL Docs knowledge agent and connector.",
            ["mailEnabled"] = false,
            ["mailNickname"] = $"{IndexName}-users",
            ["securityEnabled"] = true,
            ["groupTypes"] = new JsonArray("DynamicMembership"),
            ["membershipRule"] = AudienceRule,
            ["membershipRuleProcessingState"] = "On"
        };
        var created = (await SearchKnowledgeCommands.RestAsync(
            context, token, HttpMethod.Post, "https://graph.microsoft.com/v1.0/groups", body, ct))!;
        var groupId = created["id"]?.GetValue<string>()
            ?? throw new CliException("Microsoft Graph created the group without returning its object ID.");
        var saved = (await SearchKnowledgeCommands.RestAsync(
            context, token, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/groups/{Uri.EscapeDataString(groupId)}?$select=id,displayName,groupTypes,securityEnabled,mailEnabled,membershipRule,membershipRuleProcessingState",
            null, ct))!;
        VerifyAudienceGroup(saved);
        context.Out.WriteLine($"Created and verified dynamic group '{AudienceName}'.");
        context.Out.WriteLine($"Group object ID: {groupId}");
        context.Out.WriteLine("Dynamic membership may take time to populate; verify membership before sharing the connector.");
        return 0;
    }

    public static async Task<int> ConfigureOboIdentityAsync(CliContext context, CommandArguments args, CancellationToken ct)
        {
            args.EnsureOnly("api-client-id", "managed-identity-principal-id", "apply", "help");
            var apiClientId = GuidOption(args.Require("api-client-id"), "api-client-id");
            var principalId = GuidOption(args.Require("managed-identity-principal-id"), "managed-identity-principal-id");
            var token = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
            var api = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                $"https://graph.microsoft.com/v1.0/applications(appId='{apiClientId}')?$select=appId,signInAudience,requiredResourceAccess",
                null, ct))!;
            if (api["signInAudience"]?.GetValue<string>() != "AzureADMyOrg")
                throw new CliException("The OBO confidential client must be a single-tenant application.");

            var searchPrincipals = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                "https://graph.microsoft.com/v1.0/servicePrincipals?$filter=servicePrincipalNames/any(c:c%20eq%20%27https%3A%2F%2Fsearch.azure.com%27)&$select=id,appId,displayName,oauth2PermissionScopes",
                null, ct))!["value"]!.AsArray();
            if (searchPrincipals.Count != 1)
                throw new CliException("Could not uniquely resolve the Azure AI Search service principal in Microsoft Entra ID.");
            var search = searchPrincipals[0]!;
            var searchClientId = search["appId"]!.GetValue<string>();
            var searchPrincipalId = search["id"]!.GetValue<string>();
            var permission = search["oauth2PermissionScopes"]!.AsArray()
                .SingleOrDefault(scope => scope?["value"]?.GetValue<string>() == "user_impersonation" &&
                                          scope?["isEnabled"]?.GetValue<bool>() == true)
                ?? throw new CliException("Azure AI Search does not expose an enabled delegated user_impersonation scope.");
            var permissionId = permission["id"]!.GetValue<string>();
            var access = api["requiredResourceAccess"]?.DeepClone().AsArray() ?? new JsonArray();
            var resource = access.SingleOrDefault(item =>
                string.Equals(item?["resourceAppId"]?.GetValue<string>(), searchClientId, StringComparison.OrdinalIgnoreCase));
            var hasPermission = resource?["resourceAccess"]?.AsArray().Any(item =>
                string.Equals(item?["id"]?.GetValue<string>(), permissionId, StringComparison.OrdinalIgnoreCase) &&
                item?["type"]?.GetValue<string>() == "Scope") == true;
            context.Out.WriteLine($"OBO client: {apiClientId}; Search delegated scope: user_impersonation.");
            context.Out.WriteLine($"Trusted APIM managed-identity principal: {principalId}.");
            if (!args.Flag("apply"))
            {
                context.Out.WriteLine("Preview only. Add --apply to add the Search permission, grant verified admin consent and trust the APIM managed identity.");
                return 0;
            }

        if (!hasPermission)
        {
            if (resource is null)
            {
                resource = new JsonObject
                {
                    ["resourceAppId"] = searchClientId,
                    ["resourceAccess"] = new JsonArray()
                };
                access.Add(resource);
            }
            resource["resourceAccess"]!.AsArray().Add(new JsonObject
            {
                ["id"] = permissionId,
                ["type"] = "Scope"
            });
            await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Patch,
                $"https://graph.microsoft.com/v1.0/applications(appId='{apiClientId}')",
                new JsonObject { ["requiredResourceAccess"] = access }, ct);
        }

        await context.Processes.CaptureAsync("az",
            ["ad", "app", "permission", "admin-consent", "--id", apiClientId, "--only-show-errors"], ct);
        await VerifySearchConsentAsync(context, token, apiClientId, searchPrincipalId, ct);
        await EntraCommands.AddFederatedCredentialAsync(context,
            CommandArguments.Parse(["--client-id", apiClientId, "--principal-id", principalId, "--name", CredentialName]), ct);
        context.Out.WriteLine("Verified tenant-wide Search delegated consent and APIM managed-identity federation. No client secret was created.");
        return 0;
    }

    public static async Task<int> ConfigureApiAsync(CliContext context, CommandArguments args, CancellationToken ct)
    {
        args.EnsureOnly("subscription-id", "resource-group", "service-name", "search-resource-group",
            "search-service", "tenant-id", "api-client-id", "connector-client-id",
            "output-directory", "apply", "help");
        var subscriptionId = GuidOption(args.Require("subscription-id"), "subscription-id");
        var tenantId = GuidOption(args.Require("tenant-id"), "tenant-id");
        var apiClientId = GuidOption(args.Require("api-client-id"), "api-client-id");
        var connectorClientId = GuidOption(args.Require("connector-client-id"), "connector-client-id");
        if (string.Equals(apiClientId, connectorClientId, StringComparison.OrdinalIgnoreCase))
            throw new CliException("The knowledge API and connector OAuth client must be separate applications.");
        var resourceGroup = Identifier(args.Require("resource-group"), "resource-group");
        var serviceName = Identifier(args.Require("service-name"), "service-name");
        var searchResourceGroup = Identifier(args.Require("search-resource-group"), "search-resource-group");
        var searchService = Identifier(args.Require("search-service"), "search-service");
        var outputDirectory = Path.GetFullPath(args.Require("output-directory"));
        if (File.Exists(Path.Combine(outputDirectory, "apiDefinition.json")) ||
            File.Exists(Path.Combine(outputDirectory, "apiProperties.json")))
            throw new CliException("Connector export files already exist. Choose a new output directory.");

        var apiId = ApiId;
        var owner = ApiOwner;
        var endpoint = $"https://{searchService}.search.windows.net";
        var armToken = await SearchKnowledgeCommands.TokenAsync(context, "https://management.azure.com", ct);
        var searchToken = await SearchKnowledgeCommands.TokenAsync(context, "https://search.azure.com", ct);
        var serviceUrl = $"https://management.azure.com/subscriptions/{subscriptionId}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}/providers/Microsoft.ApiManagement/service/{Uri.EscapeDataString(serviceName)}";
        var searchResource = $"/subscriptions/{subscriptionId}/resourceGroups/{Uri.EscapeDataString(searchResourceGroup)}/providers/Microsoft.Search/searchServices/{Uri.EscapeDataString(searchService)}";
        var gateway = (await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Get,
            serviceUrl + "?api-version=2024-05-01", null, ct))!;
        var principal = gateway["identity"]?["principalId"]?.GetValue<string>()
            ?? throw new CliException("The selected APIM needs an existing system-assigned identity.");
        var gatewayUrl = gateway["properties"]!["gatewayUrl"]!.GetValue<string>();
        var index = (await SearchKnowledgeCommands.RestAsync(context, searchToken, HttpMethod.Get,
            $"{endpoint}/indexes/{IndexName}?api-version={SearchApiVersion}", null, ct))!;
        VerifyOwnedIndex(index);
        if (index["description"]?.GetValue<string>() != IndexOwner)
            throw new CliException($"Index '{IndexName}' is not owned by the ACL Docs ingestion workflow.");
        var columns = SearchKnowledgeContract.ReadColumns(index, "id,title,fileName,pageNumber,content");
        var profile = SearchKnowledgeContract.ReadSearchProfile(index, columns);
        var apiUrl = $"{serviceUrl}/apis/{apiId}";
        var existing = await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Get,
            apiUrl + "?api-version=2024-05-01", null, ct, allowMissing: true);
        if (existing is not null && existing["properties"]?["description"]?.GetValue<string>() != owner)
            throw new CliException($"APIM API '{apiId}' already exists and is not owned by this workflow.");
        if (existing is null)
        {
            var apis = (await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Get,
                serviceUrl + "/apis?api-version=2024-05-01", null, ct))!["value"]!.AsArray();
            if (apis.Any(item => item?["properties"]?["path"]?.GetValue<string>() == apiId))
                throw new CliException($"Another APIM API already uses path '{apiId}'.");
        }

        context.Out.WriteLine($"Target: {gatewayUrl}/{apiId}; Search index: {IndexName}; query ACL: delegated OBO.");
        context.Out.WriteLine("Only SearchDocuments and GetItems call Search; both replace caller-supplied ACL headers with the OBO user token.");
        if (!args.Flag("apply"))
        {
            context.Out.WriteLine("Preview only. Add --apply to grant the APIM identity Search read access, configure the owned API and export connector files.");
            return 0;
        }

        await VerifyConfiguredIdentitiesAsync(context, tenantId, apiClientId, connectorClientId, principal, ct);
        var roleAssignments = await context.Processes.CaptureAsync("az",
            ["role", "assignment", "list", "--assignee-object-id", principal, "--scope", searchResource,
                "--query", "[?roleDefinitionName=='Search Index Data Reader'].id | [0]", "--output", "tsv"], ct);
        if (string.IsNullOrWhiteSpace(roleAssignments.StandardOutput))
            await context.Processes.CaptureAsync("az",
                ["role", "assignment", "create", "--assignee-object-id", principal,
                    "--assignee-principal-type", "ServicePrincipal", "--role", "Search Index Data Reader",
                    "--scope", searchResource, "--output", "none"], ct);

        var properties = new JsonObject
        {
            ["displayName"] = $"{DisplayName} Knowledge",
            ["description"] = owner,
            ["path"] = apiId,
            ["protocols"] = new JsonArray("https"),
            ["serviceUrl"] = endpoint,
            ["subscriptionRequired"] = true
        };
        await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Put,
            apiUrl + "?api-version=2024-05-01",
            new JsonObject { ["properties"] = properties.DeepClone() }, ct, createOnly: existing is null);
        await SearchKnowledgeCommands.PutPolicyAsync(context, armToken, apiUrl,
            SearchKnowledgeContract.AclApiPolicy(tenantId, apiClientId, connectorClientId), ct);
        foreach (var route in SearchKnowledgeContract.Routes)
        {
            var policy = SearchKnowledgeContract.OperationPolicy(route.Id, endpoint, IndexName, columns, profile,
                enforceAcl: route.Id is "GetItems" or SearchKnowledgeContract.SearchOperation,
                tenantId: tenantId, oboClientId: apiClientId)
                .Replace("Kamervragen", DisplayName, StringComparison.Ordinal)
                .Replace("Text of the Dutch parliamentary question or answer. Search this column for topic words.",
                    "Extracted text from the source PDF.", StringComparison.Ordinal);
            await SearchKnowledgeCommands.PutOperationAsync(context, armToken, apiUrl, route,
                policy, ct);
        }
        properties["subscriptionRequired"] = false;
        await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Put,
            apiUrl + "?api-version=2024-05-01",
            new JsonObject { ["properties"] = properties }, ct);
        var saved = (await SearchKnowledgeCommands.RestAsync(context, armToken, HttpMethod.Get,
            apiUrl + "?api-version=2024-05-01", null, ct))!;
        if (saved["properties"]?["description"]?.GetValue<string>() != owner ||
            saved["properties"]?["subscriptionRequired"]?.GetValue<bool>() != false)
            throw new CliException("ACL Docs APIM API configuration verification failed.");

        Directory.CreateDirectory(outputDirectory);
        var definition = SearchKnowledgeContract.Definition(gatewayUrl, apiId, tenantId, apiClientId, columns);
        definition["info"]!["title"] = $"{DisplayName} Knowledge";
        definition["info"]!["description"] = "Read-only ACL document search with delegated native ACL enforcement.";
        definition["paths"]!["/search"]!["get"]!["description"] =
            "Search ACL documents. Results and citations are limited by the signed-in user's document permissions.";
        var connectorProperties = SearchKnowledgeContract.Properties(apiId, tenantId, apiClientId, connectorClientId);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "apiDefinition.json"), definition.ToJsonString(), ct);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "apiProperties.json"), connectorProperties.ToJsonString(), ct);
        context.Out.WriteLine($"Created and verified APIM API {gatewayUrl}/{apiId}.");
        context.Out.WriteLine($"Exported OBO connector definition to {outputDirectory}. Publish with --on-behalf-of-login.");
        return 0;
    }

    private static async Task VerifyConfiguredIdentitiesAsync(
        CliContext context,
        string tenantId,
        string apiClientId,
        string connectorClientId,
        string managedIdentityPrincipalId,
        CancellationToken ct)
    {
        var graphToken = await SearchKnowledgeCommands.TokenAsync(context, "https://graph.microsoft.com", ct);
        var searchPrincipals = (await SearchKnowledgeCommands.RestAsync(context, graphToken, HttpMethod.Get,
            "https://graph.microsoft.com/v1.0/servicePrincipals?$filter=servicePrincipalNames/any(c:c%20eq%20%27https%3A%2F%2Fsearch.azure.com%27)&$select=id,appId",
            null, ct))!["value"]!.AsArray();
        if (searchPrincipals.Count != 1)
            throw new CliException("Could not uniquely resolve the Azure AI Search service principal.");
        await VerifySearchConsentAsync(context, graphToken, apiClientId,
            searchPrincipals[0]!["id"]!.GetValue<string>(), ct);

        var apiPrincipal = (await SearchKnowledgeCommands.RestAsync(context, graphToken, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/servicePrincipals(appId='{apiClientId}')?$select=id",
            null, ct))!["id"]!.GetValue<string>();
        var connectorPrincipal = (await SearchKnowledgeCommands.RestAsync(context, graphToken, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/servicePrincipals(appId='{connectorClientId}')?$select=id",
            null, ct))!["id"]!.GetValue<string>();
        var connectorGrants = (await SearchKnowledgeCommands.RestAsync(context, graphToken, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/servicePrincipals/{Uri.EscapeDataString(connectorPrincipal)}/oauth2PermissionGrants",
            null, ct))!["value"]!.AsArray();
        if (!connectorGrants.Any(grant =>
                grant?["consentType"]?.GetValue<string>() == "AllPrincipals" &&
                string.Equals(grant?["resourceId"]?.GetValue<string>(), apiPrincipal, StringComparison.OrdinalIgnoreCase) &&
                grant?["scope"]?.GetValue<string>().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("access_as_user", StringComparer.Ordinal) == true))
            throw new CliException("The connector's tenant-wide delegated access_as_user consent grant is missing.");

        var connectorApp = (await SearchKnowledgeCommands.RestAsync(context, graphToken, HttpMethod.Get,
            $"https://graph.microsoft.com/v1.0/applications(appId='{connectorClientId}')?$select=appId,signInAudience,identifierUris,api,requiredResourceAccess",
            null, ct))!;
        if (!EntraCommands.IsOnBehalfOfReady(connectorApp, connectorClientId))
            throw new CliException("The connector OAuth app is not ready for Copilot Studio OBO. Run enable-connector-obo first.");

        var credentials = await context.Processes.CaptureAsync("az",
            ["ad", "app", "federated-credential", "list", "--id", apiClientId, "--output", "json"], ct);
        var hasFederation = JsonNode.Parse(credentials.StandardOutput)!.AsArray().Any(credential =>
            credential?["name"]?.GetValue<string>() == CredentialName &&
            string.Equals(credential?["issuer"]?.GetValue<string>(),
                $"https://login.microsoftonline.com/{tenantId}/v2.0", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(credential?["subject"]?.GetValue<string>(), managedIdentityPrincipalId, StringComparison.OrdinalIgnoreCase) &&
            credential?["audiences"]?.AsArray().Any(audience => audience?.GetValue<string>() == "api://AzureADTokenExchange") == true);
        if (!hasFederation)
            throw new CliException("The knowledge API app is missing the expected APIM managed-identity federated credential.");
    }

    private static async Task VerifySearchConsentAsync(
            CliContext context,
            string token,
            string clientAppId,
            string searchPrincipalId,
            CancellationToken ct)
        {
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                var clientPrincipal = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                    $"https://graph.microsoft.com/v1.0/servicePrincipals(appId='{clientAppId}')?$select=id", null, ct))!;
                var clientPrincipalId = clientPrincipal["id"]!.GetValue<string>();
                var grants = (await SearchKnowledgeCommands.RestAsync(context, token, HttpMethod.Get,
                    $"https://graph.microsoft.com/v1.0/servicePrincipals/{Uri.EscapeDataString(clientPrincipalId)}/oauth2PermissionGrants",
                    null, ct))!;
                if (grants["value"]?.AsArray().Any(grant =>
                        grant?["consentType"]?.GetValue<string>() == "AllPrincipals" &&
                        string.Equals(grant?["resourceId"]?.GetValue<string>(), searchPrincipalId, StringComparison.OrdinalIgnoreCase) &&
                        grant?["scope"]?.GetValue<string>().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Contains("user_impersonation", StringComparer.Ordinal) == true) == true)
                    return;
                if (attempt < 6)
                {
                    context.Out.WriteLine("Search admin consent is not visible yet; retrying in 10 seconds...");
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
            }
            throw new CliException("Search admin consent was not verified. Do not configure APIM OBO until the grant is visible.");
        }

    private static Uri Endpoint(string value, string domainSuffix, string label)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps ||
            !endpoint.Host.EndsWith("." + domainSuffix, StringComparison.OrdinalIgnoreCase) ||
            endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 ||
            endpoint.AbsolutePath != "/" || endpoint.Fragment.Length > 0)
            throw new CliException($"--{label.ToLowerInvariant().Replace(" ", "-")}-endpoint must be an HTTPS Azure {label} resource root.");
        return endpoint;
    }

    private static FileInfo[] ResolveFiles(string directory)
    {
        if (!Directory.Exists(directory))
            throw new CliException($"PDF source directory does not exist: {directory}");
        var files = Directory.GetFiles(directory, "*.pdf")
            .Select(path => new FileInfo(path))
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .ToArray();
        var expected = SharedFiles.Append(RmeureFile).Append(AdminFile).ToHashSet(StringComparer.Ordinal);
        var actual = files.Select(file => file.Name).ToHashSet(StringComparer.Ordinal);
        if (files.Length != expected.Count || !actual.SetEquals(expected))
        {
            var missing = expected.Except(actual, StringComparer.Ordinal).ToArray();
            var unknown = actual.Except(expected, StringComparer.Ordinal).ToArray();
            throw new CliException(
                $"The source folder must contain exactly the four planned PDFs. Missing: {string.Join(", ", missing)}. Unexpected: {string.Join(", ", unknown)}.");
        }
        if (files.Any(file => file.Length == 0))
            throw new CliException("A planned PDF is empty.");
        return files;
    }

    private static async Task<string> ResolveUserIdAsync(CliContext context, string upn, CancellationToken ct)
    {
        var result = await context.Processes.CaptureAsync("az",
            ["ad", "user", "show", "--id", upn, "--query", "id", "--output", "tsv"], ct);
        var id = result.StandardOutput.Trim();
        return Guid.TryParse(id, out var objectId)
            ? objectId.ToString()
            : throw new CliException($"Could not resolve '{upn}' to a Microsoft Entra user object ID.");
    }

    private static async Task<(int PageNumber, string Text)[]> AnalyzePdfAsync(
        CliContext context,
        Uri endpoint,
        string token,
        FileInfo file,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{endpoint.AbsoluteUri.TrimEnd('/')}/documentintelligence/documentModels/prebuilt-read:analyze?api-version=2024-11-30&stringIndexType=utf16CodeUnit");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new ByteArrayContent(await File.ReadAllBytesAsync(file.FullName, ct));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var submission = await context.HttpClient.SendAsync(request, ct);
        if (submission.StatusCode != HttpStatusCode.Accepted)
        {
            var detail = await submission.Content.ReadAsStringAsync(ct);
            throw new CliException($"Document Intelligence rejected '{file.Name}' with HTTP {(int)submission.StatusCode}: {SafeServiceError(detail)}");
        }
        var operation = submission.Headers.TryGetValues("Operation-Location", out var locations)
            ? locations.SingleOrDefault()
            : null;
        if (!Uri.TryCreate(operation, UriKind.Absolute, out var operationUri) ||
            operationUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(operationUri.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase))
            throw new CliException($"Document Intelligence returned an invalid operation URL for '{file.Name}'.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AnalyzeTimeout);
        var pollingToken = deadline.Token;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), pollingToken);
            using var poll = new HttpRequestMessage(HttpMethod.Get, operationUri);
            poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await context.HttpClient.SendAsync(poll, pollingToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500)
            {
                await Task.Delay(ReadRetryDelay(response), pollingToken);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(pollingToken);
                throw new CliException($"Document Intelligence polling failed for '{file.Name}' with HTTP {(int)response.StatusCode}: {SafeServiceError(detail)}");
            }

            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(pollingToken))!.AsObject();
            var status = result["status"]?.GetValue<string>();
            if (status == "failed")
                throw new CliException($"Document Intelligence failed to extract '{file.Name}'.");
            if (status is "notStarted" or "running")
                continue;
            if (status != "succeeded")
                throw new CliException($"Document Intelligence returned an unexpected status for '{file.Name}'.");

            var pages = result["analyzeResult"]?["pages"]?.AsArray()
                ?? throw new CliException($"Document Intelligence returned no page data for '{file.Name}'.");
            var extracted = pages.Select(page =>
                (
                    PageNumber: page?["pageNumber"]?.GetValue<int>() ?? 0,
                    Text: string.Join(Environment.NewLine,
                        page?["lines"]?.AsArray()
                            .Select(line => line?["content"]?.GetValue<string>())
                            .Where(line => !string.IsNullOrWhiteSpace(line)) ?? [])
                ))
                .Where(page => page.PageNumber > 0 && !string.IsNullOrWhiteSpace(page.Text))
                .ToArray();
            if (extracted.Length == 0)
                throw new CliException($"Document Intelligence extracted no searchable text from '{file.Name}'.");
            return extracted;
        }
    }

    private static TimeSpan ReadRetryDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        return TimeSpan.FromSeconds(3);
    }

    internal static IEnumerable<JsonObject> CreatePageDocuments(
        string fileName,
        int pageNumber,
        string text,
        string[] allowedUserIds,
        string[] allowedGroupIds)
    {
        var chunks = SplitText(text);
        for (var index = 0; index < chunks.Count; index++)
        {
            var idSource = $"{fileName}\0{pageNumber}\0{index}";
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idSource))).ToLowerInvariant();
            yield return new JsonObject
            {
                ["id"] = id,
                ["documentId"] = fileName,
                ["title"] = $"{fileName} - page {pageNumber}",
                ["fileName"] = fileName,
                ["pageNumber"] = pageNumber,
                ["chunkIndex"] = index,
                ["content"] = chunks[index],
                ["allowedUserIds"] = new JsonArray(allowedUserIds.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["allowedGroupIds"] = new JsonArray(allowedGroupIds.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())
            };
        }
    }

    internal static (string[] UserIds, string[] GroupIds) ResolvePermissions(
        string fileName,
        string rmeureId,
        string adminId,
        string audienceGroupId) =>
        fileName switch
        {
            var name when SharedFiles.Contains(name, StringComparer.Ordinal) =>
                ([], [audienceGroupId]),
            RmeureFile => ([rmeureId], []),
            AdminFile => ([adminId], []),
            _ => throw new CliException($"No ACL rule exists for '{fileName}'.")
        };

    private static List<string> SplitText(string value)
    {
        var text = Regex.Replace(value, @"\s+", " ").Trim();
        var chunks = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(start + MaxChunkCharacters, text.Length);
            if (end < text.Length)
            {
                var boundary = text.LastIndexOf(' ', end - 1, end - start);
                if (boundary > start + MaxChunkCharacters / 2)
                    end = boundary;
            }
            if (end > start && char.IsHighSurrogate(text[end - 1])) end--;
            var chunk = text[start..end].Trim();
            if (chunk.Length > 0) chunks.Add(chunk);
            if (end >= text.Length) break;
            start = Math.Max(start + 1, end - ChunkOverlapCharacters);
        }
        return chunks;
    }

    internal static JsonObject IndexSchema() => new()
    {
        ["name"] = IndexName,
        ["description"] = IndexOwner,
        ["permissionFilterOption"] = "enabled",
        ["fields"] = new JsonArray
        {
            StringField("id", key: true, filterable: true, sortable: true),
            StringField("documentId", filterable: true),
            StringField("title", searchable: true),
            StringField("fileName", searchable: true, filterable: true),
            IntegerField("pageNumber", filterable: true, sortable: true),
            IntegerField("chunkIndex", filterable: true, sortable: true),
            StringField("content", searchable: true),
            PermissionField("allowedUserIds", "userIds"),
            PermissionField("allowedGroupIds", "groupIds")
        },
        ["semantic"] = new JsonObject
        {
            ["configurations"] = new JsonArray(new JsonObject
            {
                ["name"] = "semantic",
                ["prioritizedFields"] = new JsonObject
                {
                    ["titleField"] = new JsonObject { ["fieldName"] = "title" },
                    ["prioritizedContentFields"] = new JsonArray(
                        new JsonObject { ["fieldName"] = "content" }),
                    ["prioritizedKeywordsFields"] = new JsonArray(
                        new JsonObject { ["fieldName"] = "fileName" })
                }
            })
        }
    };

    private static JsonObject StringField(
        string name,
        bool key = false,
        bool searchable = false,
        bool filterable = false,
        bool sortable = false) => new()
    {
        ["name"] = name,
        ["type"] = "Edm.String",
        ["key"] = key,
        ["searchable"] = searchable,
        ["filterable"] = filterable,
        ["sortable"] = sortable,
        ["retrievable"] = true
    };

    private static JsonObject IntegerField(string name, bool filterable, bool sortable) => new()
    {
        ["name"] = name,
        ["type"] = "Edm.Int32",
        ["filterable"] = filterable,
        ["sortable"] = sortable,
        ["retrievable"] = true
    };

    private static JsonObject PermissionField(string name, string permissionType) => new()
    {
        ["name"] = name,
        ["type"] = "Collection(Edm.String)",
        ["filterable"] = true,
        ["retrievable"] = false,
        ["searchable"] = false,
        ["sortable"] = false,
        ["facetable"] = false,
        ["permissionFilter"] = permissionType
    };

    private static void VerifyOwnedIndex(JsonObject index)
    {
        if (index["description"]?.GetValue<string>() != IndexOwner)
            throw new CliException($"Index '{IndexName}' already exists and is not owned by this workflow. Refusing to modify it.");
        if (index["permissionFilterOption"]?.GetValue<string>() != "enabled" ||
            index["fields"]?.AsArray().SingleOrDefault(field => field?["name"]?.GetValue<string>() == "allowedUserIds")?["permissionFilter"]?.GetValue<string>() != "userIds" ||
            index["fields"]?.AsArray().SingleOrDefault(field => field?["name"]?.GetValue<string>() == "allowedGroupIds")?["permissionFilter"]?.GetValue<string>() != "groupIds")
            throw new CliException($"Owned index '{IndexName}' does not have the expected native ACL schema.");
    }

    private static async Task<JsonObject?> SendSearchAsync(
        CliContext context,
        string token,
        HttpMethod method,
        string url,
        JsonObject? body,
        CancellationToken ct,
        bool allowNotFound = false,
        bool createOnly = false)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (createOnly) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await context.HttpClient.SendAsync(request, ct);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new CliException($"Azure AI Search {method} failed with HTTP {(int)response.StatusCode}: {SafeServiceError(text)}");
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<HashSet<string>> QuerySourceFilesAsync(
        CliContext context,
        Uri endpoint,
        string searchToken,
        string? querySourceToken,
        CancellationToken ct)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);
        var skip = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{endpoint.AbsoluteUri.TrimEnd('/')}/indexes/{IndexName}/docs/search?api-version={SearchApiVersion}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", searchToken);
            if (querySourceToken is not null)
                request.Headers.Add("x-ms-query-source-authorization", querySourceToken);
            request.Content = new StringContent(new JsonObject
            {
                ["search"] = "*",
                ["select"] = "fileName",
                ["top"] = 1000,
                ["skip"] = skip
            }.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await context.HttpClient.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new CliException($"ACL verification query failed with HTTP {(int)response.StatusCode}: {SafeServiceError(text)}");
            var rows = JsonNode.Parse(text)?["value"]?.AsArray()
                ?? throw new CliException("ACL verification returned an invalid Search result.");
            foreach (var fileName in rows.Select(row => row?["fileName"]?.GetValue<string>()).OfType<string>())
                results.Add(fileName);
            if (rows.Count < 1000) return results;
            skip += rows.Count;
        }
    }

    private static void VerifyAudienceGroup(JsonNode group)
    {
        if (group["displayName"]?.GetValue<string>() != AudienceName ||
            group["securityEnabled"]?.GetValue<bool>() != true ||
            group["mailEnabled"]?.GetValue<bool>() != false ||
            group["membershipRule"]?.GetValue<string>() != AudienceRule ||
            group["membershipRuleProcessingState"]?.GetValue<string>() != "On" ||
            group["groupTypes"]?.AsArray().Any(type => type?.GetValue<string>() == "DynamicMembership") != true)
            throw new CliException($"The existing '{AudienceName}' group does not match the approved dynamic tenant-user audience.");
    }

    private static string GuidOption(string value, string name) =>
        Guid.TryParse(value, out var parsed)
            ? parsed.ToString()
            : throw new CliException($"--{name} must be a GUID.");

    private static string Identifier(string value, string name)
    {
        if (value.Length is < 1 or > 80 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new CliException($"--{name} must contain only ASCII letters, digits, hyphens or underscores.");
        return value;
    }

    private static string SafeServiceError(string response)
    {
        try
        {
            var error = JsonNode.Parse(response)?["error"];
            var message = $"{error?["code"]?.ToString() ?? "RequestRejected"}: {error?["message"]?.ToString() ?? "The service rejected the request."}";
            return message[..Math.Min(message.Length, 1500)];
        }
        catch (System.Text.Json.JsonException)
        {
            return "The service rejected the request.";
        }
    }
}
