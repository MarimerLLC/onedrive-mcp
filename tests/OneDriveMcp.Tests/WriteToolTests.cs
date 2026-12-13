using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OneDriveMcp.Accounts;
using OneDriveMcp.Attachments;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class WriteToolTests
{
    private const string Uploaded = """{"id":"U1","name":"a.txt","size":5,"file":{"mimeType":"text/plain"},"parentReference":{"path":"/drive/root:/Docs"}}""";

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

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] values)
    {
        var args = new Dictionary<string, object?> { ["account"] = "personal" };
        foreach (var (key, value) in values)
            args[key] = value;
        return args;
    }

    private static async Task<string> StageAsync(TestServerFactory factory, string name, byte[] bytes)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestServerFactory.ApiKey);
        var response = await client.PostAsync("/attachments", AttachmentTests.Form(name, bytes));
        return (await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>())!.AttachmentId;
    }

    [TestMethod]
    public async Task Small_base64_files_go_up_in_one_put()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root:/Docs/a.txt:/content?@microsoft.graph.conflictBehavior=fail", Uploaded, HttpStatusCode.Created);

        var result = await CallAsync(factory, "upload_file", Args(
            ("folder", "/Docs"),
            ("files", new[] { new { name = "a.txt", base64Content = Convert.ToBase64String("hello"u8.ToArray()) } })));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var put = factory.Graph.Requests.Single();
        Assert.AreEqual("PUT", put.Method);
        Assert.AreEqual("hello", put.BodyText);
        StringAssert.Contains(Text(result), "\"path\":\"/Docs/a.txt\"");
    }

    [TestMethod]
    public async Task Large_staged_files_use_an_upload_session_without_the_token()
    {
        await using var factory = SignedIn();
        factory.Settings["Upload:SimpleUploadMaxBytes"] = "4";
        factory.Settings["Upload:ChunkBytes"] = "327680";
        var bytes = new byte[400_000];
        Random.Shared.NextBytes(bytes);
        var chunks = 0;
        factory.Graph
            .OnJson("me/drive/root:/big.bin:/createUploadSession", """{"uploadUrl":"https://upload.example.com/session/1"}""")
            .On(HttpMethod.Put, "upload.example.com/session/1", _ => ++chunks == 1
                ? FakeGraphHandler.Json("""{"nextExpectedRanges":["327680-"]}""", HttpStatusCode.Accepted)
                : FakeGraphHandler.Json("""{"id":"B1","name":"big.bin","size":400000,"file":{}}""", HttpStatusCode.Created));

        var id = await StageAsync(factory, "big.bin", bytes);
        var result = await CallAsync(factory, "upload_file", Args(("files", new[] { new { attachmentId = id } })));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var puts = factory.Graph.Requests.Where(r => r.Method == "PUT").ToList();
        Assert.HasCount(2, puts);
        Assert.AreEqual("bytes 0-327679/400000", puts[0].ContentRange);
        Assert.AreEqual("bytes 327680-399999/400000", puts[1].ContentRange);
        Assert.IsTrue(puts.All(p => p.Authorization is null));
        CollectionAssert.AreEqual(bytes, puts[0].Body!.Concat(puts[1].Body!).ToArray());
        StringAssert.Contains(factory.Graph.Requests[0].BodyText, "\"@microsoft.graph.conflictBehavior\":\"fail\"");

        // The staged file is used up.
        var again = await CallAsync(factory, "upload_file", Args(("files", new[] { new { attachmentId = id } })));
        Assert.IsTrue(again.IsError);
        StringAssert.Contains(Text(again), "already used");
    }

    [TestMethod]
    public async Task A_failed_session_is_cancelled()
    {
        await using var factory = SignedIn();
        factory.Settings["Upload:SimpleUploadMaxBytes"] = "4";
        factory.Settings["Upload:ChunkBytes"] = "327680";
        factory.Graph
            .OnJson("createUploadSession", """{"uploadUrl":"https://upload.example.com/session/2"}""")
            .On(HttpMethod.Put, "upload.example.com/session/2", _ =>
                FakeGraphHandler.Json("""{"error":{"code":"nameAlreadyExists","message":"exists"}}""", HttpStatusCode.Conflict))
            .On(HttpMethod.Delete, "upload.example.com/session/2", _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var id = await StageAsync(factory, "big.bin", new byte[10]);
        var result = await CallAsync(factory, "upload_file", Args(("files", new[] { new { attachmentId = id } })));

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "conflictBehavior 'replace'");
        Assert.IsTrue(factory.Graph.Requests.Any(r => r.Method == "DELETE" && r.Url.Contains("session/2")));
    }

    [TestMethod]
    [DataRow("""[{"path":"/rockbot/shared/attachments/x.pdf"}]""", "local 'path'")]
    [DataRow("""[{"name":"a","base64Content":"aGk=","attachmentId":"x"}]""", "exactly one of")]
    [DataRow("""[{"base64Content":"aGk="}]""", "name is required")]
    [DataRow("""[{"name":"a","base64Content":"not base64!"}]""", "not valid base64")]
    [DataRow("""[{"attachmentId":"nope"}]""", "unknown, expired or already used")]
    [DataRow("""[{"name":"a/b","base64Content":"aGk="}]""", "not a valid OneDrive name")]
    [DataRow("""[{"name":"ok.txt","base64Content":"aGk="},{"name":"bad","base64Content":"!"}]""", "files[1]")]
    public async Task Bad_upload_items_are_refused_before_anything_is_sent(string files, string message)
    {
        await using var factory = SignedIn();

        var result = await CallAsync(factory, "upload_file", Args(("files", JsonDocument.Parse(files).RootElement)));

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), message);
        Assert.IsEmpty(factory.Graph.Requests);
    }

    [TestMethod]
    public async Task Write_text_file_passes_the_conflict_behavior()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root:/Notes/todo.md:/content?@microsoft.graph.conflictBehavior=replace",
            """{"id":"T1","name":"todo.md","size":4,"file":{}}""");

        var result = await CallAsync(factory, "write_text_file", Args(
            ("path", "/Notes/todo.md"), ("content", "- ok"), ("conflictBehavior", "replace")));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        Assert.AreEqual("- ok", factory.Graph.Requests.Single().BodyText);
    }

    [TestMethod]
    public async Task Write_text_file_needs_a_file_name_and_a_known_conflict_behavior()
    {
        await using var factory = SignedIn();

        var root = await CallAsync(factory, "write_text_file", Args(("path", "/"), ("content", "x")));
        var conflict = await CallAsync(factory, "write_text_file", Args(("path", "/a.md"), ("content", "x"), ("conflictBehavior", "merge")));

        StringAssert.Contains(Text(root), "including its name");
        StringAssert.Contains(Text(conflict), "'fail', 'replace' or 'rename'");
    }

    [TestMethod]
    public async Task Create_folder_creates_only_what_is_missing()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Post, "me/drive/root:/A:/children", _ =>
                FakeGraphHandler.Json("""{"id":"B","name":"B","folder":{}}""", HttpStatusCode.Created))
            .OnJson("me/drive/root:/A:?", """{"id":"A","name":"A","folder":{}}""");

        var result = await CallAsync(factory, "create_folder", Args(("path", "/A/B")));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var json = JsonDocument.Parse(Text(result)).RootElement;
        Assert.AreEqual("/A/B", json.GetProperty("created").EnumerateArray().Single().GetString());
        Assert.AreEqual("/A/B", json.GetProperty("folder").GetProperty("path").GetString());
        StringAssert.Contains(factory.Graph.Requests.Single(r => r.Method == "POST").BodyText, "\"name\":\"B\"");
    }

    [TestMethod]
    public async Task Create_folder_refuses_when_a_file_is_in_the_way()
    {
        await using var factory = SignedIn();
        factory.Graph.OnJson("me/drive/root:/A:?", """{"id":"A","name":"A","file":{}}""");

        var result = await CallAsync(factory, "create_folder", Args(("path", "/A/B")));

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(Text(result), "'/A' already exists and is a file");
    }

    [TestMethod]
    public async Task Move_item_patches_parent_and_name()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Patch, "me/drive/root:/a.txt:?@microsoft.graph.conflictBehavior=fail", _ =>
                FakeGraphHandler.Json("""{"id":"F","name":"b.txt","file":{},"parentReference":{"path":"/drive/root:/Dest"}}"""))
            .OnJson("me/drive/root:/Dest:?", """{"id":"D","name":"Dest","folder":{}}""");

        var result = await CallAsync(factory, "move_item", Args(("path", "/a.txt"), ("destinationFolder", "/Dest"), ("newName", "b.txt")));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        var patch = factory.Graph.Requests.Single(r => r.Method == "PATCH").BodyText;
        StringAssert.Contains(patch, "\"name\":\"b.txt\"");
        StringAssert.Contains(patch, "\"parentReference\":{\"id\":\"D\"}");
        StringAssert.Contains(Text(result), "\"path\":\"/Dest/b.txt\"");
    }

    [TestMethod]
    public async Task Move_item_needs_somewhere_to_go()
    {
        await using var factory = SignedIn();
        var result = await CallAsync(factory, "move_item", Args(("path", "/a.txt")));
        StringAssert.Contains(Text(result), "a 'newName', or both");
    }

    [TestMethod]
    public async Task Copy_item_waits_for_the_monitor()
    {
        await using var factory = SignedIn();
        var polls = 0;
        factory.Graph
            .On(HttpMethod.Post, "me/drive/root:/a.txt:/copy", _ =>
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri("https://monitor.example.com/op/1");
                return accepted;
            })
            .On("monitor.example.com/op/1", _ => ++polls < 2
                ? FakeGraphHandler.Json("""{"status":"inProgress","percentageComplete":50}""", HttpStatusCode.Accepted)
                : FakeGraphHandler.Json("""{"status":"completed","resourceId":"C1"}"""))
            .OnJson("me/drive/items/C1", """{"id":"C1","name":"copy.txt","file":{}}""")
            .OnJson("me/drive/root:/a.txt:?", """{"id":"S","name":"a.txt","file":{},"parentReference":{"id":"P","driveId":"D"}}""");

        var result = await CallAsync(factory, "copy_item", Args(("path", "/a.txt"), ("newName", "copy.txt")));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        StringAssert.Contains(Text(result), "\"copied\"");
        var post = factory.Graph.Requests.Single(r => r.Method == "POST").BodyText;
        StringAssert.Contains(post, "\"parentReference\":{\"id\":\"P\",\"driveId\":\"D\"}");
        Assert.IsTrue(factory.Graph.Requests.Where(r => r.Url.Contains("monitor")).All(r => r.Authorization is null));
    }

    [TestMethod]
    public async Task Copy_item_reports_a_copy_still_running()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Post, "/copy", _ =>
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Location = new Uri("https://monitor.example.com/op/2");
                return accepted;
            })
            .OnJson("monitor.example.com/op/2", """{"status":"inProgress","percentageComplete":10}""", HttpStatusCode.Accepted)
            .OnJson("me/drive/root:/a.txt:?", """{"id":"S","name":"a.txt","file":{},"parentReference":{"id":"P"}}""");

        var result = await CallAsync(factory, "copy_item", Args(("path", "/a.txt"), ("newName", "b.txt")));

        Assert.IsFalse(result.IsError ?? false, Text(result));
        StringAssert.Contains(Text(result), "\"status\":\"inProgress\"");
    }

    [TestMethod]
    public async Task Delete_item_deletes_and_refuses_the_root()
    {
        await using var factory = SignedIn();
        factory.Graph
            .On(HttpMethod.Delete, "me/drive/root:/old.txt:", _ => new HttpResponseMessage(HttpStatusCode.NoContent))
            .OnJson("me/drive/root:/old.txt:?", """{"id":"O","name":"old.txt","file":{},"parentReference":{"path":"/drive/root:"}}""");

        var deleted = await CallAsync(factory, "delete_item", Args(("path", "/old.txt")));
        var root = await CallAsync(factory, "delete_item", Args(("path", "/")));

        Assert.IsFalse(deleted.IsError ?? false, Text(deleted));
        StringAssert.Contains(Text(deleted), "recycle bin");
        Assert.AreEqual(1, factory.Graph.Requests.Count(r => r.Method == "DELETE"));
        Assert.IsTrue(root.IsError);
    }

    [TestMethod]
    public async Task Write_tool_annotations()
    {
        await using var factory = SignedIn();
        await using var client = await factory.CreateMcpClientAsync();
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.Annotations);

        foreach (var name in new[] { "upload_file", "write_text_file", "create_folder", "move_item", "copy_item", "delete_item" })
            Assert.IsFalse(tools[name]?.ReadOnlyHint, name);
        Assert.IsTrue(tools["delete_item"]?.DestructiveHint);
        Assert.IsFalse(tools["upload_file"]?.DestructiveHint);
        Assert.IsTrue(tools["create_folder"]?.IdempotentHint);
    }
}
