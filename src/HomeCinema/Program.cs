using HomeCinema.Components;
using HomeCinema.Data;
using HomeCinema.Models;
using HomeCinema.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var connection = builder.Configuration.GetConnectionString("Cinema") ?? "Data Source=homecinema.db";
builder.Services.AddDbContextFactory<CinemaDb>(options => options.UseSqlite(connection));

builder.Services.AddOptions<TmdbOptions>()
    .BindConfiguration(TmdbOptions.SectionName)
    .Validate(o => o.DailySoftLimit >= 0, "Tmdb:DailySoftLimit moet >= 0 zijn.")
    .Validate(o => o.BurstLimitPer10Seconds >= 1, "Tmdb:BurstLimitPer10Seconds moet >= 1 zijn.")
    .Validate(o => o.MaxRetryOn429 >= 0, "Tmdb:MaxRetryOn429 moet >= 0 zijn.")
    .ValidateOnStart();

// Singleton-veilig: past bij SetHandlerLifetime(Timeout.InfiniteTimeSpan) voor singletons als LibraryScanner/ScanWorkflow.
builder.Services.AddSingleton<TmdbRateLimitConfiguration>();
builder.Services.AddSingleton<TmdbRateLimitHandler>();

// The scan jobs are singletons that outlive pages, so the typed client must not depend on a short handler lifetime.
builder.Services.AddHttpClient<TmdbClient>((sp, client) =>
{
    var options = sp.GetRequiredService<IOptions<TmdbOptions>>().Value;
    client.BaseAddress = new Uri(options.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(25);
})
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    .AddHttpMessageHandler<TmdbRateLimitHandler>()
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

builder.Services.AddSingleton<LibraryScanner>();
builder.Services.AddSingleton<ScanWorkflow>();
builder.Services.AddSingleton<BacklogStore>();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var databases = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CinemaDb>>();
    await using var db = await databases.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
    await db.EnsureScanTableAsync();
    await db.EnsureEpisodeColumnsAsync();
    await db.EnsureBacklogTableAsync();
    await db.EnsureRateLimitTableAsync();
}

await app.Services.GetRequiredService<TmdbRateLimitConfiguration>().InitializeAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();