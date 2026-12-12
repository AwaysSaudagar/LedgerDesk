# LedgerDesk — Phase 7.5.2 Critical Corrections & Verification Report

**Report ID:** `AUD-7.5.2`  
**Date:** `2026-12-12`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Controlled documentation and SQL-specification correction pass (`DB-01`, `DB-02`, `DB-03`, `TAX-01`, `TAX-02`, Backup/Restore, Regression Fixtures, `G1`–`G9` Reassessment). **Zero application code, `.sln`/`.csproj`, migrations, persistent databases, scripts, commits, or pushes were created.**

---

## 1. Executive Summary

Phase 7.5.2 resolved all five critical review findings (`DB-01`, `DB-02`, `DB-03`, `TAX-01`, `TAX-02`), hardened the crash-recoverable backup/restore specification (`BKP-FI-01`–`12`), expanded traceable regression fixtures with strict `Designed` vs. `Passed (SQLite :memory:)` status labels, and grounded Indian TDS/TCS timing and rule modeling in official government sources (`incometax.gov.in`, `indiacode.nic.in`, `cbic.gov.in`, `gst.gov.in`).

Crucially, **transient in-memory (`:memory:`) SQLite `3.45.3` validation** (zero files created) caught and fixed an additional real three-valued SQL logic bug (`date(col) = col` allowed invalid calendar date `'2029-19-39'` because `date()` returned `NULL` and `CHECK` passes on `NULL`; fixed to null-safe **`date(col) IS col`**). All **`9/9`** transient `:memory:` SQLite validation suites passed against the finalized `registry-schema.sql` (`3` tables, `6` triggers, `2` indexes) and `company-schema.sql` (`30` tables, `54` triggers, `23` indexes).

**Final Recommendation for Phase 8:** **`READY WITH CONDITIONS`** (ready for Product Owner sign-off to start Milestone 1 — Solution Foundation — while enforcing mandatory M1 `.NET 10` build verification, M3 file-backed SQLite/OS path/fault-injection verification, and pre-release CA/GSTN statutory review).

---

## 2. Files Reviewed

All existing files in `C:\LedgerDesk_repo\LedgerDesk` were inventoried and cross-checked:
- `docs/architecture/architecture-specification.md`
- `docs/accounting/numeric-and-rounding-spec.md`
- `docs/accounting/accounting-and-fifo-spec.md`
- `docs/accounting/tax-and-statutory-spec.md`
- `docs/database/registry-schema.sql`
- `docs/database/company-schema.sql`
- `docs/database/backup-and-restore-spec.md`
- `docs/testing/authoritative-test-fixtures.md`
- `docs/decisions/ADR-001-v1-scope-and-po-decisions.md`
- `docs/decisions/ADR-002-architecture-and-toolchain.md`
- `docs/decisions/clean-room-policy.md`
- `docs/decisions/v1-scope-and-delivery.md`
- `docs/audit-history/phase7.5-audit/08-readiness-gate-register.md` (preserved unmodified as historical evidence)

*(`.gitignore` and `README.md` were inspected and left untouched per Section 11 boundaries. Note: `README.md` currently notes the Phase 7.5.1 `29`-table count whereas Phase 7.5.2 added the structured `withholding_events` table bringing `company-schema.sql` to `30` tables; update `README.md` when committing if desired.)*

---

## 3. Files Created (`1`)

- `docs/audit-history/phase7.5.2-correction-and-verification-report.md` *(this report)*

---

## 4. Files Modified (`9`)

