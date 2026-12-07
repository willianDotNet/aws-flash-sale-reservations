using System.Diagnostics;
using FlashSale.Domain;
using FlashSale.Lambda.Abstractions;
using FlashSale.Lambda.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FlashSale.Lambda.Services;

public sealed class TransactionalReservationService
{
    private static readonly ActivitySource ActivitySource = new("FlashSale.Lambda");
    // Serializes stock updates per campaign when running on non-relational providers (e.g. EF InMemory).
    private static readonly SemaphoreSlim InMemoryLock = new(1, 1);

    private readonly FlashSaleDbContext _db;
    private readonly IReceiptStore _receiptStore;
    private readonly ExpirationPolicy _expirationPolicy;
    private readonly ILogger<TransactionalReservationService> _logger;

    public TransactionalReservationService(
        FlashSaleDbContext db,
        IReceiptStore receiptStore,
        ExpirationPolicy expirationPolicy,
        ILogger<TransactionalReservationService> logger)
    {
        _db = db;
        _receiptStore = receiptStore;
        _expirationPolicy = expirationPolicy;
        _logger = logger;
    }

    public async Task<Reservation> ProcessReservationAsync(
        ReservationQueueMessage message,
        DateTimeOffset? nowOverride = null,
        CancellationToken ct = default)
    {
        using var activity = ActivitySource.StartActivity("ProcessReservation");
        activity?.SetTag("flashsale.campaign_id", message.CampaignId);
        activity?.SetTag("flashsale.reservation_id", message.ReservationId);
        activity?.SetTag("flashsale.sku", message.Sku);

        var now = nowOverride ?? DateTimeOffset.UtcNow;

        if (_db.Database.IsRelational())
        {
            return await ProcessRelationalAsync(message, now, ct);
        }

        await InMemoryLock.WaitAsync(ct);
        try
        {
            return await ProcessCoreAsync(message, now, isRelational: false, ct);
        }
        finally
        {
            InMemoryLock.Release();
        }
    }

    private async Task<Reservation> ProcessRelationalAsync(
        ReservationQueueMessage message,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var result = await ProcessCoreAsync(message, now, isRelational: true, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<Reservation> ProcessCoreAsync(
        ReservationQueueMessage message,
        DateTimeOffset now,
        bool isRelational,
        CancellationToken ct)
    {
        var existing = await _db.Reservations
            .FirstOrDefaultAsync(r => r.Id == message.ReservationId, ct);

        if (existing is not null && existing.Status != ReservationStatus.Pending)
        {
            _logger.LogInformation(
                "Reservation {ReservationId} already processed with status {Status}",
                existing.Id, existing.Status);
            return existing;
        }

        var campaign = await _db.Campaigns
            .FirstOrDefaultAsync(c => c.Id == message.CampaignId, ct)
            ?? throw new InvalidOperationException($"Campaign {message.CampaignId} not found.");

        var reservation = existing ?? new Reservation
        {
            Id = message.ReservationId,
            CampaignId = message.CampaignId,
            Sku = message.Sku,
            CustomerId = message.CustomerId,
            Quantity = message.Quantity,
            IdempotencyKey = message.IdempotencyKey,
            CreatedAtUtc = message.EnqueuedAtUtc,
            ExpiresAtUtc = _expirationPolicy.ComputeExpiration(campaign, now)
        };

        if (existing is null)
        {
            _db.Reservations.Add(reservation);
        }

        if (!campaign.IsAcceptingRequests(now))
        {
            reservation.Status = ReservationStatus.RejectedSoldOut;
            reservation.FailureReason = $"Campaign status is {campaign.Status} or outside active window.";
            reservation.ProcessedAtUtc = now;
            await _db.SaveChangesAsync(ct);
            return reservation;
        }

        bool reserved;
        if (isRelational)
        {
            // Atomic conditional update in PostgreSQL prevents overselling even across concurrent Lambda instances.
            var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE stock_counters
                SET available_units = available_units - {message.Quantity},
                    reserved_units = reserved_units + {message.Quantity},
                    version = version + 1
                WHERE campaign_id = {message.CampaignId}
                  AND available_units >= {message.Quantity}
                """,
                ct);
            reserved = affected == 1;
        }
        else
        {
            var counter = await _db.StockCounters
                .FirstOrDefaultAsync(s => s.CampaignId == message.CampaignId, ct)
                ?? throw new InvalidOperationException($"StockCounter for {message.CampaignId} not found.");

            reserved = counter.TryReserve(message.Quantity);
            if (reserved && counter.AvailableUnits == 0)
            {
                campaign.Status = CampaignStatus.SoldOut;
            }
        }

        if (!reserved)
        {
            reservation.Status = ReservationStatus.RejectedSoldOut;
            reservation.FailureReason = "Insufficient stock available.";
            reservation.ProcessedAtUtc = now;
            await _db.SaveChangesAsync(ct);
            return reservation;
        }

        reservation.Status = ReservationStatus.Confirmed;
        reservation.ExpiresAtUtc = _expirationPolicy.ComputeExpiration(campaign, now);
        reservation.ProcessedAtUtc = now;

        var receipt = new ReservationReceipt(
            reservation.Id,
            reservation.CampaignId,
            reservation.Sku,
            reservation.CustomerId,
            reservation.Quantity,
            reservation.Status.ToString(),
            now,
            reservation.ExpiresAtUtc);

        reservation.ReceiptS3Key = await _receiptStore.SaveReceiptAsync(receipt, ct);
        await _db.SaveChangesAsync(ct);

        if (isRelational)
        {
            var refreshedCounter = await _db.StockCounters
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.CampaignId == message.CampaignId, ct);
            if (refreshedCounter is { AvailableUnits: 0 })
            {
                campaign.Status = CampaignStatus.SoldOut;
                await _db.SaveChangesAsync(ct);
            }
        }

        return reservation;
    }

    public async Task<int> ExpireStaleReservationsAsync(DateTimeOffset? nowOverride = null, CancellationToken ct = default)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;

        if (!_db.Database.IsRelational())
        {
            await InMemoryLock.WaitAsync(ct);
        }

        try
        {
            var candidates = await _db.Reservations
                .Where(r => r.Status == ReservationStatus.Confirmed && r.ExpiresAtUtc <= now)
                .ToListAsync(ct);

            if (candidates.Count == 0)
            {
                return 0;
            }

            foreach (var reservation in candidates)
            {
                if (!_expirationPolicy.IsExpired(reservation, now))
                {
                    continue;
                }

                reservation.Status = ReservationStatus.Expired;
                reservation.FailureReason = "Reservation TTL expired before checkout completion.";

                var counter = await _db.StockCounters
                    .FirstOrDefaultAsync(s => s.CampaignId == reservation.CampaignId, ct);
                counter?.Release(reservation.Quantity);

                var campaign = await _db.Campaigns
                    .FirstOrDefaultAsync(c => c.Id == reservation.CampaignId, ct);
                if (campaign is { Status: CampaignStatus.SoldOut } && counter is { AvailableUnits: > 0 })
                {
                    campaign.Status = CampaignStatus.Active;
                }
            }

            await _db.SaveChangesAsync(ct);
            return candidates.Count;
        }
        finally
        {
            if (!_db.Database.IsRelational())
            {
                InMemoryLock.Release();
            }
        }
    }
}
