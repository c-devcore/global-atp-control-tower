namespace GlobalAtp.Api.Domain;

public sealed class StockReservation
{
    private StockReservation() { }

    public StockReservation(
        Guid id,
        string tenantId,
        Guid inventoryPositionId,
        string parentOrderReference,
        int legNumber,
        string sku,
        Region region,
        SalesChannel channel,
        int quantity,
        ReservationType type,
        DateOnly requestedDeliveryDate,
        decimal estimatedMarginUsd)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentOrderReference);
        ArgumentOutOfRangeException.ThrowIfLessThan(legNumber, 1);

        Id = id;
        TenantId = tenantId;
        InventoryPositionId = inventoryPositionId;
        ParentOrderReference = parentOrderReference;
        LegNumber = legNumber;
        OrderReference = legNumber == 1
            ? parentOrderReference
            : $"{parentOrderReference}-LEG{legNumber}";
        Sku = sku;
        Region = region;
        Channel = channel;
        Quantity = quantity;
        Type = type;
        Status = ReservationStatus.Active;
        RequestedDeliveryDate = requestedDeliveryDate;
        EstimatedMarginUsd = estimatedMarginUsd;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public Guid InventoryPositionId { get; private set; }
    public string ParentOrderReference { get; private set; } = string.Empty;
    public int LegNumber { get; private set; }
    public string OrderReference { get; private set; } = string.Empty;
    public string Sku { get; private set; } = string.Empty;
    public Region Region { get; private set; }
    public SalesChannel Channel { get; private set; }
    public int Quantity { get; private set; }
    public ReservationType Type { get; private set; }
    public ReservationStatus Status { get; private set; }
    public DateOnly RequestedDeliveryDate { get; private set; }
    public decimal EstimatedMarginUsd { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void MarkBreached() => Status = ReservationStatus.Breached;

    public void ReallocateTo(
        Guid newInventoryPositionId,
        Region newRegion,
        int newQuantity,
        decimal newEstimatedMarginUsd,
        int? newLegNumber = null)
    {
        InventoryPositionId = newInventoryPositionId;
        Region = newRegion;
        Quantity = newQuantity;
        EstimatedMarginUsd = newEstimatedMarginUsd;
        if (newLegNumber.HasValue)
        {
            LegNumber = newLegNumber.Value;
            OrderReference = newLegNumber.Value == 1
                ? ParentOrderReference
                : $"{ParentOrderReference}-LEG{newLegNumber.Value}";
        }
    }
}
