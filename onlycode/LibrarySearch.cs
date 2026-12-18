using System.Text.Json;
using HomeCinema.Models;

namespace HomeCinema.Services;

public enum LibraryMediaType { All, Movie, Series, Episode }
public enum LibraryStyle { All, Animation, StopMotion }

public sealed record LibrarySearchFilter(
    string? Query = null,
    int? Year = null,
    string? Genre = null,
    double? MinimumRating = null,
    LibraryMediaType MediaType = LibraryMediaType.All,
    LibraryStyle Style = LibraryStyle.All,
    int? ViewerAge = null,
    LibraryCertification? Certification = null);

public sealed record LibraryCertification(string Value, string? Region);
public sealed record LibraryEntry(TitleRecord Title, IReadOnlyList<string> Genres, IReadOnlyList<string> Keywords);
public sealed record EpisodeResult(TitleRecord Title, MediaFileRecord File);
public sealed record LibrarySearchResult(IReadOnlyList<TitleRecord> Titles, IReadOnlyList<EpisodeResult> Episodes);

/// <summary>Zoekt uitsluitend in de eerder uit de lokale bibliotheek geladen gegevens.</summary>
public static class LibrarySearch
{
    public static LibraryEntry Index(TitleRecord title) => new(
        title,
        JsonSerializer.Deserialize<List<string>>(title.GenresJson) ?? throw new JsonException("Genres bevatten geen JSON-lijst."),
        JsonSerializer.Deserialize<List<string>>(title.KeywordsJson) ?? throw new JsonException("Tags bevatten geen JSON-lijst."));

    public static LibrarySearchResult Find(IEnumerable<LibraryEntry> entries, LibrarySearchFilter filter)
    {
        var query = filter.Query?.Trim() ?? "";
        var titles = new List<TitleRecord>();
        var episodes = new List<EpisodeResult>();
        foreach (var entry in entries)
        {
            var title = entry.Title;
            if (filter.Year is not null && title.Year != filter.Year ||
                filter.MinimumRating is not null && (title.Rating is null || title.Rating < filter.MinimumRating) ||
                filter.ViewerAge is { } age && !SuitableForAge(title, age) ||
                filter.Certification is { } certification && CertificationOf(title) != certification ||
                !string.IsNullOrWhiteSpace(filter.Genre) && !entry.Genres.Contains(filter.Genre, StringComparer.OrdinalIgnoreCase) ||
                filter.Style == LibraryStyle.Animation && !entry.Genres.Any(IsAnimation) ||
                filter.Style == LibraryStyle.StopMotion && !entry.Keywords.Any(IsStopMotion))
                continue;

            var titleMatches = query.Length == 0 || Contains(title.Title, query) || Contains(title.OriginalTitle, query);
            if (titleMatches && (filter.MediaType == LibraryMediaType.All ||
                filter.MediaType == LibraryMediaType.Movie && title.MediaType == "movie" ||
                filter.MediaType == LibraryMediaType.Series && title.MediaType == "tv"))
                titles.Add(title);

            if (title.MediaType != "tv" || filter.MediaType is not (LibraryMediaType.All or LibraryMediaType.Episode) ||
                filter.MediaType == LibraryMediaType.All && query.Length == 0)
                continue;

            foreach (var file in title.Files.Where(file => file.Episode is not null))
            {
                if (filter.MediaType == LibraryMediaType.Episode && titleMatches ||
                    query.Length > 0 && (Contains(file.EpisodeTitle, query) || Contains(file.FileName, query)))
                    episodes.Add(new EpisodeResult(title, file));
            }
        }

        return new LibrarySearchResult(titles, episodes);
    }

    /// <summary>Geeft de opgeslagen classificatie en regio in een vergelijkbare vorm terug.</summary>
    public static LibraryCertification? CertificationOf(TitleRecord title) =>
        string.IsNullOrWhiteSpace(title.Certification)
            ? null
            : new LibraryCertification(title.Certification.Trim().ToUpperInvariant(),
                string.IsNullOrWhiteSpace(title.CertificationRegion) ? null : title.CertificationRegion.Trim().ToUpperInvariant());

    private static bool SuitableForAge(TitleRecord title, int age)
    {
        var certification = CertificationOf(title);
        if (certification?.Region != "NL" || age < 0)
            return false;

        // Alleen bekende Nederlandse classificaties mogen als leeftijdsgrens worden geïnterpreteerd.
        var minimumAge = certification.Value switch
        {
            "AL" or "0" or "0+" => 0,
            "6" or "6+" => 6,
            "9" or "9+" => 9,
            "12" or "12+" => 12,
            "14" or "14+" => 14,
            "16" or "16+" => 16,
            "18" or "18+" => 18,
            _ => (int?)null,
        };
        return minimumAge is not null && minimumAge <= age;
    }

    private static bool Contains(string? value, string query) =>
        value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsAnimation(string genre) =>
        genre.Equals("Animatie", StringComparison.OrdinalIgnoreCase) ||
        genre.Equals("Animation", StringComparison.OrdinalIgnoreCase);

    private static bool IsStopMotion(string keyword) =>
        keyword.Replace("-", " ", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .Contains("stopmotion", StringComparison.OrdinalIgnoreCase);
}
