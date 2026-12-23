using GlobalAtp.Api.Infrastructure.Idempotency;
using GlobalAtp.Api.Infrastructure.Persistence;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GlobalAtp.Api.Features.Disruptions;

public static class ReportShipmentDelay
{
    public sealed record ReportDelayRequest(int DelayDays, string Reason);

    public sealed record ReportDelayAcceptedResponse(
        Guid CorrelationId,
        string AsnNumber,
        int DelayDays,
        string StatusUrl);

    public static IEndpointRouteBuilder MapDisruptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/shipments/{asnNumber}/delay", async (
            [FromRoute] string asnNumber,
            [FromBody] ReportDelayRequest request,
            [FromHeader(Name = "X-Tenant-Id")] string? tenantId,
            IPublishEndpoint publishEndpoint,
            AtpDbContext db,
            CancellationToken ct) =>
        {
            if (request.DelayDays <= 0)
            {
                return Results.BadRequest(new
                {
                    Code = "Disruption.InvalidDelayDays",
                    Message = "DelayDays must be at least 1."
                });
            }

            var resolvedTenant = string.IsNullOrWhiteSpace(tenantId)
                ? DatabaseInitializer.DefaultTenantId
                : tenantId.Trim();

            var normalizedAsn = asnNumber.Trim().ToUpperInvariant();
            var correlationId = Guid.NewGuid();

            await publishEndpoint.Publish(new InboundShipmentDelayed(
                CorrelationId: correlationId,
                TenantId: resolvedTenant,
                AsnNumber: normalizedAsn,
                DelayDays: request.DelayDays,
                Reason: request.Reason,
                OccurredAtUtc: DateTimeOffset.UtcNow), ct);

            // Flushes the MassTransit Transactional Outbox to RabbitMQ atomically
            await db.SaveChangesAsync(ct);

            return Results.Accepted(
                $"/api/disruptions/{correlationId}",
                new ReportDelayAcceptedResponse(
                    CorrelationId: correlationId,
                    AsnNumber: normalizedAsn,
                    DelayDays: request.DelayDays,
                    StatusUrl: $"/api/disruptions/{correlationId}"));
        })
        .AddEndpointFilter<IdempotencyEndpointFilter>()
        .WithName("ReportShipmentDelay")
        .WithTags("Supply Disruption Saga")
        .Produces<ReportDelayAcceptedResponse>(StatusCodes.Status202Accepted)
        .Produces(StatusCodes.Status400BadRequest);

        app.MapGet("/api/disruptions/{correlationId:guid}", async (
            [FromRoute] Guid correlationId,
            AtpDbContext db,
            CancellationToken ct) =>
        {
            var saga = await db.Set<DisruptionSagaState>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.CorrelationId == correlationId, ct);

            return saga is not null
                ? Results.Ok(saga)
                : Results.NotFound(new { Code = "Disruption.SagaNotFound", Message = $"No disruption saga found for ID '{correlationId}'." });
        })
        .WithName("GetDisruptionSagaStatus")
        .WithTags("Supply Disruption Saga")
        .Produces<DisruptionSagaState>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        return app;
    }
}
