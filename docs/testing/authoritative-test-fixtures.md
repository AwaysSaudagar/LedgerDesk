# LedgerDesk — Authoritative Test Fixtures & Regression Catalog (Phase 7.5.2 Baseline)

**Document ID:** `TEST-SPEC-7.5.2`  
**Gate Coverage:** `G7` (Deterministic Test Fixtures)  
**Status:** Authoritative Regression Baseline — Incorporates `DB-01`, `DB-02`, `DB-03`, `TAX-01`, `TAX-02`, `BKP-FI-01`–`12`, and `ADR-001` (`PO-1`–`PO-4`)  
**Related Documents:** [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md), [accounting-and-fifo-spec.md](../accounting/accounting-and-fifo-spec.md), [tax-and-statutory-spec.md](../accounting/tax-and-statutory-spec.md), [registry-schema.sql](../database/registry-schema.sql), [company-schema.sql](../database/company-schema.sql), [backup-and-restore-spec.md](../database/backup-and-restore-spec.md)

---

## 1. Execution Status Legend (Strict Honesty Policy)

No fixture is marked `Passed` unless it was actually executed and observed:
- **`Designed`** — Authored and algebraically checked on paper; not yet executed in code or SQLite.
- **`Executed (In-Memory SQLite)` / `Passed (SQLite :memory:)`** — SQL constraint/trigger behavior executed and observed against transient Python SQLite `3.45.3` `:memory:` during Phase 7.5.2; still requires full C#/xUnit/file-backed SQLite execution in M2–M4.
- **`Executed (Python Math)`** — Arithmetic independently verified in Python decimal during Phase 7.5; not yet executed in xUnit or against SQLite.
- **`Passed` / `Failed` / `Blocked`** — Reserved for actual observed execution results.

---

## 2. Core Accounting, Tax & FIFO Regression Fixtures (`TST-PUR-01`–`TST-STK-RET-02`)

### 2.1 Core Verified Calculation Set (`Executed (Python Math)` in Phase 7.5; `Designed` for xUnit/SQLite)
1. **`TST-PUR-01` (Capitalized Freight Purchase):** 20 × ₹110, 5% disc (`₹110`), Taxable `₹2,090`, IGST 18% `₹376.20`, Freight `₹100` + IGST `₹18`, RO `-₹0.20` → `grand_total = net_party_amount = ₹2,584.00`, Inventory `₹2,190.00`, FIFO lot unit cost **`₹109.50`**, JE `Dr = Cr = ₹2,584.20`.
2. **`TST-PUR-01B` (Expensed Freight Purchase):** Same inputs with `cost_treatment = 'Expense'` → Inventory `₹2,090.00` (**`₹104.50/unit`**), Freight-In Expense `₹100.00`, JE `Dr = Cr = ₹2,584.20`.
3. **`TST-SAL-01` (Intra-State Sale + Cess + RO):** 15 × ₹150, 10% disc, Taxable `₹2,025`, CGST `₹182.25`, SGST `₹182.25`, Cess `₹30`, RO `+₹0.50` → `grand_total = net_party_amount = ₹2,420.00`.
4. **`TST-SAL-02` (Tax-Inclusive Sale):** 2 × ₹1,180 incl, 18% GST, 10% disc on exclusive base (`₹2,000` → `₹1,800` + `₹324`) → **`₹2,124.00`**.
5. **`TST-RET-01` (Sales Return):** 3 × ₹150, 10% disc, Taxable `₹405`, CGST `₹36.45`, SGST `₹36.45`, Cess `₹6`, RO `+₹0.10` → **`₹484.00`**.
6. **`TST-RET-02` (Purchase Return):** 2 × ₹110, 5% disc, Taxable `₹209`, IGST `₹37.62`, RO `+₹0.38` → **`₹247.00`**.
7. **`TST-BAL-01` & `TST-BAL-01B` (Party Balances):** Alpha `+2,420 - 1,000 - 20 - 484 = ₹916.00 Dr`; Beta `-2,584 + 1,584 + 247 = ₹753.00 Cr`. Separate advance fixture `TST-BAL-01B`: Alpha receipt `₹2,000 + ₹20` → **`₹84.00 Cr` Advance**.
8. **`TST-STK-01` (FIFO Full Trace):** Open `10 @ ₹600` + Pur `20 @ ₹104.50` − Sale `15` (COGS `₹6,522.50`) + Sales Return `3` (from Lot 2, `₹313.50`) − Pur Return `2` − Adj `1` → Closing **`15 @ ₹104.50 = ₹1,567.50`**, Trial Balance `₹26,279.70`, Balance Sheet `Assets ₹7,256.08` (`0` ticks diff).

