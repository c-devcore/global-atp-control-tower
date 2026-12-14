# Feature Prioritization Matrix (RICE & MoSCoW)

## 1. RICE Scoring Analysis
*Formula: `(Reach × Impact × Confidence) / Effort = RICE Score`*
* **Reach:** Order volume / SKU impact per quarter (Scale 1–10)
* **Impact:** Direct effect on Gross Margin & OTIF (3 = Massive, 2 = High, 1 = Medium, 0.5 = Low)
* **Confidence:** Certainty in business case & technical delivery (100%, 80%, 50%)
* **Effort:** Engineering sprints (person-sprints)

| Feature | Reach | Impact | Confidence | Effort | RICE Score | MoSCoW | Strategic Rationale |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **Real-Time Global ATP Engine** | 10 | 3 | 100% | 2 | **15.0** | **Must-Have** | Foundational prerequisite for all channel allocation and checkout accuracy. |
| **High-Concurrency Stock Reservation** | 10 | 3 | 100% | 2 | **15.0** | **Must-Have** | Prevents costly oversells and brand damage during hyped DTC product launches. |
| **Channel Ring-Fencing & Margin Guardrails** | 9 | 3 | 90% | 2 | **12.15** | **Must-Have** | Highest direct P&L ROI; stops B2B cannibalization and negative-margin air splits. |
| **"What-If" Disruption Simulator** | 7 | 3 | 85% | 2 | **8.93** | **Should-Have** | Key differentiator for enterprise buyers; transforms planners from reactive to proactive. |
| **Automated Disruption Saga** | 8 | 2 | 85% | 2 | **6.80** | **Should-Have** | Eliminates manual spreadsheet triage during factory/port delays. |
| **Executive Control Tower UI** | 6 | 2 | 90% | 2 | **5.40** | **Should-Have** | Required for VP-level sponsorship and live demo observability. |
| **AI/ML Carrier Rate Predictor** | 5 | 1 | 50% | 5 | **0.50** | **Won't-Have (MVP)** | High engineering effort and low confidence; static lane rate cards suffice for MVP. |
| **Automated PO Creation to Factories** | 4 | 1 | 60% | 6 | **0.40** | **Won't-Have (MVP)** | ERP procurement modules already own PO issuance; duplicating creates governance risk. |
