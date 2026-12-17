using System.Text.Json;
using HomeCinema.Data;
using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeCinema.Services;

public sealed record ScannedFile(string FullPath, long SizeBytes, ParsedName Name, ExifFacts Exif);

public sealed record ScanGroup(
    string Key,
    string Title,
    int? Year,
    string Kind,
    IReadOnlyList<ScannedFile> Files,
    IReadOnlyList<TmdbHit> Candidates)
{
    public TmdbHit? Best => Candidates.FirstOrDefault();
}

public sealed class LibraryScanner(IDbContextFactory<CinemaDb> databases, TmdbClient tmdb)
{
    public async Task<IReadOnlyList<ScanGroup>> ScanAsync(string root, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Map niet gevonden: {root}");

        var scanned = new List<ScannedFile>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };
        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NameParser.IsVideo(path))
                continue;
            var parsed = NameParser.Parse(root, path);
            if (parsed is null)
                continue;

            // EXIF comes from the file bytes, not from a sidecar or the filename.
            var exif = FileExif.Read(path);
            parsed = NameParser.ApplyExif(parsed, exif);
            scanned.Add(new ScannedFile(path, new FileInfo(path).Length, parsed, exif));
            if (scanned.Count % 25 == 0)
                progress?.Report($"{scanned.Count} bestanden gelezen, EXIF uit het bestand.");
            if (scanned.Count >= 3000)
                break;
        }

        var groups = Group(scanned);
        var ready = new List<ScanGroup>(groups.Count);
        for (var index = 0; index < groups.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[index];
            progress?.Report($"The Movie Database {index + 1}/{groups.Count}: {group.Title}");
            var candidates = await tmdb.SearchAsync(group.Title, group.Year, group.Kind, cancellationToken);
            ready.Add(group with { Candidates = candidates });
        }

        return ready;
    }

    public async Task<(int Titles, int Files)> SaveAsync(
        IEnumerable<(ScanGroup Group, TmdbHit Chosen)> selections,
        CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var titles = 0;
        var files = 0;
        foreach (var (group, chosen) in selections)
        {
            var details = await tmdb.DetailsAsync(chosen.MediaType, chosen.TmdbId, cancellationToken);
            var title = await db.Titles.Include(item => item.Files)
                .FirstOrDefaultAsync(item => item.TmdbId == details.TmdbId && item.MediaType == details.MediaType, cancellationToken);
            if (title is null)
            {
                title = new TitleRecord { Id = Guid.NewGuid() };
                db.Titles.Add(title);
            }

            title.TmdbId = details.TmdbId;
            title.MediaType = details.MediaType;
            title.Title = details.Title;
            title.OriginalTitle = details.OriginalTitle;
            title.Overview = details.Overview;
            title.Tagline = details.Tagline;
            title.Year = details.Year;
            title.RuntimeMinutes = details.RuntimeMinutes;
            title.Rating = details.Rating;
            title.VoteCount = details.VoteCount;
            title.Certification = details.Certification;
            title.CertificationRegion = details.CertificationRegion;
            title.PosterPath = details.PosterPath;
            title.BackdropPath = details.BackdropPath;
            title.GenresJson = JsonSerializer.Serialize(details.Genres);
            title.KeywordsJson = JsonSerializer.Serialize(details.Keywords);
            title.Status = details.Status;
            title.NumberOfSeasons = details.NumberOfSeasons;
            title.NumberOfEpisodes = details.NumberOfEpisodes;
            title.UpdatedAt = DateTimeOffset.UtcNow;
            titles++;

            foreach (var file in group.Files)
            {
                var row = title.Files.FirstOrDefault(item => item.FullPath == file.FullPath)
                    ?? db.Files.Local.FirstOrDefault(item => item.FullPath == file.FullPath);
                if (row is null)
                {
                    row = new MediaFileRecord { Id = Guid.NewGuid(), FullPath = file.FullPath };
                    title.Files.Add(row);
                }

                row.FolderName = file.Name.FolderName;
                row.FileName = file.Name.FileName;
                row.Extension = file.Name.Extension;
                row.SizeBytes = file.SizeBytes;
                row.GuessedTitle = file.Name.Title;
                row.GuessedYear = file.Name.Year;
                row.Kind = file.Name.Kind;
                row.Season = file.Name.Season;
                row.Episode = file.Name.Episode;
                row.ExifTitle = file.Exif.Title;
                row.ExifDate = file.Exif.DateTaken;
                row.ExifComment = file.Exif.Comment;
                row.ExifMake = file.Exif.Make;
                row.ExifModel = file.Exif.Model;
                files++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return (titles, files);
    }

    private static List<ScanGroup> Group(List<ScannedFile> files)
    {
        var map = new Dictionary<string, List<ScannedFile>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var key = file.Name.Kind == "tv" || file.Name.Season is not null || file.Name.Episode is not null
                ? $"tv:{file.Name.Title.ToLowerInvariant()}"
                : $"mv:{file.Name.Title.ToLowerInvariant()}:{file.Name.Year}";
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add(file);
        }

        return map.Select(pair =>
        {
            var first = pair.Value[0].Name;
            var title = pair.Value.Select(item => item.Name.Title).OrderByDescending(value => value.Length).First();
            var year = pair.Value.Select(item => item.Name.Year).FirstOrDefault(value => value is not null);
            var kind = pair.Value.Any(item => item.Name.Kind == "tv") ? "tv" : first.Kind;
            return new ScanGroup(pair.Key, title, year, kind, pair.Value, []);
        }).OrderBy(group => group.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
