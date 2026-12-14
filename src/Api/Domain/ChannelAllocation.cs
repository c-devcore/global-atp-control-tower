namespace GlobalAtp.Api.Domain;

public sealed class ChannelAllocation
{
    private ChannelAllocation() { }

    public ChannelAllocation(
        Guid id,
        Guid inventoryPositionId,
        SalesChannel channel,
        int ringFencedQuantity,
        decimal minMarginThresholdPercent)
    {
        Id = id;
        InventoryPositionId = inventoryPositionId;
        Channel = channel;
        RingFencedQuantity = ringFencedQuantity;
        MinMarginThresholdPercent = minMarginThresholdPercent;
    }

    public Guid Id { get; private set; }
    public Guid InventoryPositionId { get; private set; }
    public SalesChannel Channel { get; private set; }
    public int RingFencedQuantity { get; private set; }
    public int CommittedQuantity { get; private set; }
    public decimal MinMarginThresholdPercent { get; private set; }

    public void Commit(int quantity) => CommittedQuantity += quantity;
    public void Release(int quantity) => CommittedQuantity = Math.Max(0, CommittedQuantity - quantity);
}

