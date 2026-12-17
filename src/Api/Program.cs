using System.Text.Json.Serialization;
using GlobalAtp.Api.Features.Allocation;
using GlobalAtp.Api.Features.Atp;
using GlobalAtp.Api.Features.Reservations;
using GlobalAtp.Api.Infrastructure.Caching;
using GlobalAtp.Api.Infrastructure.Locking;
using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using Scalar.AspNetCore;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddOpenApi();

var postgresConn = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Postgres connection string is missing.");
var redisConn = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("Redis connection string is missing.");
var rabbitConn = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("RabbitMq connection string is missing.");

builder.Services.AddDbContext<AtpDbContext>(options =>
    options.UseNpgsql(postgresConn));

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(redisConn));
builder.Services.AddSingleton<IDistributedLockService, RedisDistributedLockService>();
builder.Services.AddScoped<IAtpCacheService, RedisAtpCacheService>();

builder.Services.AddSingleton<IConnection>(_ =>
{
    var factory = new ConnectionFactory { Uri = new Uri(rabbitConn) };
    return factory.CreateConnectionAsync().GetAwaiter().GetResult();
});

builder.Services.AddScoped<GetGlobalAtp.Handler>();
builder.Services.AddScoped<ReserveStock.Handler>();
builder.Services.AddScoped<AllocateOrder.Handler>();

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

app.Run();

public partial class Program;
