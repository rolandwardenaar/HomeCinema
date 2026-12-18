using HomeCinema.Services;
using Microsoft.AspNetCore.Components.Web;

namespace HomeCinema.Components.Pages
{
    public partial class Unmatched
    {
        private readonly Dictionary<string, SearchInput> inputs = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource lifetime = new();
        private List<GroupEntry> rows = [];
        private (int Titles, int Files)? saved;
        private string? error;
        private bool saving;
        private bool backlogSaved;
        private bool disposed;

        private sealed class SearchInput
        {
            public string Query { get; set; } = "";
            public string Year { get; set; } = "";
            public string? Message { get; set; }
            public bool Busy { get; set; }
        }

        protected override void OnInitialized()
        {
            Reload();
            _ = RefreshLoopAsync();
        }

        private void Reload() =>
            rows = Workflow.Groups().Where(row => row.NeedsReview).ToList();

        private SearchInput InputFor(GroupEntry row)
        {
            if (!inputs.TryGetValue(row.Key, out var input))
            {
                input = new SearchInput { Query = row.Title, Year = row.Year?.ToString() ?? "" };
                inputs[row.Key] = input;
            }

            return input;
        }

        // Follows the background jobs, so a title that is still being looked up shows up here when it turns out unmatched.
        private async Task RefreshLoopAsync()
        {
            var seen = Workflow.Version;
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                while (await timer.WaitForNextTickAsync(lifetime.Token))
                {
                    var current = Workflow.Version;
                    if (current == seen)
                        continue;
                    seen = current;
                    await InvokeAsync(() =>
                    {
                        if (disposed)
                            return;
                        Reload();
                        StateHasChanged();
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task OnKey(GroupEntry row, KeyboardEventArgs args)
        {
            if (args.Key == "Enter")
                await SearchAsync(row);
        }

        private async Task SearchAsync(GroupEntry row)
        {
            var input = InputFor(row);
            var query = input.Query.Trim();
            if (query.Length == 0 || input.Busy)
                return;

            int? year = null;
            if (!string.IsNullOrWhiteSpace(input.Year))
            {
                if (!int.TryParse(input.Year.Trim(), out var parsed) || parsed is < 1888 or > 2100)
                {
                    input.Message = "Vul een geldig jaar in, of laat het leeg.";
                    return;
                }

                year = parsed;
            }

            input.Busy = true;
            input.Message = null;
            error = null;
            try
            {
                var count = await Workflow.SearchManualAsync(row.Key, query, year, lifetime.Token);
                input.Message = count == 0 ? $"Geen treffer voor '{query}'. Probeer een kortere of andere zoekterm." : null;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                input.Message = $"Zoeken mislukt: {ex.Message}";
            }
            finally
            {
                input.Busy = false;
            }

            if (!disposed)
                Reload();
        }

        private async Task MoveToBacklogAsync(GroupEntry row)
        {
            var input = InputFor(row);
            if (input.Busy || saving)
                return;
            int? year = null;
            if (!string.IsNullOrWhiteSpace(input.Year))
            {
                if (!int.TryParse(input.Year.Trim(), out var parsed) || parsed is < 1888 or > 2100)
                {
                    input.Message = "Vul een geldig jaar in, of laat het leeg.";
                    return;
                }
                year = parsed;
            }

            input.Busy = true;
            input.Message = null;
            try
            {
                await Workflow.MoveToBacklogAsync(row.Key, Backlog, input.Query, year, lifetime.Token);
                backlogSaved = true;
                Reload();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                input.Message = $"Opslaan in backlog mislukt: {ex.Message}";
            }
            finally
            {
                input.Busy = false;
            }
        }

        private async Task Save()
        {
            if (saving || rows.Any(row => InputFor(row).Busy))
                return;
            saving = true;
            error = null;
            try
            {
                var picks = rows
                    .Where(row => row.Include && row.Chosen is not null)
                    .Select(row => (Row: row, Group: row.ToGroup(), Chosen: row.Chosen!))
                    .ToList();
                saved = await Scanner.SaveAsync(picks.Select(pick => (pick.Group, pick.Chosen)), lifetime.Token);
                Workflow.Remove(picks.Select(pick => pick.Row.Key));
                Reload();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                saving = false;
            }
        }

        public void Dispose()
        {
            disposed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        }
    }
}
