using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Options;
using OneDriveMcp.Attachments;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class AttachmentTests
{
    internal static MultipartFormDataContent Form(string name, byte[] bytes, int files = 1)
    {
        var form = new MultipartFormDataContent();
        for (var i = 0; i < files; i++)
        {
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            form.Add(file, "file", name);
        }
        return form;
    }

    private static HttpClient Client(TestServerFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestServerFactory.ApiKey);
        return client;
    }

    [TestMethod]
    public async Task Stage_read_and_delete()
    {
        await using var factory = new TestServerFactory();
        var client = Client(factory);

        var created = await client.PostAsync("/attachments", Form("notes.txt", "hello"u8.ToArray()));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>();
        Assert.AreEqual("notes.txt", body!.Name);
        Assert.AreEqual(5, body.Size);
        Assert.AreEqual("text/plain", body.ContentType);

        var read = await client.GetAsync($"/attachments/{body.AttachmentId}");
        Assert.AreEqual("hello", await read.Content.ReadAsStringAsync());

        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"/attachments/{body.AttachmentId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync($"/attachments/{body.AttachmentId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"/attachments/{body.AttachmentId}")).StatusCode);
    }

    [TestMethod]
    public async Task Staging_needs_the_api_key()
    {
        await using var factory = new TestServerFactory();
        var response = await factory.CreateClient().PostAsync("/attachments", Form("a.txt", [1]));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Staging_needs_exactly_one_file_part()
    {
        await using var factory = new TestServerFactory();
        var client = Client(factory);

        var none = await client.PostAsync("/attachments", new MultipartFormDataContent { { new StringContent("x"), "field" } });
        var two = await client.PostAsync("/attachments", Form("a.txt", [1], files: 2));
        var notMultipart = await client.PostAsync("/attachments", new StringContent("x", Encoding.UTF8, "text/plain"));

        Assert.AreEqual(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, two.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, notMultipart.StatusCode);
    }

    [TestMethod]
    public async Task Staging_enforces_the_file_and_total_caps()
    {
        await using var factory = new TestServerFactory();
        factory.Settings["Attachments:MaxFileBytes"] = "10";
        factory.Settings["Attachments:MaxTotalBytes"] = "15";
        var client = Client(factory);

        var tooLarge = await client.PostAsync("/attachments", Form("a.bin", new byte[11]));
        var first = await client.PostAsync("/attachments", Form("b.bin", new byte[8]));
        var full = await client.PostAsync("/attachments", Form("c.bin", new byte[8]));

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual((HttpStatusCode)507, full.StatusCode);
    }

    [TestMethod]
    public async Task Staged_files_expire()
    {
        var time = new ManualTime();
        var dir = Path.Combine(Path.GetTempPath(), "onedrive-mcp-tests", Guid.NewGuid().ToString("N"));
        var store = new AttachmentStore(Options.Create(new AttachmentOptions
        {
            Directory = dir,
            TimeToLive = TimeSpan.FromMinutes(30),
        }), time);

        var (entry, _) = await store.StageAsync("a.txt", null, new MemoryStream([1, 2, 3]), CancellationToken.None);
        Assert.IsNotNull(store.Find(entry!.Id));
        Assert.IsTrue(File.Exists(entry.FilePath));

        time.Now += TimeSpan.FromMinutes(31);

        Assert.AreEqual(1, store.RemoveExpired());
        Assert.IsNull(store.Find(entry.Id));
        Assert.IsFalse(File.Exists(entry.FilePath));
    }

    [TestMethod]
    public void A_restart_clears_only_the_stores_own_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "onedrive-mcp-tests", Guid.NewGuid().ToString("N"));
        var own = Path.Combine(dir, "onedrive-mcp-staging");
        Directory.CreateDirectory(own);
        File.WriteAllBytes(Path.Combine(own, "old.bin"), [1]);
        File.WriteAllBytes(Path.Combine(dir, "personal.bin"), [2]);

        _ = new AttachmentStore(Options.Create(new AttachmentOptions { Directory = dir }), TimeProvider.System);

        Assert.IsFalse(File.Exists(Path.Combine(own, "old.bin")));
        Assert.IsTrue(File.Exists(Path.Combine(dir, "personal.bin")), "files beside the store's folder are left alone");
    }

    [TestMethod]
    public async Task Unindexed_leftovers_are_swept_once_old()
    {
        var time = new ManualTime();
        var dir = Path.Combine(Path.GetTempPath(), "onedrive-mcp-tests", Guid.NewGuid().ToString("N"));
        var store = new AttachmentStore(Options.Create(new AttachmentOptions { Directory = dir }), time);
        var (entry, _) = await store.StageAsync("a.txt", null, new MemoryStream([1]), CancellationToken.None);
        var leftover = Path.Combine(Path.GetDirectoryName(entry!.FilePath)!, "leftover.bin");
        File.WriteAllBytes(leftover, [1]);
        File.SetLastWriteTimeUtc(leftover, time.Now.UtcDateTime);

        store.RemoveExpired();
        Assert.IsTrue(File.Exists(leftover), "not old yet");

        time.Now += TimeSpan.FromMinutes(31);
        store.RemoveExpired();
        Assert.IsFalse(File.Exists(leftover));
    }

    [TestMethod]
    public async Task A_quoted_filename_loses_its_quotes()
    {
        await using var factory = new TestServerFactory();
        var client = Client(factory);
        var body = new ByteArrayContent(Encoding.ASCII.GetBytes(
            "--XYZ\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a b.pdf\"\r\n" +
            "Content-Type: application/pdf\r\n\r\n%PDF\r\n--XYZ--\r\n"));
        body.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=XYZ");

        var response = await client.PostAsync("/attachments", body);

        var staged = await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>();
        Assert.AreEqual("a b.pdf", staged!.Name);
        Assert.AreEqual(4, staged.Size);
    }

    [TestMethod]
    [DataRow("report.pdf", "report.pdf")]
    [DataRow(@"C:\Users\x\report.pdf", "report.pdf")]
    [DataRow("/rockbot/shared/attachments/q3.xlsx", "q3.xlsx")]
    [DataRow("..", null)]
    [DataRow("  ", null)]
    public void Client_names_are_reduced_to_a_file_name(string input, string? expected) =>
        Assert.AreEqual(expected, AttachmentStore.SafeName(input));

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
