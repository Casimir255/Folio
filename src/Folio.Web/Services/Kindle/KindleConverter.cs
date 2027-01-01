using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Folio.Web.Services.Kindle;

/// <summary>
/// Turns a MOBI, AZW or AZW3 book into an EPUB, so everything in Folio that works with EPUBs works with it too.
/// The Kindle file itself is only read.
/// </summary>
public static partial class KindleConverter
{
    public static IReadOnlyList<string> Extensions { get; } = [".azw3", ".azw", ".mobi"];

    public static bool IsKindle(string? fileName) => fileName is not null && Extensions.Any(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Chapters longer than this are split at their headings: a browser is slow with one enormous page.</summary>
    private const int LongPage = 400_000;
    private const int MaxOutput = 256 * 1024 * 1024;

    /// <exception cref="InvalidBookException">The file is copy-protected, damaged, or not a Kindle book.</exception>
    public static async Task ConvertAsync(string kindlePath, string epubPath, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(kindlePath, ct);
        await Task.Run(() => Convert(bytes, epubPath), ct);
    }

    private static void Convert(byte[] bytes, string epubPath)
    {
        try
        {
            var file = new KindleFile(bytes);
            var book = file.Header.Version == 8 ? ReadKf8(file) : ReadMobi(file);
            if (book.Pages.Count == 0) throw new InvalidBookException(KindleFile.Damaged);
            Write(file, book, epubPath);
        }
        // A broken file points outside itself somewhere; where doesn't matter.
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException or XmlException or FormatException or InvalidOperationException or RegexMatchTimeoutException)
        {
            throw new InvalidBookException(KindleFile.Damaged, e);
        }
    }

    private sealed class Converted
    {
        public List<(string Name, XDocument Page)> Pages { get; } = [];
        public List<(string Name, string Css)> Styles { get; } = [];
        public List<Entry> Contents { get; set; } = [];
        /// <summary>Resource number to its place in the EPUB, for the ones that are used.</summary>
        public Dictionary<int, Resource> Used { get; } = [];
    }

    private sealed record Resource(string Href, string Type, byte[] Bytes);
    private sealed record Entry(string Title, string Href, List<Entry> Children);

    // Text is handled with one character per byte until the links are done, because Kindle links count bytes.
    private static readonly Encoding Bytes = Encoding.Latin1;

    private static string PageName(int n) => $"part{n:0000}.xhtml";

    // ---- KF8 (AZW3) ----

