# LedgerDesk — Authoritative Test Fixtures & Verification Catalog (Phase 7.5.1 Baseline)

**Document ID:** `TEST-SPEC-7.5.1`  
**Gate Coverage:** `G7` (Deterministic Test Fixtures)  
**Status:** Authoritative Regression Baseline — Incorporates `ADR-001` (`PO-1`–`PO-4`), Audit Patches `1A`–`2B`, Net AR/AP Settlement, and Restore Fault Injection (`BKP-FI-01`–`07`)  
**Related Documents:** [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md), [accounting-and-fifo-spec.md](../accounting/accounting-and-fifo-spec.md), [backup-and-restore-spec.md](../database/backup-and-restore-spec.md), [v1-scope-and-delivery.md](../decisions/v1-scope-and-delivery.md)

---

## 1. Fixture Completeness Policy (`TST-RULE-01`)

Every financial integration test in `LedgerDesk.Integration.Tests` MUST explicitly declare:
1. Complete initial database state (Company profile, FY, COA, effective-dated tax/WHT rates, parties, items).
2. All opening balances and opening FIFO stock layers.
3. All source vouchers (lines, charges, tax breakups, rounding policy snapshot, statutory `grand_total`, and `net_party_amount`).
4. All payment allocations, discounts, write-offs, and unallocated advances.
5. All inventory movements (`stock_movements`, `stock_lots`, `stock_lot_allocations`).
6. Exact expected double-entry `journal_entries` + `journal_lines` ($\sum \text{Dr} \equiv \sum \text{Cr}$ to `0` storage ticks).
7. Exact expected party balances, stock layers, Trial Balance, P&L, and Balance Sheet totals.

Any future change to an authoritative expected value requires a written change record justifying the accounting or statutory basis.

---

## 2. Core Calculation, Accounting & FIFO Fixtures (Mathematically Verified in Python; Pending xUnit / SQLite Execution)

> **Honest Verification Status:** Fixtures `2.1`–`2.8` below were independently recomputed in exact decimal arithmetic (`MONEY_SCALE = 10,000`, Trial Balance `Dr = Cr = ₹26,279.70`, Balance Sheet `Assets = ₹7,256.08`, `0` ticks diff) during the Phase 7.5 audit ([06-test-fixture-verification.md](../audit-history/phase7.5-audit/06-test-fixture-verification.md)). They have **NOT yet been executed against SQLite or xUnit**; execution in `LedgerDesk.Calculations.Tests` and `LedgerDesk.Integration.Tests` is mandatory in Milestones 2 and 4.

### 2.1 `TST-PUR-01` — Inter-State Purchase with Capitalized Freight
- **Inputs:** Qty `20`, Unit Price `₹110.00` Excl, Discount `5%`, Goods IGST `18%` (recoverable), Freight `₹100.00` + `18%` IGST (recoverable), Freight `cost_treatment = 'CapitalizeToInventory'`, Final Round-Off `-₹0.20`.
- **Expected:** Gross `₹2,200.00`, Disc `₹110.00`, Taxable `₹2,090.00`, Goods IGST `₹376.20`, Freight `₹100.00` + IGST `₹18.00`, Pre-RO `₹2,584.20`, RO `-₹0.20`, **Invoice Gross = Net Payable AP = `₹2,584.00`** (`25,840,000`), **Inventory Cost = `₹2,190.00`**, **FIFO Unit Cost = `₹109.50`** (`1,095,000`).
- **Expected Journal (`Dr = Cr = ₹2,584.20`):** `Dr Inventory 2,190.00`, `Dr Input IGST 394.20` / `Cr AP (Beta) 2,584.00`, `Cr Round-Off Income 0.20`.

