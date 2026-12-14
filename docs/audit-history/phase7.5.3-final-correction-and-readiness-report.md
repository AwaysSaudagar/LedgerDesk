# LedgerDesk — Phase 7.5.3 Final Correction & Implementation Readiness Report

**Report ID:** `AUD-7.5.3-FINAL`  
**Date:** `2026-12-12`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Legacy Research Repo:** `C:\REA-Workspace\Vyapar` (`businees-app` — strictly read-only, untouched)  
**Scope:** Targeted resolution of `TAX-03`, `TAX-04`, `TAX-05`, `BKP-13`, `TAX-06`, and `ARCH-01`; live file-backed WAL SQLite verification; isolated `.NET 10` WPF build verification; final `G1`–`G9` readiness assessment.  
**Final Decision:** **`B. READY FOR PHASE 8 WITH CONDITIONS`**

---

## 1. Executive Summary

Phase 7.5.3 closed all six critical, high, and medium specification, SQLite schema, backup recovery, statutory reference, and architecture findings remaining after Phase 7.5.2:

| Finding | Priority | Resolution Summary | Verification Evidence |
|---|---|---|---|
| **`TAX-03`** | Critical | Hardened `trg_wht_events_update_guard` in `company-schema.sql` to freeze **all 36 non-status columns** on `Posted -> Reversed`, forbid `Draft -> Reversed`, and freeze `Reversed` rows completely; append-only reversal rows carry `reversal_of_event_id`. | **Passed (File-Backed WAL SQLite):** Dynamic `PRAGMA table_info` sweep confirmed `36/36` columns rejected (`72/72` mutation attempts raised `WHT_IMMUTABLE`). |
| **`TAX-04`** | Critical | Replaced overbroad `(payment_id, tax_kind)` uniqueness on `withholding_events` with `payment_allocation_id` FK (`payment_allocations`), `recognition_idempotency_key`, and 4 precise partial unique indexes (`WHERE status <> 'Reversed'`), plus `WHT_ALLOC_MISMATCH` trigger validation. | **Passed (File-Backed WAL SQLite):** 1 payment allocated across 2 invoices under 2 different TDS rules (`393(1)` Contractor 2% + Professional 10%) succeeded; duplicate recognition & mismatched allocation rejected; reversal + clean reprocessing passed. |
| **`TAX-05`** | High | Hardened `trg_wht_rules_immutable_if_referenced_update` in `company-schema.sql` to freeze **all 29 non-`is_active` columns** (including `effective_to`, `nature_classification`, `source_url`, `source_reference`, `review_status`, `reviewed_by`, `reviewed_at`, `created_at`) once referenced; permits only retirement (`is_active: 1 -> 0`). | **Passed (File-Backed WAL SQLite):** Dynamic `PRAGMA table_info` sweep confirmed `29/29` columns rejected (`58/58` mutation attempts raised `WHT_RULE_IMMUTABLE`); retirement `1 -> 0` + new `rule_version = 2` succeeded; `0 -> 1` and `DELETE` rejected. |
| **`BKP-13`** | High | Added immutable `destination_archive_path` and `ArchiveStaged` state to `registry-schema.sql` (`workspace_operations_log`); closed the startup crash-recovery window where `.abak` exists and `.staging/` was removed before `Completed`; defined deterministic verify-or-quarantine recovery and idempotency. | **Passed (File-Backed WAL SQLite):** Verified `Staged -> ArchiveStaged -> Completed`, corrupt-archive quarantine (`ArchiveStaged -> Failed`), immutable `destination_archive_path`, mandatory `archive_sha256`, and terminal-state freeze. |
| **`TAX-06`** | High | Replaced outdated 1962 Rules references for `>= 2026-04-01` with officially verified **Income-tax Rules, 2026** (`G.S.R. 198(E)` dated `20 March 2026`, `Rule 218` deposit timelines & `Rule 219` quarterly statements) under the **Income-tax Act, 2025**; independently documented TCS treatment and flagged March TCS (`Rule 218(2)`) conservatively as `UQ-TAX-05` for CA verification. | **Verified via Official Sources (`incometax.gov.in`, accessed `2026-12-12`)**; conservative CA-confirmation boundary preserved without inventing sub-rule numbers. |
| **`ARCH-01`** | Medium | Removed direct `LedgerDesk.Reporting -> LedgerDesk.DataAccess` dependency; `LedgerDesk.Application` owns report query contracts and read-model DTOs, `LedgerDesk.DataAccess` implements them, `LedgerDesk.Reporting` consumes abstractions only, and `ARCH-TEST-06` enforces zero concrete data-access references. | **Verified Acyclic DAG + Spec Consistency** across `architecture-specification.md`, `ADR-002`, `v1-scope-and-delivery.md`, and `authoritative-test-fixtures.md`; isolated `%TEMP%` `.NET 10` WPF build probe **PASSED (`0` warnings, `0` errors)** under host SDK `11.0.100`. |

All binding Product Owner decisions (`PO-1` Cheque deferred to v2, `PO-2` Cash & Bank Book only / Cash Flow deferred, `PO-3` TDS/TCS in v1 subject to CA review, `PO-4` Legacy CSV/Vyapar migration excluded) remain intact with zero leakage and clean-room compliance preserved.

---

## 2. Detailed Corrections Made

