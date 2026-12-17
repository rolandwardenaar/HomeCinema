using System.Text;
using HomeCinema.Services;
using Xunit;

namespace HomeCinema.Tests;

public class ExifAndNameTests
{
    [Fact]
    public void Reads_exif_from_a_jpeg_file()
    {
        var path = Temp("jpg");
        try
        {
            File.WriteAllBytes(path, Jpeg("Chihiro", "2001:07:20 10:00:00"));
            var facts = FileExif.Read(path);
            Assert.Equal("Chihiro", facts.Title);
            Assert.Contains("2001:07:20", facts.DateTaken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Reads_exif_embedded_in_a_video_file()
    {
        var path = Temp("mkv");
        try
        {
            var payload = Encoding.ASCII.GetBytes("Exif\0\0").Concat(Tiff("Spirited Away", "2001:07:20 10:00:00")).ToArray();
            var file = new byte[128 + payload.Length];
            file[0] = 0x1A;
            file[1] = 0x45;
            file[2] = 0xDF;
            file[3] = 0xA3;
            payload.CopyTo(file, 128);
            File.WriteAllBytes(path, file);

            var facts = FileExif.Read(path);
            Assert.Equal("Spirited Away", facts.Title);
            Assert.Contains("2001:07:20", facts.DateTaken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Reads_quicktime_title_from_the_file()
    {
        var path = Temp("mov");
        try
        {
            File.WriteAllBytes(path, QuickTimeName("Chihiro"));
            var facts = FileExif.Read(path);
            Assert.Equal("Chihiro", facts.Title);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Reads_matroska_title_from_the_file()
    {
        var path = Temp("mkv");
        try
        {
            File.WriteAllBytes(path, MatroskaTitle("Parasite"));
            var facts = FileExif.Read(path);
            Assert.Equal("Parasite", facts.Title);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Parser_uses_folder_year_and_episode()
    {
        var movie = NameParser.ParseRelative(@"Speelfilms/Inception (2010)/Inception.2010.1080p.BluRay.mkv");
        Assert.NotNull(movie);
        Assert.Equal("Inception", movie.Title);
        Assert.Equal(2010, movie.Year);
        Assert.Equal("movie", movie.Kind);

        var episode = NameParser.ParseRelative(@"Dark/Seizoen 1/Dark S01E01.mkv");
        Assert.NotNull(episode);
        Assert.Equal("Dark", episode.Title);
        Assert.Equal("tv", episode.Kind);
        Assert.Equal(1, episode.Season);
        Assert.Equal(1, episode.Episode);

        Assert.Null(NameParser.ParseRelative(@"Films/Sample.mkv"));
    }

    [Fact]
    public void Weak_filename_takes_title_and_year_from_file_exif()
    {
        var parsed = NameParser.ParseRelative("Films/video.mkv");
        Assert.NotNull(parsed);
        var updated = NameParser.ApplyExif(parsed, new ExifFacts("Spirited Away", "2001:07:20 10:00:00", null, null, null));
        Assert.Equal("Spirited Away", updated.Title);
        Assert.Equal(2001, updated.Year);
        Assert.False(updated.WeakTitle);
    }

    private static string Temp(string extension) =>
        Path.Combine(Path.GetTempPath(), $"homecinema-{Guid.NewGuid():N}.{extension}");

    private static byte[] Jpeg(string title, string date)
    {
        var tiff = Tiff(title, date);
        var payload = Encoding.ASCII.GetBytes("Exif\0\0").Concat(tiff).ToArray();
        var size = payload.Length + 2;
        return
        [
            0xFF, 0xD8,
            0xFF, 0xE1, (byte)(size >> 8), (byte)size,
            ..payload,
            0xFF, 0xD9,
        ];
    }

    private static byte[] Tiff(string title, string date)
    {
        var description = Encoding.ASCII.GetBytes(title + "\0");
        var when = Encoding.ASCII.GetBytes(date + "\0");
        var dataAt = 38;
        var bytes = new byte[dataAt + description.Length + when.Length];
        bytes[0] = (byte)'I';
        bytes[1] = (byte)'I';
        bytes[2] = 42;
        bytes[4] = 8;
        bytes[8] = 2;
        WriteEntry(bytes, 10, 270, description.Length, dataAt);
        WriteEntry(bytes, 22, 306, when.Length, dataAt + description.Length);
        description.CopyTo(bytes, dataAt);
        when.CopyTo(bytes, dataAt + description.Length);
        return bytes;
    }

    private static void WriteEntry(byte[] bytes, int at, ushort tag, int count, int offset)
    {
        bytes[at] = (byte)tag;
        bytes[at + 1] = (byte)(tag >> 8);
        bytes[at + 2] = 2;
        bytes[at + 4] = (byte)count;
        bytes[at + 5] = (byte)(count >> 8);
        bytes[at + 8] = (byte)offset;
        bytes[at + 9] = (byte)(offset >> 8);
    }

    private static byte[] QuickTimeName(string title)
    {
        var text = Encoding.UTF8.GetBytes(title);
        var dataSize = 16 + text.Length;
        var atomSize = 8 + dataSize;
        var bytes = new byte[atomSize];
        WriteBe(bytes, 0, atomSize);
        bytes[4] = 0xA9;
        bytes[5] = (byte)'n';
        bytes[6] = (byte)'a';
        bytes[7] = (byte)'m';
        WriteBe(bytes, 8, dataSize);
        bytes[12] = (byte)'d';
        bytes[13] = (byte)'a';
        bytes[14] = (byte)'t';
        bytes[15] = (byte)'a';
        bytes[19] = 1;
        text.CopyTo(bytes, 24);
        return bytes;
    }

    private static byte[] MatroskaTitle(string title)
    {
        var name = Encoding.ASCII.GetBytes("TITLE");
        var value = Encoding.UTF8.GetBytes(title);
        var tagName = Element(0x45A3, name);
        var tagString = Element(0x4487, value);
        var simple = Element(0x67C8, [..tagName, ..tagString]);
        var tag = Element(0x7373, simple);
        return Element(0x1254C367, tag);
    }

    private static byte[] Element(uint id, byte[] content)
    {
        var idBytes = id switch
        {
            <= 0xFF => new[] { (byte)id },
            <= 0xFFFF => new[] { (byte)(id >> 8), (byte)id },
            <= 0xFFFFFF => new[] { (byte)(id >> 16), (byte)(id >> 8), (byte)id },
            _ => new[] { (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id },
        };
        if (content.Length >= 127)
            throw new InvalidOperationException("Test vint is only for short values.");
        return [..idBytes, (byte)(0x80 | content.Length), ..content];
    }

    private static void WriteBe(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }
}
