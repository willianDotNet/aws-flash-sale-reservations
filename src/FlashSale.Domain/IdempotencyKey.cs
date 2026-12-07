namespace FlashSale.Domain;

public sealed class IdempotencyKey
{
    public string Key { get; set; } = string.Empty;
    public Guid CampaignId { get; set; }
    public string CustomerId { get; set; } = string.Empty;
    public Guid ReservationId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
