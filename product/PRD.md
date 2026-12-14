# Product Requirements Document (PRD): Global ATP & Material Availability Control Tower

## 1. Executive Summary & Problem Statement
Global footwear and apparel brands operate high-velocity Direct-to-Consumer (DTC) e-commerce channels alongside high-volume B2B wholesale accounts. Legacy ERP systems calculate Available-to-Promise (ATP) in overnight batch runs, causing three costly failures:
1. **DTC Stockouts & Overselling:** Flash drops sell inventory already implicitly committed to B2B wholesale or delayed on ocean freight.
2. **Margin Erosion:** Uncontrolled order routing fulfills single e-commerce orders via cross-border split shipments, wiping out gross margin through air freight and customs duties.
3. **Reactive Disruption Handling:** When a Tier-1 factory in Vietnam or Indonesia delays a container by 10 days, planners manually reconcile spreadsheets for 48+ hours while customer service absorbs preventable cancellations.

**Product Vision:** A real-time, event-driven Global ATP & Material Availability Control Tower that unifies on-hand warehouse stock, confirmed factory in-transit supply, and channel ring-fencing rules—paired with a non-destructive "What-If" disruption simulator.

---

## 2. Target User Personas

| Persona | Role & Context | Core Pain Points | Primary Jobs-to-be-Done (JTBD) |
| :--- | :--- | :--- | :--- |
| **Maya (Global Supply Planner)** | Manages end-to-end SKU allocation across APAC, EMEA, and NA distribution centers (DCs). | Spends hours exporting CSVs to see true net availability; reacts too late to factory delays. | Configure channel ring-fences; simulate supplier delays to quantify SLA/margin impact before acting. |
| **Carlos (Regional Logistics Manager)** | Oversees fulfillment SLAs and carrier spend for EMEA DCs. | Cross-border split shipments destroy regional fulfillment budgets; lacks real-time inbound ASN visibility. | Enforce margin-preserving routing guardrails; re-peg local orders to incoming air/ocean shipments. |
| **Elena (VP of Global Operations)** | Accountable for global OTIF (On-Time In-Full), inventory turns, and DTC gross margin. | Lacks a real-time executive view connecting supply chain disruptions to financial P&L impact. | Monitor live global ATP, OTIF %, and Margin Saved; approve high-cost mitigation scenarios. |

---

## 3. North Star & Guardrail Metrics
* **North Star Metric:** **Net Margin-Protected Fulfillment Rate** (% of orders fulfilled On-Time In-Full without breaching minimum gross margin thresholds).
* **Primary KPIs:**
  * **OTIF % (On-Time In-Full):** Target `>= 96.5%` across DTC and Wholesale.
  * **Gross Margin Saved ($):** Dollar value preserved by blocking unprofitable cross-border splits and protecting high-margin DTC ring-fences.
  * **Disruption Time-to-Mitigate (TTM):** Reduce from `48 hours` (manual) to `< 5 minutes` (automated saga + simulation).
* **Technical Guardrails:**
  * Global ATP Query P99 Latency: `< 50 ms`
  * Stock Reservation Concurrency Accuracy: `100%` (Zero negative ATP / oversells under flash-sale load).

---

## 4. Core Functional Requirements & User Stories

### Epic 1: Real-Time Global ATP Calculation
* **US-1.1:** *As a Global Supply Planner, I want to query real-time ATP by SKU, Region (APAC, EMEA, NA), and Channel (DTC, B2B) so I know exact sellable inventory.*
  * **Acceptance Criteria:**
    * Formula: `Net ATP = OnHand + ConfirmedInTransit - HardReservations - SoftReservations - SafetyStockBuffer`.
    * Excludes in-transit shipments whose `EstimatedArrivalDate + RegionalLeadTime` exceeds the requested delivery window.
    * Responds in `< 50ms` P99 via distributed cache.

### Epic 2: Channel Ring-Fencing & Margin Routing
* **US-2.1:** *As a Global Supply Planner, I want to lock a percentage or fixed unit count of high-demand SKUs exclusively for DTC channels so B2B wholesale bulk orders cannot deplete launch inventory.*
  * **Acceptance Criteria:**
    * B2B reservation requests fail with a structured domain error (`InsufficientChannelRingFence`) if unallocated pool is exhausted, even when DTC ring-fenced stock exists.
* **US-2.2:** *As a Regional Logistics Manager, I want the routing engine to reject or flag cross-border split shipments when shipping cost exceeds item gross margin.*
  * **Acceptance Criteria:**
    * Calculates `NetOrderMargin = ItemMargin - EstimatedShippingCost`.
    * Automatically blocks cross-region fulfillment if `NetOrderMargin < MinimumThreshold` (default 15%), logging the dollar amount to the **Margin Saved** telemetry counter.

### Epic 3: Supply Disruption Saga & "What-If" Simulator
* **US-3.1:** *As a Supply Planner, I want to run a non-destructive "What-If" delay simulation on an inbound factory shipment to preview impacted orders, SLA breaches, and margin loss before committing.*
  * **Acceptance Criteria:**
    * `POST /api/simulations/supplier-delay` executes against an isolated read snapshot with **zero side effects** on live database inventory or active reservations.
    * Returns count of breached orders, affected revenue, and recommended alternative DC reallocations.
* **US-3.2:** *As a Regional Logistics Manager, when an actual factory delay event arrives, I want the system to automatically re-peg affected orders to alternate supply or escalate SLA breaches.*
  * **Acceptance Criteria:**
    * Consumes `InboundShipmentDelayedEvent` via RabbitMQ idempotently.
    * Re-allocates orders where local buffer exists; publishes `ExecutiveEscalationRaised` for unrecoverable SLA breaches.

---

## 5. Explicit Out-of-Scope (MVP Trade-Offs)
To ship commercial value within 10 sprints without over-engineering:
1. **Warehouse Management System (WMS) Pick/Pack Execution:** We stop at ATP reservation and DC assignment; physical wave picking and carrier label printing remain in the legacy WMS.
2. **ML Demand Forecasting:** We consume deterministic demand/orders and confirmed ASNs (Advance Shipping Notices) rather than training probabilistic demand models.
3. **Multi-Currency FX Hedging Engine:** Financial metrics normalize to USD using static daily reference rates.
