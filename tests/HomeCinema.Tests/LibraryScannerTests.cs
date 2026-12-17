using HomeCinema.Data;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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

    internal static LibraryScanner CreateScanner(HttpClient http, IDbContextFactory<CinemaDb>? databases, IConfiguration? configuration = null) =>
        new(databases ?? new SqliteFactory(Path.Combine(Path.GetTempPath(), $"homecinema-unused-{Guid.NewGuid():N}.db")),
            new TmdbClient(http, configuration ?? new ConfigurationBuilder().Build()));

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
