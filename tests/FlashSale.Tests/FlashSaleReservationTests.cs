using System.Text.Json;
using FlashSale.Domain;
using FlashSale.Lambda;
using FlashSale.Lambda.Abstractions;
using FlashSale.Lambda.Data;
using FlashSale.Lambda.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FlashSale.Tests;

public sealed class FlashSaleReservationTests
{
    private static (FlashSaleDbContext Db, TransactionalReservationService Service, InMemoryReceiptStore Receipts, InMemoryDeadLetterQueueSink Dlq, Guid CampaignId)
        CreateTestHarness(string dbName, int totalUnits = 5, int ttlSeconds = 300)
    {
        var options = new DbContextOptionsBuilder<FlashSaleDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var db = new FlashSaleDbContext(options);
        var campaignId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Campaigns.Add(new FlashCampaign
        {
            Id = campaignId,
            Sku = "FLASH-TEST-001",
            Title = "Test Flash SKU",
            OriginalPriceCents = 10000,
            FlashPriceCents = 5000,
            ReservationTtlSeconds = ttlSeconds,
            StartsAtUtc = now.AddMinutes(-5),
            EndsAtUtc = now.AddHours(1),
            Status = CampaignStatus.Active
        });

        db.StockCounters.Add(new StockCounter
        {
            CampaignId = campaignId,
            Sku = "FLASH-TEST-001",
            TotalUnits = totalUnits,
            AvailableUnits = totalUnits,
            ReservedUnits = 0,
            Version = 1
        });

        db.SaveChanges();

        var receipts = new InMemoryReceiptStore();
        var dlq = new InMemoryDeadLetterQueueSink();
        var service = new TransactionalReservationService(
            db,
            receipts,
            new ExpirationPolicy(TimeSpan.FromSeconds(ttlSeconds)),
            NullLogger<TransactionalReservationService>.Instance);

        return (db, service, receipts, dlq, campaignId);
    }

    [Fact]
    public async Task HighConcurrency_ShouldPreventOverselling_AndConfirmExactAvailableUnits()
    {
        var dbName = $"oversell-{Guid.NewGuid():N}";
        const int availableUnits = 5;
        const int concurrentRequests = 30;

        var (_, _, _, _, campaignId) = CreateTestHarness(dbName, totalUnits: availableUnits);

        var receipts = new InMemoryReceiptStore();
        var tasks = Enumerable.Range(0, concurrentRequests).Select(async idx =>
        {
            var options = new DbContextOptionsBuilder<FlashSaleDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;
            await using var localDb = new FlashSaleDbContext(options);
            var svc = new TransactionalReservationService(
                localDb,
                receipts,
                new ExpirationPolicy(),
                NullLogger<TransactionalReservationService>.Instance);

            var msg = new ReservationQueueMessage(
                Guid.NewGuid(),
                campaignId,
                "FLASH-TEST-001",
                $"customer-{idx}",
                1,
                $"idem-{idx}",
                DateTimeOffset.UtcNow);

            return await svc.ProcessReservationAsync(msg);
        });

        var results = await Task.WhenAll(tasks);

        var confirmed = results.Count(r => r.Status == ReservationStatus.Confirmed);
        var rejected = results.Count(r => r.Status == ReservationStatus.RejectedSoldOut);

        Assert.Equal(availableUnits, confirmed);
        Assert.Equal(concurrentRequests - availableUnits, rejected);

        var verifyOptions = new DbContextOptionsBuilder<FlashSaleDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        await using var verifyDb = new FlashSaleDbContext(verifyOptions);
        var counter = await verifyDb.StockCounters.FirstAsync(s => s.CampaignId == campaignId);
        Assert.Equal(0, counter.AvailableUnits);
        Assert.Equal(availableUnits, counter.ReservedUnits);
    }

