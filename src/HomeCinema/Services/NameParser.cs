using System.Text.RegularExpressions;

namespace HomeCinema.Services;

public sealed record ParsedName(
    string RelativePath,
    string FolderName,
    string FileName,
    string Extension,
    string Title,
    int? Year,
    string Kind,
    int? Season,
    int? Episode,
    bool WeakTitle,
    IReadOnlyList<string>? Alternatives = null,
    string? EpisodeTitle = null)
{
    /// <summary>The chosen title first, then other usable titles (file name, folder name, EXIF) to try when searching.</summary>
    public IReadOnlyList<string> SearchTitles =>
        NameParser.DistinctTitles([Title, .. Alternatives ?? []]);
}

public static partial class NameParser
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "mp4", "avi", "m4v", "wmv", "mov", "ts", "m2ts", "mpg", "mpeg", "webm", "iso", "vob", "m2v", "flv", "divx",
    };

    private static readonly HashSet<string> RootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "speelfilms", "films", "film", "movies", "movie", "series", "serie", "tv", "shows",
        "downloads", "download", "video", "videos", "media", "bibliotheek", "homecinema",
    };

    public static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path).TrimStart('.'));

    public static ParsedName? Parse(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        return ParseRelative(relative);
    }

    public static ParsedName? ParseRelative(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var fileName = parts[^1];
        if (fileName.StartsWith('.') || SampleOrTrailer().IsMatch(fileName))
            return null;

        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (!VideoExtensions.Contains(extension))
            return null;

        int? seasonFromFolder = null;
        var meaningful = new List<string>();
        foreach (var folder in parts[..^1])
        {
            if (folder.Length == 2 && folder[1] == ':')
                continue;
            var season = SeasonFolder().Match(folder.Trim());
            if (season.Success)
            {
                seasonFromFolder = int.Parse(season.Groups[1].Value);
                continue;
            }
            if (!RootNames.Contains(folder.Trim()))
                meaningful.Add(folder);
        }

        var folderName = meaningful.Count == 0 ? "" : meaningful[^1];
        // "Firefly Season 1" names the series and the season at once.
        var folderTitleSource = folderName;
        var folderSeries = SeasonSuffix().Match(folderName.Trim());
        if (folderSeries.Success)
        {
            seasonFromFolder = int.Parse(folderSeries.Groups[2].Value);
            folderTitleSource = folderSeries.Groups[1].Value;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var episode = EpisodeToken().Match(stem);
        if (!episode.Success)
            episode = EpisodeCross().Match(stem);

        int? seasonNumber = episode.Success ? int.Parse(episode.Groups[1].Value) : seasonFromFolder;
        int? episodeNumber = episode.Success ? int.Parse(episode.Groups[2].Value) : null;
        // With an episode token the series name is in front of it and the episode name behind it.
        var fileClean = episode.Success ? CleanRelease(stem[..episode.Index]) : CleanRelease(stem);
        var episodeTitle = episode.Success ? EpisodeTitleAfter(stem[(episode.Index + episode.Length)..]) : null;
        var folderClean = string.IsNullOrWhiteSpace(folderTitleSource)
            ? (Title: "", Year: (int?)null)
            : CleanRelease(folderTitleSource);

        var title = fileClean.Title;
        var year = fileClean.Year ?? folderClean.Year;
        if ((IsWeak(title) || IsAbbreviationOf(title, folderClean.Title)) && !IsWeak(folderClean.Title))
        {
            title = folderClean.Title;
            year = fileClean.Year ?? folderClean.Year;
        }
        else if (!IsWeak(folderClean.Title) && folderClean.Title.Length > title.Length &&
                 Normalize(folderClean.Title).Contains(Normalize(title), StringComparison.Ordinal))
        {
            title = folderClean.Title;
            year ??= folderClean.Year;
        }

        if (string.IsNullOrWhiteSpace(title))
            title = string.IsNullOrWhiteSpace(folderClean.Title) ? stem : folderClean.Title;

        var kind = episodeNumber is not null || seasonFromFolder is not null
            ? "tv"
            : year is not null ? "movie" : "unknown";

        return new ParsedName(normalized, folderName, fileName, extension, title.Trim(), year, kind, seasonNumber, episodeNumber, IsWeak(title),
            DistinctTitles([fileClean.Title, folderClean.Title]).Where(item => !string.Equals(Compact(item), Compact(title), StringComparison.Ordinal)).ToList(),
            episodeTitle);
    }

    // Everything from the first release marker on (resolution, source, codec) is not part of the episode name.
    private static string? EpisodeTitleAfter(string text)
    {
        var spaced = Dots().Replace(text, " ");
        var marker = ReleaseMarker().Match(spaced);
        if (marker.Success)
            spaced = spaced[..marker.Index];
        var cleaned = CleanRelease(spaced).Title;
        return IsWeak(cleaned) ? null : cleaned;
    }

    public static ParsedName ApplyExif(ParsedName parsed, ExifFacts exif)
    {
        var title = parsed.Title;
        var year = parsed.Year;
        var weak = parsed.WeakTitle;
        var alternatives = parsed.Alternatives;
        if (!string.IsNullOrWhiteSpace(exif.Title))
        {
            var cleaned = CleanRelease(exif.Title);
            if (!IsWeak(cleaned.Title) && (weak || cleaned.Title.Length > title.Length))
            {
                alternatives = [.. alternatives ?? [], title];
                title = cleaned.Title;
                year ??= cleaned.Year;
                weak = false;
            }
            else if (!IsWeak(cleaned.Title))
            {
                alternatives = [.. alternatives ?? [], cleaned.Title];
            }
        }

        year ??= YearIn(exif.DateTaken);
        return parsed with { Title = title, Year = year, WeakTitle = weak, Alternatives = alternatives };
    }

    /// <summary>Removes weak, empty and repeated (ignoring case and punctuation) titles, keeping the first of each.</summary>
    internal static List<string> DistinctTitles(IEnumerable<string> titles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var title in titles)
        {
            var trimmed = title.Trim();
            if (trimmed.Length == 0 || IsWeak(trimmed) || !seen.Add(Compact(trimmed)))
                continue;
            result.Add(trimmed);
        }

        return result;
    }

    public static (string Title, int? Year) CleanRelease(string raw)
    {
        var text = Dots().Replace(raw, " ");
        text = LeadingSequenceNumber().Replace(text, "", 1);
        text = EpisodeToken().Replace(text, " ");
        text = EpisodeCross().Replace(text, " ");

        var hasDvdRip = text.Contains("DVD", StringComparison.OrdinalIgnoreCase)
            || text.Contains("DVDRip", StringComparison.OrdinalIgnoreCase);
        var dvdIndex = text.IndexOf("DVD", StringComparison.OrdinalIgnoreCase);
        if (dvdIndex < 0)
            dvdIndex = text.IndexOf("DVDRip", StringComparison.OrdinalIgnoreCase);
        if (dvdIndex > 0)
            text = text[..dvdIndex];

        var dvdRip = DvdRipTag().Match(text);
        if (dvdRip.Success && dvdRip.Index > 0)
            text = text[..dvdRip.Index];

        // Everything from the first resolution/source/codec/audio token on is release info (streamer, group, etc.).
        string? tail = null;
        var marker = ReleaseMarker().Match(text);
        if (marker.Success && marker.Index > 0)
        {
            tail = text[marker.Index..];
            text = text[..marker.Index];
        }

        text = Noise().Replace(text, " ");
        text = Whitespace().Replace(text, " ").Trim();

        int? year = null;
        var bracket = BracketYear().Match(text);
        if (bracket.Success)
        {
            year = int.Parse(bracket.Groups[1].Value);
            text = text.Replace(bracket.Value, " ", StringComparison.Ordinal);
        }

        var curly = CurlyYear().Match(text);
        if (curly.Success)
        {
            year ??= int.Parse(curly.Groups[1].Value);
            text = text.Replace(curly.Value, " ", StringComparison.Ordinal);
        }

        if (hasDvdRip)
            text = TrailingEditionNumber().Replace(text, " ");

        var paren = ParenYear().Match(text);
        if (paren.Success)
        {
            year ??= int.Parse(paren.Groups[1].Value);
            text = text.Replace(paren.Value, " ", StringComparison.Ordinal);
        }
        else if (year is null)
        {
            var trailing = TrailingYear().Match(text);
            if (trailing.Success && trailing.Groups[1].Value.Trim().Length >= 1)
            {
                year = int.Parse(trailing.Groups[2].Value);
                text = trailing.Groups[1].Value;
            }
            else
            {
                var middle = MiddleYear().Match(text);
                if (middle.Success && middle.Index > 0)
                {
                    year = int.Parse(middle.Value);
                    text = text.Replace(middle.Value, " ", StringComparison.Ordinal);
                }
            }
        }

        if (year is null && tail is not null)
        {
            var tailYear = BareYear().Match(tail);
            if (tailYear.Success)
                year = int.Parse(tailYear.Value);
        }

        text = Parentheses().Replace(text, " ");
        text = Brackets().Replace(text, " ");
        text = CurlyBraces().Replace(text, " ");
        if (year is not null && (text.Contains("DVD Rip", StringComparison.OrdinalIgnoreCase)
            || text.Contains("DVDRip", StringComparison.OrdinalIgnoreCase)
            || DvdRipTag().IsMatch(text)))
            text = DottedEditionNumber().Replace(text, " ");
        if (year is not null)
            text = LanguageTag().Replace(text, " ");
        text = Whitespace().Replace(text, " ").Trim(' ', '-', '–', '—', ':');
        return (text, year);
    }

    private static int? YearIn(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var match = AnyYear().Match(value);
        return match.Success ? int.Parse(match.Value) : null;
    }

    private static bool IsWeak(string title)
    {
        var trimmed = title.Trim();
        return trimmed.Length < 2 || WeakTitle().IsMatch(trimmed);
    }

    // Scene file names like "dmd-40yearoldv-cd1" are squashed fragments of the real title that sits in the folder name.
    private static bool IsAbbreviationOf(string fileTitle, string folderTitle)
    {
        if (fileTitle.Any(char.IsWhiteSpace))
            return false;

        var folderCompact = Compact(folderTitle);
        if (folderCompact.Length == 0 || folderCompact == Compact(fileTitle))
            return false;

        return NonAlphanumeric().Split(fileTitle).Any(token =>
            token.Length >= 4 && folderCompact.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string Compact(string value) =>
        NonAlphanumeric().Replace(value, "").ToLowerInvariant();

    private static string Normalize(string value) =>
        Whitespace().Replace(value.ToLowerInvariant(), " ").Trim();

    [GeneratedRegex(@"\b(sample|trailer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SampleOrTrailer();

    [GeneratedRegex(@"^(?:season|seizoen|staffel|serie|s)\s*0*(\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolder();

    [GeneratedRegex(@"^(.+?)[\s._-]+(?:season|seizoen|staffel|series)\s*0*(\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonSuffix();

    [GeneratedRegex(@"\bS(\d{1,2})\s*E(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeToken();

    [GeneratedRegex(@"\b(\d{1,2})x(\d{2,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeCross();

    [GeneratedRegex(@"[._]+")]
    private static partial Regex Dots();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NonAlphanumeric();

    [GeneratedRegex(@"\((19\d{2}|20\d{2})\)")]
    private static partial Regex ParenYear();

    [GeneratedRegex(@"^(.*?)(?:\s+)(19\d{2}|20\d{2})\s*$")]
    private static partial Regex TrailingYear();

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"(?:19|20)\d{2}")]
    private static partial Regex AnyYear();

    [GeneratedRegex(@"^(video|movie|film|speelfilm|sample|trailer|extra|extras|cd\d|disc\d|part\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex WeakTitle();

    [GeneratedRegex(@"\b(?:720p|1080[pi]|2160p|480p|576p|4k|uhd|bluray|blu[\s-]?ray|bdrip|brrip|dvdrip|dvd(?:[\s.-]*rip)?|webrip|web[\s-]?dl|webdl|hdtv|hdrip|remux|x264|x265|h\s?264|h\s?265|hevc|xvid|divx|dts|aac\d*|ac3|eac3|ddp?\d+|truehd|atmos|flac|av1|proper|repack|extended|unrated|hdr10\+?|hdr|10bits?|8bits?|hi10p|nf|amzn|dsnp|hmax|atvp|hulu|nlsubbed|yify|rarbg|dutch|subs|sample|cd[1-9]|disc[1-9]|part[1-9])\b", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    [GeneratedRegex(@"\b(?:720p|1080[pi]|2160p|480p|576p|4k|uhd|bluray|blu[\s-]?ray|bdrip|brrip|dvd(?:[\s-]?rip)?|dvdrip|webrip|web[\s-]?dl|webdl|hdtv|hdrip|remux|telesync|\bt s\b|\bcam\b|\bscr\b|x264|x265|h\s?264|h\s?265|hevc|xvid|av1|aac\d*|ac3|eac3|ddp?\d+|dts|truehd|atmos|flac|hdr10\+?|10bits?|8bits?|hi10p)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseMarker();

    [GeneratedRegex(@"\b(?:19|20)\d{2}\b")]
    private static partial Regex BareYear();

    [GeneratedRegex(@"\b(?:19|20)\d{2}\b")]
    private static partial Regex MiddleYear();

    [GeneratedRegex(@"\{\s*((?:19|20)\d{2})\s*\}")]
    private static partial Regex CurlyYear();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex CurlyBraces();

    [GeneratedRegex(@"\b(?:french|english|hindi|spanish|castellano|german|italian|korean|japanese|portuguese|russian|thai|swedish|norwegian|danish|finnish|polish|turkish|arabic|hebrew|multi|dubbed)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageTag();

    [GeneratedRegex(@"^\s*\d{1,2}\s*[-.]+\s*")]
    private static partial Regex LeadingSequenceNumber();

    [GeneratedRegex(@"\bdvd(?:[\s.-]*rip)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex DvdRipTag();

    [GeneratedRegex(@"\b\d+(?:[\.\s]+\d+)\b")]
    private static partial Regex DottedEditionNumber();

    [GeneratedRegex(@"\s+\d+(?:\s+\d+)\s*$")]
    private static partial Regex TrailingEditionNumber();

    [GeneratedRegex(@"\[\s*((?:19|20)\d{2})\s*\]")]
    private static partial Regex BracketYear();
}
