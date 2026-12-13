using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class ServerTests
{
    private const string InitializeRequest =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""";

    [TestMethod]
    public async Task Healthz_needs_no_key()
    {
        await using var factory = new TestServerFactory();
        var response = await factory.CreateClient().GetAsync("/healthz");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("Authorization", "Bearer wrong-key-0123456789abcdef0123456789")]
    [DataRow("X-Api-Key", "wrong-key-0123456789abcdef0123456789")]
    public async Task Mcp_rejects_a_missing_or_wrong_key(string? header, string? value)
    {
        await using var factory = new TestServerFactory();
        var request = NewInitialize();
        if (header is not null)
            request.Headers.TryAddWithoutValidation(header, value);

        var response = await factory.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Mcp_accepts_the_key_as_X_Api_Key()
    {
        await using var factory = new TestServerFactory();
        var request = NewInitialize();
        request.Headers.Add("X-Api-Key", TestServerFactory.ApiKey);

        var response = await factory.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task Mcp_without_a_key_works_when_keys_are_turned_off()
    {
        await using var factory = new TestServerFactory();
        factory.Settings["Mcp:RequireApiKey"] = "false";
        factory.Settings.Remove("Mcp:ApiKeys:0");

        var response = await factory.CreateClient().SendAsync(NewInitialize());

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public void Startup_fails_when_keys_are_required_but_none_are_configured()
    {
        using var factory = new TestServerFactory();
        factory.Settings.Remove("Mcp:ApiKeys:0");

        var ex = Assert.ThrowsExactly<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Mcp:ApiKeys");
    }

    [TestMethod]
    public async Task List_accounts_is_a_read_only_tool()
    {
        await using var factory = new TestServerFactory();
        await using var client = await factory.CreateMcpClientAsync();

        var tools = await client.ListToolsAsync();
        var tool = tools.Single(t => t.Name == "list_accounts");

        Assert.IsTrue(tool.ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.IsFalse(tool.ProtocolTool.Annotations?.DestructiveHint);
    }

    [TestMethod]
    public async Task List_accounts_reports_kind_and_sign_in_state()
    {
        await using var factory = new TestServerFactory();
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com");
        await using var client = await factory.CreateMcpClientAsync();

        var result = await client.CallToolAsync("list_accounts");

        Assert.IsFalse(result.IsError ?? false);
        var json = JsonDocument.Parse(((TextContentBlock)result.Content.Single()).Text).RootElement;
        var accounts = json.GetProperty("accounts").EnumerateArray().ToList();
        Assert.HasCount(2, accounts);

        var marimer = accounts[0];
        Assert.AreEqual("marimer", marimer.GetProperty("name").GetString());
        Assert.AreEqual("work", marimer.GetProperty("kind").GetString());
        Assert.IsFalse(marimer.GetProperty("signedIn").GetBoolean());
        Assert.IsFalse(marimer.TryGetProperty("username", out _));

        var personal = accounts[1];
        Assert.AreEqual("personal", personal.GetProperty("kind").GetString());
        Assert.IsTrue(personal.GetProperty("signedIn").GetBoolean());
        Assert.AreEqual("someone@outlook.com", personal.GetProperty("username").GetString());
    }

    private static HttpRequestMessage NewInitialize()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(InitializeRequest, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }
}
