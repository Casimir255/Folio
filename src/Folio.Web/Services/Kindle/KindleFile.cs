using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Folio.Web.Services.Kindle;

/// <summary>
/// Opens the container of a Kindle book: a Palm database whose numbered records hold the headers, the compressed text,
/// the indexes and the pictures. There are two generations inside the same container: MOBI (format 6, one long HTML
/// page) and KF8 (format 8, an EPUB in pieces). Some files carry both.
/// Copy-protected books are recognised and refused; nothing here can unlock them.
/// </summary>
internal sealed class KindleFile
{
    public const string Protected = "This Kindle book is copy-protected (DRM), so Folio can't open it. Only Kindle books without copy protection can be added.";
    public const string Damaged = "This file is not a readable Kindle book.";
    private const string NewerFormat = "This is a Kindle file type Folio can't read (KFX, Topaz or Print Replica). MOBI, AZW and AZW3 books without copy protection work.";

    /// <summary>More text than any real book has. A small, broken or hostile file could otherwise unpack to fill the memory.</summary>
    private const int MaxText = 256 * 1024 * 1024;

    private readonly byte[] _data;
    private readonly int[] _offsets;

    /// <summary>The header of the generation that is read: KF8 when the file has it.</summary>
    public KindleHeader Header { get; }

    /// <summary>Records that text and pages refer to by number: pictures, fonts and the like. Numbers start at 1.</summary>
    public List<int> Resources { get; } = [];

    public KindleFile(byte[] data)
    {
        _data = data;
        if (Starts(data, "\u00eaDRMION") || Starts(data, "CONT") || Starts(data, "TPZ")) throw new InvalidBookException(NewerFormat);
        if (data.Length < 86 || !Ascii(data, 60, 8).Equals("BOOKMOBI", StringComparison.Ordinal)) throw new InvalidBookException(Damaged);

        var count = U16(data, 76);
        _offsets = new int[count + 1];
        for (var i = 0; i < count; i++) _offsets[i] = (int)Math.Min(U32(data, 78 + i * 8), (uint)data.Length);
        _offsets[count] = data.Length;

        var first = new KindleHeader(Record(0).ToArray(), 0);
        var boundary = first.Version == 8 ? null : first.Number(121);
        // The record before the second header says BOUNDARY.
        if (boundary is > 0 and var at && at < count && Starts(Record((int)at - 1), "BOUNDARY"))
        {
            Header = new KindleHeader(Record((int)at).ToArray(), (int)at);
            AddResources(first.FirstResource, (int)at - 1);
            AddResources(Header.FirstResource, count);
        }
        else
        {
            Header = first;
            AddResources(first.FirstResource, count);
        }
        if (first.Encrypted || Header.Encrypted) throw new InvalidBookException(Protected);

        void AddResources(int? from, int to)
        {
            for (var i = from ?? to; i < to; i++) Resources.Add(i);
        }
    }

    public int RecordCount => _offsets.Length - 1;

    public ReadOnlySpan<byte> Record(int n)
    {
        if (n < 0 || n >= RecordCount || _offsets[n + 1] < _offsets[n]) throw new InvalidBookException(Damaged);
        return _data.AsSpan(_offsets[n].._offsets[n + 1]);
    }

    /// <summary>The whole text, unpacked. Positions in the book count bytes of this.</summary>
    public byte[] ReadText()
    {
        Func<ReadOnlySpan<byte>, byte[]> unpack = Header.Compression switch
        {
            1 => r => r.ToArray(),
            2 => PalmDoc,
            17480 => new HuffCdic(this, Header).Unpack,
            _ => throw new InvalidBookException(Damaged),
        };
        using var text = new MemoryStream();
        for (var i = 1; i <= Header.TextRecords; i++)
        {
            text.Write(unpack(WithoutTrailers(Record(Header.Start + i), Header.ExtraData)));
            if (text.Length > MaxText) throw new InvalidBookException(Damaged);
        }
        var all = text.ToArray();
        if (Starts(all, "%MOP")) throw new InvalidBookException(NewerFormat);
        return all;
    }

    /// <summary>Text records can end with index data that isn't text; a bit for each kind says which ones are there.</summary>
    private static ReadOnlySpan<byte> WithoutTrailers(ReadOnlySpan<byte> record, int flags)
    {
        for (var bits = flags >> 1; bits != 0; bits >>= 1)
        {
            if ((bits & 1) == 0) continue;
            int size = 0, shift = 0;
            for (var i = record.Length - 1; i >= 0 && shift < 28; i--)
            {
                size |= (record[i] & 0x7f) << shift;
                shift += 7;
                if ((record[i] & 0x80) != 0) break;
            }
            record = record[..Math.Max(0, record.Length - size)];
        }
        if ((flags & 1) != 0 && record.Length > 0) record = record[..Math.Max(0, record.Length - (record[^1] & 3) - 1)];
        return record;
    }

