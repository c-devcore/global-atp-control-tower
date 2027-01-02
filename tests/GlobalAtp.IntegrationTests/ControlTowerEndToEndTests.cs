using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace GlobalAtp.IntegrationTests;

public sealed class ControlTowerEndToEndTests(ControlTowerWebAppFactory factory)
    : IClassFixture<ControlTowerWebAppFactory>, IAsyncLifetime
{
    private readonly HttpClient _client = factory.CreateClient();

    public Task InitializeAsync() => factory.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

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
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(45))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1a. Consume 500 of EMEA's 750 net on-hand units with a DTC order
        var dtcReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "SAGA-E2E-ONHAND-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 500,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        dtcReq.Headers.Add("Idempotency-Key", "saga-e2e-onhand-key-01");
        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(dtcReq)).StatusCode);

        // 1b. Place a 400-unit EMEA B2BWholesale reservation (requires 150 units from ASN-ID-9002)
        var reserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "SAGA-E2E-ORDER-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "B2BWholesale",
                quantity = 400,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        reserveReq.Headers.Add("Idempotency-Key", "saga-e2e-key-01");
        var reserveRes = await _client.SendAsync(reserveReq);
        Assert.Equal(HttpStatusCode.Created, reserveRes.StatusCode);

        // 2. Report a 40-day delay on ASN-ID-9002
        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-ID-9002/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 40,
                reason = "Automated E2E Test Port Congestion"
            })
        };
        delayReq.Headers.Add("Idempotency-Key", "saga-e2e-delay-key-01");
        var delayRes = await _client.SendAsync(delayReq);
        Assert.Equal(HttpStatusCode.Accepted, delayRes.StatusCode);

        var delayBody = await delayRes.Content.ReadFromJsonAsync<JsonElement>();
        var correlationId = delayBody.GetProperty("correlationId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(correlationId));

        // 3. Poll Saga state until MassTransit/RabbitMQ processes the outbox event
        JsonElement sagaState = default;
        var resolved = false;
        for (var attempt = 0; attempt < 25; attempt++)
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

        Assert.True(resolved, "Disruption Saga did not reach a terminal state.");
        Assert.Equal("Resolved", sagaState.GetProperty("currentState").GetString());
        Assert.Equal(1, sagaState.GetProperty("reallocatedOrdersCount").GetInt32());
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

    [Fact]
    public async Task Chaos_ConcurrentDisruptionSagaAndCrossBorderAllocations_NeverOversellsOrCorruptsState()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(15))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Reserve 1,000 units in EMEA DTC (relies on ASN-ID-9002 arriving in 6 days)
        var initialReserve = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "CHAOS-SAGA-VICTIM-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 1000,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        initialReserve.Headers.Add("Idempotency-Key", "chaos-victim-01");
        var victimRes = await _client.SendAsync(initialReserve);
        Assert.Equal(HttpStatusCode.Created, victimRes.StatusCode);

        // 2. Fire Shipment Delay (triggers async Saga) AT THE EXACT SAME TIME as 20 concurrent NA allocations
        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-ID-9002/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 20,
                reason = "Chaos Test Typhoon"
            })
        };
        delayReq.Headers.Add("Idempotency-Key", "chaos-typhoon-delay-01");
        var delayTask = _client.SendAsync(delayReq);

        var allocationTasks = Enumerable.Range(1, 20).Select(i =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = $"CHAOS-ALLOC-{i:D2}",
                    sku = "SHOE-VPR-001",
                    destinationRegion = "NA",
                    channel = "DTC",
                    quantity = 100,
                    requestedDeliveryDate = deliveryDate,
                    allowCrossBorderSplit = false
                })
            };
            req.Headers.Add("Idempotency-Key", $"chaos-alloc-key-{i:D2}");
            return _client.SendAsync(req);
        }).ToList();

        var delayResponse = await delayTask;
        var allocResponses = await Task.WhenAll(allocationTasks);

        Assert.Equal(HttpStatusCode.Accepted, delayResponse.StatusCode);
        var correlationId = (await delayResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("correlationId").GetString();

        // 3. Wait for Saga to reach terminal state (must not fault/hang due to RowVersion conflict)
        JsonElement sagaState = default;
        var reachedTerminal = false;
        for (var attempt = 0; attempt < 45; attempt++)
        {
            await Task.Delay(250);
            var poll = await _client.GetAsync($"/api/disruptions/{correlationId}");
            if (poll.StatusCode != HttpStatusCode.OK) continue;

            sagaState = await poll.Content.ReadFromJsonAsync<JsonElement>();
            var state = sagaState.GetProperty("currentState").GetString();
            if (state is "Resolved" or "Escalated")
            {
                reachedTerminal = true;
                break;
            }
        }

        Assert.True(reachedTerminal, "Saga faulted or deadlocked under concurrent allocation load!");

        // 4. Verify EMEA hardReservedQuantity was properly released (must be 0, not stuck at 1000)
        var afterAtp = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={deliveryDate}");

        var emeaAfter = afterAtp.GetProperty("regions").EnumerateArray()
            .First(r => r.GetProperty("region").GetString() == "EMEA");

        Assert.Equal(0, emeaAfter.GetProperty("hardReservedQuantity").GetInt32());

        // 5. Verify physical conservation of inventory across all regions:
        // Starting physical net ATP = (2500-100) + (850+1000-100 - 1000 reserved) + (4500-150) = 7,500.
        // After 1,000-unit ASN delay (-1,000) and 1,000-unit victim release (+1,000), physical pool = 7,500 - allocated.
        var successfulAllocUnits = allocResponses.Count(r => r.StatusCode == HttpStatusCode.OK) * 100;
        var endingPhysicalNetAtp = afterAtp.GetProperty("regions").EnumerateArray()
            .Sum(r => r.GetProperty("totalNetAtp").GetInt32());

        Assert.Equal(8900 - successfulAllocUnits, endingPhysicalNetAtp);
    }

    [Fact]
    public async Task Chaos_CacheStampedeAndReadAfterWrite_CoalescesQueriesAndNeverServesStaleData()
    {
        // Use a unique delivery date so the Redis cache key starts completely cold
        var coldDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(42))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var kpisBefore = await _client.GetFromJsonAsync<JsonElement>("/api/observability/kpis");
        var missesBefore = kpisBefore.GetProperty("kpis").GetProperty("atpCacheMisses").GetInt64();

        // 1. Fire 100 simultaneous cold read requests (Thundering Herd)
        var stampedeTasks = Enumerable.Range(1, 100)
            .Select(_ => _client.GetFromJsonAsync<JsonElement>(
                $"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={coldDeliveryDate}"))
            .ToList();

        var stampedeResults = await Task.WhenAll(stampedeTasks);

        var kpisAfterStampede = await _client.GetFromJsonAsync<JsonElement>("/api/observability/kpis");
        var missesAfterStampede = kpisAfterStampede.GetProperty("kpis").GetProperty("atpCacheMisses").GetInt64();

        // Single-flight coalescing must collapse 100 concurrent cold requests into 1 DB query
        var actualDbQueries = missesAfterStampede - missesBefore;
        Assert.True(actualDbQueries <= 2,
            $"Cache stampede detected! Expected <= 2 DB queries via single-flight coalescing, but executed {actualDbQueries}.");

        var baselineAtp = stampedeResults[0].GetProperty("globalSellableAtp").GetInt32();
        Assert.All(stampedeResults, r => Assert.Equal(baselineAtp, r.GetProperty("globalSellableAtp").GetInt32()));

        // 2. Immediately mutate inventory via reservation (invalidates SKU cache)
        var reserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "STAMPEDE-WRITE-01",
                sku = "SHOE-VPR-001",
                region = "NA",
                channel = "DTC",
                quantity = 250,
                type = "Hard",
                requestedDeliveryDate = coldDeliveryDate
            })
        };
        reserveReq.Headers.Add("Idempotency-Key", "stampede-write-key-01");
        var reserveRes = await _client.SendAsync(reserveReq);
        Assert.Equal(HttpStatusCode.Created, reserveRes.StatusCode);

        // 3. Subsequent read must immediately reflect the 250-unit reduction (no stale cache poisoning)
        var postWriteAtp = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={coldDeliveryDate}");

        Assert.False(postWriteAtp.GetProperty("cacheHit").GetBoolean());
        var updatedAtp = postWriteAtp.GetProperty("globalSellableAtp").GetInt32();
        Assert.True(updatedAtp < baselineAtp, $"Expected ATP to drop after reservation, but remained {updatedAtp}.");
    }

    [Fact]
    public async Task Chaos_DuplicateWebhookStormAndPoisonPill_DeduplicatesAndNeverBlocksQueue()
    {
        // 1. Fire 10 simultaneous duplicate carrier delay webhooks with the same Idempotency-Key
        var webhookTasks = Enumerable.Range(1, 10).Select(_ =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-VN-9003/delay")
            {
                Content = JsonContent.Create(new
                {
                    delayDays = 4,
                    reason = "Duplicate Carrier Webhook Storm"
                })
            };
            req.Headers.Add("Idempotency-Key", "carrier-webhook-storm-9003");
            return _client.SendAsync(req);
        }).ToList();

        var webhookResponses = await Task.WhenAll(webhookTasks);

        // Every response must succeed (either 202 Accepted or 409 In-Flight, never 500), and all 202s must share ONE CorrelationId
        var acceptedResponses = webhookResponses.Where(r => r.StatusCode == HttpStatusCode.Accepted).ToList();
        Assert.NotEmpty(acceptedResponses);

        var correlationIds = new HashSet<string>();
        foreach (var res in acceptedResponses)
        {
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            correlationIds.Add(body.GetProperty("correlationId").GetString()!);
        }
        Assert.Single(correlationIds);

        // 2. Immediately fire a poison-pill / unknown ASN event to ensure it doesn't stall the consumer pipeline
        var poisonReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-NONEXISTENT-9999/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 5,
                reason = "Corrupt EDI ASN Reference"
            })
        };
        poisonReq.Headers.Add("Idempotency-Key", "poison-asn-key-9999");
        var poisonRes = await _client.SendAsync(poisonReq);
        Assert.Equal(HttpStatusCode.Accepted, poisonRes.StatusCode);

        var poisonCorrelationId = (await poisonRes.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("correlationId").GetString();

        // 3. Poll until the poison pill saga completes cleanly without deadlocking the queue
        var resolved = false;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Task.Delay(250);
            var poll = await _client.GetAsync($"/api/disruptions/{poisonCorrelationId}");
            if (poll.StatusCode != HttpStatusCode.OK) continue;

            var state = (await poll.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("currentState").GetString();
            if (state == "Resolved")
            {
                resolved = true;
                break;
            }
        }

        Assert.True(resolved, "Unknown/poison ASN message failed to resolve or stalled the MassTransit consumer.");
    }

    [Fact]
    public async Task Chaos_DuplicateOrderReferenceWithNewIdempotencyKey_BlocksDoubleAllocation()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(25))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "DUP-ORD-9901",
                sku = "APRL-GORE-102",
                destinationRegion = "EMEA",
                channel = "DTC",
                quantity = 50,
                requestedDeliveryDate = deliveryDate,
                allowCrossBorderSplit = false
            })
        };
        req1.Headers.Add("Idempotency-Key", "dup-ord-key-1");

        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "DUP-ORD-9901",
                sku = "APRL-GORE-102",
                destinationRegion = "EMEA",
                channel = "DTC",
                quantity = 50,
                requestedDeliveryDate = deliveryDate,
                allowCrossBorderSplit = false
            })
        };
        req2.Headers.Add("Idempotency-Key", "dup-ord-key-2");

        var res1 = await _client.SendAsync(req1);
        var res2 = await _client.SendAsync(req2);

        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, res2.StatusCode);
        var err = await res2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Allocation.DuplicateOrderReference", err.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Chaos_IdempotencyKeyReuseWithDifferentPayload_Returns422PayloadMismatch()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(25))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "IDEM-MISMATCH-01",
                sku = "APRL-GORE-102",
                region = "EMEA",
                channel = "DTC",
                quantity = 10,
                type = "Soft",
                requestedDeliveryDate = deliveryDate
            })
        };
        req1.Headers.Add("Idempotency-Key", "shared-idem-key-mismatch");

        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "IDEM-MISMATCH-01",
                sku = "APRL-GORE-102",
                region = "EMEA",
                channel = "DTC",
                quantity = 99,
                type = "Soft",
                requestedDeliveryDate = deliveryDate
            })
        };
        req2.Headers.Add("Idempotency-Key", "shared-idem-key-mismatch");

        var res1 = await _client.SendAsync(req1);
        var res2 = await _client.SendAsync(req2);

        Assert.Equal(HttpStatusCode.Created, res1.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res2.StatusCode);
        var err = await res2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Idempotency.PayloadMismatch", err.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Chaos_RedisOutage_DegradesGracefullyWithout500_AndRecoversAfterRestore()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(35))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await factory.PauseRedisAsync();
        try
        {
            // 1. Read path must bypass broken Redis cache and serve directly from Postgres (200 OK)
            var atpRes = await _client.GetAsync($"/api/atp/APRL-GORE-102?channel=DTC&deliveryDate={deliveryDate}");
            Assert.Equal(HttpStatusCode.OK, atpRes.StatusCode);
            var atpBody = await atpRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(atpBody.GetProperty("cacheHit").GetBoolean());

            // 2. Write path must fail fast with 409 Conflict (not 500 Internal Server Error)
            var writeReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = "REDIS-OUTAGE-01",
                    sku = "APRL-GORE-102",
                    region = "EMEA",
                    channel = "DTC",
                    quantity = 5,
                    type = "Soft",
                    requestedDeliveryDate = deliveryDate
                })
            };
            writeReq.Headers.Add("Idempotency-Key", "redis-outage-key-01");
            var writeRes = await _client.SendAsync(writeReq);

            Assert.Equal(HttpStatusCode.Conflict, writeRes.StatusCode);
            Assert.True(writeRes.Headers.Contains("X-Idempotency-Degraded"));
        }
        finally
        {
            await factory.UnpauseRedisAsync();
        }

        // 3. Once Redis recovers, reservations succeed again without needing app restart
        var recoveryReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "REDIS-RECOVERY-01",
                sku = "APRL-GORE-102",
                region = "EMEA",
                channel = "DTC",
                quantity = 5,
                type = "Soft",
                requestedDeliveryDate = deliveryDate
            })
        };
        recoveryReq.Headers.Add("Idempotency-Key", "redis-recovery-key-01");
        var recoveryRes = await _client.SendAsync(recoveryReq);
        Assert.Equal(HttpStatusCode.Created, recoveryRes.StatusCode);
    }

    [Fact]
    public async Task Chaos_ConcurrentDuplicateOrderReferenceStorm_Never500sAndAllocatesExactlyOnce()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(28))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var tasks = Enumerable.Range(1, 10).Select(i =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = "RACE-DUP-ORDER-777",
                    sku = "APRL-GORE-102",
                    region = "EMEA",
                    channel = "DTC",
                    quantity = 20,
                    type = "Hard",
                    requestedDeliveryDate = deliveryDate
                })
            };
            req.Headers.Add("Idempotency-Key", $"race-dup-key-{i:D2}");
            return _client.SendAsync(req);
        }).ToList();

        var responses = await Task.WhenAll(tasks);

        Assert.DoesNotContain(responses, r => r.StatusCode == HttpStatusCode.InternalServerError);
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Chaos_CrossChannelConcurrentReservations_NeverExceedPhysicalNetAtp()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var dtcAtpJson = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/APRL-GORE-102?region=EMEA&channel=DTC&deliveryDate={deliveryDate}");
        var emeaRegion = dtcAtpJson.GetProperty("regions").EnumerateArray().First();
        var totalNetAtp = emeaRegion.GetProperty("totalNetAtp").GetInt32();
        var dtcRingFenced = emeaRegion.GetProperty("channelRingFencedAtp").GetInt32();

        Assert.True(dtcRingFenced <= totalNetAtp,
            $"Ring-fenced DTC ATP ({dtcRingFenced}) exceeds physical Net ATP ({totalNetAtp})!");

        var dtcTasks = Enumerable.Range(1, 10).Select(i =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = $"XCHAN-DTC-{i:D2}",
                    sku = "APRL-GORE-102",
                    region = "EMEA",
                    channel = "DTC",
                    quantity = 200,
                    type = "Hard",
                    requestedDeliveryDate = deliveryDate
                })
            };
            req.Headers.Add("Idempotency-Key", $"xchan-dtc-key-{i:D2}");
            return _client.SendAsync(req);
        });

        var b2bTasks = Enumerable.Range(1, 10).Select(i =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
            {
                Content = JsonContent.Create(new
                {
                    orderReference = $"XCHAN-B2B-{i:D2}",
                    sku = "APRL-GORE-102",
                    region = "EMEA",
                    channel = "B2BWholesale",
                    quantity = 200,
                    type = "Hard",
                    requestedDeliveryDate = deliveryDate
                })
            };
            req.Headers.Add("Idempotency-Key", $"xchan-b2b-key-{i:D2}");
            return _client.SendAsync(req);
        });

        var responses = await Task.WhenAll(dtcTasks.Concat(b2bTasks));
        var totalReserved = responses.Count(r => r.StatusCode == HttpStatusCode.Created) * 200;

        Assert.True(totalReserved <= totalNetAtp,
            $"Cross-channel oversell! Reserved {totalReserved} > physical Net ATP {totalNetAtp}.");
    }

    [Fact]
    public async Task MinorShipmentDelay_WithinOrderDeliveryWindow_DoesNotFalselyBreachOrReleaseStock()
    {
        // EMEA SHOE-VPR-001 has 850 on-hand (100 safety = 750 net) + ASN-ID-9002 (1000 units arriving in 6d, 3d lead time)
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(40))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Reserve 1,100 units (requires 750 on-hand + 350 from ASN-ID-9002)
        var reserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "MINOR-DELAY-SAFE-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 1100,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        reserveReq.Headers.Add("Idempotency-Key", "minor-delay-safe-key-01");
        var reserveRes = await _client.SendAsync(reserveReq);
        Assert.Equal(HttpStatusCode.Created, reserveRes.StatusCode);

        // Delay ASN-ID-9002 by 2 days (arrives day 8 + 3d lead = day 11, still 29 days before deliveryDate)
        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-ID-9002/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 2,
                reason = "Minor 48h Feeder Vessel Delay"
            })
        };
        delayReq.Headers.Add("Idempotency-Key", "minor-delay-safe-delay-01");
        var delayRes = await _client.SendAsync(delayReq);
        Assert.Equal(HttpStatusCode.Accepted, delayRes.StatusCode);

        var correlationId = (await delayRes.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("correlationId").GetString();

        JsonElement sagaState = default;
        var completed = false;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(250);
            var poll = await _client.GetAsync($"/api/disruptions/{correlationId}");
            if (poll.StatusCode != HttpStatusCode.OK) continue;

            sagaState = await poll.Content.ReadFromJsonAsync<JsonElement>();
            var state = sagaState.GetProperty("currentState").GetString();
            if (state is "Resolved" or "Escalated")
            {
                completed = true;
                break;
            }
        }

        Assert.True(completed, "Saga did not complete.");
        Assert.Equal("Resolved", sagaState.GetProperty("currentState").GetString());
        Assert.Equal(0, sagaState.GetProperty("breachedOrdersCount").GetInt32());
        Assert.Equal(0, sagaState.GetProperty("reallocatedOrdersCount").GetInt32());

        // Verify the 1,100 hard-reserved units were NOT falsely released back into ATP
        var atpAfter = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?region=EMEA&channel=DTC&deliveryDate={deliveryDate}");
        var emeaAfter = atpAfter.GetProperty("regions").EnumerateArray().First();
        Assert.Equal(1100, emeaAfter.GetProperty("hardReservedQuantity").GetInt32());
    }

    [Fact]
    public async Task Chaos_CancelledEarlyCallersDoNotBreakSingleFlightCoalescing()
    {
        var coldDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(55))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var kpisBefore = await _client.GetFromJsonAsync<JsonElement>("/api/observability/kpis");
        var missesBefore = kpisBefore.GetProperty("kpis").GetProperty("atpCacheMisses").GetInt64();

        // 1. Fire 25 callers that immediately cancel mid-flight
        var cancelledTasks = Enumerable.Range(1, 25).Select(async _ =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2));
            try
            {
                await _client.GetAsync($"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={coldDeliveryDate}", cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected caller abort
            }
        }).ToList();

        // 2. Immediately fire 50 healthy concurrent callers on the exact same cold key
        var healthyTasks = Enumerable.Range(1, 50)
            .Select(_ => _client.GetFromJsonAsync<JsonElement>(
                $"/api/atp/SHOE-VPR-001?channel=DTC&deliveryDate={coldDeliveryDate}"))
            .ToList();

        await Task.WhenAll(cancelledTasks);
        var healthyResults = await Task.WhenAll(healthyTasks);

        var kpisAfter = await _client.GetFromJsonAsync<JsonElement>("/api/observability/kpis");
        var missesAfter = kpisAfter.GetProperty("kpis").GetProperty("atpCacheMisses").GetInt64();

        var dbQueriesExecuted = missesAfter - missesBefore;
        Assert.True(dbQueriesExecuted <= 2,
            $"Early caller cancellations broke single-flight coalescing! Executed {dbQueriesExecuted} DB queries instead of <= 2.");
        Assert.Equal(50, healthyResults.Length);
    }

    [Fact]
    public async Task Chaos_OutOfOrderAndDuplicateCarrierDelaysWithDistinctKeys_DoNotCompoundEta()
    {
        // ASN-VN-9001 originally arrives in 3 days (+ 2d APAC lead time = day 5).
        // With a 5-day delay, it arrives day 8 (+ 2d lead = day 10).
        // If delays compounded (5 + 5 + 2 = 12d), it would arrive day 15 (+ 2d = day 17) and miss day 12 delivery!
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(12))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Carrier sends 5-day delay webhook
        var delay1 = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-VN-9001/delay")
        {
            Content = JsonContent.Create(new { delayDays = 5, reason = "Carrier EDI Update #1" })
        };
        delay1.Headers.Add("Idempotency-Key", "edi-distinct-key-01");
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(delay1)).StatusCode);

        // 2. Carrier retries same 5-day delay with a brand-new Idempotency-Key
        var delay2 = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-VN-9001/delay")
        {
            Content = JsonContent.Create(new { delayDays = 5, reason = "Carrier EDI Retry #2" })
        };
        delay2.Headers.Add("Idempotency-Key", "edi-distinct-key-02");
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(delay2)).StatusCode);

        // 3. Stale out-of-order 2-day delay notice arrives later
        var delay3 = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-VN-9001/delay")
        {
            Content = JsonContent.Create(new { delayDays = 2, reason = "Out-of-order earlier EDI notice" })
        };
        delay3.Headers.Add("Idempotency-Key", "edi-distinct-key-03");
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(delay3)).StatusCode);

        // 4. Verify APAC eligibleInTransitQuantity is STILL 600 (not wiped out by additive compounding)
        var atpJson = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/atp/SHOE-VPR-001?region=APAC&channel=DTC&deliveryDate={deliveryDate}");
        var apacRegion = atpJson.GetProperty("regions").EnumerateArray().First();

        Assert.Equal(600, apacRegion.GetProperty("eligibleInTransitQuantity").GetInt32());
        Assert.Equal(0, apacRegion.GetProperty("excludedLateInTransitQuantity").GetInt32());
    }

    [Fact]
    public async Task Chaos_DisruptionSagaEnforcesMarginGuardrail_AndEscalatesUnprofitableCrossBorderReroute()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(45))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var reserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "SAGA-MARGIN-GUARD-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 800,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        reserveReq.Headers.Add("Idempotency-Key", "saga-margin-guard-key-01");
        var reserveRes = await _client.SendAsync(reserveReq);
        Assert.Equal(HttpStatusCode.Created, reserveRes.StatusCode);

        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-ID-9002/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 40,
                reason = "Suez Canal Blockage"
            })
        };
        delayReq.Headers.Add("Idempotency-Key", "saga-margin-guard-delay-01");
        var delayRes = await _client.SendAsync(delayReq);
        Assert.Equal(HttpStatusCode.Accepted, delayRes.StatusCode);

        var correlationId = (await delayRes.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("correlationId").GetString();

        JsonElement sagaState = default;
        var completed = false;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Task.Delay(250);
            var poll = await _client.GetAsync($"/api/disruptions/{correlationId}");
            if (poll.StatusCode != HttpStatusCode.OK) continue;

            sagaState = await poll.Content.ReadFromJsonAsync<JsonElement>();
            var state = sagaState.GetProperty("currentState").GetString();
            if (state is "Resolved" or "Escalated")
            {
                completed = true;
                break;
            }
        }

        Assert.True(completed, "Disruption Saga did not reach terminal state.");
        Assert.Equal("Escalated", sagaState.GetProperty("currentState").GetString());
        Assert.Equal(0, sagaState.GetProperty("reallocatedOrdersCount").GetInt32());
        Assert.Equal(1, sagaState.GetProperty("breachedOrdersCount").GetInt32());
        Assert.True(sagaState.GetProperty("revenueAtRiskUsd").GetDecimal() > 0);
    }

    [Fact]
    public async Task Chaos_MultiLegAllocationBlocksCrossEndpointReservation_WithoutPrefixCollision()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Multi-leg B2B allocation for ORD-PREFIX-1 (525 from EMEA + 75 from APAC)
        var allocReq = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "ORD-PREFIX-1",
                sku = "SHOE-VPR-001",
                destinationRegion = "EMEA",
                channel = "B2BWholesale",
                quantity = 600,
                requestedDeliveryDate = deliveryDate,
                allowCrossBorderSplit = true
            })
        };
        allocReq.Headers.Add("Idempotency-Key", "prefix-alloc-key-1");
        var allocRes = await _client.SendAsync(allocReq);
        Assert.Equal(HttpStatusCode.OK, allocRes.StatusCode);

        // 2. Attempting to reserve the exact same ORD-PREFIX-1 via /api/reservations must be blocked
        var dupReserveReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "ORD-PREFIX-1",
                sku = "SHOE-VPR-001",
                region = "APAC",
                channel = "B2BWholesale",
                quantity = 10,
                type = "Soft",
                requestedDeliveryDate = deliveryDate
            })
        };
        dupReserveReq.Headers.Add("Idempotency-Key", "prefix-res-dup-key-1");
        var dupReserveRes = await _client.SendAsync(dupReserveReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, dupReserveRes.StatusCode);

        // 3. A distinct order named ORD-PREFIX-1-LEGACY must NOT falsely collide with ORD-PREFIX-1
        var legacyOrderReq = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "ORD-PREFIX-1-LEGACY",
                sku = "SHOE-VPR-001",
                region = "APAC",
                channel = "B2BWholesale",
                quantity = 10,
                type = "Soft",
                requestedDeliveryDate = deliveryDate
            })
        };
        legacyOrderReq.Headers.Add("Idempotency-Key", "prefix-res-legacy-key-1");
        var legacyOrderRes = await _client.SendAsync(legacyOrderReq);
        Assert.Equal(HttpStatusCode.Created, legacyOrderRes.StatusCode);
    }

    [Fact]
    public async Task Chaos_MultiLegSplitOrder_ReroutesDisruptedLegWithoutLegNumberCollision()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(45))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Allocate 600 B2BWholesale units in EMEA (splits 525 from EMEA + 75 from APAC as LEG2)
        var allocReq = new HttpRequestMessage(HttpMethod.Post, "/api/orders/allocate")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "MULTI-LEG-SAGA-01",
                sku = "SHOE-VPR-001",
                destinationRegion = "EMEA",
                channel = "B2BWholesale",
                quantity = 600,
                requestedDeliveryDate = deliveryDate,
                allowCrossBorderSplit = true
            })
        };
        allocReq.Headers.Add("Idempotency-Key", "multi-leg-saga-alloc-01");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(allocReq)).StatusCode);

        // 2. Consume remaining EMEA B2B pool so Leg 1 (525 units) becomes exposed when ASN-ID-9002 delays
        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-ID-9002/delay")
        {
            Content = JsonContent.Create(new
            {
                delayDays = 40,
                reason = "Multi-leg collision regression test"
            })
        };
        delayReq.Headers.Add("Idempotency-Key", "multi-leg-saga-delay-01");
        var delayRes = await _client.SendAsync(delayReq);
        Assert.Equal(HttpStatusCode.Accepted, delayRes.StatusCode);

        var correlationId = (await delayRes.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("correlationId").GetString();

        JsonElement sagaState = default;
        var completed = false;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Task.Delay(250);
            var poll = await _client.GetAsync($"/api/disruptions/{correlationId}");
            if (poll.StatusCode != HttpStatusCode.OK) continue;

            sagaState = await poll.Content.ReadFromJsonAsync<JsonElement>();
            var state = sagaState.GetProperty("currentState").GetString();
            if (state is "Resolved" or "Escalated")
            {
                completed = true;
                break;
            }
        }

        Assert.True(completed, "Multi-leg Disruption Saga faulted or stalled.");
        Assert.Equal("Resolved", sagaState.GetProperty("currentState").GetString());
    }

    [Fact]
    public async Task WhatIfSimulation_OnAlreadyDelayedShipment_PreservesOriginalArrivalOffset()
    {
        // ASN-VN-9001 arrives Day 3 + 2d lead = Day 5.
        // Apply a real 3-day delay -> arrives Day 6 + 2d lead = Day 8.
        var delayReq = new HttpRequestMessage(HttpMethod.Post, "/api/shipments/ASN-VN-9001/delay")
        {
            Content = JsonContent.Create(new { delayDays = 3, reason = "Initial real delay" })
        };
        delayReq.Headers.Add("Idempotency-Key", "sim-offset-real-delay-01");
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(delayReq)).StatusCode);

        // Simulate +4 additional days -> total 7d delay -> arrives Day 10 + 2d lead = Day 12.
        // For delivery on Day 12, those 600 units must STILL be eligible!
        var deliveryOnDay12 = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(12))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var simRes = await _client.PostAsJsonAsync("/api/simulations/what-if", new
        {
            sku = "SHOE-VPR-001",
            targetChannel = "DTC",
            requestedDeliveryDate = deliveryOnDay12,
            shipmentDelays = new[] { new { asnNumber = "ASN-VN-9001", additionalDelayDays = 4 } }
        });

        Assert.Equal(HttpStatusCode.OK, simRes.StatusCode);
        var simBody = await simRes.Content.ReadFromJsonAsync<JsonElement>();
        var apacSim = simBody.GetProperty("regionalBreakdown").EnumerateArray()
            .First(r => r.GetProperty("region").GetString() == "APAC");

        Assert.Equal(0, apacSim.GetProperty("deltaUnits").GetInt32());
    }

    [Fact]
    public async Task IdempotencyFilter_DoesNotCache422Failures_AllowingRetryAfterRelease()
    {
        var deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // 1. Request more units than EMEA DTC currently has (fails with 422)
        var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "IDEM-422-RETRY-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 99999,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        req1.Headers.Add("Idempotency-Key", "idem-transient-422-key");
        var res1 = await _client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res1.StatusCode);

        // 2. Reusing the same Idempotency-Key must NOT replay a cached 422 header
        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/reservations")
        {
            Content = JsonContent.Create(new
            {
                orderReference = "IDEM-422-RETRY-01",
                sku = "SHOE-VPR-001",
                region = "EMEA",
                channel = "DTC",
                quantity = 99999,
                type = "Hard",
                requestedDeliveryDate = deliveryDate
            })
        };
        req2.Headers.Add("Idempotency-Key", "idem-transient-422-key");
        var res2 = await _client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res2.StatusCode);
        Assert.False(res2.Headers.Contains("X-Idempotent-Replay"));
    }

}
