using GlobalAtp.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;
using System.Runtime.CompilerServices;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Images;

namespace GlobalAtp.IntegrationTests;

public sealed class ControlTowerWebAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    [ModuleInitializer]
    internal static void ConfigureTestcontainers()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
    }

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .WithImagePullPolicy(PullPolicy.Missing) 
        .WithDatabase("global_atp_test")
        .WithUsername("atp_user")
        .WithPassword("atp_password")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder()
        .WithImage("redis:7-alpine")
        .WithImagePullPolicy(PullPolicy.Missing)
        .Build();

    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder()
        .WithImage("rabbitmq:4-management-alpine")
        .WithImagePullPolicy(PullPolicy.Missing)
        .WithUsername("atp_user")
        .WithPassword("atp_password")
        .Build();

    public Task PauseRedisAsync() => _redis.PauseAsync();

    public Task UnpauseRedisAsync() => _redis.UnpauseAsync();

    public async Task ResetDatabaseAsync()
    {
        await DatabaseInitializer.ResetAndSeedAsync(Services);

        var redis = Services.GetRequiredService<IConnectionMultiplexer>();
        foreach (var endpoint in redis.GetEndPoints())
        {
            var server = redis.GetServer(endpoint);
            await server.FlushDatabaseAsync();
        }
    }

    public async Task InitializeAsync()
    {
        await Task.WhenAll(
            _postgres.StartAsync(),
            _redis.StartAsync(),
            _rabbitMq.StartAsync());

        Environment.SetEnvironmentVariable("ConnectionStrings__Postgres", _postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("ConnectionStrings__Redis", $"{_redis.GetConnectionString()},allowAdmin=true");
        Environment.SetEnvironmentVariable("ConnectionStrings__RabbitMq", _rabbitMq.GetConnectionString());
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();

        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _redis.DisposeAsync().AsTask(),
            _rabbitMq.DisposeAsync().AsTask());
    }
}
