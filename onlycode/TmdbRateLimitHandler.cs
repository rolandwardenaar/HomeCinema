using System.Collections.Concurrent;
using System.Net;
using HomeCinema.Models;
using Microsoft.Extensions.Options;

namespace HomeCinema.Services;

public sealed class TmdbRateLimitHandler(IOptionsMonitor<TmdbOptions> optionsMonitor) : DelegatingHandler
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<DateTimeOffset> _recentRequests = new();
    private DateOnly _utcDay = DateOnly.FromDateTime(DateTime.UtcNow);
    private int _dailyCount;

    public int DailyCount => Volatile.Read(ref _dailyCount);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var options = optionsMonitor.CurrentValue;
        int maxRetries = Math.Max(0, options.MaxRetryOn429);

        for (int attempt = 0; ; attempt++)
        {
            await AcquireSlotAsync(options, cancellationToken);

            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= maxRetries)
                return response;

            var retryAfter = response.Headers.RetryAfter?.Delta
                ?? TimeSpan.FromSeconds(Math.Min(30, 5 * (attempt + 1)));

            response.Dispose();
            await Task.Delay(retryAfter, cancellationToken);
        }
    }

    private async Task AcquireSlotAsync(TmdbOptions options, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            if (today != _utcDay)
            {
                _utcDay = today;
                _dailyCount = 0;
            }

            if (options.DailySoftLimit > 0 && _dailyCount >= options.DailySoftLimit)
                throw new TmdbDailyLimitExceededException(today, options.DailySoftLimit);

            var window = TimeSpan.FromSeconds(10);
            var now = DateTimeOffset.UtcNow;

            while (_recentRequests.TryPeek(out var oldest) && now - oldest >= window)
                _recentRequests.TryDequeue(out _);

            int burstLimit = Math.Max(1, options.BurstLimitPer10Seconds);
            if (_recentRequests.Count >= burstLimit && _recentRequests.TryPeek(out var earliest))
            {
                var delay = window - (now - earliest) + TimeSpan.FromMilliseconds(100);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }

            _dailyCount++;
            _recentRequests.Enqueue(DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed class TmdbDailyLimitExceededException(DateOnly day, int limit)
    : InvalidOperationException($"TMDB daglimiet ({limit}) bereikt voor {day:yyyy-MM-dd}.");