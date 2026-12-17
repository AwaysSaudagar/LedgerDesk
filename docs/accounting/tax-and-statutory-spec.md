# LedgerDesk — Clean-Room Tax & Statutory Compliance Specification (Phase 7.5.3 Baseline)

**Document ID:** `TAX-SPEC-7.5.3`  
**Gate Coverage:** `G6` (Tax & Statutory Logic)  
**Status:** Authoritative Technical Design — **MANDATORY Chartered Accountant / GST Practitioner & Official GSTN Validator Sign-Off Required Before Client Release**  
**Related Documents:** [numeric-and-rounding-spec.md](./numeric-and-rounding-spec.md), [accounting-and-fifo-spec.md](./accounting-and-fifo-spec.md), [company-schema.sql](../database/company-schema.sql), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md), [ADR-001](../decisions/ADR-001-v1-scope-and-po-decisions.md)

> [!CAUTION]
> **NO AUTOMATIC STATUTORY COMPLIANCE CLAIM (`TAX-GATE-01`):**
> Generating GST JSON (`GSTR-1`), Excel workbooks (`Purchase Register / ITC Reconciliation`, `GSTR-3B Working Summary`), or TDS/TCS registers does **NOT** certify legal filing compliance. Do NOT seed production statutory tax rates without verified official sources and written Chartered Accountant / GST Practitioner sign-off prior to client release.

---

## 1. Core GST Calculation Engine (`TAX-RULE-01`)

### 1.1 Place-of-Supply & Intra-State vs. Inter-State Determination
- **Mandatory Place-of-Supply State Code:** Every voucher GST calculation request (`VoucherGstCalculationRequest.PlaceOfSupplyStateCode`) MUST supply a non-null, non-empty, non-whitespace GST state code so jurisdiction validation cannot be bypassed.
- **Intra-State Supply (`is_inter_state = 0`):** Company `state_code == voucher.place_of_supply_code` → levies **CGST + SGST** plus Cess (supported for all 28 Indian States and the 3 Union Territories with legislature: Jammu & Kashmir `01`, Delhi `07`, Puducherry `34`).
- **v1 UTGST Limitation (`DEC-M224-01`):** Explicit UTGST columns, value-object fields, and ledger accounts are deferred beyond v1.
  - **Restricted UTGST-Only Jurisdiction Codes (5 Union Territories without legislature):** `04` (Chandigarh), `26` (Dadra & Nagar Haveli and Daman & Diu), `31` (Lakshadweep), `35` (Andaman & Nicobar Islands), and `38` (Ladakh).
  - **No Automatic UTGST-to-SGST Substitution:** `GstCalculationEngine` **never** silently maps UTGST to SGST.
  - **Mandatory v1 Rejection:** Taxable `IntraState` vouchers (lines or charges with `TaxType = GST` and non-zero rate) for any of the five restricted codes (`04`, `26`, `31`, `35`, `38`) are explicitly rejected (`NotSupportedException`).
  - **Supported Supplies:** **Inter-state IGST** (`SupplyClassification = InterState`) involving those five jurisdiction codes and **non-taxable (`Exempt`/`NilRated`/`ZeroRated`/`NonGst`)** supplies remain supported.
- **Inter-State Supply (`is_inter_state = 1`):** Company `state_code != voucher.place_of_supply_code` → levies **IGST** plus Cess.
- Every `tax_rates` row enforces via DB `CHECK` that for `tax_type = 'GST'`, `cgst_percentage_scaled + sgst_percentage_scaled = tax_percentage_scaled` and `igst_percentage_scaled = tax_percentage_scaled`; for `ZeroRated`, `NilRated`, `Exempt`, and `NonGst`, all GST percentage columns must equal `0`.