    internal static byte[] PalmDoc(ReadOnlySpan<byte> packed)
    {
        var text = new List<byte>(4096);
        for (var i = 0; i < packed.Length;)
        {
            var c = packed[i++];
            if (c is >= 1 and <= 8)
            {
                for (var n = 0; n < c && i < packed.Length; n++) text.Add(packed[i++]);
            }
            else if (c < 0x80) text.Add(c);
            else if (c >= 0xc0) { text.Add((byte)' '); text.Add((byte)(c ^ 0x80)); }
            else if (i < packed.Length)
            {
                var pair = (c << 8 | packed[i++]) & 0x3fff;
                var distance = pair >> 3;
                if (distance == 0 || distance > text.Count) throw new InvalidBookException(Damaged);
                for (var n = (pair & 7) + 3; n > 0; n--) text.Add(text[^distance]);
            }
        }
        return [.. text];
    }

    /// <summary>An embedded font, which is stored compressed and with its first bytes scrambled by a key next to it.</summary>
    public static byte[]? Font(ReadOnlySpan<byte> record)
    {
        if (record.Length < 24) return null;
        var flags = U32(record, 8);
        int start = (int)U32(record, 12), keyLength = (int)U32(record, 16), keyStart = (int)U32(record, 20);
        if (start < 24 || start > record.Length) return null;
        var font = record[start..].ToArray();
        if ((flags & 2) != 0 && keyLength > 0)
        {
            var key = record.Slice(keyStart, keyLength);
            for (var i = 0; i < Math.Min(1040, font.Length); i++) font[i] ^= key[i % keyLength];
        }
        if ((flags & 1) == 0) return font;
        using var zlib = new ZLibStream(new MemoryStream(font), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        var buffer = new byte[81920];
        for (int read; (read = zlib.Read(buffer)) > 0;)
        {
            plain.Write(buffer, 0, read);
            if (plain.Length > 64 * 1024 * 1024) return null;
        }
        return plain.ToArray();
    }

    internal static int U16(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt16BigEndian(d[at..]);
    internal static uint U32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d[at..]);
    internal static string Ascii(ReadOnlySpan<byte> d, int at, int length) => Encoding.Latin1.GetString(d.Slice(at, length));
    internal static bool Starts(ReadOnlySpan<byte> d, string mark) => d.Length >= mark.Length && Ascii(d, 0, mark.Length) == mark;
}

/// <summary>The first record of a book: where everything is, and the details (title, author and so on).</summary>
internal sealed class KindleHeader
{
    private readonly byte[] _r;
    private readonly int _end;
    private readonly List<(int Type, byte[] Value)> _details = [];

    /// <summary>The record this header is in. A KF8 half counts its records from here.</summary>
    public int Start { get; }
    public int Compression { get; }
    public int TextRecords { get; }
    public bool Encrypted { get; }
    public int Version { get; } = 6;
    public Encoding Encoding { get; }

    public KindleHeader(byte[] record, int start)
    {
        (_r, Start) = (record, start);
        if (record.Length < 40 || KindleFile.Ascii(record, 16, 4) != "MOBI") throw new InvalidBookException(KindleFile.Damaged);
        Compression = KindleFile.U16(record, 0);
        TextRecords = KindleFile.U16(record, 8);
        Encrypted = KindleFile.U16(record, 12) != 0;
        _end = (int)Math.Min(16L + KindleFile.U32(record, 20), record.Length);
        Version = (int)KindleFile.U32(record, 36);
        Encoding = KindleFile.U32(record, 28) == 65001 ? Encoding.UTF8 : CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

        if (((Field(128) ?? 0) & 0x40) == 0 || _end + 12 > record.Length || KindleFile.Ascii(record, _end, 4) != "EXTH") return;
        var at = _end + 12;
        for (var n = KindleFile.U32(record, _end + 8); n > 0 && at + 8 <= record.Length; n--)
        {
            int type = (int)KindleFile.U32(record, at), size = (int)KindleFile.U32(record, at + 4);
            if (size < 8 || size > record.Length - at) break;
            _details.Add((type, record[(at + 8)..(at + size)]));
            at += size;
        }
    }

    /// <summary>A number in the header, or null when this header is too short to have it or says it isn't used.</summary>
    private uint? Field(int at) => at + 4 <= _end && KindleFile.U32(_r, at) is var v and not uint.MaxValue ? v : null;

    /// <summary>A record number in the header, as a number in the whole file.</summary>
    private int? RecordAt(int at) => Field(at) is { } n and < 0x10000 ? (int)n + Start : null;

