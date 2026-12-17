using HomeCinema.Models;
using Microsoft.EntityFrameworkCore;

namespace HomeCinema.Data;

public sealed class CinemaDb(DbContextOptions<CinemaDb> options) : DbContext(options)
{
    public DbSet<TitleRecord> Titles => Set<TitleRecord>();
    public DbSet<MediaFileRecord> Files => Set<MediaFileRecord>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<TitleRecord>(entity =>
        {
            entity.HasIndex(item => new { item.TmdbId, item.MediaType }).IsUnique();
            entity.Property(item => item.Title).HasMaxLength(300);
            entity.Property(item => item.MediaType).HasMaxLength(8);
            entity.HasMany(item => item.Files)
                .WithOne(file => file.Title!)
                .HasForeignKey(file => file.TitleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<MediaFileRecord>(entity =>
        {
            entity.HasIndex(file => file.FullPath).IsUnique();
            entity.Property(file => file.FullPath).HasMaxLength(1200);
            entity.Property(file => file.FileName).HasMaxLength(400);
        });
    }
}
