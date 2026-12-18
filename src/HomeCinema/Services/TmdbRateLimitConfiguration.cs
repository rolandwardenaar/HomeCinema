using HomeCinema.Data;
using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeCinema.Services;

public sealed class TmdbRateLimitConfiguration(
    IDbContextFactory<CinemaDb> databases,
    IOptionsMonitor<TmdbOptions> options)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TmdbRateLimitValues? _current;

    public TmdbRateLimitValues Current =>
        Volatile.Read(ref _current) ?? FromOptions(options.CurrentValue);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await databases.CreateDbContextAsync(cancellationToken);
            var saved = await db.TmdbRateLimitSettings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
            Volatile.Write(ref _current, saved is null
                ? FromOptions(options.CurrentValue)
                : new TmdbRateLimitValues(saved.DailySoftLimit, saved.BurstLimitPer10Seconds, saved.MaxRetryOn429));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(TmdbRateLimitValues values, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.DailySoftLimit < 0)
            throw new ArgumentOutOfRangeException(nameof(values), "De daglimiet moet 0 of hoger zijn.");
        if (values.BurstLimitPer10Seconds < 1)
            throw new ArgumentOutOfRangeException(nameof(values), "De limiet per 10 seconden moet minimaal 1 zijn.");
        if (values.MaxRetryOn429 < 0)
            throw new ArgumentOutOfRangeException(nameof(values), "Het aantal retries moet 0 of hoger zijn.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await databases.CreateDbContextAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO "TmdbRateLimitSettings" ("Id", "DailySoftLimit", "BurstLimitPer10Seconds", "MaxRetryOn429")
                VALUES (1, {0}, {1}, {2})
                ON CONFLICT("Id") DO UPDATE SET
                    "DailySoftLimit" = excluded."DailySoftLimit",
                    "BurstLimitPer10Seconds" = excluded."BurstLimitPer10Seconds",
                    "MaxRetryOn429" = excluded."MaxRetryOn429"
                """,
                [values.DailySoftLimit, values.BurstLimitPer10Seconds, values.MaxRetryOn429],
                cancellationToken);
            Volatile.Write(ref _current, values);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TmdbRateLimitValues FromOptions(TmdbOptions options) =>
        new(options.DailySoftLimit, options.BurstLimitPer10Seconds, options.MaxRetryOn429);
}