### 2.2 Accounting Extension Fixtures (`Designed` — Pending M2/M4 Execution)
- **`TST-PAYOUT-WO-01` (Payment-Out with Write-Off — Patch 1A):** Against AP `₹1,000.00`: Cash `₹975.00`, Discount `₹20.00`, Write-Off `₹5.00` → `Dr AP 1,000.00 == Cr Bank 975.00 + Cr Settlement Discount Received 20.00 + Cr Write-Off / Round-Off Gain 5.00`; voucher `Paid` (`balance = 0`).
- **`TST-RCM-PUR-01` (RCM Purchase — Eligible ITC):** Taxable `₹5,000`, RCM IGST 18% `₹900`, `is_reverse_charge = 1`, `EligibleInputs` → `grand_total = ₹5,900`, **`net_party_amount = ₹5,000`**. JE: `Dr Inventory 5,000 + Dr Input IGST (RCM) 900 == Cr AP 5,000 + Cr Output RCM IGST Liability 900`. Payment of `₹5,000` marks voucher `Paid`.
- **`TST-RCM-PUR-02` (RCM Purchase — Ineligible Sec 17(5)):** Same inputs, `Ineligible17_5` → `Dr Inventory/Expense 5,900 == Cr AP 5,000 + Cr Output RCM IGST Liability 900`; `net_party_amount = ₹5,000`.

---

## 3. `DB-01` — Registry Identity & Path Containment Fixtures

