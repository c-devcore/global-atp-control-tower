namespace GlobalAtp.Api.Domain;

public sealed class InboundShipment
{
    private InboundShipment() { }

    public InboundShipment(
        Guid id,
        Guid inventoryPositionId,
        string asnNumber,
        string supplierFactoryCode,
        string transportMode,
        int quantity,
        DateOnly estimatedArrivalDate)
    {
        Id = id;
        InventoryPositionId = inventoryPositionId;
        AsnNumber = asnNumber;
        SupplierFactoryCode = supplierFactoryCode;
        TransportMode = transportMode;
        Quantity = quantity;
        OriginalArrivalDate = estimatedArrivalDate;
        EstimatedArrivalDate = estimatedArrivalDate;
        Status = ShipmentStatus.ConfirmedInTransit;
    }

    public Guid Id { get; private set; }
    public Guid InventoryPositionId { get; private set; }
    public string AsnNumber { get; private set; } = string.Empty;
    public string SupplierFactoryCode { get; private set; } = string.Empty;
    public string TransportMode { get; private set; } = string.Empty; // OCEAN, AIR
    public int Quantity { get; private set; }
    public DateOnly OriginalArrivalDate { get; private set; }
    public DateOnly EstimatedArrivalDate { get; private set; }
    public ShipmentStatus Status { get; private set; }
    public string? DelayReason { get; private set; }

    public void ApplyDelay(int delayDays, string reason)
    {
        EstimatedArrivalDate = EstimatedArrivalDate.AddDays(delayDays);
        Status = ShipmentStatus.Delayed;
        DelayReason = reason;
    }
}