### 1.2 Exclusive vs. Inclusive GST Formulas (Exact `decimal` Intermediate)
- **Tax-Exclusive Line (`is_tax_inclusive = 0`):**
  1. `Gross = Round(qty × unit_price)`
  2. `Discount = Round(Gross × discount_pct)` (or explicit discount amount)
  3. `Taxable = Gross - Discount`
  4. `CGST = Round(Taxable × cgst_pct)`, `SGST = Round(Taxable × sgst_pct)` *(Intra-State)* OR `IGST = Round(Taxable × igst_pct)` *(Inter-State)*
  5. `Cess = Round(Taxable × cess_pct) + Round(qty × unit_cess_amount)`
  6. `LineTotal = Taxable + CGST + SGST + IGST + Cess`
- **Tax-Inclusive Line (`is_tax_inclusive = 1`):**
  1. `ExclusiveBase = (qty × inclusive_unit_price) / (1 + total_gst_and_advalorem_cess_rate)` (excluding specific per-unit cess before back-calculation)
  2. `Discount = Round(ExclusiveBase × discount_pct)` *(matches `TST-SAL-02`)*
  3. `Taxable = Round(ExclusiveBase) - Discount`
  4. Compute CGST/SGST/IGST/Cess on `Taxable`; `LineTotal = Taxable + TotalTax`.

### 1.3 Additional Charges & Composition Scheme
- `voucher_charges` carry their own `tax_rate_id`, `sac_code_snapshot`, `itc_eligibility`, and `cost_treatment` (`CapitalizeToInventory`, `Expense`, or `Revenue`), and roll into `voucher_tax_breakups`.
- Composition dealers (`gst_registration_type = 'Composition'`) do not levy GST on outward sales invoices (`NonGst` / `0%`).

---

## 2. MRP-Based Deemed Tax (`TAX-RULE-02`)

Explicit item-level opt-in (`items.tax_calculation_mode = 'MrpDeemedTax'`, persisted per line in `voucher_lines`):
1. Scale base MRP by `unit_conversion_scaled` for secondary units (`EffectiveMrp = Mrp × conversion_factor`).
2. Compute deemed taxable base:
   $$\text{DeemedTaxableBase} = \frac{\text{EffectiveMrp}}{1 + \frac{r_{\text{gst}} + r_{\text{cess}}}{100}} \times \text{qty}$$
3. Compute GST/Cess on `DeemedTaxableBase` regardless of commercial line discount.
4. Reject any line where `commercial_line_total < deemed_tax_total` and prohibit voucher-level lump-sum discounts on vouchers containing `MrpDeemedTax` lines.

---

## 3. Purchase Reverse Charge (RCM) & ITC Eligibility (`TAX-RULE-03`)

- Every purchase line and charge records `itc_eligibility` (`EligibleInputs`, `EligibleServices`, `EligibleCapitalGoods`, `Ineligible17_5`, `IneligibleOther`, `NotApplicable`).
- **Reverse Charge (`is_reverse_charge = 1`, permitted in v1 only on inward `Purchase`, `PurchaseReturn`, and `Expense` vouchers per `DEC-M224-05`) — Explicit Calculation vs. Settlement vs. GL Separation:**
  - **M2.2.4 Statutory GST Grand Total (`VoucherTaxSummaryResult.GrandTotal`):** Includes the statutory RCM GST liability with `IsReverseCharge = true` (e.g., `TST-RCM-PUR-01`: `TotalTaxableAmount = ₹5,000`, `TotalTax.Igst = ₹900`, `GrandTotal = ₹5,900`).
  - **M2.2.5 Supplier Net AP (`vouchers.net_party_amount_money_scaled`):** Excludes RCM GST — the supplier is owed only `taxable + charges + round-off - TDS` (`₹5,000`), never the RCM tax payable to the Government.
  - **Future GL Implementation (M4):** Accounts for RCM GST separately as an output liability (`Cr Output RCM GST Liability = ₹900`), while debiting `Input GST (RCM)` when ITC-eligible (`EligibleInputs`/`EligibleServices`/`EligibleCapitalGoods`) or capitalizing/expensing the RCM tax when ineligible (`Ineligible17_5`/`IneligibleOther`). See [accounting-and-fifo-spec.md §3.2](./accounting-and-fifo-spec.md).

