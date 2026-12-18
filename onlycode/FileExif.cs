using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Util;

namespace HomeCinema.Services;

public sealed record ExifFacts(string? Title, string? DateTaken, string? Comment, string? Make, string? Model)
{
    public static ExifFacts None { get; } = new(null, null, null, null, null);

    public bool HasSignal =>
        !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(DateTaken) || !string.IsNullOrWhiteSpace(Comment);
}

/// <summary>
/// Opens the media file itself and reads EXIF, QuickTime and Matroska tags from those bytes.
/// </summary>
public static class FileExif
{
    private const int HeadBytes = 2 * 1024 * 1024;
    private const int TailBytes = 512 * 1024;

    private static readonly string[] TitleNames =
    [
        "Image Description", "Title", "XP Title", "Object Name", "Headline", "Name",
    ];

    private static readonly string[] DateNames =
    [
        "Date/Time Original", "Date/Time Digitized", "Date/Time", "Create Date", "Creation Date", "Media Create Date",
    ];

    private static readonly string[] CommentNames = ["User Comment", "Comment", "XP Comment", "Description"];
    private static readonly string[] MakeNames = ["Make", "Camera Make"];
    private static readonly string[] ModelNames = ["Model", "Camera Model", "Camera Model Name"];

    public static ExifFacts Read(string path)
    {
        ExifFacts parsed;
        try
        {
            parsed = FromLibrary(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageProcessingException or NotSupportedException)
        {
            parsed = ExifFacts.None;
        }

        if (parsed.HasSignal)
            return parsed;

        try
        {
            return Merge(parsed, FromBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return parsed;
        }
    }

    private static ExifFacts FromLibrary(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // Unknown containers (.mpg, .vob, ...) would make ReadMetadata throw; let the byte scan handle them.
        if (FileTypeDetector.DetectFileType(stream) == FileType.Unknown)
            return ExifFacts.None;

        var directories = ImageMetadataReader.ReadMetadata(stream);
        string? title = null;
        string? date = null;
        string? comment = null;
        string? make = null;
        string? model = null;
        var titleRank = int.MaxValue;
        var dateRank = int.MaxValue;

        foreach (var directory in directories)
        {
            foreach (var tag in directory.Tags)
            {
                var value = Clean(tag.Description);
                if (value is null)
                    continue;

                var rank = Rank(TitleNames, tag.Name);
                if (rank >= 0 && rank < titleRank)
                {
                    title = value;
                    titleRank = rank;
                    continue;
                }

                rank = Rank(DateNames, tag.Name);
                if (rank >= 0 && rank < dateRank)
                {
                    date = value;
                    dateRank = rank;
                    continue;
                }

                if (comment is null && Rank(CommentNames, tag.Name) >= 0 &&
                    !tag.Name.Equals("Image Description", StringComparison.OrdinalIgnoreCase))
                    comment = value;
                else if (make is null && Rank(MakeNames, tag.Name) >= 0)
                    make = value;
                else if (model is null && Rank(ModelNames, tag.Name) >= 0)
                    model = value;
            }
        }

        title ??= Tagged(directories, ExifDirectoryBase.TagImageDescription);
        date ??= Tagged(directories, ExifDirectoryBase.TagDateTimeOriginal)
            ?? Tagged(directories, ExifDirectoryBase.TagDateTime);

        if (title is { Length: > 160 })
            title = null;

        return new ExifFacts(title, date, comment, make, model);
    }

    private static string? Tagged(IEnumerable<MetadataExtractor.Directory> directories, int tag)
    {
        foreach (var directory in directories.OfType<ExifDirectoryBase>())
        {
            if (!directory.ContainsTag(tag))
                continue;
            var cleaned = Clean(directory.GetDescription(tag));
            if (cleaned is not null)
                return cleaned;
        }

        return null;
    }

    private static ExifFacts FromBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        if (length <= 0)
            return ExifFacts.None;

        var headLength = (int)Math.Min(HeadBytes, length);
        var head = new byte[headLength];
        stream.ReadExactly(head);
        var facts = Scan(head);

        if (!facts.HasSignal && length > headLength)
        {
            var tailLength = (int)Math.Min(TailBytes, length - headLength);
            var tail = new byte[tailLength];
            stream.Seek(-tailLength, SeekOrigin.End);
            stream.ReadExactly(tail);
            facts = Merge(facts, Scan(tail));
            if (!facts.HasSignal)
                facts = Merge(facts, ReadMatroska(tail));
        }

        if (!facts.HasSignal)
            facts = Merge(facts, ReadMatroska(head));

        return facts;
    }

    private static ExifFacts Scan(byte[] data)
    {
        var facts = ReadExifBlocks(data);
        facts = Merge(facts, ReadQuickTime(data));
        return facts;
    }

    private static ExifFacts ReadExifBlocks(byte[] data)
    {
        ReadOnlySpan<byte> marker = "Exif\0\0"u8;
        var facts = ExifFacts.None;
        var search = 0;
        while (search < data.Length)
        {
            var found = data.AsSpan(search).IndexOf(marker);
            if (found < 0)
                break;
            var start = search + found + marker.Length;
            facts = Merge(facts, ReadTiff(data, start));
            if (facts.HasSignal)
                return facts;
            search = start;
        }

        return facts;
    }

    private static ExifFacts ReadTiff(byte[] data, int start)
    {
        if (start + 8 > data.Length)
            return ExifFacts.None;

        var endian = Encoding.ASCII.GetString(data, start, 2);
        var little = endian == "II";
        if (!little && endian != "MM")
            return ExifFacts.None;

        if (U16(data, start + 2, little) != 42)
            return ExifFacts.None;

        string? title = null;
        string? date = null;
        string? comment = null;
        Walk(data, start, (int)U32(data, start + 4, little), little, 0, ref title, ref date, ref comment);
        if (title is { Length: > 160 })
            title = null;
        return new ExifFacts(title, date, comment, null, null);
    }

    private static void Walk(
        byte[] data, int start, int ifdOffset, bool little, int depth,
        ref string? title, ref string? date, ref string? comment)
    {
        if (depth > 3 || ifdOffset <= 0 || start + ifdOffset + 2 > data.Length)
            return;

        var count = U16(data, start + ifdOffset, little);
        for (var i = 0; i < count; i++)
        {
            var entry = start + ifdOffset + 2 + i * 12;
            if (entry + 12 > data.Length)
                break;

            var tag = U16(data, entry, little);
            var type = U16(data, entry + 2, little);
            var countValues = U32(data, entry + 4, little);
            var valueOffset = entry + 8;
            var byteLength = TypeLength(type, countValues);
            if (byteLength > 4)
                valueOffset = start + (int)U32(data, entry + 8, little);

            if (tag == 270 && type == 2)
                title ??= ReadAscii(data, valueOffset, countValues);
            else if (tag == 0x9C9B)
                title ??= ReadUtf16(data, valueOffset, countValues);
            else if ((tag is 306 or 0x9003 or 0x9004) && type == 2)
                date ??= ReadAscii(data, valueOffset, countValues);
            else if (tag == 0x9286)
                comment ??= ReadUserComment(data, valueOffset, countValues);
            else if (tag == 0x8769)
                Walk(data, start, (int)U32(data, entry + 8, little), little, depth + 1, ref title, ref date, ref comment);
        }
    }

    private static ExifFacts ReadQuickTime(byte[] data)
    {
        var title = QuickTimeValue(data, [0xA9, (byte)'n', (byte)'a', (byte)'m']);
        var date = QuickTimeValue(data, [0xA9, (byte)'d', (byte)'a', (byte)'y']);
        var comment = QuickTimeValue(data, [0xA9, (byte)'c', (byte)'m', (byte)'t']);
        if (title is { Length: > 160 })
            title = null;
        return new ExifFacts(Clean(title), Clean(date), Clean(comment), null, null);
    }

    private static string? QuickTimeValue(byte[] data, byte[] type)
    {
        var search = 0;
        while (search < data.Length)
        {
            var found = data.AsSpan(search).IndexOf(type);
            if (found < 0)
                return null;
            var at = search + found;
            if (at >= 4 && at + 4 < data.Length)
            {
                var payload = at + 4;
                if (payload + 8 <= data.Length && Encoding.ASCII.GetString(data, payload + 4, 4) == "data")
                {
                    var dataSize = Be32(data, payload);
                    var textStart = payload + 16;
                    var textLength = (int)dataSize - 16;
                    var text = ReadUtf8(data, textStart, textLength);
                    if (text is not null)
                        return text;
                }

                var directLength = (int)Math.Min(Be32(data, at - 4) - 8, 180);
                var direct = ReadUtf8(data, payload, directLength);
                if (direct is not null)
                    return direct;
            }

            search = at + type.Length;
        }

        return null;
    }

    private static ExifFacts ReadMatroska(byte[] data)
    {
        ReadOnlySpan<byte> tagsId = [0x12, 0x54, 0xC3, 0x67];
        var search = 0;
        string? title = null;
        string? date = null;
        string? comment = null;
        while (search < data.Length && (title is null || date is null))
        {
            var found = data.AsSpan(search).IndexOf(tagsId);
            if (found < 0)
                break;
            var at = search + found;
            if (TryVint(data, at + tagsId.Length, out var size, out var sizeLength, stripMarker: true) &&
                size is > 0 and < 1_000_000 &&
                at + tagsId.Length + sizeLength + (int)size <= data.Length)
            {
                WalkMatroska(data, at + tagsId.Length + sizeLength, at + tagsId.Length + sizeLength + (int)size, 0, ref title, ref date, ref comment);
            }

            search = at + tagsId.Length;
        }

        return new ExifFacts(Clean(title), Clean(date), Clean(comment), null, null);
    }

    private static void WalkMatroska(
        byte[] data, int offset, int end, int depth,
        ref string? title, ref string? date, ref string? comment)
    {
        string? name = null;
        while (offset + 2 < end && depth < 8)
        {
            if (!TryVint(data, offset, out var id, out var idLength, stripMarker: false) ||
                !TryVint(data, offset + idLength, out var size, out var sizeLength, stripMarker: true))
                return;
            var content = offset + idLength + sizeLength;
            if (size > (ulong)(end - content))
                return;
            var contentEnd = content + (int)size;
            if (id is 0x7373 or 0x67C8)
            {
                WalkMatroska(data, content, contentEnd, depth + 1, ref title, ref date, ref comment);
            }
            else if (id == 0x45A3)
            {
                name = ReadUtf8(data, content, (int)size);
            }
            else if (id == 0x4487 && name is not null)
            {
                var value = ReadUtf8(data, content, (int)size);
                ApplyMatroska(name, value, ref title, ref date, ref comment);
                name = null;
            }

            offset = contentEnd;
        }
    }

    private static void ApplyMatroska(string name, string? value, ref string? title, ref string? date, ref string? comment)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        switch (name.Trim().ToUpperInvariant())
        {
            case "TITLE":
                title ??= value;
                break;
            case "COMMENT":
            case "DESCRIPTION":
            case "SUMMARY":
                comment ??= value;
                break;
            case "DATE":
            case "DATE_RELEASED":
            case "DATE_RECORDED":
                date ??= value;
                break;
        }
    }

