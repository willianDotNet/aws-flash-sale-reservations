namespace FlashSale.Domain;

public enum CampaignStatus
{
    Scheduled = 0,
    Active = 1,
    SoldOut = 2,
    Ended = 3
}

public sealed class FlashCampaign
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public long OriginalPriceCents { get; set; }
    public long FlashPriceCents { get; set; }
    public int ReservationTtlSeconds { get; set; } = 300;
    public DateTimeOffset StartsAtUtc { get; set; }
    public DateTimeOffset EndsAtUtc { get; set; }
    public CampaignStatus Status { get; set; } = CampaignStatus.Active;

    public bool IsAcceptingRequests(DateTimeOffset now)
    {
        return Status == CampaignStatus.Active && now >= StartsAtUtc && now <= EndsAtUtc;
    }
}
