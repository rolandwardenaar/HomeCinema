using System.Net.Http.Headers;
using System.Text.Json;
using HomeCinema.Models;
using Microsoft.Extensions.Options;

namespace HomeCinema.Services;

public sealed record TmdbHit(
    int TmdbId,
    string MediaType,
    string Title,
    string? OriginalTitle,
    string Overview,
    int? Year,
    double? Rating,
    string? PosterPath,
    double Score);

public sealed record TmdbDetails(
    int TmdbId,
    string MediaType,
    string Title,
    string? OriginalTitle,
    string Overview,
    string Tagline,
    int? Year,
    int? RuntimeMinutes,
    double? Rating,
    int? VoteCount,
    string? Certification,
    string? CertificationRegion,
    string? PosterPath,
    string? BackdropPath,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Keywords,
    string? Status,
    int? NumberOfSeasons,
    int? NumberOfEpisodes);

public sealed record TmdbEpisode(int Number, string Name, string Overview, string? AirDate);

public sealed class TmdbClient(HttpClient http, IConfiguration configuration, IOptionsMonitor<TmdbOptions> options)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Token);

    private string? Token =>
        configuration["Tmdb:ReadToken"] is { Length: > 0 } configured
            ? configured
            : configuration["TMDB_READ_TOKEN"];

    /// <summary>
    /// Searches with the first title and, unless that already gives a confident hit, with the other titles too.
    /// Hits from the other titles are scored a little lower, so the best guess keeps priority.
    /// </summary>
    public async Task<IReadOnlyList<TmdbHit>> SearchAsync(IReadOnlyList<string> titles, int? year, string kind, CancellationToken cancellationToken)
    {
        const double confident = 0.9;
        const double alternativePenalty = 0.9;
        var merged = new Dictionary<string, TmdbHit>();
        for (var index = 0; index < titles.Count; index++)
        {
            if (index > 0 && merged.Values.Any(item => item.Score >= confident))
                break;

            foreach (var hit in await SearchAsync(titles[index], year, kind, cancellationToken))
            {
                var candidate = index == 0 ? hit : hit with { Score = Math.Round(hit.Score * alternativePenalty, 2) };
                var key = $"{candidate.MediaType}:{candidate.TmdbId}";
                if (!merged.TryGetValue(key, out var previous) || candidate.Score > previous.Score)
                    merged[key] = candidate;
            }
        }

        return merged.Values.OrderByDescending(item => item.Score).Take(4).ToList();
    }

    public async Task<IReadOnlyList<TmdbHit>> SearchAsync(string title, int? year, string kind, CancellationToken cancellationToken)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(title))
            return [];

        // File names often carry leftover release text after the title; retry with fewer trailing words.
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var minimum = Math.Min(words.Length, 2);
        for (var count = words.Length; count >= minimum && words.Length - count <= 6; count--)
        {
            var query = string.Join(' ', words.Take(count));
            var hits = await SearchVariantAsync(query, title, year, kind, cancellationToken);
            if (hits.Count > 0)
                return hits;
        }

        return [];
    }

    private async Task<IReadOnlyList<TmdbHit>> SearchVariantAsync(string title, string guess, int? year, string kind, CancellationToken cancellationToken)
    {
        var order = kind switch
        {
            "tv" => new[] { "tv", "movie" },
            "movie" => new[] { "movie", "tv" },
            _ => new[] { "movie", "tv" },
        };

        var found = new Dictionary<string, TmdbHit>();
        foreach (var mediaType in order)
        {
            var useYear = kind == "unknown" || kind == mediaType ? year : null;
            foreach (var hit in await SearchOneAsync(mediaType, title, useYear, cancellationToken))
            {
                var score = Score(guess, year, hit.Title, hit.OriginalTitle, hit.Year);
                if (mediaType != kind && kind != "unknown")
                    score = Math.Max(0, score - 0.06);
                var candidate = hit with { Score = Math.Round(score, 2) };
                var key = $"{candidate.MediaType}:{candidate.TmdbId}";
                if (!found.TryGetValue(key, out var previous) || candidate.Score > previous.Score)
                    found[key] = candidate;
            }

            if (kind != "unknown" && found.Values.Any(item => item.Score >= 0.8))
                break;
        }

        return found.Values.OrderByDescending(item => item.Score).Take(4).ToList();
    }

    public async Task<TmdbDetails> DetailsAsync(string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        if (mediaType == "tv")
        {
            using var document = await GetAsync($"/tv/{tmdbId}", new Dictionary<string, string?>
            {
                ["append_to_response"] = "content_ratings,keywords",
            }, cancellationToken);
            var root = document.RootElement;
            var cert = Prefer(root.GetProperty("content_ratings").GetProperty("results").EnumerateArray()
                .Select(row => (Region: row.GetProperty("iso_3166_1").GetString() ?? "", Value: row.GetProperty("rating").GetString() ?? "")));
            var runtime = root.TryGetProperty("episode_run_time", out var runtimes) && runtimes.GetArrayLength() > 0
                ? runtimes[0].GetInt32()
                : (int?)null;
            return Map(root, "tv", root.GetProperty("name").GetString() ?? "Onbekende serie", root.GetProperty("original_name").GetString(),
                root.GetProperty("first_air_date").GetString(), runtime, cert, root.GetProperty("status").GetString(),
                NullableInt(root, "number_of_seasons"), NullableInt(root, "number_of_episodes"), Keywords(root, "results"));
        }

        using var movie = await GetAsync($"/movie/{tmdbId}", new Dictionary<string, string?>
        {
            ["append_to_response"] = "release_dates,keywords",
        }, cancellationToken);
        var movieRoot = movie.RootElement;
        var pairs = movieRoot.GetProperty("release_dates").GetProperty("results").EnumerateArray().SelectMany(result =>
            result.GetProperty("release_dates").EnumerateArray()
                .Where(row => row.TryGetProperty("certification", out var cert) && !string.IsNullOrWhiteSpace(cert.GetString()))
                .Select(row => (Region: result.GetProperty("iso_3166_1").GetString() ?? "", Value: row.GetProperty("certification").GetString() ?? "")));
        return Map(movieRoot, "movie", movieRoot.GetProperty("title").GetString() ?? "Onbekende film",
            movieRoot.GetProperty("original_title").GetString(), movieRoot.GetProperty("release_date").GetString(),
            NullableInt(movieRoot, "runtime"), Prefer(pairs), null, null, null, Keywords(movieRoot, "keywords"));
    }

    /// <summary>All episodes of one season of a series by episode number; empty when TMDB does not know the season.</summary>
    public async Task<IReadOnlyDictionary<int, TmdbEpisode>> SeasonAsync(int tvId, int season, CancellationToken cancellationToken)
    {
        var document = await GetAsync($"/tv/{tvId}/season/{season}", [], cancellationToken, notFoundAsNull: true);
        if (document is null)
            return new Dictionary<int, TmdbEpisode>();

        using (document)
        {
            var episodes = new Dictionary<int, TmdbEpisode>();
            if (!document.RootElement.TryGetProperty("episodes", out var list))
                return episodes;
            foreach (var item in list.EnumerateArray())
            {
                if (NullableInt(item, "episode_number") is not { } number)
                    continue;
                var overview = item.TryGetProperty("overview", out var text) ? text.GetString() ?? "" : "";
                episodes[number] = new TmdbEpisode(
                    number,
                    item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                    overview.Length > 1200 ? overview[..1200] : overview,
                    item.TryGetProperty("air_date", out var air) ? air.GetString() : null);
            }

            return episodes;
        }
    }

    private async Task<List<TmdbHit>> SearchOneAsync(string mediaType, string title, int? year, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["query"] = title,
            ["include_adult"] = "false",
        };
        if (year is not null && mediaType == "movie")
            parameters["year"] = year.Value.ToString();
        if (year is not null && mediaType == "tv")
            parameters["first_air_date_year"] = year.Value.ToString();

        using var document = await GetAsync($"/search/{mediaType}", parameters, cancellationToken);
        var results = document.RootElement.GetProperty("results");
        if (results.GetArrayLength() == 0 && year is not null)
        {
            using var retry = await GetAsync($"/search/{mediaType}", new Dictionary<string, string?>
            {
                ["query"] = title,
                ["include_adult"] = "false",
            }, cancellationToken);
            return ReadHits(retry.RootElement.GetProperty("results"), mediaType);
        }

        return ReadHits(results, mediaType);
    }

    private static List<TmdbHit> ReadHits(JsonElement results, string mediaType)
    {
        var hits = new List<TmdbHit>();
        foreach (var item in results.EnumerateArray().Take(5))
        {
            var title = mediaType == "movie"
                ? item.GetProperty("title").GetString()
                : item.GetProperty("name").GetString();
            var original = mediaType == "movie"
                ? item.GetProperty("original_title").GetString()
                : item.GetProperty("original_name").GetString();
            var date = mediaType == "movie"
                ? item.GetProperty("release_date").GetString()
                : item.GetProperty("first_air_date").GetString();
            hits.Add(new TmdbHit(
                item.GetProperty("id").GetInt32(),
                mediaType,
                title ?? "Onbekend",
                original,
                (item.GetProperty("overview").GetString() ?? "") is var overview && overview.Length > 320 ? overview[..320] : overview,
                YearOf(date),
                item.TryGetProperty("vote_average", out var rating) ? rating.GetDouble() : null,
                item.GetProperty("poster_path").GetString(),
                0));
        }

        return hits;
    }

    private Task<JsonDocument> GetAsync(string path, Dictionary<string, string?> parameters, CancellationToken cancellationToken)
        => GetAsync(path, parameters, cancellationToken, notFoundAsNull: false)!;

    private async Task<JsonDocument?> GetAsync(string path, Dictionary<string, string?> parameters, CancellationToken cancellationToken, bool notFoundAsNull)
    {
        var token = Token ?? throw new InvalidOperationException("Geen TMDB-token. Zet Tmdb__ReadToken.");
        var query = new List<string> { "language=nl-NL" };
        foreach (var (key, value) in parameters)
        {
            if (!string.IsNullOrWhiteSpace(value))
                query.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        }

        var configuredBaseUrl = options.CurrentValue.BaseUrl;
        var baseUri = http.BaseAddress
            ?? new Uri(string.IsNullOrWhiteSpace(configuredBaseUrl) ? "https://api.themoviedb.org/3/" : configuredBaseUrl);
        if (!baseUri.AbsoluteUri.EndsWith('/'))
            baseUri = new Uri(baseUri.AbsoluteUri + "/");

        var requestUri = new Uri(baseUri, $"{path.TrimStart('/')}?{string.Join('&', query)}");

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (notFoundAsNull && response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static TmdbDetails Map(
        JsonElement root, string mediaType, string title, string? original, string? date, int? runtime,
        (string? Certification, string? Region) cert, string? status, int? seasons, int? episodes, IReadOnlyList<string> keywords)
    {
        var overview = root.GetProperty("overview").GetString() ?? "";
        return new TmdbDetails(
            root.GetProperty("id").GetInt32(),
            mediaType,
            title,
            original,
            overview.Length > 1200 ? overview[..1200] : overview,
            root.TryGetProperty("tagline", out var tagline) ? tagline.GetString() ?? "" : "",
            YearOf(date),
            runtime,
            root.TryGetProperty("vote_average", out var rating) ? rating.GetDouble() : null,
            NullableInt(root, "vote_count"),
            cert.Certification,
            cert.Region,
            root.GetProperty("poster_path").GetString(),
            root.GetProperty("backdrop_path").GetString(),
            root.GetProperty("genres").EnumerateArray().Select(genre => genre.GetProperty("name").GetString() ?? "").Where(name => name.Length > 0).ToList(),
            keywords,
            status,
            seasons,
            episodes);
    }

    private static IReadOnlyList<string> Keywords(JsonElement root, string arrayName)
    {
        if (!root.TryGetProperty("keywords", out var bag) || !bag.TryGetProperty(arrayName, out var array))
            return [];
        return array.EnumerateArray().Select(item => item.GetProperty("name").GetString() ?? "").Where(name => name.Length > 0).Take(16).ToList();
    }

    private static (string? Certification, string? Region) Prefer(IEnumerable<(string Region, string Value)> pairs)
    {
        var list = pairs.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)).ToList();
        foreach (var region in new[] { "NL", "DE", "GB", "US" })
        {
            var match = list.FirstOrDefault(pair => pair.Region == region);
            if (!string.IsNullOrWhiteSpace(match.Value))
                return (match.Value, match.Region);
        }

        var first = list.FirstOrDefault();
        return string.IsNullOrWhiteSpace(first.Value) ? (null, null) : (first.Value, first.Region);
    }

    private static int? NullableInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static int? YearOf(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date[..4], out var year) ? year : null;

    private static double Score(string guess, int? guessYear, string title, string? original, int? year)
    {
        var score = Math.Max(Similarity(guess, title), original is null ? 0 : Similarity(guess, original));
        if (guessYear is null || year is null)
            return Math.Min(0.99, score);
        var delta = Math.Abs(guessYear.Value - year.Value);
        var bonus = delta == 0 ? 0.08 : delta == 1 ? 0.03 : delta > 2 ? -0.16 : 0;
        return Math.Clamp(score + bonus, 0, 0.99);
    }

    private static double Similarity(string leftRaw, string rightRaw)
    {
        var left = Norm(leftRaw);
        var right = Norm(rightRaw);
        if (left.Length == 0 || right.Length == 0)
            return 0;
        if (left == right)
            return 0.9;
        if (left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal))
            return 0.78;
        var leftTokens = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(token => token.Length > 1).ToHashSet();
        var rightTokens = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(token => token.Length > 1).ToHashSet();
        if (leftTokens.Count == 0 || rightTokens.Count == 0)
            return 0;
        var shared = leftTokens.Count(rightTokens.Contains);
        var union = leftTokens.Union(rightTokens).Count();
        return union == 0 ? 0 : shared / (double)union * 0.86;
    }

    private static string Norm(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value.Normalize(System.Text.NormalizationForm.FormD).ToLowerInvariant())
        {
            if (character is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                builder.Append(character);
            else if (char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark)
                builder.Append(' ');
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}