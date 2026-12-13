using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Tests;

/// <summary>download_file's stash and inline modes, in the shapes RockBot's attachment gateway reads.</summary>
[TestClass]
public sealed class DownloadModeTests
{
    private static TestServerFactory SignedIn()
    {
        var factory = new TestServerFactory();
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com", SignInState.MsaTenantId);
        return factory;
    }

    /// <summary>A file of <paramref name="size"/> bytes served through Graph's redirect, as live.</summary>
    private static byte[] ServeFile(TestServerFactory factory, int size, string name = "big file.mp4", string mime = "video/mp4")
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        factory.Graph
            .On("me/drive/items/V1/content", _ =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://download.example.com/v1");
                return redirect;
            })
            .On("download.example.com/v1", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) })
            .OnJson("me/drive/items/V1", $$$"""
                {"id":"V1","name":"{{{name}}}","size":{{{size}}},"file":{"mimeType":"{{{mime}}}"},"parentReference":{"path":"/drive/root:/Videos"}}
                """);
        return bytes;
    }

    private static async Task<CallToolResult> DownloadAsync(TestServerFactory factory, string? mode)
    {
        await using var client = await factory.CreateMcpClientAsync();
        var args = new Dictionary<string, object?> { ["account"] = "personal", ["itemId"] = "V1" };
        if (mode is not null)
            args["mode"] = mode;
        return await client.CallToolAsync("download_file", args);
    }

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private static HttpClient AttachmentClient(TestServerFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestServerFactory.ApiKey);
        return client;
    }

    [TestMethod]
    public async Task Stash_stages_a_file_over_the_inline_limit_for_the_gateway_to_fetch()
    {
        await using var factory = SignedIn();
        factory.Settings["Download:InlineMaxBytes"] = "1000";
        var bytes = ServeFile(factory, 50_000);

        var result = await DownloadAsync(factory, "stash");

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.HasCount(1, result.Content, "no embedded copy alongside the stash");
        var json = JsonDocument.Parse(Text(result)).RootElement;
        Assert.AreEqual("big file.mp4", json.GetProperty("name").GetString());
        Assert.AreEqual("video/mp4", json.GetProperty("mimeType").GetString());
        Assert.AreEqual(50_000, json.GetProperty("size").GetInt64());
        var id = json.GetProperty("attachmentId").GetString();

        // What RockBot's gateway does next: GET, name from Content-Disposition, then DELETE.
        var http = AttachmentClient(factory);
        var fetched = await http.GetAsync($"/attachments/{id}");
        CollectionAssert.AreEqual(bytes, await fetched.Content.ReadAsByteArrayAsync());
        Assert.AreEqual("big file.mp4", fetched.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.AreEqual("video/mp4", fetched.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(HttpStatusCode.NoContent, (await http.DeleteAsync($"/attachments/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task Stash_refuses_a_file_over_the_staging_limit_without_fetching_it()
    {
        await using var factory = SignedIn();
        factory.Settings["Attachments:MaxFileBytes"] = "1000";
        factory.Settings["Attachments:MaxTotalBytes"] = "1000";
        ServeFile(factory, 5000);

        var result = await DownloadAsync(factory, "stash");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "over the 1,000-byte staging limit");
        Assert.IsFalse(factory.Graph.Requests.Any(r => r.Url.Contains("/content")));
    }

    [TestMethod]
    public async Task Stash_reports_a_full_staging_area()
    {
        await using var factory = SignedIn();
        factory.Settings["Attachments:MaxFileBytes"] = "6000";
        factory.Settings["Attachments:MaxTotalBytes"] = "8000";
        ServeFile(factory, 5000);

        var first = await DownloadAsync(factory, "stash");
        var second = await DownloadAsync(factory, "stash");

        Assert.IsFalse(first.IsError ?? false, Text(first));
        Assert.IsTrue(second.IsError);
        StringAssert.Contains(Text(second), "staging area is full");
    }

    [TestMethod]
    public async Task Inline_returns_base64_content_in_json()
    {
        await using var factory = SignedIn();
        var bytes = ServeFile(factory, 300, name: "a.png", mime: "image/png");

        var result = await DownloadAsync(factory, "inline");

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var json = JsonDocument.Parse(Text(result)).RootElement;
        CollectionAssert.AreEqual(bytes, Convert.FromBase64String(json.GetProperty("base64Content").GetString()!));
        Assert.AreEqual("a.png", json.GetProperty("name").GetString());
        Assert.AreEqual("image/png", json.GetProperty("mimeType").GetString());
    }

    [TestMethod]
    public async Task Inline_keeps_the_inline_limit()
    {
        await using var factory = SignedIn();
        factory.Settings["Download:InlineMaxBytes"] = "100";
        ServeFile(factory, 300);

        var result = await DownloadAsync(factory, "inline");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "for mode 'inline'");
    }

    [TestMethod]
    public async Task The_default_is_still_an_embedded_file()
    {
        await using var factory = SignedIn();
        ServeFile(factory, 100);

        var result = await DownloadAsync(factory, null);

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.IsInstanceOfType<EmbeddedResourceBlock>(result.Content[1]);
    }

    [TestMethod]
    [DataRow("save", "handled by the host")]
    [DataRow("zip", "'mode' must be")]
    public async Task Unsupported_modes_are_refused_before_anything_is_fetched(string mode, string message)
    {
        await using var factory = SignedIn();
        ServeFile(factory, 100);

        var result = await DownloadAsync(factory, mode);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), message);
        Assert.IsEmpty(factory.Graph.Requests);
    }
}
