using HomeCinema.Data;
using HomeCinema.Models;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeCinema.Tests;

public class LibraryScannerTests
{
    [Fact]
    public async Task ScanFilesAsync_BlockedProgress_SupportsCancellation()
    {
        var root = NewRoot();
        var path = Path.Combine(root, "Inception (2010).mkv");
        await File.WriteAllBytesAsync(path, []);
        using var http = new HttpClient();
        using var cts = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = CreateScanner(http, new SqliteFactory(Path.Combine(root, "cache.db")));
        var progress = new InlineProgress(message =>
        {
            reported.TrySetResult(message);
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Timed out waiting to release the scan.");
        });

        try
        {
            var scan = Task.Run(() => scanner.ScanFilesAsync(root, progress, _ => { }, cts.Token));
            Assert.Equal(path, await reported.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(scan.IsCompleted);
            cts.Cancel();
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        }
        finally
        {
            release.Set();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ScanFilesAsync_ValidVideo_ReportsPathAndCallsBackPerFile()
    {
        var root = NewRoot();
        var path = Path.Combine(root, "Inception (2010).mkv");
        await File.WriteAllBytesAsync(path, []);
        using var http = new HttpClient();
        var messages = new List<string>();
        var files = new List<ScannedFile>();

        try
        {
            var counts = await CreateScanner(http, new SqliteFactory(Path.Combine(root, "cache.db")))
                .ScanFilesAsync(root, new InlineProgress(messages.Add), files.Add, CancellationToken.None);

            Assert.Equal(path, Assert.Single(files).FullPath);
            Assert.Contains(path, messages);
            Assert.Equal(new ScanCounts(1, 0), counts);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ScanFilesAsync_Restart_ReusesStoredExifForUnchangedFiles()
    {
        var root = NewRoot();
        var path = Path.Combine(root, "Inception (2010).mkv");
        await File.WriteAllBytesAsync(path, []);
        using var http = new HttpClient();
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));

        try
        {
            await Scan(CreateScanner(http, databases), root);

            await using (var db = databases.CreateDbContext())
            {
                var row = await db.ScannedFiles.SingleAsync();
                Assert.Equal(path, row.FullPath);
                row.ExifTitle = "stored earlier";
                await db.SaveChangesAsync();
            }

            var again = await Scan(CreateScanner(http, databases), root);
            Assert.Equal("stored earlier", Assert.Single(again).Exif.Title);

            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            var changed = await Scan(CreateScanner(http, databases), root);
            Assert.Null(Assert.Single(changed).Exif.Title);

            await using var check = databases.CreateDbContext();
            var updated = await check.ScannedFiles.SingleAsync();
            Assert.Equal(3, updated.SizeBytes);
            Assert.Null(updated.ExifTitle);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ScanFilesAsync_Cancelled_KeepsFilesReadBeforeCancellation()
    {
        var root = NewRoot();
        foreach (var name in new[] { "Inception (2010).mkv", "Heat (1995).mkv", "Alien (1979).mkv" })
            await File.WriteAllBytesAsync(Path.Combine(root, name), []);
        using var http = new HttpClient();
        using var cts = new CancellationTokenSource();
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));
        var seen = 0;
        var progress = new InlineProgress(message =>
        {
            if (message.EndsWith(".mkv", StringComparison.Ordinal) && ++seen == 3)
                cts.Cancel();
        });

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => CreateScanner(http, databases).ScanFilesAsync(root, progress, _ => { }, cts.Token));

            await using var db = databases.CreateDbContext();
            Assert.Equal(2, await db.ScannedFiles.CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EnsureScanTableAsync_ExistingDatabaseWithoutTable_CreatesTableMatchingModel()
    {
        var file = Path.Combine(Path.GetTempPath(), $"homecinema-upgrade-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<CinemaDb>().UseSqlite($"Data Source={file}").Options;

        try
        {
            await using (var db = new CinemaDb(options))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ScannedFiles\"");
                await db.EnsureScanTableAsync();
                await db.EnsureScanTableAsync();
                db.ScannedFiles.Add(new HomeCinema.Models.ScannedFileRecord { FullPath = "x.mkv", ExifTitle = "t" });
                await db.SaveChangesAsync();
            }

            await using var check = new CinemaDb(options);
            Assert.Equal("t", (await check.ScannedFiles.SingleAsync()).ExifTitle);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task EnsureEpisodeColumnsAsync_ExistingDatabaseWithoutColumns_AddsThem()
    {
        var file = Path.Combine(Path.GetTempPath(), $"homecinema-upgrade-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<CinemaDb>().UseSqlite($"Data Source={file}").Options;

        try
        {
            await using (var db = new CinemaDb(options))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Files\" DROP COLUMN \"EpisodeTitle\"");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Files\" DROP COLUMN \"EpisodeOverview\"");
                await db.EnsureEpisodeColumnsAsync();
                await db.EnsureEpisodeColumnsAsync();
                var title = new HomeCinema.Models.TitleRecord { Id = Guid.NewGuid() };
                title.Files.Add(new HomeCinema.Models.MediaFileRecord { Id = Guid.NewGuid(), FullPath = "x.mkv", EpisodeTitle = "Objects in Space" });
                db.Titles.Add(title);
                await db.SaveChangesAsync();
            }

            await using var check = new CinemaDb(options);
            Assert.Equal("Objects in Space", (await check.Files.SingleAsync()).EpisodeTitle);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task SaveAsync_SeriesFiles_StoreEpisodeNamesFromTheSeasonAndFallBackToTheFileName()
    {
        var root = NewRoot();
        using var http = new HttpClient(new FakeTmdbHandler());
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Tmdb:ReadToken"] = "x" }).Build();

        try
        {
            var first = NameParser.ParseRelative("Speelfilms/Firefly Season 1/firefly.s01e14.objects.in.space.dvdrip.xvid.avi")!;
            var second = NameParser.ParseRelative("Speelfilms/Firefly Season 1/firefly.s01e99.not.on.tmdb.dvdrip.xvid.avi")!;
            var files = new[] { new ScannedFile("a.avi", 1, first, ExifFacts.None), new ScannedFile("b.avi", 1, second, ExifFacts.None) };
            var group = new ScanGroup("tv:firefly", "Firefly", null, "tv", files, []);
            var hit = new TmdbHit(1437, "tv", "Firefly", null, "", 2002, 8.0, null, 0.9);

            var saved = await CreateScanner(http, databases, configuration).SaveAsync([(group, hit)], CancellationToken.None);

            Assert.Equal((1, 2), saved);
            await using var db = databases.CreateDbContext();
            var rows = await db.Files.OrderBy(item => item.Episode).ToListAsync();
            Assert.Equal("Objects in Space", rows[0].EpisodeTitle);
            Assert.Equal("Een premiejager.", rows[0].EpisodeOverview);
            Assert.Equal("not on tmdb", rows[1].EpisodeTitle);
            Assert.Null(rows[1].EpisodeOverview);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ScanFilesAsync_MissingDirectory_ThrowsDirectoryNotFoundException()
    {
        var root = Path.Combine(Path.GetTempPath(), $"homecinema-missing-{Guid.NewGuid():N}");
        using var http = new HttpClient();

        var exception = await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => CreateScanner(http, null).ScanFilesAsync(root, null, _ => { }, CancellationToken.None));

        Assert.Contains(root, exception.Message);
    }

    internal static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"homecinema-scan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    internal static TmdbClient CreateTmdbClient(HttpClient http, IConfiguration? configuration = null) =>
        new(http, configuration ?? new ConfigurationBuilder().Build(), new TestTmdbOptionsMonitor(new TmdbOptions()));

    internal static LibraryScanner CreateScanner(HttpClient http, IDbContextFactory<CinemaDb>? databases, IConfiguration? configuration = null) =>
        new(databases ?? new SqliteFactory(Path.Combine(Path.GetTempPath(), $"homecinema-unused-{Guid.NewGuid():N}.db")),
            CreateTmdbClient(http, configuration));

    private sealed class TestTmdbOptionsMonitor(TmdbOptions value) : IOptionsMonitor<TmdbOptions>
    {
        public TmdbOptions CurrentValue => value;

        public TmdbOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<TmdbOptions, string?> listener) => null;
    }

    private static async Task<List<ScannedFile>> Scan(LibraryScanner scanner, string root)
    {
        var files = new List<ScannedFile>();
        await scanner.ScanFilesAsync(root, null, files.Add, CancellationToken.None);
        return files;
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}

internal sealed class FakeTmdbHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var json = path switch
        {
            "/3/tv/1437" => """
                {"id":1437,"name":"Firefly","original_name":"Firefly","first_air_date":"2002-09-20","overview":"","status":"Canceled",
                 "number_of_seasons":1,"number_of_episodes":14,"poster_path":null,"backdrop_path":null,"vote_average":8.0,"vote_count":10,
                 "genres":[],"episode_run_time":[44],"content_ratings":{"results":[]},"keywords":{"results":[]}}
                """,
            "/3/tv/1437/season/1" => """
                {"episodes":[{"episode_number":14,"name":"Objects in Space","overview":"Een premiejager.","air_date":"2002-12-20"}]}
                """,
            _ => null,
        };
        return Task.FromResult(json is null
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}

internal sealed class SqliteFactory(string file) : IDbContextFactory<CinemaDb>
{
    private readonly DbContextOptions<CinemaDb> options = new DbContextOptionsBuilder<CinemaDb>().UseSqlite($"Data Source={file}").Options;
    private bool created;

    public CinemaDb CreateDbContext()
    {
        var db = new CinemaDb(options);
        if (!created)
        {
            db.Database.EnsureCreated();
            created = true;
        }

        return db;
    }
}
