using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;
using OneDriveMcp.Attachments;

namespace OneDriveMcp.Tests;

/// <summary>Retry safety, upload session recovery, copy monitor and error wording.</summary>
[TestClass]
public sealed class ReviewFixTests
{
    private static TestServerFactory SignedIn()
    {
        var factory = new TestServerFactory();
        factory.Tokens.States["personal"] = new SignInState(true, "someone@outlook.com");
        return factory;
    }

    private static async Task<CallToolResult> CallAsync(TestServerFactory factory, string tool, Dictionary<string, object?> args)
    {
        args.TryAdd("account", "personal");
        await using var client = await factory.CreateMcpClientAsync();
        return await client.CallToolAsync(tool, args);
    }

    private static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

    private static HttpResponseMessage Status(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status);
        if (retryAfter is { } wait)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
        return response;
    }

    private static async Task<string> StageAsync(TestServerFactory factory, byte[] bytes)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestServerFactory.ApiKey);
        var response = await client.PostAsync("/attachments", AttachmentTests.Form("big.bin", bytes));
        return (await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>())!.AttachmentId;
    }

    [TestMethod]
    public async Task A_gateway_timeout_on_a_create_is_not_retried()
    {
        await using var factory = SignedIn();
        factory.Graph.On(HttpMethod.Post, "me/drive/root/children", _ => Status(HttpStatusCode.GatewayTimeout));

        var result = await CallAsync(factory, "create_folder", new() { ["path"] = "/A" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "check whether it happened");
        Assert.AreEqual(1, factory.Graph.Requests.Count(r => r.Method == "POST"));
    }

    [TestMethod]
    public async Task A_gateway_timeout_on_a_read_is_retried()
    {
        await using var factory = SignedIn();
        var calls = 0;
        factory.Graph.On("me/drive/root/children", _ => ++calls == 1
            ? Status(HttpStatusCode.GatewayTimeout)
            : FakeGraphHandler.Json("""{"value":[]}"""));

        var result = await CallAsync(factory, "list_folder", new());

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task Throttling_on_a_create_is_retried()
    {
        await using var factory = SignedIn();
        var posts = 0;
        factory.Graph.On(HttpMethod.Post, "me/drive/root/children", _ => ++posts == 1
            ? Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(1))
            : FakeGraphHandler.Json("""{"id":"A","name":"A","folder":{}}""", HttpStatusCode.Created));

        var result = await CallAsync(factory, "create_folder", new() { ["path"] = "/A" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.AreEqual(2, posts);
    }

    [TestMethod]
    public async Task Create_folder_accepts_a_folder_created_meanwhile()
    {
        await using var factory = SignedIn();
        var gets = 0;
        factory.Graph
            .On(HttpMethod.Post, "me/drive/root/children", _ => FakeGraphHandler.Json(
                """{"error":{"code":"nameAlreadyExists","message":"exists"}}""", HttpStatusCode.Conflict))
            .On(HttpMethod.Get, "me/drive/root:/A:", _ => ++gets == 1
                ? FakeGraphHandler.NotFound()
                : FakeGraphHandler.Json("""{"id":"A","name":"A","folder":{}}"""));

        var result = await CallAsync(factory, "create_folder", new() { ["path"] = "/A" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        StringAssert.Contains(Text(result), "\"created\":[]");
    }

    [TestMethod]
    public async Task A_failed_chunk_resumes_where_the_session_says()
    {
        await using var factory = SignedIn();
        factory.Settings["Upload:SimpleUploadMaxBytes"] = "4";
        factory.Settings["Upload:ChunkBytes"] = "327680";
        var puts = 0;
        factory.Graph
            .OnJson("createUploadSession", """{"uploadUrl":"https://upload.example.com/s/3"}""")
            .On(HttpMethod.Get, "upload.example.com/s/3", _ => FakeGraphHandler.Json("""{"nextExpectedRanges":["327680-"]}"""))
            // The first chunk lands but its response is lost as a 502.
            .On(HttpMethod.Put, "upload.example.com/s/3", _ => ++puts == 1
                ? Status(HttpStatusCode.BadGateway)
                : FakeGraphHandler.Json("""{"id":"B","name":"big.bin","file":{}}""", HttpStatusCode.Created));

        var id = await StageAsync(factory, new byte[400_000]);
        var result = await CallAsync(factory, "upload_file", new() { ["files"] = new[] { new { attachmentId = id } } });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var ranges = factory.Graph.Requests.Where(r => r.Method == "PUT").Select(r => r.ContentRange).ToList();
        CollectionAssert.AreEqual(new[] { "bytes 0-327679/400000", "bytes 327680-399999/400000" }, ranges);
    }

    [TestMethod]
    public async Task A_long_retry_after_on_a_chunk_fails_instead_of_waiting()
    {
        await using var factory = SignedIn();
        factory.Settings["Upload:SimpleUploadMaxBytes"] = "4";
        factory.Settings["Upload:ChunkBytes"] = "327680";
        factory.Graph
            .OnJson("createUploadSession", """{"uploadUrl":"https://upload.example.com/s/4"}""")
            .On(HttpMethod.Put, "upload.example.com/s/4", _ => Status(HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(30)))
            .On(HttpMethod.Delete, "upload.example.com/s/4", _ => Status(HttpStatusCode.NoContent));

        var id = await StageAsync(factory, new byte[10]);
        var result = await CallAsync(factory, "upload_file", new() { ["files"] = new[] { new { attachmentId = id } } });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "Try again in 1800 seconds");
        Assert.AreEqual(1, factory.Graph.Requests.Count(r => r.Method == "PUT"));
        Assert.AreEqual(1, factory.Graph.Requests.Count(r => r.Method == "DELETE"));
    }

    [TestMethod]
    public async Task The_same_attachment_twice_is_refused_up_front()
    {
        await using var factory = SignedIn();
        var id = await StageAsync(factory, [1, 2, 3]);

        var result = await CallAsync(factory, "upload_file", new()
        {
            ["files"] = new object[] { new { attachmentId = id }, new { attachmentId = id, name = "b.bin" } },
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "appears more than once");
        Assert.IsEmpty(factory.Graph.Requests);
    }

    [TestMethod]
    public async Task A_network_failure_after_an_upload_still_reports_what_was_uploaded()
    {
        await using var factory = SignedIn();
        factory.Graph
            .OnJson("me/drive/root:/a.txt:/content", """{"id":"A","name":"a.txt","file":{}}""", HttpStatusCode.Created)
            .On("me/drive/root:/b.txt:/content", _ => throw new HttpRequestException("connection reset"));

        var result = await CallAsync(factory, "upload_file", new()
        {
            ["files"] = new object[]
            {
                new { name = "a.txt", base64Content = "aGk=" },
                new { name = "b.txt", base64Content = "aGk=" },
            },
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "Uploaded a.txt, then b.txt failed");
        StringAssert.Contains(Text(result), "connection reset");
    }

    [TestMethod]
    public async Task Copy_follows_a_relative_monitor_redirect()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Post, "/copy", _ =>
            {
                var accepted = Status(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri("https://monitor.example.com/op/5");
                return accepted;
            })
            .On("monitor.example.com/op/5", _ =>
            {
                var done = Status(HttpStatusCode.SeeOther);
                done.Headers.Location = new Uri("/drives/d/items/NEW1", UriKind.Relative);
                return done;
            })
            .OnJson("me/drive/items/NEW1", """{"id":"NEW1","name":"b.txt","file":{}}""")
            .OnJson("me/drive/root:/a.txt:?", """{"id":"S","name":"a.txt","file":{},"parentReference":{"id":"P"}}""");

        var result = await CallAsync(factory, "copy_item", new() { ["path"] = "/a.txt", ["newName"] = "b.txt" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        StringAssert.Contains(Text(result), "\"id\":\"NEW1\"");
    }

    [TestMethod]
    public async Task Copy_finds_the_copy_by_name_when_the_monitor_gives_no_id()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Post, "/copy", _ =>
            {
                var accepted = Status(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri("https://monitor.example.com/op/6");
                return accepted;
            })
            .OnJson("monitor.example.com/op/6", """{"status":"completed"}""")
            .OnJson("me/drive/items/P:/b.txt:", """{"id":"NEW2","name":"b.txt","file":{}}""")
            .OnJson("me/drive/root:/a.txt:?", """{"id":"S","name":"a.txt","file":{},"parentReference":{"id":"P"}}""");

        var result = await CallAsync(factory, "copy_item", new() { ["path"] = "/a.txt", ["newName"] = "b.txt" });

        Assert.IsFalse(result.IsError ?? false, Text(result));
        StringAssert.Contains(Text(result), "\"id\":\"NEW2\"");
    }

    [TestMethod]
    public async Task A_move_conflict_names_the_destination_folder()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Patch, "/a.txt:", _ => FakeGraphHandler.Json(
                """{"error":{"code":"nameAlreadyExists","message":"exists"}}""", HttpStatusCode.Conflict))
            .OnJson("me/drive/root:/Dest:?", """{"id":"D","name":"Dest","folder":{}}""");

        var moved = await CallAsync(factory, "move_item", new() { ["path"] = "/a.txt", ["destinationFolder"] = "/Dest" });
        var renamed = await CallAsync(factory, "move_item", new() { ["path"] = "/Docs/a.txt", ["newName"] = "b.txt" });

        StringAssert.Contains(Text(moved), "already exists in '/Dest'");
        StringAssert.Contains(Text(renamed), "already exists in '/Docs'");
    }

    [TestMethod]
    public async Task Other_conflicts_are_not_called_name_clashes()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root:/a.txt:/content", """{"error":{"code":"resourceModified","message":"etag mismatch"}}""",
            HttpStatusCode.Conflict);

        var result = await CallAsync(factory, "write_text_file", new() { ["path"] = "/a.txt", ["content"] = "x" });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "resourceModified");
        Assert.IsFalse(Text(result).Contains("already exists", StringComparison.Ordinal));
    }
}