| Fixture ID | Scenario | Initial DB State | Operation | Expected Result | DB Integrity / OS Behavior | Spec Ref | Current Status |
|---|---|---|---|---|---|---|---|
| **`TST-DB01-01`** | Valid canonical UUID v4 & derived path | Empty `registry.db` | Insert `company_id = '550e8400-e29b-41d4-a716-446655440000'`, `database_path = 'Companies/550e8400-e29b-41d4-a716-446655440000/company.db'` | Succeeds; canonical path resolves inside `<WorkspaceRoot>\Companies\` | `CHECK` passes; `PRAGMA integrity_check = ok` | `DB-REG-7.5.2`, `BKP-SPEC-7.5.2 §2` | **Passed (SQLite `:memory:`)**; `Designed` for OS guard |
| **`TST-DB01-02`** | Invalid company IDs (`a/../../evil`, uppercase UUID, non-v4 UUID, wrong variant, bad hex `g`, trailing space, `*` wildcard) | Empty `registry.db` | Insert each malformed ID into `companies.company_id` and `workspace_operations_log.target_company_id` | All rejected | SQLite `CHECK constraint failed` (per-char 36-char `GLOB`) | `DB-REG-7.5.2` | **Passed (SQLite `:memory:`, 8/8 rejected)** |
| **`TST-DB01-03`** | Untrusted/mismatched/traversal DB paths (`..`, `C:\`, `\\server\`, interior `\`, leading `/`, nested subdir, `?x=1`, mismatched `company_id`) | Valid company `cid1` exists | Insert or update `companies` with any non-derived path or mutate `company_id`/`database_path` | All rejected | SQLite `CHECK` (insert) & `COMPANY_IDENTITY_IMMUTABLE` (update) | `DB-REG-7.5.2`, `BKP-SPEC-7.5.2 §2` | **Passed (SQLite `:memory:`, 8/8 + mutation rejected)** |
| **`TST-DB01-04`** | OS NTFS junction/reparse-point & cross-volume staging escape | Workspace on `C:\Data\LedgerDesk\`; NTFS junction at `Companies\<id>` pointing to `C:\Outside` | Attempt open, backup, or restore via `WorkspacePathGuard` | Rejected before opening SQLite or moving files | App throws `UnsafeWorkspacePathException`; zero I/O outside workspace | `BKP-SPEC-7.5.2 §2.3`, `ARCH-SPEC-7.5.2 §5.2` | **`Designed`** (Requires Windows M3 integration test) |

---

## 4. `DB-02` — Stock Lot & FIFO Protection Fixtures

| Fixture ID | Scenario | Initial DB State | Operation | Expected Result | Ledger / DB Integrity Behavior | Spec Ref | Current Status |
|---|---|---|---|---|---|---|---|
| **`TST-DB02-01`** | Attempted modification of lot `unit_cost_money_scaled`, `original_quantity_scaled`, `source_movement_id`, `item_id`, or `received_at` | Active Lot #2 (`20 @ ₹104.50`) | `UPDATE stock_lots SET unit_cost_money_scaled = 1` (and each immutable field) | Rejected; lot unchanged | Trigger aborts: `STOCK_LOT_IMMUTABLE` | `DB-CMP-7.5.2`, `ACCT-FIFO-SPEC-7.5.2 §4.2` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-02`** | Invalid lot insertion (pre-depleted `remaining < original`, mismatched cost vs. source movement, or outbound movement) | Opening movement `10 @ ₹600` | Insert `stock_lots` with `remaining = 5` or `unit_cost = 500` | Rejected | Trigger aborts: `STOCK_LOT_INIT_MISMATCH` / `STOCK_LOT_INVALID_SOURCE` | `DB-CMP-7.5.2` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-03`** | Unauthorized direct `UPDATE stock_lots SET remaining_quantity_scaled = ...` without allocation | Lot #2 (`orig=20, rem=20`, 0 allocations) | Direct `UPDATE stock_lots SET remaining_quantity_scaled = 15` | Rejected | Trigger aborts: `STOCK_LOT_ALLOCATION_MISMATCH` | `DB-CMP-7.5.2` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-04`** | Valid FIFO consumption across 2 lots & exact reconciliation | Lot #1 (`10 @ ₹600`), Lot #2 (`20 @ ₹104.50`) | Sale of `15` units → insert `Consumption` (`10` Lot 1, `5` Lot 2) then update `remaining` (`0`, `15`) | Succeeds; COGS = `₹6,522.50` (`Dr COGS / Cr Inventory`) | Algebraic sum matches exact `remaining_quantity_scaled` | `ACCT-FIFO-SPEC-7.5.2 §4.3` | **Passed (SQLite `:memory:`)**; `Designed` for GL+xUnit |
| **`TST-DB02-05`** | Over-consumption exceeding lot remaining | Lot #1 (`rem = 10`) | Insert `Consumption` of `11` units on Lot #1 | Rejected; zero mutation | Trigger aborts: `STOCK_OVER_CONSUMPTION` | `DB-CMP-7.5.2` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-06`** | Multi-layer partial Sales Return (`lot_allocation_id DESC`) | After `TST-DB02-04` (`alloc#1: 10@600`, `alloc#2: 5@104.50`) | Linked Sales Return of `7` units | Restores `5@104.50` (`alloc#2`) + `2@600` (`alloc#1`) = **`₹1,722.50`** (`Dr Inventory / Cr COGS`) | Lot 1 `rem=2`, Lot 2 `rem=20`; `SalesReturnRestore` rows linked via `reference_allocation_id` | `ACCT-FIFO-SPEC-7.5.2 §4.4` | **`Designed`** (App ordering + GL in M2/M4) |
| **`TST-DB02-07`** | Repeated & reversed Sales Returns + over-return cap | After `TST-DB02-04` (`alloc#2: 5@104.50`) | Return `3` (`SalesReturnRestore`), reverse that return (`ReversalConsume` `-3`), return full `5`, then attempt extra `1` | First 3 steps succeed; extra `1` rejected | `STOCK_OVER_RESTORATION` / `STOCK_RETURN_EXCEEDS_CONSUMED`; net remaining exact | `DB-CMP-7.5.2`, `ACCT-FIFO-SPEC-7.5.2 §4.4` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-08`** | Purchase Return exceeding original lot remaining | Lot #2 (`rem = 18`) | Attempt `PurchaseReturnReverse` of `19` units | Rejected | Trigger aborts: `STOCK_OVER_CONSUMPTION`; app throws `InsufficientOriginalLotException` | `DB-CMP-7.5.2`, `ACCT-FIFO-SPEC-7.5.2 §4.5` | **Passed (SQLite `:memory:`)** |
| **`TST-DB02-09`** | Cross-FY carryover lot consumption from prior Locked FY | Lot #2 created in `FY 2025-26` (now `Locked`); `FY 2026-27` is `Open` | Sale in `FY 2026-27` consumes `2` units from Lot #2 | Succeeds cleanly (new movement/allocation is in `Open` FY) | Lot #2 `rem` decrements cleanly; locked FY remains untouched | `ACCT-FIFO-SPEC-7.5.2 §4.2 #5` | **Passed (SQLite `:memory:`)** |

