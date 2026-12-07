using FlashSale.Domain;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Lambda.Data;

public sealed class FlashSaleDbContext : DbContext
{
    public FlashSaleDbContext(DbContextOptions<FlashSaleDbContext> options) : base(options)
    {
    }

    public DbSet<FlashCampaign> Campaigns => Set<FlashCampaign>();
    public DbSet<StockCounter> StockCounters => Set<StockCounter>();
    public DbSet<Reservation> Reservations => Set<Reservation>();
    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FlashCampaign>(entity =>
        {
            entity.ToTable("flash_campaigns");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.Sku).IsUnique();
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
        });

        modelBuilder.Entity<StockCounter>(entity =>
        {
            entity.ToTable("stock_counters");
            entity.HasKey(x => x.CampaignId);
            entity.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<Reservation>(entity =>
        {
            entity.ToTable("reservations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CustomerId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.CampaignId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.ExpiresAtUtc });
        });

        modelBuilder.Entity<IdempotencyKey>(entity =>
        {
            entity.ToTable("idempotency_keys");
            entity.HasKey(x => new { x.CampaignId, x.Key });
            entity.Property(x => x.Key).HasMaxLength(128).IsRequired();
            entity.Property(x => x.CustomerId).HasMaxLength(128).IsRequired();
        });
    }
}
