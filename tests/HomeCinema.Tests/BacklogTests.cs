using System.Net;
using System.Text;
using HomeCinema.Data;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeCinema.Tests;

public class BacklogTests
{
    [Fact]
    public async Task Backlog_RestartAndRetry_SkipsScanAndMovesFilesOnlyAfterSuccessfulSave()
    {
        var root = LibraryScannerTests.NewRoot();
        var path = Path.Combine(root, "Firefly.S01E14.mkv");
        var newPath = Path.Combine(root, "Firefly.S01E15.mkv");
        await File.WriteAllBytesAsync(path, []);
        var databasePath = Path.Combine(root, "cache.db");
        var factory = new SqliteFactory(databasePath);
        using var http = new HttpClient(new BacklogHandler());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Tmdb:ReadToken"] = "test" }).Build();
        var tmdb = LibraryScannerTests.CreateTmdbClient(http, configuration);
        var scanner = new LibraryScanner(factory, tmdb);
        var store = new BacklogStore(factory);
        using var workflow = new ScanWorkflow(scanner, tmdb);

        try
        {
            Assert.True(workflow.StartScan(root));
            await WaitForScan(workflow);
            var group = Assert.Single(workflow.Groups());
            Assert.True(group.NeedsReview);
            Assert.Equal(0, await workflow.SearchManualAsync(group.Key, "nothing", 2002, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => workflow.MoveToBacklogAsync(group.Key, store, " ", 2002, CancellationToken.None));
            Assert.Single(workflow.Groups());
            Assert.Empty(await store.ListAsync(CancellationToken.None));
            await workflow.MoveToBacklogAsync(group.Key, store, "nothing", 2002, CancellationToken.None);
            Assert.Empty(workflow.Groups());

            var restartedFactory = new SqliteFactory(databasePath);
            var restartedStore = new BacklogStore(restartedFactory);
            var item = Assert.Single(await restartedStore.ListAsync(CancellationToken.None));
            Assert.Equal("nothing", item.Query);
            Assert.Equal(2002, item.SearchYear);
            Assert.Equal(path, Assert.Single(BacklogStore.ReadGroup(item.GroupJson).Files).FullPath);
            await File.WriteAllBytesAsync(newPath, []);
            var scanned = new List<ScannedFile>();
            var counts = await new LibraryScanner(restartedFactory, tmdb).ScanFilesAsync(root, null, scanned.Add, CancellationToken.None);
            Assert.Equal(1, counts.InBacklog);
            Assert.Equal(newPath, Assert.Single(scanned).FullPath);

            await restartedStore.UpdateSearchAsync(item.Id, "Firefly", 2002, CancellationToken.None);
            var edited = Assert.Single(await new BacklogStore(new SqliteFactory(databasePath)).ListAsync(CancellationToken.None));
            Assert.Equal("Firefly", edited.Query);
            var hits = await tmdb.SearchAsync(edited.Query, edited.SearchYear, "tv", CancellationToken.None);
            var chosen = Assert.Single(hits);
            var invalid = chosen with { TmdbId = 999 };
            await Assert.ThrowsAsync<HttpRequestException>(() => scanner.SaveBacklogAsync(item.Id, invalid, CancellationToken.None));
            Assert.Single(await restartedStore.ListAsync(CancellationToken.None));
            Assert.Equal((1, 1), await scanner.SaveBacklogAsync(item.Id, chosen, CancellationToken.None));
            Assert.Empty(await restartedStore.ListAsync(CancellationToken.None));
            await using var db = restartedFactory.CreateDbContext();
            var title = await db.Titles.Include(row => row.Files).SingleAsync();
            Assert.Equal("Firefly", title.Title);
            Assert.Equal(path, Assert.Single(title.Files).FullPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EnsureBacklogTableAsync_ExistingDatabaseWithoutTable_CreatesUsableTable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<CinemaDb>().UseSqlite(connection).Options;
        await using var db = new CinemaDb(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Backlog\"");
        await db.EnsureBacklogTableAsync();
        await db.EnsureBacklogTableAsync();
        db.Backlog.Add(new HomeCinema.Models.BacklogRecord { Id = Guid.NewGuid(), GroupJson = "{}", Query = "test" });
        await db.SaveChangesAsync();
        Assert.Equal("test", (await db.Backlog.SingleAsync()).Query);
    }

    [Fact]
    public async Task DeleteAsync_BacklogItem_AllowsRescanWithoutDeletingFile()
    {
        var root = LibraryScannerTests.NewRoot();
        var path = Path.Combine(root, "Example.mkv");
        await File.WriteAllBytesAsync(path, []);
        var factory = new SqliteFactory(Path.Combine(root, "cache.db"));
        using var http = new HttpClient();
        var scanner = LibraryScannerTests.CreateScanner(http, factory);
        var store = new BacklogStore(factory);
        try
        {
            var files = new List<ScannedFile>();
            await scanner.ScanFilesAsync(root, null, files.Add, CancellationToken.None);
            var file = Assert.Single(files);
            await store.AddAsync(new ScanGroup(GroupEntry.KeyOf(file), file.Name.Title, null, file.Name.Kind, files, []), "Example", null, CancellationToken.None);
            var id = Assert.Single(await store.ListAsync(CancellationToken.None)).Id;
            await store.DeleteAsync(id, CancellationToken.None);
            files.Clear();
            await scanner.ScanFilesAsync(root, null, files.Add, CancellationToken.None);
            Assert.Equal(path, Assert.Single(files).FullPath);
            Assert.True(File.Exists(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static async Task WaitForScan(ScanWorkflow workflow)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (workflow.ScanStatus.Running || workflow.TitlesStatus.Running)
        {
            Assert.True(DateTime.UtcNow < deadline, "Scan duurde te lang.");
            await Task.Delay(20);
        }
        Assert.Null(workflow.ScanStatus.Error);
        Assert.Null(workflow.TitlesStatus.Error);
    }

    private sealed class BacklogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            string? json = uri.AbsolutePath switch
            {
                "/3/search/tv" when uri.Query.Contains("Firefly", StringComparison.OrdinalIgnoreCase) && uri.Query.Contains("2002", StringComparison.Ordinal) =>
                    """{"results":[{"id":1437,"name":"Firefly","original_name":"Firefly","first_air_date":"2002-09-20","overview":"","vote_average":8,"poster_path":null}]}""",
                "/3/search/tv" or "/3/search/movie" => """{"results":[]}""",
                "/3/tv/1437" => """{"id":1437,"name":"Firefly","original_name":"Firefly","first_air_date":"2002-09-20","overview":"","status":"Canceled","number_of_seasons":1,"number_of_episodes":14,"poster_path":null,"backdrop_path":null,"vote_average":8,"vote_count":10,"genres":[],"episode_run_time":[44],"content_ratings":{"results":[]},"keywords":{"results":[]}}""",
                "/3/tv/1437/season/1" => """{"episodes":[{"episode_number":14,"name":"Objects in Space","overview":"","air_date":"2002-12-20"}]}""",
                _ => null,
            };
            return Task.FromResult(json is null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
