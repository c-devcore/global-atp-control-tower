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
        LastUpdatedUtc = DateTimeOffset.UtcNow;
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
    public decimal GrossMarginPercentage =>
        UnitRetailPriceUsd <= 0 ? 0 : Math.Round((UnitGrossMarginUsd / UnitRetailPriceUsd) * 100m, 2);

    public uint RowVersion { get; private set; }
    public DateTimeOffset LastUpdatedUtc { get; private set; }

    public IReadOnlyCollection<ChannelAllocation> ChannelAllocations => _channelAllocations.AsReadOnly();
    public IReadOnlyCollection<InboundShipment> InboundShipments => _inboundShipments.AsReadOnly();

    public void AddChannelAllocation(ChannelAllocation allocation) => _channelAllocations.Add(allocation);
    public void AddInboundShipment(InboundShipment shipment) => _inboundShipments.Add(shipment);

    public void OverrideSafetyStock(int newSafetyStockBuffer)
    {
        SafetyStockBuffer = Math.Max(0, newSafetyStockBuffer);
    }

    public int GetEligibleInTransitQuantity(DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var latestArrivalCutoff = requestedDeliveryDate.AddDays(-RegionalLeadTimeDays);

        return _inboundShipments
            .Where(s => s.Status is ShipmentStatus.ConfirmedInTransit or ShipmentStatus.Delayed
                     && s.EstimatedArrivalDate >= asOfDate
                     && s.EstimatedArrivalDate <= latestArrivalCutoff)
            .Sum(s => s.Quantity);
    }

    public int GetExcludedLateInTransitQuantity(DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var latestArrivalCutoff = requestedDeliveryDate.AddDays(-RegionalLeadTimeDays);

        return _inboundShipments
            .Where(s => s.Status is ShipmentStatus.ConfirmedInTransit or ShipmentStatus.Delayed
                     && (s.EstimatedArrivalDate < asOfDate || s.EstimatedArrivalDate > latestArrivalCutoff))
            .Sum(s => s.Quantity);
    }

    public int CalculateGrossAvailablePool(DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var eligibleInTransit = GetEligibleInTransitQuantity(requestedDeliveryDate, asOfDate);
        return Math.Max(0, OnHandQuantity + eligibleInTransit - SafetyStockBuffer);
    }

    public int CalculateNetAtp(DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var eligibleInTransit = GetEligibleInTransitQuantity(requestedDeliveryDate, asOfDate);
        var rawNet = OnHandQuantity + eligibleInTransit - SoftReservedQuantity - HardReservedQuantity - SafetyStockBuffer;
        return Math.Max(0, rawNet);
    }

    public int CalculateChannelAtp(SalesChannel channel, DateOnly requestedDeliveryDate, DateOnly asOfDate)
    {
        var totalNetAtp = CalculateNetAtp(requestedDeliveryDate, asOfDate);
        if (totalNetAtp == 0)
            return 0;

        var rule = _channelAllocations.FirstOrDefault(a => a.Channel == channel);
        if (rule is null)
            return 0;

        var grossPool = CalculateGrossAvailablePool(requestedDeliveryDate, asOfDate);
        var channelQuota = (int)Math.Floor(grossPool * (rule.AllocationPercentage / 100.0m));
        var channelRemaining = Math.Max(0, channelQuota - rule.ReservedQuantity);

        return Math.Min(totalNetAtp, channelRemaining);
    }

    public Result CanReserve(
        SalesChannel channel,
        int quantity,
        DateOnly requestedDeliveryDate,
        DateOnly asOfDate)
    {
        if (quantity <= 0)
            return Result.Failure(new Error("Reservation.InvalidQuantity", "Quantity must be greater than zero."));

        var totalNetAtp = CalculateNetAtp(requestedDeliveryDate, asOfDate);
        var channelAtp = CalculateChannelAtp(channel, requestedDeliveryDate, asOfDate);

        if (quantity > totalNetAtp || quantity > channelAtp)
        {
            return Result.Failure(new Error(
                "Reservation.InsufficientChannelAtp",
                $"Requested {quantity} units for {channel} in {DistributionCenterCode}, but only {channelAtp} ring-fenced units ({totalNetAtp} net ATP) are available."));
        }

        return Result.Success();
    }

    public Result Reserve(
        SalesChannel channel,
        int quantity,
        ReservationType type,
        DateOnly requestedDeliveryDate,
        DateOnly asOfDate)
    {
        var check = CanReserve(channel, quantity, requestedDeliveryDate, asOfDate);
        if (check.IsFailure)
            return check;

        var rule = _channelAllocations.First(a => a.Channel == channel);
        rule.AddReservation(quantity);

        if (type == ReservationType.Soft)
            SoftReservedQuantity += quantity;
        else
            HardReservedQuantity += quantity;

        LastUpdatedUtc = DateTimeOffset.UtcNow;
        return Result.Success();
    }

    public InventoryPosition CloneForSimulation()
    {
        var clone = new InventoryPosition(
            Id,
            TenantId,
            Sku,
            ProductName,
            Region,
            DistributionCenterCode,
            OnHandQuantity,
            SafetyStockBuffer,
            RegionalLeadTimeDays,
            UnitRetailPriceUsd,
            UnitLandedCostUsd)
        {
            SoftReservedQuantity = SoftReservedQuantity,
            HardReservedQuantity = HardReservedQuantity
        };

        foreach (var alloc in _channelAllocations)
            clone.AddChannelAllocation(alloc.Clone());

        foreach (var shipment in _inboundShipments)
            clone.AddInboundShipment(shipment.Clone());

        return clone;
    }


    public void ReleaseReservation(SalesChannel channel, ReservationType type, int quantity)
    {
        if (quantity <= 0) return;

        var rule = _channelAllocations.FirstOrDefault(a => a.Channel == channel);
        rule?.ReleaseReservation(quantity);

        if (type == ReservationType.Soft)
            SoftReservedQuantity = Math.Max(0, SoftReservedQuantity - quantity);
        else
            HardReservedQuantity = Math.Max(0, HardReservedQuantity - quantity);

        LastUpdatedUtc = DateTimeOffset.UtcNow;
    }
}
