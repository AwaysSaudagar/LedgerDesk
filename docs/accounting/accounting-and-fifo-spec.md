# LedgerDesk — Accounting, Double-Entry Ledger & FIFO Inventory Specification (Phase 7.5.1 Baseline)

**Document ID:** `ACCT-FIFO-SPEC-7.5.1`  
**Gate Coverage:** `G4` (Accounting & GL), `G5` (Inventory & FIFO)  
**Status:** Authoritative Phase 7.5.1 Specification Baseline (Incorporates Audit Patches `1A`, `1B`, `1C`, `2A`, `2B` and `ADR-001` `PO-1`–`PO-4`)  
**Related Documents:** [numeric-and-rounding-spec.md](./numeric-and-rounding-spec.md), [tax-and-statutory-spec.md](./tax-and-statutory-spec.md), [company-schema.sql](../database/company-schema.sql), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md)

---

## 1. Document Lifecycle, Immutability & Controlled Reversal (`ACCT-RULE-01`)

Every financial and inventory document follows one strict lifecycle:

```text
Draft ──► Validated ──► Posted ──► Reversed / Cancelled (controlled operation only)
```

1. **`Draft` / `Validated`:** Editable and deletable; has **zero** GL, party-balance, or inventory impact.
2. **`Posted`:** **Immutable.** Cannot be edited in place and cannot be deleted. Enforced by both `LedgerDesk.Application` posting services and SQLite `BEFORE INSERT`/`BEFORE UPDATE`/`BEFORE DELETE` triggers across `vouchers`, `voucher_lines`, `voucher_charges`, `voucher_tax_breakups`, `payments`, `payment_allocations`, `bank_transfers`, `stock_adjustments`, `stock_adjustment_lines`, `stock_movements`, `stock_lot_allocations`, `journal_entries`, and `journal_lines`.
3. **`Reversed` / `Cancelled`:** Permitted only via a controlled reversal workflow inside a single `BEGIN IMMEDIATE` transaction that:
   - Rejects reversal if the document's financial year is `Locked`.
   - Requires a non-empty `reversal_reason`.
   - Inserts and posts an equal-and-opposite **Reversal Journal Entry** (`posting_action = 'Reverse'`, linked via `reversed_entry_id`) and marks the original journal entry `status = 'Reversed'` (with all other columns unchanged).
   - Marks linked `payment_allocations` as `is_reversed = 1` and recomputes affected voucher `cached_paid_money_scaled`, `cached_balance_money_scaled`, and `cached_payment_status`.
   - Inserts reversing `stock_movements` and reversing `stock_lot_allocations`, updating `stock_lots.remaining_quantity_scaled` and `items.cached_stock_quantity_scaled`.
   - Appends an immutable `audit_logs` record (`previous_state_json`, `new_state_json`, `reason`, `operator_id`).
   - Preserves original document numbers for statutory continuity (e.g., GSTR-1 Table 13 cancelled count).

---

## 2. Eleven-Step Atomic Journal Posting Protocol (`ACCT-RULE-02`)

Every posting operation (`OpeningBalance`, `Voucher`, `Payment`, `BankTransfer`, `StockAdjustment`, `ManualJournal`, `Reversal`) MUST execute inside a single SQLite `BEGIN IMMEDIATE` write transaction via `IUnitOfWork`:

