using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Folio.Web.Services.Kindle;

/// <summary>Makes one well-formed XHTML page out of the markup in a Kindle book, which is often loose HTML.</summary>
internal static partial class KindleMarkup
{
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];
    private const int MaxDepth = 400;

    [GeneratedRegex(@"&(?!(?:amp|lt|gt|quot|apos);)[a-zA-Z][a-zA-Z0-9]{1,31};")]
    private static partial Regex NamedEntity();

    // <a id="x"/> is fine in XHTML, but HTML takes it as an <a> that is never closed.
    [GeneratedRegex(@"<(?!(?:area|base|br|col|embed|hr|img|input|link|meta|source|track|wbr)\b)([a-zA-Z][\w:-]*)((?:\s[^<>]*)?)/>", RegexOptions.IgnoreCase)]
    private static partial Regex SelfClosed();

    [GeneratedRegex(@"^\s*(-?[\d.]+)(em|pt|px|%|in|cm|mm)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Length();

    public static XDocument Page(string markup, string title, bool old)
    {
        var html = (old ? null : Strict(markup)) ?? Loose(markup);
        Tidy(html, title, old);
        return new XDocument(new XDocumentType("html", null, null, null), html);
    }

    private static XElement? Strict(string markup)
    {
        try
        {
            // Names like &nbsp; come from a DTD, which is not loaded.
            markup = NamedEntity().Replace(markup, m => WebUtility.HtmlDecode(m.Value) is var s && s != m.Value ? s : m.Value);
            using var reader = XmlReader.Create(new StringReader(markup.TrimStart('\uFEFF', ' ', '\r', '\n', '\t')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root!;
            return root.Name == Xhtml + "html" && root.Element(Xhtml + "body") is not null ? new XElement(root) : null;
        }
        catch (XmlException) { return null; }
    }

    private static XElement Loose(string markup)
    {
        var page = new HtmlParser().ParseDocument(SelfClosed().Replace(markup, "<$1$2></$1>"));
        return (XElement)Copy(page.DocumentElement, 0)!;
    }

    private static XNode? Copy(INode node, int depth)
    {
        if (depth > MaxDepth) throw new InvalidBookException(KindleFile.Damaged);
        if (node is IText text) return new XText(Legal(text.Data));
        if (node is not IElement e) return null;
        // Kindle's own tags, like <mbp:section>, say nothing to a reader. What is in them stays.
        var name = Name(e.LocalName) ?? "div";
        var copy = new XElement((XNamespace)(e.NamespaceUri ?? Xhtml.NamespaceName) + name);
        foreach (var a in e.Attributes)
        {
            if (a.Name.StartsWith("xmlns", StringComparison.Ordinal) || Name(a.LocalName) is not { } key) continue;
            if (a.NamespaceUri is null && a.Name.Contains(':')) continue;
            copy.SetAttributeValue(a.NamespaceUri is { Length: > 0 } ns ? (XNamespace)ns + key : key, Legal(a.Value));
        }
        foreach (var child in e.ChildNodes)
            if (Copy(child, depth + 1) is { } c) copy.Add(c);
        return copy;
    }

    private static string? Name(string name)
    {
        try { return XmlConvert.VerifyNCName(name); }
        catch (XmlException) { return null; }
    }

    private static string Legal(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (XmlConvert.IsXmlChar(s[i])) continue;
            if (i + 1 < s.Length && XmlConvert.IsXmlSurrogatePair(s[i + 1], s[i])) { i++; continue; }
            return string.Concat(s.EnumerateRunes().Where(r => r.Value is 9 or 10 or 13 or >= 32 and not (0xFFFE or 0xFFFF or 0xFFFD)).Select(r => r.ToString()));
        }
        return s;
    }

    private static void Tidy(XElement html, string title, bool old)
    {
        foreach (var e in html.DescendantsAndSelf().ToList())
        {
            if (e.Name.LocalName == "script") { e.Remove(); continue; }
            foreach (var a in e.Attributes().ToList())
                if (a.Name == "aid" || a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)) a.Remove();
            if (old) OldStyle(e);
            // Written as <a></a>, not <a/>: a page can end up being read as HTML.
            if (e.IsEmpty && e.Name.Namespace == Xhtml && !Void.Contains(e.Name.LocalName)) e.Value = "";
        }
        if (html.Element(Xhtml + "head") is not { } head) html.AddFirst(head = new XElement(Xhtml + "head"));
        if (head.Element(Xhtml + "title") is not { Value.Length: > 0 })
        {
            head.Elements(Xhtml + "title").Remove();
            head.AddFirst(new XElement(Xhtml + "title", title));
        }
    }

    /// <summary>The old format says how far a paragraph is indented with width, and the space above it with height.</summary>
    private static void OldStyle(XElement e)
    {
        if (e.Name.LocalName is not ("p" or "div" or "blockquote" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")) return;
        var style = "";
        foreach (var (from, to) in new[] { ("height", "margin-top"), ("width", "text-indent") })
        {
            if (e.Attribute(from) is not { } a) continue;
            if (Length().Match(a.Value) is { Success: true } m) style += $"{to}:{m.Groups[1].Value}{(m.Groups[2].Success ? m.Groups[2].Value.ToLowerInvariant() : "px")};";
            a.Remove();
        }
        if (style.Length > 0) e.SetAttributeValue("style", style + e.Attribute("style")?.Value);
    }
}
