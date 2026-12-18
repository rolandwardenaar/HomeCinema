namespace HomeCinema.Models;

public sealed class TmdbRateLimitRecord
{
    public string UtcDay { get; set; } = "";
    public int RequestCount { get; set; }
    public string UpdatedAtUtc { get; set; } = "";
}

public sealed class TmdbRateLimitSettingsRecord
{
    public int Id { get; set; }
    public int DailySoftLimit { get; set; }
    public int BurstLimitPer10Seconds { get; set; }
    public int MaxRetryOn429 { get; set; }
}

public sealed record TmdbRateLimitValues(
    int DailySoftLimit,
    int BurstLimitPer10Seconds,
    int MaxRetryOn429);

public sealed record TmdbRateLimitDayUsage(DateOnly Day, int Requests);

public sealed record TmdbRateLimitUsage(
    TmdbRateLimitValues Limits,
    int RequestsToday,
    int? RemainingToday,
    int RequestsInCurrentWindow,
    int RemainingInCurrentWindow,
    IReadOnlyList<TmdbRateLimitDayUsage> History);