1. **Begin Write Transaction:** Acquire exclusive SQLite write lock (`BEGIN IMMEDIATE`).
2. **Validate Document State:** Confirm source document exists in `Draft`/`Validated` (or `Posted` for Reversal) and has all required lines/accounts.
3. **Validate Financial Year:** Confirm `financial_years.status = 'Open'` and transaction date falls inclusively within `[start_date, end_date]`. Reject immediately if `Locked` or out-of-range.
4. **Enforce Idempotency / No Duplicate Posting:** Construct deterministic `posting_key` (e.g., `Voucher:{id}:Post`, `Voucher:{id}:Reverse`, `Payment:{id}:Post`, `BankTransfer:{id}:Post`, `StockAdjustment:{id}:Post`) and `posting_action` (`'Post'` or `'Reverse'`). Enforced by BOTH `UNIQUE(posting_key)` AND partial unique index `uq_journal_entries_source_action` on `(source_type, source_id, posting_action)` so two different keys can never double-post the same source event (`AUD-DB-04`).
5. **Allocate Sequential Numbers:** Allocate `voucher_number` / `entry_number` from `document_series` inside the same write transaction.
6. **Insert Journal Header (`Draft`):** Insert into `journal_entries` strictly with `status = 'Draft'` (direct insert as `Posted` is blocked by `trg_journal_entries_insert_guard`).
7. **Insert Journal Lines:** Insert all Debit and Credit lines (`debit > 0 XOR credit > 0`).
8. **Verify Exact Balance in C#:** Accumulate `debit_money_scaled` and `credit_money_scaled` using `checked` / `decimal` — abort if line count `< 2` or $\sum \text{Dr} \neq \sum \text{Cr}$ (tolerance = `0` storage ticks).
9. **Transition Journal to `Posted`:** `UPDATE journal_entries SET status = 'Posted', posted_at = @utc WHERE journal_entry_id = @id` (SQLite trigger `trg_journal_entries_draft_update_guard` independently re-verifies FY Open, date in FY, `>= 2` lines, and `SUM(Dr) == SUM(Cr)`).
10. **Finalize Source, Inventory & Caches:** Transition source document to `Posted` (note: child lines/charges/breakups are inserted while Draft before transitioning header to `Posted`), persist `stock_movements`/`stock_lots`/`stock_lot_allocations`, update transactional caches (`items.cached_stock_quantity_scaled`, `vouchers.cached_paid_money_scaled`, `cached_balance_money_scaled`, `cached_payment_status`, `payments.cached_unallocated_money_scaled`), and append `audit_logs`.
11. **Commit:** `COMMIT`. Any exception at steps 2–10 performs a complete `ROLLBACK`.

### 2.1 Polymorphic `(source_type, source_id)` Integrity Policy
SQLite cannot declare conditional foreign keys across multiple parent tables for a polymorphic `(source_type, source_id)` column pair. LedgerDesk enforces source validity via three controls:
1. All GL writes route exclusively through `JournalPostingService` inside `LedgerDesk.Application`.
2. `uq_journal_entries_source_action (source_type, source_id, posting_action)` prevents duplicate posting per source action.
3. Integration tests and diagnostic reconciliation queries assert every non-manual `journal_entries(source_type, source_id)` resolves to an existing parent row.

---

## 3. Authoritative Double-Entry Posting Matrices (`ACCT-RULE-03`)

Every matrix below is algebraically closed and balances to **exact `0` storage ticks**. Cheque lifecycle posting rows (`Undeposited Cheques`, `Cheque Cleared`, `Cheque Bounced`) are **excluded from v1** per [ADR-001 `PO-1`](../decisions/ADR-001-v1-scope-and-po-decisions.md).

### 3.1 Sales Invoice (`Voucher:Sale`) — *Incorporates Patch 1B (`AUD-ACCT-01`)*
Define:
$$\text{InvoiceGross} = \text{taxable\_total} + \text{charges\_taxable\_total} + \text{output\_gst} + \text{output\_cess} + \text{tcs\_money\_scaled} + \text{round\_off\_money\_scaled}$$
$$\text{NetReceivable (AR)} = \text{InvoiceGross} - \text{tds\_money\_scaled}$$

| Leg | Account | Side | Exact Amount |
|---|---|---|---|
| 1 | Accounts Receivable (`party_id`) | **Debit** | `NetReceivable` (`vouchers.net_party_amount_money_scaled`) |
| 2 | TDS Receivable *(if `tds_money_scaled > 0`)* | **Debit** | `tds_money_scaled` |
| 3 | Round-Off Expense *(if `round_off < 0`)* | **Debit** | `|round_off_money_scaled|` |
| 4 | Sales Revenue | **Credit** | `taxable_total` (net of line discounts) |
| 5 | Charge Revenue *(if `voucher_charges`)* | **Credit** | `charges_taxable_total` |
| 6 | Output CGST / SGST / IGST / Cess | **Credit** | Each tax component (`cgst`, `sgst`, `igst`, `cess`) |
| 7 | TCS Payable *(if `tcs_money_scaled > 0`)* | **Credit** | `tcs_money_scaled` |
| 8 | Round-Off Income *(if `round_off > 0`)* | **Credit** | `round_off_money_scaled` |
| 9 | Cost of Goods Sold (COGS) *(Goods lines)* | **Debit** | Sum of FIFO `stock_lot_allocations.total_cost_money_scaled` |
| 10 | Inventory Asset *(Goods lines)* | **Credit** | Equal FIFO COGS total |

