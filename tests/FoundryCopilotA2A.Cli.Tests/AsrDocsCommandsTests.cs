using FoundryCopilotA2A.Cli;

namespace FoundryCopilotA2A.Cli.Tests;

public sealed class AsrDocsCommandsTests
{
    [Fact]
    public void BaselineIsOrderIndependentAndChecksEachUsersMetadata()
    {
        var names = new[] { "HCHW+Spelregelboekje+V11-9.25.pdf", "Spelreglement-veld-vanaf-1-augustus-2024-1.pdf",
            "AGNZTC29.pdf", "SKO2026-08 Prijslijst Elroq per 1 oktober 2024 V7.pdf" };
        var rows = names.SelectMany(name => AsrDocsCommands.CreatePageDocuments(name, 1, "text", [], [])).ToArray();
        var admin = AsrDocsCommands.Baseline(rows, true);
        var other = AsrDocsCommands.Baseline(rows, false);
        Assert.NotEqual(admin, other);
        rows[2]["pageNumber"] = 2;
        Assert.Equal(admin, AsrDocsCommands.Baseline(rows.Reverse(), true));
        Assert.NotEqual(other, AsrDocsCommands.Baseline(rows, false));
        Assert.Throws<CliException>(() => AsrDocsCommands.Baseline(rows.Skip(1), true));
        Assert.Throws<CliException>(() => AsrDocsCommands.Baseline(rows.Append(rows[0]), false));
    }

    [Fact]
    public void ValidationIsOptInAndGuardsTheSpaBeforeReturningItsOwnBaseline()
    {
        var original = SearchKnowledgeContract.AclApiPolicy("tenant", "api", "connector");
        Assert.Equal(["connector"], SearchKnowledgeContract.AcceptedCallers(original).ClientIds);
        Assert.DoesNotContain("cors", original);
        var policy = SearchKnowledgeContract.AclApiPolicy("tenant", "api", "connector",
            new("spa", "tester-group", "first", "second", "a", "b"));
        Assert.Equal(["connector", "spa"], SearchKnowledgeContract.AcceptedCallers(policy).ClientIds);
        var inbound = System.Xml.Linq.XElement.Parse(policy).Element("inbound")!;
        var branch = inbound.Element("choose")!.Element("when")!;
        Assert.Contains("!= \"connector\"", branch.Attribute("condition")!.Value);
        var guard = branch.Elements("set-variable").Single(e => (string?)e.Attribute("name") == "rejectValidation").Attribute("value")!.Value;
        Assert.Contains("!claims[\"groups\"].Contains(\"tester-group\")", guard);
        Assert.Contains("context.Operation.Id != \"GetItems\"", guard);
        Assert.Contains("q.Count != 4", guard);
        Assert.Contains("id,fileName,pageNumber", guard);
        Assert.Equal("403", branch.Descendants("set-status").Single().Attribute("code")!.Value);
    }

    [Fact]
    public void IndexSchemaEnablesBothNativePermissionFilterTypes()
    {
        var index = AsrDocsCommands.IndexSchema();
        Assert.Equal("enabled", index["permissionFilterOption"]!.GetValue<string>());
        var fields = index["fields"]!.AsArray();
        Assert.Equal("userIds", fields.Single(field => field?["name"]?.GetValue<string>() == "allowedUserIds")!["permissionFilter"]!.GetValue<string>());
        Assert.Equal("groupIds", fields.Single(field => field?["name"]?.GetValue<string>() == "allowedGroupIds")!["permissionFilter"]!.GetValue<string>());
        Assert.All(fields.Where(field => field?["permissionFilter"] is not null), field =>
        {
            Assert.True(field!["filterable"]!.GetValue<bool>());
            Assert.False(field["retrievable"]!.GetValue<bool>());
        });
    }

    [Theory]
    [InlineData("HCHW+Spelregelboekje+V11-9.25.pdf")]
    [InlineData("Spelreglement-veld-vanaf-1-augustus-2024-1.pdf")]
    public void SharedSourcesUseOnlyTheApprovedTenantAudienceGroup(string fileName)
    {
        var access = AsrDocsCommands.ResolvePermissions(fileName, "rmeure-id", "admin-id", "tenant-group-id");
        Assert.Empty(access.UserIds);
        Assert.Equal(["tenant-group-id"], access.GroupIds);
    }

    [Fact]
    public void PrivateSourcesUseOnlyTheirNamedUser()
    {
        var rmeure = AsrDocsCommands.ResolvePermissions(
            "AGNZTC29.pdf", "rmeure-id", "admin-id", "tenant-group-id");
        Assert.Equal(["rmeure-id"], rmeure.UserIds);
        Assert.Empty(rmeure.GroupIds);

        var admin = AsrDocsCommands.ResolvePermissions(
            "SKO2026-08 Prijslijst Elroq per 1 oktober 2024 V7.pdf",
            "rmeure-id", "admin-id", "tenant-group-id");
        Assert.Equal(["admin-id"], admin.UserIds);
        Assert.Empty(admin.GroupIds);
    }

    [Fact]
    public void EveryPageChunkInheritsItsSourcePermissionsAndHasDeterministicIdentity()
    {
        var content = new string('a', 9000);
        var firstRun = AsrDocsCommands.CreatePageDocuments(
            "AGNZTC29.pdf", 7, content, ["rmeure-id"], []).ToArray();
        var secondRun = AsrDocsCommands.CreatePageDocuments(
            "AGNZTC29.pdf", 7, content, ["rmeure-id"], []).ToArray();

        Assert.Equal(2, firstRun.Length);
        Assert.Equal(firstRun.Select(row => row["id"]!.GetValue<string>()),
            secondRun.Select(row => row["id"]!.GetValue<string>()));
        Assert.All(firstRun, row =>
        {
            Assert.Equal("""["rmeure-id"]""", row["allowedUserIds"]!.ToJsonString());
            Assert.Empty(row["allowedGroupIds"]!.AsArray());
            Assert.Equal(7, row["pageNumber"]!.GetValue<int>());
        });
    }

    [Fact]
    public void UnknownSourceCannotReceiveAnAcl()
    {
        Assert.Throws<CliException>(() =>
            AsrDocsCommands.ResolvePermissions("other.pdf", "rmeure-id", "admin-id", "tenant-group-id"));
    }
}