---

## 4. Statutory Withholding Event-Date Resolution (`TAX-01`, `PO-3`)

> [!IMPORTANT]
> **NEVER Use Invoice / Voucher Date as the Universal Statutory Withholding Date.**
> Statutory TDS and TCS obligations are triggered by distinct legal events under the Income-tax Act, 1961 (up to `2026-03-31`) and the Income-tax Act, 2025 (effective `2026-04-01`).

### 4.1 Mandatory Distinct Date Definitions (Persisted in `withholding_events`)

| Date Field | Exact Definition | Role in LedgerDesk |
|---|---|---|
| **`document_date`** | Date printed on the supplier/customer invoice or credit/debit note | Reference date on commercial document; does **not** by itself override statutory event timing |
| **`posting_date`** | Accounting date on which the journal entry is posted to the General Ledger | Controls GL period and financial statements |
| **`statutory_credit_or_debit_date`** | Date a payable sum is credited to the payee's account (or suspense account) for TDS, OR date a receivable sum is debited to the buyer's account for debit-triggered TCS | Accounting trigger leg for `CreditOrPaymentEarlier` (TDS) and `DebitOrReceiptEarlier` (TCS) |
| **`payment_or_receipt_date`** | Date cash/bank/UPI/card payment is disbursed (TDS) or consideration is received from buyer (TCS) | Cash trigger leg for advances, `PaymentOnly`, `ReceiptOnly`, and `Earlier` rules |
| **`withholding_recognition_date`** | **Authoritative statutory event date** resolving: (1) applicable statutory regime (`IT_ACT_1961` vs. `IT_ACT_2025`), (2) applicable effective-dated rule & rate, (3) threshold aggregation financial year, and (4) government deposit due date | Persisted on `withholding_events` and validated against the rule's `[effective_from, effective_to]` by SQLite trigger `trg_wht_events_insert_guard` |
| **`deposit_due_date`** | Statutory due date for depositing deducted/collected tax to the Central Government | Derived from `withholding_recognition_date` per **Income-tax Rules, 1962 (`Rule 30` TDS / `Rule 37CA` TCS)** for events `<= 2026-03-31`, and **Income-tax Rules, 2026 (`G.S.R. 198(E)`, `Rule 218`)** for events `>= 2026-04-01` (see §7.1 & `UQ-TAX-05`) |

### 4.2 TDS Statutory Trigger Rules (`TAX-01` — TDS)

1. **Standard Resident Business TDS (`CreditOrPaymentEarlier`):**
   - Applies to contractor payments (`194C`), professional/technical fees (`194J`), rent (`194I`), commission (`194H`), purchase of goods (`194Q`), and their consolidated equivalents under **Income-tax Act, 2025 Section `393`**.
   - **Rule:** `withholding_recognition_date = MIN(statutory_credit_date, payment_date)`. Crediting a suspense account is statutorily deemed a credit to the payee's account.
   - **Special Triggers:** Provisions that legally trigger on payment only (e.g., Salary `192` → `392`, `PaymentOnly`) or period-end/tenancy-end (`PeriodEndOrPayment`) are driven strictly by the rule's `trigger_event_type` enum.
2. **Advance Payments (Payment Before Invoice Credit):**
   - When an advance payment is made before any supplier invoice is credited, `payment_date < statutory_credit_date`, so TDS is recognized **immediately on `payment_date`** (`source_event_kind = 'AdvancePayment'`).
   - Per **CBDT Circular No. 13/2021** (and general advance-payment principles where GST cannot yet be separately identified), advance-payment TDS uses `calculation_base = 'WholeAdvancePayment'` (unless a verified proforma/invoice contract explicitly isolates GST and CA policy approves exclusion — tracked as an unresolved review item `UQ-TAX-01`).
   - **Duplicate-Withholding Prevention:** When the supplier invoice is later credited and allocated against that advance, `already_withheld_base_money_scaled` records the base already subjected to TDS on the advance; **TDS on the invoice is calculated ONLY on `MAX(0, invoice_taxable_base - already_withheld_base_money_scaled)`** (zero double deduction!).
