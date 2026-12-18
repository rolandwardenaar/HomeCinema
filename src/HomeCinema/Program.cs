using HomeCinema.Components;
using HomeCinema.Data;
using HomeCinema.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var connection = builder.Configuration.GetConnectionString("Cinema") ?? "Data Source=homecinema.db";
builder.Services.AddDbContextFactory<CinemaDb>(options => options.UseSqlite(connection));
// The scan jobs are singletons that outlive pages, so the typed client must not depend on a short handler lifetime.
builder.Services.AddHttpClient<TmdbClient>(client => client.Timeout = TimeSpan.FromSeconds(25))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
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
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