### 2.1 `TAX-03` — Posted Withholding Event Immutability (Critical)
- **Root Defect:** Phase 7.5.2 `trg_wht_events_update_guard` compared only a subset of columns during `Posted -> Reversed`, leaving `gross_event_amount_money_scaled`, `taxable_base_money_scaled`, `previously_withheld_base_money_scaled`, `net_withholding_base_money_scaled`, `document_date`, `posting_date`, `statutory_credit_debit_date`, `payment_receipt_date`, `deposit_due_date`, `statutory_regime_snapshot`, `section_code_snapshot`, `table_item_snapshot`, `rule_code_snapshot`, `rule_version_snapshot`, `applied_rate_percentage_scaled`, `pan_status_snapshot`, and audit/link columns exposed to mutation during a reversal update.
- **Correction Applied:**
  - Replaced partial column checks with an **exhaustive 36-column `IS NOT` guard** in `trg_wht_events_update_guard` covering every single non-`status` column of `withholding_events` (financial amounts, all 6 statutory/accounting dates, all rule/rate/PAN snapshots, party/document/allocation/idempotency links, journal linkage, and creation metadata).
  - Blocked `Draft -> Reversed` (only `Draft -> Posted` or `Posted -> Reversed` permitted) and blocked all updates on `Reversed` rows.
  - Preserved the append-only reversal model: `Posted -> Reversed` marks only the status flag while a new append-only `event_type = 'Reversal'` row with `reversal_of_event_id` records the equal-and-opposite financial/GL effect.

### 2.2 `TAX-04` — Payment Recognition Uniqueness (Critical)
- **Root Defect:** Phase 7.5.2 unique index `uq_wht_event_payment_recognition ON withholding_events(payment_id, tax_kind) WHERE payment_id IS NOT NULL AND event_type = 'Recognition' AND status <> 'Reversed'` permitted at most one recognition event per payment and tax kind, blocking a single supplier/customer payment allocated across multiple invoices carrying different statutory TDS/TCS classifications or rules.
- **Correction Applied:**
  - Added nullable FK `payment_allocation_id INTEGER REFERENCES payment_allocations(payment_allocation_id)` and mandatory `recognition_idempotency_key TEXT NOT NULL` to `withholding_events`.
  - Added `CHECK` constraints requiring `payment_allocation_id` only when `payment_id IS NOT NULL` and prohibiting `payment_allocation_id` on voucher-credit/debit triggers.
  - Added `trg_wht_events_insert_guard` enforcement (`WHT_ALLOC_MISMATCH`) verifying that when `payment_allocation_id IS NOT NULL`, the referenced `payment_allocations` row belongs to `NEW.payment_id` and (when `NEW.voucher_id IS NOT NULL`) matches `NEW.voucher_id`.
  - Replaced `uq_wht_event_payment_recognition` with **four exact partial unique indexes (`WHERE status <> 'Reversed'`)**:
    1. `uq_wht_event_active_idempotency_key(recognition_idempotency_key)` — deterministic active-event idempotency across all recognition paths.
    2. `uq_wht_event_voucher_rule_recognition(voucher_id, tax_kind, rule_id)` when `voucher_id IS NOT NULL AND payment_id IS NULL` — prevents duplicate invoice-level credit/debit recognition per rule.
    3. `uq_wht_event_payment_alloc_rule_recognition(payment_id, payment_allocation_id, tax_kind, rule_id)` when `payment_allocation_id IS NOT NULL` — allows multiple legitimate invoice-allocation rules on one payment while blocking duplicates on the same `(payment, allocation, tax_kind, rule)`.
    4. `uq_wht_event_unalloc_advance_rule_recognition(payment_id, tax_kind, rule_id)` when `payment_id IS NOT NULL AND payment_allocation_id IS NULL` — prevents duplicate unallocated advance recognition per payment and rule.
  - Because all four partial indexes filter `WHERE status <> 'Reversed'`, reversing an erroneous event allows clean append-only reprocessing with a fresh idempotency key without mutating or deleting historical rows.

### 2.3 `TAX-05` — Historical Withholding Rule Immutability (High)
- **Root Defect:** Phase 7.5.2 `trg_wht_rules_immutable_if_referenced_update` left `effective_to`, `nature_classification`, `source_url`, `source_reference`, `review_status`, `reviewed_by`, `reviewed_at`, and `created_at` mutable even after posted `withholding_events` referenced that rule version.
- **Correction Applied:**
  - Hardened `trg_wht_rules_immutable_if_referenced_update` to freeze **all 29 non-`is_active` columns** of `withholding_tax_rules` whenever `EXISTS (SELECT 1 FROM withholding_events WHERE rule_id = OLD.rule_id)`.
  - Allowed **only** one-way retirement (`OLD.is_active = 1 AND NEW.is_active = 0`) while forbidding reactivation (`0 -> 1`) and forbidding `DELETE` (`trg_wht_rules_immutable_if_referenced_delete`).
  - Documented the rule correction workflow: statutory end-date, rate, threshold, or citation amendments MUST retire the referenced version (`is_active = 0`) and insert a new effective-dated `rule_version` row (`effective_from`–`effective_to`) with a new `review_status`.

