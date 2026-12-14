using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace FoundryCopilotA2A.Cli;

internal sealed record SearchKnowledgeColumn(string Name, string Type, bool Filterable, bool Sortable,
    bool Searchable = false, bool Key = false, bool Citation = false);

// Fields used by the visible search action: semantic title/content, optional key and citation URL, vectorizable fields.
internal sealed record SearchKnowledgeProfile(string? Key, string Title, string Content, string? Url, string[] VectorFields);

internal static class SearchKnowledgeContract
{
    internal const string AzureCliClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
    internal const string Dataset = "default";
    internal const string SearchOperation = "SearchDocuments";
    internal const int MaxSearchResults = 15;
    internal static readonly string[] FilterFunctions = ["eq", "ne", "gt", "ge", "lt", "le", "and", "or", "not"];
    // Copilot Studio expresses topic questions as OData text functions; APIM rewrites them to search.ismatch.
    internal static readonly string[] TextFunctions = ["contains", "startswith"];
    internal static readonly (string Id, string Path)[] Routes =
    [
        ("GetDataSetsMetadata", "/$metadata.json/datasets"),
        ("GetDataSets", "/datasets"),
        ("GetTables", "/datasets/{dataset}/tables"),
        ("GetTable", "/$metadata.json/datasets/{dataset}/tables/{table}"),
        ("GetItems", "/datasets/{dataset}/tables/{table}/items"),
        (SearchOperation, "/search")
    ];

