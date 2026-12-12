# LedgerDesk

**Status:** Phase 7.5.1 Documentation Baseline Complete — Pending Documentation Review (Phase 8 implementation not yet started)  
**Target Platform:** Windows Desktop — `.NET 10` (`net10.0-windows`), `WPF + MVVM`, `SQLite`  
**Operating Model:** Offline-first, local multi-company accounting and GST billing application  
**License / Origin:** Independently designed and implemented clean-room codebase

---

## 1. Purpose

LedgerDesk is an offline-first Windows desktop accounting, billing, and FIFO inventory application built for small and medium businesses requiring strict double-entry general ledger integrity, effective-dated Indian GST and TDS/TCS rules, and crash-recoverable local SQLite data storage.

---

## 2. Target Technology Stack

| Layer / Concern | Approved Choice |
|---|---|
| Runtime & TFM | `.NET 10` (`net10.0-windows` for desktop/UI; `net10.0` for non-UI libraries) |
| Desktop UI | `WPF` + `MVVM` (`CommunityToolkit.Mvvm`) |
| Architecture | Clean layered 7-project solution + 3 xUnit test projects (`IUnitOfWork` & repositories owned by `LedgerDesk.Application`) |
| Local Persistence | `SQLite 3` (`WAL`, `PRAGMA foreign_keys = ON`, `PRAGMA synchronous = FULL`) via `Microsoft.Data.Sqlite` + `Dapper` |
| Reporting & Exports | `QuestPDF` (PDF/print), `ClosedXML` (Excel), `System.Text.Json` (GST JSON) |
| Logging | `Serilog` (local rolling logs; zero secrets/credentials) |
| Testing | `xUnit`, `NSubstitute` (or `Moq`), automated architecture boundary tests |

---

## 3. Current Project Status & Implementation Readiness

- **Current Phase:** **Phase 7.5.1 — Controlled Documentation Baseline** (zero `.sln`, `.csproj`, C# code, or SQLite database files created yet).
- **Approved v1.0 Product Owner Decisions ([ADR-001](docs/decisions/ADR-001-v1-scope-and-po-decisions.md)):**
  - **`PO-1`:** Cheque lifecycle workflow deferred to v2 (zero cheque tables/columns/workflows in v1).
  - **`PO-2`:** Cash & Bank Book included in v1; formal Cash Flow Statement deferred to v2.
  - **`PO-3`:** Effective-dated TDS/TCS included in v1, subject to mandatory CA / tax practitioner review.
  - **`PO-4`:** CSV / third-party client data migration excluded from v1; manual Opening Balances and Opening Stock supported.
- **Readiness Summary ([v1-scope-and-delivery.md](docs/decisions/v1-scope-and-delivery.md)):**
  - `G8` (v1 Scope): **`READY`**
  - `G1`, `G2`, `G4`, `G5`, `G6`, `G7`, `G9`: **`READY WITH CONDITIONS`** (pending M1–M6 build/xUnit/CA/GSTN verification gates)
  - `G3` (SQLite Database): **`NOT READY`** until the Phase 7.5.1 hardened DDL (`registry-schema.sql`, `company-schema.sql`) and crash-recoverable restore fault-injection suite (`BKP-FI-01`–`07`) are executed and verified against SQLite in Milestone 3.
- **Next Authorized Gate:** Documentation review and sign-off prior to authorizing Phase 8 Milestone 1 (`LedgerDesk.sln` scaffold and `.NET 10` build verification under host SDK `11.0.100`).

---

## 4. Authoritative Documentation Index

### Architecture & Decisions
- [Architecture Specification](docs/architecture/architecture-specification.md) — Layered 7+3 layout, verified acyclic dependency DAG, Composition Root rules, mandatory `ARCH-TEST-01..05`.
- [ADR-001: v1 Scope & PO Decisions](docs/decisions/ADR-001-v1-scope-and-po-decisions.md) — Binding `PO-1` through `PO-4` scope decisions.
- [ADR-002: Architecture & Toolchain Policy](docs/decisions/ADR-002-architecture-and-toolchain.md) — `Application`-owned interfaces and `.NET 10` / SDK `11.0.100` verification policy.
- [v1 Scope, Milestones, Safeguards & Readiness Gates](docs/decisions/v1-scope-and-delivery.md) — M1–M6a/M6b roadmap, 10 client delivery safeguards, reassessed `G1`–`G9` register.
- [Clean-Room IP & Repository Hygiene Policy](docs/decisions/clean-room-policy.md) — Strict prohibition of third-party code, schemas, binaries, and scratch artifacts.

### Accounting, Numeric & Tax Specifications
- [Numeric, Scaling, Rounding & Settlement Specification](docs/accounting/numeric-and-rounding-spec.md) — `10,000`-scaled `Int64` types, `SUM()` vs `TOTAL()` policy, 8 rounding contexts, Statutory Gross vs. Net AR/AP settlement.
- [Accounting, Double-Entry Ledger & FIFO Specification](docs/accounting/accounting-and-fifo-spec.md) — 11-step `BEGIN IMMEDIATE` posting protocol, closed posting matrices (Sales TDS/TCS, Purchase RCM, Payment-Out Write-Off), deterministic FIFO & return restoration.
- [Clean-Room Tax & Statutory Compliance Specification](docs/accounting/tax-and-statutory-spec.md) — GST, MRP deemed tax, RCM/ITC, effective-dated TDS/TCS, GSTR-1/3B reporting, official source matrix, and mandatory CA/GSTN release gate.

### Database & Recovery Specifications
- [Registry Database Schema (`registry-schema.sql`)](docs/database/registry-schema.sql) — 3-table registry DDL with hardened path `CHECK` and 8-state restore journal *(designed; pending M3 SQLite execution)*.
- [Company Database Schema (`company-schema.sql`)](docs/database/company-schema.sql) — 29-table v1 company DDL (`PO-1` clean, Net AR/AP column, calendar-date `CHECK`s, full immutability/FY-lock triggers) *(designed; pending M3 SQLite execution)*.
- [Crash-Recoverable Backup & Restore Specification](docs/database/backup-and-restore-spec.md) — 8-state recovery machine, WAL/SHM bundle hygiene, startup recovery, and `BKP-FI-01`–`07`.

### Testing & Governance History
- [Authoritative Test Fixtures & Catalog](docs/testing/authoritative-test-fixtures.md) — Core fixtures (`TST-PUR-01`–`TST-STK-01`), new TDS/TCS/RCM/Write-Off/FIFO fixtures, and automated test matrix (`PAY-004` deferred to v2).
- [Historical Audit Archive (`docs/audit-history/`)](docs/audit-history/phase7.5-audit/00-executive-audit-report.md) — Sanitized Phase 7.5 audit reports, text verification logs, and cleaned [Phase 8 Preflight Audit](docs/audit-history/phase8-preflight-audit.md) *(historical provenance only — does not supersede Phase 7.5.1 baseline)*.

---

## 5. Clean-Room Policy Summary

This repository contains **only** independently authored LedgerDesk specifications, schemas, and sanitized governance records. Third-party binaries, extracted bundles, proprietary schemas, reverse-engineering evidence dumps, credentials, and temporary SQLite database files are strictly prohibited ([clean-room-policy.md](docs/decisions/clean-room-policy.md)).