---

## 5. `DB-03` & Backup/Restore Fault-Injection Fixtures (`TST-DB03-*`, `BKP-FI-01`–`12`)

| Fixture ID | Scenario | Initial State | Operation | Expected Result & DB Behavior | Spec Ref | Current Status |
|---|---|---|---|---|---|---|
| **`BKP-FI-01`** | Crash after `Staged` | Live company DB + `Staged` journal row | Restart app (`WorkspaceRecoveryService`) | Deletes `.staging/<op_uuid>/`, marks `RolledBack`; live DB intact | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-02`** | Crash after `LiveBackedUp` | Target dir empty; `.pre-restore` holds live DB | Restart app | Enters `RollbackInProgress`, restores `.pre-restore` → target, verifies integrity, marks `RolledBack` | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-03`** | Crash after `TargetReplaced` (before `RegistryCommitted`) | New DB in target; old `registry.db` | Restart app | Rolls back target from `.pre-restore`, marks `RolledBack`; registry & DB agree | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-04`** | Crash after `RegistryCommitted` (before cleanup) | Restored DB in target + `RegistryCommitted` in `registry.db` | Restart app | Rolls forward: verifies integrity, deletes `.pre-restore`/`.staging`, marks `Completed` | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-05`** | Locked handle on live `company.db-wal` during `Quiesced` | External file lock on `-wal` | Attempt restore | Aborts cleanly (`Quiesced -> Failed`) before moving `company.db` | `BKP-SPEC-7.5.2 §4.2` | **`Designed`** (M3) |
| **`BKP-FI-06`** | Restore deleted/new `company_id` not in `registry.db` | `companies` lacks `cid2` | Restore `.abak` for `cid2` | `Staged` inserts `company_id = NULL`, `target_company_id = cid2`; `RegistryCommitted` inserts `companies` & binds `company_id` | `DB-REG-7.5.2`, `BKP-SPEC-7.5.2 §4.2` | **Passed (SQLite `:memory:` SQL flow)**; `Designed` for FS M3 |
| **`BKP-FI-07`** | Corrupt SHA-256, Zip-Slip entry, or future `schemaVersion` | Valid live company | Attempt restore | Rejected in `Staged` before quiescing or touching live files | `BKP-SPEC-7.5.2 §2.3, §4.2` | **`Designed`** (M3) |
| **`BKP-FI-08`** | Crash *during* `RollbackInProgress` + second restart | `RollbackInProgress` row in `registry.db` | Second startup retry | Idempotently completes rollback from `.pre-restore`, marks `RolledBack` | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-09`** | Cleanup deletion fails after `RegistryCommitted` (locked `.pre-restore`) | `RegistryCommitted` + locked temp file | Startup cleanup attempt, then unlock & restart | Stays `RegistryCommitted` (`details_json` retry logged, live DB intact); next restart → `Completed` | `BKP-SPEC-7.5.2 §4.3` | **Passed (SQLite `:memory:` state transition)**; `Designed` for FS M3 |
| **`BKP-FI-10`** | Registry vs. Company DB disagreement (`RegistryCommitted` with corrupt/missing target DB, or manifest mismatch) | `RegistryCommitted` + corrupted target DB + valid `.pre-restore` | Startup recovery | Preserves `.pre-restore` (NEVER deletes only recoverable copy); marks `ManualRecoveryRequired` | `BKP-SPEC-7.5.2 §4.3` | **`Designed`** (M3) |
| **`BKP-FI-11`** | Duplicate concurrent active restore/backup on same `target_company_id` | Active `Staged` op for `cid2` | Insert second active op for `cid2` | Rejected by `uq_workspace_ops_single_active_per_company` (`UNIQUE`) | `DB-REG-7.5.2` | **Passed (SQLite `:memory:`)** |
| **`BKP-FI-12`** | Invalid/skipped state transitions, post-commit rollback, or mutating immutable journal fields | `Restore` op at `Staged`, `LiveBackedUp`, `RegistryCommitted`, `Completed` | Try `Staged->Completed`, `LiveBackedUp->RegistryCommitted`, `RegistryCommitted->RolledBack`, `Completed->Failed`, edit `archive_sha256`, `DELETE` | Every unauthorized transition/mutation/delete rejected by triggers | `DB-REG-7.5.2` | **Passed (SQLite `:memory:`)** |

---

## 6. `TAX-01` & `TAX-02` — Statutory Event-Date & Structured Withholding Fixtures

| Fixture ID | Scenario | Initial State | Operation | Expected Result & Ledger Impact | DB Integrity Behavior | Spec Ref | Current Status |
|---|---|---|---|---|---|---|---|
| **`TST-TDS-SAL-01`** | Sales invoice with customer TDS + Net AR settlement | Valid PAN customer; taxable `₹10,000`, GST 18% (`₹1,800`), TDS 2% (`₹200`) | Post Sale + receive `₹11,600` | `grand_total = ₹11,800`, **`net_party_amount = ₹11,600`**. JE: `Dr AR 11,600 + Dr TDS Recv 200 == Cr Sales 10,000 + Cr CGST 900 + Cr SGST 900`. Receipt of `₹11,600` marks `Paid` (`balance = 0`). | `withholding_events` Posted; `cached_balance = 0` | `TAX-SPEC-7.5.2 §4`, `NUM-SPEC-7.5.2 §5` | **`Designed`** (M2/M4) |
| **`TST-TDS-ADV-01`** | Advance payment (`2026-03-30`) followed by invoice credit (`2026-04-05`) across regime boundary | Active `IT_ACT_1961` rule (`<= 2026-03-31`) & `IT_ACT_2025` rule (`>= 2026-04-01`) | (1) Pay `₹40,000` gross advance on `2026-03-30`; (2) Credit invoice `₹1,00,000` taxable + `₹18,000` GST on `2026-04-05` & link advance | (1) Advance triggers `IT_ACT_1961` on `withholding_recognition_date = 2026-03-30` (`WholeAdvancePayment`, `deposit_due_date = 2026-04-30` per Rule 30 March). (2) Invoice triggers `IT_ACT_2025` on `2026-04-05` **only on incremental base `₹60,000`** (`already_withheld_base = ₹40,000`); zero duplicate TDS! | Two distinct `withholding_events` (one `AdvancePayment`, one `VoucherCredit`), each verified against regime effective dates | `TAX-SPEC-7.5.2 §4.2` | **`Designed`** (M2/M4; subject to `UQ-TAX-01` CA review) |
| **`TST-TDS-CR-PART-01`** | Invoice credited first, followed by 2 partial payments | Open supplier invoice credited `2026-05-10` with TDS recognized in full | Pay `₹50,000` on `2026-05-20`, pay balance on `2026-06-05` | Full TDS recognized ONCE on `2026-05-10` (`deposit_due_date = 2026-06-07`); both partial payments recognize **`₹0` additional TDS** | `uq_wht_event_voucher_recognition` blocks duplicate recognition | `TAX-SPEC-7.5.2 §4.2 #3` | **`Designed`** (M4) |
| **`TST-TDS-CUTOVER-01`** | March invoice (`doc = 2026-03-28`) credited in April (`2026-04-02`) | `IT_ACT_1961` (`to 2026-03-31`) & `IT_ACT_2025` (`from 2026-04-01`) rules | Create `withholding_events` with `document_date = 2026-03-28`, `withholding_recognition_date = 2026-04-02` | Attempting `IT_ACT_1961` rule **rejected** (`WHT_RULE_EFFECTIVE_DATE_MISMATCH`); `IT_ACT_2025` rule accepted (`deposit_due_date = 2026-05-07`) | Enforced at DB level by `trg_wht_events_insert_guard` | `DB-CMP-7.5.2`, `TAX-SPEC-7.5.2 §4.2 #5` | **Passed (SQLite `:memory:`)**; `Designed` for C# service (`UQ-TAX-03` CA check) |
| **`TST-TDS-PAN-01`** | Payee with `pan_status = 'Missing'` or `'Inoperative'` | Valid-PAN rule (2%) & `PanMissingOrInoperative` rule (20%) | Post contractor voucher for vendor with `pan_status = 'Missing'` | Selects `PanMissingOrInoperative` rule (20%), snapshots `pan_condition_snapshot = 'PanMissingOrInoperative'` | Structured rule resolution; no free-text parsing | `TAX-SPEC-7.5.2 §5` | **`Designed`** (M2/M4; `UQ-TAX-04` CA check) |
| **`TST-TDS-THRESH-01`** | Single-transaction vs. Annual Aggregate FY threshold crossing | `single = ₹30,000`, `aggregate = ₹1,00,000` (`FinancialYear`) | Post 4 invoices of `₹28,000` each in same FY (`₹28k`, `₹56k`, `₹84k`, `₹1,12k`) | First 3 invoices: `₹0` TDS; 4th invoice crosses `₹1,00,000` FY aggregate → triggers TDS per rule's `calculation_base` | Verified against `withholding_events` FY aggregation index | `TAX-SPEC-7.5.2 §5` | **`Designed`** (M2/M4) |
| **`TST-TCS-HIST-206C1H`** | Historical `206C(1H)` (`ReceiptOnly`, `effective_to = 2025-03-31`) disabled from `2025-04-01` | Rule `effective_to = '2025-03-31'` | Receipt `₹11,800` on `2025-02-15` vs. receipt on `2025-04-05` | `2025-02-15` recognizes `₹11.80` TCS (`ReceiptOnly`); `2025-04-05` rejects applying `206C(1H)` per Finance Act 2025 omission | `WHT_RULE_EFFECTIVE_DATE_MISMATCH` blocks post-`2025-03-31` use | `TAX-SPEC-7.5.2 §4.3` | **`Designed`** (M2/M4) |
| **`TST-TCS-394-01`** | Active TCS trigger distinction (`DebitOrReceiptEarlier` vs. `ReceiptOnly`) under `IT_ACT_2025` Sec `394(1)` | (A) Scrap rule (`DebitOrReceiptEarlier`); (B) Motor vehicle rule (`ReceiptOnly`) | Raise invoice on `2026-04-10`; receive 50% on `2026-04-15` & 50% on `2026-05-05` | (A) Scrap recognizes 100% TCS on invoice debit `2026-04-10` (due `2026-05-07`); receipts add `₹0`. (B) Motor vehicle recognizes `₹0` on invoice, 50% TCS on `2026-04-15` (due `2026-05-07`) and 50% on `2026-05-05` (due `2026-06-07`). | Enforced by rule `trigger_event_type` + `withholding_events` | `TAX-SPEC-7.5.2 §4.3` | **`Designed`** (M2/M4) |
| **`TST-WHT-HIST-IMM`** | Historical rule immutability once referenced by posted event | Posted `withholding_events` referencing `r2025` | Attempt `UPDATE withholding_tax_rules SET rate_percentage_scaled = 50000` vs. closing `effective_to = '2027-03-31'` | Rate edit **rejected** (`WHT_RULE_IMMUTABLE`); closing `effective_to` + `is_active = 0` **allowed**; posted event retains exact original snapshot | Enforced by `trg_wht_rules_immutable_if_referenced_update` & `trg_wht_events_update_guard` | `DB-CMP-7.5.2`, `TAX-SPEC-7.5.2 §5` | **Passed (SQLite `:memory:`)** |

---

## 7. Deferred & Standard Catalog Items

- **`PAY-004` (Cheque bounce lifecycle):** **DEFERRED TO v2** per [ADR-001 `PO-1`](../decisions/ADR-001-v1-scope-and-po-decisions.md).
- **`ARCH-TEST-01..05`**, **`DB-001..003`**, **`JRN-001..004`**, **`PAY-001..003`**, **`STK-001..004`**, **`TAX-001..002`**, **`FY-001..002`**, **`CMP-001`**, **`RPT-001..002`:** All remain mandatory automated xUnit verification gates across Milestones 1–4 (`Designed` until implemented in Phase 8).