### 2.4 `BKP-13` — Backup Crash Recovery Window (High)
- **Root Defect:** If the process crashed after moving/writing the final `.abak` archive and deleting `.staging/<op>/` but before updating `workspace_operations_log.state = 'Completed'`, startup recovery saw `Staged` with no staging directory and lacked both the recorded archive destination path and a deterministic verify-or-quarantine recovery rule.
- **Correction Applied:**
  - Added immutable column `destination_archive_path TEXT` (mandatory `CHECK` for `Backup`; forbidden for `Restore`; validated against relative/UNC/traversal misuse and canonicalized by `WorkspacePathGuard`).
  - Added state `'ArchiveStaged'` to `workspace_operations_log.state`, bringing the schema's `CHECK` constraint to **11 permitted persisted state values**: `Staged`, `ArchiveStaged`, `Quiesced`, `LiveBackedUp`, `TargetReplaced`, `RegistryCommitted`, `Completed`, `RollbackInProgress`, `RolledBack`, `Failed`, and `ManualRecoveryRequired`. (`Idle` is conceptual prior to row insertion and is not a persisted state; `trg_workspace_ops_insert_guard` enforces direct insertion in `Staged`.)
  - Enforced the Backup state sequence:
    1. Insert operation row directly in `Staged` (recording immutable `destination_archive_path` and `staging_rel_path`; enforced by `trg_workspace_ops_insert_guard` — `Idle` is not a persisted state)
    2. Build `.staging/<op>/backup.abak.tmp`, compute SHA-256, verify ZIP/manifest/SQLite integrity
    3. Atomic same-volume move to `destination_archive_path`
    4. Persist `Staged -> ArchiveStaged` with verified `archive_sha256` **before** deleting `.staging/<op>/`
    5. Delete `.staging/<op>/`
    6. Persist `ArchiveStaged -> Completed`
  - **Deterministic Startup Recovery (`BKP-13`):**
    - On startup with an open `Backup` in `Staged` or `ArchiveStaged`: inspect `destination_archive_path`.
    - If `.abak` exists: verify ZIP structure, `manifest.json`, expected `archive_sha256` (if recorded), and SQLite `PRAGMA integrity_check` + `foreign_key_check` on extracted copy in a fresh temp verification folder.
      - **Valid:** Clean up any leftover `.staging/<op>/`, persist `archive_sha256`, and advance idempotently to `Completed`. **Never delete a valid final `.abak`.**
      - **Corrupt / Truncated / Mismatched SHA-256:** Move the bad file atomically to `Backups/.quarantine/<op_uuid>-<utc>.corrupt.abak` (preserving evidence without overwriting any prior valid backup), clean up `.staging/<op>/`, and mark `Failed` with structured diagnostic error.
    - If `.abak` is absent: clean up `.staging/<op>/` and mark `Failed`.
    - Repeated startup recovery runs are strictly idempotent (no-op once `Completed` or `Failed`).

### 2.5 `TAX-06` — Current Statutory References (`1 April 2026` Transition) (High)
- **Root Defect:** Phase 7.5.2 retained legacy `Income-tax Rules, 1962` references (`Rule 30`, `Rule 37CA`, `Form 26Q`, `Form 27EQ`) for post-`2026-04-01` statutory periods instead of verified **Income-tax Rules, 2026** provisions.
- **Correction Applied:**
  - Verified against official Income Tax Department (`incometax.gov.in`) publications (accessed `2026-12-12`) that CBDT notified the **Income-tax Rules, 2026** vide **`G.S.R. 198(E)` dated `20 March 2026`** under Section `533` of the **Income-tax Act, 2025**, effective **`1 April 2026`**.
  - Updated `tax-and-statutory-spec.md` §5.3 & §6 to cite **`Rule 218`** (*Time and mode of payment to Government account of tax deducted or collected at source or tax paid under section 392(2)(a)* — consolidating legacy `Rule 30` and `Rule 37CA`) and **`Rule 219`** (*Quarterly statements*: `Form 138` Salary TDS, `Form 140` Resident Non-Salary TDS, `Form 142` VDA, `Form 143` TCS, `Form 144` Non-Resident; due 31 Jul / 31 Oct / 31 Jan / 31 May).
  - Kept the event-date-based transition model intact: events `< 2026-04-01` resolve under `IT_ACT_1961` + `Income-tax Rules, 1962` (`Rule 30` / `Rule 37CA`); events `>= 2026-04-01` resolve under `IT_ACT_2025` + `Income-tax Rules, 2026` (`Rule 218` / `Rule 219`).
  - **Independent TCS Verification & Conservative Caveat (`UQ-TAX-05`):** Did **not** infer March TCS deposit due date from March TDS (`30 April`). Because verbatim clause-by-clause Gazette text of `Rule 218(2)` for March **TCS** could not be extracted line-by-line during web search, `tax-and-statutory-spec.md` explicitly defaults March TCS deposit due dates conservatively to **`7 April`** and flags `Rule 218(2)` March TCS date + sub-rule exceptions as mandatory CA confirmation (`UQ-TAX-05`) before production shipping.

### 2.6 `ARCH-01` — Reporting Dependency Boundary (Medium)
- **Root Defect:** `architecture-specification.md` previously permitted `LedgerDesk.Reporting` to reference `LedgerDesk.DataAccess` directly, coupling PDF/Excel/JSON export formatting to concrete Dapper SQL implementations.
- **Correction Applied:**
  - Moved report query contracts (e.g., `IInvoicePrintQuery`, `ITrialBalanceQuery`, `IGstReportQuery`) and read-model DTOs into **`LedgerDesk.Application`** (`LedgerDesk.Application.Reporting`).
  - `LedgerDesk.DataAccess` implements those query interfaces using Dapper and `LedgerDesk.Persistence`.
  - `LedgerDesk.Reporting` now references **only** `LedgerDesk.Domain`, `LedgerDesk.Calculations`, and `LedgerDesk.Application` (+ `QuestPDF`, `ClosedXML`) — **zero** reference to `LedgerDesk.DataAccess`, `LedgerDesk.Persistence`, `Dapper`, or `Microsoft.Data.Sqlite`.
  - `LedgerDesk.Desktop` remains the sole Composition Root wiring concrete `DataAccess` query implementations into `Reporting` services.
  - Added automated architecture test **`ARCH-TEST-06`** to enforce this boundary in Milestone 1.

---

