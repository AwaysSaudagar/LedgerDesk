# LedgerDesk — Accounting, Double-Entry Ledger & FIFO Inventory Specification (Phase 7.5.2 Baseline)

**Document ID:** `ACCT-FIFO-SPEC-7.5.2`  
**Gate Coverage:** `G4` (Accounting & GL), `G5` (Inventory & FIFO)  
**Status:** Authoritative Phase 7.5.2 Specification Baseline (Incorporates `DB-02`, `TAX-01`, `TAX-02`, Audit Patches `1A`–`2B`, and `ADR-001` `PO-1`–`PO-4`)  
**Related Documents:** [numeric-and-rounding-spec.md](./numeric-and-rounding-spec.md), [tax-and-statutory-spec.md](./tax-and-statutory-spec.md), [company-schema.sql](../database/company-schema.sql), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md)

---

## 1. Document Lifecycle, Immutability & Controlled Reversal (`ACCT-RULE-01`)

Every financial and inventory document follows one strict lifecycle:

```text
Draft ──► Validated ──► Posted ──► Reversed / Cancelled (controlled operation only)
```

1. **`Draft` / `Validated`:** Editable and deletable; has **zero** GL, party-balance, or inventory impact.
2. **`Posted`:** **Immutable.** Cannot be edited in place and cannot be deleted. Enforced by both `LedgerDesk.Application` posting services and SQLite `BEFORE INSERT`/`BEFORE UPDATE`/`BEFORE DELETE` triggers across `vouchers`, `voucher_lines`, `voucher_charges`, `voucher_tax_breakups`, `payments`, `payment_allocations`, `withholding_events`, `bank_transfers`, `stock_adjustments`, `stock_adjustment_lines`, `stock_movements`, `stock_lots`, `stock_lot_allocations`, `journal_entries`, and `journal_lines`.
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

### 3.5 Statutory Withholding Timing & Advance Payment/Receipt Posting (`TAX-01`)
Per [tax-and-statutory-spec.md §4](./tax-and-statutory-spec.md), withholding is governed by `withholding_recognition_date`, NOT blindly by `voucher_date`:
- **Advance Payment to Supplier (TDS triggered on `payment_date` before invoice):**
  - `Dr Supplier Advance / AP (party_id)`: `gross_advance` (`cash_paid + tds_withheld`)
  - `Cr Cash/Bank`: `cash_paid`
  - `Cr TDS Payable`: `tds_withheld`
  - Records a posted `withholding_events` row (`source_event_kind = 'AdvancePayment'`, `withholding_recognition_date = payment_date`). When the invoice is later credited, `already_withheld_base_money_scaled` prevents duplicate TDS deduction on the already-withheld portion.
- **Advance Receipt from Customer (TCS triggered on `receipt_date` — `ReceiptOnly` or `DebitOrReceiptEarlier`):**
  - `Dr Cash/Bank`: `gross_receipt_collected` (`advance_consideration + tcs_collected`)
  - `Cr Customer Advance / AR (party_id)`: `advance_consideration`
  - `Cr TCS Payable`: `tcs_collected`
  - Records a posted `withholding_events` row (`source_event_kind = 'AdvanceReceipt'`, `withholding_recognition_date = receipt_date`). For `ReceiptOnly` TCS rules (e.g., Sec `206C(1F)`), invoicing alone posts `tcs_money_scaled = 0`; each partial receipt recognizes TCS proportionally on `receipt_date`.

---

## 4. FIFO Inventory, Lot Immutability & Return-Cost Restoration Policy (`DB-02`, `FIFO-RULE-01`–`06`)

### 4.1 Strategy Boundary & Source of Truth (`FIFO-RULE-01`)
- **v1 Valuation Strategy:** **FIFO only**, implemented behind `IStockValuationStrategy`. Weighted Average is explicitly deferred to v2+. All calculations use exact integer ticks (`10,000` scale) and `decimal` intermediates — **zero floating-point arithmetic**.
- **Source of Truth:** Immutable `stock_movements` + identity-frozen `stock_lots` + append-only `stock_lot_allocations`. `items.cached_stock_quantity_scaled` is a transactional cache reconciled against `SUM(stock_movements.quantity_delta_scaled)` and `SUM(stock_lots.remaining_quantity_scaled)`.

### 4.2 Stock Lot Protection & Exact Write Order (`DB-02`, `FIFO-RULE-02`)
1. **Immutable Lot Identity Fields (Frozen by `trg_stock_lots_immutable_update`):** `stock_lot_id`, `item_id`, `source_movement_id`, `original_quantity_scaled`, `unit_cost_money_scaled`, `received_at`, and `created_at` can **NEVER** be modified after insertion, and `stock_lots` rows can **NEVER** be deleted.
2. **Valid Source Movement Guarantee (`trg_stock_lots_insert_guard`):** Every new `stock_lots` row MUST start with `remaining_quantity_scaled = original_quantity_scaled`, reference an active non-reversed inbound `stock_movements` row (`Opening`, `Purchase`, `AdjustmentAdd`, or unlinked `SalesReturn`) whose `item_id`, `quantity_delta_scaled`, `unit_cost_money_scaled`, and `movement_date` match identically, and reside in an `Open` financial year.
3. **Mandatory Transactional Write Order for Every Lot Change:**
   - Step 1: Insert immutable `stock_movements` row (validated against `Open` FY & date range).
   - Step 2: Insert append-only `stock_lot_allocations` row(s) (`trg_stock_lot_allocations_insert_guard` validates FY open, matching `item_id`, exact matching `unit_cost_money_scaled`, sufficient `remaining_quantity_scaled` for outbound/return-reverse, and return-reference bounds).
   - Step 3: Update `stock_lots.remaining_quantity_scaled` — **`trg_stock_lots_immutable_update` algebraically verifies that `NEW.remaining_quantity_scaled` equals:**
     $$\text{original\_quantity\_scaled} - \sum_{\text{Consumption, PurchaseReturnReverse, AdjustmentReduce, ReversalConsume}} q + \sum_{\text{SalesReturnRestore, ReversalRestore}} q$$
   - Any unauthorized direct `UPDATE stock_lots SET remaining_quantity_scaled = ...` without a matching allocation row is immediately rejected (`STOCK_LOT_ALLOCATION_MISMATCH`).