### 2.2 `TST-PUR-01B` — Inter-State Purchase with Expensed Freight
- **Inputs:** Identical to `TST-PUR-01`, except Freight `cost_treatment = 'Expense'`.
- **Expected:** **Inventory Cost = `₹2,090.00`**, **FIFO Unit Cost = `₹104.50`** (`1,045,000`), **Freight-In Expense = `₹100.00`**.
- **Expected Journal (`Dr = Cr = ₹2,584.20`):** `Dr Inventory 2,090.00`, `Dr Freight-In Expense 100.00`, `Dr Input IGST 394.20` / `Cr AP (Beta) 2,584.00`, `Cr Round-Off Income 0.20`.

### 2.3 `TST-SAL-01` — Intra-State Sale with Discount, Cess & Round-Off
- **Inputs:** Qty `15`, Unit Price `₹150.00` Excl, Discount `10%`, Intra-State GST `18%` (`9% CGST + 9% SGST`), Additional Cess `₹2.00/unit`, RO `+₹0.50`.
- **Expected:** Gross `₹2,250.00`, Disc `₹225.00`, Taxable `₹2,025.00`, CGST `₹182.25`, SGST `₹182.25`, Cess `₹30.00`, Pre-RO `₹2,419.50`, RO `+₹0.50`, **Invoice Gross = Net AR = `₹2,420.00`** (`24,200,000`).
- **Expected Revenue/Tax Journal (`Dr = Cr = ₹2,420.00`):** `Dr AR (Alpha) 2,420.00` / `Cr Sales 2,025.00`, `Cr Output CGST 182.25`, `Cr Output SGST 182.25`, `Cr Output Cess 30.00`, `Cr Round-Off 0.50` (+ FIFO COGS `Dr COGS / Cr Inventory`).

### 2.4 `TST-SAL-02` — Tax-Inclusive Sale Back-Calculation
- **Inputs:** Qty `2`, Inclusive Unit Price `₹1,180.00`, GST `18%`, Discount `10%` of exclusive taxable base.
- **Expected:** Inclusive Gross `₹2,360.00`, Exclusive Base `₹2,000.00`, Disc `₹200.00`, Net Taxable `₹1,800.00`, GST `₹324.00`, **Final Invoice = `₹2,124.00`** (`21,240,000`).

### 2.5 `TST-RET-01` — Intra-State Sales Return (Credit Note)
- **Inputs:** Qty `3`, Unit Price `₹150.00`, Discount `10%` (`₹45.00`), Taxable `₹405.00`, GST `18%` (`₹36.45 CGST + ₹36.45 SGST`), Cess `₹2/unit` (`₹6.00`), RO `+₹0.10`.
- **Expected Final Credit Note:** **`₹484.00`** (`4,840,000`).

### 2.6 `TST-RET-02` — Inter-State Purchase Return (Debit Note)
- **Inputs:** Qty `2`, Unit Price `₹110.00`, Discount `5%` (`₹11.00`), Taxable `₹209.00`, IGST `18%` (`₹37.62`), RO `+₹0.38`.
- **Expected Final Debit Note:** **`₹247.00`** (`2,470,000`).

### 2.7 `TST-BAL-01` & `TST-BAL-01B` — Party Balances & Advance Separation
- **`TST-BAL-01`:**
  - Alpha (Customer): `+2,420.00` (Sale) `- 1,000.00` (Cash Receipt) `- 20.00` (Discount) `- 484.00` (Sales Return) = **`₹916.00` Debit (Receivable)** (`+9,160,000`).
  - Beta (Supplier): `-2,584.00` (Purchase) `+ 1,584.00` (Payment-Out) `+ 247.00` (Purchase Return) = **`₹753.00` Credit (Payable)** (`-7,530,000`).
- **`TST-BAL-01B` (Separate Advance Dataset):** Alpha receives `₹2,000.00` cash + `₹20.00` discount against `₹2,420.00` sale + `₹484.00` return → Closing Balance = **`₹84.00` Credit Advance** (`-840,000`).

