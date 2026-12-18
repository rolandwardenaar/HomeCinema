using HomeCinema.Services;

namespace HomeCinema.Components.Pages;

public partial class Backlog
{
    private readonly CancellationTokenSource lifetime = new();
    private List<BacklogRow>? rows;
    private string? error;

    private sealed class BacklogRow
    {
        public Guid Id { get; init; }
        public required ScanGroup Group { get; init; }
        public string Query { get; set; } = "";
        public string Year { get; set; } = "";
        public IReadOnlyList<TmdbHit> Hits { get; set; } = [];
        public int Pick { get; set; }
        public bool Busy { get; set; }
        public bool ConfirmDelete { get; set; }
        public string? Message { get; set; }
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var items = await Store.ListAsync(lifetime.Token);
            rows = items.Select(item => new BacklogRow
            {
                Id = item.Id,
                Group = BacklogStore.ReadGroup(item.GroupJson),
                Query = item.Query,
                Year = item.SearchYear?.ToString() ?? "",
            }).ToList();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            error = $"Backlog laden mislukt: {ex.Message}";
        }
    }

    private static void ClearResults(BacklogRow row)
    {
        row.Hits = [];
        row.Message = null;
    }

    private static bool TryYear(BacklogRow row, out int? year)
    {
        year = null;
        if (string.IsNullOrWhiteSpace(row.Query))
        {
            row.Message = "Vul een zoekterm in.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(row.Year))
        {
            if (!int.TryParse(row.Year.Trim(), out var parsed) || parsed is < 1888 or > 2100)
            {
                row.Message = "Vul een geldig jaar in, of laat het leeg.";
                return false;
            }
            year = parsed;
        }
        return true;
    }

    private async Task SaveTerms(BacklogRow row)
    {
        if (row.Busy || !TryYear(row, out var year))
            return;
        row.Busy = true;
        try
        {
            await Store.UpdateSearchAsync(row.Id, row.Query, year, lifetime.Token);
            row.Message = "Zoektermen bewaard.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.Message = $"Zoektermen bewaren mislukt: {ex.Message}"; }
        finally { row.Busy = false; }
    }

    private async Task Search(BacklogRow row)
    {
        if (row.Busy || !TryYear(row, out var year))
            return;
        row.Busy = true;
        row.Hits = [];
        row.Message = null;
        try
        {
            await Store.UpdateSearchAsync(row.Id, row.Query, year, lifetime.Token);
            if (!Tmdb.IsConfigured)
                throw new InvalidOperationException("Geen TMDB-token. Zet Tmdb__ReadToken.");
            row.Hits = await Tmdb.SearchAsync(row.Query.Trim(), year, row.Group.Kind, lifetime.Token);
            row.Pick = 0;
            row.Message = row.Hits.Count == 0 ? "Geen treffer. Probeer een andere zoekterm." : null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.Message = $"Zoeken mislukt: {ex.Message}"; }
        finally { row.Busy = false; }
    }

    private async Task SaveToLibrary(BacklogRow row)
    {
        if (row.Busy || row.Hits.Count == 0)
            return;
        row.Busy = true;
        try
        {
            await Scanner.SaveBacklogAsync(row.Id, row.Hits[row.Pick], lifetime.Token);
            rows!.Remove(row);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.Message = $"Opslaan in bibliotheek mislukt: {ex.Message}"; }
        finally { row.Busy = false; }
    }

    private async Task Delete(BacklogRow row)
    {
        if (row.Busy)
            return;
        row.Busy = true;
        try
        {
            await Store.DeleteAsync(row.Id, lifetime.Token);
            rows!.Remove(row);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.Message = $"Verwijderen mislukt: {ex.Message}"; }
        finally { row.Busy = false; }
    }

    public ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