    [GeneratedRegex(@"kindle:pos:fid:([0-9A-V]{1,6}):off:([0-9A-V]{1,10})")]
    private static partial Regex PosLink();
    [GeneratedRegex(@"kindle:embed:([0-9A-V]{1,6})(?:\?mime=[^""'\s)<>]*)?")]
    private static partial Regex EmbedLink();
    [GeneratedRegex(@"kindle:flow:([0-9A-V]{1,6})(?:\?mime=[^""'\s)<>]*)?")]
    private static partial Regex FlowLink();
    [GeneratedRegex(@"<img\b[^<>]*?kindle:flow:([0-9A-V]{1,6})\?mime=image/svg\+xml[^<>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex SvgImage();
    [GeneratedRegex(@"\sid\s*=\s*(?:""([^""<>]*)""|'([^'<>]*)')", RegexOptions.IgnoreCase)]
    private static partial Regex IdAttribute();
    [GeneratedRegex(@"<\?xml[^<>]*\?>|<!DOCTYPE[^<>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Prolog();

    private static int Base32(string s) => checked((int)s.Aggregate(0L, (v, c) => v * 32 + (c <= '9' ? c - '0' : c - 'A' + 10)));

    private static Converted ReadKf8(KindleFile file)
    {
        var header = file.Header;
        var all = Bytes.GetString(file.ReadText());

        // The text is several streams after one another: the pages first, then style sheets and drawings.
        var flows = new List<string>();
        long total = 0;
        if (header.Flows is { } at && KindleFile.Starts(file.Record(at), "FDST"))
        {
            var fdst = file.Record(at);
            var table = (int)KindleFile.U32(fdst, 4);
            var count = (int)KindleFile.U32(fdst, 8);
            for (var i = 0; i < count; i++)
            {
                int from = (int)KindleFile.U32(fdst, table + i * 8), to = (int)KindleFile.U32(fdst, table + i * 8 + 4);
                if ((total += Math.Max(0, to - from)) > MaxOutput) throw new InvalidBookException(KindleFile.Damaged);
                flows.Add(all[Math.Min(from, all.Length)..Math.Min(to, all.Length)]);
            }
        }
        if (flows.Count == 0) flows.Add(all);

        // Each page is a skeleton that fragments of text are put back into.
        var fragments = header.Fragments is { } f ? new KindleIndex(file, f).Rows : [];
        var skeletons = header.Skeletons is { } s ? new KindleIndex(file, s).Rows : [];
        var pages = new List<(int Start, string Text)>();
        var next = 0;
        total = 0;
        foreach (var row in skeletons)
        {
            if (row.First(1) is not { } count || row.Tags.GetValueOrDefault(6) is not { Count: >= 2 } place) throw new InvalidBookException(KindleFile.Damaged);
            int start = place[0], read = start + place[1];
            var page = new StringBuilder(flows[0], start, place[1], place[1]);
            for (var n = 0; n < count; n++)
            {
                var fragment = fragments[next++];
                var length = fragment.Tags[6][1];
                page.Insert(Position(fragment) - start, flows[0].Substring(read, length));
                read += length;
            }
            if ((total += page.Length) > MaxOutput) throw new InvalidBookException(KindleFile.Damaged);
            pages.Add((start, page.ToString()));
        }
        if (pages.Count == 0) pages.Add((0, flows[0]));

        int? Target(int fragment, int offset) => fragment >= 0 && fragment < fragments.Count ? Position(fragments[fragment]) + offset : null;

        var contents = header.Contents is { } c ? TryIndex(file, c) : null;
        var targets = new HashSet<int>();
        foreach (var (_, text) in pages)
            foreach (Match m in PosLink().Matches(text))
                if (Target(Base32(m.Groups[1].Value), Base32(m.Groups[2].Value)) is { } t) targets.Add(t);
        int? EntryTarget(IndexRow r) => r.Tags.GetValueOrDefault(6) is { Count: >= 2 } p ? Target(p[0], p[1]) : null;
        foreach (var r in contents?.Rows ?? []) if (EntryTarget(r) is { } t) targets.Add(t);

        var (marked, links) = Mark(pages, targets);
        var book = new Converted();
        string Resolve(string text) => EmbedLink().Replace(text, m => Use(file, book, Base32(m.Groups[1].Value)) is { } r ? "../" + r.Href : "");

        // Style sheets may import one another, so their names are settled before they are written.
        bool IsSvg(int n) => n > 0 && n < flows.Count && flows[n].Contains("<svg", StringComparison.Ordinal);
        string Flow(Match m) => Base32(m.Groups[1].Value) is var n && n > 0 && n < flows.Count && !IsSvg(n) ? $"../styles/style{n:0000}.css" : "";
        for (var n = 1; n < flows.Count; n++)
            if (!IsSvg(n)) book.Styles.Add(($"style{n:0000}.css", header.Encoding.GetString(Bytes.GetBytes(Resolve(FlowLink().Replace(flows[n], Flow))))));

        string Drawing(int n)
        {
            if ((total += flows[n].Length) > MaxOutput) throw new InvalidBookException(KindleFile.Damaged);
            return Prolog().Replace(flows[n], "");
        }

        var title = header.Title ?? "Untitled";
        for (var i = 0; i < marked.Count; i++)
        {
            var text = SvgImage().Replace(marked[i], m => Base32(m.Groups[1].Value) is var n && IsSvg(n) ? Drawing(n) : "");
            text = PosLink().Replace(text, m => Target(Base32(m.Groups[1].Value), Base32(m.Groups[2].Value)) is { } t ? links.GetValueOrDefault(t, "#") : "#");
            text = Resolve(FlowLink().Replace(text, Flow));
            book.Pages.Add((PageName(i + 1), KindleMarkup.Page(header.Encoding.GetString(Bytes.GetBytes(text)), title, old: false)));
        }
        if (contents is not null) book.Contents = Tree(contents, r => EntryTarget(r) is { } t ? links.GetValueOrDefault(t) : null);
        return book;
    }

    private static int Position(IndexRow fragment) => int.Parse(fragment.Name, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>Gives every place that is linked to an id, and says what to link to for each.</summary>
    private static (List<string> Pages, Dictionary<int, string> Links) Mark(List<(int Start, string Text)> pages, IEnumerable<int> targets)
    {
        var links = new Dictionary<int, string>();
        var wanted = targets.Order().ToList();
        var marked = new List<string>();
        var w = 0;
        for (var i = 0; i < pages.Count; i++)
        {
            var (start, text) = pages[i];
            var result = new StringBuilder(text.Length + 64);
            var copied = 0;
            var bodyAt = text.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
            var bodyEnd = bodyAt < 0 ? -1 : text.IndexOf('>', bodyAt);
            (int At, string Id) last = (-1, "");
            for (; w < wanted.Count && (wanted[w] < start + text.Length || i == pages.Count - 1); w++)
            {
                var at = Math.Clamp(wanted[w] - start, 0, text.Length);
                if (at <= bodyEnd) { links[wanted[w]] = PageName(i + 1); continue; }

                // Inside a tag, its start is meant.
                var open = at < text.Length && text[at] == '<' ? at : at == 0 ? -1 : text.LastIndexOf('<', at - 1);
                var close = open < 0 ? -1 : text.IndexOf('>', open);
                var inTag = open >= 0 && close >= at && open > bodyEnd;
                if (inTag) at = open;
                if (last.At == at) { links[wanted[w]] = $"{PageName(i + 1)}#{last.Id}"; continue; }

                var id = $"kindle{wanted[w]}";
                if (inTag && char.IsAsciiLetter(text[open + 1]))
                {
                    var tag = text[open..(close + 1)];
                    if (IdAttribute().Match(tag) is { Success: true } m && m.Groups[1].Value + m.Groups[2].Value is { Length: > 0 } own) id = own;
                    else
                    {
                        var name = open + 1;
                        while (name < close && !char.IsWhiteSpace(text[name]) && text[name] is not '/') name++;
                        Add(name, $" id=\"{id}\"");
                    }
                }
                else Add(at, $"<a id=\"{id}\"></a>");
                last = (at, id);
                links[wanted[w]] = $"{PageName(i + 1)}#{id}";
            }
            marked.Add(result.Append(text, copied, text.Length - copied).ToString());

            void Add(int at, string what)
            {
                if (at < copied) at = copied;
                result.Append(text, copied, at - copied).Append(what);
                copied = at;
            }
        }
        return (marked, links);
    }

    // ---- MOBI (format 6) ----

    [GeneratedRegex(@"\bfilepos\s*=\s*[""']?0*(\d{1,9})[""']?", RegexOptions.IgnoreCase)]
    private static partial Regex FilePos();
    [GeneratedRegex(@"<mbp:pagebreak\b[^<>]*>(?:\s*</mbp:pagebreak\s*>)?", RegexOptions.IgnoreCase)]
    private static partial Regex PageBreak();
    [GeneratedRegex(@"<h[1-3]\b", RegexOptions.IgnoreCase)]
    private static partial Regex Heading();
    [GeneratedRegex(@"<img\b[^<>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Image();
    [GeneratedRegex(@"\b(?:hi|low)?recindex\s*=\s*[""']?0*(\d{1,6})[""']?", RegexOptions.IgnoreCase)]
    private static partial Regex RecIndex();
    [GeneratedRegex(@"<reference\b[^<>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();
    [GeneratedRegex(@"<guide\b.*?</guide\s*>|</?(?:html|body|head)\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 10_000)]
    private static partial Regex Wrapping();
    [GeneratedRegex(@"<a\b([^<>]*)>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 10_000)]
    private static partial Regex Anchor();

    private static Converted ReadMobi(KindleFile file)
    {
        var header = file.Header;
        var text = Bytes.GetString(file.ReadText());
        var contents = header.Contents is { } c ? TryIndex(file, c) : null;

        // One long page, cut where the book starts a new one.
        var cuts = new List<int> { 0 };
        cuts.AddRange(PageBreak().Matches(text).Select(m => m.Index));
        cuts.Add(text.Length);
        for (var i = cuts.Count - 2; i >= 0; i--)
        {
            if (cuts[i + 1] - cuts[i] <= LongPage) continue;
            var start = cuts[i];
            cuts.InsertRange(i + 1, Heading().Matches(text[start..cuts[i + 1]]).Select(m => start + m.Index).Where(p => p > start));
        }
        // Breaks with nothing between them don't make empty pages; the first piece keeps the whole book's start.
        var pages = new List<(int Start, string Text)>();
        for (var i = 0; i + 1 < cuts.Count; i++)
        {
            var piece = text[cuts[i]..cuts[i + 1]];
            if (pages.Count > 0 && Blank(pages[^1].Text)) pages[^1] = (pages[^1].Start, pages[^1].Text + piece);
            else pages.Add((cuts[i], piece));
        }
        if (pages.Count > 1 && Blank(pages[^1].Text)) { pages[^2] = (pages[^2].Start, pages[^2].Text + pages[^1].Text); pages.RemoveAt(pages.Count - 1); }

        var targets = FilePos().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToHashSet();
        foreach (var r in contents?.Rows ?? []) if (r.First(1) is { } t) targets.Add(t);
        var (marked, links) = Mark(pages, targets);

        // Books from before the index existed only have a contents page in the text, which the guide points at.
        var tocAt = Reference().Matches(text).Where(m => m.Value.Contains("toc", StringComparison.OrdinalIgnoreCase))
            .Select(m => FilePos().Match(m.Value)).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).FirstOrDefault(-1);

        var book = new Converted();
        for (var i = 0; i < marked.Count; i++)
        {
            var part = PageBreak().Replace(Wrapping().Replace(marked[i], ""), "");
            part = Image().Replace(part, m => RecIndex().Match(m.Value) is { Success: true } r && Use(file, book, int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture)) is { } used
                ? RecIndex().Replace(m.Value, $"src=\"../{used.Href}\"", 1) : "");
            part = FilePos().Replace(part, m => $"href=\"{links.GetValueOrDefault(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), "#")}\"");
            book.Pages.Add((PageName(i + 1), KindleMarkup.Page($"<body>{header.Encoding.GetString(Bytes.GetBytes(part))}</body>", header.Title ?? "Untitled", old: true)));
        }

        if (contents is not null) book.Contents = Tree(contents, r => r.First(1) is { } t ? links.GetValueOrDefault(t) : null);
        if (book.Contents.Count == 0 && tocAt >= 0)
        {
            var page = pages.FirstOrDefault(p => tocAt >= p.Start && tocAt < p.Start + p.Text.Length);
            foreach (Match m in Anchor().Matches(page.Text ?? ""))
                if (FilePos().Match(m.Groups[1].Value) is { Success: true } p && links.TryGetValue(int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture), out var href)
                    && Services.Text.Clean(Services.Text.StripTags(header.Encoding.GetString(Bytes.GetBytes(m.Groups[2].Value)))) is { } label)
                    book.Contents.Add(new(label, href, []));
        }
        return book;
    }

    private static bool Blank(string piece) =>
        !piece.Contains("<img", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(Services.Text.StripTags(Wrapping().Replace(piece, "")));

    // ---- both ----

    /// <summary>A book without a usable table of contents can still be read.</summary>
    private static KindleIndex? TryIndex(KindleFile file, int at)
    {
        try { return new KindleIndex(file, at); }
        catch (Exception e) when (e is InvalidBookException or ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static List<Entry> Tree(KindleIndex index, Func<IndexRow, string?> link)
    {
        var top = new List<Entry>();
        var entries = index.Rows.Select(r => link(r) is { } href && index.Label(r.First(3)) is { } label ? new Entry(label, href, []) : null).ToList();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry) continue;
            // Rows are in order of depth, so a parent always comes before its children.
            var parent = index.Rows[i].First(21) is { } p && p >= 0 && p < i ? entries[p] : null;
            (parent?.Children ?? top).Add(entry);
        }
        return top;
    }

    private static Resource? Use(KindleFile file, Converted book, int number)
    {
        if (book.Used.TryGetValue(number, out var known)) return known;
        if (number < 1 || number > file.Resources.Count) return null;
        var record = file.Record(file.Resources[number - 1]);
        var font = KindleFile.Starts(record, "FONT");
        var bytes = font ? KindleFile.Font(record) : record.ToArray();
        if (bytes is null || Kind(bytes) is not var (extension, type)) return null;
        return book.Used[number] = new($"{(font ? "fonts" : "images")}/{number:00000}.{extension}", type, bytes);
    }

    private static (string Extension, string Type)? Kind(byte[] b)
    {
        bool Is(string mark) => KindleFile.Starts(b, mark);
        return Is("\u00ff\u00d8\u00ff") ? ("jpg", "image/jpeg") : Is("\u0089PNG") ? ("png", "image/png") : Is("GIF8") ? ("gif", "image/gif")
            : Is("BM") ? ("bmp", "image/bmp") : Is("RIFF") && b.Length > 12 && KindleFile.Ascii(b, 8, 4) == "WEBP" ? ("webp", "image/webp")
            : Is("OTTO") ? ("otf", "font/otf") : Is("\0\u0001\0\0") || Is("true") || Is("ttcf") ? ("ttf", "font/ttf")
            : Is("wOFF") ? ("woff", "font/woff") : null;
    }

    private static readonly XNamespace Opf = "http://www.idpf.org/2007/opf", Dc = "http://purl.org/dc/elements/1.1/", Html = "http://www.w3.org/1999/xhtml", Ops = "http://www.idpf.org/2007/ops";

    private static void Write(KindleFile file, Converted book, string path)
    {
        var header = file.Header;
        var title = header.Title ?? "Untitled";
        var cover = new[] { header.Number(201), header.Number(202) }.Where(n => n is < 0xffff).Select(n => Use(file, book, (int)n!.Value + 1))
            .FirstOrDefault(r => r?.Type.StartsWith("image/", StringComparison.Ordinal) == true);

        var metadata = new XElement(Opf + "metadata", new XAttribute(XNamespace.Xmlns + "dc", Dc),
            new XElement(Dc + "identifier", new XAttribute("id", "id"), $"urn:uuid:{Guid.NewGuid()}"),
            new XElement(Dc + "title", Legal(header.Title) ?? ""),   // empty: the file name is used instead
            new XElement(Dc + "language", Legal(header.Language) ?? "und"),
            new XElement(Opf + "meta", new XAttribute("property", "dcterms:modified"), DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        void Detail(string name, int type) => metadata.Add(header.Texts(type).Select(t => new XElement(Dc + name, Legal(t))));
        Detail("creator", 100);
        Detail("publisher", 101);
        Detail("description", 103);
        Detail("identifier", 104);
        Detail("subject", 105);
        metadata.Add(header.Texts(106).Take(1).Select(t => new XElement(Dc + "date", Legal(t))));

        var manifest = new XElement(Opf + "manifest", Item("nav", "nav.xhtml", "application/xhtml+xml", "nav"));
        var rtl = header.Texts(527).FirstOrDefault()?.Equals("rtl", StringComparison.OrdinalIgnoreCase) == true;
        var spine = new XElement(Opf + "spine", rtl ? new XAttribute("page-progression-direction", "rtl") : null);
        for (var i = 0; i < book.Pages.Count; i++)
        {
            var svg = book.Pages[i].Page.Descendants().Any(e => e.Name.LocalName == "svg");
            manifest.Add(Item($"p{i + 1}", "text/" + book.Pages[i].Name, "application/xhtml+xml", svg ? "svg" : null));
            spine.Add(new XElement(Opf + "itemref", new XAttribute("idref", $"p{i + 1}")));
        }
        foreach (var (name, _) in book.Styles) manifest.Add(Item(Path.GetFileNameWithoutExtension(name), "styles/" + name, "text/css", null));
        foreach (var (n, r) in book.Used) manifest.Add(Item($"r{n}", r.Href, r.Type, r == cover ? "cover-image" : null));

        var contents = book.Contents.Count > 0 ? book.Contents : Headings(book, title);
        XElement List(List<Entry> entries) => new(Html + "ol", entries.Select(e => new XElement(Html + "li",
            new XElement(Html + "a", new XAttribute("href", "text/" + e.Href), Legal(e.Title)), e.Children.Count > 0 ? List(e.Children) : null)));
        var nav = new XElement(Html + "html", new XAttribute(XNamespace.Xmlns + "epub", Ops),
            new XElement(Html + "head", new XElement(Html + "title", Legal(title))),
            new XElement(Html + "body", new XElement(Html + "nav", new XAttribute(Ops + "type", "toc"), List(contents))));

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Put("mimetype", "application/epub+zip"u8.ToArray(), CompressionLevel.NoCompression);
        PutXml("META-INF/container.xml", XDocument.Parse("""<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>"""));
        PutXml("OEBPS/content.opf", new XDocument(new XElement(Opf + "package", new XAttribute("version", "3.0"), new XAttribute("unique-identifier", "id"), metadata, manifest, spine)));
        PutXml("OEBPS/nav.xhtml", new XDocument(new XDocumentType("html", null, null, null), nav));
        foreach (var (name, page) in book.Pages) PutXml("OEBPS/text/" + name, page);
        foreach (var (name, css) in book.Styles) Put("OEBPS/styles/" + name, Encoding.UTF8.GetBytes(css), CompressionLevel.Optimal);
        foreach (var r in book.Used.Values) Put("OEBPS/" + r.Href, r.Bytes, r.Href.StartsWith("fonts/", StringComparison.Ordinal) ? CompressionLevel.Optimal : CompressionLevel.NoCompression);

        void Put(string name, byte[] bytes, CompressionLevel level)
        {
            using var s = zip.CreateEntry(name, level).Open();
            s.Write(bytes);
        }

        void PutXml(string name, XDocument xml)
        {
            using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            using var w = XmlWriter.Create(s, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            xml.Save(w);
        }
    }

    private static XElement Item(string id, string href, string type, string? properties) => new(Opf + "item",
        new XAttribute("id", id), new XAttribute("href", href), new XAttribute("media-type", type), properties is null ? null : new XAttribute("properties", properties));

    /// <summary>With no table of contents to go by, each page that opens with a heading is a chapter.</summary>
    private static List<Entry> Headings(Converted book, string title)
    {
        var found = new List<Entry>();
        foreach (var (name, page) in book.Pages)
            if (page.Descendants().FirstOrDefault(e => e.Name.LocalName is "h1" or "h2" or "h3") is { } h && Services.Text.Clean(h.Value) is { } label)
                found.Add(new(Services.Text.Truncate(label, 200)!, name, []));
        return found.Count > 0 ? found : [new(title, book.Pages[0].Name, [])];
    }

    private static string? Legal(string? s) => s is null ? null : Services.Text.Clean(string.Concat(s.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c))));
}
