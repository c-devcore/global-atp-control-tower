using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace GlobalAtp.IntegrationTests;

public sealed class ControlTowerEndToEndTests(ControlTowerWebAppFactory factory)
    : IClassFixture<ControlTowerWebAppFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task HealthChecks_LiveAndReady_ReturnHealthy()
    {
        var live = await _client.GetAsync("/health/live");
        var ready = await _client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    [Fact]
    public async Task ConcurrentlyReservingLastUnits_NeverOversellsUnderFlashSaleLoad()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var atpJson = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={deliveryDate}");

        var emeaObj = atpJson.GetProperty("regions")
            .EnumerateArray()
            .First(r => string.Equals(r.GetProperty("region").GetString(), "EMEA", StringComparison.OrdinalIgnoreCase));

        var emeaDtcAtp = emeaObj.GetProperty("channelRingFencedAtp").GetInt32();

        var chunkQty = Math.Max(1, (int)Math.Ceiling(emeaDtcAtp * 0.15));
        var tasks = Enumerable.Range(1, 15).Select(i =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = $"FLASH-EU-{i:D2}",
                    sku = "SHOE-VPR-001",
                    region = "EMEA",
                    channel = "DTC",
                    quantity = chunkQty,
                    type = "Hard",
                    requestedDeliveryDate = deliveryDate
                })
            };
            req.Headers.Add("Idempotency-Key", $"flash-key-{i:D2}");
            return _client.SendAsync(req);
        });

        var responses = await Task.WhenAll(tasks);

        var succeededCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var totalReservedUnits = succeededCount * chunkQty;

        Assert.True(totalReservedUnits <= emeaDtcAtp,
            $"Oversell detected! Reserved {totalReservedUnits} > available {emeaDtcAtp}.");
        Assert.True(succeededCount >= 1);
    }

    [Fact]
    public async Task CrossBorderAllocation_BelowMarginFloor_IsBlockedWith422()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "TEST-MARGIN-BLOCK-01",
                sku = "APRL-GORE-102",
                destinationRegion = "NA",
                channel = "DTC",
                quantity = 100,
                requestedDeliveryDate = deliveryDate,
                allowCrossBorderSplit = true
            })
        };
        req.Headers.Add("Idempotency-Key", "test-margin-block-01");

        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Allocation.MarginGuardrailBlocked", body.GetProperty("code").GetString());
        Assert.True(body.GetProperty("marginSavedUsd").GetDecimal() > 0);
    }

    [Fact]
    public async Task WhatIfSimulation_ModelsSupplyShock_WithoutMutatingLiveInventory()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var before = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?deliveryDate={deliveryDate}");
        var beforeGlobalAtp = ExtractGlobalAtp(before);

        var simResponse = await _client.PostAsJsonAsync("/api/simulations/what-if", new
        {
            sku = "SHOE-VPR-001",
            targetChannel = "DTC",
            requestedDeliveryDate = deliveryDate,
            shipmentDelays = new[] { new { asnNumber = "ASN-VN-9001", additionalDelayDays = 14 } },
            channelRebalances = new[] { new { region = "EMEA", channel = "DTC", newAllocationPercentage = 55 } }
        });

        Assert.Equal(HttpStatusCode.OK, simResponse.StatusCode);
        var simBody = await simResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(simBody.GetProperty("mutatedLiveDatabase").GetBoolean());

        var after = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?deliveryDate={deliveryDate}");
        var afterGlobalAtp = ExtractGlobalAtp(after);

        Assert.Equal(beforeGlobalAtp, afterGlobalAtp);
    }

    [Fact]
    public async Task InboundShipmentDelay_TriggersMassTransitSaga_AndAutonomouslyReallocatesOrder()
    {
        var deliveryDate = "2026-12-26";

        // 1. Place a 900-unit EMEA DTC reservation relying on ASN-ID-9002
        var reserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "SAGA-E2E-ORDER-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 900,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        reserveReq.Headers.Add("Idempotency-Key", "saga-e2e-key-01");
        var reserveRes = await _client.SendAsync(reserveReq);
        Assert.Equal(HttpStatusCode.Created, reserveRes.StatusCode);

        // 2. Report a 10-day delay on ASN-ID-9002
        var delayRes = await _client.PostAsJsonAsync("/api/shipments/ASN-ID-9002/delay", new
        {
            delayDays = 10,
            reason = "Automated E2E Test Port Congestion"
        });
        Assert.Equal(HttpStatusCode.Accepted, delayRes.StatusCode);

        var delayBody = await delayRes.Content.ReadFromJsonAsync<JsonElement>();
        var correlationId = delayBody.GetProperty("correlationId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(correlationId));

        // 3. Poll Saga state until MassTransit/RabbitMQ processes the outbox event
        JsonElement sagaState = default;
        var resolved = false;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(250);
            var pollRes = await _client.GetAsync($"/api/disruptions/{correlationId}");
            if (pollRes.StatusCode != HttpStatusCode.OK)
                continue;

            sagaState = await pollRes.Content.ReadFromJsonAsync<JsonElement>();
            var state = sagaState.GetProperty("currentState").GetString();
            if (state is "Resolved" or "Escalated")
            {
                resolved = true;
                break;
            }
        }

        Assert.True(resolved, "Disruption Saga did not reach a terminal state within 5 seconds.");
        Assert.Equal("Resolved", sagaState.GetProperty("currentState").GetString());
        Assert.True(sagaState.GetProperty("reallocatedOrdersCount").GetInt32() >= 1);
    }

    private static int ExtractGlobalAtp(JsonElement atpRoot)
    {
        foreach (var prop in atpRoot.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number &&
                prop.Name.Contains("Atp", StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.GetInt32();
            }
        }

        throw new InvalidOperationException($"Global ATP numeric property not found in JSON: {atpRoot}");
    }
}
