using GlobalAtp.Api.Domain;
using GlobalAtp.Api.Features.Disruptions;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Infrastructure.Persistence;

public sealed class AtpDbContext(DbContextOptions<AtpDbContext> options) : DbContext(options)
{
    public DbSet<InventoryPosition> InventoryPositions => Set<InventoryPosition>();
    public DbSet<ChannelAllocation> ChannelAllocations => Set<ChannelAllocation>();
    public DbSet<InboundShipment> InboundShipments => Set<InboundShipment>();
    public DbSet<StockReservation> StockReservations => Set<StockReservation>();
    public DbSet<MarginAuditLog> MarginAuditLogs => Set<MarginAuditLog>();
    public DbSet<DisruptionSagaState> DisruptionSagas => Set<DisruptionSagaState>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InventoryPosition>(builder =>
        {
            builder.ToTable("inventory_positions");
            builder.HasKey(x => x.Id);

            builder.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            builder.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            builder.Property(x => x.ProductName).HasMaxLength(200).IsRequired();
            builder.Property(x => x.Region).HasConversion<string>().HasMaxLength(16);
            builder.Property(x => x.DistributionCenterCode).HasMaxLength(32).IsRequired();
            builder.Property(x => x.UnitRetailPriceUsd).HasPrecision(18, 2);
            builder.Property(x => x.UnitLandedCostUsd).HasPrecision(18, 2);

            builder.Property(x => x.RowVersion)
                .IsRowVersion();

            builder.HasIndex(x => new { x.TenantId, x.Sku, x.Region, x.DistributionCenterCode })
                .IsUnique();

            builder.HasMany(x => x.ChannelAllocations)
                .WithOne()
                .HasForeignKey(x => x.InventoryPositionId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasMany(x => x.InboundShipments)
                .WithOne()
                .HasForeignKey(x => x.InventoryPositionId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.Navigation(x => x.ChannelAllocations).UsePropertyAccessMode(PropertyAccessMode.Field);
            builder.Navigation(x => x.InboundShipments).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<ChannelAllocation>(builder =>
        {
            builder.ToTable("channel_allocations");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Channel).HasConversion<string>().HasMaxLength(32);
            builder.Property(x => x.MinMarginThresholdPercent).HasPrecision(5, 2);
            builder.Property(x => x.RowVersion)
                .IsRowVersion();
            builder.HasIndex(x => new { x.InventoryPositionId, x.Channel }).IsUnique();
        });

        modelBuilder.Entity<InboundShipment>(builder =>
        {
            builder.ToTable("inbound_shipments");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.AsnNumber).HasMaxLength(64).IsRequired();
            builder.Property(x => x.SupplierFactoryCode).HasMaxLength(64).IsRequired();
            builder.Property(x => x.TransportMode).HasMaxLength(16).IsRequired();
            builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            builder.Property(x => x.DelayReason).HasMaxLength(500);
            builder.Property(x => x.RowVersion)
                .IsRowVersion();
            builder.HasIndex(x => x.AsnNumber).IsUnique();
        });

        modelBuilder.Entity<StockReservation>(builder =>
        {
            builder.ToTable("stock_reservations");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            builder.Property(x => x.ParentOrderReference).HasMaxLength(64).IsRequired();
            builder.Property(x => x.LegNumber).IsRequired();
            builder.Property(x => x.OrderReference).HasMaxLength(80).IsRequired();
            builder.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            builder.Property(x => x.Region).HasConversion<string>().HasMaxLength(16);
            builder.Property(x => x.Channel).HasConversion<string>().HasMaxLength(32);
            builder.Property(x => x.Type).HasConversion<string>().HasMaxLength(16);
            builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            builder.Property(x => x.EstimatedMarginUsd).HasPrecision(18, 2);
            builder.HasIndex(x => new { x.TenantId, x.ParentOrderReference, x.LegNumber }).IsUnique();
        });

        modelBuilder.Entity<MarginAuditLog>(builder =>
        {
            builder.ToTable("margin_audit_logs");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            builder.Property(x => x.OrderReference).HasMaxLength(64).IsRequired();
            builder.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            builder.Property(x => x.DestinationRegion).HasConversion<string>().HasMaxLength(16);
            builder.Property(x => x.Channel).HasConversion<string>().HasMaxLength(32);
            builder.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(32);
            builder.Property(x => x.GrossMarginBeforeShippingUsd).HasPrecision(18, 2);
            builder.Property(x => x.EstimatedShippingCostUsd).HasPrecision(18, 2);
            builder.Property(x => x.NetMarginPercent).HasPrecision(5, 2);
            builder.Property(x => x.MarginSavedUsd).HasPrecision(18, 2);
            builder.Property(x => x.Rationale).HasMaxLength(1000);
        });

        modelBuilder.Entity<DisruptionSagaState>(builder =>
        {
            builder.ToTable("disruption_sagas");
            builder.HasKey(x => x.CorrelationId);
            builder.Property(x => x.CurrentState).HasMaxLength(64).IsRequired();
            builder.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            builder.Property(x => x.AsnNumber).HasMaxLength(64).IsRequired();
            builder.Property(x => x.Sku).HasMaxLength(64).IsRequired();
            builder.Property(x => x.Reason).HasMaxLength(500);
            builder.Property(x => x.RevenueAtRiskUsd).HasPrecision(18, 2);
            builder.Property(x => x.MitigationSummary).HasMaxLength(1000);
        });

        // MassTransit EF Core Transactional Outbox & Inbox tables
        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();
    }
}
