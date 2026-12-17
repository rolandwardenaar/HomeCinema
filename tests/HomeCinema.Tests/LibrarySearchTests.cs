using HomeCinema.Data;
using HomeCinema.Models;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HomeCinema.Tests;

public class LibrarySearchTests
{
    [Fact]
    public void Find_EmptyFilter_ReturnsTitlesWithoutRepeatingEpisodes()
    {
        var entries = Entries();

        var result = LibrarySearch.Find(entries, new LibrarySearchFilter());

        Assert.Equal(3, result.Titles.Count);
        Assert.Empty(result.Episodes);
    }

    [Fact]
    public void Find_OriginalTitleOrEpisodeName_IgnoresCase()
    {
        var entries = Entries();

        var title = LibrarySearch.Find(entries, new LibrarySearchFilter(Query: "original"));
        var episode = LibrarySearch.Find(entries, new LibrarySearchFilter(Query: "SPACE"));

        Assert.Equal("Film", Assert.Single(title.Titles).Title);
        Assert.Equal("Objects in Space", Assert.Single(episode.Episodes).File.EpisodeTitle);
        Assert.Empty(episode.Titles);
    }

    [Fact]
    public void Find_EpisodeTypeAndSeriesName_ReturnsMatchingSeriesEpisodes()
    {
        var result = LibrarySearch.Find(Entries(), new LibrarySearchFilter(Query: "firefly", MediaType: LibraryMediaType.Episode));

        Assert.Empty(result.Titles);
        Assert.Equal("Objects in Space", Assert.Single(result.Episodes).File.EpisodeTitle);
    }

    [Fact]
    public void Find_CombinedFilters_UsesSeriesMetadataForEpisodes()
    {
        var filter = new LibrarySearchFilter(Year: 2002, Genre: "sciencefiction", MinimumRating: 8,
            MediaType: LibraryMediaType.Episode);

        var result = LibrarySearch.Find(Entries(), filter);

        Assert.Equal("Firefly", Assert.Single(result.Episodes).Title.Title);
        Assert.Empty(LibrarySearch.Find(Entries(), filter with { MinimumRating = 8.1 }).Episodes);
        Assert.Empty(LibrarySearch.Find(Entries(), filter with { Year = 2003 }).Episodes);
        Assert.Empty(LibrarySearch.Find(Entries(), filter with { Genre = "Actie" }).Episodes);
    }

    [Fact]
    public void Find_MediaTypeAndStyles_OnlyReturnsMatchingTitles()
    {
        var entries = Entries();

        Assert.Equal("Film", Assert.Single(LibrarySearch.Find(entries, new LibrarySearchFilter(MediaType: LibraryMediaType.Movie)).Titles).Title);
        Assert.Equal(2, LibrarySearch.Find(entries, new LibrarySearchFilter(MediaType: LibraryMediaType.Series)).Titles.Count);
        Assert.Equal("Animatie", Assert.Single(LibrarySearch.Find(entries, new LibrarySearchFilter(Style: LibraryStyle.Animation)).Titles).Title);
        Assert.Equal("Animatie", Assert.Single(LibrarySearch.Find(entries, new LibrarySearchFilter(Style: LibraryStyle.StopMotion)).Titles).Title);
    }

    [Fact]
    public void Find_MinimumRating_ExcludesMissingRatingsAndIncludesBoundary()
    {
        var result = LibrarySearch.Find(Entries(), new LibrarySearchFilter(MinimumRating: 8));

        Assert.Equal("Firefly", Assert.Single(result.Titles).Title);
    }

    [Theory]
    [InlineData("AL", "NL", 0, true)]
    [InlineData(" 6+ ", "nl", 5, false)]
    [InlineData(" 6+ ", "nl", 6, true)]
    [InlineData("9", "NL", 9, true)]
    [InlineData("12", "NL", 11, false)]
    [InlineData("12", "NL", 12, true)]
    [InlineData("14", "NL", 14, true)]
    [InlineData("16", "NL", 16, true)]
    [InlineData("18+", "NL", 17, false)]
    [InlineData("18+", "NL", 18, true)]
    [InlineData("AL", "DE", 18, false)]
    [InlineData("6", null, 18, false)]
    [InlineData("onbekend", "NL", 18, false)]
    [InlineData(null, "NL", 18, false)]
    public void Find_ViewerAge_UsesOnlyKnownDutchClassification(string? rating, string? region, int age, bool matches)
    {
        var entry = LibrarySearch.Index(new TitleRecord { Title = "Titel", Certification = rating, CertificationRegion = region });

        var result = LibrarySearch.Find([entry], new LibrarySearchFilter(ViewerAge: age));

        Assert.Equal(matches, result.Titles.Count == 1);
    }

