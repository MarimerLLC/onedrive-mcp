using System.Text.Json;
using ModelContextProtocol;
using OneDriveMcp.Graph;
using OneDriveMcp.Tools;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class AddressingTests
{
    [TestMethod]
    [DataRow("/Documents/Reports", "/Documents/Reports")]
    [DataRow("Documents/Reports/", "/Documents/Reports")]
    [DataRow(@"\Documents\\Reports", "/Documents/Reports")]
    [DataRow(" / ", "/")]
    [DataRow("/a b/c#d%e", "/a b/c#d%e")]
    public void Paths_are_normalized(string input, string expected) =>
        Assert.AreEqual(expected, ItemAddress.NormalizePath(input));

    [TestMethod]
    [DataRow("/Documents/../Secrets")]
    [DataRow("./a")]
    [DataRow("/a:b")]
    [DataRow("/what?")]
    [DataRow("/a|b")]
    public void Unsafe_paths_are_refused(string input) =>
        Assert.ThrowsExactly<McpException>(() => ItemAddress.NormalizePath(input));

    [TestMethod]
    public void Path_urls_escape_each_segment()
    {
        var item = ItemAddress.From("/My Files/a#1.txt", null);
        Assert.AreEqual("me/drive/root:/My%20Files/a%231.txt:", item.ItemUrl);
        Assert.AreEqual("me/drive/root:/My%20Files/a%231.txt:/content", item.Relation("content"));
    }

    [TestMethod]
    public void The_root_has_its_own_urls()
    {
        var root = ItemAddress.From(null, null, defaultToRoot: true);
        Assert.AreEqual("me/drive/root", root.ItemUrl);
        Assert.AreEqual("me/drive/root/children", root.Relation("children"));
        Assert.AreEqual("me/drive/root", ItemAddress.From("/", null).ItemUrl);
    }

    [TestMethod]
    public void Item_ids_are_escaped()
    {
        var item = ItemAddress.From(null, "B939!1281652");
        Assert.AreEqual("me/drive/items/B939%211281652", item.ItemUrl);
        Assert.AreEqual("me/drive/items/B939%211281652/children", item.Relation("children"));
    }

    [TestMethod]
    [DataRow("/a", "abc")]
    [DataRow(null, null)]
    [DataRow(null, "a/b")]
    [DataRow(null, "a b")]
    public void Bad_argument_combinations_are_refused(string? path, string? itemId) =>
        Assert.ThrowsExactly<McpException>(() => ItemAddress.From(path, itemId));

    [TestMethod]
    [DataRow("/drive/root:", "a.txt", "/a.txt")]
    [DataRow("/drive/root:/Documents", "a.txt", "/Documents/a.txt")]
    [DataRow("/drives/b!x/root:/My%20Files", "a.txt", "/My Files/a.txt")]
    public void Item_paths_come_from_the_parent_reference(string parent, string name, string expected)
    {
        var item = new DriveItem { Name = name, ParentReference = new ItemReference { Path = parent } };
        Assert.AreEqual(expected, item.Path);
    }

    [TestMethod]
    public void Item_path_is_unknown_without_a_parent_path()
    {
        Assert.IsNull(new DriveItem { Name = "a", ParentReference = new ItemReference { Id = "x" } }.Path);
        Assert.AreEqual("/", new DriveItem { Name = "root", Root = JsonDocument.Parse("{}").RootElement }.Path);
    }

    [TestMethod]
    public void Page_tokens_round_trip()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/drive/root/children?$skiptoken=abc";
        var token = PageToken.Create("personal", "list_folder", next)!;
        Assert.AreEqual(next, PageToken.Read(token, "personal", "list_folder").ToString());
        Assert.IsNull(PageToken.Create("personal", "list_folder", null));
    }

    [TestMethod]
    public void Page_tokens_are_bound_to_account_and_tool()
    {
        var token = PageToken.Create("personal", "list_folder", "https://graph.microsoft.com/v1.0/me/drive/root/children")!;
        Assert.ThrowsExactly<McpException>(() => PageToken.Read(token, "marimer", "list_folder"));
        Assert.ThrowsExactly<McpException>(() => PageToken.Read(token, "personal", "search"));
    }

    [TestMethod]
    [DataRow("not a token")]
    [DataRow("eyJ9")]
    public void Garbage_page_tokens_are_refused(string token) =>
        Assert.ThrowsExactly<McpException>(() => PageToken.Read(token, "personal", "list_folder"));

    [TestMethod]
    public void Page_tokens_never_point_off_Graph()
    {
        var token = PageToken.Create("personal", "list_folder", "https://evil.example.com/v1.0/steal")!;
        Assert.ThrowsExactly<McpException>(() => PageToken.Read(token, "personal", "list_folder"));
    }
}
