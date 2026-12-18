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

public readonly record struct ScanCounts(int Read, int Reused, int AlreadyInLibrary = 0, int InBacklog = 0);

public sealed class LibraryScanner(IDbContextFactory<CinemaDb> databases, TmdbClient tmdb)
{
    /// <summary>
    /// Walks the library and calls <paramref name="onFile"/> for each video not already linked to a title.
    /// </summary>
    public async Task<ScanCounts> ScanFilesAsync(
        string root, IProgress<string>? progress, Action<ScannedFile> onFile, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Map niet gevonden: {root}");

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };

        // Every file is stored right after it was read, so an interrupted scan resumes where it stopped.
        await using var scanDb = await databases.CreateDbContextAsync(cancellationToken);
        var stored = await scanDb.ScannedFiles.AsNoTracking()
            .ToDictionaryAsync(item => item.FullPath, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var linkedPaths = (await scanDb.Files.AsNoTracking().Select(file => file.FullPath).ToListAsync(cancellationToken))
            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var backlogGroups = await scanDb.Backlog.AsNoTracking().Select(item => item.GroupJson).ToListAsync(cancellationToken);
        var backlogPaths = backlogGroups.Select(BacklogStore.ReadGroup).SelectMany(group => group.Files)
            .Select(file => Path.GetFullPath(file.FullPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reused = 0;
        var read = 0;
        var alreadyInLibrary = 0;
        var inBacklog = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NameParser.IsVideo(path))
                continue;
            var parsed = NameParser.Parse(root, path);
            if (parsed is null)
                continue;
            progress?.Report(path);
            if (linkedPaths.Contains(Path.GetFullPath(path)))
            {
                alreadyInLibrary++;
                continue;
            }
            if (backlogPaths.Contains(Path.GetFullPath(path)))
            {
                inBacklog++;
                continue;
            }

            var info = new FileInfo(path);
            var size = info.Length;
            var written = info.LastWriteTimeUtc.Ticks;
            ExifFacts exif;
            if (stored.TryGetValue(path, out var previous) && previous.SizeBytes == size && previous.LastWriteUtcTicks == written)
            {
                exif = new ExifFacts(previous.ExifTitle, previous.ExifDate, previous.ExifComment, previous.ExifMake, previous.ExifModel);
                reused++;
            }
            else
            {
                // EXIF comes from the file bytes, not from a sidecar or the filename.
                exif = FileExif.Read(path);
                await StoreAsync(scanDb, previous, path, size, written, exif, cancellationToken);
                read++;
            }

            parsed = NameParser.ApplyExif(parsed, exif);
            onFile(new ScannedFile(path, size, parsed, exif));
            // Only newly read files count, so a restarted scan keeps moving through the library.
            if (read >= 3000)
                break;
        }

        return new ScanCounts(read, reused, alreadyInLibrary, inBacklog);
    }

    private static async Task StoreAsync(
        CinemaDb db, ScannedFileRecord? previous, string path, long size, long written, ExifFacts exif, CancellationToken cancellationToken)
    {
        var row = new ScannedFileRecord
        {
            FullPath = path,
            SizeBytes = size,
            LastWriteUtcTicks = written,
            ExifTitle = exif.Title,
            ExifDate = exif.DateTaken,
            ExifComment = exif.Comment,
            ExifMake = exif.Make,
            ExifModel = exif.Model,
            ScannedAt = DateTimeOffset.UtcNow,
        };
        if (previous is null)
            db.ScannedFiles.Add(row);
        else
            db.Entry(row).State = EntityState.Modified;

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    public async Task<(int Titles, int Files)> SaveAsync(
        IEnumerable<(ScanGroup Group, TmdbHit Chosen)> selections,
        CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await SaveCoreAsync(db, selections, cancellationToken);
    }

    /// <summary>Verplaatst een backlogitem en zijn bestanden in één databasebewerking naar de bibliotheek.</summary>
    public async Task<(int Titles, int Files)> SaveBacklogAsync(Guid id, TmdbHit chosen, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var item = await db.Backlog.SingleAsync(entry => entry.Id == id, cancellationToken);
        var group = BacklogStore.ReadGroup(item.GroupJson);
        db.Backlog.Remove(item);
        return await SaveCoreAsync(db, [(group, chosen)], cancellationToken);
    }

    private async Task<(int Titles, int Files)> SaveCoreAsync(
        CinemaDb db, IEnumerable<(ScanGroup Group, TmdbHit Chosen)> selections, CancellationToken cancellationToken)
    {
        var titles = 0;
        var files = 0;
        foreach (var (group, chosen) in selections)
        {
            var details = await tmdb.DetailsAsync(chosen.MediaType, chosen.TmdbId, cancellationToken);
            var title = db.Titles.Local.FirstOrDefault(item => item.TmdbId == details.TmdbId && item.MediaType == details.MediaType)
                ?? await db.Titles.Include(item => item.Files)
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

            var seasons = new Dictionary<int, IReadOnlyDictionary<int, TmdbEpisode>>();
            foreach (var file in group.Files)
            {
                // FullPath is unique, so a file already stored under another title must be moved, not inserted again.
                var row = title.Files.FirstOrDefault(item => item.FullPath == file.FullPath)
                    ?? db.Files.Local.FirstOrDefault(item => item.FullPath == file.FullPath)
                    ?? await db.Files.FirstOrDefaultAsync(item => item.FullPath == file.FullPath, cancellationToken);
                if (row is null)
                {
                    row = new MediaFileRecord { Id = Guid.NewGuid(), FullPath = file.FullPath };
                    title.Files.Add(row);
                }
                else if (!title.Files.Contains(row))
                {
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
                row.EpisodeTitle = file.Name.EpisodeTitle;
                row.EpisodeOverview = null;
                if (details.MediaType == "tv" && file.Name.Season is { } season && file.Name.Episode is { } number)
                {
                    if (!seasons.TryGetValue(season, out var episodes))
                        seasons[season] = episodes = await TrySeasonAsync(details.TmdbId, season, cancellationToken);
                    if (episodes.TryGetValue(number, out var known))
                    {
                        row.EpisodeTitle = string.IsNullOrWhiteSpace(known.Name) ? row.EpisodeTitle : known.Name;
                        row.EpisodeOverview = string.IsNullOrWhiteSpace(known.Overview) ? null : known.Overview;
                    }
                }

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

    // Episode names are a bonus: a TMDB failure for one season must not block saving the files.
    private async Task<IReadOnlyDictionary<int, TmdbEpisode>> TrySeasonAsync(int tvId, int season, CancellationToken cancellationToken)
    {
        try
        {
            return await tmdb.SeasonAsync(tvId, season, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return new Dictionary<int, TmdbEpisode>();
        }
    }
    }
