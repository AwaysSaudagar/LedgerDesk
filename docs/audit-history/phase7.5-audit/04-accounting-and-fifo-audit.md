> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstreams D & E — Accounting, General Ledger & FIFO Inventory Audit (Gates `G4`, `G5`)

**Gate `G4` Verdict:** **`NOT READY`** *(1 CRITICAL + 2 HIGH posting-matrix defects + depends on `G3` GL trigger fixes)*  
**Gate `G5` Verdict:** **`NOT READY`** *(1 HIGH + 1 MEDIUM FIFO return policy ambiguity + depends on `G3` `stock_movements` immutability)*  
**Audited Source:** `C:\REA-Workspace\Vyapar\phase7.5\accounting-and-fifo-posting-spec.md`

---

## 1. Workstream D — Accounting & General Ledger Audit (`G4`)

### 1.1 Findings Identified in `accounting-and-fifo-posting-spec.md`

| Finding ID | Severity | Section | Exact Problem | Recommended Correction |
|---|---|---|---|---|
| `AUD-ACCT-02` | **CRITICAL** | §3.4 (`Payment-Out`) | Debit leg debits `Accounts Payable (amount + discount + write_off)`, but Credit leg lists ONLY `Cash/Bank (amount), Settlement Discount Received (discount)` — omitting **`Write-Off / Round-Off Gain (write_off)`** on the Credit side! Any non-zero `write_off` produces an unbalanced journal. | Add Credit leg `Write-Off / Round-Off Gain (write_off)` (`spec-correction-patches.md` Patch 1A). |
| `AUD-ACCT-01` | **HIGH** | §3.1 (`Sales Invoice`) | Leg 1 states `Accounts Receivable = grand_total (... less TDS if receivable)` while Leg 2 also debits `TDS Receivable`. Without an explicit `InvoiceGross` definition, developers risk double-counting or dropping TDS. | Explicitly define `InvoiceGross = taxable + charges + GST + cess + TCS + round_off`, `AR (Dr) = InvoiceGross - tds`, `TDS Receivable (Dr) = tds` (Patch 1B). |
| `AUD-ACCT-04` | **HIGH** | §3.2 (`Purchase RCM`) | Does not algebraically separate `SupplierPayable` from `RCM GST Liability` for eligible vs. Sec 17(5) ineligible ITC cases. | Document explicit RCM equations for both Eligible ITC and Ineligible Sec 17(5) ITC (Patch 1C). |

### 1.2 Verified Double-Entry Posting Matrix (Every Scenario Balances to Exact `0` Ticks)