    [Fact]
    public void Find_ExactCertification_DistinguishesRegionAndSupportsAdultRating()
    {
        var entries = new[]
        {
            new TitleRecord { Title = "Nederlands", Certification = " 18+ ", CertificationRegion = "nl" },
            new TitleRecord { Title = "Buitenlands", Certification = "18+", CertificationRegion = "GB" },
            new TitleRecord { Title = "Onbekend", Certification = "18+" },
        }.Select(LibrarySearch.Index);

        var result = LibrarySearch.Find(entries, new LibrarySearchFilter(Certification: new LibraryCertification("18+", "NL")));

        Assert.Equal("Nederlands", Assert.Single(result.Titles).Title);
        var unknown = LibrarySearch.Find(entries, new LibrarySearchFilter(Certification: new LibraryCertification("18+", null)));
        Assert.Equal("Onbekend", Assert.Single(unknown.Titles).Title);
    }

    [Fact]
    public void Index_InvalidMetadata_ReportsError()
    {
        var title = new TitleRecord { GenresJson = "not json" };

        Assert.Throws<System.Text.Json.JsonException>(() => LibrarySearch.Index(title));
    }

    [Fact]
    public async Task Find_PersistedEpisode_MatchesStoredMetadata()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<CinemaDb>().UseSqlite(connection).Options;
        await using (var db = new CinemaDb(options))
        {
            await db.Database.EnsureCreatedAsync();
            var title = new TitleRecord { Id = Guid.NewGuid(), TmdbId = 12, Title = "Serie", MediaType = "tv", Year = 2002, Rating = 8.5, Certification = "12", CertificationRegion = "NL", GenresJson = "[\"Animatie\"]", KeywordsJson = "[\"stop motion\"]" };
            title.Files.Add(new MediaFileRecord { Id = Guid.NewGuid(), FullPath = "episode.mkv", FileName = "episode.mkv", Season = 1, Episode = 2, EpisodeTitle = "De reis" });
            db.Titles.Add(title);
            await db.SaveChangesAsync();
        }

        await using var check = new CinemaDb(options);
        var stored = await check.Titles.AsNoTracking().Include(item => item.Files).ToListAsync();
        var filter = new LibrarySearchFilter("reis", 2002, "Animatie", 8.5, LibraryMediaType.Episode, LibraryStyle.StopMotion, 12, new LibraryCertification("12", "NL"));
        var result = LibrarySearch.Find(stored.Select(LibrarySearch.Index), filter);

        Assert.Equal("De reis", Assert.Single(result.Episodes).File.EpisodeTitle);
        Assert.Empty(LibrarySearch.Find(stored.Select(LibrarySearch.Index), filter with { ViewerAge = 11 }).Episodes);
        Assert.Empty(LibrarySearch.Find(stored.Select(LibrarySearch.Index), filter with { Certification = new LibraryCertification("12", "GB") }).Episodes);
        Assert.Empty(LibrarySearch.Find(stored.Select(LibrarySearch.Index), filter with { MinimumRating = 9 }).Episodes);
    }

    private static List<LibraryEntry> Entries()
    {
        var film = new TitleRecord { Title = "Film", OriginalTitle = "Original", MediaType = "movie", Year = 2001, Rating = 7, GenresJson = "[\"Actie\"]" };
        var series = new TitleRecord { Title = "Firefly", MediaType = "tv", Year = 2002, Rating = 8, GenresJson = "[\"Sciencefiction\"]" };
        series.Files.Add(new MediaFileRecord { Season = 1, Episode = 14, EpisodeTitle = "Objects in Space", FileName = "episode.mkv" });
        series.Files.Add(new MediaFileRecord { FileName = "bonus.mkv" });
        var animation = new TitleRecord { Title = "Animatie", MediaType = "tv", GenresJson = "[\"Animatie\"]", KeywordsJson = "[\"stop-motion\"]" };
        return new[] { film, series, animation }.Select(LibrarySearch.Index).ToList();
    }
}