3. **Invoice Credit Followed by Partial Payments:**
   - When the invoice is credited first (`statutory_credit_date < payment_date`), TDS is recognized in full on `statutory_credit_date` (`source_event_kind = 'VoucherCredit'`), reducing `vouchers.net_party_amount_money_scaled` by `tds_money_scaled`.
   - Subsequent partial or final payments allocated to that invoice MUST **NOT** re-trigger TDS (`already_withheld_base_money_scaled` + partial unique index `uq_wht_event_voucher_rule_recognition`).
4. **Statutory Recognition Unit, Multi-Invoice Payment Allocation & Idempotency (`TAX-04`):**
   - A single payment may legitimately allocate across two or more invoices governed by **different** statutory classifications or rules (e.g., one `194C` contractor invoice + one `194J` professional-services invoice, or two separate `ReceiptOnly` TCS allocations).
   - Therefore, LedgerDesk **never** restricts `withholding_events` to one row per `(payment_id, tax_kind)`. Instead, uniqueness is enforced at the exact statutory recognition unit via `payment_allocation_id` and deterministic `recognition_idempotency_key` (unique across non-reversed rows):
     - **Voucher Credit/Debit Recognition:** `Voucher:{voucher_id}:{tax_kind}:Rule:{withholding_rule_id}:Recognition` (`uq_wht_event_voucher_rule_recognition`)
     - **Payment-Allocated Recognition:** `PaymentAlloc:{payment_allocation_id}:{tax_kind}:Rule:{withholding_rule_id}:Recognition` (`uq_wht_event_payment_alloc_rule_recognition`)
     - **Unallocated Advance Payment/Receipt:** `AdvancePayment:{payment_id}:{tax_kind}:Rule:{withholding_rule_id}:Recognition` (`uq_wht_event_unalloc_advance_rule_recognition`)
     - **Reversal / Reprocessing:** Reversing a posted event appends a new `event_kind = 'Reversal'` row (`reversed_event_id = original_id`) and flips the original row `Posted -> Reversed` with **all 36 historical columns frozen (`TAX-03`)**. Because uniqueness indexes filter `WHERE status <> 'Reversed'`, controlled reprocessing after reversal is cleanly supported without overwriting history.
5. **Reversals, Credit/Debit Notes, Cancellations & Write-Offs (`TAX-03`):**
   - Posted `withholding_events` are strictly **immutable across all 36 financial, statutory, date, and rule-snapshot columns** (`trg_wht_events_update_guard`). Reversing/cancelling a voucher or advance payment prior to deposit posts an append-only `withholding_events` row (`event_kind = 'Reversal'`, `reversed_event_id`) and reverses the `TDS Payable` / `TDS Receivable` GL leg.
   - Post-deposit credit notes or settlement write-offs do **NOT** silently mutate historical posted `withholding_events`; any statutory adjustment/refund claim is recorded as a separate `event_kind = 'Adjustment'` entry subject to CA review (`UQ-TAX-02`).
6. **Regime Boundary Spanning `2026-03-31` and `2026-04-01`:**
   - **Rule:** The applicable statutory regime (`IT_ACT_1961` vs. `IT_ACT_2025`) is determined strictly by **`withholding_recognition_date`**, NOT `document_date`!
   - *Example A (Advance on `2026-03-30`, Invoice on `2026-04-05`):* Advance triggers `IT_ACT_1961` on `2026-03-30`; the incremental invoice balance on `2026-04-05` triggers `IT_ACT_2025` on `2026-04-05`.
   - *Example B (Invoice dated `2026-03-28`, Credited in books on `2026-04-02`, Paid `2026-04-10`):* `withholding_recognition_date = 2026-04-02` → governed by **`IT_ACT_2025`**! (Prior-period accrual cut-off / accounting date rules must be confirmed by CA for late-received March invoices — tracked as `UQ-TAX-03`.)

