using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace FoundryCopilotA2A.Cli.Tests;

public sealed class SearchKnowledgeTests
{
    private static readonly SearchKnowledgeColumn[] Columns =
    [
        new("id", "string", true, true, Key: true),
        new("content", "string", false, false, Searchable: true),
        new("soort", "string", true, false),
        new("datum", "date-time", true, true)
    ];

    private static readonly SearchKnowledgeProfile Profile = new("id", "soort", "content", null, ["contentVector"]);

    [Fact]
    public void ConnectionCheckExcludesMakerAndOtherConnectorVersions()
    {
        var response = JsonNode.Parse("""
            {"value":[
              {"properties":{"apiId":"/apis/shared_search","createdBy":{"id":"maker"}}},
              {"properties":{"apiId":"/apis/shared_search_v2","createdBy":{"id":"user"}}},
              {"properties":{"apiId":"/apis/SHARED_SEARCH","createdBy":{"id":"USER"},"createdTime":"today"}}
            ]}
            """)!.AsObject();
        var match = Assert.Single(ConnectorOboCommands.UserConnections(response, "shared_search", "user"));
        Assert.Equal("today", match["createdTime"]!.GetValue<string>());
        Assert.Empty(ConnectorOboCommands.UserConnections(response, "shared_search", "first-use"));
    }

