using GlobalAtp.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    public const string DefaultTenantId = "global-athletics";

    public static async Task ResetAndSeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AtpDbContext>();

        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM stock_reservations;
            DELETE FROM margin_audit_logs;
            DELETE FROM disruption_sagas;
            DELETE FROM inbound_shipments;
            DELETE FROM channel_allocations;
            DELETE FROM inventory_positions;
            """, ct);

        await InitializeAndSeedAsync(services, ct);
    }

    public static async Task InitializeAndSeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AtpDbContext>();

        await db.Database.EnsureCreatedAsync(ct);

        if (await db.InventoryPositions.AnyAsync(ct))
            return;

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // 1. Flagship Hype Sneaker across APAC, EMEA, NA
        var apacSneakerId = Guid.Parse("11111111-1111-1111-1111-111111111101");
        var apacSneaker = new InventoryPosition(
            apacSneakerId, DefaultTenantId, "SHOE-VPR-001", "AeroStride Carbon Pro",
            Region.APAC, "DC-SIN-01",
            onHandQuantity: 2500, safetyStockBuffer: 100, regionalLeadTimeDays: 2,
            unitRetailPriceUsd: 240.00m, unitLandedCostUsd: 68.00m);
        apacSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), apacSneakerId, SalesChannel.DTC, 65, 35.0m));
        apacSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), apacSneakerId, SalesChannel.B2BWholesale, 35, 18.0m));
        apacSneaker.AddInboundShipment(new InboundShipment(
            Guid.Parse("22222222-2222-2222-2222-222222222201"),
            apacSneakerId, "ASN-VN-9001", "FAC-VN-HOCHIMINH-04", "AIR", 600, today.AddDays(3)));

        var emeaSneakerId = Guid.Parse("11111111-1111-1111-1111-111111111102");
        var emeaSneaker = new InventoryPosition(
            emeaSneakerId, DefaultTenantId, "SHOE-VPR-001", "AeroStride Carbon Pro",
            Region.EMEA, "DC-RTM-01",
            onHandQuantity: 850, safetyStockBuffer: 100, regionalLeadTimeDays: 3,
            unitRetailPriceUsd: 240.00m, unitLandedCostUsd: 72.00m);
        emeaSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), emeaSneakerId, SalesChannel.DTC, 70, 35.0m));
        emeaSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), emeaSneakerId, SalesChannel.B2BWholesale, 30, 18.0m));
        emeaSneaker.AddInboundShipment(new InboundShipment(
            Guid.Parse("22222222-2222-2222-2222-222222222202"),
            emeaSneakerId, "ASN-ID-9002", "FAC-ID-JAKARTA-02", "OCEAN", 1000, today.AddDays(6)));

        var naSneakerId = Guid.Parse("11111111-1111-1111-1111-111111111103");
        var naSneaker = new InventoryPosition(
            naSneakerId, DefaultTenantId, "SHOE-VPR-001", "AeroStride Carbon Pro",
            Region.NA, "DC-MEM-01",
            onHandQuantity: 4500, safetyStockBuffer: 150, regionalLeadTimeDays: 3,
            unitRetailPriceUsd: 240.00m, unitLandedCostUsd: 74.00m);
        naSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), naSneakerId, SalesChannel.DTC, 70, 35.0m));
        naSneaker.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), naSneakerId, SalesChannel.B2BWholesale, 30, 18.0m));
        naSneaker.AddInboundShipment(new InboundShipment(
            Guid.Parse("22222222-2222-2222-2222-222222222203"),
            naSneakerId, "ASN-VN-9003", "FAC-VN-HOCHIMINH-04", "OCEAN", 800, today.AddDays(8)));

        // 2. Core Technical Running Jacket across EMEA & NA
        var emeaJacketId = Guid.Parse("11111111-1111-1111-1111-111111111104");
        var emeaJacket = new InventoryPosition(
            emeaJacketId, DefaultTenantId, "APRL-GORE-102", "StormShield Ultralight Jacket",
            Region.EMEA, "DC-RTM-01",
            onHandQuantity: 3000, safetyStockBuffer: 200, regionalLeadTimeDays: 2,
            unitRetailPriceUsd: 180.00m, unitLandedCostUsd: 54.00m);
        emeaJacket.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), emeaJacketId, SalesChannel.DTC, 60, 30.0m));
        emeaJacket.AddChannelAllocation(new ChannelAllocation(Guid.NewGuid(), emeaJacketId, SalesChannel.B2BWholesale, 40, 15.0m));

        db.InventoryPositions.AddRange(apacSneaker, emeaSneaker, naSneaker, emeaJacket);
        await db.SaveChangesAsync(ct);
    }
}
