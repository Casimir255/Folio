using System.IO.Compression;
using System.Text;

namespace Folio.Tests;

/// <summary>Builds a small valid EPUB 3 in memory.</summary>
public static class TestEpub
{
    // 1x1 PNG
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    public static byte[] Create(string title = "The Test Book", string author = "Ada Writer", bool withCover = true, string salt = "")
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mimetype = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var w = new StreamWriter(mimetype.Open(), new UTF8Encoding(false))) w.Write("application/epub+zip");

            Add(zip, "META-INF/container.xml", """
                <?xml version="1.0"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
                </container>
                """);

            var coverManifest = withCover ? """<item id="cover" href="cover.png" media-type="image/png" properties="cover-image"/>""" : "";
            Add(zip, "OEBPS/content.opf", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                    <dc:identifier id="uid">urn:uuid:{Guid.NewGuid()}</dc:identifier>
                    <dc:title>{title}</dc:title>
                    <dc:creator>{author}</dc:creator>
                    <dc:language>en</dc:language>
                    <dc:publisher>Test Press</dc:publisher>
                    <dc:description>&lt;p&gt;A short book for tests.{salt}&lt;/p&gt;</dc:description>
                    <meta property="dcterms:modified">2026-01-01T00:00:00Z</meta>
                  </metadata>
                  <manifest>
                    <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                    <item id="c1" href="c1.xhtml" media-type="application/xhtml+xml"/>
                    {coverManifest}
                  </manifest>
                  <spine><itemref idref="c1"/></spine>
                </package>
                """);
            Add(zip, "OEBPS/nav.xhtml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><head><title>Nav</title></head>
                <body><nav epub:type="toc"><ol><li><a href="c1.xhtml">Chapter One</a></li></ol></nav></body></html>
                """);
            Add(zip, "OEBPS/c1.xhtml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml"><head><title>Chapter One</title></head>
                <body><h1>Chapter One</h1><p>It was a quiet morning.</p><p>The end.</p></body></html>
                """);
            if (withCover)
            {
                using var s = zip.CreateEntry("OEBPS/cover.png").Open();
                s.Write(Png);
            }
        }
        return ms.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(content.Trim());
    }
}
