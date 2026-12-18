using System.Text.Json;
using HomeCinema.Data;
using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeCinema.Services;

/// <summary>Beheert uitgestelde scangroepen en hun laatst bewaarde zoektermen.</summary>
public sealed class BacklogStore(IDbContextFactory<CinemaDb> databases)
{
    public static ScanGroup ReadGroup(string json) =>
        JsonSerializer.Deserialize<ScanGroup>(json) ?? throw new JsonException("Backlog bevat geen geldige scangroep.");

    public async Task<IReadOnlyList<BacklogRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.Backlog.AsNoTracking().OrderBy(item => item.Query).ToListAsync(cancellationToken);
    }

    public async Task AddAsync(ScanGroup group, string query, int? year, CancellationToken cancellationToken)
    {
        if (group.Files.Count == 0)
            throw new InvalidOperationException("Een backlogitem moet minstens één bestand bevatten.");
        Validate(query, year);
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var paths = group.Files.Select(file => Path.GetFullPath(file.FullPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = await db.Backlog.AsNoTracking().Select(item => item.GroupJson).ToListAsync(cancellationToken);
        if (existing.Select(ReadGroup).SelectMany(item => item.Files).Any(file => paths.Contains(Path.GetFullPath(file.FullPath))))
            throw new InvalidOperationException("Een van deze bestanden staat al in de backlog.");
        db.Backlog.Add(new BacklogRecord
        {
            Id = Guid.NewGuid(),
            GroupJson = JsonSerializer.Serialize(group with { Candidates = [] }),
            Query = query.Trim(),
            SearchYear = year,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateSearchAsync(Guid id, string query, int? year, CancellationToken cancellationToken)
    {
        Validate(query, year);
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var item = await db.Backlog.SingleAsync(entry => entry.Id == id, cancellationToken);
        item.Query = query.Trim();
        item.SearchYear = year;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var item = await db.Backlog.SingleAsync(entry => entry.Id == id, cancellationToken);
        db.Backlog.Remove(item);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void Validate(string query, int? year)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Vul een zoekterm in.", nameof(query));
        if (year is < 1888 or > 2100)
            throw new ArgumentOutOfRangeException(nameof(year), "Vul een geldig jaar in, of laat het leeg.");
    }
}