1. `docs/database/registry-schema.sql` (`DB-01`, `DB-03`)
2. `docs/database/backup-and-restore-spec.md` (`DB-01`, `DB-03`, `BKP-FI-01`–`12`)
3. `docs/architecture/architecture-specification.md` (`DB-01` OS `WorkspacePathGuard` mandate)
4. `docs/database/company-schema.sql` (`DB-02`, `TAX-01`, `TAX-02`, null-safe `date(col) IS col`)
5. `docs/accounting/tax-and-statutory-spec.md` (`TAX-01`, `TAX-02`, official source citations, `UQ-TAX-01`–`06`)
6. `docs/accounting/accounting-and-fifo-spec.md` (`DB-02` 3-step FIFO write order & return reversal, `TAX-01` advance posting)
7. `docs/accounting/numeric-and-rounding-spec.md` (`TAX-01` Net AR/AP alignment for advance TDS & receipt-only TCS)
8. `docs/testing/authoritative-test-fixtures.md` (traceable `DB-01`, `DB-02`, `DB-03`, `TAX-01`, `TAX-02`, `BKP-FI-01`–`12` fixtures & honest status taxonomy)
9. `docs/decisions/v1-scope-and-delivery.md` (synchronized `30`-table schema / `withholding_events` / `withholding_tax_rules` & reassessed `G1`–`G9`)

---

## 5. Finding `DB-01` — Registry Company Identity & Path Validation

