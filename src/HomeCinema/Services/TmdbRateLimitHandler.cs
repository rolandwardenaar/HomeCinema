using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using HomeCinema.Data;
using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeCinema.Services;

public sealed class TmdbRateLimitHandler(
    IDbContextFactory<CinemaDb> databases,
    TmdbRateLimitConfiguration configuration) : DelegatingHandler
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<DateTimeOffset> _recent = new();
    private string? _cachedDay;
    private int _cachedCount;

    public int CurrentDailyCount
    {
        get
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            return _cachedDay == today ? Volatile.Read(ref _cachedCount) : 0;
        }
    }

    public async Task<TmdbRateLimitUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTime.UtcNow;
            var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_cachedDay != today)
            {
                var dayCount = await ReadDayCountAsync(today, cancellationToken);
                Volatile.Write(ref _cachedCount, dayCount);
                _cachedDay = today;
            }

            var window = TimeSpan.FromSeconds(10);
            var nowOffset = DateTimeOffset.UtcNow;
            while (_recent.TryPeek(out var oldest) && nowOffset - oldest >= window)
                _recent.TryDequeue(out _);

            var firstDay = DateOnly.FromDateTime(now).AddDays(-13);
            var firstDayText = firstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await using var db = await databases.CreateDbContextAsync(cancellationToken);
            var counts = await db.TmdbRateLimits.FromSqlInterpolated(
                    $"SELECT * FROM \"TmdbRateLimits\" WHERE \"UtcDay\" >= {firstDayText}")
                .AsNoTracking()
                .ToDictionaryAsync(item => item.UtcDay, item => item.RequestCount, cancellationToken);
            var history = Enumerable.Range(0, 14)
                .Select(offset => DateOnly.FromDateTime(now).AddDays(offset - 13))
                .Select(day => new TmdbRateLimitDayUsage(
                    day,
                    counts.GetValueOrDefault(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))
                .ToArray();
            var limits = configuration.Current;

            return new TmdbRateLimitUsage(
                limits,
                _cachedCount,
                limits.DailySoftLimit == 0 ? null : Math.Max(0, limits.DailySoftLimit - _cachedCount),
                _recent.Count,
                Math.Max(0, limits.BurstLimitPer10Seconds - _recent.Count),
                history);
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var cfg = configuration.Current;
        var maxRetries = Math.Max(0, cfg.MaxRetryOn429);

        for (var attempt = 0; ; attempt++)
        {
            await AcquireSlotAsync(cfg, cancellationToken);

            using var attemptRequest = CloneRequest(request);
            var response = await base.SendAsync(attemptRequest, cancellationToken);

            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= maxRetries)
                return response;

            var delay = GetRetryDelay(response, attempt);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
        }
    }

    private async Task AcquireSlotAsync(TmdbRateLimitValues cfg, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var day = DateTime.UtcNow.ToString("yyyy-MM-dd");
            if (_cachedDay != day)
            {
                var dayCount = await ReadDayCountAsync(day, ct);
                Volatile.Write(ref _cachedCount, dayCount);
                _cachedDay = day;
            }

            if (cfg.DailySoftLimit > 0 && _cachedCount >= cfg.DailySoftLimit)
                throw new InvalidOperationException($"TMDB-daglimiet ({cfg.DailySoftLimit}) bereikt voor {day}.");

            var window = TimeSpan.FromSeconds(10);
            var now = DateTimeOffset.UtcNow;
            while (_recent.TryPeek(out var oldest) && now - oldest >= window)
                _recent.TryDequeue(out _);

            var burst = Math.Max(1, cfg.BurstLimitPer10Seconds);
            if (_recent.Count >= burst && _recent.TryPeek(out var earliest))
            {
                var wait = window - (now - earliest) + TimeSpan.FromMilliseconds(100);
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, ct);
            }

            var nextCount = _cachedCount + 1;
            await PersistDayCountAsync(day, nextCount, ct);

            Volatile.Write(ref _cachedCount, nextCount);
            _recent.Enqueue(DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;

        if (retryAfter?.Date is { } date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero)
                return diff;
        }

        return TimeSpan.FromSeconds(Math.Min(30, 5 * (attempt + 1)));
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (source.Content is not null)
        {
            var ms = new MemoryStream();
            source.Content.CopyTo(ms, null, CancellationToken.None);
            ms.Position = 0;
            var contentClone = new StreamContent(ms);
            foreach (var header in source.Content.Headers)
                contentClone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            clone.Content = contentClone;
        }

        return clone;
    }

    private async Task<int> ReadDayCountAsync(string day, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var rows = await db.Database
            .SqlQuery<int>($"SELECT \"RequestCount\" AS \"Value\" FROM \"TmdbRateLimits\" WHERE \"UtcDay\" = {day}")
            .ToListAsync(ct);
        return rows.FirstOrDefault();
    }

    private async Task PersistDayCountAsync(string day, int count, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToString("O");
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "TmdbRateLimits" ("UtcDay", "RequestCount", "UpdatedAtUtc")
            VALUES ({0}, {1}, {2})
            ON CONFLICT("UtcDay") DO UPDATE SET
                "RequestCount" = excluded."RequestCount",
                "UpdatedAtUtc" = excluded."UpdatedAtUtc"
            """,
            [day, count, now], ct);
    }
}