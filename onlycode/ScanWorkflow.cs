namespace HomeCinema.Services;

public enum LookupState { Pending, Done, Failed }

public sealed record JobStatus(bool Running, string Message, string? Error = null, int Done = 0, int Total = 0)
{
    public static JobStatus Idle { get; } = new(false, "");
}

/// <summary>
/// One title (film or series) found during a scan, with the files that belong to it and its The Movie Database candidates.
/// Written by the background jobs and read by the UI, so every access to shared state is synchronized.
/// </summary>
public sealed class GroupEntry
{
    private readonly object gate = new();
    private readonly List<ScannedFile> files = [];
    private string title;
    private int? year;
    private volatile LookupState lookup = LookupState.Pending;
    private volatile IReadOnlyList<TmdbHit> candidates = [];

    public GroupEntry(string key, ScannedFile first)
    {
        Key = key;
        Kind = key.StartsWith("tv:", StringComparison.Ordinal) ? "tv" : first.Name.Kind;
        title = first.Name.Title;
        year = first.Name.Year;
        files.Add(first);
    }

    public string Key { get; }
    public string Kind { get; }
    public LookupState Lookup => lookup;
    public string? LookupError { get; private set; }
    public IReadOnlyList<TmdbHit> Candidates => candidates;
    public bool Include { get; set; }
    public int Pick { get; set; }
    public bool ManuallySearched { get; private set; }
    private volatile bool reviewRequested;

    /// <summary>True when the title requires a manual review on the review page.</summary>
    public bool NeedsReview => lookup == LookupState.Done && (reviewRequested || ManuallySearched || candidates.Count == 0);

    public string Title
    {
        get { lock (gate) return title; }
    }

    public int? Year
    {
        get { lock (gate) return year; }
    }

    /// <summary>The group title first, then the other names its files suggest (file name, folder name, EXIF).</summary>
    public IReadOnlyList<string> SearchTitles
    {
        get
        {
            lock (gate)
                return NameParser.DistinctTitles([title, .. files.SelectMany(file => file.Name.SearchTitles)]);
        }
    }

    public IReadOnlyList<ScannedFile> Files
    {
        get { lock (gate) return files.ToArray(); }
    }

    public TmdbHit? Chosen
    {
        get
        {
            var hits = candidates;
            return hits.Count == 0 ? null : hits[Math.Clamp(Pick, 0, hits.Count - 1)];
        }
    }

    public static string KeyOf(ScannedFile file) =>
        file.Name.Kind == "tv" || file.Name.Season is not null || file.Name.Episode is not null
            ? $"tv:{file.Name.Title.ToLowerInvariant()}"
            : $"mv:{file.Name.Title.ToLowerInvariant()}:{file.Name.Year}";

