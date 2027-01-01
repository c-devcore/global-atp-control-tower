# Global ATP & Material Availability Control Tower

An enterprise, multi-region **Available-to-Promise (ATP) & Order Allocation Control Tower** built with **.NET 9**, **PostgreSQL 17**, **Redis 7**, **MassTransit + RabbitMQ**, and **OpenTelemetry**.

Designed for global retail, footwear/apparel, and electronics enterprises operating across **NA**, **EMEA**, and **APAC** distribution centers—preventing flash-sale oversells, protecting channel allocations, blocking margin-eroding cross-border air freight, and autonomously mitigating upstream factory/port disruptions.

---

## Core Architectural Capabilities

1. **Multi-Region & Time-Phased Net ATP Engine (`GET /api/atp/{sku}`)**
   - Computes real-time Net ATP across global distribution centers (`DC-MEM-01`, `DC-RTM-01`, `DC-SIN-01`):
     $$\text{Net ATP}(t) = \max\big(0,\; \text{OnHand} + \text{EligibleInTransit}(t - \text{LeadTime}) - \text{SoftReserved} - \text{HardReserved} - \text{SafetyStock}\big)$$
   - Enforces **Channel Ring-Fencing** (`DTC`, `B2B_WHOLESALE`) so flash drops never cannibalize contractual wholesale commitments.
   - Sub-10ms reads backed by **Redis Distributed Cache** with automatic write-through invalidation.

2. **Zero-Oversell Reservation Engine (`POST /api/reservations`)**
   - Dual-layer concurrency defense: **RedLock.net distributed mutexes** per `{tenant}:{sku}:{region}` combined with **PostgreSQL `xmin` optimistic concurrency tokens**.
   - Built-in **Idempotency Endpoint Filter** (`Idempotency-Key` header) guaranteeing safe retries under network timeouts.

3. **Smart Margin-Protected Order Routing (`POST /api/orders/allocate`)**
   - Evaluates domestic fulfillment first; when domestic stock is insufficient, models **cross-border split fulfillment** factoring inter-regional air-freight surcharges (`$95/unit` cross-border air freight vs. `$8/unit` domestic ground).
   - Automatically **blocks allocations (`422 Unprocessable Entity`)** when net margin drops below the channel's minimum margin threshold (e.g., `35%` for DTC), persisting an immutable **`MarginAuditLog`** of margin saved.

4. **Event-Driven Supply Disruption Saga (`POST /api/shipments/{asnNumber}/delay`)**
   - Powered by **MassTransit State Machine Sagas**, **RabbitMQ**, and the **EF Core Transactional Outbox**.
   - When an inbound factory/port ASN is delayed, the Saga automatically evaluates exposed active reservations, re-pegs orders to surplus global distribution centers, or raises an **`ExecutiveEscalationRaised`** event if SLA breaches are unavoidable.

5. **Non-Destructive "What-If" Scenario Simulator (`POST /api/simulations/what-if`)**
   - Deep-clones live PostgreSQL aggregates into an isolated in-memory digital twin (`AsNoTracking`) to simulate port delays, channel allocation shifts, and order stress tests with **zero mutations** to live data.

6. **Production Observability (`GET /api/observability/kpis`, `/health/live`, `/health/ready`)**
   - Full **OpenTelemetry** distributed tracing and custom business metrics (`atp.cache.hits`, `atp.margin.saved_usd`, `atp.disruptions.mitigated`).

---

## Quick Start

### 1. Start Infrastructure & Run API
```bash
docker compose up -d --wait
dotnet run --project src/Api --launch-profile http
```
Open Interactive API Docs (Scalar UI): **`http://localhost:5000/scalar/v1`**

### 2. Run Automated Integration Tests (Testcontainers)
```bash
dotnet sln add tests/GlobalAtp.IntegrationTests/GlobalAtp.IntegrationTests.csproj
dotnet test
```
