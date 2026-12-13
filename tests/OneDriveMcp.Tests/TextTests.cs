using System.Text;
using OneDriveMcp.Graph;
using OneDriveMcp.Tools;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class TextTests
{
    [TestMethod]
    public void Utf8_with_and_without_bom_decodes()
    {
        Assert.AreEqual("héllo", FileTools.DecodeText(Encoding.UTF8.GetBytes("héllo")));
        Assert.AreEqual("héllo", FileTools.DecodeText([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("héllo")]));
    }

    [TestMethod]
    public void Utf16_with_bom_decodes()
    {
        Assert.AreEqual("hi", FileTools.DecodeText([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("hi")]));
        Assert.AreEqual("hi", FileTools.DecodeText([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("hi")]));
    }

    [TestMethod]
    public void Binary_is_not_text()
    {
        Assert.IsNull(FileTools.DecodeText([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.IsNull(FileTools.DecodeText([0x41, 0x00, 0x42]));
    }

    [TestMethod]
    [DataRow("application/pdf", true)]
    [DataRow("image/png", true)]
    [DataRow("application/vnd.openxmlformats-officedocument.wordprocessingml.document", true)]
    [DataRow("application/vnd.ms-excel", true)]
    [DataRow("image/svg+xml", false)]
    [DataRow("text/markdown", false)]
    [DataRow("application/json", false)]
    [DataRow("application/octet-stream", false)]
    public void Known_binary_types(string mime, bool binary) =>
        Assert.AreEqual(binary, FileTools.IsKnownBinary(mime));

    [TestMethod]
    public void Mime_type_falls_back_to_the_extension()
    {
        Assert.AreEqual("text/csv", FileTools.MimeTypeOf(new DriveItem { Name = "a.csv", File = new FileFacet() }));
        Assert.AreEqual("application/pdf",
            FileTools.MimeTypeOf(new DriveItem { Name = "a.pdf", File = new FileFacet { MimeType = "application/octet-stream" } }));
        Assert.AreEqual("text/plain", FileTools.MimeTypeOf(new DriveItem { Name = "a.bin", File = new FileFacet { MimeType = "text/plain" } }));
        Assert.AreEqual("application/octet-stream", FileTools.MimeTypeOf(new DriveItem { Name = "noext", File = new FileFacet() }));
    }
}
