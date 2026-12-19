namespace GlobalAtp.Api.Domain;

public sealed class ChannelAllocation
{
    private ChannelAllocation() { }

    public ChannelAllocation(
        Guid id,
        Guid inventoryPositionId,
        SalesChannel channel,
        int allocationPercentage,
        decimal minMarginThresholdPercent)
    {
        Id = id;
        InventoryPositionId = inventoryPositionId;
        Channel = channel;
        AllocationPercentage = allocationPercentage;
        MinMarginThresholdPercent = minMarginThresholdPercent;
    }

    public Guid Id { get; private set; }
    public Guid InventoryPositionId { get; private set; }
    public SalesChannel Channel { get; private set; }
    public int AllocationPercentage { get; private set; }
    public decimal MinMarginThresholdPercent { get; private set; }

    public void UpdateAllocation(int newPercentage, decimal? newMinMarginPercent = null)
    {
        if (newPercentage is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(newPercentage));

        AllocationPercentage = newPercentage;
        if (newMinMarginPercent.HasValue)
            MinMarginThresholdPercent = newMinMarginPercent.Value;
    }

    public ChannelAllocation Clone() =>
        new(Id, InventoryPositionId, Channel, AllocationPercentage, MinMarginThresholdPercent);
}