### 4.3 TCS Statutory Trigger Rules (`TAX-01` — TCS — Distinct from TDS!)

TCS provisions do **NOT** share a single trigger rule across all categories:

1. **Debit-or-Receipt Earlier (`DebitOrReceiptEarlier`):**
   - Applies to specified goods under **Section `206C(1)`** (1961 Act) / **Section `394(1)`** (2025 Act — e.g., scrap, alcoholic liquor, timber, tendu leaves, specified minerals).
   - `withholding_recognition_date = MIN(statutory_debit_date, receipt_date)`.
   - Advance receipt before invoicing triggers TCS on `receipt_date` (`AdvanceReceipt`); subsequent invoicing records `already_withheld_base_money_scaled` so TCS is collected only on the remaining uncollected balance.
2. **Receipt-Only (`ReceiptOnly`):**
   - Applies to motor vehicles / specified luxury goods (`206C(1F)`), LRS / overseas tour packages (`206C(1G)`), and historical sale of goods (`206C(1H)` strictly up to `2025-03-31`).
   - `withholding_recognition_date = receipt_date` ONLY — invoicing/debiting the buyer alone does **NOT** trigger statutory TCS liability; each partial or advance receipt triggers TCS on that receipt's applicable consideration!
   - **Finance Act, 2025 Omission of `206C(1H)`:** Section `206C(1H)` (0.1% TCS on sale of goods) was **omitted / rendered inapplicable effective `2025-04-01`**. Any historical `206C(1H)` rule MUST have `effective_to = '2025-03-31'` so it can NEVER trigger on receipts dated `>= 2025-04-01`.
3. **TCS Reversals & Buyer Refunds:**
   - Reversing a debit-triggered invoice or refunding an advance receipt creates a linked `withholding_events` (`event_kind = 'Reversal'`) reversing `TCS Payable` (if not yet deposited) or recording a CA-reviewed adjustment if already deposited (`UQ-TAX-02`).

---

## 5. Structured Withholding Rule Model (`TAX-02`, `company-schema.sql`)

All withholding logic is driven by structured, typed columns in **`withholding_tax_rules`** — never free-text parsing or loose JSON:

| Column Group | Structured Columns in `withholding_tax_rules` | Purpose |
|---|---|---|
| **Identity & Regime** | `rule_code`, `statutory_regime` (`IT_ACT_1961`/`IT_ACT_2025`), `tax_kind` (`TDS`/`TCS`), `section_code`, `table_item_ref`, `nature_classification`, `rule_version` | Exact statutory traceability (supports IT Act 2025 tabular `Table-I Sl. No.` references) |
| **Effective Window** | `effective_from`, `effective_to`, `is_active` | Historical reproducibility; once referenced by any posted event or voucher, **ALL 29 statutory, date (`effective_from`, `effective_to`), provenance (`source_url`, `source_reference`), and review (`review_status`, `reviewed_by`, `reviewed_at`) columns are permanently frozen** (`TAX-05`, `trg_wht_rules_immutable_if_referenced_update`). Only retirement (`is_active: 1 -> 0`) is permitted; any correction or date-cap requires inserting a new effective-dated `rule_version`! |
| **Eligibility & PAN** | `payer_eligibility`, `payee_eligibility`, `pan_condition` (`ValidPanFurnished` / `PanMissingOrInoperative`) | Evaluates against structured `company_profile.entity_type`, `prior_fy_turnover_band`, and `parties.entity_type`, `residency_status`, `pan_status` (enforces Sec `206AA`/`206CC` / `397` higher no-PAN rate) |
| **Trigger & Thresholds** | `trigger_event_type`, `threshold_type`, `threshold_aggregation_period`, `single_threshold_money_scaled`, `aggregate_threshold_money_scaled` | Drives credit/payment vs. debit/receipt vs. receipt-only timing and FY cumulative threshold evaluation per `(party_id, financial_year_id, section_code)` |
| **Computation & Rounding** | `calculation_base`, `rate_percentage_scaled`, `surcharge_applicable`, `cess_applicable`, `rounding_method` | Exact decimal base selection (`PreTaxTaxableValue`, `PostTaxInvoiceTotal`, `WholeAdvancePayment`, `ExcessOverThreshold`) and explicit rounding (`CurrencyDisplayScale`, `NearestRupee`, `Section288BNearestTen`, `FloorRupee`, `CeilingRupee`) |
| **Provenance & Review** | `source_url`, `source_reference`, `review_status` (`Draft`, `PendingProfessionalReview`, `ApprovedByCA`, `Superseded`), `reviewed_by`, `reviewed_at` | Prevents unapproved production seeding; requires `ApprovedByCA` before production activation |

