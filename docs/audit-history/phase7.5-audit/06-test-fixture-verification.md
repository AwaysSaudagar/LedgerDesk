> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstream G — Independent Test Fixture Verification (Gate `G7`)

**Gate Verdict:** **`READY`** *(All 9 deterministic fixtures + full-cycle Trial Balance + Balance Sheet independently recomputed from scratch with `0` discrepancies and `0` floating-point arithmetic)*  
**Audited Source:** `C:\REA-Workspace\Vyapar\phase7.5\authoritative-test-fixtures.md`  
**Executable Proof:** `C:\REA-Workspace\Vyapar\phase7.5-audit\test-results\audit_sqlite_and_accounting.py` (`audit-suite-report.txt`)

---

## 1. Independent Fixture Recomputation Matrix

Every value below was independently recomputed in Python using exact `Decimal` intermediates and `MONEY_SCALE = 10,000`, `QUANTITY_SCALE = 10,000`, `RATE_SCALE = 10,000`:

| Test ID | Inputs Summary | Spec Expected Result | Independently Recomputed Result | Status | Discrepancies |
|---|---|---|---|---|---|
| `TST-PUR-01` | 20 × ₹110, 5% disc, 18% IGST, Freight ₹100 + 18% IGST (Capitalized), RO -₹0.20 | Grand `₹2,584.00`; Inventory `₹2,190.00`; Landed Unit Cost `₹109.50`; JE `Dr=Cr=₹2,584.20` | Gross `2,200`, Disc `110`, Taxable `2,090`, IGST `376.20`, Freight `100` + IGST `18`, Pre-RO `2,584.20`, Grand **`₹2,584.00`**, Inv **`₹2,190.00`**, Unit Cost **`₹109.50`**, JE `Dr=Cr=25,842,000` ticks | **PASS** | None |
| `TST-PUR-01B` | Identical to `TST-PUR-01`, Freight `cost_treatment = 'Expense'` | Grand `₹2,584.00`; Inventory `₹2,090.00`; Unit Cost `₹104.50`; Freight-In Exp `₹100.00` | Inv **`₹2,090.00`**, Unit Cost **`₹104.50`**, Freight Exp **`₹100.00`**, JE `Dr=Cr=25,842,000` ticks | **PASS** | None |
| `TST-SAL-01` | 15 × ₹150, 10% disc, 9% CGST + 9% SGST, Cess ₹2/u, RO +₹0.50 | Grand `₹2,420.00` (Taxable `2,025`, CGST `182.25`, SGST `182.25`, Cess `30`, RO `+0.50`) | Taxable `2,025.00`, CGST `182.25`, SGST `182.25`, Cess `30.00`, Pre-RO `2,419.50`, Grand **`₹2,420.00`**, JE `Dr=Cr=24,200,000` ticks | **PASS** | None |
| `TST-SAL-02` | 2 × ₹1,180 Inclusive, 18% GST, 10% disc on exclusive base | Excl base `2,000`, Disc `200`, Net Taxable `1,800`, GST `324`, Final `₹2,124.00` | `2,360 / 1.18 = 2,000.00`; `-200 = 1,800.00`; `+324 =` **`₹2,124.00`** (`21,240,000` ticks) | **PASS** | None |
| `TST-RET-01` | 3 × ₹150, 10% disc, 18% GST, Cess ₹2/u, RO +₹0.10 | Final Credit Note `₹484.00` (Taxable `405`, GST `72.90`, Cess `6`, RO `+0.10`) | `450 - 45 = 405`; `+72.90 + 6 + 0.10 =` **`₹484.00`** (`4,840,000` ticks) | **PASS** | None |
| `TST-RET-02` | 2 × ₹110, 5% disc, 18% IGST, RO +₹0.38 | Final Debit Note `₹247.00` (Taxable `209`, IGST `37.62`, RO `+0.38`) | `220 - 11 = 209`; `+37.62 + 0.38 =` **`₹247.00`** (`2,470,000` ticks) | **PASS** | None |
| `TST-BAL-01` | Alpha: `+2,420 - 1,000 - 20 - 484`; Beta: `-2,584 + 1,584 + 247` | Alpha `₹916.00` Receivable; Beta `₹753.00` Payable | Alpha **`₹916.00 Dr`** (`+9,160,000`); Beta **`₹753.00 Cr`** (`-7,530,000`) | **PASS** | None |
| `TST-BAL-01B` | Alpha Advance variant: `+2,420 - 2,000 - 20 - 484` | Alpha `₹84.00` Credit Advance (`-840,000`) | Alpha **`-₹84.00 Cr`** (`-840,000` ticks) | **PASS** | None |
| `TST-STK-01` | Open `10@600` + Pur `20@104.50` - Sale `15` + SR `3` (from Lot 2) - PR `2` - Adj `1` | Closing `15` units = `₹1,567.50`; Sale COGS `₹6,522.50`; SR restore `₹313.50` | Lot 1 `rem=0`; Lot 2 `rem=15 @ 104.50 =` **`₹1,567.50`** (`15,675,000`); Sale COGS **`₹6,522.50`**; SR Restore **`₹313.50`** | **PASS** | None |