    [Fact]
    public void MetadataAdvertisesTextSearchOnlyOnSearchableColumns()
    {
        var metadata = SearchKnowledgeContract.TableMetadata("questions", Columns);
        Assert.Equal("read-only", metadata["x-ms-permission"]!.GetValue<string>());
        var properties = metadata["schema"]!["items"]!["properties"]!;
        Assert.Equal(["contains", "startswith"],
            properties["content"]!["x-ms-capabilities"]!["filterFunctions"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.DoesNotContain("contains", properties["soort"]!["x-ms-capabilities"]!.ToJsonString());
        Assert.Equal("none", properties["content"]!["x-ms-sort"]!.GetValue<string>());
        Assert.Equal("date-time", properties["datum"]!["format"]!.GetValue<string>());
        Assert.DoesNotContain("content", metadata["x-ms-capabilities"]!["filterRestrictions"]!["nonFilterableProperties"]!.ToJsonString());
        Assert.Contains("contains", metadata["x-ms-capabilities"]!["filterFunctionSupport"]!.ToJsonString());
    }

    [Fact]
    public void MetadataDeclaresIndexKeyAsRequiredPrimaryKey()
    {
        var index = JsonNode.Parse("""
            {"fields":[
              {"name":"id","type":"Edm.String","retrievable":true,"key":true},
              {"name":"content","type":"Edm.String","retrievable":true}
            ]}
            """)!.AsObject();
        var items = SearchKnowledgeContract.TableMetadata("questions", SearchKnowledgeContract.ReadColumns(index, "content,id"))["schema"]!["items"]!;
        Assert.Equal("primary", items["properties"]!["id"]!["x-ms-keyType"]!.GetValue<string>());
        Assert.Equal(1, items["properties"]!["id"]!["x-ms-keyOrder"]!.GetValue<int>());
        Assert.Equal("none", items["properties"]!["content"]!["x-ms-keyType"]!.GetValue<string>());
        Assert.Null(items["properties"]!["content"]!["x-ms-keyOrder"]);
        Assert.Equal("""["id"]""", items["required"]!.ToJsonString());
    }

    [Fact]
    public void ReadsSearchableOnlyForStringColumns()
    {
        var index = JsonNode.Parse("""
            {"fields":[
              {"name":"content","type":"Edm.String","retrievable":true,"searchable":true},
              {"name":"kamer","type":"Edm.Int32","retrievable":true,"searchable":true,"filterable":true}
            ]}
            """)!.AsObject();
        var columns = SearchKnowledgeContract.ReadColumns(index, "content,kamer");
        Assert.True(columns[0].Searchable);
        Assert.False(columns[1].Searchable);
    }

    [Fact]
    public void ConnectorUsesEnhancedInterfaceAtTheActualApiPathAndPerConnectorOAuth()
    {
        var properties = SearchKnowledgeContract.Properties("knowledge", "tenant", "audience", "client")["properties"]!;
        Assert.Contains("federatedKnowledgeSource", properties["capabilities"]!.ToJsonString());
        Assert.Equal("/knowledge", properties["interfaces"]!["CDPTabular1"]!["revisions"]!["1"]!["baseUrl"]!.GetValue<string>());
        var oauth = properties["connectionParameters"]!["token"]!["oAuthSettings"]!;
        Assert.Equal("GlobalPerConnector", oauth["redirectMode"]!.GetValue<string>());
        Assert.Null(oauth["clientSecret"]);
        var definition = SearchKnowledgeContract.Definition("https://gateway.azure-api.net", "knowledge", "tenant", "audience", Columns);
        Assert.Equal("/knowledge", definition["basePath"]!.GetValue<string>());
        Assert.Equal(SearchKnowledgeContract.Routes.Length, definition["paths"]!.AsObject().Count);
        Assert.All(definition["paths"]!.AsObject(), path => Assert.Single(path.Value!.AsObject()));
    }

    [Fact]
    public void CitationFieldBecomesSourceUrlColumn()
    {
        var index = JsonNode.Parse("""
            {"fields":[
              {"name":"id","type":"Edm.String","retrievable":true,"key":true},
              {"name":"content","type":"Edm.String","retrievable":true},
              {"name":"link","type":"Edm.String","retrievable":true},
              {"name":"kamer","type":"Edm.Int32","retrievable":true}
            ]}
            """)!.AsObject();
        var columns = SearchKnowledgeContract.ReadColumns(index, "id,content", "link");
        Assert.Equal(["id", "content", "link"], columns.Select(c => c.Name));
        Assert.Equal(["link"], columns.Where(c => c.Citation).Select(c => c.Name));
        var link = SearchKnowledgeContract.TableMetadata("questions", columns)["schema"]!["items"]!["properties"]!["link"]!;
        Assert.Equal("Source URL", link["title"]!.GetValue<string>());
        Assert.Contains("Cite this link", link["description"]!.GetValue<string>());
        Assert.Throws<CliException>(() => SearchKnowledgeContract.ReadColumns(index, "id", "kamer"));
        Assert.Throws<CliException>(() => SearchKnowledgeContract.ReadColumns(index, "id", "id"));
    }

    [Fact]
    public void SearchProfileUsesSemanticFieldsAndOnlyVectorizedFields()
    {
        var index = JsonNode.Parse("""
            {"fields":[
              {"name":"id","type":"Edm.String","retrievable":true,"key":true},
              {"name":"title","type":"Edm.String","retrievable":true},
              {"name":"content","type":"Edm.String","retrievable":true},
              {"name":"link","type":"Edm.String","retrievable":true},
              {"name":"withVectorizer","type":"Collection(Edm.Single)","vectorSearchProfile":"auto"},
              {"name":"withoutVectorizer","type":"Collection(Edm.Single)","vectorSearchProfile":"manual"}
             ],
             "vectorSearch":{"profiles":[{"name":"auto","vectorizer":"openai"},{"name":"manual","vectorizer":null}]},
             "semantic":{"configurations":[{"name":"semantic","prioritizedFields":{
               "titleField":{"fieldName":"title"},"prioritizedContentFields":[{"fieldName":"content"}]}}]}}
            """)!.AsObject();
        var profile = SearchKnowledgeContract.ReadSearchProfile(index,
            SearchKnowledgeContract.ReadColumns(index, "id,title,content", "link"));
        Assert.Equal(("id", "title", "content", "link"), (profile.Key, profile.Title, profile.Content, profile.Url));
        Assert.Equal(["withVectorizer"], profile.VectorFields);
        Assert.Throws<CliException>(() => SearchKnowledgeContract.ReadSearchProfile(index,
            SearchKnowledgeContract.ReadColumns(index, "id,content")));
    }

    [Fact]
    public void AclDocsApiAcceptsTheKnowledgeApiV2AudienceAndRequiresTheDedicatedDelegatedCaller()
    {
        const string knowledgeApiApplicationId = "17adf157-82bc-4f63-9e66-2382dfb76e22";
        var api = XElement.Parse(SearchKnowledgeContract.AclApiPolicy(
            "tenant-id", knowledgeApiApplicationId, "connector-client-id"));
        var validation = api.Descendants("validate-azure-ad-token").Single();
        Assert.Equal("tenant-id", validation.Attribute("tenant-id")!.Value);
        Assert.Equal("aclDocsCaller", validation.Attribute("output-token-variable-name")!.Value);
        Assert.Equal(["connector-client-id"],
            validation.Descendants("application-id").Select(id => id.Value));
        Assert.Equal(knowledgeApiApplicationId, validation.Descendants("audience").Single().Value);
        Assert.Contains("access_as_user", validation.ToString());

        foreach (var operation in new[] { "GetItems", SearchKnowledgeContract.SearchOperation })
        {
            var policy = XElement.Parse(SearchKnowledgeContract.OperationPolicy(
                operation, "https://search.example.search.windows.net", "acldocs",
                Columns, Profile, enforceAcl: true, tenantId: "tenant-id", oboClientId: "knowledge-api-id"));
            var xml = policy.ToString();
            Assert.Contains("2026-10-01", xml);
            Assert.Contains("requested_token_use=on_behalf_of", xml);
            Assert.Contains("https://search.azure.com/.default", xml);
            Assert.Contains("x-ms-query-source-authorization", xml);
            Assert.Contains("aclDocsSearchUserToken", xml);
            Assert.Contains("authentication-managed-identity", xml);
            Assert.Contains("elevated-read", xml);
            Assert.DoesNotContain("__API_CLIENT_ID__", xml);
            Assert.Contains("knowledge-api-id", xml);
        }

        var existingPolicy = SearchKnowledgeContract.OperationPolicy(
            SearchKnowledgeContract.SearchOperation, "https://search.example.search.windows.net",
            "kamervragen-openai", Columns, Profile);
        Assert.Contains("2024-07-01", existingPolicy);
        Assert.DoesNotContain("aclDocsSearchUserToken", existingPolicy);
    }

    [Fact]
    public void SearchActionIsVisibleWhileTabularRoutesStayInternal()
    {
        var columns = Columns.Append(new SearchKnowledgeColumn("link", "string", false, false, Citation: true)).ToArray();
        var paths = SearchKnowledgeContract.Definition("https://gateway.azure-api.net", "knowledge", "tenant", "audience", columns)["paths"]!;
        var search = paths["/search"]!["get"]!;
        Assert.Equal(SearchKnowledgeContract.SearchOperation, search["operationId"]!.GetValue<string>());
        Assert.Equal("important", search["x-ms-visibility"]!.GetValue<string>());
        var query = search["parameters"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "query")!;
        Assert.True(query["required"]!.GetValue<bool>());
        var top = search["parameters"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "top")!;
        Assert.Equal(SearchKnowledgeContract.MaxSearchResults, top["maximum"]!.GetValue<int>());
        var item = search["responses"]!["200"]!["schema"]!["properties"]!["value"]!["items"]!["properties"]!;
        Assert.Equal(["id", "title", "content", "url"], item.AsObject().Select(p => p.Key));
        Assert.All(paths.AsObject().Where(p => p.Key != "/search"),
            p => Assert.Equal("internal", p.Value!["get"]!["x-ms-visibility"]!.GetValue<string>()));
        var withoutCitation = SearchKnowledgeContract.Definition("https://gateway.azure-api.net", "knowledge", "tenant", "audience", Columns);
        Assert.Null(withoutCitation["paths"]!["/search"]!["get"]!["responses"]!["200"]!["schema"]!["properties"]!["value"]!["items"]!["properties"]!["url"]);
    }

    [Fact]
    public void PowerPlatformPayloadPreservesKnowledgeCapabilitiesWithoutChangingTheExport()
    {
        var definition = SearchKnowledgeContract.Definition(
            "https://gateway.azure-api.net", "knowledge", "tenant", "audience", Columns);
        var properties = SearchKnowledgeContract.Properties("knowledge", "tenant", "audience", "client");
        var create = SearchKnowledgeCommands.BuildConnectorPayload(
            definition, properties, "environment", "secret-value", isCreate: true,
            displayName: "Kamervragen Knowledge Enhanced");
        var update = SearchKnowledgeCommands.BuildConnectorPayload(
            definition, properties, "environment", "secret-value", isCreate: false);
        Assert.Contains("federatedKnowledgeSource",
            create["properties"]!["capabilities"]!.ToJsonString());
        Assert.NotNull(create["properties"]!["interfaces"]!["CDPTabular1"]);
        Assert.Equal("https://gateway.azure-api.net/knowledge",
            create["properties"]!["backendService"]!["serviceUrl"]!.GetValue<string>());
        Assert.Equal("secret-value",
            create["properties"]!["connectionParameters"]!["token"]!["oAuthSettings"]!["clientSecret"]!.GetValue<string>());
        Assert.Equal("Kamervragen Knowledge Enhanced",
            create["properties"]!["displayName"]!.GetValue<string>());
        Assert.Null(properties["properties"]!["connectionParameters"]!["token"]!["oAuthSettings"]!["clientSecret"]);
        Assert.Null(update["properties"]!["displayName"]);
        // Power Platform rejects capabilities on PATCH (ApiDefinitionCapabilitiesInvalid) but keeps the created ones.
        Assert.Null(update["properties"]!["capabilities"]);
        Assert.Null(update["properties"]!["interfaces"]);
        Assert.NotNull(update["properties"]!["openApiDefinition"]);
        Assert.Contains("federatedKnowledgeSource", properties["properties"]!["capabilities"]!.ToJsonString());
    }

    [Fact]
    public void SecretRotationOnlyRevokesTheSameConnectorsCredentials()
    {
        var name = SearchKnowledgeCommands.CredentialName("environment", "Kamervragen Knowledge Enhanced v2");
        var application = JsonNode.Parse($$"""
            {"passwordCredentials": [
              {"keyId": "own", "displayName": "{{name}}"},
              {"keyId": "other-connector", "displayName": "{{SearchKnowledgeCommands.CredentialName("environment", "Kamervragen Knowledge Enhanced")}}"},
              {"keyId": "other-environment", "displayName": "{{SearchKnowledgeCommands.CredentialName("other", "Kamervragen Knowledge Enhanced v2")}}"},
              {"keyId": "legacy", "displayName": "Power Platform knowledge connector"}
            ]}
            """)!;

        Assert.Equal(["own"], SearchKnowledgeCommands.PriorCredentialKeys(application, name));
    }

    [Fact]
    public void OnBehalfOfLoginIsOptInAndReadRegardlessOfPortalCasing()
    {
        var definition = SearchKnowledgeContract.Definition(
            "https://gateway.azure-api.net", "knowledge", "tenant", "audience", Columns);
        var template = SearchKnowledgeContract.Properties("knowledge", "tenant", "audience", "client");
        static JsonNode OAuth(JsonObject payload) => payload["properties"]!["connectionParameters"]!["token"]!["oAuthSettings"]!;

        var standard = OAuth(SearchKnowledgeCommands.BuildConnectorPayload(definition, template, "env", "secret", isCreate: false));
        var obo = OAuth(SearchKnowledgeCommands.BuildConnectorPayload(definition, template, "env", "secret", isCreate: false,
            onBehalfOfLogin: true));
        Assert.False(SearchKnowledgeCommands.OnBehalfOfLoginEnabled(standard));
        Assert.True(SearchKnowledgeCommands.OnBehalfOfLoginEnabled(obo));
        Assert.True(obo["properties"]!["IsOnbehalfofLoginSupported"]!.GetValue<bool>());

        // The Power Apps editor saves the key as EnableOnbehalfOfLogin; it must be updated, not duplicated.
        var portal = template.DeepClone().AsObject();
        var custom = OAuth(portal)["customParameters"]!.AsObject();
        custom.Remove("enableOnbehalfOfLogin");
        custom["EnableOnbehalfOfLogin"] = new JsonObject { ["value"] = "false" };
        var updated = OAuth(SearchKnowledgeCommands.BuildConnectorPayload(definition, portal, "env", "secret", isCreate: false,
            onBehalfOfLogin: true))["customParameters"]!.AsObject();
        Assert.Equal("true", updated["EnableOnbehalfOfLogin"]!["value"]!.GetValue<string>());
        Assert.DoesNotContain(updated, p => p.Key == "enableOnbehalfOfLogin");
    }

    [Fact]
    public void ConnectorOboPreparationKeepsExistingScopesAndRequiresApiConnectionsPreauthorization()
    {
        var app = JsonNode.Parse("""
            {"identifierUris": ["api://custom"],
             "api": {"oauth2PermissionScopes": [{"id": "other-id", "value": "other", "isEnabled": true}]}}
            """)!;
        var patch = EntraCommands.BuildOnBehalfOfScopePatch(app, "client", "new-id")!;
        Assert.Equal("User", patch["api"]!["oauth2PermissionScopes"]![1]!["type"]!.GetValue<string>());
        var admin = EntraCommands.BuildOnBehalfOfScopePatch(app, "client", "new-id", adminOnly: true)!;
        Assert.Equal("Admin", admin["api"]!["oauth2PermissionScopes"]![1]!["type"]!.GetValue<string>());
        Assert.Throws<CliException>(() => EntraCommands.BuildOnBehalfOfScopePatch(patch, "client", "new-id", adminOnly: true));
        Assert.Equal(["api://custom", "api://client"], patch["identifierUris"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal(["other", "access_as_user"],
            patch["api"]!["oauth2PermissionScopes"]!.AsArray().Select(s => s!["value"]!.GetValue<string>()));

        var prepared = JsonNode.Parse($$$"""
            {"identifierUris": ["api://client"],
             "api": {"oauth2PermissionScopes": [{"id": "scope-id", "value": "access_as_user", "isEnabled": true}],
                     "preAuthorizedApplications": [{"appId": "{{{EntraCommands.AzureApiConnectionsClientId}}}",
                                                    "delegatedPermissionIds": ["scope-id"]}]}}
            """)!;
        Assert.True(EntraCommands.IsOnBehalfOfReady(prepared, "client"));
        Assert.Null(EntraCommands.BuildOnBehalfOfScopePatch(prepared, "client", "new-id"));
        prepared["api"]!["preAuthorizedApplications"]![0]!["delegatedPermissionIds"] = new JsonArray("other-id");
        Assert.False(EntraCommands.IsOnBehalfOfReady(prepared, "client"));
    }

    // Shapes captured from a connector generated by the Copilot Studio A2A wizard.
    private static JsonObject WizardConnector(string scope = "api://backend/access_as_user offline_access") =>
        JsonNode.Parse("""
            {"displayName": "Specialist OBO", "backendService": {"serviceUrl": "https://gateway.azure-api.net/"},
             "connectionParameters": {"token": {"type": "oauthSetting",
               "oAuthSettings": {"identityProvider": "oauth2", "clientId": "connector-client", "scopes": ["SCOPE"],
                 "redirectMode": "GlobalPerConnector", "redirectUrl": "https://global.consent.azure-apim.net/redirect/specialist",
                 "properties": {"IsFirstParty": "False", "IsOnbehalfofLoginSupported": false},
                 "customParameters": {"grantType": {"value": "code"},
                   "AuthorizationUrl": {"value": "https://login.microsoftonline.com/tenant/oauth2/v2.0/authorize"},
                   "TokenUrl": {"value": "https://login.microsoftonline.com/tenant/oauth2/v2.0/token"}}},
               "uiDefinition": {"displayName": "OAuth Connection"}}}}
            """.Replace("SCOPE", scope))!.AsObject();

    private static readonly JsonObject WizardDefinition = JsonNode.Parse("""
        {"swagger": "2.0", "host": "gateway.azure-api.net", "basePath": "/",
         "securityDefinitions": {
           "oauth2-auth": {"type": "oauth2", "flow": "accessCode", "scopes": {"api://backend/access_as_user offline_access": ""}},
           "oAuthClientCredentials": {"type": "oauth2", "flow": "application", "scopes": {"api://backend/access_as_user offline_access": ""}}},
         "security": [{"oauth2-auth": ["api://backend/access_as_user offline_access"]},
                      {"oAuthClientCredentials": ["api://backend/access_as_user offline_access"]}],
         "paths": {"/a2a": {"post": {"operationId": "InvokeA2A",
           "security": [{"oAuthClientCredentials": []}, {"oauth2-auth": []}]}}}}
        """)!.AsObject();

    [Fact]
    public void A2AConnectorConversionLeavesOneEntraIdOnBehalfOfAuthenticationType()
    {
        var payload = ConnectorOboCommands.BuildConversionPayload(
            WizardConnector(), WizardDefinition, "env", "tenant", "secret", out var resource);
        var properties = payload["properties"]!;
        var oauth = properties["connectionParameters"]!["token"]!["oAuthSettings"]!;

        Assert.Equal("api://backend", resource);
        Assert.Equal("aad", oauth["identityProvider"]!.GetValue<string>());
        Assert.Equal("connector-client", oauth["clientId"]!.GetValue<string>());
        Assert.Equal("https://global.consent.azure-apim.net/redirect/specialist", oauth["redirectUrl"]!.GetValue<string>());
        Assert.True(SearchKnowledgeCommands.OnBehalfOfLoginEnabled(oauth));
        Assert.Equal(["LoginUri", "TenantId", "ResourceUri", "EnableOnbehalfOfLogin"],
            oauth["customParameters"]!.AsObject().Select(p => p.Key));
        Assert.Equal("api://backend", oauth["properties"]!["AzureActiveDirectoryResourceId"]!.GetValue<string>());
        Assert.NotNull(properties["connectionParameters"]!["token:TenantId"]);
        Assert.Null(properties["connectionParameterSets"]);

        var definition = properties["openApiDefinition"]!;
        Assert.Equal(1, ConnectorOboCommands.SecurityDefinitionCount(definition));
        Assert.Single(definition["security"]!.AsArray());
        Assert.Equal("oauth2-auth", definition["paths"]!["/a2a"]!["post"]!["security"]!.AsArray().Single()!
            .AsObject().Single().Key);
        Assert.Equal(2, ConnectorOboCommands.SecurityDefinitionCount(WizardDefinition));
    }

    [Theory]
    [InlineData("api://connector-client/access_as_user")]
    [InlineData("offline_access")]
    [InlineData("api://backend/access_as_user api://other/access_as_user")]
    public void A2AConnectorConversionRequiresOneBackendResourceScope(string scope)
    {
        Assert.Throws<CliException>(() => ConnectorOboCommands.BuildConversionPayload(
            WizardConnector(scope), WizardDefinition, "env", "tenant", "secret", out _));
    }

    [Fact]
    public void PortalConvertedConnectorsAreDetectedAsMultipleAuthenticationTypes()
    {
        Assert.False(ConnectorOboCommands.HasParameterSets(WizardConnector()));
        Assert.False(ConnectorOboCommands.HasParameterSets(JsonNode.Parse("""{"connectionParameterSets": null}""")!));
        Assert.True(ConnectorOboCommands.HasParameterSets(JsonNode.Parse("""
            {"connectionParameterSets": {"values": [{"name": "oauth2-auth"}, {"name": "oAuthClientCredentials"}]}}
            """)!));
    }

    [Fact]
    public void ApiPolicyAcceptsEveryConnectorAudienceAndClientAndReportsDroppedCallers()
    {
        var v2 = ("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222");
        var callers = SearchKnowledgeCommands.Callers("33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444", $" {v2.Item1}:{v2.Item2} ");
        var policy = SearchKnowledgeContract.ApiPolicy("tenant", callers);
        var (audiences, clients) = SearchKnowledgeContract.AcceptedCallers(policy);

        Assert.Equal([callers[0].Audience, v2.Item1], audiences);
        Assert.Equal([callers[0].ClientId, v2.Item2], clients);
        Assert.Contains(SearchKnowledgeContract.AzureCliClientId,
            XElement.Parse(policy).Descendants("application-id").Select(e => e.Value));
        Assert.Empty(SearchKnowledgeCommands.DroppedCallers(policy, callers));
        Assert.Equal([$"audience {v2.Item1}", $"client {v2.Item2}"],
            SearchKnowledgeCommands.DroppedCallers(policy, [callers[0]]));
        Assert.Throws<CliException>(() => SearchKnowledgeCommands.Callers("a", "b", v2.Item1));
    }

    [Fact]
    public void CustomScopeRequiresExactDelegatedGrant()
    {
        var scope = EntraCommands.KnowledgeScope(CommandArguments.Parse(["--api-scope", "Search.Query.All"]));
        var grants = JsonNode.Parse("""{"value":[{"consentType":"AllPrincipals","resourceId":"api-sp","scope":"openid Search.Query.All"}]}""")!;
        Assert.True(EntraCommands.HasAdminGrant(grants, "api-sp", scope));
        Assert.False(EntraCommands.HasAdminGrant(grants, "api-sp"));
        Assert.False(EntraCommands.HasAdminGrant(grants, "api-sp", "Search.Query"));
        Assert.Throws<CliException>(() => EntraCommands.KnowledgeScope(CommandArguments.Parse(["--api-scope", "read write"])));
    }

    [Theory]
    [InlineData("AllPrincipals", "api-sp", "openid access_as_user", true)]
    [InlineData("Principal", "api-sp", "access_as_user", false)]
    [InlineData("AllPrincipals", "other-sp", "access_as_user", false)]
    [InlineData("AllPrincipals", "api-sp", "access_as_user_x", false)]
    public void AdminConsentCountsOnlyATenantWideAccessAsUserGrantOnTheApi(string type, string resource, string scope, bool expected) =>
        Assert.Equal(expected, EntraCommands.HasAdminGrant(new JsonObject
        {
            ["value"] = new JsonArray(new JsonObject { ["consentType"] = type, ["resourceId"] = resource, ["scope"] = scope })
        }, "api-sp"));

    [Fact]
    public void OnlyQueryOperationsAcquireBackendIdentityAndAllOperationsInheritOAuth()
    {
        var api = XElement.Parse(SearchKnowledgeContract.ApiPolicy("tenant", [("audience", "client")]));
        var validator = api.Descendants("validate-azure-ad-token").Single();
        Assert.Equal("audience", validator.Descendants("audience").Single().Value);
        Assert.Equal("access_as_user", validator.Descendants("claim").Single().Element("value")!.Value);
        foreach (var route in SearchKnowledgeContract.Routes)
        {
            var policy = XElement.Parse(SearchKnowledgeContract.OperationPolicy(route.Id,
                "https://search.search.windows.net", "questions", Columns, Profile));
            Assert.Equal("base", policy.Element("inbound")!.Elements().First().Name.LocalName);
            Assert.Equal(route.Id is "GetItems" or SearchKnowledgeContract.SearchOperation,
                policy.Descendants("authentication-managed-identity").Any());
            if (route.Id == "GetItems")
            {
                Assert.Equal("https://search.azure.com", policy.Descendants("authentication-managed-identity").Single().Attribute("resource")!.Value);
                Assert.Equal("false", policy.Descendants("rewrite-uri").Single().Attribute("copy-unmatched-params")!.Value);
                Assert.Contains("Unknown selected column", policy.ToString());
                Assert.Contains("semanticConfiguration", policy.ToString());
                Assert.Contains("@odata.nextLink", policy.ToString());
                Assert.Contains("search.ismatch", policy.ToString());
                Assert.Contains("Text functions are only supported on columns: content.", policy.ToString());
                Assert.Contains("!select.Contains(\"id\")", policy.ToString());
            }
        }
    }

    [Fact]
    public void SearchActionRunsHybridSemanticQueryAndCollapsesChunksBySourceUrl()
    {
        var profile = Profile with { Url = "link" };
        var policy = XElement.Parse(SearchKnowledgeContract.OperationPolicy(SearchKnowledgeContract.SearchOperation,
            "https://search.search.windows.net", "questions", Columns, profile));
        var validation = policy.Descendants("set-variable")
            .Single(v => v.Attribute("name")!.Value == "queryError").Attribute("value")!.Value;
        var request = policy.Element("inbound")!.Element("set-body")!.Value;
        var response = policy.Element("outbound")!.Descendants("set-body").Single().Value;
        Assert.Contains("top > 15", validation);
        Assert.Contains("new JProperty(\"select\", \"id,soort,content,link\")", request);
        Assert.Contains("new JProperty(\"fields\", \"contentVector\")", request);
        Assert.Contains("new JProperty(\"semanticConfiguration\", \"semantic\")", request);
        Assert.Contains("seen.Add(url ?? id", response);
        Assert.Contains("item[\"url\"] = url;", response);
        Assert.Equal("https://search.azure.com",
            policy.Descendants("authentication-managed-identity").Single().Attribute("resource")!.Value);
        Assert.DoesNotContain("MatchedParameters", policy.ToString());
        var keywordOnly = SearchKnowledgeContract.OperationPolicy(SearchKnowledgeContract.SearchOperation,
            "https://search.search.windows.net", "questions", Columns, Profile with { VectorFields = [] });
        Assert.DoesNotContain("vectorQueries", keywordOnly);
        Assert.DoesNotContain("item[\"url\"]", XElement.Parse(keywordOnly).Element("outbound")!.Value);
    }

    [Fact]
    public void ExposesSearchIndexUnderPowerFxIdentifierTableName()
    {
        // Copilot Studio's generated Power Fx names the table unquoted; "kamervragen-openai" failed with GeneratedPowerFxCompileError.
        string Body(string operation) => XElement.Parse(SearchKnowledgeContract.OperationPolicy(operation,
            "https://search.search.windows.net", "kamervragen-openai", Columns, Profile)).Descendants("set-body").Last().Value;
        Assert.Equal("kamervragen_openai", JsonNode.Parse(Body("GetTables"))!["value"]![0]!["Name"]!.GetValue<string>());
        Assert.Equal("kamervragen_openai", JsonNode.Parse(Body("GetTable"))!["name"]!.GetValue<string>());
        var items = SearchKnowledgeContract.OperationPolicy("GetItems",
            "https://search.search.windows.net", "kamervragen-openai", Columns, Profile);
        Assert.Contains("!= \"kamervragen_openai\"", XElement.Parse(items).Descendants("when").First().Attribute("condition")!.Value);
        Assert.Contains("/indexes/kamervragen-openai/docs/search", items);
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("vector")]
    [InlineData("absent")]
    public void RejectsUnretrievableOrNonScalarColumns(string field)
    {
        var index = JsonNode.Parse("""
            {"fields":[
              {"name":"id","type":"Edm.String","retrievable":true,"filterable":true},
              {"name":"secret","type":"Edm.String","retrievable":false},
              {"name":"vector","type":"Collection(Edm.Single)","retrievable":true}
            ]}
            """)!.AsObject();
        Assert.Throws<CliException>(() => SearchKnowledgeContract.ReadColumns(index, field));
        Assert.Single(SearchKnowledgeContract.ReadColumns(index, "id,id"));
    }
}
