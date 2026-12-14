# LedgerDesk

**Status:** Phase 7.5.3 Final Correction Baseline Complete — **`READY FOR PHASE 8 WITH CONDITIONS`** (Awaiting Product Owner sign-off before Phase 8 implementation starts)  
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
| Architecture | Clean layered 7-project solution + 3 xUnit test projects (`IUnitOfWork`, repositories, and report query contracts owned by `LedgerDesk.Application`; zero `Reporting -> DataAccess` reference) |
| Local Persistence | `SQLite 3` (`WAL`, `PRAGMA foreign_keys = ON`, `PRAGMA synchronous = FULL`) via `Microsoft.Data.Sqlite` + `Dapper` |
| Reporting & Exports | `QuestPDF` (PDF/print), `ClosedXML` (Excel), `System.Text.Json` (GST JSON) |
| Logging | `Serilog` (local rolling logs; zero secrets/credentials) |
| Testing | `xUnit`, `NSubstitute` (or `Moq`), automated architecture boundary tests |

---

## 3. Current Project Status & Implementation Readiness

- **Current Phase:** **Phase 7.5.3 — Final Specification Corrections & Implementation Readiness** (zero `.sln`, `.csproj`, C# code, or persistent SQLite database files created yet).
- **Approved v1.0 Product Owner Decisions ([ADR-001](docs/decisions/ADR-001-v1-scope-and-po-decisions.md)):**
  - **`PO-1`:** Cheque lifecycle workflow deferred to v2 (zero cheque tables/columns/workflows in v1).
  - **`PO-2`:** Cash & Bank Book included in v1; formal Cash Flow Statement deferred to v2.
  - **`PO-3`:** Effective-dated TDS/TCS included in v1, subject to mandatory CA / tax practitioner review.
  - **`PO-4`:** CSV / third-party client data migration excluded from v1; manual Opening Balances and Opening Stock supported.
- **Readiness Summary ([v1-scope-and-delivery.md](docs/decisions/v1-scope-and-delivery.md), [Phase 7.5.3 Report](docs/audit-history/phase7.5.3-final-correction-and-readiness-report.md)):**
  - `G1` (Architecture), `G2` (Numeric Model), `G3` (SQLite Database), `G4` (Accounting & GL), `G5` (Inventory & FIFO), `G8` (v1 Scope): **`PASS`** (specification, file-backed WAL SQLite `5/5` probes, and isolated `%TEMP%` `.NET 10` WPF build probe verified).
  - `G6` (Tax & Statutory), `G7` (Testing), `G9` (Delivery): **`CONDITIONAL`** (M1–M6a engineering permitted; production statutory rate seeding & M6b client release strictly gated on external CA/GST practitioner sign-off, official GSTN Offline Tool validation, C# xUnit suite execution, and M3 backup/restore OS drills).
- **Final Decision:** **`B. READY FOR PHASE 8 WITH CONDITIONS`** — awaiting Product Owner authorization before scaffolding Milestone 1 (`LedgerDesk.sln`).

---

## 4. Authoritative Documentation Index

### Architecture & Decisions
- [Architecture Specification](docs/architecture/architecture-specification.md) — Layered 7+3 layout, verified acyclic dependency DAG (`ARCH-01` clean `Reporting` boundary), Composition Root rules, mandatory `ARCH-TEST-01..06`.
- [ADR-001: v1 Scope & PO Decisions](docs/decisions/ADR-001-v1-scope-and-po-decisions.md) — Binding `PO-1` through `PO-4` scope decisions.
- [ADR-002: Architecture & Toolchain Policy](docs/decisions/ADR-002-architecture-and-toolchain.md) — `Application`-owned interfaces (`IUnitOfWork`, repositories, report query contracts) and verified `.NET 10` WPF build policy under host SDK `11.0.100`.
- [v1 Scope, Milestones, Safeguards & Readiness Gates](docs/decisions/v1-scope-and-delivery.md) — M1–M6a/M6b roadmap, 10 client delivery safeguards, final reassessed `G1`–`G9` register.
- [Clean-Room IP & Repository Hygiene Policy](docs/decisions/clean-room-policy.md) — Strict prohibition of third-party code, schemas, binaries, and scratch artifacts.

### Accounting, Numeric & Tax Specifications
- [Numeric, Scaling, Rounding & Settlement Specification](docs/accounting/numeric-and-rounding-spec.md) — `10,000`-scaled `Int64` types, `SUM()` vs `TOTAL()` policy, 8 rounding contexts, Statutory Gross vs. Net AR/AP settlement.
- [Accounting, Double-Entry Ledger & FIFO Specification](docs/accounting/accounting-and-fifo-spec.md) — 11-step `BEGIN IMMEDIATE` posting protocol, closed posting matrices (Sales TDS/TCS, Purchase RCM, Payment-Out Write-Off), deterministic FIFO & return restoration.
- [Clean-Room Tax & Statutory Compliance Specification](docs/accounting/tax-and-statutory-spec.md) — GST, MRP deemed tax, RCM/ITC, event-date-driven TDS/TCS (`Income-tax Act, 2025` & `Income-tax Rules, 2026`, `G.S.R. 198(E)`, `Rule 218`/`219`), GSTR-1/3B reporting, official source matrix, and mandatory CA/GSTN release gate.

### Database & Recovery Specifications
- [Registry Database Schema (`registry-schema.sql`)](docs/database/registry-schema.sql) — 3-table, 6-trigger, 2-index registry DDL with canonical UUID v4 checks, `destination_archive_path`, `ArchiveStaged`, and 11-state backup/restore journal *(verified on file-backed WAL SQLite `3.45.3`)*.
- [Company Database Schema (`company-schema.sql`)](docs/database/company-schema.sql) — 30-table, 54-trigger, 25-index v1 company DDL (`PO-1` clean, Net AR/AP column, calendar-date `CHECK`s, full `36/36` `withholding_events` & `29/29` `withholding_tax_rules` immutability, multi-invoice payment withholding allocations) *(verified on file-backed WAL SQLite `3.45.3`)*.
- [Crash-Recoverable Backup & Restore Specification](docs/database/backup-and-restore-spec.md) — Crash-recoverable backup (`BKP-13` `ArchiveStaged` startup recovery + `.quarantine/`) & restore state machine, WAL/SHM bundle hygiene, and `BKP-FI-01`–`15`.

### Testing & Governance History
- [Authoritative Test Fixtures & Catalog](docs/testing/authoritative-test-fixtures.md) — Core fixtures (`TST-PUR-01`–`TST-STK-01`), `DB-01..03`, `TAX-03..05`, `BKP-FI-01..15`, `ARCH-TEST-01..06`, and execution-status matrix (`PAY-004` deferred to v2).
- [Phase 7.5.3 Final Correction & Readiness Report](docs/audit-history/phase7.5.3-final-correction-and-readiness-report.md) — Final pre-Phase 8 audit, file-backed WAL SQLite & isolated `.NET 10` WPF probe evidence, and `G1`–`G9` readiness decision.
- [Historical Audit Archive (`docs/audit-history/`)](docs/audit-history/phase7.5-audit/00-executive-audit-report.md) — Sanitized Phase 7.5 audit reports, [Phase 7.5.2 Report](docs/audit-history/phase7.5.2-correction-and-verification-report.md), and cleaned [Phase 8 Preflight Audit](docs/audit-history/phase8-preflight-audit.md) *(historical provenance only — superseded by Phase 7.5.3 baseline)*.

---

## 5. Clean-Room Policy Summary

This repository contains **only** independently authored LedgerDesk specifications, schemas, and sanitized governance records. Third-party binaries, extracted bundles, proprietary schemas, reverse-engineering evidence dumps, credentials, and temporary SQLite database files are strictly prohibited ([clean-room-policy.md](docs/decisions/clean-room-policy.md)).

