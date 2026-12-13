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
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com");
        factory.Tokens.States["marimer"] = new SignInState(true, "someone@example.com");
        return factory;
    }

    private static async Task<CallToolResult> CallAsync(TestServerFactory factory, Dictionary<string, object?> args)
    {
        await using var client = await factory.CreateMcpClientAsync();
        return await client.CallToolAsync("create_sharing_link", args);
    }

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    [TestMethod]
    public async Task A_work_account_defaults_to_an_organization_view_link()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root:/Docs/a.txt:/createLink", Created, HttpStatusCode.Created);

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["path"] = "/Docs/a.txt" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var body = JsonDocument.Parse(factory.Graph.Requests.Single().BodyText).RootElement;
        Assert.AreEqual("view", body.GetProperty("type").GetString());
        Assert.AreEqual("organization", body.GetProperty("scope").GetString());
        Assert.IsFalse(body.TryGetProperty("expirationDateTime", out _));

        var json = JsonDocument.Parse(Text(result)).RootElement;
        Assert.AreEqual("https://example.sharepoint.com/:t:/x", json.GetProperty("link").GetProperty("url").GetString());
        Assert.IsFalse(json.GetProperty("reusedExisting").GetBoolean());
    }

    [TestMethod]
    public async Task An_existing_link_is_reported_as_reused()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("/createLink", Created, HttpStatusCode.OK);

        var result = await CallAsync(factory, new() { ["account"] = "marimer", ["itemId"] = "X1" });

        Assert.IsTrue(JsonDocument.Parse(Text(result)).RootElement.GetProperty("reusedExisting").GetBoolean());
        StringAssert.Contains(factory.Graph.Requests.Single().Url, "me/drive/items/X1/createLink");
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
    public async Task An_anonymous_edit_link_with_expiry()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("/createLink", """
            {"id":"p2","expirationDateTime":"2027-01-01T00:00:00Z","link":{"type":"edit","scope":"anonymous","webUrl":"https://1drv.ms/x"}}
            """, HttpStatusCode.Created);

        var result = await CallAsync(factory, new()
        {
            ["account"] = "personal", ["path"] = "/a.txt", ["scope"] = "anonymous", ["type"] = "edit", ["expiresInDays"] = 7,
        });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var body = JsonDocument.Parse(factory.Graph.Requests.Single().BodyText).RootElement;
        Assert.AreEqual("edit", body.GetProperty("type").GetString());
        Assert.AreEqual("anonymous", body.GetProperty("scope").GetString());
        var expires = DateTimeOffset.Parse(body.GetProperty("expirationDateTime").GetString()!);
        Assert.IsTrue(Math.Abs((expires - DateTimeOffset.UtcNow.AddDays(7)).TotalMinutes) < 5);
        StringAssert.Contains(Text(result), "\"expires\":\"2027-01-01T00:00:00+00:00\"");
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
        Assert.IsFalse(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.IsFalse(tool.ProtocolTool.Annotations?.DestructiveHint);
    }
}