4. **Application-Level Transaction Checks (Beyond SQLite Triggers):** `LedgerDesk.Application` additionally enforces inside `BEGIN IMMEDIATE`: (a) strict FIFO consumption ordering `(received_at ASC, stock_lot_id ASC)`, (b) deterministic `lot_allocation_id DESC` selection for partial sales returns, (c) backdated movement rejection (`FIFO-RULE-06`), (d) largest-remainder freight capitalization conservation across multi-line purchases, and (e) syncing `items.cached_stock_quantity_scaled` with `SUM(stock_lots.remaining_quantity_scaled)`.
5. **Cross-FY Carryover Compatibility:** Consuming remaining quantity of a lot purchased in a prior `Locked` financial year during a new `Open` financial year is explicitly supported because FY locking is enforced on the *new* movement/allocation row rather than blocking valid decrements on carryover lots.

### 4.3 Deterministic Outbound FIFO Consumption (`FIFO-RULE-03`)
- For `Sale` and `AdjustmentReduce`, query open lots for `item_id` with `remaining_quantity_scaled > 0`, ordered strictly by **`(received_at ASC, stock_lot_id ASC)`**.
- Follow the 3-step write order above (`stock_movements` → `stock_lot_allocations` → `stock_lots.remaining_quantity_scaled`).
- If total available stock `< required quantity`, abort with `InsufficientStockException` (v1 prohibits negative inventory).

### 4.4 Deterministic Partial, Repeated & Reversed Sales Return Restoration (`FIFO-RULE-04` — *Patch 2A*)
1. **Linked Sales Return (Primary v1 Rule):**
   - Query the original sale movement's `stock_lot_allocations` (`allocation_kind = 'Consumption'`) ordered strictly in **reverse allocation order (`lot_allocation_id DESC`)**.
   - Compute each allocation's remaining restorable balance as: `orig.quantity_scaled - SUM(SalesReturnRestore + ReversalRestore referencing orig) + SUM(ReversalConsume reversing those restores)`.
   - Restore deterministically in `lot_allocation_id DESC` order by inserting `SalesReturnRestore` rows (`reference_allocation_id = orig.lot_allocation_id`, preserving exact original `unit_cost_money_scaled`) and updating `stock_lots.remaining_quantity_scaled`.
   - **Repeated Returns:** Multiple sequential partial returns against the same sale naturally exhaust remaining un-returned quantities across allocations and reject any excess via `STOCK_RETURN_EXCEEDS_CONSUMED`.
   - **Reversing a Posted Sales Return:** Does NOT delete or rewrite the prior return; instead posts a reversing `stock_movements` row (`Reversal`, `-qty`), inserts a `ReversalConsume` allocation (`reference_allocation_id = prior_sales_return_restore_allocation_id`), decrements `stock_lots.remaining_quantity_scaled`, and posts an equal-and-opposite reversal journal entry — restoring restorable eligibility on the original sale cleanly.
2. **Unlinked Sales Return (Controlled Fallback):**
   - Creates a new `stock_lots` layer via an inbound `SalesReturn` `stock_movements` row valued at the most recent known purchase unit cost (or item opening/default purchase cost) AND writes an explicit `audit_logs` entry (`reason = 'UnlinkedSalesReturnFallbackCost'`).

### 4.5 Strict Purchase Return & Inbound Reversal Lot Rule (`FIFO-RULE-05` — *Patch 2B*)
1. **Linked Purchase Return (Primary v1 Rule):**
   - Locate the `stock_lots` row created by the original purchase line.
   - If `return_qty <= original_lot.remaining_quantity_scaled`, insert `stock_movements` (`PurchaseReturn`, `-qty`), insert `stock_lot_allocations` (`PurchaseReturnReverse`), and update `stock_lots.remaining_quantity_scaled`.
   - If `return_qty > original_lot.remaining_quantity_scaled`, **reject** (`InsufficientOriginalLotException` in Application + `STOCK_OVER_CONSUMPTION` in SQLite).
2. **Reversing a Posted Purchase or `AdjustmentAdd`:**
   - Allowed ONLY if the created lot is completely unconsumed (`remaining_quantity_scaled == original_quantity_scaled`). Reversal inserts a `Reversal` movement (`-original_qty`), inserts a `ReversalConsume` allocation (zeroing `remaining_quantity_scaled` while preserving the immutable lot history), and reverses the GL entry. If any portion of the lot was already sold, the subsequent sales must be reversed first.
3. **Unlinked Purchase Return:** Consume via standard FIFO (`received_at ASC, stock_lot_id ASC`) and log `UnlinkedPurchaseReturnFallbackFifo` in `audit_logs`.

### 4.6 Backdated Stock Movement Policy (`FIFO-RULE-06`, `STK-004`)
- **Strict Integrity Rejection:** A new stock movement dated `D` for `item_id` MUST be rejected (`BackdatedStockConflictException`) if any non-reversed `stock_lot_allocations` exist for `item_id` with `movement_date > D`, preventing silent invalidation of posted COGS journal entries.
- **Controlled Correction Path:** Reverse subsequent affected vouchers in reverse chronological order, post the corrected historical transaction, and re-post.

