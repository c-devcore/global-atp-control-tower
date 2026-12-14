# ADR-001: Modular Monolith with Vertical Slice Architecture & Event-Driven Sagas

## Status
Accepted

## Context
We are building a Global ATP Control Tower requiring sub-50ms reads, strict inventory consistency under flash-sale concurrency, and asynchronous orchestration for supply chain disruptions.

## Decision
1. **.NET 9 Minimal APIs + Vertical Slice Architecture (VSA):** Organize code by business capability (`Features/Atp`, `Features/Reservations`, `Features/Simulations`) rather than horizontal technical layers. This minimizes cross-feature coupling and accelerates feature delivery.
2. **PostgreSQL 17 as System of Record:** Leverage ACID transactions, row-level locking, and native `xmin` optimistic concurrency tokens to guarantee zero negative inventory.
3. **Redis 7 for Distributed Locking & Read-Through Cache:** Sub-millisecond ATP read projections and RedLock coordination during flash-sale SKU contention.
4. **MassTransit + RabbitMQ 4 with Transactional Outbox:** Ensure reliable, exactly-once state transitions when reacting to asynchronous supply chain delay events without dual-write inconsistencies.

## Consequences
* **Positive:** High throughput, deterministic consistency, zero distributed microservice network overhead for synchronous ATP calculations, and clean separation of domain workflows.
* **Negative:** Requires discipline to prevent cross-slice database table coupling (enforced via architecture tests and code review).