    public int? FirstResource => RecordAt(108);
    public int? Huff => RecordAt(112);
    public int HuffCount => (int)(Field(116) ?? 0);
    public int? Contents => RecordAt(244);
    public int? Flows => Version == 8 ? RecordAt(192) : null;
    public int? Fragments => Version == 8 ? RecordAt(248) : null;
    public int? Skeletons => Version == 8 ? RecordAt(252) : null;
    public int ExtraData => Field(240) is { } flags ? (int)(flags & 0xffff) : 0;

    public IEnumerable<string> Texts(int type) =>
        _details.Where(d => d.Type == type).Select(d => Services.Text.Clean(Encoding.GetString(d.Value).Replace("\0", ""))).OfType<string>();

    public uint? Number(int type) =>
        _details.FirstOrDefault(d => d.Type == type && d.Value.Length == 4).Value is { } v && KindleFile.U32(v, 0) is var n and not uint.MaxValue ? n : null;

    public string? Title
    {
        get
        {
            if (Texts(503).FirstOrDefault() is { } updated) return updated;
            if (Field(84) is not { } at || Field(88) is not { } length || at + (long)length > _r.Length) return null;
            return Services.Text.Clean(Encoding.GetString(_r, (int)at, (int)length));
        }
    }

    public string? Language
    {
        get
        {
            if (Texts(524).FirstOrDefault() is { } language) return language;
            if (Field(92) is not ({ } code and > 0 and < 0x10000)) return null;
            try { return CultureInfo.GetCultureInfo((int)code) is { Name.Length: > 0 } c ? c.Name : null; }
            catch (CultureNotFoundException) { return null; }
        }
    }
}

/// <summary>The stronger of the two text compressions: short codes that stand for phrases, which can hold codes themselves.</summary>
internal sealed class HuffCdic
{
    private const int MaxRecord = 1024 * 1024;
    private readonly (int Length, bool Done, uint Max)[] _quick = new (int, bool, uint)[256];
    private readonly uint[] _min = new uint[33], _max = new uint[33];
    private readonly List<(byte[] Bytes, bool Plain)> _phrases = [];

    public HuffCdic(KindleFile file, KindleHeader header)
    {
        if (header.Huff is not { } at || header.HuffCount < 2) throw new InvalidBookException(KindleFile.Damaged);
        var huff = file.Record(at);
        if (!KindleFile.Starts(huff, "HUFF")) throw new InvalidBookException(KindleFile.Damaged);
        int quick = (int)KindleFile.U32(huff, 8), slow = (int)KindleFile.U32(huff, 12);
        for (var i = 0; i < 256; i++)
        {
            var v = KindleFile.U32(huff, quick + i * 4);
            var length = (int)(v & 0x1f);
            if (length == 0) throw new InvalidBookException(KindleFile.Damaged);
            _quick[i] = (length, (v & 0x80) != 0, Top(v >> 8, length));
        }
        for (var length = 1; length <= 32; length++)
        {
            _min[length] = (uint)((ulong)KindleFile.U32(huff, slow + (length - 1) * 8) << (32 - length));
            _max[length] = Top(KindleFile.U32(huff, slow + (length - 1) * 8 + 4), length);
        }
        for (var i = 1; i < header.HuffCount; i++)
        {
            var cdic = file.Record(at + i);
            if (!KindleFile.Starts(cdic, "CDIC")) throw new InvalidBookException(KindleFile.Damaged);
            var left = KindleFile.U32(cdic, 8) - _phrases.Count;
            var bits = (int)KindleFile.U32(cdic, 12);
            if (bits is < 0 or > 16) throw new InvalidBookException(KindleFile.Damaged);
            for (var n = 0; n < Math.Min(1L << bits, left); n++)
            {
                var start = 16 + KindleFile.U16(cdic, 16 + n * 2);
                var size = KindleFile.U16(cdic, start);
                _phrases.Add((cdic.Slice(start + 2, size & 0x7fff).ToArray(), (size & 0x8000) != 0));
            }
        }
    }

    private static uint Top(uint code, int length) => (uint)(((ulong)code + 1 << 32 - length) - 1);

    public byte[] Unpack(ReadOnlySpan<byte> packed)
    {
        using var text = new MemoryStream();
        Unpack(packed, text, 0);
        return text.ToArray();
    }

