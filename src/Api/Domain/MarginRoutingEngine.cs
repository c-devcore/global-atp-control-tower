namespace GlobalAtp.Api.Domain;

public sealed record AllocationLeg(
    Guid InventoryPositionId,
    Region SourceRegion,
    string DistributionCenterCode,
    int AllocatedQuantity,
    bool IsCrossBorder,
    decimal UnitShippingCostUsd,
    decimal LegShippingCostUsd);

public sealed record MarginRoutingEvaluation(
    bool IsApproved,
    RoutingDecisionOutcome Outcome,
    decimal TotalRevenueUsd,
    decimal GrossMarginBeforeShippingUsd,
    decimal TotalShippingCostUsd,
    decimal NetMarginUsd,
    decimal NetMarginPercent,
    decimal RequiredMinMarginPercent,
    decimal MarginSavedUsd,
    string Rationale,
    IReadOnlyList<AllocationLeg> Legs);

public static class MarginRoutingEngine
{
    private const decimal DomesticGroundShippingPerUnitUsd = 8.00m;
    private const decimal CrossBorderAirFreightPerUnitUsd = 95.00m;

    public static decimal GetLaneShippingCostPerUnit(Region sourceRegion, Region destinationRegion) =>
        sourceRegion == destinationRegion
            ? DomesticGroundShippingPerUnitUsd
            : CrossBorderAirFreightPerUnitUsd;

