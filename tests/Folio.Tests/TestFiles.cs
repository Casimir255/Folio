using System.IO.Compression;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Folio.Tests;

public static class TestFiles
{
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    public static byte[] Pdf(string title, params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        builder.DocumentInformation.Title = title;
        builder.DocumentInformation.Author = "Pat Author";
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            page.AddText(text, 12, new PdfPoint(40, 700), font);
        }
        return builder.Build();
    }

    public static byte[] Cbz(int pages, bool withInfo = true)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Out of order on purpose: page10 must sort after page2.
            foreach (var n in Enumerable.Range(1, pages).Reverse())
            {
                using var s = zip.CreateEntry($"pages/page{n}.png").Open();
                s.Write(Png);
            }
            if (withInfo)
            {
                using var w = new StreamWriter(zip.CreateEntry("ComicInfo.xml").Open());
                w.Write("<ComicInfo><Title>Night Watch</Title><Series>Harbor Patrol</Series><Number>3</Number><Writer>Kit Moreno</Writer></ComicInfo>");
            }
        }
        return ms.ToArray();
    }
}