    private void Unpack(ReadOnlySpan<byte> packed, MemoryStream text, int depth)
    {
        if (depth > 32) throw new InvalidBookException(KindleFile.Damaged);
        for (long bit = 0, bits = packed.Length * 8L; bit < bits;)
        {
            var code = Peek(packed, bit);
            var (length, done, max) = _quick[code >> 24];
            if (!done)
            {
                while (length < 32 && code < _min[length]) length++;
                max = _max[length];
            }
            bit += length;
            if (bit > bits) break;
            var n = (max - code) >> (32 - length);
            if (n >= _phrases.Count) throw new InvalidBookException(KindleFile.Damaged);
            var (bytes, plain) = _phrases[(int)n];
            if (plain) text.Write(bytes);
            else
            {
                // Unpacked once, then kept.
                using var inner = new MemoryStream();
                Unpack(bytes, inner, depth + 1);
                bytes = inner.ToArray();
                _phrases[(int)n] = (bytes, true);
                text.Write(bytes);
            }
            if (text.Length > MaxRecord) throw new InvalidBookException(KindleFile.Damaged);
        }
    }

    private static uint Peek(ReadOnlySpan<byte> d, long bit)
    {
        ulong v = 0;
        var at = (int)(bit >> 3);
        for (var i = 0; i < 5; i++) v = v << 8 | (at + i < d.Length ? d[at + i] : (byte)0);
        return (uint)(v >> (8 - (int)(bit & 7)));
    }
}

/// <summary>One row of an index: its name, and numbers filed under tags.</summary>
internal sealed record IndexRow(string Name, Dictionary<int, List<int>> Tags)
{
    public int? First(int tag) => Tags.TryGetValue(tag, out var v) && v.Count > 0 ? v[0] : null;
}

/// <summary>An index (INDX) over the book: the table of contents, or how a KF8 book's pages are put together.</summary>
internal sealed class KindleIndex
{
    private readonly KindleFile _file;
    private readonly int _names, _nameRecords;
    public List<IndexRow> Rows { get; } = [];

    public KindleIndex(KindleFile file, int at)
    {
        _file = file;
        var head = file.Record(at);
        if (!KindleFile.Starts(head, "INDX")) throw new InvalidBookException(KindleFile.Damaged);
        int records = (int)KindleFile.U32(head, 24), tagx = (int)KindleFile.U32(head, 4);
        _nameRecords = (int)KindleFile.U32(head, 52);
        _names = at + 1 + records;

        if (KindleFile.Ascii(head, tagx, 4) != "TAGX") throw new InvalidBookException(KindleFile.Damaged);
        var table = head.Slice(tagx + 12, (int)KindleFile.U32(head, tagx + 4) - 12).ToArray();
        var controls = (int)KindleFile.U32(head, tagx + 8);

        for (var r = 1; r <= records; r++)
        {
            var record = file.Record(at + r);
            int idxt = (int)KindleFile.U32(record, 20), count = (int)KindleFile.U32(record, 24);
            for (var i = 0; i < count; i++)
            {
                var start = KindleFile.U16(record, idxt + 4 + i * 2);
                var end = i + 1 < count ? KindleFile.U16(record, idxt + 6 + i * 2) : idxt;
                var row = record[start..end];
                Rows.Add(new(KindleFile.Ascii(row, 1, row[0]), Tags(row[(1 + row[0])..], table, controls)));
            }
        }
    }

    private static Dictionary<int, List<int>> Tags(ReadOnlySpan<byte> row, byte[] table, int controls)
    {
        var tags = new Dictionary<int, List<int>>();
        var at = controls;
        var control = 0;
        var found = new List<(int Tag, int Each, int? Count, int? Bytes)>();
        for (var t = 0; t + 4 <= table.Length; t += 4)
        {
            if (table[t + 3] == 1) { control++; continue; }
            int mask = table[t + 2], value = row[control] & mask;
            if (value == 0) continue;
            if (value == mask && int.PopCount(mask) > 1) found.Add((table[t], table[t + 1], null, Number(row, ref at)));
            else found.Add((table[t], table[t + 1], value >> int.TrailingZeroCount(mask), null));
        }
        foreach (var (tag, each, count, bytes) in found)
        {
            var values = new List<int>();
            if (count is { } n) for (var i = 0; i < n * each; i++) values.Add(Number(row, ref at));
            else for (var end = at + bytes!.Value; at < end;) values.Add(Number(row, ref at));
            tags[tag] = values;
        }
        return tags;
    }

    /// <summary>A number in as few bytes as it needs: seven bits in each, the last one marked.</summary>
    private static int Number(ReadOnlySpan<byte> d, ref int at)
    {
        var v = 0;
        while (true)
        {
            var b = d[at++];
            v = v << 7 | b & 0x7f;
            if ((b & 0x80) != 0) return v;
        }
    }

    /// <summary>A text the index keeps in the records after it.</summary>
    public string? Label(int? offset)
    {
        if (offset is not { } o || o >> 16 >= _nameRecords) return null;
        var record = _file.Record(_names + (o >> 16));
        var at = o & 0xffff;
        if (at >= record.Length) return null;
        var length = Number(record, ref at);
        return Services.Text.Clean(_file.Header.Encoding.GetString(record.Slice(at, Math.Min(length, record.Length - at))));
    }
}