> **No Unverified Production Seeding (`TAX-RULE-05`):** LedgerDesk MUST NOT ship unverified default TDS/TCS rates marked `ApprovedByCA`. Any initial template catalog ships in `PendingProfessionalReview` state and requires CA verification before activation in a live company.

---

## 6. GST Reporting & Export Architecture (`TAX-RULE-06`)

Raw SQL projections are NOT equivalent to GST return tables; `LedgerDesk.Reporting` applies deterministic post-processing:
- **GSTR-1:** B2B (Table 4), B2CL (Table 5 — inter-State unregistered with `grand_total > effective_b2cl_threshold`), B2CS (Table 7), CDNR/CDNUR (Table 9B), Nil/Exempt/Non-GST (Table 8), Table 12 split into **`hsn_b2b`** and **`hsn_b2c`** with AATO digit-length validation (`UpTo5Cr` → min `4`, `Above5Cr` → min `6`), Table 13 document summary.
- **Purchase Register & ITC Reconciliation (Excel):** Supplier GSTIN, invoice details, tax components, RCM flag, and `itc_eligibility` bucket for GSTR-2B reconciliation.
- **GSTR-3B Working Summary (Excel/PDF):** Table 3.1, Table 3.2, and Table 4; MUST display non-filing working-report disclaimer.

---

## 7. Official Statutory Sources Verified & Unresolved Legal Questions (`TAX-VERIFY-01`)

### 7.1 Official Sources Consulted (Date Accessed: `2026-12-12`)

