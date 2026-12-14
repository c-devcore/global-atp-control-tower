using GlobalAtp.Api.Common;

namespace GlobalAtp.Api.Domain;

public sealed class InventoryPosition
{
    private readonly List<ChannelAllocation> _channelAllocations = [];
    private readonly List<InboundShipment> _inboundShipments = [];

    private InventoryPosition() { }

    public InventoryPosition(
        Guid id,
        string tenantId,
        string sku,
        string productName,
        Region region,
        string distributionCenterCode,
        int onHandQuantity,
        int safetyStockBuffer,
        int regionalLeadTimeDays,
        decimal unitRetailPriceUsd,
        decimal unitLandedCostUsd)
    {
        Id = id;
        TenantId = tenantId;
        Sku = sku;
        ProductName = productName;
        Region = region;
        DistributionCenterCode = distributionCenterCode;
        OnHandQuantity = onHandQuantity;
        SafetyStockBuffer = safetyStockBuffer;
        RegionalLeadTimeDays = regionalLeadTimeDays;
        UnitRetailPriceUsd = unitRetailPriceUsd;
        UnitLandedCostUsd = unitLandedCostUsd;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; } = string.Empty;
    public string Sku { get; private set; } = string.Empty;
    public string ProductName { get; private set; } = string.Empty;
    public Region Region { get; private set; }
    public string DistributionCenterCode { get; private set; } = string.Empty;

    public int OnHandQuantity { get; private set; }
    public int SoftReservedQuantity { get; private set; }
    public int HardReservedQuantity { get; private set; }
    public int SafetyStockBuffer { get; private set; }
    public int RegionalLeadTimeDays { get; private set; }

    public decimal UnitRetailPriceUsd { get; private set; }
    public decimal UnitLandedCostUsd { get; private set; }
    public decimal UnitGrossMarginUsd => UnitRetailPriceUsd - UnitLandedCostUsd;
    public decimal GrossMarginPercentage => UnitRetailPriceUsd <= 0
        ? 0m
        : Math.Round((UnitGrossMarginUsd / UnitRetailPriceUsd) * 100m, 2);

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    // PostgreSQL system column mapped as optimistic concurrency token
    public uint RowVersion { get; private set; }

    public IReadOnlyCollection<ChannelAllocation> ChannelAllocations => _channelAllocations.AsReadOnly();
    public IReadOnlyCollection<InboundShipment> InboundShipments => _inboundShipments.AsReadOnly();

    public void AddChannelAllocation(ChannelAllocation allocation) => _channelAllocations.Add(allocation);
    public void AddInboundShipment(InboundShipment shipment) => _inboundShipments.Add(shipment);

    /// <summary>
    /// Core ATP Formula:
    /// Net ATP = OnHand + ConfirmedInTransit (arriving within requested delivery window) - SoftReservations - HardReservations - SafetyStockBuffer
    /// </summary>
    public int CalculateNetAtp(DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var eligibleInTransit = _inboundShipments
            .Where(s => s.Status is ShipmentStatus.ConfirmedInTransit or ShipmentStatus.Delayed)
            .Where(s => s.EstimatedArrivalDate.AddDays(RegionalLeadTimeDays) <= requestedDeliveryDate)
            .Sum(s => s.Quantity);

        var rawAvailable = OnHandQuantity
                           + eligibleInTransit
                           - SoftReservedQuantity
                           - HardReservedQuantity
                           - SafetyStockBuffer;

        return Math.Max(0, rawAvailable);
    }

    /// <summary>
    /// Calculates channel-specific ATP respecting ring-fenced pools so B2B cannot cannibalize DTC.
    /// </summary>
    public int CalculateChannelAtp(SalesChannel channel, DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var totalNetAtp = CalculateNetAtp(requestedDeliveryDate, asOfDate);
        if (totalNetAtp == 0)
            return 0;

        var targetAllocation = _channelAllocations.FirstOrDefault(a => a.Channel == channel);
        if (targetAllocation is null)
            return totalNetAtp;

        // Remaining ceiling for this channel
        var channelRemainingCap = Math.Max(0, targetAllocation.RingFencedQuantity - targetAllocation.CommittedQuantity);

        // Quantity locked exclusively for OTHER channels
        var lockedForOtherChannels = _channelAllocations
            .Where(a => a.Channel != channel)
            .Sum(a => Math.Max(0, a.RingFencedQuantity - a.CommittedQuantity));

        var accessibleFromPool = Math.Max(0, totalNetAtp - lockedForOtherChannels);
        return Math.Min(channelRemainingCap, accessibleFromPool);
    }

    public Result Reserve(SalesChannel channel, int quantity, ReservationType type, DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        if (quantity <= 0)
            return Result.Failure(new Error("Reservation.InvalidQuantity", "Reservation quantity must be greater than zero."));

        var channelAtp = CalculateChannelAtp(channel, requestedDeliveryDate, asOfDate);
        if (quantity > channelAtp)
        {
            return Result.Failure(new Error(
                "Reservation.InsufficientChannelAtp",
                $"Requested {quantity} units for {channel} in {DistributionCenterCode}, but only {channelAtp} ring-fenced units are available."));
        }

        if (type == ReservationType.Soft)
            SoftReservedQuantity += quantity;
        else
            HardReservedQuantity += quantity;

        var allocation = _channelAllocations.FirstOrDefault(a => a.Channel == channel);
        allocation?.Commit(quantity);

        UpdatedAtUtc = DateTimeOffset.UtcNow;
        return Result.Success();
    }
}

