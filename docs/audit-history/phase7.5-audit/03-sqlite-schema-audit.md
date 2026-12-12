> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstream C — SQLite Database Schema & Operations Audit (Gate `G3`)

**Gate Verdict:** **`NOT READY`** *(4 CRITICAL + 5 HIGH defects reproduced live against unmodified `revised-sqlite-schema.sql`; all fixed and proven `9/9 PASS` in `proposed-corrections/`)*  
**Audited Source:** `C:\REA-Workspace\Vyapar\phase7.5\revised-sqlite-schema.sql`  
**Live Execution Scripts:** `test-results/audit_sqlite_and_accounting.py` (original DDL) & `test-results/verify_proposed_corrections.py` (corrected DDL)

---

## 1. Exact Catalog Counts (Verified Directly From SQLite `sqlite_master`)

| Object Type | Documented in `phase7.5-master-specification.md` | Actual Observed in `revised-sqlite-schema.sql` | Match? | Proposed Corrected (`company-schema.sql` + `registry-schema.sql`) |
|---|---|---|---|---|
| Company Tables | `30` (`26` core + `4` v1 ext) | **`30`** | Exact Match | **`29`** (`26` core + `3` approved v1; `payment_events` split to optional migration) |
| Registry Tables | `1` (`companies`) | **`0`** *(commented out!)* | **MISMATCH (`AUD-DB-01`)** | **`3`** (`companies`, `schema_migrations`, `workspace_operations_log`) |
| Triggers | `10` | **`10`** | Exact Match | **`30`** (full FY lock, date-range, immutability, append-only audit/stock) |
| Explicit Indexes | `19` (`2` partial unique + `17` Section H) | **`19`** | Exact Match | **`20`** (adds `uq_journal_entries_source_action`) |
| `PRAGMA integrity_check` | `ok` | `ok` | PASS | `ok` |
| `PRAGMA foreign_key_check` | `0` violations | `0` violations | PASS | `0` violations |

---

## 2. Audit Disposition of All 10 Mandatory Potential Defect Areas

| # | Potential Defect Checked | Status in Unmodified `revised-sqlite-schema.sql` | Severity | Finding ID | Reproduction Evidence (`audit-suite-report.txt`) |
|---|---|---|---|---|---|
| 1 | **Registry `companies` table inside block comment** | **CONFIRMED** | **CRITICAL** | `AUD-DB-01` | `DEFECT-C1`: Lines 20–34 wrapped in `/* ... */`; executing file creates `0` registry tables |
| 2 | **Missing FY locking on `vouchers`, `payments`, `bank_transfers`, `stock_adjustments`, `stock_movements`** | **CONFIRMED** | **CRITICAL** | `AUD-DB-02` | `DEFECT-C2`: Inserts into Locked `FY 2024-25` succeeded on **all 5 tables** (`vouchers`, `payments`, `bank_transfers`, `stock_adjustments`, `stock_movements`) |
| 3 | **Journal reversal trigger allowing unintended field modifications (+ direct `INSERT status='Posted'` bypass)** | **CONFIRMED** | **CRITICAL** (`C3A`) / **HIGH** (`C3B`) | `AUD-DB-03A`, `AUD-DB-03B` | `DEFECT-C3A`: Direct `INSERT ... status='Posted'` with 0 lines succeeded! `DEFECT-C3B`: `Posted -> Reversed` allowed mutating `source_type`, `source_id`, `narration`, `posted_at` |
| 4 | **Duplicate posting using different `posting_key` values** | **CONFIRMED** | **CRITICAL** | `AUD-DB-04` | `DEFECT-C4`: Two balanced JEs for `('Voucher', 555)` both posted using `'Voucher:555:POST'` and `'Voucher:555:POST_DUP'` |
| 5 | **Incomplete source-document uniqueness & immutability** | **CONFIRMED** | **HIGH** | `AUD-DB-05` | `DEFECT-C5`: Negative `grand_total_money_scaled = -50000` accepted; `DELETE` on Posted voucher cascaded & wiped `voucher_lines`; `stock_movements` has no update/delete immutability triggers |
| 6 | **SQLite aggregate overflow (`SUM()` vs `TOTAL()`)** | **PARTIALLY PRESENT (Verified Behavior)** | **MEDIUM** | `AUD-DB-06` | `DEFECT-C6`: `SUM()` on `>Int64.MaxValue` threw `OperationalError: integer overflow` (does NOT silently accept unbalanced JE, but causes availability error if sums exceed ₹922T); `TOTAL()` silently returned `0.0 (real)` masking a 1-tick imbalance |
| 7 | **WAL backup & two-database workspace consistency** | **CONFIRMED (Design Gap)** | **HIGH** | `AUD-DB-07` | Spec lacked lock/quiesce coordination between `company.db` WAL checkpoint/backup and `registry.db` row snapshot |
| 8 | **Restore failure recovery** | **CONFIRMED (Design Gap)** | **HIGH** | `AUD-DB-08` | Spec lacked crash-recovery journal if app crashes after moving `company.db` (plus `-wal`/`-shm`) and before updating `registry.db` |
| 9 | **Unsafe database path resolution** | **CONFIRMED (Defense-in-Depth Gap)** | **MEDIUM** | `AUD-DB-09` | `companies.database_path` lacked SQLite `CHECK` blocking `..`, `/`, `\`, `:` (relying solely on app code) |
| 10 | **Missing transaction-date validation** | **CONFIRMED** | **HIGH** | `AUD-DB-10` | `DEFECT-C10`: Out-of-FY date `'2099-12-31'` accepted on `vouchers`, `payments`, `bank_transfers`, `stock_adjustments`, `stock_movements`, AND `UPDATE` of Draft `journal_entries`; malformed date strings and mismatched `tax_rates` splits (`cgst+sgst != total`) accepted |

---

## 3. Verification of Proposed Corrected Schemas (`proposed-corrections/`)

Executed `test-results/verify_proposed_corrections.py` against `proposed-corrections/registry-schema.sql`, `company-schema.sql`, and `optional-cheque-events-schema.sql`:
- `FIX-AUD-DB-01-09`: Registry standalone DDL created `['companies', 'schema_migrations', 'workspace_operations_log']`; all 5 traversal/absolute paths rejected by `CHECK`.
- `FIX-AUD-DB-02`: Locked FY inserts rejected (`FY_LOCKED`) on all 5 operational tables.
- `FIX-AUD-DB-03A`: Direct `INSERT` as `Posted` rejected (`JRN_INSERT_DRAFT_ONLY`).
- `FIX-AUD-DB-03B`: `Posted -> Reversed` rejected narration tamper (`JRN_IMMUTABLE`), allowed clean status-only flip.
- `FIX-AUD-DB-04`: Duplicate `('Voucher', 101, 'Post')` with different `posting_key` rejected by `uq_journal_entries_source_action`.
- `FIX-AUD-DB-05`: Negative totals, Posted voucher DELETE / line-insert, and `stock_movements` edits/deletes all rejected.
- `FIX-AUD-DB-10`: Out-of-FY dates (including Draft JE `UPDATE`), malformed date `'2025/05/01'`, and mismatched GST split rejected.
- `FIX-OPTIONAL-DDL`: Optional `payment_events` migration applied cleanly (`integrity=ok`, `fk_violations=0`).

