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
        ArgumentOutOfRangeException.ThrowIfNegative(allocationPercentage);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(allocationPercentage, 100);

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
    public int ReservedQuantity { get; private set; }
    public uint RowVersion { get; private set; }

    public void AddReservation(int quantity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        ReservedQuantity += quantity;
    }

    public void ReleaseReservation(int quantity)
    {
        if (quantity <= 0) return;
        ReservedQuantity = Math.Max(0, ReservedQuantity - quantity);
    }

    public void UpdateAllocation(int newPercentage, decimal? newMinMarginPercent = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(newPercentage);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(newPercentage, 100);

        AllocationPercentage = newPercentage;
        if (newMinMarginPercent.HasValue)
            MinMarginThresholdPercent = newMinMarginPercent.Value;
    }

    public ChannelAllocation Clone() =>
        new(Id, InventoryPositionId, Channel, AllocationPercentage, MinMarginThresholdPercent)
        {
            ReservedQuantity = ReservedQuantity
        };
}
