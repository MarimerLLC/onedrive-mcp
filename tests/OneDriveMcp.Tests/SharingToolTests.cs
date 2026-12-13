using System.Globalization;
using System.Net;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class SharingToolTests
{
    private const string Created = """
        {"id":"perm1","link":{"type":"view","scope":"organization","webUrl":"https://example.sharepoint.com/:t:/x"}}
        """;

    private static TestServerFactory SignedIn()
    {
        var factory = new TestServerFactory();
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com", SignInState.MsaTenantId);
        factory.Tokens.States["marimer"] = new SignInState(true, "someone@example.com", "67a89551-8ce9-4b3a-84bf-51ab72cf2a47");
        return factory;
    }

    /// <summary>The item lookup and permission listing every call makes before createLink.</summary>
    private static FakeGraphHandler Item(TestServerFactory factory, string urlFragment, string id = "I1", string permissions = """{"value":[]}""")
    {
        // The more specific routes go first: the fake answers with the first route that matches.
        factory.Graph.OnJson($"me/drive/items/{id}/permissions", permissions);
        factory.Graph.On(HttpMethod.Get, urlFragment, _ => FakeGraphHandler.Json($$$"""{"id":"{{{id}}}","name":"a.txt","file":{}}"""));
        return factory.Graph;
    }

    private static async Task<CallToolResult> CallAsync(TestServerFactory factory, Dictionary<string, object?> args)
    {
        await using var client = await factory.CreateMcpClientAsync();
        return await client.CallToolAsync("create_sharing_link", args);
    }

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private static JsonElement CreateLinkBody(TestServerFactory factory) =>
        JsonDocument.Parse(factory.Graph.Requests.Single(r => r.Url.EndsWith("/createLink", StringComparison.Ordinal)).BodyText).RootElement;

    [TestMethod]
    public async Task A_work_account_defaults_to_an_organization_view_link()
    {
        await using var factory = SignedIn();
        factory.Graph.On(HttpMethod.Post, "me/drive/items/I1/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.Created));
        Item(factory, "me/drive/root:/Docs/a.txt:");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/Docs/a.txt" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var body = CreateLinkBody(factory);
        Assert.AreEqual("view", body.GetProperty("type").GetString());
        Assert.AreEqual("organization", body.GetProperty("scope").GetString());
        Assert.IsFalse(body.TryGetProperty("expirationDateTime", out _));

        var json = JsonDocument.Parse(Text(result)).RootElement;
        Assert.AreEqual("https://example.sharepoint.com/:t:/x", json.GetProperty("link").GetProperty("url").GetString());
        Assert.IsFalse(json.GetProperty("reusedExisting").GetBoolean());
        Assert.IsFalse(json.TryGetProperty("note", out _));
    }

    [TestMethod]
    public async Task Reuse_is_judged_by_permission_id_not_status()
    {
        await using var factory = SignedIn();
        // A work drive answering 201 for a link that was already there.
        factory.Graph.On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.Created));
        Item(factory, "me/drive/items/X1", id: "X1", permissions: """{"value":[{"id":"perm1"}]}""");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["itemId"] = "X1" });

        Assert.IsTrue(JsonDocument.Parse(Text(result)).RootElement.GetProperty("reusedExisting").GetBoolean());
    }

    [TestMethod]
    public async Task Without_a_permission_list_the_status_decides()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Get, "/permissions", _ => FakeGraphHandler.Json("""{"error":{"code":"accessDenied","message":"no"}}""", HttpStatusCode.Forbidden))
            .On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.OK))
            .On(HttpMethod.Get, "me/drive/items/X1", _ => FakeGraphHandler.Json("""{"id":"X1","name":"a","file":{}}"""));

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["itemId"] = "X1" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.IsTrue(JsonDocument.Parse(Text(result)).RootElement.GetProperty("reusedExisting").GetBoolean());
    }

    [TestMethod]
    [DataRow(null, "Pass scope 'anonymous' to create one")]
    [DataRow("organization", "has no organization")]
    public async Task A_personal_account_needs_anonymous_asked_for_explicitly(string? scope, string message)
    {
        await using var factory = SignedIn();

        var result = await CallAsync(factory, new() { ["account"] = "personal", ["path"] = "/a.txt", ["scope"] = scope });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), message);
        Assert.IsEmpty(factory.Graph.Requests);
    }

    [TestMethod]
    public async Task A_personal_sign_in_counts_even_when_the_tenant_is_common()
    {
        await using var factory = SignedIn();
        factory.Settings["OneDrive:Accounts:marimer:Tenant"] = "common";
        factory.Tokens.States["marimer"] = new SignInState(true, "someone@outlook.com", SignInState.MsaTenantId);

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/a.txt" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "is a personal account");
    }

    [TestMethod]
    public async Task An_anonymous_edit_link_with_expiry_warns_about_editing()
    {
        await using var factory = SignedIn();
        factory.Graph.On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json("""
            {"id":"p2","expirationDateTime":"2027-01-01T00:00:00Z","link":{"type":"edit","scope":"anonymous","webUrl":"https://1drv.ms/x"}}
            """, HttpStatusCode.Created));
        Item(factory, "me/drive/root:/a.txt:");

        var result = await CallAsync(factory, new()
        {
            ["account"] = "personal", ["path"] = "/a.txt", ["scope"] = "anonymous", ["type"] = "edit", ["expiresInDays"] = 7,
        });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var body = CreateLinkBody(factory);
        Assert.AreEqual("edit", body.GetProperty("type").GetString());
        Assert.AreEqual("anonymous", body.GetProperty("scope").GetString());
        StringAssert.Contains(Text(result), "can change or delete the item");
    }

    [TestMethod]
    [DataRow("th-TH")]
    [DataRow("fi-FI")]
    [DataRow("ar-SA")]
    public void The_expiry_is_formatted_the_same_in_every_culture(string culture)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var at = new DateTimeOffset(2027, 3, 4, 5, 6, 7, TimeSpan.FromHours(-6));
            Assert.AreEqual("2027-03-04T11:06:07Z", OneDriveMcp.Tools.SharingTools.Iso(at));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [TestMethod]
    public async Task A_reused_link_gets_the_requested_expiry_once_confirmed()
    {
        await using var factory = SignedIn();
        var patched = false;
        factory.Graph
            .On(HttpMethod.Patch, "me/drive/items/I1/permissions/perm1", _ =>
            {
                patched = true;
                return FakeGraphHandler.Json("""{"id":"perm1"}""");
            })
            .On(HttpMethod.Get, "me/drive/items/I1/permissions/perm1", _ => FakeGraphHandler.Json(patched
                ? $$"""{"id":"perm1","expirationDateTime":"{{OneDriveMcp.Tools.SharingTools.Iso(DateTimeOffset.UtcNow.AddDays(7))}}"}"""
                : """{"id":"perm1"}"""))
            .On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.OK));
        Item(factory, "me/drive/root:/a.txt:", permissions: """{"value":[{"id":"perm1"}]}""");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/a.txt", ["expiresInDays"] = 7 });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var link = JsonDocument.Parse(Text(result)).RootElement.GetProperty("link");
        Assert.AreEqual("https://example.sharepoint.com/:t:/x", link.GetProperty("url").GetString());
        Assert.IsTrue(link.TryGetProperty("expires", out _));
    }

    [TestMethod]
    public async Task A_patch_that_changes_nothing_is_reported_as_a_failure()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Patch, "/permissions/perm1", _ => FakeGraphHandler.Json("""{"id":"perm1"}"""))
            .On(HttpMethod.Get, "me/drive/items/I1/permissions/perm1", _ => FakeGraphHandler.Json("""{"id":"perm1"}"""))
            .On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.OK));
        Item(factory, "me/drive/root:/a.txt:", permissions: """{"value":[{"id":"perm1"}]}""");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/a.txt", ["expiresInDays"] = 7 });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "kept no expiry");
        StringAssert.Contains(Text(result), "still active: https://example.sharepoint.com/:t:/x");
    }

    [TestMethod]
    public async Task A_refused_patch_is_reported_naming_the_live_link()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Patch, "/permissions/perm1", _ =>
                FakeGraphHandler.Json("""{"error":{"code":"notAllowed","message":"no expiry here"}}""", HttpStatusCode.BadRequest))
            .On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.OK));
        Item(factory, "me/drive/root:/a.txt:", permissions: """{"value":[{"id":"perm1"}]}""");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/a.txt", ["expiresInDays"] = 7 });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "with no expiry");
        StringAssert.Contains(Text(result), "notAllowed");
        StringAssert.Contains(Text(result), "still active: https://example.sharepoint.com/:t:/x");
    }

    [TestMethod]
    public async Task A_link_created_by_someone_else_meanwhile_counts_as_reused()
    {
        await using var factory = SignedIn();
        // The listing ran before the other caller's link existed, so its ID is unknown, but Graph says 200.
        factory.Graph.On(HttpMethod.Post, "/createLink", _ => FakeGraphHandler.Json(Created, HttpStatusCode.OK));
        Item(factory, "me/drive/root:/a.txt:");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/a.txt" });

        Assert.IsTrue(JsonDocument.Parse(Text(result)).RootElement.GetProperty("reusedExisting").GetBoolean());
    }

    [TestMethod]
    public async Task The_root_is_refused_by_item_id_too()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/items/ROOT", """{"id":"ROOT","name":"root","root":{},"folder":{}}""");

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["itemId"] = "ROOT" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "not the whole drive");
        Assert.IsFalse(factory.Graph.Requests.Any(r => r.Url.Contains("createLink")));
    }

    [TestMethod]
    [DataRow("type", "share", "'type' must be")]
    [DataRow("scope", "users", "'scope' must be")]
    [DataRow("expiresInDays", 0, "'expiresInDays'")]
    [DataRow("expiresInDays", 400, "'expiresInDays'")]
    [DataRow("path", "/", "not the whole drive")]
    public async Task Bad_arguments_are_refused(string key, object value, string message)
    {
        await using var factory = SignedIn();
        var args = new Dictionary<string, object?> { ["account"] = "marimer", ["path"] = "/a.txt", [key] = value };

        var result = await CallAsync(factory, args);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), message);
        Assert.IsEmpty(factory.Graph.Requests);
    }

    [TestMethod]
    public async Task Sharing_is_marked_open_world()
    {
        await using var factory = SignedIn();
        await using var client = await factory.CreateMcpClientAsync();

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "create_sharing_link");

        Assert.IsTrue(tool.ProtocolTool.Annotations?.OpenWorldHint);
        Assert.IsFalse(tool.ProtocolTool.Annotations?.IdempotentHint, "repeating with expiresInDays moves the expiry");
        Assert.IsFalse(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.IsFalse(tool.ProtocolTool.Annotations?.DestructiveHint);
    }

    [TestMethod]
    [DataRow("consumers", "personal")]
    [DataRow("9188040d-6c67-4c5b-b112-36a304b66dad", "personal")]
    public void The_personal_tenant_id_counts_as_personal(string tenant, string kind)
    {
        var options = new OneDriveMcp.Accounts.OneDriveOptions();
        options.Accounts["a"] = new AccountOptions { Tenant = tenant };
        Assert.AreEqual(kind, new AccountResolver(Microsoft.Extensions.Options.Options.Create(options)).KindOf("a"));
    }
}