    internal static SearchKnowledgeColumn[] ReadColumns(JsonObject index, string fields, string? citationField = null)
    {
        var schema = index["fields"]!.AsArray();
        var names = fields.Split(',', StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        if (citationField is not null && !names.Contains(citationField)) names.Add(citationField);
        var columns = names
            .Select(name =>
            {
                var field = schema.SingleOrDefault(f => f!["name"]!.GetValue<string>() == name)
                    ?? throw new CliException($"Index field '{name}' does not exist.");
                if (field["retrievable"]?.GetValue<bool>() != true)
                    throw new CliException($"Index field '{name}' is not retrievable.");
                var type = field["type"]!.GetValue<string>() switch
                {
                    "Edm.String" => "string",
                    "Edm.Int32" or "Edm.Int64" => "integer",
                    "Edm.Double" => "number",
                    "Edm.Boolean" => "boolean",
                    "Edm.DateTimeOffset" => "date-time",
                    _ => throw new CliException($"Index field '{name}' is not a supported scalar type.")
                };
                return new SearchKnowledgeColumn(name, type,
                    field["filterable"]?.GetValue<bool>() == true,
                    field["sortable"]?.GetValue<bool>() == true,
                    type == "string" && field["searchable"]?.GetValue<bool>() == true,
                    field["key"]?.GetValue<bool>() == true,
                    name == citationField);
            }).ToArray();
        if (columns.Any(c => c.Citation && (c.Type != "string" || c.Key)))
            throw new CliException("--citation-field must be a non-key string field containing public document URLs.");
        return columns;
    }

    internal static SearchKnowledgeProfile ReadSearchProfile(JsonObject index, SearchKnowledgeColumn[] columns)
    {
        var semantic = index["semantic"]?["configurations"]?.AsArray()
            .FirstOrDefault(c => c?["name"]?.GetValue<string>() == "semantic")
            ?? throw new CliException("This connector requires an existing semantic configuration named 'semantic'.");
        string Exposed(JsonNode? field, string role) =>
            field?.GetValue<string>() is { } name && columns.Any(c => c.Name == name)
                ? name
                : throw new CliException($"The semantic configuration's {role} field must be included in --fields.");
        var prioritized = semantic["prioritizedFields"];
        var vectorized = index["vectorSearch"]?["profiles"]?.AsArray()
            .Where(p => p?["vectorizer"] is not null)
            .Select(p => p!["name"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal) ?? [];
        return new SearchKnowledgeProfile(
            columns.FirstOrDefault(c => c.Key)?.Name,
            Exposed(prioritized?["titleField"]?["fieldName"], "title"),
            Exposed(prioritized?["prioritizedContentFields"]?.AsArray().FirstOrDefault()?["fieldName"], "first content"),
            columns.FirstOrDefault(c => c.Citation)?.Name,
            index["fields"]!.AsArray()
                .Where(f => f?["vectorSearchProfile"]?.GetValue<string>() is { } profile && vectorized.Contains(profile))
                .Select(f => f!["name"]!.GetValue<string>())
                .ToArray());
    }

    // Copilot Studio generates Power Fx that names the table unquoted, so the exposed table name must be an identifier.
    internal static string TableName(string index) =>
        System.Text.RegularExpressions.Regex.Replace(index, "[^A-Za-z0-9_]", "_");

    internal static JsonObject TableMetadata(string table, SearchKnowledgeColumn[] columns)
    {
        var properties = new JsonObject();
        foreach (var column in columns)
        {
            properties[column.Name] = new JsonObject
            {
                ["type"] = column.Type == "date-time" ? "string" : column.Type,
                ["title"] = column.Citation ? "Source URL" : column.Name,
                ["description"] = column.Citation
                    ? "Public URL of the source document. Cite this link."
                    : column.Name == "content"
                    ? "Text of the Dutch parliamentary question or answer. Search this column for topic words."
                    : column.Searchable ? $"{column.Name} (full-text searchable)" : column.Name,
                ["x-ms-sort"] = column.Sortable ? "asc,desc" : "none",
                ["x-ms-permission"] = "read-only",
                // Power Fx and Copilot Studio identify and cite rows by the primary key; without one a synthetic KeyId is added.
                ["x-ms-keyType"] = column.Key ? "primary" : "none",
                ["x-ms-capabilities"] = new JsonObject
                {
                    ["filterFunctions"] = JsonSerializerNode(ColumnFilterFunctions(column))
                }
            };
            if (column.Key) properties[column.Name]!["x-ms-keyOrder"] = 1;
            if (column.Type == "date-time") properties[column.Name]!["format"] = "date-time";
        }
        return new JsonObject
        {
            ["name"] = table,
            ["title"] = "Kamervragen",
            ["x-ms-permission"] = "read-only",
            ["x-ms-capabilities"] = new JsonObject
            {
                ["odataVersion"] = 4,
                ["filterFunctionSupport"] = JsonSerializerNode(
                    columns.Any(c => c.Searchable) ? FilterFunctions.Concat(TextFunctions) : FilterFunctions),
                ["filterRestrictions"] = new JsonObject
                {
                    ["filterable"] = true,
                    ["nonFilterableProperties"] = JsonSerializerNode(
                        columns.Where(c => !c.Filterable && !c.Searchable).Select(c => c.Name))
                },
                ["sortRestrictions"] = new JsonObject
                {
                    ["sortable"] = true,
                    ["unsortableProperties"] = JsonSerializerNode(columns.Where(c => !c.Sortable).Select(c => c.Name))
                },
                ["selectRestrictions"] = new JsonObject { ["selectable"] = true },
                ["isOnlyServerPagable"] = false
            },
            ["schema"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = JsonSerializerNode(columns.Where(c => c.Key).Select(c => c.Name)),
                    ["properties"] = properties
                }
            }
        };
    }

    internal static JsonObject Definition(string gateway, string path, string tenant, string audience,
        SearchKnowledgeColumn[] columns)
    {
        var paths = new JsonObject();
        foreach (var route in Routes)
        {
            var parameters = new JsonArray();
            foreach (var name in new[] { "dataset", "table" }.Where(n => route.Path.Contains("{" + n + "}")))
                parameters.Add(new JsonObject
                {
                    ["name"] = name, ["in"] = "path", ["type"] = "string", ["required"] = true,
                    ["x-ms-url-encoding"] = "single"
                });
            if (route.Id == "GetItems")
                foreach (var name in new[] { "$filter", "$select", "$orderby", "$top", "$skip", "$search" })
                    parameters.Add(new JsonObject
                    {
                        ["name"] = name, ["in"] = "query",
                        ["type"] = name is "$top" or "$skip" ? "integer" : "string",
                        ["description"] = name == "$search" ? "Optional Dutch full-text semantic query." : name
                    });
            var search = route.Id == SearchOperation;
            if (search)
            {
                parameters.Add(new JsonObject
                {
                    ["name"] = "query", ["in"] = "query", ["type"] = "string", ["required"] = true,
                    ["x-ms-summary"] = "Query", ["description"] = "Search text, for example the user's rewritten question."
                });
                parameters.Add(new JsonObject
                {
                    ["name"] = "top", ["in"] = "query", ["type"] = "integer", ["required"] = false,
                    ["default"] = 5, ["minimum"] = 1, ["maximum"] = MaxSearchResults,
                    ["x-ms-summary"] = "Number of results", ["description"] = "Distinct source documents to return."
                });
            }
            var operation = new JsonObject
            {
                ["operationId"] = route.Id, ["summary"] = search ? "Search documents" : route.Id
            };
            if (search)
                operation["description"] = "Hybrid vector and semantic search. Returns the best passage per source document with its title and source URL for citations.";
            operation["x-ms-visibility"] = search ? "important" : "internal";
            operation["parameters"] = parameters;
            operation["responses"] = new JsonObject
            {
                ["200"] = new JsonObject
                {
                    ["description"] = "Success",
                    ["schema"] = route.Id switch
                    {
                        "GetItems" => Rows(TableMetadata("items", columns)["schema"]!["items"]!.DeepClone()),
                        SearchOperation => Rows(SearchResultSchema(columns)),
                        _ => new JsonObject { ["type"] = "object" }
                    }
                },
                ["default"] = new JsonObject { ["description"] = "Request failed." }
            };
            paths[route.Path] = new JsonObject { ["get"] = operation };
        }
        return new JsonObject
        {
            ["swagger"] = "2.0",
            ["info"] = new JsonObject
            {
                ["title"] = "Kamervragen Knowledge", ["version"] = "1.0",
                ["description"] = "Read-only Dutch parliamentary questions and answers through APIM (preview)."
            },
            ["host"] = new Uri(gateway).Host, ["basePath"] = "/" + path,
            ["schemes"] = new JsonArray("https"), ["produces"] = new JsonArray("application/json"),
            ["paths"] = paths,
            ["securityDefinitions"] = new JsonObject
            {
                ["oauth2"] = new JsonObject
                {
                    ["type"] = "oauth2", ["flow"] = "accessCode",
                    ["authorizationUrl"] = $"https://login.microsoftonline.com/{tenant}/oauth2/authorize",
                    ["tokenUrl"] = $"https://login.microsoftonline.com/{tenant}/oauth2/token",
                    ["scopes"] = new JsonObject { [$"api://{audience}/access_as_user"] = "Read parliamentary knowledge" }
                }
            },
            ["security"] = new JsonArray(new JsonObject
            {
                ["oauth2"] = new JsonArray($"api://{audience}/access_as_user")
            }),
            ["x-ms-capabilities"] = new JsonObject
            {
                ["testConnection"] = new JsonObject
                {
                    ["operationId"] = "GetDataSets", ["parameters"] = new JsonObject()
                }
            }
        };
    }

    internal static JsonObject Properties(string path, string tenant, string audience, string clientId) => new()
    {
        ["properties"] = new JsonObject
        {
            ["capabilities"] = new JsonArray("tabular", "federatedKnowledgeSource"),
            ["interfaces"] = new JsonObject
            {
                ["CDPTabular1"] = new JsonObject
                {
                    ["revisions"] = new JsonObject
                    {
                        ["1"] = new JsonObject { ["baseUrl"] = "/" + path, ["status"] = "Production" }
                    }
                }
            },
            ["connectionParameters"] = new JsonObject
            {
                ["token"] = new JsonObject
                {
                    ["type"] = "oauthSetting",
                    ["oAuthSettings"] = new JsonObject
                    {
                        ["identityProvider"] = "aad", ["clientId"] = clientId,
                        ["scopes"] = new JsonArray($"api://{audience}/access_as_user"),
                        ["redirectMode"] = "GlobalPerConnector",
                        ["properties"] = new JsonObject
                        {
                            ["IsFirstParty"] = "False", ["AzureActiveDirectoryResourceId"] = $"api://{audience}",
                            ["IsOnbehalfofLoginSupported"] = false
                        },
                        ["customParameters"] = new JsonObject
                        {
                            ["loginUri"] = new JsonObject { ["value"] = "https://login.microsoftonline.com" },
                            ["tenantId"] = new JsonObject { ["value"] = tenant },
                            ["resourceUri"] = new JsonObject { ["value"] = $"api://{audience}" },
                            ["enableOnbehalfOfLogin"] = new JsonObject { ["value"] = "false" }
                        }
                    }
                }
            },
            ["iconBrandColor"] = "#154273"
        }
    };

    // One API can serve several connectors, each with its own audience and OAuth client.
    internal static string ApiPolicy(string tenant, IReadOnlyList<(string Audience, string ClientId)> callers) =>
        new XElement("policies",
            new XElement("inbound",
                new XElement("base"),
                new XElement("validate-azure-ad-token", new XAttribute("tenant-id", tenant),
                    new XAttribute("header-name", "Authorization"),
                    new XAttribute("failed-validation-httpcode", "401"),
                    new XElement("client-application-ids",
                        callers.Select(c => c.ClientId).Append(AzureCliClientId)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Select(id => new XElement("application-id", id))),
                    new XElement("audiences", callers.Select(c => c.Audience)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(a => new XElement("audience", a))),
                    new XElement("required-claims",
                        new XElement("claim", new XAttribute("name", "scp"), new XAttribute("match", "any"),
                            new XAttribute("separator", " "), new XElement("value", "access_as_user"))))),
            new XElement("backend", new XElement("base")),
            new XElement("outbound", new XElement("base")),
            new XElement("on-error", new XElement("base"))).ToString();

    // The ACL Docs API issues v2 tokens: the audience is the app ID, not the scope's App ID URI.
    internal sealed record ValidationClient(string Spa, string Group, string Admin, string Rmeure,
        string AdminBaseline, string RmeureBaseline);
    internal const string ValidationOrigin = "http://localhost:5175";

    internal static string AclApiPolicy(string tenant, string apiClientId, string connectorClientId,
        ValidationClient? validation = null)
    {
        var policy = new XElement("policies",
            new XElement("inbound",
            new XElement("base"),
            new XElement("validate-azure-ad-token",
                new XAttribute("tenant-id", tenant),
                new XAttribute("header-name", "Authorization"),
                new XAttribute("failed-validation-httpcode", "401"),
                new XAttribute("failed-validation-error-message", "A delegated ACL Docs token is required."),
                new XAttribute("output-token-variable-name", "aclDocsCaller"),
                new XElement("client-application-ids", new XElement("application-id", connectorClientId)),
                new XElement("audiences", new XElement("audience", apiClientId)),
                new XElement("required-claims",
                    new XElement("claim", new XAttribute("name", "scp"), new XAttribute("match", "any"),
                        new XAttribute("separator", " "), new XElement("value", "access_as_user")),
                    new XElement("claim", new XAttribute("name", "tid"), new XAttribute("match", "all"),
                        new XElement("value", tenant))))),
            new XElement("backend", new XElement("base")),
            new XElement("outbound", new XElement("base")),
            new XElement("on-error", new XElement("base")));
        if (validation is not { } v) return policy.ToString();

        var header = $"X-{AclDocsCommands.ResourcePrefix.ToUpperInvariant()}-Baseline";
        var index = AclDocsCommands.IndexName;
        var inbound = policy.Element("inbound")!;
        inbound.AddFirst(new XElement("cors",
            new XElement("allowed-origins", new XElement("origin", ValidationOrigin)),
            new XElement("allowed-methods", new XElement("method", "GET")),
            new XElement("allowed-headers", new XElement("header", "Authorization")),
            new XElement("expose-headers", new XElement("header", header))));
        inbound.Descendants("client-application-ids").Single().Add(new XElement("application-id", v.Spa));
        var query = DecodedQuery();
        query.SetAttributeValue("name", "validationQuery");
        inbound.Add(new XElement("choose", new XElement("when",
            new XAttribute("condition", $"@(((Jwt)context.Variables[\"aclDocsCaller\"]).Claims.GetValueOrDefault(\"azp\", \"\") != \"{connectorClientId}\")"),
            query,
            new XElement("set-variable", new XAttribute("name", "validationOrigin"), new XAttribute("value", ValidationOrigin)),
            new XElement("set-variable", new XAttribute("name", "rejectValidation"), new XAttribute("value", $$"""
                @{
                    var claims = ((Jwt)context.Variables["aclDocsCaller"]).Claims;
                    var oid = claims.GetValueOrDefault("oid", "");
                    var q = JObject.Parse((string)context.Variables["validationQuery"]);
                    return claims.GetValueOrDefault("azp", "") != "{{v.Spa}}"
                        || !claims.ContainsKey("groups") || !claims["groups"].Contains("{{v.Group}}")
                        || (oid != "{{v.Admin}}" && oid != "{{v.Rmeure}}")
                        || context.Request.Headers.GetValueOrDefault("Origin", "") != (string)context.Variables["validationOrigin"]
                        || context.Operation.Id != "GetItems" || context.Request.Method != "GET"
                        || context.Request.OriginalUrl.Path != "/{{index}}-knowledge/datasets/default/tables/{{index}}/items"
                        || q.Count != 4 || (string)q["$select"] != "id,fileName,pageNumber"
                        || (string)q["$orderby"] != "id asc"
                        || !new[] { "1", "5", "10", "25", "100" }.Contains((string)q["$top"])
                        || !System.Text.RegularExpressions.Regex.IsMatch((string)q["$skip"] ?? "", "^[0-9]{1,5}$");
                }
                """)),
            new XElement("choose", new XElement("when", new XAttribute("condition", "@((bool)context.Variables[\"rejectValidation\"])"),
                new XElement("return-response", new XElement("set-status",
                    new XAttribute("code", 403), new XAttribute("reason", "Validation not permitted"))))),
            new XElement("set-variable", new XAttribute("name", "validationBaseline"),
                new XAttribute("value", $"@(((Jwt)context.Variables[\"aclDocsCaller\"]).Claims.GetValueOrDefault(\"oid\", \"\") == \"{v.Admin}\" ? \"admin:{v.AdminBaseline}\" : \"rmeure:{v.RmeureBaseline}\")")))));
        policy.Element("outbound")!.Add(new XElement("choose", new XElement("when",
            new XAttribute("condition", "@(context.Variables.ContainsKey(\"validationBaseline\"))"),
            new XElement("set-header", new XAttribute("name", header), new XAttribute("exists-action", "override"),
                new XElement("value", "@((string)context.Variables[\"validationBaseline\"])")),
            new XElement("set-header", new XAttribute("name", "Cache-Control"), new XAttribute("exists-action", "override"),
                new XElement("value", "no-store")))));
        return policy.ToString();
    }

    internal static (string[] Audiences, string[] ClientIds) AcceptedCallers(string policy)
    {
        var validator = XElement.Parse(policy).Descendants("validate-azure-ad-token").SingleOrDefault();
        return validator is null
            ? ([], [])
            : (validator.Descendants("audience").Select(a => a.Value.Trim()).ToArray(),
                validator.Descendants("application-id").Select(a => a.Value.Trim())
                    .Where(id => !string.Equals(id, AzureCliClientId, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    internal static string OperationPolicy(string operation, string endpoint, string index,
        SearchKnowledgeColumn[] columns, SearchKnowledgeProfile profile, bool enforceAcl = false,
        string? tenantId = null, string? oboClientId = null)
    {
        if (enforceAcl && (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(oboClientId)))
            throw new CliException("ACL-enforced Search policies require the tenant and OBO client IDs.");
        var inbound = new XElement("inbound", new XElement("base"));
        if (operation is "GetTables" or "GetTable" or "GetItems")
        {
            var condition = "@(context.Request.MatchedParameters.GetValueOrDefault(\"dataset\", \"\") != \"default\"";
            if (operation != "GetTables")
                condition += " || context.Request.MatchedParameters.GetValueOrDefault(\"table\", \"\") != " +
                    System.Text.Json.JsonSerializer.Serialize(TableName(index));
            inbound.Add(new XElement("choose", new XElement("when", new XAttribute("condition", condition + ")"),
                ReturnResponse(404, "{\"error\":\"Unknown dataset or table.\"}"))));
        }

        JsonNode? response = operation switch
        {
            "GetDataSetsMetadata" => new JsonObject
            {
                ["tabular"] = new JsonObject
                {
                    ["source"] = "mru", ["displayName"] = "Search index",
                    ["urlEncoding"] = "single", ["tableDisplayName"] = "Index", ["tablePluralName"] = "Indexes"
                }
            },
            "GetDataSets" => new JsonObject
            {
                ["value"] = new JsonArray(new JsonObject { ["Name"] = Dataset, ["DisplayName"] = "Kamervragen" })
            },
            "GetTables" => new JsonObject
            {
                ["value"] = new JsonArray(new JsonObject { ["Name"] = TableName(index), ["DisplayName"] = "Kamervragen" })
            },
            "GetTable" => TableMetadata(TableName(index), columns),
            _ => null
        };
        var outbound = new XElement("outbound", new XElement("base"));
        if (response is not null)
            inbound.Add(ReturnResponse(200, response.ToJsonString()));
        else if (operation == "GetItems")
        {
            var fields = string.Join(",", columns.Select(c => c.Name));
            var searchable = string.Join(",", columns.Where(c => c.Searchable).Select(c => c.Name));
            var keyField = columns.FirstOrDefault(c => c.Key)?.Name ?? "";
            inbound.Add(new XElement("set-variable", new XAttribute("name", "itemsUrl"),
                new XAttribute("value", "@(context.Request.OriginalUrl.ToString())")));
            inbound.Add(DecodedQuery());
            inbound.Add(new XElement("set-variable", new XAttribute("name", "searchFilter"),
                new XAttribute("value", $$"""
                @{
                    var filter = (string)JObject.Parse((string)context.Variables["odata"])["$filter"] ?? "";
                    var searchable = "{{searchable}}".Split(',');
                    var pattern = @"(contains|startswith)\(\s*(?:(?:tolower|toupper)\(\s*)?([A-Za-z_][A-Za-z0-9_]*)\s*\)?\s*,\s*'((?:[^']|'')*)'\s*\)";
                    var result = "";
                    var terms = "";
                    var last = 0;
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(filter, pattern)) {
                        var column = m.Groups[2].Value;
                        if (!searchable.Contains(column)) { return "#invalid#"; }
                        var value = m.Groups[3].Value.Replace("''", "'");
                        var words = new string(value.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
                            .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        var text = string.Join(" ", words);
                        var replacement = "true";
                        if (text.Length > 0) {
                            if (m.Groups[1].Value == "startswith") { text = text + "*"; }
                            replacement = "search.ismatch('" + text + "', '" + column + "', 'simple', 'all')";
                            terms = (terms + " " + string.Join(" ", words)).Trim();
                        }
                        result += filter.Substring(last, m.Index - last) + replacement;
                        last = m.Index + m.Length;
                    }
                    result += filter.Substring(last);
                    return terms + "\n" + result;
                }
                """)));
            inbound.Add(new XElement("set-variable", new XAttribute("name", "queryError"),
                new XAttribute("value", $$"""
                @{
                    var q = JObject.Parse((string)context.Variables["odata"]);
                    if (q["#error"] != null) { return (string)q["#error"]; }
                    foreach (var p in q.Properties()) {
                        if (p.Name.StartsWith("$") && !(new [] { "$filter", "$select", "$orderby", "$top", "$skip", "$search" }).Contains(p.Name)) {
                            return "Unsupported query option " + p.Name + ".";
                        }
                    }
                    if ((string)context.Variables["searchFilter"] == "#invalid#") {
                        return "Text functions are only supported on columns: {{searchable}}.";
                    }
                    int top = 100;
                    int skip = 0;
                    if (!int.TryParse((string)q["$top"] ?? "100", out top) || top < 0 ||
                        !int.TryParse((string)q["$skip"] ?? "0", out skip) || skip < 0 || skip > 100000) {
                        return "$top must be non-negative; $skip must be 0..100000.";
                    }
                    var allowed = "{{fields}}".Split(',');
                    var selected = ((string)q["$select"] ?? "{{fields}}").Split(',');
                    if (selected.Any(f => !allowed.Contains(f.Trim()))) { return "Unknown selected column."; }
                    var sortable = "{{string.Join(",", columns.Where(c => c.Sortable).Select(c => c.Name))}}".Split(',');
                    foreach (var item in ((string)q["$orderby"] ?? "").Split(',')) {
                        if (item.Trim().Length == 0) { continue; }
                        var parts = item.Trim().Split(' ');
                        if (!sortable.Contains(parts[0]) || parts.Length > 2 ||
                            (parts.Length == 2 && parts[1] != "asc" && parts[1] != "desc")) { return "Unsupported sort."; }
                    }
                    return "";
                }
                """)));
            inbound.Add(RejectInvalidQuery());
            inbound.Add(new XElement("set-body", $$"""
                @{
                    var q = JObject.Parse((string)context.Variables["odata"]);
                    var translated = ((string)context.Variables["searchFilter"]).Split(new[] { '\n' }, 2);
                    var search = (string)q["$search"] ?? "";
                    if (search.Length == 0) { search = translated[0]; }
                    var select = ((string)q["$select"] ?? "{{fields}}").Split(',').Select(f => f.Trim()).ToList();
                    if ("{{keyField}}".Length > 0 && !select.Contains("{{keyField}}")) { select.Insert(0, "{{keyField}}"); }
                    var body = new JObject(
                        new JProperty("search", search.Length > 0 ? search : "*"),
                        new JProperty("select", string.Join(",", select)),
                        new JProperty("top", Math.Min(int.Parse((string)q["$top"] ?? "100"), 1000)),
                        new JProperty("skip", int.Parse((string)q["$skip"] ?? "0")));
                    if (translated[1].Length > 0) { body["filter"] = translated[1]; }
                    if (q["$orderby"] != null) { body["orderby"] = (string)q["$orderby"]; }
                    if (search.Length > 0 && q["$orderby"] == null) {
                        body["queryType"] = "semantic";
                        body["semanticConfiguration"] = "semantic";
                    }
                    return body.ToString();
                }
                """));
            if (enforceAcl) inbound.Add(ExchangeSearchToken(tenantId!, oboClientId!));
            foreach (var policy in SearchBackend(endpoint, index, enforceAcl)) inbound.Add(policy);
            outbound.Add(new XElement("choose", new XElement("when",
                new XAttribute("condition", "@(context.Response.StatusCode == 200)"),
                new XElement("set-body", """
                @{
                    var body = context.Response.Body.As<JObject>();
                    var values = (JArray)body["value"];
                    foreach (JObject row in values) {
                        foreach (var name in row.Properties().Select(p => p.Name).Where(n => n.StartsWith("@")).ToArray()) {
                            row.Remove(name);
                        }
                    }
                    var result = new JObject(new JProperty("value", values));
                    var url = new Uri((string)context.Variables["itemsUrl"]);
                    var query = JObject.Parse((string)context.Variables["odata"]);
                    var top = Math.Min(int.Parse((string)query["$top"] ?? "100"), 1000);
                    var skip = int.Parse((string)query["$skip"] ?? "0");
                    if (top > 0 && values.Count == top && skip + top <= 100000) {
                        var options = string.Join("&", query.Properties().Where(p => p.Name != "$skip")
                            .Select(p => Uri.EscapeDataString(p.Name) + "=" + Uri.EscapeDataString((string)p.Value)));
                        result["@odata.nextLink"] = url.GetLeftPart(UriPartial.Path) + "?" + options + "&%24skip=" + (skip + top).ToString();
                    }
                    return result.ToString();
                }
                """))));
        }
        else if (operation == SearchOperation)
        {
            var select = string.Join(",", new[] { profile.Key, profile.Title, profile.Content, profile.Url }
                .OfType<string>().Distinct());
            var vectorQuery = profile.VectorFields.Length == 0 ? "" : $$"""
                body["vectorQueries"] = new JArray(new JObject(new JProperty("kind", "text"), new JProperty("text", text),
                        new JProperty("fields", "{{string.Join(",", profile.VectorFields)}}"), new JProperty("k", 50)));
                """;
            inbound.Add(DecodedQuery());
            inbound.Add(new XElement("set-variable", new XAttribute("name", "queryError"),
                new XAttribute("value", $$"""
                @{
                    var q = JObject.Parse((string)context.Variables["odata"]);
                    if (q["#error"] != null) { return (string)q["#error"]; }
                    foreach (var p in q.Properties()) {
                        if (p.Name != "query" && p.Name != "top") { return "Unsupported query parameter " + p.Name + "."; }
                    }
                    var text = ((string)q["query"] ?? "").Trim();
                    if (text.Length == 0 || text.Length > 1000) { return "query must contain 1..1000 characters."; }
                    int top;
                    if (!int.TryParse((string)q["top"] ?? "5", out top) || top < 1 || top > {{MaxSearchResults}}) {
                        return "top must be 1..{{MaxSearchResults}}.";
                    }
                    return "";
                }
                """)));
            inbound.Add(RejectInvalidQuery());
            // Over-fetch because chunks of one document collapse to a single result below.
            inbound.Add(new XElement("set-body", $$"""
                @{
                    var q = JObject.Parse((string)context.Variables["odata"]);
                    var text = ((string)q["query"]).Trim();
                    var top = int.Parse((string)q["top"] ?? "5");
                    var body = new JObject(
                        new JProperty("search", text),
                        new JProperty("queryType", "semantic"),
                        new JProperty("semanticConfiguration", "semantic"),
                        new JProperty("select", "{{select}}"),
                        new JProperty("top", Math.Min(top * 3, 50)));
                    {{vectorQuery}}
                    return body.ToString();
                }
                """));
            if (enforceAcl) inbound.Add(ExchangeSearchToken(tenantId!, oboClientId!));
            foreach (var policy in SearchBackend(endpoint, index, enforceAcl)) inbound.Add(policy);
            var url = profile.Url is null ? "(string)null" : $"(string)hit[\"{profile.Url}\"]";
            var key = profile.Key is null ? "(string)null" : $"(string)hit[\"{profile.Key}\"]";
            outbound.Add(new XElement("choose", new XElement("when",
                new XAttribute("condition", "@(context.Response.StatusCode == 200)"),
                new XElement("set-body", $$"""
                @{
                    var q = JObject.Parse((string)context.Variables["odata"]);
                    var top = int.Parse((string)q["top"] ?? "5");
                    var seen = new HashSet<string>();
                    var results = new JArray();
                    var row = 0;
                    foreach (JObject hit in (JArray)context.Response.Body.As<JObject>()["value"]) {
                        row++;
                        var url = {{url}};
                        if (url != null && !url.StartsWith("https://")) { url = null; }
                        var id = {{key}};
                        if (!seen.Add(url ?? id ?? ("#" + row.ToString()))) { continue; }
                        var item = new JObject();
                        {{(profile.Key is null ? "" : "item[\"id\"] = id;")}}
                        item["title"] = (string)hit["{{profile.Title}}"];
                        item["content"] = (string)hit["{{profile.Content}}"];
                        {{(profile.Url is null ? "" : "item[\"url\"] = url;")}}
                        results.Add(item);
                        if (results.Count == top) { break; }
                    }
                    return new JObject(new JProperty("value", results)).ToString();
                }
                """))));
        }
        return new XElement("policies", inbound, new XElement("backend", new XElement("base")),
            outbound, new XElement("on-error", new XElement("base"))).ToString();
    }

    // APIM exposes query keys and values URL-encoded; decode once so every later step sees the original text.
    private static XElement DecodedQuery() => new("set-variable", new XAttribute("name", "odata"),
        new XAttribute("value", """
            @{
                var o = new JObject();
                var q = context.Request.Url.Query;
                foreach (var key in q.Keys) {
                    var name = System.Net.WebUtility.UrlDecode(key);
                    if (q[key].Length != 1 || o[name] != null) { return new JObject(new JProperty("#error", "Repeated query option.")).ToString(); }
                    o[name] = System.Net.WebUtility.UrlDecode(q[key][0]);
                }
                return o.ToString();
            }
            """));

    private static XElement RejectInvalidQuery() => new("choose", new XElement("when",
        new XAttribute("condition", "@((string)context.Variables[\"queryError\"] != \"\")"),
        new XElement("trace", new XAttribute("source", "kamervragen-knowledge"), new XAttribute("severity", "information"),
            new XElement("message", "@((string)context.Variables[\"queryError\"])")),
        new XElement("return-response", new XElement("set-status",
            new XAttribute("code", "400"), new XAttribute("reason", "Invalid query")),
            JsonContentType(),
            new XElement("set-body",
                "@(new JObject(new JProperty(\"error\", (string)context.Variables[\"queryError\"])).ToString())"))));

    private static XElement[] SearchBackend(string endpoint, string index, bool enforceAcl = false)
    {
        var backend = new List<XElement>
        {
            new("set-method", "POST"),
            new("set-backend-service", new XAttribute("base-url", endpoint)),
            new("rewrite-uri", new XAttribute("template",
                $"/indexes/{index}/docs/search?api-version={(enforceAcl ? "2026-10-01" : "2024-07-01")}"),
                new XAttribute("copy-unmatched-params", "false")),
            new("set-header", new XAttribute("name", "api-key"), new XAttribute("exists-action", "delete")),
            new("set-header", new XAttribute("name", "Content-Type"), new XAttribute("exists-action", "override"),
                new XElement("value", "application/json"))
        };
        if (enforceAcl)
        {
            backend.Add(new XElement("set-header",
                new XAttribute("name", "x-ms-enable-elevated-read"),
                new XAttribute("exists-action", "delete")));
            backend.Add(new XElement("set-header",
                new XAttribute("name", "x-ms-query-source-authorization"),
                new XAttribute("exists-action", "delete")));
            backend.Add(new XElement("set-header",
                new XAttribute("name", "x-ms-query-source-authorization"),
                new XAttribute("exists-action", "override"),
                new XElement("value", "@((string)context.Variables[\"aclDocsSearchUserToken\"])")));
        }
        backend.Add(new XElement("authentication-managed-identity",
            new XAttribute("resource", "https://search.azure.com")));
        return backend.ToArray();
    }

    private static XElement ExchangeSearchToken(string tenantId, string oboClientId)
    {
        var policy = new XElement("choose",
            new XElement("when",
                new XAttribute("condition", "@(!context.Variables.ContainsKey(\"aclDocsSearchUserToken\"))"),
                new XElement("authentication-managed-identity",
                    new XAttribute("resource", "api://AzureADTokenExchange"),
                    new XAttribute("output-token-variable-name", "aclDocsClientAssertion"),
                    new XAttribute("ignore-error", "false")),
                new XElement("send-request",
                    new XAttribute("mode", "new"),
                    new XAttribute("response-variable-name", "aclDocsOboResponse"),
                    new XAttribute("timeout", "20"),
                    new XAttribute("ignore-error", "true"),
                    new XElement("set-url", $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token"),
                    new XElement("set-method", "POST"),
                    new XElement("set-header", new XAttribute("name", "Content-Type"), new XAttribute("exists-action", "override"),
                        new XElement("value", "application/x-www-form-urlencoded")),
                    new XElement("set-body", """
                        @{
                            var caller = context.Request.Headers.GetValueOrDefault("Authorization", "").Split(' ').Last();
                            var assertion = (string)context.Variables["aclDocsClientAssertion"];
                            return "grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer"
                                + "&client_id=" + System.Net.WebUtility.UrlEncode("__API_CLIENT_ID__")
                                + "&client_assertion_type=urn:ietf:params:oauth:client-assertion-type:jwt-bearer"
                                + "&client_assertion=" + System.Net.WebUtility.UrlEncode(assertion)
                                + "&assertion=" + System.Net.WebUtility.UrlEncode(caller)
                                + "&scope=" + System.Net.WebUtility.UrlEncode("https://search.azure.com/.default")
                                + "&requested_token_use=on_behalf_of";
                        }
                        """)),
                new XElement("choose",
                    new XElement("when",
                        new XAttribute("condition", "@(!context.Variables.ContainsKey(\"aclDocsOboResponse\") || ((IResponse)context.Variables[\"aclDocsOboResponse\"]).StatusCode != 200)"),
                        DelegationFailed()),
                    new XElement("otherwise",
                        new XElement("set-variable",
                            new XAttribute("name", "aclDocsSearchUserToken"),
                            new XAttribute("value", "@((string)((IResponse)context.Variables[\"aclDocsOboResponse\"]).Body.As<JObject>(preserveContent: true)[\"access_token\"] ?? \"\")")),
                        new XElement("choose",
                            new XElement("when",
                                new XAttribute("condition", "@((string)context.Variables[\"aclDocsSearchUserToken\"] == \"\")"),
                                DelegationFailed()))))));
        var body = policy.Descendants("set-body")
            .Single(element => element.Value.Contains("__API_CLIENT_ID__", StringComparison.Ordinal));
        body.Value = body.Value.Replace("__API_CLIENT_ID__", oboClientId, StringComparison.Ordinal);
        return policy;
    }

    private static XElement DelegationFailed() =>
        new("return-response",
            new XElement("set-status", new XAttribute("code", "403"), new XAttribute("reason", "Delegation failed")),
            JsonContentType(),
            new XElement("set-body", """{"error":"delegation_failed","message":"The delegated Search token could not be obtained."}"""));

    private static XElement ReturnResponse(int code, string body) => new("return-response",
        new XElement("set-status", new XAttribute("code", code), new XAttribute("reason", code == 200 ? "OK" : "Not Found")),
        JsonContentType(), new XElement("set-body", body));

    private static XElement JsonContentType() => new("set-header", new XAttribute("name", "Content-Type"),
        new XAttribute("exists-action", "override"), new XElement("value", "application/json"));

    private static IEnumerable<string> ColumnFilterFunctions(SearchKnowledgeColumn column) =>
        (column.Filterable ? FilterFunctions : []).Concat(column.Searchable ? TextFunctions : []).Distinct();

    private static JsonObject Rows(JsonNode items) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["value"] = new JsonObject { ["type"] = "array", ["items"] = items } }
    };

    private static JsonObject SearchResultSchema(SearchKnowledgeColumn[] columns)
    {
        static JsonObject Text(string summary, string description) => new()
        {
            ["type"] = "string", ["x-ms-summary"] = summary, ["description"] = description
        };
        var properties = new JsonObject();
        if (columns.Any(c => c.Key)) properties["id"] = Text("Id", "Search document key.");
        properties["title"] = Text("Title", "Source document title.");
        properties["content"] = Text("Content", "Best-matching passage from the source document.");
        if (columns.Any(c => c.Citation))
            properties["url"] = Text("Source URL", "Public URL of the source document. Cite this link.");
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static JsonNode JsonSerializerNode<T>(T value) => System.Text.Json.JsonSerializer.SerializeToNode(value)!;
}
