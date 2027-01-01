using System.Text.Json.Serialization;
using GlobalAtp.Api.Features.Allocation;
using GlobalAtp.Api.Features.Atp;
using GlobalAtp.Api.Features.Disruptions;
using GlobalAtp.Api.Features.Reservations;
using GlobalAtp.Api.Features.Simulations;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Persistence;
using MassTransit;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using Scalar.AspNetCore;
using StackExchange.Redis;
using GlobalAtp.Api.Infrastructure.Observability;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddOpenApi();

var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService(ControlTowerTelemetry.ServiceName, serviceVersion: ControlTowerTelemetry.ServiceVersion))
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddSource(ControlTowerTelemetry.ServiceName)
            .AddSource("MassTransit");

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            tracing.AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddMeter(ControlTowerTelemetry.ServiceName)
            .AddMeter("MassTransit");

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            metrics.AddOtlpExporter();
    });

var postgresConn = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Postgres connection string is missing.");
var redisConn = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("Redis connection string is missing.");
var rabbitConn = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("RabbitMq connection string is missing.");

builder.Services.AddDbContext<AtpDbContext>(options =>
    options.UseNpgsql(postgresConn, npgsql => npgsql.CommandTimeout(5)));

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var options = ConfigurationOptions.Parse(redisConn);
    options.AbortOnConnectFail = false;
    options.ConnectTimeout = 2000;
    options.SyncTimeout = 2000;
    return ConnectionMultiplexer.Connect(options);
});

builder.Services.AddSingleton<IDistributedLockService, RedisDistributedLockService>();
builder.Services.AddScoped<IAtpCacheService, RedisAtpCacheService>();

builder.Services.AddSingleton<RabbitMQ.Client.IConnection>(_ =>
{
    var factory = new RabbitMQ.Client.ConnectionFactory
    {
        Uri = new Uri(rabbitConn),
        RequestedConnectionTimeout = TimeSpan.FromSeconds(2)
    };
    return factory.CreateConnectionAsync().GetAwaiter().GetResult();
});

builder.Services.AddMassTransit(x =>
{
    x.SetKebabCaseEndpointNameFormatter();

    x.AddSagaStateMachine<DisruptionSagaStateMachine, DisruptionSagaState>()
        .EntityFrameworkRepository(r =>
        {
            r.ConcurrencyMode = ConcurrencyMode.Optimistic;
            r.ExistingDbContext<AtpDbContext>();
            r.UsePostgres();
        });

    x.AddEntityFrameworkOutbox<AtpDbContext>(o =>
    {
        o.UsePostgres();
        o.UseBusOutbox();
    });

    // Enforce Transactional Inbox deduplication + Two-Tier Retries on all Saga/Consumer endpoints
    x.AddConfigureEndpointsCallback((context, _, cfg) =>
    {
        cfg.UseEntityFrameworkOutbox<AtpDbContext>(context);

        // Tier 1: Fast in-memory retries with jitter, ignoring non-transient poison pills
        cfg.UseMessageRetry(r =>
        {
            r.Ignore<ArgumentException>();
            r.Ignore<System.Text.Json.JsonException>();
            r.Exponential(3, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        });

        // Tier 2: Delayed broker redelivery to survive sustained flash-sale lock contention
        cfg.UseDelayedRedelivery(r =>
        {
            r.Ignore<ArgumentException>();
            r.Ignore<System.Text.Json.JsonException>();
            r.Intervals(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(25));
        });
    });

    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(new Uri(rabbitConn));
        cfg.ConfigureEndpoints(context);
    });
});

builder.Services.AddScoped<GetGlobalAtp.Handler>();
builder.Services.AddScoped<ReserveStock.Handler>();
builder.Services.AddScoped<AllocateOrder.Handler>();
builder.Services.AddScoped<ReportShipmentDelay.Handler>();

builder.Services.AddHealthChecks()
    .AddNpgSql(postgresConn, name: "postgresql", tags: ["ready"])
    .AddRedis(redisConn, name: "redis", tags: ["ready"])
    .AddRabbitMQ(name: "rabbitmq", tags: ["ready"]);

var app = builder.Build();

await DatabaseInitializer.InitializeAndSeedAsync(app.Services);

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});

app.MapGet("/", () => Results.Ok(new
{
    Service = "Global ATP & Material Availability Control Tower",
    Status = "Operational",
    Docs = "/scalar/v1"
}));

app.MapAtpEndpoints();
app.MapReservationEndpoints();
app.MapAllocationEndpoints();
app.MapDisruptionEndpoints();
app.MapSimulationEndpoints();
app.MapGet("/api/observability/kpis", () => Results.Ok(ControlTowerTelemetry.GetExecutiveKpiSnapshot()))
    .WithName("GetExecutiveKpiSnapshot")
    .WithTags("Observability");

app.Run();

public partial class Program;
