# LedgerDesk — Phase 9 Persistence & SQLite Closeout Verification Report

**Report ID:** `CLOSEOUT-P9`  
**Date:** `2026-12-30`  
**Phase:** Phase 9 — Persistence, SQLite, Crash-Recoverable Backup/Restore & Desktop Startup Integration  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`main`)  
**Status:** **PHASE 9 IMPLEMENTATION COMPLETE — PENDING PRODUCT OWNER REVIEW & MANUAL COMMIT OF P9.5**  
**Statutory Compliance Gate:** **`TAX-GATE-01` REMAINS OPEN** *(Chartered Accountant / statutory practitioner review required before production release; Phase 9 closeout makes no claim of statutory or production-release approval.)*

---

## 1. Executive Summary

Phase 9 (`P9.1` through `P9.5`) delivers LedgerDesk's complete, clean-room, offline-first SQLite persistence architecture and integrates it into the `LedgerDesk.Desktop` Composition Root and startup lifecycle while preserving every `ADR-001`, `ADR-002`, and `ARCH-TEST-01..06` boundary invariant.

All nine prior Phase 9 sub-milestones (`P9.1` through `P9.4` plus the P9.4 safety correction) are committed on `main` through `f2c929afb40625f15094a2f83eb37cc8cd7ed0d0`. Milestone **P9.5** completes Phase 9 by wiring all Persistence and DataAccess services (including all 20 stateless company repositories and `DapperTypeHandlerRegistrar.RegisterAll()`) into `LedgerDesk.Desktop`, enforcing read-only-first registry bootstrap and mandatory startup crash recovery before any UI opens, classifying all eight recovery outcomes truthfully, enforcing deterministic five-step WPF shutdown disposal, and hardening bare and explicit-workspace `--smoke-test` execution.

---

## 2. Phase 9 Milestone Ledger

| Milestone | Scope Summary | Verified Commit(s) | Status |
|---|---|---|---|
| **P9.1** | `WorkspacePathGuard` (`DB-01`, UUID v4, dangling reparse-point & volume identity checks), dedicated-thread `WorkspaceMutexLock`, hardened `SqliteConnectionFactory`, guarded `CompanyRegistryRepository` | `dcf1aa8`, `ef8e913` | Complete & Committed |
| **P9.2** | `ISchemaMigrationRunner`, embedded `0001` Registry & Company DDL (`DEC-P9-02`), `SqliteMigrationRunner` (cancellation-safe post-commit recovery, standalone `DELETE`-mode snapshots), `DEC-P9-05` zero-cash `SettlementAdjustment` payment schema, 5-state mutex release-failure lifecycle | `5dd512c`, `faf7ea1`, `0e5c56e` | Complete & Committed |
| **P9.3a** | Persistence Foundation (`PersistenceExceptions`, `IUnitOfWorkFactory`, `ISqliteTransactionContext`, `SqliteLockedReadOnlySession`, `SqliteExceptionTranslator` 41-code drift guard, deterministic multi-failure cleanup) | `076c96c`, `bd43e00` | Complete & Committed |
| **P9.3b-1** | Zero-reflection `SqlEnumCodec` (`ReadOnlyCollection<string>` encapsulation), Dapper numeric (`Money`, `Quantity`, `PercentageRate`), strict UTC ISO-8601 `DateOnly`/`DateTimeOffset` (`DateTimeStyles.None`), and enum handlers (`DapperTypeHandlerRegistrar`), subset-aware schema drift guard | `bd17bd4`, `93401eb` | Complete & Committed |
| **P9.3b-2** | 8 Company Core & Master Data Repositories (`company_profile`, `financial_years`, `accounts`, `units`, `tax_rates`, `expense_categories`, `withholding_tax_rules`, `audit_logs`) | `77e2c77` | Complete & Committed |
| **P9.3b-3** | 5 Remaining Company Master Data Repositories (`company_settings`, `document_series`, `parties`, `item_categories`, `items` + `item_unit_conversions`) and Company Migration `0002_DocumentSeriesLifecycle.sql` | `9fccd13`, `6dfeb91` | Complete & Committed |
| **P9.3c-1** | Transactional Repositories Wave 1 (`IVoucherRepository`, `IPaymentRepository`, `IBankTransferRepository`, `IStockAdjustmentRepository` — 9 tables) | `b1e6f7e` | Complete & Committed |
| **P9.3c-2** | Transactional Repositories Wave 2 (`IJournalEntryRepository`, `IStockLedgerRepository`, `IWithholdingEventRepository` — 6 tables) | `1d2d292` *(+ 8-file EOF cleanup in `f9a8c4b`)* | Complete & Committed |
| **P9.4** | Crash-recoverable `.abak` backup, restore, and startup recovery (`IWorkspaceBackupService`, `IWorkspaceRestoreService`, `IWorkspaceRecoveryService`, 11-state `workspace_operations_log`, `60/60` `CHECK IN` enum drift coverage) + Post-Implementation Safety Correction (strict single-pass `TryParseDetails`, bit-for-bit `details_json` preservation, 4-stage cross-volume `.part` verification, mandatory `recoveryAttempts` validation across all 8 recoverable states) | `f9a8c4b`, `f2c929a` | Complete & Committed |
| **P9.5** | Desktop Composition Root DI wiring (all Phase 9 services + 20 company repositories + `DapperTypeHandlerRegistrar.RegisterAll()`, legacy `IUnitOfWork` removed), four-case registry bootstrap & mandatory startup recovery (`DesktopStartupCoordinator`), 8-state outcome classification, fail-closed `ManualRecoveryRequired` stop (`exit 2`), dual-mode headless `--smoke-test`, 5-step shutdown disposal, Desktop integration tests, and closeout docs | *Uncommitted working-tree changes awaiting Product Owner commit* | Implemented & Verified |