- **Original Problem:** Phase 7.5.1 `companies.company_id GLOB '[A-Za-z0-9_-]*'` and `database_path GLOB 'Companies/[A-Za-z0-9_-]*/company.db'` only validated the *first* character because `*` matches arbitrary characters (including `/`, `\`, spaces, wildcards, and control characters); `database_path` was not tied to `company_id`; `target_company_id` lacked character validation; and SQL vs. OS filesystem path security boundaries were under-specified.
- **Root Cause:** Reliance on SQLite `*` wildcard `GLOB` patterns instead of fixed-position character validation and derived-path equality.
- **Exact Correction:**
  1. Standardized one canonical format across `companies.company_id`, `workspace_operations_log.target_company_id`, and `workspace_operations_log.operation_uuid`: strictly 36-character lowercase RFC 4122 UUID v4 validated character-by-character with zero `*` wildcards.
  2. Enforced exact derived relative paths in SQL: `database_path = ('Companies/' || company_id || '/company.db')`, `staging_rel_path = ('.staging/' || operation_uuid)`, and `pre_restore_rel_path = ('.pre-restore/' || operation_uuid)`.
  3. Added `trg_companies_immutable_identity_update` blocking post-creation edits to `company_id`, `database_path`, or `created_at`.
  4. Explicitly separated Layer 1 SQL syntactic defense-in-depth from Layer 2 mandatory OS containment in `LedgerDesk.Persistence.WorkspacePathGuard` (`Path.GetFullPath`, trailing separator containment, same NTFS volume root, UNC/device rejection, per-segment `FileAttributes.ReparsePoint` rejection, Zip-Slip entry allowlist). Explicitly stated SQLite constraints alone do not guarantee filesystem security.
- **Files Changed:** `docs/database/registry-schema.sql`, `docs/database/backup-and-restore-spec.md`, `docs/architecture/architecture-specification.md`, `docs/testing/authoritative-test-fixtures.md`.
- **Verification Evidence:** Transient `:memory:` SQLite test `DB-01-REGISTRY` **PASSED** — accepted canonical UUID v4 + derived path; rejected 8 malformed IDs (`a/../../evil`, uppercase, wrong version/variant, bad hex, short, trailing space, `*`), 8 invalid/mismatched/traversal/UNC/drive/wildcard paths, and identity/path updates.
- **Remaining Limitation:** OS-level NTFS junction/reparse-point and cross-volume checks (`TST-DB01-04`) require Windows C# integration testing in Milestone 3.

---

## 6. Finding `DB-02` — Stock Lot Protection

- **Original Problem:** `stock_lots` lacked `BEFORE INSERT` source validation and `BEFORE UPDATE` immutability triggers, allowing direct mutation of `unit_cost_money_scaled`, `original_quantity_scaled`, `source_movement_id`, `item_id`, `received_at`, or arbitrary alteration of `remaining_quantity_scaled` without matching `stock_lot_allocations`.
- **Root Cause:** Immutability triggers existed on `stock_movements` and `stock_lot_allocations` but not on `stock_lots` itself, and `stock_lot_allocations` lacked `BEFORE INSERT` cost/quantity/return-reference guards.
- **Exact Correction:**
  1. Added `trg_stock_lots_insert_guard` requiring `remaining_quantity_scaled = original_quantity_scaled`, exact match (`item_id`, `quantity_delta_scaled`, `unit_cost_money_scaled`, `movement_date`, active inbound `movement_type`, `is_reversed = 0`) against `stock_movements`, and `Open` FY.
  2. Added `trg_stock_lots_immutable_update` freezing all 7 identity fields (`stock_lot_id`, `item_id`, `source_movement_id`, `original_quantity_scaled`, `unit_cost_money_scaled`, `received_at`, `created_at`) AND verifying `NEW.remaining_quantity_scaled` equals the exact algebraic reconciliation against `stock_lot_allocations` (`original - SUM(Consumption, PurchaseReturnReverse, AdjustmentReduce, ReversalConsume) + SUM(SalesReturnRestore, ReversalRestore)`).
  3. Added `'ReversalConsume'` to `stock_lot_allocations.allocation_kind` for clean reversal of sales returns and unconsumed inbound lots without deleting history.
  4. Added `trg_stock_lot_allocations_insert_guard` enforcing FY lock on the *new* movement (preserving cross-FY carryover consumption of lots from prior Locked FYs), item match, exact lot unit-cost match, over-consumption/purchase-return cap, over-restoration cap, and net cumulative `SalesReturnRestore` cap accounting for reversed returns.
  5. Documented the mandatory 3-step transactional write order (`stock_movements` → `stock_lot_allocations` → `stock_lots`) and explicit application-level checks (`FIFO` ordering, `lot_allocation_id DESC` partial return selection, backdating rejection, largest-remainder freight conservation).
- **Files Changed:** `docs/database/company-schema.sql`, `docs/accounting/accounting-and-fifo-spec.md`, `docs/testing/authoritative-test-fixtures.md`.
- **Verification Evidence:** Transient `:memory:` SQLite tests `DB-02-LOT-GUARDS` and `DB-02-FIFO-LIFECYCLE` **PASSED** — verified invalid lot insert rejection, cost/original-qty/source-movement freeze, unauthorized `remaining_quantity_scaled` edit rejection (`STOCK_LOT_ALLOCATION_MISMATCH`), valid FIFO consumption, over-consumption block, partial + reversed (`ReversalConsume`) + repeated sales returns + over-restoration block, cross-FY carryover consumption from a Locked FY, and purchase-return remaining cap.
- **Remaining Limitation:** C# `IStockValuationStrategy` ordering (`received_at ASC, stock_lot_id ASC`), multi-layer `lot_allocation_id DESC` selection (`TST-DB02-06`), backdating rejection (`STK-004`), and GL COGS synchronization require M2/M4 xUnit + SQLite integration tests.

---

## 7. Finding `DB-03` — Workspace Operation Journal Protection

- **Original Problem:** `workspace_operations_log` had only a `BEFORE DELETE` trigger; it allowed inserting directly into `Completed`, skipping restore states, rolling back after `RegistryCommitted`, mutating `operation_uuid`/`target_company_id`/`archive_sha256`/paths, or launching concurrent conflicting operations for the same company.
- **Root Cause:** Missing `BEFORE INSERT` and `BEFORE UPDATE` state-machine transition triggers and missing single-active-operation uniqueness constraint.
- **Exact Correction:**
  1. Added `trg_workspace_ops_insert_guard` enforcing `Staged`-only entry (`WOP_INSERT_STAGED_ONLY`) and `CHECK (operation_type <> 'Restore' OR archive_sha256 IS NOT NULL)`.
  2. Added partial unique index `uq_workspace_ops_single_active_per_company` allowing at most one non-terminal operation per `target_company_id`.
  3. Added `trg_workspace_ops_transition_guard` freezing immutable identity/path/archive-hash/timestamp fields, restricting `company_id` binding strictly to `NULL -> target_company_id` at `Restore -> RegistryCommitted`, freezing all terminal states, and enforcing the exact permitted Backup and Restore state transitions (including idempotent retry on `RollbackInProgress` and `RegistryCommitted`, and prohibiting backward rollback after `RegistryCommitted`).
  4. Documented startup recovery disambiguation between incomplete restores (`Staged`/`Quiesced`/`LiveBackedUp`/`TargetReplaced`) and committed restores awaiting cleanup (`RegistryCommitted`), plus `ManualRecoveryRequired` escalation when registry and company DB states disagree (never deleting `.pre-restore` while target DB is unverified).
- **Files Changed:** `docs/database/registry-schema.sql`, `docs/database/backup-and-restore-spec.md`, `docs/testing/authoritative-test-fixtures.md`.
- **Verification Evidence:** Transient `:memory:` SQLite test `DB-03-WOP-FSM` **PASSED** — verified Staged-only insert, duplicate active op rejection, identity/hash freeze, skipped transition rejection, full forward Restore FSM, post-commit rollback rejection, cleanup retry, terminal freeze, and `NO DELETE`.
- **Remaining Limitation:** End-to-end filesystem crash simulation (`BKP-FI-01`–`05`, `07`, `08`, `10`) requires M3 integration tests on Windows NTFS.

---

## 8. Finding `TAX-01` — TDS/TCS Statutory Event-Date Resolution

- **Original Problem:** Phase 7.5.1 resolved TDS/TCS using `voucher_date` alone, failing to model statutory credit-vs-payment timing (`CreditOrPaymentEarlier`), advance payments before invoice credit, duplicate-withholding prevention across partial payments, distinct TCS triggers (`DebitOrReceiptEarlier` vs. `ReceiptOnly`), Finance Act 2025 omission of `206C(1H)`, and cross-regime events spanning `2026-03-31` and `2026-04-01`.
- **Root Cause:** Withholding was modeled solely as inline voucher columns without a first-class statutory event ledger separating document, posting, credit/debit, payment/receipt, recognition, and deposit-due dates.
- **Exact Correction:**
  1. Defined all 7 distinct date concepts explicitly in `docs/accounting/tax-and-statutory-spec.md §4.1` and added the first-class **`withholding_events`** ledger table in `docs/database/company-schema.sql`.
  2. Separated TDS triggers (`CreditOrPaymentEarlier`, `PaymentOnly`, `PeriodEndOrPayment`) from TCS triggers (`DebitOrReceiptEarlier` for Sec `206C(1)`/`394(1)` vs. `ReceiptOnly` for Sec `206C(1F)`/`(1G)` and historical `206C(1H)` up to `2025-03-31`), enforced by SQLite `CHECK`.
  3. Modeled advance payments (`AdvancePayment` on `WholeAdvancePayment` per CBDT Circular 13/2021) and advance/partial receipts (`AdvanceReceipt`, `PartialReceipt`), tracking `already_withheld_base_money_scaled` plus partial unique indexes `uq_wht_event_voucher_recognition` and `uq_wht_event_payment_recognition` to prevent duplicate withholding.
  4. Enforced rule effective-date matching strictly against **`withholding_recognition_date`** via `trg_wht_events_insert_guard` (proving a March-dated invoice credited on `2026-04-02` resolves `IT_ACT_2025` and rejects `IT_ACT_1961`).
  5. Added `payments.withholding_tax_money_scaled` and explicit advance-payment/receipt GL posting entries in `accounting-and-fifo-spec.md §3.5`.
- **Files Changed:** `docs/accounting/tax-and-statutory-spec.md`, `docs/accounting/accounting-and-fifo-spec.md`, `docs/accounting/numeric-and-rounding-spec.md`, `docs/database/company-schema.sql`, `docs/testing/authoritative-test-fixtures.md`.
- **Verification Evidence:** Transient `:memory:` SQLite test `TAX-01-02-WHT-SQL` **PASSED** — verified trigger-kind `CHECK`, `2026-04-02` regime cutover rejecting `IT_ACT_1961` and accepting `IT_ACT_2025` despite `document_date = 2026-03-28`, duplicate recognition prevention, and posted event immutability.
- **Remaining Limitation:** C# withholding engine implementation (M2/M4) and CA sign-off on unresolved statutory interpretations `UQ-TAX-01`–`06`.

---

## 9. Finding `TAX-02` — Structured Withholding Rule Model

- **Original Problem:** `withholding_tax_rates` stored payer/payee/PAN eligibility inside an unstructured `eligibility_conditions_json` blob, lacked `table_item_ref`, `trigger_event_type`, `threshold_type`, `threshold_aggregation_period`, `surcharge_applicable`, `cess_applicable`, `rounding_method`, `source_url`, and `review_status`, and lacked triggers protecting referenced rules from retroactive mutation.
- **Root Cause:** Early schema prioritized minimal column count over typed statutory rule evaluation and historical rule freeze.
- **Exact Correction:**
  1. Replaced `withholding_tax_rates` with **`withholding_tax_rules`** containing typed columns for regime, section, `table_item_ref`, payer/payee eligibility, `pan_condition`, `trigger_event_type`, threshold type & period, calculation base, rate, surcharge/cess flags, rounding method, `source_url`, `source_reference`, `rule_version`, and `review_status` (defaulting to `'PendingProfessionalReview'`).
  2. Added structured `entity_type`, `prior_fy_turnover_band`, and `tan` on `company_profile`, and `entity_type`, `residency_status`, and `pan_status` (`Valid`/`Missing`/`Inoperative`/`Unverified`) on `parties`.
  3. Added `trg_wht_rules_immutable_if_referenced_update` and `trg_wht_rules_no_delete_if_referenced` preventing retroactive rate/threshold/trigger edits while allowing non-destructive closing of `effective_to` and `is_active = 0`.
  4. Prohibited shipping unapproved production tax rates (`TAX-RULE-05`).
- **Files Changed:** `docs/database/company-schema.sql`, `docs/accounting/tax-and-statutory-spec.md`, `docs/testing/authoritative-test-fixtures.md`.
- **Verification Evidence:** Transient `:memory:` SQLite test `TAX-01-02-WHT-SQL` **PASSED** — verified retroactive rate mutation rejection (`WHT_RULE_IMMUTABLE`), allowed `effective_to` closure, and TDS/TCS trigger enum `CHECK`.
- **Remaining Limitation:** Production rule seeding remains blocked until CA review marks rules `ApprovedByCA`.

---

## 10. Backup & Restore Corrections

- **Original Problem:** Needed complete alignment with `DB-01` derived paths and `DB-03` journal transition guards, plus explicit handling of interrupted rollbacks, cleanup deletion failures, registry-vs-company DB disagreement, and duplicate concurrent operations.
- **Exact Correction:** Updated `docs/database/backup-and-restore-spec.md` (`BKP-SPEC-7.5.2`) retaining the exact recovery state machine (`Idle → Staged → Quiesced → LiveBackedUp → TargetReplaced → RegistryCommitted → CleanedUp`), explicitly disclaiming cross-DB/filesystem atomicity, adding `ManualRecoveryRequired` non-destructive preservation when target DB and registry disagree, and expanding fault-injection coverage from `BKP-FI-01`–`07` to **`BKP-FI-01`–`12`**.
- **Verification Evidence:** Journal transition guards (`BKP-FI-06`, `09`, `11`, `12` SQL layer) passed in `:memory:` SQLite; filesystem fault-injection tests remain `Designed` for Milestone 3.

---

## 11. New Regression Fixtures Added (`docs/testing/authoritative-test-fixtures.md`)

- **`DB-01` (`4` fixtures):** `TST-DB01-01`–`04` (canonical UUID v4, invalid IDs, traversal/mismatched/UNC paths, OS reparse-point containment).
- **`DB-02` (`9` fixtures):** `TST-DB02-01`–`09` (lot identity immutability, invalid lot insert, unauthorized `remaining_quantity` edit, valid FIFO consumption, over-consumption, multi-layer partial sales return, repeated & reversed sales returns, purchase return cap, cross-FY carryover consumption).
- **`DB-03` & Backup/Restore (`12` fixtures):** `BKP-FI-01`–`12` (added `BKP-FI-08` rollback retry, `BKP-FI-09` locked cleanup retry, `BKP-FI-10` registry/DB disagreement, `BKP-FI-11` concurrent op block, `BKP-FI-12` invalid state transition/identity edit block).
- **`TAX-01` & `TAX-02` (`9` fixtures):** `TST-TDS-SAL-01`, `TST-TDS-ADV-01`, `TST-TDS-CR-PART-01`, `TST-TDS-CUTOVER-01`, `TST-TDS-PAN-01`, `TST-TDS-THRESH-01`, `TST-TCS-HIST-206C1H`, `TST-TCS-394-01`, `TST-WHT-HIST-IMM`.

---

## 12. Static SQL Verification Results

- **`docs/database/registry-schema.sql`:** `3` tables, `6` triggers, `2` explicit indexes; zero `*` wildcards in ID/path checks; zero `float`/`REAL`/`_minor`/`_bps` columns.
- **`docs/database/company-schema.sql`:** `30` tables, `54` triggers, `23` explicit indexes (incl. `5` partial unique indexes); zero `payment_events`, zero `cheque_status`, zero `'Cheque'` modes, zero `'ChequeClear'`/`'ChequeBounce'` actions (`PO-1` clean); zero `float`/`REAL`/`_minor`/`_bps` columns; null-safe `date(col) IS col` on all `YYYY-MM-DD` columns.

---

## 13. Transient In-Memory (`:memory:`) SQLite Verification Results (Actually Executed)

Executed directly in memory via Python SQLite `3.45.3` (`sqlite3.connect(':memory:')`, **0 files created**, **0 persistent databases created**):

| Suite ID | Result | Observed Evidence |
|---|---|---|
| `REG-DDL-LOAD` | **PASS** | Loaded `registry-schema.sql`: `tables=3, triggers=6, indexes=2, integrity=ok, fk_violations=0` |
| `DB-01-REGISTRY` | **PASS** | Valid UUID v4 accepted; `8/8` invalid IDs, `8/8` invalid/mismatched/traversal paths, and `2/2` identity/path mutations rejected |
| `DB-03-WOP-FSM` | **PASS** | Verified Staged-only insert, single active op (`UNIQUE`), identity/hash freeze, full Restore FSM, skipped-state rejection, post-commit no-rollback, cleanup retry, terminal freeze, and `NO DELETE` |
| `CMP-DDL-LOAD` | **PASS** | Loaded `company-schema.sql`: `tables=30, triggers=54, indexes=23, integrity=ok, fk_violations=0`, `payment_events` absent |
| `CALENDAR-DATE-CHK` | **PASS** | Caught initial `date(col) = col` 3-valued `NULL` defect on `'2029-19-39'`; fixed to `date(col) IS col`; verified `'2029-02-29'` & `'2029-19-39'` rejected and leap date `'2028-02-29'` accepted |
| `DB-02-LOT-GUARDS` | **PASS** | Rejected pre-depleted lot insert, mismatched source cost, cost/original-qty/source mutation (`STOCK_LOT_IMMUTABLE`), and direct `remaining_quantity_scaled` edit (`STOCK_LOT_ALLOCATION_MISMATCH`) |
| `DB-02-FIFO-LIFECYCLE` | **PASS** | Verified 2-lot FIFO consumption, over-consumption rejection, partial + reversed (`ReversalConsume`) + repeated sales return + over-restoration rejection, cross-FY carryover consumption from Locked FY, and purchase-return remaining cap |
| `TAX-01-02-WHT-SQL` | **PASS** | Verified structured rule trigger `CHECK`, `2026-04-02` regime cutover rejecting `IT_ACT_1961` and accepting `IT_ACT_2025` for `document_date = 2026-03-28`, duplicate recognition block, referenced rule rate immutability (allowing `effective_to` close), and posted event immutability |
| `FINAL-PRAGMA` | **PASS** | Both `:memory:` DBs returned `PRAGMA integrity_check = ok` and `PRAGMA foreign_key_check = 0` |

**Limitation of In-Memory Validation:** Python's bundled SQLite `3.45.3` `:memory:` does not validate `Microsoft.Data.Sqlite`'s bundled `e_sqlite3`, WAL file locking on Windows NTFS, OS reparse-point checks, or C# application logic — all of which remain mandatory Milestone 3/4 tests.

---

## 14. Official Statutory Sources Consulted (Accessed `2026-12-12`)

Full legal provenance matrix is maintained in [tax-and-statutory-spec.md §7.1](../accounting/tax-and-statutory-spec.md):
- **Income Tax Department (`https://www.incometax.gov.in/`) & India Code (`https://www.indiacode.nic.in/`):** Income-tax Act, 1961 Sections `194C`, `194H`, `194I`, `194J`, `194Q`, `206C(1)`, `206C(1F)`, `206C(1G)`, `206C(1H)` (omitted eff. `2025-04-01` by Finance Act, 2025), `206AA`, `206CC`, `288B`; Income-tax Rules, 1962 Rules `30` & `37CA`; CBDT Circulars `23/2017` & `13/2021`; Income-tax Act, 2025 Sections `392`, `393`, `394`, `397` (eff. `2026-04-01`).
- **CBIC (`https://www.cbic.gov.in/`):** Notification No. 12/2024–Central Tax (B2CL threshold `₹1,00,000` eff. `2024-08-01`).
- **GST Portal (`https://www.gst.gov.in/`):** GSTN Phase-3 Table 12 Advisory (B2B/B2C HSN split eff. May 2025).

---

## 15. Unresolved Technical & Legal Questions

- **Technical (Blocking Later Milestones, NOT M1 start):**
  1. `ARCH-ENV-01`: Empirical `net10.0-windows` WPF + xUnit build under host `.NET SDK 11.0.100` (`NOT VERIFIED` until M1).
  2. File-backed `Microsoft.Data.Sqlite` (`e_sqlite3`) execution of `registry-schema.sql`, `company-schema.sql`, OS `WorkspacePathGuard` (`TST-DB01-04`), and filesystem `BKP-FI-01`–`12` (M3).
  3. Executable xUnit verification of all calculation, accounting, and FIFO fixtures (M2/M4).
- **Statutory / Legal (Blocking Production Seeding & M6b Client Release):**
  - `UQ-TAX-01` (advance-to-invoice GST variance adjustment), `UQ-TAX-02` (post-deposit credit-note TDS/TCS adjustment), `UQ-TAX-03` (late-booked March invoice cut-off across `2026-03-31`/`2026-04-01`), `UQ-TAX-04` (exact enacted IT Act 2025 no-PAN cap sub-clauses & inoperative-PAN rules), `UQ-TAX-05` (2026 Rules deposit due dates vs. Rules `30`/`37CA`), `UQ-TAX-06` (deduction-level vs. challan-level Sec `288B` rounding & current official GSTN GSTR-1 JSON schema version).

---

## 16. `PO-1` Through `PO-4` Consistency Verification

- **`PO-1` (Cheques deferred to v2):** **PASS** — `0` cheque tables, `0` cheque columns, `0` cheque modes/actions in `company-schema.sql`, `PAY-004` deferred, no `docs/deferred-v2/`.
- **`PO-2` (Cash & Bank Book only; Cash Flow deferred):** **PASS** — consistent across `ADR-001`, `v1-scope-and-delivery.md`, and milestones.
- **`PO-3` (TDS/TCS in v1 with CA review):** **PASS** — structured `withholding_tax_rules`, `withholding_events`, Net AR/AP settlement, and mandatory CA gate consistent across all docs.
- **`PO-4` (Legacy CSV/Vyapar migration excluded; Opening Balances/Stock supported):** **PASS** — zero migration tables/specs; manual Opening Balances & Opening Stock retained.

---

## 17. Clean-Room Boundary Compliance

- **PASS:** Zero files copied from `C:\REA-Workspace\Vyapar` (`businees-app` untouched); zero proprietary code, binaries, schemas, extracted bundles, credentials, or persistent DBs created.
- **Workspace Hygiene Observation:** An ignored untracked file `tempCodeRunnerFile.python` exists in `C:\LedgerDesk_repo\LedgerDesk` (excluded from Git by `.gitignore`, not created or touched during Phase 7.5.2; user may delete it manually).

---

## 18. Updated `G1`–`G9` Readiness Assessment

Full matrix in [v1-scope-and-delivery.md §4](../decisions/v1-scope-and-delivery.md):

| Gate | Domain | Documentation Readiness | Overall Readiness | Blocks |
|---|---|---|---|---|
| **G1** | Architecture | `READY` | **`READY WITH CONDITIONS`** | M1 exit (`net10.0-windows` build under SDK `11.0.100`, `ARCH-TEST-01..05`) |
| **G2** | Numeric Model | `READY` | **`READY WITH CONDITIONS`** | M2 exit (xUnit numeric + Net AR/AP tests) |
| **G3** | Database | `READY` | **`READY WITH CONDITIONS`** *(upgraded from `NOT READY` after `9/9` `:memory:` SQLite validation; still conditional on M3 file-backed/OS/fault-injection tests)* | M3 exit |
| **G4** | Accounting | `READY` | **`READY WITH CONDITIONS`** | M4 exit (SQLite + xUnit posting/reversal tests) |
| **G5** | FIFO Inventory | `READY` | **`READY WITH CONDITIONS`** | M4 exit (C# FIFO engine + SQLite integration) |
| **G6** | Tax & Statutory | `READY WITH CONDITIONS` | **`NOT READY`** *(for client release; `READY WITH CONDITIONS` for M1–M4 engineering)* | M6b / Client Release (CA sign-off on `UQ-TAX-01..06` + official GSTN Offline Tool) |
| **G7** | Testing | `READY` | **`READY WITH CONDITIONS`** | M1–M6 xUnit execution |
| **G8** | v1 Scope | `READY` | **`READY`** | None |
| **G9** | Delivery | `READY` | **`READY WITH CONDITIONS`** | M3 restore drill + M6b CA/GSTN & client sign-offs |

---

## 19. Git Status & Non-Mutation Confirmation

Verified at completion of Phase 7.5.2 (see final response for live `git status --short --branch` output):
- **No commit, push, branch change, tag, or remote modification occurred.**
- **No files in `C:\REA-Workspace\Vyapar` were modified.**

---

## 20. Final Recommendation for Phase 8

### Verdict: **`READY WITH CONDITIONS`**

The Phase 7.5.2 specification and SQL baseline are internally consistent, clean-room verified, reconciled with `PO-1`–`PO-4` and `ADR-002`, and validated `9/9 PASS` in transient `:memory:` SQLite `3.45.3`. The project is **ready for Product Owner review and authorization to begin Phase 8 Milestone 1 (Solution Foundation only)**, subject to the mandatory execution gates in M1 (`net10.0-windows` build under SDK `11.0.100` + `ARCH-TEST-01..05`), M3 (file-backed `Microsoft.Data.Sqlite` + OS `WorkspacePathGuard` + `BKP-FI-01`–`12`), M4 (end-to-end accounting/FIFO/withholding integration tests), and M6b (CA sign-off on `UQ-TAX-01`–`06` + official GSTN Offline Tool validation prior to any client release).

**Stopped here — Phase 8 implementation has NOT started.**