    public static MarginRoutingEvaluation Evaluate(
        IReadOnlyList<InventoryPosition> regionalPositions,
        Region destinationRegion,
        SalesChannel channel,
        int requestedQuantity,
        bool allowCrossBorderSplit,
        DateOnly requestedDeliveryDate,
        DateOnly asOfDate)
    {
                if (regionalPositions.Count == 0)
        {
            return new MarginRoutingEvaluation(
                IsApproved: false,
                Outcome: RoutingDecisionOutcome.BlockedMarginGuardrail,
                TotalRevenueUsd: 0m,
                GrossMarginBeforeShippingUsd: 0m,
                TotalShippingCostUsd: 0m,
                NetMarginUsd: 0m,
                NetMarginPercent: 0m,
                RequiredMinMarginPercent: 0m,
                MarginSavedUsd: 0m,
                Rationale: "No regional inventory positions found for SKU.",
                Legs: []);
        }
        
        // Prioritize domestic DC first, then sort foreign DCs by highest available channel ATP
        var orderedPositions = regionalPositions
            .OrderByDescending(p => p.Region == destinationRegion)
            .ThenByDescending(p => p.CalculateChannelAtp(channel, requestedDeliveryDate, asOfDate))
            .ToList();

        var remaining = requestedQuantity;
        var legs = new List<AllocationLeg>();

        foreach (var pos in orderedPositions)
        {
            if (remaining <= 0)
                break;

            var isCrossBorder = pos.Region != destinationRegion;
            if (isCrossBorder && !allowCrossBorderSplit)
                continue;

            var available = pos.CalculateChannelAtp(channel, requestedDeliveryDate, asOfDate);
            if (available <= 0)
                continue;

            var take = Math.Min(remaining, available);
            var unitShipCost = GetLaneShippingCostPerUnit(pos.Region, destinationRegion);

            legs.Add(new AllocationLeg(
                InventoryPositionId: pos.Id,
                SourceRegion: pos.Region,
                DistributionCenterCode: pos.DistributionCenterCode,
                AllocatedQuantity: take,
                IsCrossBorder: isCrossBorder,
                UnitShippingCostUsd: unitShipCost,
                LegShippingCostUsd: Math.Round(unitShipCost * take, 2)));

            remaining -= take;
        }

        var referencePosition = orderedPositions[0];
        var minMarginPercent = referencePosition.ChannelAllocations
            .FirstOrDefault(a => a.Channel == channel)?.MinMarginThresholdPercent ?? 20.0m;

        if (remaining > 0)
        {
            return new MarginRoutingEvaluation(
                IsApproved: false,
                Outcome: RoutingDecisionOutcome.BlockedMarginGuardrail,
                TotalRevenueUsd: 0m,
                GrossMarginBeforeShippingUsd: 0m,
                TotalShippingCostUsd: 0m,
                NetMarginUsd: 0m,
                NetMarginPercent: 0m,
                RequiredMinMarginPercent: minMarginPercent,
                MarginSavedUsd: 0m,
                Rationale: allowCrossBorderSplit
                    ? $"Insufficient global ring-fenced inventory across all DCs (short by {remaining} units)."
                    : $"Insufficient domestic inventory in {destinationRegion} (short by {remaining} units) and cross-border split is disabled.",
                Legs: legs);
        }

        var totalRevenue = legs.Sum(l =>
        {
            var pos = orderedPositions.First(p => p.Id == l.InventoryPositionId);
            return pos.UnitRetailPriceUsd * l.AllocatedQuantity;
        });

        var totalLandedCost = legs.Sum(l =>
        {
            var pos = orderedPositions.First(p => p.Id == l.InventoryPositionId);
            return pos.UnitLandedCostUsd * l.AllocatedQuantity;
        });

        var grossMarginBeforeShipping = totalRevenue - totalLandedCost;
        var totalShipping = legs.Sum(l => l.LegShippingCostUsd);
        var netMarginUsd = grossMarginBeforeShipping - totalShipping;
        var netMarginPercent = totalRevenue <= 0m
            ? 0m
            : Math.Round((netMarginUsd / totalRevenue) * 100m, 2);

        var hasCrossBorder = legs.Any(l => l.IsCrossBorder);

        if (netMarginPercent < minMarginPercent)
        {
            // Quantify the exact margin erosion prevented by blocking this unprofitable split shipment
            var crossBorderExcessFreight = legs
                .Where(l => l.IsCrossBorder)
                .Sum(l => (CrossBorderAirFreightPerUnitUsd - DomesticGroundShippingPerUnitUsd) * l.AllocatedQuantity);

            return new MarginRoutingEvaluation(
                IsApproved: false,
                Outcome: RoutingDecisionOutcome.BlockedMarginGuardrail,
                TotalRevenueUsd: Math.Round(totalRevenue, 2),
                GrossMarginBeforeShippingUsd: Math.Round(grossMarginBeforeShipping, 2),
                TotalShippingCostUsd: Math.Round(totalShipping, 2),
                NetMarginUsd: Math.Round(netMarginUsd, 2),
                NetMarginPercent: netMarginPercent,
                RequiredMinMarginPercent: minMarginPercent,
                MarginSavedUsd: Math.Round(crossBorderExcessFreight, 2),
                Rationale: $"Cross-border split shipment yields {netMarginPercent}% net margin, breaching the {minMarginPercent}% {channel} guardrail due to ${totalShipping:N2} air freight.",
                Legs: legs);
        }

        var outcome = hasCrossBorder
            ? RoutingDecisionOutcome.ApprovedCrossBorder
            : RoutingDecisionOutcome.ApprovedDomestic;

        return new MarginRoutingEvaluation(
            IsApproved: true,
            Outcome: outcome,
            TotalRevenueUsd: Math.Round(totalRevenue, 2),
            GrossMarginBeforeShippingUsd: Math.Round(grossMarginBeforeShipping, 2),
            TotalShippingCostUsd: Math.Round(totalShipping, 2),
            NetMarginUsd: Math.Round(netMarginUsd, 2),
            NetMarginPercent: netMarginPercent,
            RequiredMinMarginPercent: minMarginPercent,
            MarginSavedUsd: 0m,
            Rationale: hasCrossBorder
                ? $"Approved multi-region split fulfillment at {netMarginPercent}% net margin (>= {minMarginPercent}% threshold)."
                : $"Approved domestic fulfillment from {destinationRegion} at {netMarginPercent}% net margin.",
            Legs: legs);
    }
}
