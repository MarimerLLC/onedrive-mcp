using System.Net;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class ToolTests
{
    private const string Pdf =
        """{"id":"P1","name":"a.pdf","size":4,"file":{"mimeType":"application/pdf"},"parentReference":{"path":"/drive/root:/Docs"}}""";

    private static TestServerFactory SignedIn()
    {
        var factory = new TestServerFactory();
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com");
        return factory;
    }

    private static async Task<CallToolResult> CallAsync(TestServerFactory factory, string tool, Dictionary<string, object?> args)
    {
        await using var client = await factory.CreateMcpClientAsync();
        return await client.CallToolAsync(tool, args);
    }

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    [TestMethod]
    public async Task List_folder_lists_the_root_folders_first_with_the_accounts_token()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root/children?$top=100", """
            {"value":[
              {"id":"F1","name":"b.txt","size":3,"file":{"mimeType":"text/plain"},"parentReference":{"path":"/drive/root:"}},
              {"id":"D1","name":"Docs","folder":{"childCount":2},"parentReference":{"path":"/drive/root:"}}],
             "@odata.nextLink":"https://graph.microsoft.com/v1.0/me/drive/root/children?$skiptoken=X"}
            """);

        var result = await CallAsync(factory, "list_folder", new() { ["account"] = "personal" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var json = JsonDocument.Parse(Text(result)).RootElement;
        var items = json.GetProperty("items").EnumerateArray().ToList();
        Assert.AreEqual("Docs", items[0].GetProperty("name").GetString());
        Assert.AreEqual("folder", items[0].GetProperty("kind").GetString());
        Assert.AreEqual(2, items[0].GetProperty("childCount").GetInt32());
        Assert.AreEqual("/b.txt", items[1].GetProperty("path").GetString());
        Assert.IsTrue(json.TryGetProperty("nextPageToken", out _));
        Assert.AreEqual("Bearer token-for-personal", factory.Graph.Requests.Single().Authorization);
    }

    [TestMethod]
    public async Task List_folder_follows_a_page_token()
    {
        await using var factory = SignedIn();
        factory.Graph
            .OnJson("$skiptoken=X", """{"value":[{"id":"F2","name":"c.txt","file":{}}]}""")
            .OnJson("me/drive/root:/Docs:/children", """
                {"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/drive/root:/Docs:/children?$skiptoken=X"}
                """);

        var first = await CallAsync(factory, "list_folder", new() { ["account"] = "personal", ["path"] = "Docs" });
        var token = JsonDocument.Parse(Text(first)).RootElement.GetProperty("nextPageToken").GetString();
        var second = await CallAsync(factory, "list_folder", new() { ["account"] = "personal", ["pageToken"] = token });

        var json = JsonDocument.Parse(Text(second)).RootElement;
        Assert.AreEqual("c.txt", json.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.IsFalse(json.TryGetProperty("nextPageToken", out _));
    }

    [TestMethod]
    public async Task Get_item_reports_a_missing_path_as_an_error()
    {
        await using var factory = SignedIn();

        var result = await CallAsync(factory, "get_item", new() { ["account"] = "personal", ["path"] = "/Nope" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "Nothing found at '/Nope' in account 'personal'");
    }

    [TestMethod]
    public async Task An_account_that_is_not_signed_in_names_the_signin_command()
    {
        await using var factory = SignedIn();

        var result = await CallAsync(factory, "list_folder", new() { ["account"] = "marimer" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "onedrive-mcp signin marimer");
        Assert.IsEmpty(factory.Graph.Requests);
    }

    [TestMethod]
    public async Task Download_returns_an_embedded_blob_fetched_without_the_token()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On("me/drive/items/P1/content", _ =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://download.example.com/blob/abc");
                return redirect;
            })
            .On("download.example.com/blob/abc", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("%PDF"u8.ToArray()),
            })
            .OnJson("me/drive/root:/Docs/a.pdf:", Pdf);

        var result = await CallAsync(factory, "download_file", new() { ["account"] = "personal", ["path"] = "/Docs/a.pdf" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var blob = (BlobResourceContents)((EmbeddedResourceBlock)result.Content[1]).Resource;
        CollectionAssert.AreEqual("%PDF"u8.ToArray(), blob.DecodedData.ToArray());
        Assert.AreEqual("application/pdf", blob.MimeType);
        Assert.AreEqual("onedrive://personal/items/P1/a.pdf", blob.Uri);
        StringAssert.Contains(Text(result), "\"path\":\"/Docs/a.pdf\"");

        var download = factory.Graph.Requests.Single(r => r.Url.StartsWith("https://download.example.com"));
        Assert.IsNull(download.Authorization);
    }

    [TestMethod]
    public async Task Download_refuses_a_file_over_the_limit_before_fetching_it()
    {
        await using var factory = SignedIn();
        factory.Settings["Download:InlineMaxBytes"] = "3";
        factory.Graph.OnJson("me/drive/items/P1", Pdf);

        var result = await CallAsync(factory, "download_file", new() { ["account"] = "personal", ["itemId"] = "P1" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "over the 3-byte limit for mode 'file'");
        StringAssert.Contains(Text(result), "Use mode 'stash'");
        Assert.IsFalse(factory.Graph.Requests.Any(r => r.Url.Contains("/content")));
    }

    [TestMethod]
    public async Task Download_stops_when_more_bytes_arrive_than_allowed()
    {
        await using var factory = SignedIn();
        factory.Settings["Download:InlineMaxBytes"] = "10";
        factory.Graph
            .On("me/drive/items/P1/content", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[100])),
            })
            .OnJson("me/drive/items/P1", Pdf);

        var result = await CallAsync(factory, "download_file", new() { ["account"] = "personal", ["itemId"] = "P1" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "over the 10-byte limit");
    }

    [TestMethod]
    public async Task Read_text_file_returns_text_and_refuses_binary()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On("me/drive/items/T1/content", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("# Notes\nhello"u8.ToArray()),
            })
            .OnJson("me/drive/items/T1", """{"id":"T1","name":"notes.md","size":13,"file":{}}""")
            .OnJson("me/drive/items/P1", Pdf);

        var text = await CallAsync(factory, "read_text_file", new() { ["account"] = "personal", ["itemId"] = "T1" });
        var pdf = await CallAsync(factory, "read_text_file", new() { ["account"] = "personal", ["itemId"] = "P1" });

        Assert.AreEqual("# Notes\nhello", Text(text));
        Assert.IsTrue(pdf.IsError);
        StringAssert.Contains(Text(pdf), "Use download_file");
    }

    [TestMethod]
    public async Task Throttled_calls_are_retried()
    {
        await using var factory = SignedIn();
        var calls = 0;
        factory.Graph.On("me/drive/root/children", _ =>
        {
            if (++calls < 3)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return throttled;
            }
            return FakeGraphHandler.Json("""{"value":[]}""");
        });

        var result = await CallAsync(factory, "list_folder", new() { ["account"] = "personal" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    public async Task Persistent_throttling_says_when_to_try_again()
    {
        await using var factory = SignedIn();
        factory.Graph.On("me/drive/root/children", _ =>
        {
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return throttled;
        });

        var result = await CallAsync(factory, "list_folder", new() { ["account"] = "personal" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "Try again in 5 seconds");
        Assert.HasCount(4, factory.Graph.Requests);
    }

    [TestMethod]
    public async Task Search_escapes_the_query()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("search(q=", """{"value":[{"id":"S1","name":"o'brien.txt","file":{}}]}""");

        var result = await CallAsync(factory, "search", new() { ["account"] = "personal", ["query"] = "o'brien & co" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var url = factory.Graph.Requests.Single().Url;
        StringAssert.Contains(url, "search(q='o''brien & co')");
    }

    [TestMethod]
    public async Task Read_tools_are_annotated_read_only()
    {
        await using var factory = SignedIn();
        await using var client = await factory.CreateMcpClientAsync();

        var tools = await client.ListToolsAsync();

        foreach (var name in new[] { "list_folder", "get_item", "search", "read_text_file", "download_file" })
        {
            var tool = tools.Single(t => t.Name == name);
            Assert.IsTrue(tool.ProtocolTool.Annotations?.ReadOnlyHint, name);
            Assert.IsFalse(tool.ProtocolTool.Annotations?.DestructiveHint, name);
        }
    }
}