## 3. Files Changed and Reasons

| # | File Path | Action | Reason / Findings Addressed |
|---|---|---|---|
| 1 | [company-schema.sql](../database/company-schema.sql) | Updated (`DB-CMP-7.5.3`) | `TAX-03` (36-col immutability guard), `TAX-04` (`payment_allocation_id`, `recognition_idempotency_key`, `WHT_ALLOC_MISMATCH`, 4 partial unique indexes), `TAX-05` (29-col rule immutability guard). |
| 2 | [registry-schema.sql](../database/registry-schema.sql) | Updated (`DB-REG-7.5.3`) | `BKP-13` (immutable `destination_archive_path`, `ArchiveStaged` state, mandatory `archive_sha256` on `ArchiveStaged`/`Completed`, hardened transition guard). |
| 3 | [tax-and-statutory-spec.md](../accounting/tax-and-statutory-spec.md) | Updated (`TAX-SPEC-7.5.3`) | `TAX-03` (36-col freeze), `TAX-04` (invoice-allocation recognition unit & idempotency), `TAX-05` (29-col rule freeze & retirement), `TAX-06` (`Income-tax Rules, 2026`, `G.S.R. 198(E)`, `Rule 218`/`219`, `UQ-TAX-05`). |
| 4 | [backup-and-restore-spec.md](../database/backup-and-restore-spec.md) | Updated (`BKP-SPEC-7.5.3`) | `BKP-13` (`ArchiveStaged` lifecycle, deterministic startup backup verification/quarantine, idempotent recovery, `BKP-FI-13..15`). |
| 5 | [architecture-specification.md](../architecture/architecture-specification.md) | Updated (`ARCH-SPEC-7.5.3`) | `ARCH-01` (removed `Reporting -> DataAccess`; `Application` owns report query contracts; added `ARCH-TEST-06`), updated §7 with Phase 7.5.3 temp `.NET 10` WPF build probe evidence. |
| 6 | [ADR-002-architecture-and-toolchain.md](../decisions/ADR-002-architecture-and-toolchain.md) | Updated | `ARCH-01` interface ownership alignment + `ARCH-DEC-02` temp `.NET 10` WPF build probe result. |
| 7 | [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md) | Updated (`TEST-SPEC-7.5.3`) | Added `TST-WHT-EVT-IMM`, `TST-WHT-MULTI-ALLOC`, updated `TST-WHT-HIST-IMM`, added `BKP-FI-13..15` and `ARCH-TEST-06`; recorded observed file-backed WAL SQLite results separately from designed C# tests. |
| 8 | [v1-scope-and-delivery.md](../decisions/v1-scope-and-delivery.md) | Updated (`SCOPE-DEL-7.5.3`) | Updated M1 (`ARCH-TEST-01..06`) & M3 (`BKP-FI-01..15`, `TAX-03..05`) criteria; updated final `G1`–`G9` gate register (`PASS` / `CONDITIONAL` / `FAIL`). |
| 9 | [README.md](../../README.md) | Updated | Aligned repository overview, documentation index, and readiness verdict to Phase 7.5.3 baseline. |
| 10 | [phase7.5.3-final-correction-and-readiness-report.md](./phase7.5.3-final-correction-and-readiness-report.md) | Created | Final Phase 7.5.3 correction, verification, and Phase 8 implementation readiness report. |

> **Repository Hygiene Note:** The untracked temporary diff file `changes.patch` created earlier by the user for review is explicitly excluded from the documentation baseline and was neither referenced as a deliverable nor committed.

---

## 4. SQL Trigger and Constraint Changes

### 4.1 `registry-schema.sql` (`DB-REG-7.5.3`) — Verified Inventory: `3` Tables, `6` Triggers, `2` Indexes
- **New Column:** `workspace_operations_log.destination_archive_path TEXT` with `CHECK`:
  - Mandatory and non-empty when `operation_type = 'Backup'`; MUST be `NULL` when `operation_type = 'Restore'`.
  - Rejects relative traversal (`*..*`), whitespace padding, or wildcards (`*`, `?`, `[`, `]`) at SQL defense-in-depth layer (OS canonical containment & NTFS reparse-point checks enforced by `WorkspacePathGuard`).
- **Updated State Enum:** Added `'ArchiveStaged'` to `workspace_operations_log.state CHECK (...)` (**11 permitted persisted states** total: `Staged`, `ArchiveStaged`, `Quiesced`, `LiveBackedUp`, `TargetReplaced`, `RegistryCommitted`, `Completed`, `RollbackInProgress`, `RolledBack`, `Failed`, `ManualRecoveryRequired`; `Idle` is not a persisted state).
- **Insert Guard `trg_workspace_ops_insert_guard`:** Every new workspace operation MUST be inserted directly in `'Staged'` (`WOP_INSERT_STAGED_ONLY`).
- **Updated Trigger `trg_workspace_ops_transition_guard`:**
  - Freezes `destination_archive_path` immutably (`OLD.destination_archive_path IS NOT NEW.destination_archive_path -> RAISE(ABORT, 'WOP_IDENTITY_IMMUTABLE')`).
  - Allows Backup transitions: `Staged -> ArchiveStaged | Completed (verified startup recovery only) | Failed`, `ArchiveStaged -> Completed | Failed`.
  - Enforces non-null 64-hex `archive_sha256` whenever a Backup enters `ArchiveStaged` or `Completed` (`WOP_ARCHIVE_HASH_REQUIRED`).
  - Preserves terminal freeze on `Completed`, `RolledBack`, `Failed`, and `ManualRecoveryRequired` (`WOP_TERMINAL_IMMUTABLE`).

