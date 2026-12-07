using FlashSale.Domain;
using FlashSale.Lambda.Data;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Api.Services;

public static class SeedDataInitializer
{
    public static readonly Guid DefaultCampaignId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static async Task EnsureSeededAsync(FlashSaleDbContext db, CancellationToken ct = default)
    {
        if (db.Database.IsRelational())
        {
            await db.Database.EnsureCreatedAsync(ct);
        }

        if (await db.Campaigns.AnyAsync(ct))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var campaign = new FlashCampaign
        {
            Id = DefaultCampaignId,
            Sku = "FLASH-OLED-2026",
            Title = "Monitor Gamer OLED 27\" 240Hz — Oferta Relâmpago",
            Description = "Lote promocional limitado a 25 unidades com reserva garantida por 5 minutos.",
            OriginalPriceCents = 499900,
            FlashPriceCents = 289900,
            ReservationTtlSeconds = 300,
            StartsAtUtc = now.AddMinutes(-5),
            EndsAtUtc = now.AddHours(4),
            Status = CampaignStatus.Active
        };

        var counter = new StockCounter
        {
            CampaignId = campaign.Id,
            Sku = campaign.Sku,
            TotalUnits = 25,
            AvailableUnits = 25,
            ReservedUnits = 0,
            Version = 1
        };

        db.Campaigns.Add(campaign);
        db.StockCounters.Add(counter);
        await db.SaveChangesAsync(ct);
    }
}