---

## 2. Independent End-to-End General Ledger, Trial Balance & Balance Sheet Proof

Combining **Opening Balances (`Inventory ₹6,000` + `Cash ₹5,000` = `OBE ₹11,000`) + `TST-PUR-01B` + `TST-SAL-01` + `RCP-ALPHA` + `PAY-BETA` + `TST-RET-01` + `TST-RET-02` + `STK-ADJ-1`**:

| Account | Class | Total Debit (₹) | Total Credit (₹) | Net Closing Balance (₹) |
|---|---|---:|---:|---:|
| Cash | Asset | `6,000.00` | `1,584.00` | `4,416.00 Dr` |
| AR — Alpha | Asset | `2,420.00` | `1,504.00` | **`916.00 Dr`** |
| Inventory | Asset | `8,403.50` | `6,836.00` | **`1,567.50 Dr`** |
| Input IGST | Asset | `394.20` | `37.62` | `356.58 Dr` |
| AP — Beta | Liability | `1,831.00` | `2,584.00` | **`753.00 Cr`** |
| Output CGST | Liability | `36.45` | `182.25` | `145.80 Cr` |
| Output SGST | Liability | `36.45` | `182.25` | `145.80 Cr` |
| Output Cess | Liability | `6.00` | `30.00` | `24.00 Cr` |
| Opening Balance Equity | Equity | `0.00` | `11,000.00` | `11,000.00 Cr` |
| Sales Revenue | Income | `0.00` | `2,025.00` | `2,025.00 Cr` |
| Round-Off Income | Income | `0.10` | `1.08` | `0.98 Cr` |
| Sales Returns | Contra-Inc / Exp | `405.00` | `0.00` | `405.00 Dr` |
| COGS | Expense | `6,522.50` | `313.50` | `6,209.00 Dr` |
| Freight-In Expense | Expense | `100.00` | `0.00` | `100.00 Dr` |
| Discount Allowed | Expense | `20.00` | `0.00` | `20.00 Dr` |
| Inventory Shrinkage | Expense | `104.50` | `0.00` | `104.50 Dr` |
| **TRIAL BALANCE TOTAL** | — | **`26,279.70`** | **`26,279.70`** | **Diff = `0` ticks (`PASS`)** |

- **Balance Sheet Verification (`RPT-002`):**
  - **Total Assets** = `4,416.00 + 916.00 + 1,567.50 + 356.58` = **`₹7,256.08`**
  - **Total Liabilities** = `753.00 + 145.80 + 145.80 + 24.00` = **`₹1,068.60`**
  - **Opening Equity** = **`₹11,000.00`**
  - **Net Profit (Loss)** = `(2,025.00 + 0.98) - (405.00 + 6,209.00 + 100.00 + 20.00 + 104.50)` = **`-₹4,812.52`**
  - **Liabilities + Equity + Net Profit** = `1,068.60 + 11,000.00 - 4,812.52` = **`₹7,256.08`** -> **Exact `0`-tick Balance (`PASS`)!**

*(Note: All 24 mandatory tests `DB-001..RPT-002` in `authoritative-test-fixtures.md §3` are well-defined and directly ready for xUnit implementation in Phase 8 Milestones 2–4.)*