### 2.8 `TST-STK-01` — Explicit FIFO Layer Trace & Sales Return Restoration
- **Preconditions:** Lot #1 Opening `10 @ ₹600.00` (`₹6,000.00`); Lot #2 Purchase (`TST-PUR-01B`) `20 @ ₹104.50` (`₹2,090.00`).
- **Movements:**
  1. Sale `15` units → consumes `10 @ ₹600` (`alloc#1`) + `5 @ ₹104.50` (`alloc#2`); COGS = **`₹6,522.50`**; Lot #1 `rem=0`, Lot #2 `rem=15`.
  2. Linked Sales Return `3` units → deterministic `lot_allocation_id DESC` restores `3 @ ₹104.50` (`₹313.50`) to Lot #2 (`reference_allocation_id = alloc#2`); Lot #2 `rem=18`.
  3. Linked Purchase Return `2` units from Lot #2 → deducts `2 @ ₹104.50` (`₹209.00`); Lot #2 `rem=16`.
  4. Stock Adjustment `-1` unit from Lot #2 → deducts `1 @ ₹104.50` (`₹104.50`); Lot #2 `rem=15`.
- **Final Assertions:** Closing Qty = `15.0000`, Closing Valuation = **`₹1,567.50`** (`15,675,000`), and all `5` `stock_lot_allocations` rows explicitly verified.

---

## 3. New Phase 7.5.1 Fixtures — TDS, TCS, RCM, Net AR/AP, Write-Off & Partial FIFO Returns

> **Honest Verification Status:** Fixtures `3.1`–`3.6` below are **DESIGNED (Algebraically Verified on Paper) — NOT YET EXECUTED** in Python, SQLite, or xUnit. They MUST be implemented and verified in `LedgerDesk.Calculations.Tests` and `LedgerDesk.Integration.Tests` during Milestones 2 and 4.

### 3.1 `TST-TDS-SAL-01` — Sales Invoice with Customer-Deducted TDS & Net AR Settlement (`PO-3`, Patch 1B)
- **Inputs:** Taxable `₹10,000.00`, Intra-State GST `18%` (`9% CGST = ₹900.00`, `9% SGST = ₹900.00`), Effective-dated TDS `2%` on `PreTaxTaxableValue` (`₹200.00`), Round-Off `₹0.00`.
- **Expected Totals:**
  - `grand_total_money_scaled` (Statutory Invoice Gross) = **`₹11,800.00`** (`118,000,000`)
  - `tds_money_scaled` = **`₹200.00`** (`2,000,000`)
  - `net_party_amount_money_scaled` (Collectible AR) = **`₹11,600.00`** (`116,000,000`)
- **Expected Balanced Journal (`Dr = Cr = ₹11,800.00`):**
  - `Dr Accounts Receivable (Customer)`: `₹11,600.00`
  - `Dr TDS Receivable`: `₹200.00`
  - `Cr Sales Revenue`: `₹10,000.00`, `Cr Output CGST`: `₹900.00`, `Cr Output SGST`: `₹900.00`
- **Settlement Assertion:** Receipt of `₹11,600.00` allocated to this voucher transitions `cached_balance_money_scaled = 0` and `cached_payment_status = 'Paid'` (verifying `₹200.00` TDS does NOT remain as a ghost unpaid balance).

### 3.2 `TST-TCS-SAL-01` — Sales Invoice with TCS on Post-GST Total (`PO-3`, Patch 1B)
- **Inputs:** Taxable `₹10,000.00`, IGST `18%` (`₹1,800.00`), Post-GST `₹11,800.00`, Effective-dated TCS `0.1%` on `PostTaxInvoiceTotal` (`₹11.80`), Round-Off `₹0.00`.
- **Expected Totals:** `grand_total_money_scaled = net_party_amount_money_scaled = ₹11,811.80` (`118,118,000`); `tcs_money_scaled = ₹11.80` (`118,000`).
- **Expected Balanced Journal (`Dr = Cr = ₹11,811.80`):** `Dr AR 11,811.80` / `Cr Sales 10,000.00`, `Cr Output IGST 1,800.00`, `Cr TCS Payable 11.80`.