    [Fact]
    public async Task DuplicateReservationMessage_ShouldBeIdempotent_AndNotDecrementStockTwice()
    {
        var (db, service, receipts, _, campaignId) = CreateTestHarness($"idem-{Guid.NewGuid():N}", totalUnits: 3);

        var reservationId = Guid.NewGuid();
        var msg = new ReservationQueueMessage(
            reservationId,
            campaignId,
            "FLASH-TEST-001",
            "customer-vip",
            2,
            "same-idempotency-key",
            DateTimeOffset.UtcNow);

        var first = await service.ProcessReservationAsync(msg);
        var second = await service.ProcessReservationAsync(msg);

        Assert.Equal(ReservationStatus.Confirmed, first.Status);
        Assert.Equal(ReservationStatus.Confirmed, second.Status);
        Assert.Equal(first.Id, second.Id);
        Assert.NotNull(first.ReceiptS3Key);

        var counter = await db.StockCounters.FirstAsync(s => s.CampaignId == campaignId);
        Assert.Equal(1, counter.AvailableUnits);
        Assert.Equal(2, counter.ReservedUnits);

        var savedReceipt = await receipts.GetReceiptAsync(first.ReceiptS3Key!);
        Assert.NotNull(savedReceipt);
        Assert.Equal(reservationId, savedReceipt!.ReservationId);
    }

    [Fact]
    public async Task ExpiredReservation_ShouldReleaseStock_AndReactivateSoldOutCampaign()
    {
        var (db, service, _, _, campaignId) = CreateTestHarness($"ttl-{Guid.NewGuid():N}", totalUnits: 1, ttlSeconds: 60);
        var t0 = DateTimeOffset.UtcNow;

        var msg = new ReservationQueueMessage(
            Guid.NewGuid(),
            campaignId,
            "FLASH-TEST-001",
            "customer-timeout",
            1,
            "ttl-key-1",
            t0);

        var confirmed = await service.ProcessReservationAsync(msg, nowOverride: t0);
        Assert.Equal(ReservationStatus.Confirmed, confirmed.Status);

        var campaignDuring = await db.Campaigns.FirstAsync(c => c.Id == campaignId);
        Assert.Equal(CampaignStatus.SoldOut, campaignDuring.Status);

        var expiredCount = await service.ExpireStaleReservationsAsync(nowOverride: t0.AddSeconds(65));
        Assert.Equal(1, expiredCount);

        var reloaded = await db.Reservations.FirstAsync(r => r.Id == confirmed.Id);
        var counter = await db.StockCounters.FirstAsync(s => s.CampaignId == campaignId);
        var campaignAfter = await db.Campaigns.FirstAsync(c => c.Id == campaignId);

        Assert.Equal(ReservationStatus.Expired, reloaded.Status);
        Assert.Equal(1, counter.AvailableUnits);
        Assert.Equal(0, counter.ReservedUnits);
        Assert.Equal(CampaignStatus.Active, campaignAfter.Status);
    }

    [Fact]
    public async Task PoisonAndInvalidSqsMessages_ShouldRouteToDeadLetterQueue()
    {
        var (_, service, _, dlq, campaignId) = CreateTestHarness($"dlq-{Guid.NewGuid():N}", totalUnits: 5);

        var fn = new ReservationProcessorFunction(
            service,
            dlq,
            NullLogger<ReservationProcessorFunction>.Instance);

        var invalidQuantityMsg = JsonSerializer.Serialize(new ReservationQueueMessage(
            Guid.NewGuid(),
            campaignId,
            "FLASH-TEST-001",
            "customer-bad",
            0,
            "bad-qty-key",
            DateTimeOffset.UtcNow));

        var envelope = new SqsEventEnvelope(
        [
            new SqsRecord("msg-poison-json", "{ not-valid-json ", 3),
            new SqsRecord("msg-invalid-qty", invalidQuantityMsg, 1)
        ]);

        var response = await fn.FunctionHandlerAsync(envelope, new LocalLambdaContext("req-123"));

        Assert.Equal(2, response.BatchItemFailures.Count);
        Assert.Contains(response.BatchItemFailures, f => f.ItemIdentifier == "msg-poison-json");
        Assert.Contains(response.BatchItemFailures, f => f.ItemIdentifier == "msg-invalid-qty");

        var dlqMessages = dlq.GetMessages();
        Assert.Equal(2, dlqMessages.Count);
        Assert.Contains(dlqMessages, m => m.MessageId == "msg-poison-json" && m.Reason.Contains("Malformed JSON"));
        Assert.Contains(dlqMessages, m => m.MessageId == "msg-invalid-qty" && m.Reason.Contains("Invalid reservation payload"));
    }
}