### 4.2 `company-schema.sql` (`DB-CMP-7.5.3`) — Verified Inventory: `30` Tables, `54` Triggers, `25` Indexes
*(Net `+2` partial unique indexes on `withholding_events` compared to Phase 7.5.2's `23` indexes.)*
- **`withholding_events` Schema Changes (`TAX-04`):**
  - Added `payment_allocation_id INTEGER REFERENCES payment_allocations(payment_allocation_id)`.
  - Added `recognition_idempotency_key TEXT NOT NULL CHECK (length(trim(recognition_idempotency_key)) > 0)`.
  - Added `CHECK (payment_allocation_id IS NULL OR payment_id IS NOT NULL)` and `CHECK (NOT (payment_allocation_id IS NOT NULL AND trigger_basis IN ('InvoiceCredit','InvoiceDebit')))`.
- **Replaced Index (`TAX-04`):**
  - Removed overbroad `uq_wht_event_payment_recognition(payment_id, tax_kind)`.
  - Added `uq_wht_event_active_idempotency_key`, `uq_wht_event_voucher_rule_recognition`, `uq_wht_event_payment_alloc_rule_recognition`, and `uq_wht_event_unalloc_advance_rule_recognition` (all `WHERE status <> 'Reversed'`).
- **Updated Trigger `trg_wht_events_insert_guard` (`TAX-04`):**
  - Validates `payment_allocation_id` belongs to `NEW.payment_id` and matches `NEW.voucher_id` when specified (`WHT_ALLOC_MISMATCH`).
- **Updated Trigger `trg_wht_events_update_guard` (`TAX-03`):**
  - Explicitly freezes **all 36 non-status columns** on any `Posted` row update (`WHT_IMMUTABLE`), blocks `Draft -> Reversed` (`WHT_INVALID_STATUS_TRANSITION`), and blocks all updates on `Reversed` rows (`WHT_REVERSED_IMMUTABLE`).
- **Updated Trigger `trg_wht_rules_immutable_if_referenced_update` (`TAX-05`):**
  - Explicitly freezes **all 29 non-`is_active` columns** (including `effective_to`, `nature_classification`, `source_url`, `source_reference`, `review_status`, `reviewed_by`, `reviewed_at`, `created_at`) when referenced by any row in `withholding_events` (`WHT_RULE_IMMUTABLE`).
  - Permits only `OLD.is_active = 1 AND NEW.is_active = 0`; blocks `0 -> 1` reactivation (`WHT_RULE_IMMUTABLE`).

---

## 5. Test Cases Designed and Executed

> **Strict Reporting Discipline:** Only tests actually executed on live SQLite or live `.NET` toolchain probes are marked **Passed**. All C#/.NET application and xUnit tests remain **Designed / Not executed** until Phase 8 implementation begins.

| Test ID / Suite | Finding | Execution Layer | Status |
|---|---|---|---|
| **`FILE-REG-BKP-13`** (`BKP-FI-13`, `BKP-FI-14`, `BKP-FI-15` SQL guard portion) | `BKP-13` | Disposable file-backed **WAL SQLite `3.45.3`** (`%TEMP%`) | **Passed (File-Backed WAL SQLite)** |
| **`FILE-CMP-LOAD`** (`company-schema.sql` full DDL load + PRAGMAs) | `G3` | Disposable file-backed **WAL SQLite `3.45.3`** (`%TEMP%`) | **Passed (File-Backed WAL SQLite)** |
| **`FILE-TAX-04-MULTI`** (`TST-WHT-MULTI-ALLOC` SQL guard & uniqueness portion) | `TAX-04` | Disposable file-backed **WAL SQLite `3.45.3`** (`%TEMP%`) | **Passed (File-Backed WAL SQLite)** |
| **`FILE-TAX-03-EXHAUSTIVE`** (`TST-WHT-EVT-IMM` SQL 36/36 column freeze) | `TAX-03` | Disposable file-backed **WAL SQLite `3.45.3`** (`%TEMP%`) | **Passed (File-Backed WAL SQLite)** |
| **`FILE-TAX-05-EXHAUSTIVE`** (`TST-WHT-HIST-IMM` SQL 29/29 column freeze) | `TAX-05` | Disposable file-backed **WAL SQLite `3.45.3`** (`%TEMP%`) | **Passed (File-Backed WAL SQLite)** |
| **`ENV-WPF-NET10-PROBE`** (Minimal `net10.0-windows` `UseWPF=true` build under host SDK `11.0.100`) | `G1` / Preflight §5 | Disposable `%TEMP%\ld_wpf_env_probe_*` via `dotnet build` | **Passed (Isolated Build Probe)** |
| Phase 7.5.2 SQLite suites `1`–`9` (`DB-01`, `DB-02`, `DB-03`, `TAX-01/02`, calendar dates) | `DB-01..03`, `TAX-01..02` | Transient SQLite `3.45.3` `:memory:` | **Passed (SQLite :memory:)** |
| **`ARCH-TEST-01`..`ARCH-TEST-06`** (Reflection / `NetArchTest` boundary enforcement) | `G1`, `ARCH-01` | C# xUnit (`LedgerDesk.Desktop.Tests`) | **Designed — Not executed** (M1 deliverable) |
| **`BKP-FI-01`..`BKP-FI-15`** (Full OS/NTFS/ZIP/quarantine crash-injection drills) | `G3`, `BKP-13` | C# xUnit (`LedgerDesk.Integration.Tests`) | **Designed — Not executed** (M3 deliverable) |
| **`TST-PUR-*`, `TST-SAL-*`, `TST-RET-*`, `TST-STK-*`, `TST-TDS-*`, `TST-TCS-*`, `TST-RCM-*`, `TST-PAYOUT-WO-01`, `TST-BAL-*`** | `G2`, `G4`, `G5`, `G6`, `G7` | C# xUnit (`Calculations.Tests` & `Integration.Tests`) | **Designed — Not executed** (M2/M4 deliverable) |

---

## 6. Actual Observed Test Results

### 6.1 File-Backed WAL SQLite `3.45.3` Verification (`5/5 PASSED`, Temp Directory Deleted)
Executed against real disk-backed `.db` files with `PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;`:
1. **`FILE-REG-BKP-13` — `PASS`:**
   - Verified `registry-schema.sql` loaded cleanly in WAL mode (`PRAGMA journal_mode = wal`, `integrity_check = ok`, `foreign_key_check = 0`, `3` tables, `6` triggers, `2` indexes).
   - Valid `Backup` lifecycle (direct `INSERT` in `Staged -> ArchiveStaged -> Completed`) passed with recorded `destination_archive_path` and 64-hex `archive_sha256`.
   - Corrupt-archive quarantine path (`Staged -> ArchiveStaged -> Failed`) passed.
   - Rejected missing `destination_archive_path` on `Backup`, rejected `ArchiveStaged` without `archive_sha256` (`WOP_ARCHIVE_HASH_REQUIRED`), rejected mutating `destination_archive_path` (`WOP_IDENTITY_IMMUTABLE`), and rejected post-`Completed` updates (`WOP_TERMINAL_IMMUTABLE`).
2. **`FILE-CMP-LOAD` — `PASS`:**
   - Verified `company-schema.sql` loaded cleanly in WAL mode: **`30` tables, `54` triggers, `25` indexes, `PRAGMA integrity_check = ok`, `PRAGMA foreign_key_check = 0`**.
3. **`FILE-TAX-04-MULTI` — `PASS`:**
   - Seeded 1 supplier payment allocated across 2 distinct purchase invoices (`payment_allocations` rows `A1`, `A2`) governed by 2 distinct TDS rules (`393(1)` Contractor 2% and `393(1)` Professional 10%).
   - Inserted and posted **both** `withholding_events` on the **same `payment_id`** — **SUCCEEDED** (resolving `TAX-04`).
   - Rejected duplicate recognition on the same `(payment_id, payment_allocation_id, tax_kind, rule_id)` and rejected duplicate active `recognition_idempotency_key` (`UNIQUE constraint failed`).
   - Rejected mismatched `(payment_id, payment_allocation_id)` (`WHT_ALLOC_MISMATCH`).
   - Verified `Posted -> Reversed` + append-only `Reversal` row + clean re-recognition on the same allocation with a new `recognition_idempotency_key` — **SUCCEEDED**.
4. **`FILE-TAX-03-EXHAUSTIVE` — `PASS`:**
   - Dynamically enumerated every column from `PRAGMA table_info(withholding_events)` (`37` total columns: `status` + `36` non-status columns).
   - Attempted to mutate every single one of the **`36/36` non-status columns** both in-place (`Posted -> Posted`) and piggybacked onto a reversal (`Posted -> Reversed`) = **`72/72` negative mutation attempts rejected with `WHT_IMMUTABLE`**.
   - Confirmed `Draft -> Reversed` rejected (`WHT_INVALID_STATUS_TRANSITION`) and `Reversed` row mutations rejected (`WHT_REVERSED_IMMUTABLE`).
5. **`FILE-TAX-05-EXHAUSTIVE` — `PASS`:**
   - Dynamically enumerated every column from `PRAGMA table_info(withholding_tax_rules)` (`30` total columns: `is_active` + `29` non-`is_active` columns).
   - Attempted to mutate every single one of the **`29/29` non-`is_active` columns** (explicitly including `effective_to`, `nature_classification`, `source_url`, `source_reference`, `review_status`, `reviewed_by`, `reviewed_at`, `created_at`) both alone and piggybacked onto retirement (`is_active: 1 -> 0`) = **`58/58` negative mutation attempts rejected with `WHT_RULE_IMMUTABLE`**.
   - Confirmed legitimate retirement (`is_active: 1 -> 0`) + inserting a new `rule_version = 2` **SUCCEEDED**; confirmed reactivation (`0 -> 1`) and `DELETE` rejected (`WHT_RULE_IMMUTABLE`).

### 6.2 Isolated `.NET 10` WPF Build Probe (`PASS`, Temp Directory Deleted)
- **Environment:** Host `.NET SDK 11.0.100` with `Microsoft.NETCore.App 10.0.15`, `Microsoft.WindowsDesktop.App 10.0.15`, `Microsoft.NETCore.App.Ref 10.0.15`, and `Microsoft.WindowsDesktop.App.Ref 10.0.15`.
- **Probe:** Disposable `EnvProbe.csproj` (`OutputType=WinExe`, `TargetFramework=net10.0-windows`, `UseWPF=true`, `Nullable=enable`, zero NuGet packages) created in `%TEMP%\ld_wpf_env_probe_*`, compiled via `dotnet build -nologo -v minimal`, and deleted immediately in `finally`.
- **Observed Result:** **`Build succeeded. 0 Warning(s), 0 Error(s)`**, **`EXIT_CODE=0`**, elapsed `00:00:11.04`, **`CLEANED_TEMP_DIR=True`**.
- **Conclusion:** Zero environmental blocker prevents building `.NET 10` (`net10.0-windows`) WPF projects on this workstation.

---

## 7. Official Statutory References (`TAX-06`)

All statutory references below were checked against official Government of India portals on **`2026-12-12`** and distinguish verified statutory provisions from CA-confirmation items:

| Statutory Regime / Provision | Official Source URL | Effective Date | Accessed Date | Interpretation Adopted | CA / GST Practitioner Review Status |
|---|---|---|---|---|---|
| **Income-tax Act, 2025** (TDS §393, TCS §394, Rule-making §533) | https://www.incometax.gov.in/iec/foportal/ & https://www.indiacode.nic.in/ | `2026-04-01` | `2026-12-12` | Event-date `>= 2026-04-01` resolves rules under `IT_ACT_2025`; event-date `< 2026-04-01` resolves under `IT_ACT_1961`. | Mandatory before production rate seeding (`UQ-TAX-01`..`04`, `06`). |
| **Income-tax Rules, 2026** (`G.S.R. 198(E)` dated `20 March 2026`) — **`Rule 218`** (Deposit time & mode for TDS and TCS; consolidates 1962 `Rule 30` & `Rule 37CA`) | https://www.incometax.gov.in/ | `2026-04-01` | `2026-12-12` | General monthly non-Govt deposit: 7th of following month; March non-Govt TDS: 30 April; Rule `218(3)` / Form `141` challan-cum-statement categories: 30 days from month-end; Govt without challan: same day. **March TCS defaulted conservatively to `7 April` pending verbatim Gazette clause check.** | **Mandatory CA confirmation (`UQ-TAX-05`)** for March TCS (`Rule 218(2)`) and exact `Rule 218(3)` exception categories against `G.S.R. 198(E)`. |
| **Income-tax Rules, 2026** — **`Rule 219`** (Quarterly TDS/TCS Statements: `Form 138`, `Form 140`, `Form 142`, `Form 143`, `Form 144`) | https://www.incometax.gov.in/ | `2026-04-01` | `2026-12-12` | Quarterly filing dates: Q1 `31 Jul`, Q2 `31 Oct`, Q3 `31 Jan`, Q4 `31 May`. Legacy 1962 forms (`24Q`/`26Q`/`27Q`/`27EQ`) retained strictly for events `< 2026-04-01`. | Mandatory CA confirmation before M6b statutory return output (`UQ-TAX-05`). |
| **CGST Act, 2017** (Sec 9(3)/(4) RCM, Sec 15, Sec 17(5) Blocked Credit, GSTN GSTR-1 / GSTR-3B) | https://www.cbic.gov.in/ & https://www.gst.gov.in/ | Ongoing (`2017-07-01+`) | `2026-12-12` | GSTR-3B explicitly labeled working summary; GSTR-1 JSON requires official GSTN Offline Tool validation prior to release; MRP deemed tax strictly opt-in per item. | Mandatory CA/GST practitioner sign-off + official GSTN Offline Tool validation before M6b release. |

---

## 8. Updated `G1`–`G9` Readiness Gate Assessment

| Gate | Domain | Status | Evidence | Remaining Blocker | Blocks Phase 8 Start? |
|---|---|---|---|---|---|
| **`G1`** | **Architecture** | **`PASS`** | `ARCH-01` closed (`Reporting` consumes `Application` report query contracts; zero `DataAccess` ref; `ARCH-TEST-06` defined). Acyclic 7+3 DAG verified. Isolated `%TEMP%` `.NET 10` WPF build **PASSED (`0` warnings, `0` errors)** under host SDK `11.0.100`. | Implement `ARCH-TEST-01..06` and commit `global.json` at M1 exit. | **No** |
| **`G2`** | **Numeric Model** | **`PASS`** | `10,000`-scaled `Int64`, checked `decimal`, `SUM()` vs `TOTAL()`, 8 rounding contexts, tick settlement tolerance, and Net AR/AP settlement basis fully reconciled. | Implement & pass `LedgerDesk.Calculations.Tests` at M2 exit. | **No** |
| **`G3`** | **SQLite Database** | **`PASS`** | File-backed WAL SQLite `3.45.3` live verification **PASSED `5/5` suites** (`registry.db`: `3` tables, `6` triggers, `2` indexes; `company.db`: `30` tables, `54` triggers, `25` indexes) covering `BKP-13`, `TAX-03` (`36/36` cols), `TAX-04` (multi-invoice payment allocation), `TAX-05` (`29/29` cols), `integrity_check = ok`, `foreign_key_check = 0`, plus prior `9/9` `:memory:` suites (`DB-01..03`). | Execute `Microsoft.Data.Sqlite` (`e_sqlite3`) migration runner, NTFS reparse-point check (`TST-DB01-04`), and OS `BKP-FI-01..15` drills in M3. | **No** |
| **`G4`** | **Accounting & GL** | **`PASS`** | Closed, balanced double-entry posting matrices across all v1 workflows (`BEGIN IMMEDIATE` 11-step posting, zero cheque legs, exact Net AR/AP settlement, append-only reversals). | Execute C# GL posting & reversal integration tests in M4. | **No** |
| **`G5`** | **Inventory & FIFO** | **`PASS`** | `DB-02` `stock_lots` identity immutability, algebraic allocation reconciliation, partial/repeated/reversed returns, purchase-return cap, and cross-FY carryover verified in SQLite. | Execute C# `IStockValuationStrategy` FIFO & backdating rejection (`STK-004`) tests in M2/M4. | **No** |
| **`G6`** | **Tax & Statutory** | **`CONDITIONAL`** | `TAX-03..05` verified on file-backed WAL SQLite; `TAX-06` updated to verified **Income-tax Rules, 2026** (`G.S.R. 198(E)`, `Rule 218`/`219`) with conservative March TCS caveat (`UQ-TAX-05`). | External CA/GST practitioner sign-off on `UQ-TAX-01..06` and official GSTN Offline Tool validation of GSTR-1 JSON prior to production rate seeding / M6b release. | **No** for M1–M6a engineering; **YES** for production tax seeding & M6b client release |
| **`G7`** | **Testing** | **`CONDITIONAL`** | Complete deterministic test fixture baseline (`TEST-SPEC-7.5.3`) with clear separation between `Passed (File-Backed WAL SQLite)` and `Designed / Not executed` C# tests. | Implement and execute C# xUnit test suites across M1–M6. | **No** (implementation deliverable) |
| **`G8`** | **v1 Scope** | **`PASS`** | `PO-1`–`PO-4` consistently encoded across all documents, schemas, and fixtures; zero cheque leakage; zero legacy migration leakage; clean-room verified. | None. | **No** |
| **`G9`** | **Delivery** | **`CONDITIONAL`** | Clean-room repo verified; M6 split into M6a/M6b; 10 client delivery safeguards documented; `BKP-13` startup crash recovery closed. | Complete M3 `BKP-FI-01..15` OS drills, external CA/GSTN sign-off, and written client approval of the 10 safeguards before production delivery. | **No** for M1–M6a engineering; **YES** for production delivery |

---

## 9. Remaining Risks & External CA/GST Practitioner Review Requirements

1. **External Statutory Sign-Off (`UQ-TAX-01`–`06` — Non-Blocking for M1–M5, Blocking for Production Shipping):**
   - A qualified Chartered Accountant / GST practitioner MUST review and sign off on:
     - `UQ-TAX-01`..`04`, `06`: Exact `Income-tax Act, 2025` Section `393`/`394` table-item mappings, rates, annual/single thresholds, higher-rate no-PAN rules, and turnover eligibility bands before shipping any default production seed rows in `withholding_tax_rules`.
     - `UQ-TAX-05`: Verbatim Gazette check of `Rule 218(2)` of the **Income-tax Rules, 2026** (`G.S.R. 198(E)`) for March **TCS** deposit due date (`7 April` vs `30 April`) and exact `Rule 218(3)` challan-cum-statement exceptions.
     - Official GSTN Offline Tool validation of exported GSTR-1 JSON schema prior to M6b client release.
2. **SDK Pinning Policy (`global.json`):** Host machine uses `.NET SDK 11.0.100` targeting `net10.0-windows` via installed `10.0.15` targeting packs. While compilation is proven (`0` warnings, `0` errors), Milestone 1 MUST commit an explicit `global.json` and execute `dotnet test` across all 3 xUnit test projects to confirm test-host parity.
3. **File-System Crash Drills (`BKP-FI-01`–`15`):** SQL transition guards are proven in WAL SQLite, but actual NTFS atomic rename, `.quarantine/` handling, `SqliteConnection.ClearAllPools()`, and junction/reparse-point rejection (`TST-DB01-04`) MUST be verified on Windows NTFS in Milestone 3.
4. **Temporary User Artifact (`changes.patch`):** Untracked `changes.patch` in the repository root should be removed or kept outside commits by the Product Owner before committing Milestone 1.

---

## 10. Phase 8 Implementation Recommendation

### Final Decision: **`B. READY FOR PHASE 8 WITH CONDITIONS`**

All specification, architecture, SQLite schema, backup crash-recovery, and workstation `.NET 10` WPF build blockers are **RESOLVED AND VERIFIED**. Phase 8 implementation may begin immediately upon Product Owner approval under the following strict boundary:

- **Permitted Immediately Upon PO Authorization (M1 → M5 → M6a):**
  - **Milestone 1:** Create `LedgerDesk.sln`, `Directory.Build.props`, `global.json`, the 7 `src/` projects and 3 `tests/` projects, Composition Root DI skeleton, and execute `ARCH-TEST-01`–`06` (`100% PASS` required to exit M1).
  - **Milestone 2:** Implement `LedgerDesk.Domain` and `LedgerDesk.Calculations` (value objects, 8-context rounding, GST/MRP/RCM, Net AR/AP, FIFO calculator, generic effective-dated TDS/TCS engine using test-only placeholder rules) and pass `LedgerDesk.Calculations.Tests`.
  - **Milestone 3:** Implement `LedgerDesk.Persistence` and `LedgerDesk.DataAccess` (`0001` migrations from `registry-schema.sql` & `company-schema.sql`, `WorkspacePathGuard`, `SqliteUnitOfWork`, Dapper repositories & report queries, `.abak` backup/restore + `BKP-13` startup recovery) and pass file-backed `LedgerDesk.Integration.Tests` (`BKP-FI-01..15`, `TST-DB01/DB02`, `TST-WHT-EVT-IMM`, `TST-WHT-MULTI-ALLOC`, `TST-WHT-HIST-IMM`).
  - **Milestone 4–M6a:** Accounting/GL posting engine, vertical WPF slice, operational workflows, and Cash & Bank Book (`PO-2`).
- **Strictly Prohibited Until External Gates Are Signed Off:**
  - **Do NOT** ship unapproved default production Indian TDS/TCS statutory rule seed data in `withholding_tax_rules` until CA sign-off resolves `UQ-TAX-01`–`06` (use `review_status = 'Draft'` test fixtures only during M2–M6a).
  - **Do NOT** market or release GSTR-1 JSON exports as filing-ready until validated against the official GSTN Offline Tool and signed off by a CA/GST practitioner (M6b gate).
  - **Do NOT** implement deferred v2 features (`PO-1` cheques, `PO-2` formal Cash Flow Statement, `PO-4` legacy CSV/Vyapar migration).