| Legal Rule | Official Source URL | Provision / Reference | Effective Date | Interpretation Adopted in LedgerDesk | Mandatory CA / GST Review Requirement |
|---|---|---|---|---|---|
| **TDS Timing ("Credit or Payment, Whichever Earlier") — 1961 Act** | `https://www.incometax.gov.in/` & `https://www.indiacode.nic.in/` | Income-tax Act, 1961 — Sections `194C`, `194H`, `194I`, `194J`, `194Q` | Historical up to `2026-03-31` | Modeled via `trigger_event_type = 'CreditOrPaymentEarlier'` and `withholding_recognition_date = MIN(credit_date, payment_date)` | CA to verify section-specific exceptions (e.g., `194-IB`, `194M`, `192`) |
| **TDS & TCS Consolidation — 2025 Act** | `https://www.incometax.gov.in/` & `https://www.indiacode.nic.in/` | Income-tax Act, 2025 — Sections `392` (Salary), `393` (Non-Salary TDS Tables), `394` (TCS Table), `397` (Procedural / PAN / Higher rate framework) | **`2026-04-01`** (Tax Year 2026–27 onward) | Separate `statutory_regime = 'IT_ACT_2025'` + `table_item_ref` resolved strictly on `withholding_recognition_date >= 2026-04-01` | **Mandatory CA sign-off** on exact enacted Table Sl. No., sub-section mappings, Finance Act 2026 rates, and quarterly form codes |
| **GST Exclusion on Invoice vs. Whole Advance under TDS** | `https://www.incometax.gov.in/` (`incometaxindia.gov.in`) | **CBDT Circular No. 23/2017** (19 Jul 2017) & **CBDT Circular No. 13/2021** (30 Jun 2021, Sec `194Q`) | `2017-07-19` / `2021-07-01` | Invoice credit with separate GST uses `PreTaxTaxableValue`; advance payment before credit uses `WholeAdvancePayment` | CA to confirm applicability under IT Act, 2025 rules & advance-to-invoice GST variance adjustment (`UQ-TAX-01`) |
| **TCS Timing Distinction (Debit/Receipt vs. Receipt-Only)** | `https://www.incometax.gov.in/` & `https://www.indiacode.nic.in/` | Income-tax Act, 1961 — Sec `206C(1)` (`DebitOrReceiptEarlier`) vs. Sec `206C(1F)` / `206C(1G)` (`ReceiptOnly`); Income-tax Act, 2025 — Sec `394` | `206C` up to `2026-03-31`; Sec `394` from `2026-04-01` | Distinct `trigger_event_type` enums enforced by DB `CHECK` (`DebitOrReceiptEarlier` vs. `ReceiptOnly`) | CA to verify category-by-category trigger mapping under enacted Sec `394` Table |
| **Omission of Sec `206C(1H)` (0.1% TCS on Sale of Goods)** | `https://www.incometax.gov.in/` | **Finance Act, 2025** amendment to Sec `206C(1H)` | **`2025-04-01`** | Historical `206C(1H)` rules MUST set `effective_to = '2025-03-31'`; disabled from `2025-04-01` onward | CA to verify transitional receipt edge cases across `2025-03-31` |
| **No-PAN Higher Rate** | `https://www.incometax.gov.in/` & `https://www.indiacode.nic.in/` | Sec `206AA` / `206CC` (1961 Act); Sec `397` framework (2025 Act) | 1961 Act up to `2026-03-31`; 2025 Act from `2026-04-01` | Separate `pan_condition = 'PanMissingOrInoperative'` rules evaluated against `parties.pan_status` | CA to verify section-specific higher rate caps (e.g., 20% general vs. 5% on `194Q`/equivalent, TCS caps) (`UQ-TAX-04`) |
| **TDS & TCS Deposit Due Dates — Historical Regime (`<= 2026-03-31`)** | `https://www.incometax.gov.in/` | **Income-tax Rules, 1962 — Rule `30`** (TDS: 7th of following month; 30th April for March non-Govt; 30 days from month-end for challan-cum-statement sections) & **Rule `37CA`** (TCS: within 7 days from end of month of collection, including March → 7th April) | Historical up to `2026-03-31` | Applies strictly to `withholding_recognition_date <= 2026-03-31` | Legacy compliance confirmation for prior-year adjustments only |
| **TDS & TCS Deposit Due Dates & Quarterly Statements — Current Regime (`>= 2026-04-01`, `TAX-06`)** | `https://www.incometax.gov.in/` | **Income-tax Rules, 2026** (CBDT Notification No. **`G.S.R. 198(E)`** dated `20 March 2026` under Sec `533`, Income-tax Act, 2025): **`Rule 218`** (*Time and mode of payment to Government account of TDS/TCS* — 7th of following month; 30th April for March TDS; 30 days from month-end for Rule `218(3)` / Form `141` challan-cum-statement categories; same day for Govt without challan) & **`Rule 219`** (*Quarterly statements* — Forms `138` Salary TDS, `140` Resident Non-Salary TDS, `142` VDA, `143` TCS, `144` Non-Resident; due 31 Jul / 31 Oct / 31 Jan / 31 May) | **`2026-04-01`** | Applies strictly to `withholding_recognition_date >= 2026-04-01`; `deposit_due_date` is rule-configured per regime. **Conservative Default Pending Verbatim Gazette Check:** Until CA verifies exact wording of `Rule 218(2)` in `G.S.R. 198(E)` for **March TCS** (some summaries cite 30th April under consolidated Rule 218 while legacy Rule 37CA required 7th April), default March TCS `deposit_due_date` conservatively to **7th April** so clients never miss an earlier deadline (`UQ-TAX-05`). | **Mandatory CA verification** against verbatim `G.S.R. 198(E)` Gazette text for March TCS (`7th April` vs. `30th April`), exact `Rule 218(3)` exception list, and `Rule 219` 4-digit payment codes |
| **Statutory Tax Rounding** | `https://www.incometax.gov.in/` | **Section `288B`** (nearest ₹10, ignoring paise, ≥5 rounds up) | Active | Explicit `rounding_method` enum per rule | CA to confirm transaction-level deduction rounding (nearest ₹1 / paise) vs. challan-level Sec `288B` rounding (`UQ-TAX-06`) |
| **GSTR-1 B2CL Threshold (`₹1,00,000`)** | `https://www.cbic.gov.in/` | **CBIC Notification No. 12/2024–Central Tax** (10 Jul 2024) | **`2024-08-01`** | Effective-dated B2CL threshold setting (`> ₹1,00,000` inter-State unregistered) | GST Practitioner to confirm no later CBIC revision |
| **GSTR-1 Table 12 B2B/B2C HSN Split** | `https://www.gst.gov.in/` | **GSTN Phase-3 Table 12 Advisory** | **May 2025** return period | Split `hsn_b2b` / `hsn_b2c` + `company_profile.aato_tier` 4/6-digit validation | **Mandatory official GSTN Offline Tool JSON validation** before client release |