*Balance Proof:* $\text{Dr}(\text{AR} + \text{TDS Recv} + \text{RO}_{<0}) = \text{InvoiceGross} + \text{RO}_{<0} \equiv \text{Cr}(\text{Sales} + \text{Charges} + \text{GST/Cess} + \text{TCS} + \text{RO}_{>0})$, and $\text{Dr}(\text{COGS}) \equiv \text{Cr}(\text{Inventory})$.

### 3.2 Purchase Invoice (`Voucher:Purchase`) — *Incorporates Patch 1C (`AUD-ACCT-04`)*

#### Case A — Standard Forward-Charge Purchase (`is_reverse_charge = 0`)
Define `InvoiceGross = goods_taxable + freight_taxable + input_gst_total + input_cess_total + tcs_money_scaled + round_off_money_scaled` and `NetPayable (AP) = InvoiceGross - tds_money_scaled`:
- **Freight Capitalized (`cost_treatment = 'CapitalizeToInventory'`):**
  - **Debit:** Inventory Asset = `goods_taxable + freight_taxable + ineligible_gst_cess`; Input GST/Cess = `eligible_gst_cess`; TCS Receivable *(if supplier charged TCS)* = `tcs_money_scaled`; Round-Off Expense *(if `round_off > 0`)* = `round_off`.
  - **Credit:** Accounts Payable (`party_id`) = `NetPayable` (`vouchers.net_party_amount_money_scaled`); TDS Payable *(if `tds > 0`)* = `tds_money_scaled`; Round-Off Income *(if `round_off < 0`)* = `|round_off|`.
- **Freight Expensed (`cost_treatment = 'Expense'`):**
  - Identical to above, except **Debit** Inventory Asset = `goods_taxable (+ ineligible_goods_gst)` and **Debit** Freight-In Expense = `freight_taxable (+ ineligible_freight_gst)`.

#### Case B — Purchase under Reverse Charge (`is_reverse_charge = 1`)
Under GST Reverse Charge, RCM GST is payable to the Government, **NOT** to the supplier:
$$\text{SupplierPayable (AP)} = \text{goods\_taxable} + \text{freight\_taxable} + \text{round\_off\_money\_scaled} - \text{tds\_money\_scaled}$$
- **Eligible ITC:**
  - **Debit:** Inventory Asset (`goods_taxable [+ capitalized freight]`), Freight-In Expense *(if expensed)*, Input GST (RCM) (`rcm_gst_total`), Round-Off Expense *(if `round_off > 0`)*.
  - **Credit:** Accounts Payable (`party_id`: `SupplierPayable`), TDS Payable *(if `tds > 0`) = `tds_money_scaled`*, Output RCM GST Liability (`rcm_gst_total`), Round-Off Income *(if `round_off < 0`)*.
- **Ineligible ITC (Sec 17(5) / IneligibleOther):**
  - **Debit:** Inventory Asset / Expense (`goods_taxable + freight + rcm_gst_total` capitalized/expensed per cost treatment), Round-Off Expense *(if `round_off > 0`)*.
  - **Credit:** Accounts Payable (`party_id`: `SupplierPayable`), TDS Payable *(if `tds > 0`) = `tds_money_scaled`*, Output RCM GST Liability (`rcm_gst_total`), Round-Off Income *(if `round_off < 0`)*.

*Balance Proof:* Both Eligible and Ineligible RCM entries balance identically to `0` storage ticks, and `AP` equals `SupplierPayable` (`vouchers.net_party_amount_money_scaled`).

