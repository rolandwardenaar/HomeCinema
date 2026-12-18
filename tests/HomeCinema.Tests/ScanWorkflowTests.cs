using System.Net;
using System.Text;
using HomeCinema.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeCinema.Tests;

public class ScanWorkflowTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task StartScan_FindsFilesAndLooksUpTitlesInParallel()
    {
        var root = LibraryScannerTests.NewRoot();
        await File.WriteAllBytesAsync(Path.Combine(root, "Inception (2010).mkv"), []);
        await File.WriteAllBytesAsync(Path.Combine(root, "Heat (1995).mkv"), []);
        using var http = new HttpClient(new EmptyResultsHandler());
        using var workflow = CreateWorkflow(http, root);

        try
        {
            Assert.True(workflow.StartScan(root));
            await Until(() => !workflow.ScanStatus.Running && !workflow.TitlesStatus.Running);

            var groups = workflow.Groups();
            Assert.Equal(2, groups.Count);
            Assert.All(groups, group => Assert.Equal(LookupState.Done, group.Lookup));
            Assert.Null(workflow.ScanStatus.Error);
            Assert.Null(workflow.TitlesStatus.Error);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task CancelTitles_DoesNotStopScan_AndStartTitlesResumesPendingTitles()
    {
        var root = LibraryScannerTests.NewRoot();
        await File.WriteAllBytesAsync(Path.Combine(root, "Inception (2010).mkv"), []);
        await File.WriteAllBytesAsync(Path.Combine(root, "Heat (1995).mkv"), []);
        var handler = new EmptyResultsHandler { Blocked = true };
        using var http = new HttpClient(handler);
        using var workflow = CreateWorkflow(http, root);

        try
        {
            workflow.StartScan(root);
            await handler.FirstRequest.Task.WaitAsync(Wait);

            workflow.CancelTitles();
            await Until(() => !workflow.TitlesStatus.Running);
            await Until(() => !workflow.ScanStatus.Running);

            Assert.Null(workflow.ScanStatus.Error);
            Assert.Contains("Scan klaar", workflow.ScanStatus.Message);
            Assert.Equal(2, workflow.Groups().Count);
            Assert.All(workflow.Groups(), group => Assert.Equal(LookupState.Pending, group.Lookup));
            Assert.True(workflow.CanStartTitles);

            handler.Release();
            Assert.True(workflow.StartTitles());
            await Until(() => !workflow.TitlesStatus.Running);

            Assert.All(workflow.Groups(), group => Assert.Equal(LookupState.Done, group.Lookup));
            Assert.False(workflow.CanStartTitles);
        }
        finally
        {
            handler.Release();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task CancelScan_DoesNotStopTitles_ForFilesAlreadyFound()
    {
        var root = LibraryScannerTests.NewRoot();
        foreach (var name in new[] { "Inception (2010).mkv", "Heat (1995).mkv", "Alien (1979).mkv" })
            await File.WriteAllBytesAsync(Path.Combine(root, name), []);
        var handler = new EmptyResultsHandler { Blocked = true };
        using var http = new HttpClient(handler);
        using var workflow = CreateWorkflow(http, root);

        try
        {
            workflow.StartScan(root);
            await handler.FirstRequest.Task.WaitAsync(Wait);
            await Until(() => !workflow.ScanStatus.Running);

            workflow.CancelScan();
            Assert.True(workflow.TitlesStatus.Running);

            handler.Release();
            await Until(() => !workflow.TitlesStatus.Running);

            Assert.Equal(3, workflow.Groups().Count);
            Assert.All(workflow.Groups(), group => Assert.Equal(LookupState.Done, group.Lookup));
        }
        finally
        {
            handler.Release();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task StartScan_WhileRunning_IsIgnored()
    {
        var root = LibraryScannerTests.NewRoot();
        await File.WriteAllBytesAsync(Path.Combine(root, "Inception (2010).mkv"), []);
        var handler = new EmptyResultsHandler { Blocked = true };
        using var http = new HttpClient(handler);
        using var workflow = CreateWorkflow(http, root);

        try
        {
            Assert.True(workflow.StartScan(root));
            await handler.FirstRequest.Task.WaitAsync(Wait);
            Assert.True(workflow.TitlesStatus.Running);
            Assert.False(workflow.StartTitles());
        }
        finally
        {
            handler.Release();
            Cleanup(root);
        }
    }

    private static ScanWorkflow CreateWorkflow(HttpClient http, string root)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tmdb:ReadToken"] = "test-token" })
            .Build();
        var scanner = LibraryScannerTests.CreateScanner(http, new SqliteFactory(Path.Combine(root, "cache.db")), configuration);
        return new ScanWorkflow(scanner, LibraryScannerTests.CreateTmdbClient(http, configuration));
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(20);
        }
    }

    private static void Cleanup(string root)
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }

    private sealed class EmptyResultsHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocked { get; init; }
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            FirstRequest.TrySetResult();
            if (Blocked)
                await gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
