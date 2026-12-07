namespace FlashSale.Domain;

public sealed class StockCounter
{
    public Guid CampaignId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int TotalUnits { get; set; }
    public int AvailableUnits { get; set; }
    public int ReservedUnits { get; set; }
    public long Version { get; set; }

    public bool TryReserve(int quantity)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");

        if (AvailableUnits < quantity)
            return false;

        AvailableUnits -= quantity;
        ReservedUnits += quantity;
        Version++;
        return true;
    }

    public void Release(int quantity)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");

        var releasable = Math.Min(quantity, ReservedUnits);
        ReservedUnits -= releasable;
        AvailableUnits = Math.Min(TotalUnits, AvailableUnits + releasable);
        Version++;
    }
}