| # | Scenario | Debit Legs | Credit Legs | Balance Check | Stock Effect | Party Effect | Tax Effect |
|---|---|---|---|---|---|---|---|
| 1 | **Opening Balances** | Cash/Bank/AR/Inventory (`opening`) | AP (`opening`), `Opening Balance Equity` | $\sum Dr = \sum Cr$ | Creates Opening `stock_lots` | Sets opening AR/AP | None |
| 2 | **Sales Invoice (`Sale`)** | `AR (InvoiceGross - TDS)`, `TDS Receivable (TDS)`, `RoundOff (if <0)`, `COGS (FIFO)` | `Sales (taxable)`, `ChargeRev`, `Output CGST/SGST/IGST/Cess`, `TCS Payable`, `RoundOff (if >0)`, `Inventory (FIFO)` | Exact `0` ticks | Consumes FIFO lots + `stock_lot_allocations` | `+AR` | Output GST + TCS/TDS |
| 3 | **Purchase (`CapitalizeToInventory`)** | `Inventory (goods + freight + inelig. GST)`, `Input GST (elig.)`, `RoundOff (if >0)` | `AP (grand - TDS)`, `TDS Payable`, `RoundOff (if <0)` | Exact `0` ticks | Creates `stock_lots` at landed cost (`₹109.50`) | `+AP` | Input ITC |
| 4 | **Purchase (`Expense` Freight)** | `Inventory (goods)`, `Freight-In Expense`, `Input GST`, `RoundOff (if >0)` | `AP`, `TDS Payable`, `RoundOff (if <0)` | Exact `0` ticks | Creates `stock_lots` at goods cost (`₹104.50`) | `+AP` | Input ITC |
| 5 | **Purchase (`RCM`, Eligible ITC)** | `Inventory`, `Input GST (RCM)` | `AP (taxable - TDS)`, `TDS Payable`, `Output RCM GST Liability` | Exact `0` ticks | Creates `stock_lots` at goods cost | `+AP` (ex-GST) | RCM Liability + Input ITC |
| 6 | **Sales Return (`Credit Note`)** | `Sales Returns`, `Output GST/Cess`, `RoundOff`, `Inventory (restored FIFO)` | `AR`, `COGS (restored FIFO)` | Exact `0` ticks | Restores original sale lot (`SalesReturnRestore`) | `-AR` | Output GST reduced |
| 7 | **Purchase Return (`Debit Note`)** | `AP` | `Inventory (reversed lot)`, `Input GST`, `RoundOff / Price Variance` | Exact `0` ticks | Deducts original purchase lot (`PurchaseReturnReverse`) | `-AP` | Input ITC reversed |
| 8 | **Expense Voucher** | `Expense Account`, `Input GST (if elig.)` | `Cash/Bank` or `AP` | Exact `0` ticks | None | `+AP` (if credit) | Input ITC (if elig.) |
| 9 | **Receipt (`Payment-In`)** | `Cash/Bank (amt)`, `Discount Allowed`, `Write-Off Exp` | `AR (amt + disc + write_off)` *(excess = Advance)* | Exact `0` ticks | None | `-AR` / `+Advance` | None |
| 10 | **Payment (`Payment-Out`)** *(Corrected)* | `AP (amt + disc + write_off)` | `Cash/Bank (amt)`, `Discount Received`, `Write-Off Gain` | Exact `0` ticks | None | `-AP` / `+Advance` | None |
| 11 | **Contra Transfer (`bank_transfers`)** | `Destination Cash/Bank` | `Source Cash/Bank` | Exact `0` ticks | None | None | None |
| 12 | **Cheque Issue -> Clear -> Bounce** | Open: `Undep. Cheques`; Clear: `Bank`; Bounce: `AR` | Open: `AR`; Clear: `Undep. Cheques`; Bounce: `Undep. Cheques/Bank` | Exact `0` ticks | None | Re-opens AR on bounce | None |
| 13 | **Stock Adjustment (`Add` / `Reduce`)** | Add: `Inventory`; Reduce: `Inventory Shrinkage` | Add: `Inventory Adj Gain`; Reduce: `Inventory (FIFO)` | Exact `0` ticks | Adds lot / Consumes FIFO | None | None |
| 14 | **Reversal Entry** | Exact mirror of original `Credit` legs | Exact mirror of original `Debit` legs | Exact `0` ticks | Reverses movements & lots | Reverses allocations | Reverses tax legs |

---

## 2. Workstream E — Inventory & FIFO Audit (`G5`)

### 2.1 Lifecycle Verification (`stock_lots` & `stock_lot_allocations`)
- **Opening & Purchase Receipt:** Creates immutable `stock_movements` + `stock_lots` (`original = remaining`, `unit_cost = landed cost`).
- **FIFO Consumption:** Consumes open lots strictly ordered by `(received_at ASC, stock_lot_id ASC)`, persisting each touched layer in `stock_lot_allocations` (`Consumption`). Negative stock strictly blocked (`cached_stock_quantity_scaled >= 0` + `InsufficientStockException`).
- **Historical Sales Return Proof (`TST-STK-01`):** Proved independently in `audit_sqlite_and_accounting.py`: after `10 @ ₹600` (Opening) + `20 @ ₹104.50` (Purchase) and selling `15` units (`10 @ ₹600 + 5 @ ₹104.50 = ₹6,522.50` COGS), returning `3` units restores `3 @ ₹104.50 = ₹313.50` directly to Lot #2 via `reference_allocation_id` rather than applying a blind current average or opening cost!
- **Backdated Stock Policy (`STK-004`):** Strict v1 rejection (`BackdatedStockConflictException`) if any posted `stock_lot_allocations` exist for `item_id` with `movement_date > D`. Requires controlled reverse -> correct -> re-post workflow, guaranteeing historical COGS journals are never silently invalidated.

### 2.2 FIFO Findings Identified

| Finding ID | Severity | Section | Exact Problem | Recommended Correction |
|---|---|---|---|---|
| `AUD-FIFO-01` | **HIGH** | §4.4 (`Sales Return`) | Permits ambiguous choice ("defaulting to LIFO within that sale's own allocation rows... or user-selected lot"), allowing non-deterministic COGS across workflows. | Lock a single deterministic v1 rule: restore strictly in reverse allocation order (`lot_allocation_id DESC` within the linked sale line's allocations) (Patch 2A). |
| `AUD-FIFO-02` | **MEDIUM** | §4.5 (`Purchase Return`) | Leaves an unresolved fork ("reject in v1 OR (if policy permits) deduct remainder + FIFO"). | Lock single v1 rule: reject (`InsufficientOriginalLotException`) if `return_qty > original_lot.remaining_quantity_scaled` (Patch 2B). |