    private static bool TryVint(byte[] data, int offset, out ulong value, out int length, bool stripMarker)
    {
        value = 0;
        length = 0;
        if (offset >= data.Length || data[offset] == 0)
            return false;

        var marker = data[offset];
        length = 1;
        var mask = 0x80;
        while ((marker & mask) == 0 && length < 8)
        {
            length++;
            mask >>= 1;
        }

        if (offset + length > data.Length)
            return false;

        ulong raw = 0;
        for (var i = 0; i < length; i++)
            raw = (raw << 8) | data[offset + i];

        if (stripMarker)
            raw &= ~(1UL << (8 * length - 1));

        value = raw;
        return true;
    }

    private static ExifFacts Merge(ExifFacts left, ExifFacts right) => new(
        left.Title ?? right.Title,
        left.DateTaken ?? right.DateTaken,
        left.Comment ?? right.Comment,
        left.Make ?? right.Make,
        left.Model ?? right.Model);

    private static int Rank(string[] names, string tagName)
    {
        for (var i = 0; i < names.Length; i++)
        {
            if (names[i].Equals(tagName, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static int TypeLength(int type, long count) => type switch
    {
        1 or 2 or 6 or 7 => (int)Math.Min(count, 4096),
        3 or 8 => (int)Math.Min(count * 2, 4096),
        4 or 9 or 11 => (int)Math.Min(count * 4, 4096),
        5 or 10 or 12 => (int)Math.Min(count * 8, 4096),
        _ => 0,
    };

    private static int U16(byte[] data, int offset, bool little)
    {
        if (offset + 2 > data.Length)
            return 0;
        return little ? data[offset] | (data[offset + 1] << 8) : (data[offset] << 8) | data[offset + 1];
    }

    private static uint U32(byte[] data, int offset, bool little)
    {
        if (offset + 4 > data.Length)
            return 0;
        return little
            ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
            : (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    }

    private static uint Be32(byte[] data, int offset) => U32(data, offset, little: false);

    private static string? ReadAscii(byte[] data, int offset, long count)
    {
        if (offset < 0 || count <= 1 || offset >= data.Length)
            return null;
        var length = (int)Math.Min(count - 1, Math.Min(160, data.Length - offset));
        if (length <= 0)
            return null;
        var builder = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            var code = data[offset + i];
            if (code == 0)
                break;
            if (code is >= 32 and < 127)
                builder.Append((char)code);
        }

        return Clean(builder.ToString());
    }

    private static string? ReadUtf16(byte[] data, int offset, long count)
    {
        if (offset < 0 || count < 2 || offset >= data.Length)
            return null;
        var length = (int)Math.Min(count, data.Length - offset);
        length -= length % 2;
        if (length < 2)
            return null;
        var text = Encoding.Unicode.GetString(data, offset, Math.Min(length, 320));
        return Clean(text);
    }

    private static string? ReadUserComment(byte[] data, int offset, long count)
    {
        if (count <= 8)
            return null;
        return ReadAscii(data, offset + 8, count - 8) ?? ReadUtf16(data, offset + 8, count - 8);
    }

    private static string? ReadUtf8(byte[] data, int offset, int count)
    {
        if (offset < 0 || count <= 0 || offset >= data.Length)
            return null;
        var length = Math.Min(count, data.Length - offset);
        if (length <= 0 || length > 240)
            return null;
        var text = Encoding.UTF8.GetString(data, offset, length).Replace('\0', ' ');
        if (text.Any(character => character < 32 && !char.IsWhiteSpace(character)))
            return null;
        return Clean(text);
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Replace('\0', ' ').Trim();
        if (trimmed.Length == 0 || trimmed.All(character => character is '-' or '?' || char.IsWhiteSpace(character)))
            return null;
        return trimmed.Length > 240 ? trimmed[..240] : trimmed;
    }
}
