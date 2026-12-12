> [!NOTE]
> **Historical Preflight Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 prior to creating the clean LedgerDesk repository and establishing the Phase 7.5.1 documentation baseline. Raw IDE tool-call preamble lines (original lines 1–27) were stripped during migration. This report does **NOT** constitute current Phase 8 approval.
# LedgerDesk — Phase 8 Preflight: Read-Only Repository & Environment Audit

> **Read-Only Compliance Confirmation:** Zero files were created, modified, renamed, moved, or deleted; zero Git mutations, SDK installs, migrations, or script executions were performed. Neither Python audit script was executed.

---

## A. Workspace Identification

> [!CAUTION]
> **ACTIVE WORKSPACE MISMATCH DETECTED (Blocking M1):**
> The currently open Antigravity workspace is **`C:\Users\ADDU\source\repos\WinFormsApp1`**, which is **NOT** a Git repository and does **NOT** contain the expected specification folders.
>
> The expected Git repository (`https://github.com/AwaysSaudagar/businees-app`) exists separately on disk at **`C:\REA-Workspace\Vyapar`**. Per preflight rules, nothing was cloned, fetched, pulled, switched, or modified; all read-only artifact inspections below were performed against `C:\REA-Workspace\Vyapar`.

| Property | Currently Open Workspace | Expected Git Repository (On Disk) |
|---|---|---|
| **Path** | `C:\Users\ADDU\source\repos\WinFormsApp1` | `C:\REA-Workspace\Vyapar` |
| **Git Repository Root** | *None* (`fatal: not a git repository`) | `C:/REA-Workspace/Vyapar` |
| **Current Branch** | *N/A* | `main` |
| **Latest Commit Hash** | *N/A* | `112fbfc33aea7d28f1285955c86dd4333c069084` (msg: `.`, 92 files) |
| **Git Remote (`origin`)** | *N/A* | `https://github.com/AwaysSaudagar/businees-app.git` (fetch & push) |
| **`git status --short`** | *N/A* | `?? tempCodeRunnerFile.python` (1 untracked stray file) |
| **Top-Level Contents** | `.vs/`, `WinFormsApp1/`, `WinFormsApp1.slnx` | `.git/`, `deliverables/`, `extracted-db-4/`, `extracted-phase5/`, `extracted-phase6/`, `extracted-phase7/`, `extracted-phase7-util/`, `extracted-schema-2/`, `phase5/`, `phase6/`, `phase7/`, `phase7.5/`, `phase7.5-audit/`, `*-evidence.json`, `dbmanager-*.{json,txt}`, `tempCodeRunnerFile.python` |

**Clean-Room / Repository Hygiene Finding:**
Commit `112fbfc` in `C:\REA-Workspace\Vyapar` committed **extracted proprietary third-party Vyapar `.bundle.js` files** (`extracted-*`), `deliverables/vyapar-schema.sql`, `*-evidence.json`, and temporary binary SQLite files (`phase6/sandbox-static-test.db`, `phase7.5-audit/test-results/tmp_*.db`) into `businees-app.git`. Clean-room LedgerDesk production source code (`LedgerDesk.sln`) should **not** be commingled with extracted proprietary third-party bundles in the same repository.

---

## B. Artifact Inventory

