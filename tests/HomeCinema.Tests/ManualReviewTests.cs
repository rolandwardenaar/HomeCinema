using System.Net;
using System.Text;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeCinema.Tests;

public class ManualReviewTests
{
    [Fact]
    public async Task RequestReview_WrongAutomaticMatch_AllowsManualSearchAndSave()
    {
        var root = LibraryScannerTests.NewRoot();
        var path = Path.Combine(root, "Oude titel.mkv");
        await File.WriteAllBytesAsync(path, []);
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));
        using var http = new HttpClient(new SearchHandler());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Tmdb:ReadToken"] = "test" }).Build();
        var scanner = LibraryScannerTests.CreateScanner(http, databases, configuration);
        using var workflow = new ScanWorkflow(scanner, LibraryScannerTests.CreateTmdbClient(http, configuration));

        try
        {
            Assert.True(workflow.StartScan(root));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (workflow.ScanStatus.Running || workflow.TitlesStatus.Running)
            {
                Assert.True(DateTime.UtcNow < deadline, "Scan duurde te lang.");
                await Task.Delay(20);
            }

            var group = Assert.Single(workflow.Groups());
            Assert.Equal("Oude titel", Assert.Single(group.Candidates).Title);
            Assert.True(group.Include);
            Assert.False(group.NeedsReview);
            var version = workflow.Version;
            Assert.True(workflow.RequestReview(group.Key));
            Assert.True(workflow.Version > version);
            Assert.True(group.NeedsReview);
            Assert.False(group.Include);
            Assert.Equal(path, Assert.Single(group.Files).FullPath);
            Assert.Equal("Oude titel", Assert.Single(group.Candidates).Title);
            Assert.False(workflow.RequestReview("onbekend"));

            await Assert.ThrowsAsync<HttpRequestException>(() => workflow.SearchManualAsync(group.Key, "storing", null, CancellationToken.None));
            Assert.False(group.Include);
            Assert.Equal("Oude titel", Assert.Single(group.Candidates).Title);

            Assert.Equal(1, await workflow.SearchManualAsync(group.Key, "Nieuwe titel", 2020, CancellationToken.None));
            Assert.True(group.NeedsReview);
            Assert.True(group.Include);
            Assert.Equal("Nieuwe titel", group.Chosen!.Title);
            Assert.Equal((1, 1), await scanner.SaveAsync([(group.ToGroup(), group.Chosen)], CancellationToken.None));
            await using var db = databases.CreateDbContext();
            var saved = await db.Titles.Include(title => title.Files).SingleAsync();
            Assert.Equal("Nieuwe titel", saved.Title);
            Assert.Equal(path, Assert.Single(saved.Files).FullPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RequestReview_PendingLookup_DoesNotChangeSelection()
    {
        var parsed = NameParser.ParseRelative("voorbeeld.mkv")!;
        var entry = new GroupEntry("mv:voorbeeld:", new ScannedFile("voorbeeld.mkv", 0, parsed, ExifFacts.None));

        Assert.False(entry.RequestReview());
        Assert.False(entry.NeedsReview);
        Assert.Equal(LookupState.Pending, entry.Lookup);
    }

    private sealed class SearchHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Query.Contains("storing", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var json = uri.AbsolutePath switch
            {
                "/3/search/movie" when uri.Query.Contains("Nieuwe", StringComparison.OrdinalIgnoreCase) =>
                    """{"results":[{"id":99,"title":"Nieuwe titel","original_title":"Nieuwe titel","release_date":"2020-01-01","overview":"","vote_average":8,"poster_path":null}]}""",
                "/3/search/movie" =>
                    """{"results":[{"id":1,"title":"Oude titel","original_title":"Oude titel","release_date":"2000-01-01","overview":"","vote_average":5,"poster_path":null}]}""",
                "/3/search/tv" => """{"results":[]}""",
                "/3/movie/99" =>
                    """{"id":99,"title":"Nieuwe titel","original_title":"Nieuwe titel","release_date":"2020-01-01","overview":"","poster_path":null,"backdrop_path":null,"genres":[],"release_dates":{"results":[]},"keywords":{"keywords":[]}}""",
                _ => throw new InvalidOperationException($"Onverwachte TMDB-aanvraag: {uri.AbsolutePath}"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
