using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FoundryCopilotA2A.Cli.Tests;

public sealed class SearchConnectorProvisioningTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("search-provision-").FullName;
    private readonly AzureFixture azure = new();
    private readonly Guid group = Guid.NewGuid();
    private readonly StringWriter output = new();
    private readonly StringWriter error = new();
    private string Config => Path.Combine(directory, "config.json");
    private JsonObject? published;
    private bool shared;
    private int writes;

    public SearchConnectorProvisioningTests()
    {
        var definition = SearchKnowledgeContract.Definition("https://gateway.example.org", "knowledge",
            "source-tenant", "source-api", [new("id", "string", true, true, Key: true)]);
        var properties = SearchKnowledgeContract.Properties("knowledge", "source-tenant", "source-api", "source-client");
        File.WriteAllText(Path.Combine(directory, "apiDefinition.json"), definition.ToJsonString());
        File.WriteAllText(Path.Combine(directory, "apiProperties.json"), properties.ToJsonString());
        File.WriteAllText(Config, JsonSerializer.Serialize(new
        {
            tenantId = azure.Tenant, environmentId = Guid.NewGuid(), exportDirectory = ".",
            displayName = "Documents", apiDisplayName = "Documents API", oauthDisplayName = "Documents OAuth",
            groupIds = new[] { group }
        }));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private async Task<int> RunAsync(params string[] flags)
    {
        using var http = new HttpClient(new CitadelTestHandler(RespondAsync));
        var application = new CliApplication(new(output, error, azure, http));
        return await application.RunAsync(["provision-search-connector", "--config", Config, .. flags], default);
    }

    [Fact]
    public async Task PreviewIsOfflineAndDoesNotWriteState()
    {
        Assert.Equal(0, await RunAsync());
        Assert.Equal(0, azure.Calls);
        Assert.False(File.Exists(Config + ".state.json"));
        Assert.Contains("https://gateway.example.org/knowledge", output.ToString());
        Assert.Contains(group.ToString(), output.ToString());
    }

    [Fact]
    public async Task SecretBearingExportIsRejectedBeforeAzureCalls()
    {
        var file = Path.Combine(directory, "apiProperties.json");
        var properties = JsonNode.Parse(File.ReadAllText(file))!;
        properties["properties"]!["connectionParameters"]!["token"]!["oAuthSettings"]!["clientSecret"] = "fixture-secret";
        File.WriteAllText(file, properties.ToJsonString());
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Equal(0, azure.Calls);
        Assert.DoesNotContain("fixture-secret", error.ToString());
    }

    [Fact]
    public async Task MissingSearchOperationStopsBeforeApply()
    {
        var file = Path.Combine(directory, "apiDefinition.json");
        var definition = JsonNode.Parse(File.ReadAllText(file))!;
        definition["paths"]!.AsObject().Remove("/search");
        File.WriteAllText(file, definition.ToJsonString());
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Equal(0, azure.Calls);
    }

    [Fact]
    public async Task DuplicateGroupStopsBeforeApply()
    {
        var config = JsonNode.Parse(File.ReadAllText(Config))!;
        config["groupIds"]!.AsArray().Add(group);
        File.WriteAllText(Config, config.ToJsonString());
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Equal(0, azure.Calls);
    }

    [Fact]
    public async Task WrongTenantStopsBeforeAnyResourceCalls()
    {
        azure.Tenant = Guid.NewGuid();
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Equal(1, azure.Calls);
        Assert.Contains("different tenant", error.ToString());
    }

    [Fact]
    public async Task CallbackFailureResumesWithoutReplacingTheConnector()
    {
        azure.FailRedirect = true;
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Contains("Callback registration failed", error.ToString());
        Assert.False(shared);
        var created = published;
        Assert.NotNull(created);
        azure.FailRedirect = false;
        Assert.True(await RunAsync("--apply") == 0, error.ToString());
        Assert.Same(created, published);
        Assert.True(azure.RedirectRegistered);
        Assert.True(shared);
    }

    [Fact]
    public async Task ApplyBindsFreshIdentitiesAndRerunsWithoutWrites()
    {
        Assert.True(await RunAsync("--apply") == 0, error.ToString());
        Assert.True(shared);
        Assert.True(azure.Consented);
        Assert.True(azure.RedirectRegistered);
        Assert.DoesNotContain("source-", published!.ToJsonString());
        var oauth = published["connectionParameters"]!["token"]!["oAuthSettings"]!;
        Assert.True(SearchKnowledgeCommands.OnBehalfOfLoginEnabled(oauth));
        Assert.Equal(azure.Client, oauth["clientId"]!.GetValue<string>());
        Assert.Equal($"api://{azure.Api}/access_as_user", published["openApiDefinition"]!["security"]![0]!["oauth2"]![0]!.GetValue<string>());
        Assert.Contains("source-api", File.ReadAllText(Path.Combine(directory, "apiDefinition.json")));
        Assert.DoesNotContain("fixture-secret", File.ReadAllText(Config + ".state.json") + output + error);
        var before = (writes, azure.Writes);
        Assert.True(await RunAsync("--apply") == 0, error.ToString());
        Assert.Equal(before, (writes, azure.Writes));

        File.WriteAllText(Config, File.ReadAllText(Config).Replace("Documents", "Other"));
        Assert.Equal(2, await RunAsync("--apply"));
        Assert.Contains("state does not match", error.ToString());
        Assert.Equal(before, (writes, azure.Writes));
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(body)) };
        var empty = new { value = Array.Empty<object>() };
        if (request.Method != HttpMethod.Get) writes++;
        if (path.EndsWith("/organization")) return Ok(new { value = new[] { new { id = azure.Tenant } } });
        if (path.EndsWith("/groups/" + group)) return Ok(new { securityEnabled = true });
        if (path.EndsWith("/applications"))
        {
            if (published is null) return Ok(empty);
            var id = Uri.UnescapeDataString(uri.Query).Contains("Documents API") ? azure.Api : azure.Client;
            return Ok(new { value = new[] { new { appId = id, signInAudience = "AzureADMyOrg" } } });
        }
        if (path.Contains("/servicePrincipals("))
            return Ok(new { id = path.Contains(azure.Api) ? "api-sp" : "other-sp" });
        if (path.EndsWith("/oauth2PermissionGrants"))
            return azure.Consented ? Ok(new { value = new[] { new { consentType = "AllPrincipals", resourceId = "api-sp", scope = "access_as_user" } } }) : Ok(empty);
        if (path.Contains("/applications(appId="))
        {
            var app = path.Contains(azure.Api) ? azure.ApiApp : azure.ClientApp;
            if (request.Method == HttpMethod.Patch)
                foreach (var field in JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject())
                    app[field.Key] = field.Value!.DeepClone();
            return Ok(app);
        }
        if (path.EndsWith("/addPassword")) return Ok(new { secretText = "fixture-secret" });
        if (path.EndsWith("/apis") && request.Method == HttpMethod.Post)
        {
            Assert.True(azure.Consented);
            Assert.True(EntraCommands.IsOnBehalfOfReady(azure.ClientApp, azure.Client));
            published = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["properties"]!.AsObject();
            published["connectionParameters"]!["token"]!["oAuthSettings"]!["redirectUrl"] = AzureFixture.Redirect;
            published["apiDefinitions"] = new JsonObject { ["originalSwaggerUrl"] = "https://fixture.blob.core.windows.net/swagger" };
            return Ok(new { name = "shared_documents" });
        }
        if (path.EndsWith("/apis"))
            return published is null ? Ok(empty) : Ok(new { value = new[] { new { name = "shared_documents", properties = published } } });
        if (path.EndsWith("/shared_documents")) return Ok(new { properties = published });
        if (path == "/swagger") return Ok(published!["openApiDefinition"]!);
        if (path.EndsWith("/modifyPermissions"))
        {
            var permission = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["put"]![0]!["properties"]!;
            Assert.Equal("CanView", permission["roleName"]!.GetValue<string>());
            Assert.Equal(group.ToString(), permission["principal"]!["id"]!.GetValue<string>());
            shared = true;
            return Ok(new { });
        }
        if (path.EndsWith("/permissions"))
            return shared ? Ok(new { value = new[] { new { properties = new { roleName = "CanView", principal = new { id = group } } } } }) : Ok(empty);
        throw new InvalidOperationException(path);
    }

    private sealed class AzureFixture : ProcessRunner
    {
        public const string Redirect = "https://global.consent.azure-apim.net/redirect/documents";
        public Guid Tenant = Guid.NewGuid();
        public readonly string Api = Guid.NewGuid().ToString();
        public readonly string Client = Guid.NewGuid().ToString();
        public readonly JsonObject ApiApp = new();
        public readonly JsonObject ClientApp = new() { ["id"] = Guid.NewGuid().ToString(), ["signInAudience"] = "AzureADMyOrg" };
        public int Calls;
        public int Writes;
        public bool Consented;
        public bool RedirectRegistered;
        public bool FailRedirect;

        public override Task<CommandResult> CaptureAsync(string fileName, IEnumerable<string> arguments,
            CancellationToken cancellationToken, IReadOnlyDictionary<string, string?>? environment = null, string? workingDirectory = null)
        {
            Calls++;
            Assert.Equal("az", fileName);
            var args = arguments.ToArray();
            var command = string.Join(" ", args.Take(3));
            var app = args.Contains(Api) ? ApiApp : ClientApp;
            string result = "";
            if (command.StartsWith("account show")) result = Tenant.ToString();
            else if (command.StartsWith("account get-access-token")) result = "fixture";
            else if (command == "ad app show")
            {
                result = args.Contains("--query") ? args[Array.IndexOf(args, "--query") + 1] switch
                {
                    "id" => ClientApp["id"]!.ToString(),
                    "web.redirectUris" => RedirectRegistered ? JsonSerializer.Serialize(new[] { Redirect }) : "[]",
                    "api.preAuthorizedApplications" => "[]",
                    _ => EntraCommands.OnBehalfOfScopeId(app)!
                } : app.ToJsonString();
            }
            else if (command != "ad app list")
            {
                Writes++;
                if (command == "ad app create") result = args.Contains("Documents API") ? Api : Client;
                else if (args.Contains("admin-consent")) Consented = true;
                else if (command == "ad app permission")
                    ClientApp["requiredResourceAccess"] = JsonSerializer.SerializeToNode(new[] {
                        new { resourceAppId = Api, resourceAccess = new[] { new { type = "Scope", id = EntraCommands.OnBehalfOfScopeId(ApiApp) } } } });
                else if (args[0] == "rest")
                {
                    var patch = JsonNode.Parse(File.ReadAllText(args[Array.IndexOf(args, "--body") + 1].TrimStart('@')))!;
                    if (patch["web"] != null)
                    {
                        if (FailRedirect) throw new CliException("Callback registration failed");
                        Assert.Contains(Redirect, patch["web"]!.ToJsonString());
                        RedirectRegistered = true;
                    }
                    else ClientApp["api"]!["preAuthorizedApplications"] = patch["api"]!["preAuthorizedApplications"]!.DeepClone();
                }
                else Assert.Equal("ad sp create", command);
            }
            return Task.FromResult(new CommandResult(result, ""));
        }
    }
}