### 3.3 `TST-RCM-PUR-01` — Reverse Charge Purchase (Eligible ITC) & Net AP Settlement (Patch 1C)
- **Inputs:** Goods Taxable `₹5,000.00`, `is_reverse_charge = 1`, Inter-State IGST `18%` (`₹900.00`), `itc_eligibility = 'EligibleInputs'`, TDS `₹0.00`, Round-Off `₹0.00`.
- **Expected Totals:**
  - `grand_total_money_scaled` = `₹5,900.00` (`59,000,000`)
  - **`net_party_amount_money_scaled` (Supplier Payable AP) = `₹5,000.00`** (`50,000,000`)
- **Expected Balanced Journal (`Dr = Cr = ₹5,900.00`):**
  - `Dr Inventory Asset`: `₹5,000.00`, `Dr Input IGST (RCM)`: `₹900.00`
  - `Cr Accounts Payable (Supplier)`: `₹5,000.00`, `Cr Output RCM IGST Liability`: `₹900.00`
- **Settlement Assertion:** Payment-Out of `₹5,000.00` settles `cached_balance_money_scaled = 0` and `cached_payment_status = 'Paid'`.

### 3.4 `TST-RCM-PUR-02` — Reverse Charge Purchase (Ineligible Sec 17(5) ITC, Patch 1C)
- **Inputs:** Same as `TST-RCM-PUR-01`, except `itc_eligibility = 'Ineligible17_5'`.
- **Expected Balanced Journal (`Dr = Cr = ₹5,900.00`):**
  - `Dr Inventory / Expense Asset (capitalized RCM GST)`: `₹5,900.00`
  - `Cr Accounts Payable (Supplier)`: `₹5,000.00`, `Cr Output RCM IGST Liability`: `₹900.00`
- **Settlement Assertion:** `net_party_amount_money_scaled = ₹5,000.00`.

### 3.5 `TST-PAYOUT-WO-01` — Payment-Out with Settlement Discount & Write-Off (Patch 1A, `AUD-ACCT-02`)
- **Inputs:** Open AP balance `₹1,000.00`; Payment-Out via BankTransfer: `amount = ₹975.00`, `discount = ₹20.00`, `write_off = ₹5.00`.
- **Expected Balanced Journal (`Dr = Cr = ₹1,000.00`):**
  - `Dr Accounts Payable (Supplier)`: `₹1,000.00`
  - `Cr Bank Account`: `₹975.00`, `Cr Settlement Discount Received`: `₹20.00`, **`Cr Write-Off / Round-Off Gain`: `₹5.00`**
- **Settlement Assertion:** Voucher balance `₹0.00`, `cached_payment_status = 'Paid'`, exact `0`-tick JE balance.

### 3.6 `TST-STK-RET-02` — Multi-Layer Partial Sales Return & Strict Purchase Return Rejection (Patches 2A & 2B)
- **Part A (Multi-Layer Partial Sales Return — Patch 2A):** Starting from `TST-STK-01` after Sale of `15` units (`alloc#1`: `10 @ ₹600` Lot 1; `alloc#2`: `5 @ ₹104.50` Lot 2), a partial Sales Return of **`7` units** restores strictly in `lot_allocation_id DESC` order:
  - `5 @ ₹104.50 = ₹522.50` restored to Lot 2 (`reference_allocation_id = alloc#2`)
  - `2 @ ₹600.00 = ₹1,200.00` restored to Lot 1 (`reference_allocation_id = alloc#1`)
  - Total COGS Reversed = **`₹1,722.50`**; Lot 1 `rem = 2`, Lot 2 `rem = 20`.
- **Part B (Strict Purchase Return Rejection — Patch 2B):** When Lot 2 has `remaining_quantity_scaled = 15.0000`, a linked Purchase Return requesting `18.0000` units against Lot 2 MUST be rejected with `InsufficientOriginalLotException` (zero partial mutation).

---

