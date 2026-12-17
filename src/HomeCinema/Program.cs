using HomeCinema.Components;
using HomeCinema.Data;
using HomeCinema.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var connection = builder.Configuration.GetConnectionString("Cinema") ?? "Data Source=homecinema.db";
builder.Services.AddDbContextFactory<CinemaDb>(options => options.UseSqlite(connection));
builder.Services.AddHttpClient<TmdbClient>(client => client.Timeout = TimeSpan.FromSeconds(25));
builder.Services.AddScoped<LibraryScanner>();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var databases = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CinemaDb>>();
    await using var db = await databases.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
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