### 7.2 Unresolved Statutory Questions (Do NOT Guess — Pending CA Sign-Off)
- **`UQ-TAX-01`:** When TDS is deducted on a gross advance payment (`WholeAdvancePayment`, incl. implied GST) and the final tax invoice isolates GST (`PreTaxTaxableValue`), confirm exact credit/excess-TDS adjustment policy when allocating the advance.
- **`UQ-TAX-02`:** Confirm post-deposit credit-note/refund handling for already-remitted TDS/TCS (quarterly correction statement vs. credit adjustment against future payments).
- **`UQ-TAX-03`:** Confirm cut-off policy for invoices dated in March (e.g., `2026-03-28`) received and booked in April (`2026-04-02`) across the `IT_ACT_1961` → `IT_ACT_2025` transition.
- **`UQ-TAX-04`:** Confirm exact enacted Income-tax Act, 2025 section/sub-section numbers and section-specific no-PAN higher-rate caps (general 20% vs. reduced 5% caps for goods purchase / TCS equivalents) and inoperative-PAN (Aadhaar-unlinked) rules.
- **`UQ-TAX-05`:** Verify verbatim Gazette text of **CBDT Notification No. `G.S.R. 198(E)` (Income-tax Rules, 2026, dated 20 March 2026) Rule `218`** confirming whether March **TCS** deposit due date is `7th April` or `30th April` (until confirmed by CA, LedgerDesk conservatively defaults March TCS `deposit_due_date` to `7th April` while setting March non-Govt TDS to `30th April`), and confirm exact `Rule 218(3)` Form `141` exception categories and `Rule 219` 4-digit payment codes.
- **`UQ-TAX-06`:** Confirm deduction-level rounding (`NearestRupee` vs. `CurrencyDisplayScale`) vs. challan-level `Section 288B` (`NearestTen`) rounding, and confirm exact current GSTN GSTR-1 JSON schema version before M6b release.
