using GlobalAtp.Api.Common;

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
    public uint RowVersion { get; private set; }

    /// <summary>
    /// Applies a total delay offset from OriginalArrivalDate monotonically.
    /// Returns true if EstimatedArrivalDate slipped further out; false if duplicate/out-of-order.
    /// </summary>
    public Result<bool> ApplyDelay(int totalDelayDaysFromOriginal, string reason)
    {
        if (Status is ShipmentStatus.Arrived or ShipmentStatus.Cancelled)
        {
            return Result.Failure<bool>(new Error(
                "Shipment.InvalidStateForDelay",
                $"Cannot apply delay to shipment '{AsnNumber}' in terminal status '{Status}'."));
        }

        var candidateArrivalDate = OriginalArrivalDate.AddDays(totalDelayDaysFromOriginal);
        if (candidateArrivalDate <= EstimatedArrivalDate)
        {
            // Duplicate or stale out-of-order delay notice; preserve the later ETA without compounding
            return Result.Success(false);
        }

        EstimatedArrivalDate = candidateArrivalDate;
        Status = ShipmentStatus.Delayed;
        DelayReason = reason;
        return Result.Success(true);
    }

        public InboundShipment Clone() =>
        new(Id, InventoryPositionId, AsnNumber, SupplierFactoryCode, TransportMode, Quantity, OriginalArrivalDate)
        {
            EstimatedArrivalDate = EstimatedArrivalDate,
            Status = Status,
            DelayReason = DelayReason
        };

}
