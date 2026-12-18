using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeCinema.Data;

public sealed class CinemaDb(DbContextOptions<CinemaDb> options) : DbContext(options)
{
    public DbSet<TitleRecord> Titles => Set<TitleRecord>();
    public DbSet<MediaFileRecord> Files => Set<MediaFileRecord>();
    public DbSet<ScannedFileRecord> ScannedFiles => Set<ScannedFileRecord>();
    public DbSet<BacklogRecord> Backlog => Set<BacklogRecord>();

    /// <summary>Voegt de backlogtabel toe aan databases die al eerder zijn aangemaakt.</summary>
    public async Task EnsureBacklogTableAsync(CancellationToken cancellationToken = default) =>
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "Backlog" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Backlog" PRIMARY KEY,
                "GroupJson" TEXT NOT NULL,
                "Query" TEXT NOT NULL,
                "SearchYear" INTEGER NULL
            )
            """, cancellationToken);

    // EnsureCreated does not add tables to an existing database, so older databases get the scan table here.
    public async Task EnsureScanTableAsync(CancellationToken cancellationToken = default) =>
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ScannedFiles" (
                "FullPath" TEXT NOT NULL CONSTRAINT "PK_ScannedFiles" PRIMARY KEY,
                "SizeBytes" INTEGER NOT NULL,
                "LastWriteUtcTicks" INTEGER NOT NULL,
                "ExifTitle" TEXT NULL,
                "ExifDate" TEXT NULL,
                "ExifComment" TEXT NULL,
                "ExifMake" TEXT NULL,
                "ExifModel" TEXT NULL,
                "ScannedAt" TEXT NOT NULL
            )
            """,
            cancellationToken);

    // Same reason: columns added after the first release are added to existing databases here.
    public async Task EnsureEpisodeColumnsAsync(CancellationToken cancellationToken = default)
    {
        var columns = new (string Name, string Sql)[]
        {
            ("EpisodeTitle", "ALTER TABLE \"Files\" ADD COLUMN \"EpisodeTitle\" TEXT NULL"),
            ("EpisodeOverview", "ALTER TABLE \"Files\" ADD COLUMN \"EpisodeOverview\" TEXT NULL"),
        };
        foreach (var (name, sql) in columns)
        {
            var exists = await Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Files') WHERE name = {name}")
                .SingleAsync(cancellationToken);
            if (exists == 0)
                await Database.ExecuteSqlRawAsync(sql, cancellationToken);
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<BacklogRecord>().Property(item => item.Id).ValueGeneratedNever();
        model.Entity<TitleRecord>(entity =>
        {
            // Keys are assigned in code; without this EF treats a new entity with a key as existing and issues an UPDATE.
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.HasIndex(item => new { item.TmdbId, item.MediaType }).IsUnique();
            entity.Property(item => item.Title).HasMaxLength(300);
            entity.Property(item => item.MediaType).HasMaxLength(8);
            entity.HasMany(item => item.Files)
                .WithOne(file => file.Title!)
                .HasForeignKey(file => file.TitleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<ScannedFileRecord>(entity =>
        {
            entity.HasKey(file => file.FullPath);
            entity.Property(file => file.FullPath).HasMaxLength(1200);
        });

        model.Entity<MediaFileRecord>(entity =>
        {
            entity.Property(file => file.Id).ValueGeneratedNever();
            entity.HasIndex(file => file.FullPath).IsUnique();
            entity.Property(file => file.FullPath).HasMaxLength(1200);
            entity.Property(file => file.FileName).HasMaxLength(400);
        });
    }
}
