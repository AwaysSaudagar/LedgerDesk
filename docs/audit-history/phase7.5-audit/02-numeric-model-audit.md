> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstream B — Numeric Model Audit (Gate `G2`)

**Gate Verdict:** **`READY`**  
**Audited Source:** `C:\REA-Workspace\Vyapar\phase7.5\numeric-and-rounding-spec.md`  
**Executable Verification:** `test-results/audit_sqlite_and_accounting.py` (Section 2: `4/4 PASS`, zero floating-point arithmetic)

---

## 1. Independent Validation Checklist

| Requirement | Audited Spec Coverage | Independent Test Result | Verdict |
|---|---|---|---|
| `MONEY_SCALE = 10,000` (`*_money_scaled`) | §1 (`₹1.0000 = 10,000`), zero `_minor` columns in DDL | Audited DDL: `0` `_minor`, `0` `DOUBLE/FLOAT/REAL` | **PASS** |
| `QUANTITY_SCALE = 10,000` (`*_quantity_scaled`) | §1, §2.2 (`qty * price / 10,000`) | Verified `20.0000 × 110.0000 = 2,200.0000` | **PASS** |
| `RATE_SCALE = 10,000` (`*_percentage_scaled`) | §1, §2.1 (`18% = 180,000`, divide by `1,000,000m`) | Verified `20,900,000 × 180,000 / 1,000,000 = 3,762,000` (`₹376.20`) | **PASS** |
| Basis points (`*_rate_bps`) separated cleanly | §1 (`18% = 1,800 bps`), never conflated with `RATE_SCALE` | Audited DDL: `0` conflated `_bps` columns | **PASS** |
| Centralized Value Objects (`Money`, `Quantity`, `PercentageRate`, `ExchangeRate`, `TaxAmount`) | §3 (`readonly record struct`, checked ops) | Confirmed contract completeness | **PASS** |
| Checked arithmetic & Int64 overflow protection | §2.3 (`±922.33 trillion` bound, `decimal` intermediate) | `NUM-OVERFLOW`: `999,999,999,999,999.00` threw `OverflowError` cleanly | **PASS** |
| SQLite `SUM()` vs `TOTAL()` behavior | §2.3 bans `TOTAL()`, recommends C# `decimal` accumulation | Live SQLite test (`DEFECT-C6`): `SUM()` threw `OperationalError: integer overflow` (safe abort, no silent corruption); `TOTAL()` masked 1-tick imbalance as `0.0 (real)` | **PASS** *(Note: tighten wording in §2.3 — SQLite `SUM()` throws `integer overflow` rather than silently promoting to `REAL`; `TOTAL()` is the one that silently promotes!)* |
| Eight rounding contexts separated & voucher snapshot stored | §4 (`rounding_policy_json` on `vouchers`) | `NUM-ROUND-MIDPOINT` (`+1.005->1.01`, `-1.005->-1.01`, ToEven `2.505->2.50`, `2.515->2.52`) & `NUM-LARGEST-REM` (`₹100/3 -> 33.34, 33.33, 33.33`) | **PASS** |
| Tick-based settlement tolerance (`>= 1` tick) & 7 settlement states | §5 (`0` ticks default, optional `0..10` ticks booked to `write_off_money_scaled`) | `NUM-SETTLEMENT-7`: `ZeroValue`, `Unpaid`, `Partial`, `Paid`, `Overpayment->Unallocated`, `CreditBalance`, `Reversed` all verified | **PASS** |

---

## 2. Minor Documentation Clarification (Non-Blocking)

| Finding ID | Severity | Source & Section | Observation | Recommended Refinement |
|---|---|---|---|---|
| `AUD-NUM-01` | **LOW** | `numeric-and-rounding-spec.md` §2.3 | States SQLite `SUM(col)` "silently promotes to IEEE-754 `REAL` on overflow". Live SQLite 3 testing (`DEFECT-C6`) proved `SUM()` actually throws `OperationalError: integer overflow`, while `TOTAL()` silently returns `REAL` and masks 1-tick imbalances. | Update §2.3 phrasing to reflect exact SQLite 3 behavior: `SUM()` throws `integer overflow` (availability hazard on extreme sums > ₹922T), while `TOTAL()` silently loses precision in `REAL` (strictly banned). Accumulating `Int64` rows in C# `decimal` remains the right design! |

---

## 3. Gate `G2` Evidence Summary

All numeric scale definitions, exact decimal intermediates, checked overflow handling, 8-context rounding rules, largest-remainder conservation, and tick-based 7-state settlement classification are **internally consistent and verified without floating-point arithmetic**. Gate `G2` is **`READY`**.

