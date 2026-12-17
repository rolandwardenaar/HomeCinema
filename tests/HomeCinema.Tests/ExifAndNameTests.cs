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

    [Theory]
    [InlineData("Chicken.Run.Dawn.of.the.Nugget.2023.1080p.NF.WEBRip.AAC5.1.10bits.x265-Rapta.mkv", "Chicken Run Dawn of the Nugget", 2023)]
    [InlineData("Blade.Runner.2049.2017.2160p.UHD.BluRay.x265-GRP.mkv", "Blade Runner 2049", 2017)]
    [InlineData("The.Movie.1080p.WEB-DL.DDP5.1.H264-GRP.mkv", "The Movie", null)]
    [InlineData("02-The Awakening[2007].mkv", "The Awakening", 2007)]
    [InlineData("02 - The Awakening [2007].mkv", "The Awakening", 2007)]
    [InlineData("All.That.Breathes--2022-Hindi-1080p-w.subs-x265-HEVC.mkv", "All That Breathes", 2022)]
    [InlineData("London Dreams [2009] 1.3 DVD Rip x264.AAC E-Subs By[DUS].mkv", "London Dreams", 2009)]
    [InlineData("Death.Race[2008][Unrated.Edition]DvDrip-aXXo.avi", "Death Race", 2008)]
    [InlineData("In The Loop {2009} DVDRIP. Jaybob.avi", "In The Loop", 2009)]
    [InlineData("3 10 to Yuma[2007]DvDrip[Eng]-FXG.avi", "3 10 to Yuma", 2007)]
    [InlineData("10.Lives.2024.1080p.WEBRip.x264.AAC5.1-[YTS.MX].mp4", "10 Lives", 2024)]
    public void Parser_cuts_release_text_after_title(string file, string title, int? year)
    {
        var parsed = NameParser.ParseRelative("Speelfilms/" + file);
        Assert.NotNull(parsed);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }

    [Theory]
    [InlineData(@"\\OUDEGA1D\roland\Speelfilms\The 40 Year Old Virgin\dmd-40yearoldv-cd1.avi", "The 40 Year Old Virgin")]
    [InlineData(@"\\OUDEGA1D\roland\Speelfilms\The 40 Year Old Virgin\dmd-40yearoldv-cd2.avi", "The 40 Year Old Virgin")]
    public void Parser_takes_title_from_folder_when_file_name_is_an_abbreviated_release_code(string path, string title)
    {
        var parsed = NameParser.Parse(@"\\OUDEGA1D\roland", path);
        Assert.NotNull(parsed);
        Assert.Equal(title, parsed.Title);
        Assert.False(parsed.WeakTitle);
    }

    [Fact]
    public void Parser_offers_file_and_folder_names_as_search_titles()
    {
        var coded = NameParser.Parse(@"\\OUDEGA1D\roland", @"\\OUDEGA1D\roland\Speelfilms\The 40 Year Old Virgin\dmd-40yearoldv-cd1.avi");
        Assert.NotNull(coded);
        Assert.Equal(["The 40 Year Old Virgin", "dmd-40yearoldv"], coded.SearchTitles);

        var plain = NameParser.ParseRelative("Speelfilms/Inception (2010)/Inception.2010.1080p.BluRay.mkv");
        Assert.NotNull(plain);
        Assert.Equal(["Inception"], plain.SearchTitles);

        var different = NameParser.ParseRelative("Speelfilms/Pixar Collectie/Up.2009.1080p.mkv");
        Assert.NotNull(different);
        Assert.Equal(["Up", "Pixar Collectie"], different.SearchTitles);

        var weak = NameParser.ParseRelative("Films/video.mkv");
        Assert.NotNull(weak);
        var updated = NameParser.ApplyExif(weak, new ExifFacts("Spirited Away", null, null, null, null));
        Assert.Equal(["Spirited Away"], updated.SearchTitles);
    }

    [Fact]
    public void Parser_splits_series_name_and_episode_title_and_reads_season_from_folder_name()
    {
        var parsed = NameParser.Parse(@"\\OUDEGA1D\roland", @"\\OUDEGA1D\roland\Speelfilms\Firefly Season 1\firefly.s01e14.objects.in.space.dvdrip.xvid.avi");
        Assert.NotNull(parsed);
        Assert.Equal("firefly", parsed.Title, ignoreCase: true);
        Assert.Equal("tv", parsed.Kind);
        Assert.Equal(1, parsed.Season);
        Assert.Equal(14, parsed.Episode);
        Assert.Equal("objects in space", parsed.EpisodeTitle);
        Assert.Equal("Firefly Season 1", parsed.FolderName);

        var other = NameParser.ParseRelative("Speelfilms/Firefly Season 1/firefly.s01e01.serenity.dvdrip.xvid.avi");
        Assert.NotNull(other);
        Assert.Equal(GroupEntry.KeyOf(new ScannedFile("a", 1, parsed, ExifFacts.None)), GroupEntry.KeyOf(new ScannedFile("b", 1, other, ExifFacts.None)));

        var bare = NameParser.ParseRelative("Series/Dark/Season 1/Dark.S01E02.1080p.WEB-DL.x264-GRP.mkv");
        Assert.NotNull(bare);
        Assert.Equal("Dark", bare.Title);
        Assert.Null(bare.EpisodeTitle);

        var titleOnly = NameParser.ParseRelative("Series/Dark/Season 1/S01E03 - Lies.mkv");
        Assert.NotNull(titleOnly);
        Assert.Equal("Dark", titleOnly.Title);
        Assert.Equal("Lies", titleOnly.EpisodeTitle);
    }

    [Fact]
    public void Group_without_hits_needs_review_until_a_manual_search_is_saved_or_removed()
    {
        var parsed = NameParser.ParseRelative("Speelfilms/Chicken.Run.Dawn.of.the.Nugget.2023.1080p.mkv");
        Assert.NotNull(parsed);
        var entry = new GroupEntry("mv:x", new ScannedFile(@"C:\x.mkv", 1, parsed, ExifFacts.None));
        Assert.False(entry.NeedsReview);

        entry.Complete([]);
        Assert.True(entry.NeedsReview);

        var hit = new TmdbHit(1, "movie", "Chicken Run: Dawn of the Nugget", null, "", 2023, 6.5, null, 0.9);
        entry.Complete([hit], manual: true);
        Assert.True(entry.NeedsReview);
        Assert.True(entry.Include);
        Assert.Equal(hit, entry.Chosen);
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
