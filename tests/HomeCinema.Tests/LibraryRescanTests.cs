using HomeCinema.Models;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeCinema.Tests;

public class LibraryRescanTests
{
    [Fact]
    public async Task ScanFilesAsync_AfterRestart_SkipsLinkedFilesButNotNewOrCachedEpisodes()
    {
        var root = LibraryScannerTests.NewRoot();
        var firstPath = Path.Combine(root, "Firefly.S01E01.mkv");
        var secondPath = Path.Combine(root, "Firefly.S01E02.mkv");
        var thirdPath = Path.Combine(root, "Firefly.S01E03.mkv");
        await File.WriteAllBytesAsync(firstPath, []);
        await File.WriteAllBytesAsync(secondPath, []);
        using var http = new HttpClient();
        var dbPath = Path.Combine(root, "cache.db");

        try
        {
            var databases = new SqliteFactory(dbPath);
            var initiallyScanned = new List<ScannedFile>();
            await LibraryScannerTests.CreateScanner(http, databases).ScanFilesAsync(root, null, initiallyScanned.Add, CancellationToken.None);
            Assert.Equal(2, initiallyScanned.Count);
            await using (var db = databases.CreateDbContext())
            {
                var title = new TitleRecord { Id = Guid.NewGuid(), TmdbId = 1437, Title = "Firefly", MediaType = "tv" };
                title.Files.Add(new MediaFileRecord { Id = Guid.NewGuid(), FullPath = firstPath.ToUpperInvariant(), FileName = Path.GetFileName(firstPath) });
                db.Titles.Add(title);
                await db.SaveChangesAsync();
            }

            await File.WriteAllBytesAsync(firstPath, [1]);
            await File.WriteAllBytesAsync(thirdPath, []);
            var afterRestart = new List<ScannedFile>();
            var counts = await LibraryScannerTests.CreateScanner(http, new SqliteFactory(dbPath))
                .ScanFilesAsync(root, null, afterRestart.Add, CancellationToken.None);

            Assert.Equal(new ScanCounts(1, 1, 1), counts);
            Assert.Equal(new[] { secondPath, thirdPath }.Order(), afterRestart.Select(file => file.FullPath).Order());

            await using (var db = databases.CreateDbContext())
            {
                var title = await db.Titles.Include(item => item.Files).SingleAsync();
                db.Titles.Remove(title);
                await db.SaveChangesAsync();
            }

            var afterRemoval = new List<ScannedFile>();
            await LibraryScannerTests.CreateScanner(http, new SqliteFactory(dbPath))
                .ScanFilesAsync(root, null, afterRemoval.Add, CancellationToken.None);
            Assert.Contains(afterRemoval, file => file.FullPath == firstPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task StartScan_AfterRestartWithOnlyLinkedFiles_DoesNotOfferTitlesOrQueryTmdb()
    {
        var root = LibraryScannerTests.NewRoot();
        var path = Path.Combine(root, "Firefly.S01E01.mkv");
        await File.WriteAllBytesAsync(path, []);
        var dbPath = Path.Combine(root, "cache.db");
        using var http = new HttpClient(new UnexpectedRequestHandler());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Tmdb:ReadToken"] = "test" }).Build();

        try
        {
            await using (var db = new SqliteFactory(dbPath).CreateDbContext())
            {
                var title = new TitleRecord { Id = Guid.NewGuid(), TmdbId = 1437, Title = "Firefly", MediaType = "tv" };
                title.Files.Add(new MediaFileRecord { Id = Guid.NewGuid(), FullPath = path, FileName = Path.GetFileName(path) });
                db.Titles.Add(title);
                await db.SaveChangesAsync();
            }

            var scanner = LibraryScannerTests.CreateScanner(http, new SqliteFactory(dbPath), configuration);
            using var workflow = new ScanWorkflow(scanner, LibraryScannerTests.CreateTmdbClient(http, configuration));
            Assert.True(workflow.StartScan(root));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (workflow.ScanStatus.Running || workflow.TitlesStatus.Running)
            {
                Assert.True(DateTime.UtcNow < deadline, "Scan duurde te lang.");
                await Task.Delay(20);
            }

            Assert.Empty(workflow.Groups());
            Assert.Null(workflow.ScanStatus.Error);
            Assert.Null(workflow.TitlesStatus.Error);
            Assert.Contains("1 al in de bibliotheek overgeslagen", workflow.ScanStatus.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private sealed class UnexpectedRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Gekoppelde bestanden mogen geen TMDB-zoekopdracht veroorzaken.");
    }
}
