namespace HomeCinema.Models;

public sealed class TmdbOptions
{
    public const string SectionName = "Tmdb";

    public string BaseUrl { get; init; } = "https://api.themoviedb.org/3/";
    public string BearerToken { get; init; } = string.Empty;
    public string DefaultLanguage { get; init; } = "nl-NL";
    public string DefaultRegion { get; init; } = "NL";
    public int DailySoftLimit { get; init; } = 2000;
    public int BurstLimitPer10Seconds { get; init; } = 25;
    public int MaxRetryOn429 { get; init; } = 2;
    public int CacheDays { get; init; } = 90;
}