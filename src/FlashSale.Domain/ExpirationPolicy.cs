namespace FlashSale.Domain;

public sealed class ExpirationPolicy
{
    public TimeSpan DefaultTtl { get; }

    public ExpirationPolicy(TimeSpan? defaultTtl = null)
    {
        DefaultTtl = defaultTtl ?? TimeSpan.FromMinutes(5);
    }

    public DateTimeOffset ComputeExpiration(FlashCampaign campaign, DateTimeOffset createdAtUtc)
    {
        var ttl = campaign.ReservationTtlSeconds > 0
            ? TimeSpan.FromSeconds(campaign.ReservationTtlSeconds)
            : DefaultTtl;
        return createdAtUtc.Add(ttl);
    }

    public bool IsExpired(Reservation reservation, DateTimeOffset now)
    {
        return reservation.Status == ReservationStatus.Confirmed && now >= reservation.ExpiresAtUtc;
    }
}

public sealed record ReservationQueueMessage(
    Guid ReservationId,
    Guid CampaignId,
    string Sku,
    string CustomerId,
    int Quantity,
    string IdempotencyKey,
    DateTimeOffset EnqueuedAtUtc,
    string? TraceParent = null);

public sealed record DeadLetterMessage(
    string MessageId,
    string RawPayload,
    string Reason,
    DateTimeOffset FailedAtUtc,
    int ReceiveCount);