    public void Add(ScannedFile file)
    {
        lock (gate)
        {
            var index = files.FindIndex(item => string.Equals(item.FullPath, file.FullPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                files[index] = file;
            else
                files.Add(file);
            if (file.Name.Title.Length > title.Length)
                title = file.Name.Title;
            year ??= file.Name.Year;
        }
    }

    public void Complete(IReadOnlyList<TmdbHit> hits, bool manual = false)
    {
        candidates = hits;
        Pick = 0;
        Include = manual ? hits.Count > 0 : hits.FirstOrDefault() is { Score: >= 0.62 };
        LookupError = null;
        ManuallySearched |= manual;
        lookup = LookupState.Done;
    }

    /// <summary>Moves a completed automatic match to manual review without selecting it for saving.</summary>
    public bool RequestReview()
    {
        if (lookup != LookupState.Done || candidates.Count == 0)
            return false;

        Include = false;
        reviewRequested = true;
        return true;
    }

    public void Fail(string message)
    {
        LookupError = message;
        lookup = LookupState.Failed;
    }

    public void Retry()
    {
        LookupError = null;
        lookup = LookupState.Pending;
    }

    public ScanGroup ToGroup() => new(Key, Title, Year, Kind, Files, candidates);
}

/// <summary>
/// Runs the file scan and the The Movie Database lookup as two independent background jobs. It is a singleton, so
/// the jobs keep running when the user leaves the page, and each job has its own cancel.
/// </summary>
public sealed class ScanWorkflow(LibraryScanner scanner, TmdbClient tmdb) : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, GroupEntry> groups = new(StringComparer.Ordinal);
    private readonly Queue<GroupEntry> pending = new();
    private CancellationTokenSource? scanCts;
    private CancellationTokenSource? titlesCts;
    private volatile JobStatus scanStatus = JobStatus.Idle;
    private volatile JobStatus titlesStatus = JobStatus.Idle;
    private long version;
    private string? root;
    private bool disposed;
    private bool backlogWriting;

    public JobStatus ScanStatus => scanStatus;
    public JobStatus TitlesStatus => titlesStatus;

    /// <summary>Increases on every change, so the UI can refresh only when something happened.</summary>
    public long Version => Interlocked.Read(ref version);

    public string? Root
    {
        get { lock (gate) return root; }
    }

    public bool CanStartTitles
    {
        get
        {
            lock (gate)
                return !disposed && !titlesStatus.Running && (pending.Count > 0 || groups.Values.Any(item => item.Lookup == LookupState.Failed));
        }
    }

    public IReadOnlyList<GroupEntry> Groups()
    {
        lock (gate)
            return groups.Values.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public bool StartScan(string folder)
    {
        CancellationTokenSource cts;
        lock (gate)
        {
            if (disposed || scanStatus.Running || backlogWriting)
                return false;
            if (!string.Equals(root, folder, StringComparison.OrdinalIgnoreCase))
            {
                groups.Clear();
                pending.Clear();
                root = folder;
            }

            cts = scanCts = new CancellationTokenSource();
            scanStatus = new JobStatus(true, "Scan gestart...");
        }

        Touch();
        _ = Task.Run(() => RunScanAsync(folder, cts));
        StartTitles();
        return true;
    }

    public bool StartTitles()
    {
        CancellationTokenSource cts;
        lock (gate)
        {
            if (disposed || titlesStatus.Running)
                return false;
            foreach (var entry in groups.Values.Where(item => item.Lookup == LookupState.Failed))
            {
                entry.Retry();
                pending.Enqueue(entry);
            }

            if (pending.Count == 0 && !scanStatus.Running)
                return false;
            cts = titlesCts = new CancellationTokenSource();
            titlesStatus = new JobStatus(true, "Titels ophalen gestart...");
        }

        Touch();
        _ = Task.Run(() => RunTitlesAsync(cts));
        return true;
    }

    /// <summary>Moves an existing automatic match to the manual review page.</summary>
    public bool RequestReview(string key)
    {
        lock (gate)
        {
            if (!groups.TryGetValue(key, out var entry) || !entry.RequestReview())
                return false;
        }

        Touch();
        return true;
    }

    /// <summary>Searches The Movie Database with terms typed by the user and stores the hits on the title.</summary>
    public async Task<int> SearchManualAsync(string key, string query, int? year, CancellationToken cancellationToken)
    {
        GroupEntry? entry;
        lock (gate)
            groups.TryGetValue(key, out entry);
        if (entry is null)
            return 0;

        var hits = await tmdb.SearchAsync(query.Trim(), year, entry.Kind, cancellationToken);
        entry.Complete(hits, manual: true);
        Touch();
        return hits.Count;
    }

    /// <summary>Bewaart een volledige scangroep en verwijdert die pas daarna uit de werkvoorraad.</summary>
    public async Task MoveToBacklogAsync(string key, BacklogStore backlog, string query, int? year, CancellationToken cancellationToken)
    {
        GroupEntry entry;
        lock (gate)
        {
            if (disposed || scanStatus.Running || backlogWriting)
                throw new InvalidOperationException("Wacht tot de scan en het opslaan in de backlog klaar zijn.");
            if (!groups.TryGetValue(key, out entry!) || !entry.NeedsReview)
                throw new InvalidOperationException("Deze titel is niet meer beschikbaar voor de backlog.");
            backlogWriting = true;
        }

        try
        {
            await backlog.AddAsync(entry.ToGroup(), query, year, cancellationToken);
            lock (gate)
                groups.Remove(key);
            Touch();
        }
        finally
        {
            lock (gate)
                backlogWriting = false;
        }
    }

    public void CancelScan()
    {
        lock (gate)
            scanCts?.Cancel();
    }

    public void CancelTitles()
    {
        lock (gate)
            titlesCts?.Cancel();
    }

    public void Remove(IEnumerable<string> keys)
    {
        lock (gate)
        {
            foreach (var key in keys)
                groups.Remove(key);
        }

        Touch();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            scanCts?.Cancel();
            titlesCts?.Cancel();
        }
    }

    private async Task RunScanAsync(string folder, CancellationTokenSource cts)
    {
        var files = 0;
        var withExif = 0;
        try
        {
            var progress = new SyncProgress(message =>
            {
                scanStatus = new JobStatus(true, message, null, files);
                Touch();
            });
            var counts = await scanner.ScanFilesAsync(folder.Trim(), progress, file =>
            {
                files++;
                if (file.Exif.HasSignal)
                    withExif++;
                Add(file);
            }, cts.Token);
            scanStatus = new JobStatus(false,
                $"Scan klaar: {files} nog niet gekoppelde bestanden, {withExif} met EXIF ({counts.Reused} uit eerdere scan); {counts.AlreadyInLibrary} al in de bibliotheek overgeslagen; {counts.InBacklog} in de backlog overgeslagen.", null, files, files);
        }
        catch (OperationCanceledException)
        {
            scanStatus = new JobStatus(false, $"Scan gestopt na {files} bestanden.", null, files);
        }
        catch (Exception ex)
        {
            scanStatus = new JobStatus(false, "Scan mislukt.", ex.Message, files);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(scanCts, cts))
                    scanCts = null;
                cts.Dispose();
            }

            Touch();
        }
    }

    private async Task RunTitlesAsync(CancellationTokenSource cts)
    {
        var done = 0;
        var failed = 0;
        string? lastError = null;
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                // Read before dequeuing: when the scan was already finished, an empty queue is really the end.
                var scanActive = scanStatus.Running;
                GroupEntry? next;
                int left;
                lock (gate)
                {
                    pending.TryDequeue(out next);
                    left = pending.Count;
                }

                if (next is null)
                {
                    if (!scanActive)
                        break;
                    titlesStatus = new JobStatus(true, "Wachten op nieuwe titels uit de scan...", null, done, done);
                    Touch();
                    await Task.Delay(250, cts.Token);
                    continue;
                }

                titlesStatus = new JobStatus(true, $"The Movie Database {done + 1}/{done + left + 1}: {next.Title}", null, done, done + left + 1);
                Touch();
                try
                {
                    next.Complete(await tmdb.SearchAsync(next.SearchTitles, next.Year, next.Kind, cts.Token));
                    done++;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    lock (gate)
                        pending.Enqueue(next);
                    throw;
                }
                catch (Exception ex)
                {
                    next.Fail(ex.Message);
                    failed++;
                    lastError = ex.Message;
                }

                Touch();
            }

            titlesStatus = new JobStatus(false, $"Titels klaar: {done} opgehaald.",
                failed == 0 ? null : $"{failed} mislukt: {lastError}", done, done);
        }
        catch (OperationCanceledException)
        {
            int left;
            lock (gate)
                left = pending.Count;
            titlesStatus = new JobStatus(false, $"Titels ophalen gestopt na {done}, {left} wachten nog.",
                failed == 0 ? null : $"{failed} mislukt: {lastError}", done, done + left);
        }
        catch (Exception ex)
        {
            titlesStatus = new JobStatus(false, "Titels ophalen mislukt.", ex.Message, done);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(titlesCts, cts))
                    titlesCts = null;
                cts.Dispose();
            }

            Touch();
        }
    }

    private void Add(ScannedFile file)
    {
        var key = GroupEntry.KeyOf(file);
        lock (gate)
        {
            if (groups.TryGetValue(key, out var entry))
            {
                entry.Add(file);
            }
            else
            {
                entry = new GroupEntry(key, file);
                groups[key] = entry;
                pending.Enqueue(entry);
            }
        }

        Touch();
    }

    private void Touch() => Interlocked.Increment(ref version);

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