---

## 3. P9.5 Locked Product Owner Decisions Verified

| Decision | Approved Rule | Verification Evidence |
|---|---|---|
| **`DEC-P95-01`** | `ManualRecoveryRequired` stops startup, fails closed, returns exit code `2`, never opens `MainWindow` | `T_P95_09`, `T_P95_10`, `T_P95_14` (d) |
| **`DEC-P95-02`** | Read-only registry inspection first; recover/migrate only existing initialized registry (`CurrentVersion >= 1`); never auto-create fresh `registry.db` on startup | `T_P95_02A`, `T_P95_03`, `T_P95_04A`, `T_P95_04B`, `T_P95_14` (a/c1/c2) |
| **`DEC-P95-03`** | Register all 20 stateless company repositories in Desktop DI sharing one `SqliteUnitOfWorkFactory` singleton | `T_P95_01` (`20/20` interfaces + `ReferenceEquals`) |
| **`DEC-P95-04`** | Include Phase 9 closeout documentation in the exact 11-file P9.5 allowlist | `numeric-and-rounding-spec.md §4.1` + this report |
| **`DEC-P95-05`** | Remove unsafe legacy direct `IUnitOfWork` DI registration in favor of `IUnitOfWorkFactory` | `T_P95_01` (`Assert.Null(provider.GetService<IUnitOfWork>())`) |
| **`DEC-P95-06`** | Default startup workspace-lock timeout is `5 seconds` (`DesktopStartupCoordinator.DefaultStartupLockTimeout`) | `T_P95_01`, `T_P95_12`, `T_P95_14` (e) |

---

## 4. Verification Summary

- **Solution Build:** `dotnet build LedgerDesk.sln -c Debug /warnaserror` → **`0 Warning(s), 0 Error(s)`** across all 10 projects.
- **Architecture Boundaries (`ARCH-TEST-01..06` + Acyclic DAG):** **`7 passed, 0 failed, 0 skipped`**.
- **Desktop Integration & Smoke-Test Suite (`LedgerDesk.Desktop.Tests`):** **`23 passed, 0 failed, 0 skipped`** (`7` Architecture + `1` Composition/DI + `15` Startup/Bootstrap/Case C-1/Case C-2/Lock/CLI/Out-of-Process `--smoke-test` tests).
- **Calculations Unit Suite (`LedgerDesk.Calculations.Tests`):** **`261 passed, 0 failed, 0 skipped`**.
- **Persistence & DataAccess Integration Suite (`LedgerDesk.Integration.Tests`):** **`255 passed, 0 failed, 2 skipped`** (the 2 pre-existing Windows dangling-symlink privilege-gated tests).
- **Full Solution Total:** **`539 passed, 0 failed, 2 skipped` (`541 total`)**.

---

## 5. Known Non-Blocking Limitations & Continuing External Gates

1. **Windows Symlink Privilege Skips (`2` pre-existing `[SKIP]` tests):** `WorkspacePathGuard_RejectsDanglingFileSymbolicLinkAtDatabasePath` and `WorkspacePathGuard_RejectsDanglingDirectorySymbolicLinkInAncestor` in `WorkspacePathGuardAndConnectionTests` skip on non-elevated Windows environments without Developer Mode symlink creation privileges.
2. **Non-Production Test Helper Timing Note:** `SqliteMigrationRunnerTests.AbandonOsMutex` had a previously diagnosed intermittent GC/kernel-handle timing race under heavy parallel load (10/10 isolated passes); P9.4 and P9.5 tests use a deterministic rooted-keeper `Mutex` helper (`GC.KeepAlive`).
3. **Minor Non-Blocking Persistence Edge Case:** `WorkspaceRecoveryService.HasAnySqliteBundleFile` uses `File.Exists` inside `<WorkspaceRoot>\.pre-restore\<op_uuid>\` rather than `WorkspacePathGuard.SafeFileExists` (low risk for local crash leftovers; tracked as an optional future maintenance item).
4. **Cosmetic Milestone 1 String in `LedgerDesk.Reporting`:** `ReportExportCoordinator.BuildHealthSummaryAsync` still emits `"Not initialized yet (Milestone 3 persistence migrations pending)"` for uninitialized registries; deferred to Phase 10 reporting work to preserve P9.5's strict Desktop-only code boundary.
5. **External Statutory Gate — `TAX-GATE-01` (OPEN):** Chartered Accountant / statutory practitioner review of TDS/TCS rules, rate tables, thresholds, and statutory forms remains mandatory prior to any production release.

