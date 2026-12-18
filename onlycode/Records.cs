namespace HomeCinema.Models;

public sealed class TitleRecord
{
    public Guid Id { get; set; }
    public int TmdbId { get; set; }
    public string MediaType { get; set; } = "movie";
    public string Title { get; set; } = "";
    public string? OriginalTitle { get; set; }
    public string Overview { get; set; } = "";
    public string Tagline { get; set; } = "";
    public int? Year { get; set; }
    public int? RuntimeMinutes { get; set; }
    public double? Rating { get; set; }
    public int? VoteCount { get; set; }
    public string? Certification { get; set; }
    public string? CertificationRegion { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public string GenresJson { get; set; } = "[]";
    public string KeywordsJson { get; set; } = "[]";
    public string? Status { get; set; }
    public int? NumberOfSeasons { get; set; }
    public int? NumberOfEpisodes { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<MediaFileRecord> Files { get; set; } = [];
}

/// <summary>
/// Intermediate scan result for one media file, stored right after it was read so a restarted scan can skip it.
/// </summary>
public sealed class ScannedFileRecord
{
    public string FullPath { get; set; } = "";
    public long SizeBytes { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string? ExifTitle { get; set; }
    public string? ExifDate { get; set; }
    public string? ExifComment { get; set; }
    public string? ExifMake { get; set; }
    public string? ExifModel { get; set; }
    public DateTimeOffset ScannedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class MediaFileRecord
{
    public Guid Id { get; set; }
    public Guid TitleId { get; set; }
    public TitleRecord? Title { get; set; }
    public string FullPath { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
    public string GuessedTitle { get; set; } = "";
    public int? GuessedYear { get; set; }
    public string Kind { get; set; } = "unknown";
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? EpisodeTitle { get; set; }
    public string? EpisodeOverview { get; set; }
    public string? ExifTitle { get; set; }
    public string? ExifDate { get; set; }
    public string? ExifComment { get; set; }
    public string? ExifMake { get; set; }
    public string? ExifModel { get; set; }
}
