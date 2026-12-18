using HomeCinema.Data;
using HomeCinema.Models;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeCinema.Tests;

public sealed class TmdbRateLimitTests
{
    [Fact]
    public async Task GetUsageAsync_AfterSavingSettings_RestoresLimitsAndReportsRemainingUsage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"homecinema-rate-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));
        var today = DateTime.UtcNow;
        var todayText = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var expectedLimits = new TmdbRateLimitValues(80, 10, 3);

        try
        {
            await using (var db = await databases.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                await db.EnsureRateLimitTableAsync();
                db.TmdbRateLimits.Add(new TmdbRateLimitRecord
                {
                    UtcDay = todayText,
                    RequestCount = 17,
                    UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
                await db.SaveChangesAsync();
            }

            var options = new FixedOptionsMonitor(new TmdbOptions
            {
                DailySoftLimit = 2000,
                BurstLimitPer10Seconds = 25,
                MaxRetryOn429 = 2,
            });
            var configuration = new TmdbRateLimitConfiguration(databases, options);
            await configuration.InitializeAsync();
            await configuration.SaveAsync(expectedLimits);

            var reloadedConfiguration = new TmdbRateLimitConfiguration(databases, options);
            await reloadedConfiguration.InitializeAsync();
            var usage = await new TmdbRateLimitHandler(databases, reloadedConfiguration).GetUsageAsync();

            Assert.Equal(expectedLimits, usage.Limits);
            Assert.Equal(17, usage.RequestsToday);
            Assert.Equal(63, usage.RemainingToday);
            Assert.Equal(0, usage.RequestsInCurrentWindow);
            Assert.Equal(10, usage.RemainingInCurrentWindow);
            Assert.Equal(14, usage.History.Count);
            Assert.Equal(17, Assert.Single(usage.History, item => item.Day == DateOnly.FromDateTime(today)).Requests);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SaveAsync_NegativeDailyLimit_ThrowsWithoutChangingConfiguration()
    {
        var root = Path.Combine(Path.GetTempPath(), $"homecinema-rate-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databases = new SqliteFactory(Path.Combine(root, "cache.db"));
        var configuration = new TmdbRateLimitConfiguration(
            databases,
            new FixedOptionsMonitor(new TmdbOptions { DailySoftLimit = 2000, BurstLimitPer10Seconds = 25, MaxRetryOn429 = 2 }));
        var original = configuration.Current;

        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                configuration.SaveAsync(new TmdbRateLimitValues(-1, 10, 2)));
            Assert.Equal(original, configuration.Current);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private sealed class SqliteFactory(string path) : IDbContextFactory<CinemaDb>
    {
        public CinemaDb CreateDbContext() => new(new DbContextOptionsBuilder<CinemaDb>()
            .UseSqlite($"Data Source={path}")
            .Options);

        public Task<CinemaDb> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class FixedOptionsMonitor(TmdbOptions value) : IOptionsMonitor<TmdbOptions>
    {
        public TmdbOptions CurrentValue => value;

        public TmdbOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<TmdbOptions, string?> listener) => null;
    }
}