## 4. Mandatory Automated Test Catalog (v1.0)

| Test ID | Project | Scenario | Status |
|---|---|---|---|
| `ARCH-TEST-01..05` | `Desktop.Tests` | Layer dependency isolation, ViewModel DB isolation, zero `float`/`double` money | Pending M1 |
| `DB-001`–`003` | `Integration.Tests` | Invalid FK rejection, multi-table rollback, modified migration checksum rejection | Pending M3 |
| `DB-IMM-01..06` | `Integration.Tests` | Full SQLite trigger verification: `Draft`-only inserts, `BEFORE UPDATE` immutability on `vouchers`/`voucher_charges`/`voucher_tax_breakups`/`payments`/`payment_allocations`/`bank_transfers`/`stock_adjustments`/`stock_adjustment_lines`/`stock_movements`/`stock_lot_allocations`, valid calendar-date `CHECK`, `registry.db` path guard | Pending M3 |
| `JRN-001`–`004` | `Integration.Tests` | Unbalanced JE rejection, duplicate `(source_type, source_id, posting_action)` rejection even with different `posting_key`, posted JE mutation/delete rejection, locked FY JE rejection | Pending M3/M4 |
| `PAY-001`–`003` | `Integration.Tests` | 1 receipt → 2 invoices; 2 receipts → 1 invoice; overpayment preserved as unallocated advance | Pending M4 |
| `PAY-004` | *Deferred to v2* | Cheque bounce lifecycle — **DEFERRED to v2 per `ADR-001 PO-1`** | **Deferred (v2)** |
| `STK-001`–`004` | `Calculations` + `Integration` | FIFO multi-layer consumption, deterministic Sales Return restoration (`TST-STK-01`, `TST-STK-RET-02`), strict Purchase Return rejection, backdated stock rejection (`BackdatedStockConflictException`) | Pending M2/M4 |
| `TAX-001`–`002` | `Calculations` + `Integration` | Effective-dated GST rate preservation; FY boundary (`2026-03-31` → `2026-04-01`) TDS/TCS rule selection (`PO-3`) | Pending M2/M4 |
| `FY-001`–`002` | `Integration.Tests` | Locked FY write rejection across ALL operational tables & updates; overlapping FY rejection | Pending M3 |
| `BKP-001`–`002` | `Integration.Tests` | Valid `.abak` backup & restore; corrupt archive rejection | Pending M3 |
| `BKP-FI-01`–`07` | `Integration.Tests` | Crash-recoverable restore fault injection at `Staged`, `LiveBackedUp`, `TargetReplaced`, `RegistryCommitted`, locked `-wal`, new/deleted `company_id`, zip-slip/future schema | Pending M3 |
| `CMP-001` | `Integration.Tests` | Multi-company isolation (Company A vs. Company B — zero data or pool leakage) | Pending M3 |
| `RPT-001`–`002` | `Integration.Tests` | Trial Balance (`Dr == Cr`, `0` ticks); Balance Sheet (`Assets == Liabilities + Equity + Net Profit`, `0` ticks) | Pending M4/M5 |

---

## 5. Summary of Incomplete / Unverified Test Items

1. **Zero xUnit tests exist yet** (documentation-only phase; all executable tests begin in M1–M4).
2. **Phase 7.5.1 SQLite DDL (`registry-schema.sql`, `company-schema.sql`) has NOT yet been executed against SQLite** — `DB-IMM-01..06` and `BKP-FI-01..07` are mandatory M3 verification gates.
3. **New fixtures `3.1`–`3.6`** (`TST-TDS-SAL-01`, `TST-TCS-SAL-01`, `TST-RCM-PUR-01`, `TST-RCM-PUR-02`, `TST-PAYOUT-WO-01`, `TST-STK-RET-02`) are algebraically verified on paper only and require automated execution in M2 and M4.
4. **GSTN Offline Tool GSTR-1 JSON validation tests** require official current GSTN schema verification prior to M6b client release.