### 3.3 Sales Return (`Voucher:SalesReturn`) & Purchase Return (`Voucher:PurchaseReturn`)
- **Sales Return (Credit Note):** Reverses Sales Revenue, Output CGST/SGST/IGST/Cess, Round-Off, any applicable TCS Payable / TDS Receivable, and Credits Accounts Receivable (`party_id`: `net_party_amount_money_scaled`); simultaneously **Debits Inventory** and **Credits COGS** for the exact **original sale's restored FIFO cost** (`stock_lot_allocations`).
- **Purchase Return (Debit Note):** **Debits Accounts Payable** (`party_id`: `net_party_amount_money_scaled`), **Credits Inventory** (at the reversed original purchase lot cost), **Credits Input GST** (or reverses RCM liability if applicable), posts any lot-cost vs. return-price variance cleanly to `Purchase Return Variance`, and posts Round-Off to `Round Off`.

### 3.4 Receipts, Payments, Contra Transfers, Expenses, Opening Balances & Stock Adjustments — *Incorporates Patch 1A (`AUD-ACCT-02`)*

| Event | Debit Leg(s) | Credit Leg(s) |
|---|---|---|
| **Opening Balances (`PO-4`)** | Cash / Bank / Accounts Receivable (`party_id`) / Inventory Asset (`opening stock`) | Accounts Payable (`party_id`), `Opening Balance Equity` |
| **Receipt (`Payment-In`: Cash/Bank/UPI/Card)** | Cash/Bank (`amount`), Settlement Discount Allowed (`discount`), Write-Off Expense (`write_off`) | Accounts Receivable (`party_id`: `amount + discount + write_off`) *(any unallocated excess remains as Party Credit Advance)* |
| **Payment-Out (`Payment`: Cash/Bank/UPI/Card)** *(Corrected Patch 1A)* | Accounts Payable (`party_id`: `amount + discount + write_off`) | Cash/Bank (`amount`), Settlement Discount Received (`discount`), **Write-Off / Round-Off Gain (`write_off`)** |
| **Contra Transfer (`bank_transfers`)** | Destination Cash/Bank (`to_account_id`: `amount`) | Source Cash/Bank (`from_account_id`: `amount`) |
| **Expense Voucher (Cash/Bank)** | Expense Account (`expense_categories.account_id`), Input GST *(if eligible)* | Cash/Bank (`amount`), TDS Payable *(if `tds > 0`)*, RCM GST Liability *(if RCM)* |
| **Expense Voucher (Credit / Party)** | Expense Account (`expense_categories.account_id`), Input GST *(if eligible)* | Accounts Payable (`party_id`: `net_party_amount`), TDS Payable *(if `tds > 0`)*, RCM GST Liability *(if RCM)* |
| **Stock Adjustment (`AdjustmentReduce`)** | Inventory Shrinkage / Adjustment Loss (`FIFO allocated cost`) | Inventory Asset (`FIFO allocated cost`) |
| **Stock Adjustment (`AdjustmentAdd`)** | Inventory Asset (`qty × unit_cost`) | Inventory Adjustment Gain |
| **Manual Journal Entry** | User-specified accounts (incl. manual depreciation in v1) | User-specified accounts ($\sum Dr \equiv \sum Cr$) |

---

## 4. FIFO Inventory & Return-Cost Restoration Policy (`FIFO-RULE-01`–`06`)

### 4.1 Strategy Boundary (`FIFO-RULE-01`)
- **v1 Valuation Strategy:** **FIFO only**, implemented behind `IStockValuationStrategy`. Weighted Average is explicitly deferred to v2+.
- **Source of Truth:** Immutable `stock_movements` + `stock_lots` + immutable `stock_lot_allocations`. `items.cached_stock_quantity_scaled` is a transactional cache reconciled against `SUM(stock_movements.quantity_delta_scaled)` and `SUM(stock_lots.remaining_quantity_scaled)`.

### 4.2 Inbound Lot Creation (`FIFO-RULE-02`)
- `Opening`, `Purchase`, and `AdjustmentAdd` movements create one `stock_lots` row with `original_quantity_scaled = remaining_quantity_scaled = quantity_delta_scaled` and `unit_cost_money_scaled` (landed unit cost after freight capitalization and ineligible-ITC rules).
- When allocating a voucher-level capitalized freight charge across multiple purchase item lines, use **largest-remainder allocation** (`NUM-RULE-03 #5`) so $\sum \text{line\_landed\_cost} \equiv \text{Inventory Asset Debit}$ to the exact storage tick.

