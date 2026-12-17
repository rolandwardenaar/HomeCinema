using HomeCinema.Services;

namespace HomeCinema.Components.Pages
{
    public partial class Scan
    {
        private string root = "";
        private string? error;
        private bool saving;
        private bool disposed;
        private bool ScannerConfigured;
        private (int Titles, int Files)? saved;
        private List<GroupEntry> rows = [];
        private int reviewCount;
        private readonly CancellationTokenSource lifetime = new();

        private void Reload()
        {
            var all = Workflow.Groups();
            rows = all.Where(row => !row.NeedsReview).ToList();
            reviewCount = all.Count - rows.Count;
        }

        protected override void OnInitialized()
        {
            root = Workflow.Root ?? Configuration["Library:Root"] ?? @"\\OUDEGA1D\roland\Speelfilms";
            ScannerConfigured = !string.IsNullOrWhiteSpace(Configuration["Tmdb:ReadToken"]) ||
                !string.IsNullOrWhiteSpace(Configuration["TMDB_READ_TOKEN"]);
            Reload();
            _ = RefreshLoopAsync();
        }

        // The jobs live in ScanWorkflow; this page only follows them and stops following when it is closed.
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
                        rows = Workflow.Groups().ToList();
                        StateHasChanged();
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void StartScan()
        {
            error = null;
            saved = null;
            Workflow.StartScan(root.Trim());
            rows = Workflow.Groups().ToList();
        }

        private async Task Save()
        {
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
                rows = Workflow.Groups().ToList();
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

        private static string ExifLine(ExifFacts facts) =>
            string.Join(" · ", new[] { facts.Title, facts.DateTaken, facts.Comment, facts.Make, facts.Model }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }
}
