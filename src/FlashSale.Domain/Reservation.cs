namespace FlashSale.Domain;

public enum ReservationStatus
{
    Pending = 0,
    Confirmed = 1,
    RejectedSoldOut = 2,
    Expired = 3,
    FailedPoisonMessage = 4
}

public sealed class Reservation
{
    public Guid Id { get; set; }
    public Guid CampaignId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public ReservationStatus Status { get; set; } = ReservationStatus.Pending;
    public string? FailureReason { get; set; }
    public string? ReceiptS3Key { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? ProcessedAtUtc { get; set; }
}
