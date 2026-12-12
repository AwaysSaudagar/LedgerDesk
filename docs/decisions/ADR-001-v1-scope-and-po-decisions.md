# ADR-001 — Approved v1.0 Product Scope & Product Owner Decisions (`PO-1`–`PO-4`)

**Decision ID:** `ADR-001`  
**Status:** **ACCEPTED (Final Product Owner Binding Decisions)**  
**Date:** 2026-12-12  
**Supersedes:** Conditional/ambiguous scope statements in earlier Phase 7 and Phase 7.5 drafts (`v1-scope-and-readiness-gates.md`, `revised-sqlite-schema.sql`, `authoritative-test-fixtures.md`).

---

## 1. Context

The Phase 7.5 audit (`AUD-SCOPE-01`) identified four conditional or ambiguous feature areas across the specification documents and SQLite schema drafts: cheque lifecycle management (`payment_events`), Cash Flow vs. Cash & Bank Book reporting, TDS/TCS inclusion in v1, and legacy CSV/third-party data migration.

## 2. Binding Decisions

| Decision ID | Area | Approved Outcome | Mandatory Implementation Impact |
|---|---|---|---|
| **`PO-1`** | **Cheque Workflow** | **Deferred to v2** | Exclude `payment_events` from the v1 company schema; do **not** migrate or include `optional-cheque-events-schema.sql`; remove `payments.cheque_status`, `'Cheque'` payment mode, and `'ChequeClear'`/`'ChequeBounce'` journal actions from v1 DDL and code; defer `PAY-004` to v2; do **not** implement cheque issue, clearing, or bounce workflows in v1. |
| **`PO-2`** | **Cash Reporting** | **Cash & Bank Book ONLY; formal Cash Flow Statement deferred to v2** | Implement direct Cash & Bank Book ledger reporting in v1; rename Milestone 6 deliverable from `"Cash Flow"` to `"Cash & Bank Book"`; do **not** implement AS-3 / Ind AS 7 Operating/Investing/Financing Cash Flow Statement in v1. |
| **`PO-3`** | **TDS / TCS** | **Included in v1 (subject to CA / tax practitioner review)** | Retain effective-dated `withholding_tax_rates` (Act, section, thresholds, calculation base, source reference, version) and voucher TDS/TCS columns/UI; require explicit Net AR/AP settlement handling ([numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md), [accounting-and-fifo-spec.md](../accounting/accounting-and-fifo-spec.md)); require Chartered Accountant / tax practitioner sign-off before client release. |
| **`PO-4`** | **Client Data Migration** | **CSV / third-party client migration excluded from v1** | Do **not** implement CSV importers or third-party database migration tools in v1; support clean manual **Opening Balances** (parties & accounts) and **Opening Stock** (FIFO opening lots) in v1. |

## 3. Consequences

- All authoritative Phase 7.5.1 documents (`company-schema.sql`, `accounting-and-fifo-spec.md`, `tax-and-statutory-spec.md`, `authoritative-test-fixtures.md`, `v1-scope-and-delivery.md`) are updated to reflect `PO-1` through `PO-4` with zero conflicting references.
- Any request to reintroduce cheques, formal Cash Flow statements, or automated CSV/legacy migration requires a written scope-change addendum and separate v1.1/v2 milestone approval.