**In the currently open workspace (`C:\Users\ADDU\source\repos\WinFormsApp1`):** All expected specification folders (`phase7/`, `phase7.5/`, `phase7.5-audit/`) are **MISSING**. Only the experimental WinForms project ([WinFormsApp1.csproj](file:///C:/Users/ADDU/source/repos/WinFormsApp1/WinFormsApp1/WinFormsApp1.csproj), targeting `net10.0-windows` with `UseWindowsForms=true`) exists.

**In the repository (`C:\REA-Workspace\Vyapar`):** All 24 expected specification, audit, correction, and test files plus `phase7/` (`12` files) are **PRESENT**:

| Category | Status | Exact Paths |
|---|---|---|
| **Phase 7 Historical** | **PRESENT** (`12` files) | `C:\REA-Workspace\Vyapar\phase7\` |
| **Original Phase 7.5 Specs** | **PRESENT** (`6/6`) | [phase7.5-master-specification.md](file:///C:/REA-Workspace/Vyapar/phase7.5/phase7.5-master-specification.md), [numeric-and-rounding-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/numeric-and-rounding-spec.md), [revised-sqlite-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5/revised-sqlite-schema.sql), [accounting-and-fifo-posting-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/accounting-and-fifo-posting-spec.md), [authoritative-test-fixtures.md](file:///C:/REA-Workspace/Vyapar/phase7.5/authoritative-test-fixtures.md), [v1-scope-and-readiness-gates.md](file:///C:/REA-Workspace/Vyapar/phase7.5/v1-scope-and-readiness-gates.md) |
| **Audit Reports** | **PRESENT** (`10/10`) | [00-executive-audit-report.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/00-executive-audit-report.md) through [09-correction-register.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/09-correction-register.md) |
| **Proposed Corrections** | **PRESENT** (`4/4`) | [spec-correction-patches.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/spec-correction-patches.md), [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql), [registry-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/registry-schema.sql), [optional-cheque-events-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/optional-cheque-events-schema.sql) |
| **Test Evidence** | **PRESENT** (`4/4`) | [audit-suite-report.txt](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/audit-suite-report.txt), [proposed-corrections-verification.txt](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/proposed-corrections-verification.txt), [audit_sqlite_and_accounting.py](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/audit_sqlite_and_accounting.py), [verify_proposed_corrections.py](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/verify_proposed_corrections.py) |
| **Root Build / Solution Files** | **MISSING** (`0` present) | Expected at repo root before/during M1: `.gitignore`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `NuGet.config`, `README.md`, `LedgerDesk.sln` (none exist yet — expected pre-M1). |

---

## C. Environment Verification

Executed non-mutating commands (`where.exe dotnet`, `dotnet --version`, `dotnet --list-sdks`, `dotnet --list-runtimes`, `dotnet --info`, and listing `C:\Program Files\dotnet\packs`):

| Check | Observed Value |
|---|---|
| `where.exe dotnet` | `C:\Program Files\dotnet\dotnet.exe` (x86 host also registered under `Program Files (x86)\dotnet`) |
| `dotnet --version` / Installed SDKs | **`11.0.100`** (`Commit: 297acf930f`, `MSBuild 18.12.2-1.26529.118+297acf930`, `RID: win-x64`, Windows `10.0.19045`). **No `10.0.x` SDK is installed.** |
| Installed Runtimes | `Microsoft.AspNetCore.App` (`10.0.15`, `11.0.0`), `Microsoft.NETCore.App` (`10.0.15`, `11.0.0`), **`Microsoft.WindowsDesktop.App` (`10.0.15`, `11.0.0`)** |
| Targeting / Reference Packs (`C:\Program Files\dotnet\packs`) | **`Microsoft.NETCore.App.Ref 10.0.15`** (and `11.0.0`), **`Microsoft.WindowsDesktop.App.Ref 10.0.15`** (and `11.0.0`), `Microsoft.AspNetCore.App.Ref 10.0.15`, `Microsoft.NETCore.App.Host.win-{x64,x86,arm64} 10.0.15`, `NETStandard.Library.Ref 2.1.0` |
| `global.json` | **Not found** in either `C:\REA-Workspace\Vyapar` or `C:\Users\ADDU\source\repos\WinFormsApp1` (no broken SDK pin exists). |
| **`net10.0-windows` Build Compatibility** | **NOT VERIFIED** *(Statically supported, empirically unverified)* — SDK `11.0.100` has the `10.0.15` WindowsDesktop targeting pack, app host, and shared runtime installed locally, which normally enables targeting `net10.0-windows` without a `10.0.x` SDK. Because read-only rules prohibit creating/building a WPF project, actual WPF XAML compilation, NuGet restore, and xUnit execution under SDK `11.0.100` remain **NOT VERIFIED**. **Minimum next step:** In M1 (once approved), scaffold a minimal `net10.0-windows` WPF + xUnit test build, verify `dotnet build` & `dotnet test` succeed cleanly without unexpected SDK 11 warnings, and decide whether to install the `.NET 10` LTS SDK or pin `11.0.100` in `global.json`. |

---

## D. Specification Reconciliation

Cross-referencing the original `phase7.5/` documents, `phase7.5-audit/` reports, `proposed-corrections/`, and Product Owner decisions `PO-1..PO-4` reveals **9 active contradictions**:

1. **Unmerged Baseline vs. Proposed Corrections:** None of `proposed-corrections/` have been promoted into `phase7.5/`. As a result, [v1-scope-and-readiness-gates.md](file:///C:/REA-Workspace/Vyapar/phase7.5/v1-scope-and-readiness-gates.md#L89-L99) still marks **all 9 gates `READY`**, while [08-readiness-gate-register.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/08-readiness-gate-register.md) marks `G3`, `G4`, `G5`, and `G8` **`NOT READY`**.
2. **Architecture Interface Ownership (`AUD-ARCH-02`):** [phase7.5-master-specification.md](file:///C:/REA-Workspace/Vyapar/phase7.5/phase7.5-master-specification.md#L59-L63) lists `Persistence` and `DataAccess` referencing only `Domain`, while §3.3 #3 states `Application` owns repository/UoW abstractions. This must be resolved cleanly before M1 by choosing **one**: place `IUnitOfWork` and repository abstractions in `LedgerDesk.Domain` (preserving `Persistence -> Domain`, `DataAccess -> Domain, Persistence`) OR explicitly allow `Persistence`/`DataAccess -> Application`.
3. **SQLite `SUM()` Overflow Description (`AUD-NUM-01`):** [numeric-and-rounding-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/numeric-and-rounding-spec.md#L39) states SQLite `SUM()` silently promotes to `REAL` on `Int64` overflow. Live testing ([audit-suite-report.txt](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/audit-suite-report.txt#L8)) proved `SUM()` actually throws `OperationalError: integer overflow`, while `TOTAL()` silently returns `REAL` and masks 1-tick imbalances.
4. **Original DDL vs. Corrected DDL:** [revised-sqlite-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5/revised-sqlite-schema.sql#L20-L34) still has `companies` commented out (`0` registry tables), `30` company tables (including `payment_events`), `10` triggers, and `19` indexes — whereas [registry-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/registry-schema.sql) (`3` tables) and [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql) (`29` tables, `30` triggers, `20` indexes) fix the reproduced audit defects.
5. **Accounting & FIFO Spec vs. Patches 1A–2B:** [accounting-and-fifo-posting-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/accounting-and-fifo-posting-spec.md) still omits the Payment-Out `Write-Off` Credit leg (§3.4, CRITICAL), leaves Sales TDS (§3.1) and Purchase RCM (§3.2) algebra unclosed, allows ambiguous "LIFO or user-selected" multi-layer Sales Returns (§4.4), and leaves an unresolved fork for partially consumed Purchase Return lots (§4.5). All five fixes remain unmerged in [spec-correction-patches.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/spec-correction-patches.md).
6. **Cheque Remnants Inside Proposed `company-schema.sql` vs. Approved `PO-1`:** Although `payment_events` was moved to [optional-cheque-events-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/optional-cheque-events-schema.sql), [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L516-L518) still contains `payments.cheque_status CHECK (cheque_status IN ('None', 'Open', 'Cleared', 'Bounced'))`, `'Cheque'` in `payment_mode`, and [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L719) still includes `'ChequeClear', 'ChequeBounce'` in `journal_entries.posting_action`. Similarly, [accounting-and-fifo-posting-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/accounting-and-fifo-posting-spec.md#L88-L90), [authoritative-test-fixtures.md](file:///C:/REA-Workspace/Vyapar/phase7.5/authoritative-test-fixtures.md#L108) (`PAY-004`), and [v1-scope-and-readiness-gates.md](file:///C:/REA-Workspace/Vyapar/phase7.5/v1-scope-and-readiness-gates.md#L16) still include cheque lifecycle items.
7. **Voucher `grand_total` vs. Net AR/AP Balance Under TDS & RCM (New Preflight Catch):** [numeric-and-rounding-spec.md](file:///C:/REA-Workspace/Vyapar/phase7.5/numeric-and-rounding-spec.md#L87) defines remaining voucher balance as $B = \text{grand\_total} - \sum(\text{alloc} + \text{disc} + \text{write\_off})$. However, under `spec-correction-patches.md` Patch 1B (Sales TDS Receivable) and Patch 1C (Purchase RCM & Purchase TDS Payable), the party receivable/payable posted to `AR`/`AP` is **NOT** equal to statutory `InvoiceGross` (`AR = InvoiceGross - tds`; `SupplierPayable = goods_taxable + freight_taxable + round_off - tds`, excluding RCM GST). `vouchers` currently has only `grand_total_money_scaled` — without an explicit `net_party_amount_money_scaled` (or canonical rule defining `cached_balance_money_scaled` against `net_party_amount`), settlement logic will misclassify TDS/RCM invoices as `Partial` forever.
8. **Scope & Safeguards Discrepancies:** [v1-scope-and-readiness-gates.md](file:///C:/REA-Workspace/Vyapar/phase7.5/v1-scope-and-readiness-gates.md#L70) Milestone 6 lists `"Cash Flow"` and `"Cheque workflow"` (contradicting §1.1 `"Cash/Bank Book"` and `PO-1`/`PO-2`), and §5 cites `"10 client delivery safeguards"` while §4 only lists `7`.
9. **Backup/Restore "Atomic" Wording:** Both [v1-scope-and-readiness-gates.md](file:///C:/REA-Workspace/Vyapar/phase7.5/v1-scope-and-readiness-gates.md#L48-L57) and [spec-correction-patches.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/spec-correction-patches.md#L54-L59) loosely call the two-DB backup/restore `"Atomic"` despite spanning two separate SQLite databases and NTFS filesystem renames.

---

## E. Product Owner Decision Implementation (`PO-1`–`PO-4`)

All four decisions are confirmed as binding v1 scope rules. Exact downstream impacts to apply before M1/M3:

| Decision | Approved Rule | Affected Schema | Affected Features / Code | Affected Milestones & Tests | Affected Reports |
|---|---|---|---|---|---|
| **PO-1** | **Cheque lifecycle deferred to v2** | Exclude `payment_events` (`29`-table v1 company DB); keep [optional-cheque-events-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/optional-cheque-events-schema.sql) strictly as a deferred v2 artifact. **Also clean** `payments.cheque_status` and `journal_entries.posting_action` (`'ChequeClear'`, `'ChequeBounce'`) out of v1 `company-schema.sql` (decide whether `'Cheque'` remains as a passive text label in `payment_mode` or is removed too). | Remove Undeposited Cheques / Issued / Cleared / Bounced workflows and UI screens from v1. | Remove `PAY-004` (cheque bounce) from M4 exit criteria (defer to v2); remove `"Cheque workflow"` from M6. | Remove cheque clearing/bounced registers from v1. |
| **PO-2** | **Cash & Bank Book only; formal Cash Flow Statement deferred** | No schema change (`accounts` + `journal_lines` + `bank_transfers` suffice). | Implement direct Cash & Bank Book ledger report only; do **not** implement AS-3 / Ind AS 7 Operating/Investing/Financing Cash Flow Statement. | Rename `"Cash Flow"` → `"Cash & Bank Book"` in M6. | Cash & Bank Book in v1; formal Cash Flow deferred to v2. |
| **PO-3** | **TDS/TCS included in v1 (subject to CA/GST practitioner review)** | Keep `withholding_tax_rates` (effective-dated Act, section, single/aggregate thresholds, calculation base, source reference, rule version) and `vouchers` TDS/TCS snapshot columns; **add** explicit net AR/AP settlement rule/column (see Section D #7). | Include effective-dated IT Act 1961 (`<= 2026-03-31`) & IT Act 2025 (`>= 2026-04-01`, Sec 392/393/394) engine + voucher UI. | Confirmed active in M2, M4 (`TAX-002`), M5/M6; add TDS/TCS settlement fixture to `G7`; mandatory CA sign-off before client release. | TDS/TCS summary register (marked subject to CA verification; no legal compliance claim). |
| **PO-4** | **Client CSV / Vyapar migration excluded from v1** | No migration/staging tables; keep `parties.opening_balance_money_scaled`, `items.opening_quantity_scaled`, `items.opening_unit_cost_money_scaled`, and Opening Balance GL posting. | Implement clean manual Opening Balances & Opening Stock entry only; **no** CSV importers or Vyapar DB converters in v1. | Explicitly mark data migration out-of-scope in M1–M6 and in the 10 client delivery safeguards (`§4`). | None (standard Opening Balance entries appear in Trial Balance / Balance Sheet). |

---

## F. Database and Accounting Integrity

### Confirmed Corrected Invariants (in `proposed-corrections/`)
- **Registry DB (`registry-schema.sql`):** Executable standalone DDL (`3` tables: `companies`, `schema_migrations`, `workspace_operations_log`); rejects leading `/`, `\`, `:`, `..`, and non-`Companies/%/company.db` paths.
- **Company DB (`company-schema.sql`):** `29` tables (excluding `payment_events`), `30` triggers, `20` explicit indexes, `PRAGMA foreign_keys = ON`, `WAL`, `synchronous = FULL`, `0` float/`_minor`/`_bps` columns.
- **Hardened DB Guards:** FY lock + FY date-range triggers on `INSERT` for all 5 operational tables (`vouchers`, `payments`, `bank_transfers`, `stock_adjustments`, `stock_movements`); `Draft`-only `INSERT` on `journal_entries`; `>= 2` lines + exact `SUM(Dr) == SUM(Cr)` check on `Draft -> Posted`; full 11-column immutability on `Posted -> Reversed`; `uq_journal_entries_source_action` on `(source_type, source_id, posting_action)`; `voucher_lines` and `stock_movements` immutability; `tax_rates` GST component-sum and zero-rate `CHECK`s; `audit_logs` append-only triggers.
- **Accounting & FIFO Patches (`spec-correction-patches.md`):** Payment-Out Write-Off Credit leg restored (Patch 1A); Sales TDS/TCS and Purchase RCM equations algebraically closed (Patch 1B/1C); multi-layer Sales Return locked to deterministic `lot_allocation_id DESC` (Patch 2A); Purchase Return strictly rejects `return_qty > original_lot.remaining_quantity_scaled` (Patch 2B); 11-step `BEGIN IMMEDIATE` posting + equal-and-opposite reversals verified mathematically to `0` ticks across all 9 authoritative fixtures.

### Remaining Residual Defects & Unverified Invariants (New Preflight Findings)

| # | Severity | Location | Exact Remaining Gap |
|---|---|---|---|
| 1 | **HIGH** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L851-L937) | **Missing `BEFORE UPDATE` immutability & FY-lock triggers** on `bank_transfers` and `stock_adjustments`, and **zero immutability triggers (`INSERT`/`UPDATE`/`DELETE`)** on `stock_adjustment_lines`, `voucher_charges`, and `voucher_tax_breakups` for Posted parent documents. A Posted bank transfer, stock adjustment, or voucher charge can still be edited in place! |
| 2 | **HIGH** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L575-L702) | **`payment_allocations` and `stock_lot_allocations` lack `BEFORE UPDATE` immutability triggers** (only `BEFORE DELETE` exists). An attacker/bug could mutate `allocated_money_scaled` or `total_cost_money_scaled` in place; `payment_allocations` also lacks an FY-lock check. |
| 3 | **HIGH** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L360-L404), [L531-L566](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L531-L566) | **Incomplete immutability on `vouchers` & `payments`:** (a) Direct `INSERT` with `status='Posted'` is not blocked (unlike `journal_entries`); (b) `trg_vouchers_fy_and_immutability_update` omits freezing `subtotal`, `discount_total`, `charges_total`, `is_reverse_charge`, `is_inter_state`, `party_gstin_snapshot`, `place_of_supply_code`, `original_voucher_id`; (c) `trg_payments_fy_and_immutability_update` omits freezing `discount_money_scaled`, `write_off_money_scaled`, `payment_mode`; (d) neither trigger checks `OLD.financial_year_id` against `Locked` FY (a Draft doc could theoretically be updated from a Locked FY to an Open FY). |
| 4 | **HIGH** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L344-L346) vs. Patch 1B/1C | **Net Party Amount vs. `grand_total_money_scaled` mismatch** for Sales TDS, Purchase TDS, and Purchase RCM vouchers (see Section D #7). |
| 5 | **MEDIUM** | [registry-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/registry-schema.sql#L25-L32) | **`database_path` `CHECK` edge cases:** SQLite `LIKE` is ASCII case-insensitive, and `NOT LIKE '\%'` only blocks a *leading* backslash — interior backslashes (`Companies/a\b/company.db`), extra path depth (`Companies/a/b/company.db`), empty segment (`Companies//company.db`), and NTFS junctions/symlinks are not blocked by SQL alone (tighten `CHECK` to `NOT LIKE '%\%' AND database_path GLOB 'Companies/[A-Za-z0-9_-]*/company.db'` + enforce canonical OS path & non-reparse-point check in `Persistence`). |
| 6 | **MEDIUM** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L69-L70) *(all date cols)* | **`GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'` accepts impossible calendar dates** (e.g., `'2025-19-39'`, `'2025-02-31'`). Add `date(col) = col` in `CHECK` (or strict `DateOnly` validation in Domain/Persistence). |
| 7 | **MEDIUM** | [company-schema.sql](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L516-L518), [L719](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/company-schema.sql#L719) | Residual v2 cheque columns/enums (`payments.cheque_status`, `journal_entries.posting_action` `'ChequeClear'/'ChequeBounce'`) remain despite `PO-1`. |
| 8 | **UNVERIFIED** | [verify_proposed_corrections.py](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/verify_proposed_corrections.py) | **Untested SQLite invariants:** The published `9/9` run did **not** test `FY_OVERLAP`, `JRN_MIN_LINES`, `JRN_UNBALANCED`, `journal_lines` mutation on Posted JE, `audit_logs` append-only triggers, `payment_allocations` invalid-voucher/no-delete triggers, `bank_transfers` same-account check, or SQLite-persisted execution of the 9 accounting/FIFO fixtures (the fixtures were only run in an in-memory Python `dict`). |

---

## G. Backup & Restore Risk Assessment

**Architectural Correction Required:** Two separate SQLite databases (`registry.db` + `Companies/<id>/company.db` with `-wal`/`-shm` sidecars) combined with NTFS file renames **cannot** be committed as a single atomic transaction. Any reference to *"Atomic Backup"* or *"Atomically replace + update registry"* must be replaced with an explicit **crash-recoverable state machine**.

### Deficiencies Found in Proposed Patch 3B ([spec-correction-patches.md](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/proposed-corrections/spec-correction-patches.md#L53-L60))
1. **FK Bug on Restoring Deleted/New Company:** `workspace_operations_log.company_id` has `REFERENCES companies(company_id)`. If restoring an archive whose `company_id` is not yet present in `registry.db`, writing `RestoreStart` with `company_id` fails with an FK violation! `RestoreStart` must allow `company_id = NULL` and persist `target_company_id`, `target_relative_path`, `staged_path`, and `backup_path` inside `details_json` (with an operation UUID).
2. **Cross-Volume Rename Hazard:** If staging uses `%TEMP%` on `C:` while the workspace lives on `D:`, `File.Move` degrades into a non-atomic copy+delete. Staging **must** reside on the same volume inside `<WorkspaceRoot>\.staging\<op_id>\`.
3. **Stale `-wal` / `-shm` Silent Corruption Hazard:** On Windows, closing a `SqliteConnection` leaves pooled handles alive unless `SqliteConnection.ClearPool(conn)` (or `Pooling=False` on maintenance connections) is called. Moving `company.db` while a stale `company.db-wal` remains on disk will silently replay stale WAL frames onto the restored DB and corrupt it. Live `company.db`, `-wal`, and `-shm` must be verified handle-free and moved together as a directory/bundle (after `PRAGMA wal_checkpoint(TRUNCATE)` if live DB is healthy).
4. **Cross-DB Backup Skew:** SQLite Online Backup (`SqliteConnection.BackupDatabase`) snapshots `company.db` consistently, **not** `company.db` + `registry.db` together. Backup must acquire an exclusive in-process workspace/company lock (plus an OS named mutex / lockfile across accidental dual launches) blocking all metadata and company writes while snapshotting `company.db` and reading the matching `companies` row.
5. **Missing Intermediate Recovery States:** Patch 3B jumps from `RestoreStart` (`Pending`) straight to `RestoreCommit`, without recording whether the live DB was already moved to `.pre-restore` or whether the staged DB was already moved into place — making startup recovery ambiguous if a crash happens mid-swap or during rollback itself.

### Required Crash-Recoverable State Machine (M3)

```text
Idle
  └─► Staged              (ZIP extracted on same volume; SHA-256 + integrity_check + fk_check + schemaVersion verified; journal row written)
        └─► Quiesced      (Exclusive workspace lock acquired; company connections closed + ClearPool; live DB checkpointed if openable)
              └─► LiveBackedUp    (Live company.db + -wal + -shm moved/verified absent from target into .pre-restore/<op_id>/)
                    └─► TargetReplaced    (Staged company.db moved into target; verified 0 stale -wal/-shm; flushed to disk)
                          └─► RegistryCommitted   (Single SQLite TX in registry.db: upsert companies row + update journal status='RegistryCommitted')
                                └─► CleanedUp     (Delete .pre-restore & .staging; mark status='Completed')

Startup Recovery (runs BEFORE any company opens):
  - State in {Staged, Quiesced}:       Delete .staging/<op_id>; mark RolledBack.
  - State in {LiveBackedUp, TargetReplaced}: Verify target vs .pre-restore; move partial target aside, restore .pre-restore/<op_id> -> target, mark RolledBack (or ManualRecoveryRequired if .pre-restore missing/corrupt).
  - State == RegistryCommitted:        Restore already succeeded! Re-verify target integrity, delete leftover .pre-restore & .staging, mark Completed.
```

### Mandatory Fault-Injection Tests Missing from M3 (`BKP-FI-01`–`07`)
- `BKP-FI-01`: Crash after `Staged` (before quiesce) → startup cleans staging; live DB untouched.
- `BKP-FI-02`: Crash after `LiveBackedUp` (target dir empty) → startup restores `.pre-restore` cleanly.
- `BKP-FI-03`: Crash after `TargetReplaced` (before `registry.db` commit) → startup rolls back to `.pre-restore`; old registry + old DB match.
- `BKP-FI-04`: Crash after `RegistryCommitted` (before cleanup) → startup finishes cleanup and opens **restored** DB cleanly.
- `BKP-FI-05`: Locked handle on live `company.db-wal` → restore aborts cleanly before moving `company.db` (zero partial move).
- `BKP-FI-06`: Restore a previously deleted / brand-new `company_id` not yet in `registry.db` → succeeds without FK error.
- `BKP-FI-07`: Corrupt/tampered `.abak` or future `schemaVersion > appVersion` → rejected in `Staged` before touching live files.

---

## H. Test-Script Safety (Static Inspection Only)

> **Confirmation:** Neither [audit_sqlite_and_accounting.py](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/audit_sqlite_and_accounting.py) nor [verify_proposed_corrections.py](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/verify_proposed_corrections.py) was executed.

| Property | `audit_sqlite_and_accounting.py` | `verify_proposed_corrections.py` |
|---|---|---|
| **Hard-Coded Absolute Paths** | `DDL_PATH = r"C:\REA-Workspace\Vyapar\phase7.5\revised-sqlite-schema.sql"` (L4); `OUT_DIR = r"C:\REA-Workspace\Vyapar\phase7.5-audit\test-results"` (L5) | `CORR_DIR = r"C:\REA-Workspace\Vyapar\phase7.5-audit\proposed-corrections"` (L3); `OUT_DIR = r"C:\REA-Workspace\Vyapar\phase7.5-audit\test-results"` (L4) |
| **Files Deleted / Overwritten** | Deletes & recreates `tmp_audit_original.db` (+ `-wal`, `-shm`) (L22–25); **overwrites** `audit-suite-report.txt` (L405) | Deletes & recreates `tmp_proposed_registry.db` & `tmp_proposed_company.db` (+ `-wal`, `-shm`) (L6–11); **overwrites** `proposed-corrections-verification.txt` (L127) |
| **Existing DBs Affected** | Overwrites Git-tracked binary `phase7.5-audit/test-results/tmp_audit_original.db` (does NOT touch `phase6/sandbox-static-test.db` or any Vyapar DB). | Overwrites Git-tracked binaries `tmp_proposed_registry.db` and `tmp_proposed_company.db` (does NOT touch any Vyapar DB). |
| **Safe to Run From This Workspace?** | **NO (without explicit approval & isolated temp dir):** Ignores current workspace, mutates tracked files inside `C:\REA-Workspace\Vyapar\phase7.5-audit\test-results\`, and leaves `git status` dirty. | **NO (without explicit approval & isolated temp dir):** Same destructive overwrites of tracked `.db` and `.txt` files. |
| **Applies Optional Cheque DDL?** | Reads unmodified `revised-sqlite-schema.sql` (which includes `payment_events`). | **YES — Lines 119–123 explicitly execute `optional-cheque-events-schema.sql`** onto `tmp_proposed_company.db`! |

**Accurate Characterization of the Published `9/9 PASS` Report ([proposed-corrections-verification.txt](file:///C:/REA-Workspace/Vyapar/phase7.5-audit/test-results/proposed-corrections-verification.txt)):**
- Those `9` checks were run during the prior audit (NOT independently rerun here) and represent: (1) `FIX-AUD-DB-01-09` (registry 3 tables + 5 unsafe paths), (2) `FIX-SCHEMA-COUNTS` (`29` tables, `30` triggers, `20` indexes, `integrity=ok`), (3) `FIX-AUD-DB-02` (locked FY on 5 tables), (4) `FIX-AUD-DB-03A` (direct Posted JE insert), (5) `FIX-AUD-DB-03B` (Posted→Reversed narration tamper), (6) `FIX-AUD-DB-04` (duplicate source with different `posting_key`), (7) `FIX-AUD-DB-05` (negative total, Posted voucher delete/line-add, `stock_movements` immutability), (8) `FIX-AUD-DB-10` (out-of-FY date, `'2025/05/01'` format, bad GST split), and **(9) `FIX-OPTIONAL-DDL` (`optional-cheque-events-schema.sql` applied cleanly)**.
- Consequently, check #9 tested the **deferred v2 cheque extension**, leaving `tmp_proposed_company.db` on disk with `30` tables instead of the v1 `29`-table schema, and checks #1–#8 did **not** cover the residual `BEFORE UPDATE` gaps identified in Section F.

---

## I. Readiness Gate Table (`G1`–`G9`)

| Gate | Original Audit Status | Reassessed Status | Corrected Evidence | Remaining Conditions / Missing Evidence | Blocking Scope |
|---|---|---|---|---|---|
| **G1 — Architecture** | `READY WITH CONDITIONS` | **`READY WITH CONDITIONS`** | 7+3 WPF/MVVM DAG verified acyclic; `10.0.15` WindowsDesktop Ref/Host/Runtime packs present under SDK `11.0.100`. | 1. Freeze repository/UoW interface project (`Domain` vs `Application`).<br>2. Add automated architecture test in `Desktop.Tests`.<br>3. Empirically verify `net10.0-windows` build under SDK `11.0.100`.<br>4. Resolve workspace mismatch & clean-room repo separation. | **Blocks M1 start** (workspace/repo) & **M1 exit** (SDK build + arch test) |
| **G2 — Numeric Model** | `READY` | **`READY WITH CONDITIONS`** | `MONEY/QTY/RATE_SCALE = 10,000`, `Int64`, zero float/`_minor`/`_bps`, 8 rounding contexts, checked overflow, largest-remainder conservation verified. | 1. Align §5.2 settlement balance formula (`B = G - A`) with Net AR/AP under TDS/RCM (Section D #7).<br>2. Minor wording fix in §2.3 (`SUM()` throws `integer overflow`; `TOTAL()` returns `REAL`). | **Blocks M2/M4** (does not block M1) |
| **G3 — SQLite Database** | `NOT READY` | **`NOT READY`** | Proposed `registry-schema.sql` & `company-schema.sql` closed all 7 previously reproduced defects (`9/9` historical report). | 1. Corrections not yet promoted into `phase7.5/`.<br>2. Residual missing `BEFORE UPDATE`/immutability triggers on `bank_transfers`, `stock_adjustments`, `stock_adjustment_lines`, `voucher_charges`, `voucher_tax_breakups`, `payment_allocations`, `stock_lot_allocations`, and incomplete column freezes on `vouchers`/`payments` (Section F #1–#3).<br>3. Remove residual `PO-1` cheque columns/enums.<br>4. Tighten `database_path` `CHECK` & calendar-date validation.<br>5. Finalize crash-recoverable restore state machine & `BKP-FI-01..07`. | **Blocks M3** |
| **G4 — Accounting & GL** | `NOT READY` | **`NOT READY`** | Patch 1A–1C closes Payment-Out Write-Off, Sales TDS, and Purchase RCM algebra; 11-step `BEGIN IMMEDIATE` protocol sound. | 1. Patches 1A–1C not yet merged into `phase7.5/accounting-and-fifo-posting-spec.md`.<br>2. Reconcile `vouchers` statutory `grand_total` vs Net AR/AP for TDS/RCM.<br>3. Depends on `G3` GL/voucher immutability triggers. | **Blocks M4** |
| **G5 — Inventory & FIFO** | `NOT READY` | **`NOT READY`** | Patch 2A (deterministic `lot_allocation_id DESC` Sales Return) and Patch 2B (reject Purchase Return exceeding lot remainder) resolve policy ambiguities. | 1. Patches 2A–2B not yet merged into `phase7.5/`.<br>2. Add `BEFORE UPDATE` immutability trigger on `stock_lot_allocations`.<br>3. No SQLite-persisted FIFO integration tests exist yet (only Python in-memory math). | **Blocks M4/M5** |
| **G6 — Tax & Statutory** | `READY WITH CONDITIONS` | **`READY WITH CONDITIONS`** | CBIC Notif. 12/2024 (₹1L B2CL), GSTN May 2025 Table 12 B2B/B2C HSN split, and Income-tax Act 2025 Sec 392/393/394 (eff. Apr 1, 2026) verified; `PO-3` confirms TDS/TCS in v1. | 1. Promote `tax_rates` split `CHECK` into baseline.<br>2. Add AATO 4/6-digit HSN pre-export validation.<br>3. Mandatory GSTN Offline Tool validation + CA/GST practitioner sign-off before client release (never label exports as filed/compliant). | **Blocks M6 / Client Release** |
| **G7 — Test Fixtures** | `READY` | **`READY WITH CONDITIONS`** | All 9 fixtures + full-cycle Trial Balance (`₹26,279.70`) & Balance Sheet (`₹7,256.08`, `0` ticks diff) mathematically verified. | 1. Defer `PAY-004` (cheque bounce) to v2 per `PO-1`.<br>2. Add TDS/RCM settlement fixture and `BKP-FI-01..07` fault-injection cases.<br>3. Fixtures not yet executed against SQLite/xUnit (only Python dict proof). | **Blocks M2/M4** (does not block M1) |
| **G8 — v1 Scope** | `NOT READY` | **`READY WITH CONDITIONS`** | Product Owner formally approved `PO-1` (no cheques), `PO-2` (Cash & Bank Book only), `PO-3` (TDS/TCS in v1), `PO-4` (no CSV/Vyapar migration). | Promote `PO-1..PO-4` into `phase7.5/v1-scope-and-readiness-gates.md`, `accounting-and-fifo-posting-spec.md`, `authoritative-test-fixtures.md`, and `company-schema.sql` so zero stale cheque/Cash-Flow references remain. | **Blocks M3/M6** |
| **G9 — Delivery Readiness** | `READY WITH CONDITIONS` | **`READY WITH CONDITIONS`** | Sound M1→M6 vertical-slice order; `PO-4` clarifies migration exclusion. | 1. Restore all 10 explicit client delivery safeguards (Patch 3A).<br>2. Split M6 into M6a (Operational Vouchers) and M6b (Financial Statements, Validated GST Exports & Printing).<br>3. Add M3 restore crash-recovery drill & clean-room repo plan before delivery. | **Blocks M3/M6 / Client Release** |

---

## J. Phase 8 Authorization Recommendation

### Verdict: **`NOT READY`**

**Evidence Behind This Recommendation:**
1. **Wrong Active Workspace & Clean-Room Repo Risk:** The active IDE workspace is `C:\Users\ADDU\source\repos\WinFormsApp1` (not a Git repo), while `businees-app` at `C:\REA-Workspace\Vyapar` currently commits extracted proprietary Vyapar `.bundle.js` files and untracked `tempCodeRunnerFile.python` with no `.gitignore`. Starting M1 in either directory as-is risks writing LedgerDesk into the wrong workspace or commingling clean-room code with third-party extracted bundles.
2. **Authoritative Baseline Still Uncorrected (`G3`, `G4`, `G5` = `NOT READY`):** None of the Phase 7.5 audit corrections have been promoted into `phase7.5/`, AND this preflight uncovered additional high-severity gaps inside `proposed-corrections/` itself (missing `BEFORE UPDATE` immutability triggers on `bank_transfers`, `stock_adjustments`, `stock_adjustment_lines`, `voucher_charges`, `voucher_tax_breakups`, `payment_allocations`, `stock_lot_allocations`; residual `PO-1` cheque fields; `grand_total` vs. net AR/AP settlement mismatch under `PO-3` TDS/RCM; and incomplete two-DB restore crash-recovery states).
3. **Unverified `.NET 10` Build Under SDK `11.0.100`:** Targeting packs for `10.0.15` are present, but compiling `net10.0-windows` WPF + xUnit with SDK `11.0.100` has not yet been empirically tested.

---

## K. Exact Next Action

**Do NOT begin Milestone 1 yet.** Take this single next safe action first:

1. **Confirm your target clean-room repository & workspace root** — decide whether to open a **new, clean Git repository** exclusively for `LedgerDesk` (strongly recommended so production code is 100% isolated from `C:\REA-Workspace\Vyapar\extracted-*` third-party bundles) OR clean/reorganize `businees-app` first and open that repo root in Antigravity.
2. **Authorize a targeted Phase 7.5.1 Baseline Promotion Pass** (specifications & SQL only — still zero C# code) to:
   - Promote all verified patches + `PO-1..PO-4` into the authoritative baseline (`docs/` in the new clean-room repo or `phase7.5/`),
   - Close the residual SQLite trigger/column-freeze/path-check/PO-1/TDS-RCM-net-amount gaps from Section F,
   - Lock interface ownership (`LedgerDesk.Domain` vs `LedgerDesk.Application`), and
   - Replace Patch 3B with the 8-state crash-recoverable backup/restore state machine (`BKP-FI-01..07`).

Once you confirm those two points, I will wait for your go-ahead before making any edits or starting M1.