### 4.3 Deterministic Outbound FIFO Consumption (`FIFO-RULE-03`)
- For `Sale` and `AdjustmentReduce`, query open lots for `item_id` with `remaining_quantity_scaled > 0`, ordered strictly by **`(received_at ASC, stock_lot_id ASC)`**.
- Consume sequentially until the required quantity is satisfied; for each consumed layer:
  1. Decrement `stock_lots.remaining_quantity_scaled`.
  2. Insert an immutable `stock_lot_allocations` row (`allocation_kind = 'Consumption'` or `'AdjustmentReduce'`) recording `stock_lot_id`, `movement_id`, `quantity_scaled`, `unit_cost_money_scaled`, and `total_cost_money_scaled`.
- If total available stock `< required quantity`, abort with `InsufficientStockException` (v1 prohibits negative inventory).

### 4.4 Deterministic Partial Sales Return Restoration (`FIFO-RULE-04` — *Incorporates Patch 2A, `AUD-FIFO-01`*)
1. **Linked Sales Return (Original Sale Line Known — Primary v1 Rule):**
   - Query the original sale movement's `stock_lot_allocations` (`allocation_kind = 'Consumption'`) ordered strictly in **reverse allocation order (`lot_allocation_id DESC`)** (LIFO within that specific sale line's consumed layers).
   - For each allocation row, restore up to its un-returned quantity (`consumed_qty - previously_restored_qty_referencing_this_allocation`) until returned quantity `Q_ret` is satisfied:
     - Increment `stock_lots.remaining_quantity_scaled` on the original `stock_lot_id` (bounded by `remaining_quantity_scaled <= original_quantity_scaled`).
     - Insert an immutable `stock_lot_allocations` row (`allocation_kind = 'SalesReturnRestore'`, `reference_allocation_id = original_lot_allocation_id`, preserving exact original `unit_cost_money_scaled`).
   - This guarantees 100% deterministic, reproducible COGS reversal across all UI and batch workflows (e.g., `TST-STK-01` restores `3` units from `alloc#2 @ ₹104.50` automatically).
2. **Unlinked Sales Return (Original Sale Unavailable — Controlled Fallback):**
   - Create a new `stock_lots` layer valued at the most recent known purchase unit cost (or item opening/default purchase cost if none exists) AND write an explicit `audit_logs` record (`reason = 'UnlinkedSalesReturnFallbackCost'`).

### 4.5 Strict Purchase Return Lot Rule (`FIFO-RULE-05` — *Incorporates Patch 2B, `AUD-FIFO-02`*)
1. **Linked Purchase Return (Original Purchase Line Known — Primary v1 Rule):**
   - Locate the `stock_lots` row created by the original purchase line.
   - If `return_qty <= original_lot.remaining_quantity_scaled`, deduct directly from that purchase lot and record `stock_lot_allocations` (`allocation_kind = 'PurchaseReturnReverse'`).
   - If `return_qty > original_lot.remaining_quantity_scaled`, **reject in v1 with `InsufficientOriginalLotException`** (returning goods already sold breaks physical lot cost traceability).
2. **Unlinked Purchase Return:** Consume via standard FIFO (`received_at ASC, stock_lot_id ASC`) and record an explicit audit record (`reason = 'UnlinkedPurchaseReturnFallbackFifo'`).

### 4.6 Backdated Stock Movement Policy (`FIFO-RULE-06`, `STK-004`)
- **Strict Integrity Rejection:** A new stock movement dated `D` for `item_id` MUST be rejected (`BackdatedStockConflictException`) if any non-reversed `stock_lot_allocations` exist for `item_id` with `movement_date > D`, because inserting an earlier layer or consumption would silently invalidate already-posted COGS journal entries.
- **Controlled Correction Path:** Reverse subsequent affected vouchers in reverse chronological order, post the corrected historical transaction, and re-post — preserving an unbroken, auditable general ledger.

