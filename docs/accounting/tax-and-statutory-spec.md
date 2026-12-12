# LedgerDesk — Clean-Room Tax & Statutory Compliance Specification (Phase 7.5.1 Baseline)

**Document ID:** `TAX-SPEC-7.5.1`  
**Gate Coverage:** `G6` (Tax & Statutory Logic)  
**Status:** Authoritative Technical Design — **MANDATORY CA / GST Practitioner & Official GSTN Validator Sign-Off Required Before Client Release**  
**Related Documents:** [numeric-and-rounding-spec.md](./numeric-and-rounding-spec.md), [accounting-and-fifo-spec.md](./accounting-and-fifo-spec.md), [company-schema.sql](../database/company-schema.sql), [ADR-001](../decisions/ADR-001-v1-scope-and-po-decisions.md)

> [!CAUTION]
> **NO AUTOMATIC STATUTORY COMPLIANCE CLAIM (`TAX-GATE-01`):**
> Generating GST JSON (`GSTR-1`), Excel workbooks (`Purchase Register / ITC Reconciliation`, `GSTR-3B Working Summary`), or TDS/TCS registers does **NOT** certify legal filing compliance. Every statutory rate catalog, threshold, effective date, and export schema MUST be verified against current official CBIC/GSTN/CBDT publications and signed off by a qualified Chartered Accountant or GST Practitioner prior to production client release.

---

## 1. Core GST Calculation Engine (`TAX-RULE-01`)

### 1.1 Place-of-Supply & Intra-State vs. Inter-State Determination
- **Intra-State Supply (`is_inter_state = 0`):** Company `state_code == voucher.place_of_supply_code` → levies **CGST + SGST** (or UTGST where applicable) plus Cess.
- **Inter-State Supply (`is_inter_state = 1`):** Company `state_code != voucher.place_of_supply_code` → levies **IGST** plus Cess.
- Every `tax_rates` row enforces via DB `CHECK` that for `tax_type = 'GST'`, `cgst_percentage_scaled + sgst_percentage_scaled = tax_percentage_scaled` and `igst_percentage_scaled = tax_percentage_scaled`; for `ZeroRated`, `NilRated`, `Exempt`, and `NonGst`, all GST percentage columns must be `0`.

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
  2. `Discount = Round(ExclusiveBase × discount_pct)` *(discount applied to exclusive taxable base; matches `TST-SAL-02`)*
  3. `Taxable = Round(ExclusiveBase) - Discount`
  4. Compute CGST/SGST/IGST/Cess on `Taxable` and sum `LineTotal = Taxable + TotalTax`.

### 1.3 Additional Charges (`voucher_charges`)
- Charges (e.g., Freight, Packing) carry their own `tax_rate_id`, `sac_code_snapshot`, `itc_eligibility`, and `cost_treatment` (`CapitalizeToInventory`, `Expense`, or `Revenue`).
- Charge tax components are computed with the same intra/inter-state rules and rolled into `voucher_tax_breakups` alongside line-item taxes.

### 1.4 Composition Scheme (`company_profile.gst_registration_type = 'Composition'`)
- Composition dealers do not charge GST on outward sales invoices (`tax_type = 'NonGst'` / `0%` on outward bills). Composition turnover tax reporting is informational and requires CA verification before release.

---

## 2. MRP-Based Deemed Tax (`TAX-RULE-02`)

For specific notified goods where GST is statutorily assessed on Maximum Retail Price (MRP) rather than discounted selling price, LedgerDesk provides an explicit **item-level opt-in** (`items.tax_calculation_mode = 'MrpDeemedTax'`, persisted per line in `voucher_lines.tax_calculation_mode` and `mrp_money_scaled`):

1. **Unit-Scaled MRP:** When billing in a secondary unit, scale base MRP by `unit_conversion_scaled` (`EffectiveMrp = Mrp × conversion_factor`).
2. **Deemed Taxable Value:**
   $$\text{DeemedTaxableBase} = \frac{\text{EffectiveMrp}}{1 + \frac{r_{\text{gst}} + r_{\text{cess}}}{100}} \times \text{qty}$$
3. **Deemed Tax Components:** Compute CGST/SGST/IGST/Cess on `DeemedTaxableBase` (irrespective of commercial line discount).
4. **Validation Guard:** Reject any line where `commercial_line_total < deemed_tax_total` (prevents negative implied exclusive selling price) and prohibit voucher-level lump-sum discounts on vouchers containing `MrpDeemedTax` lines.

---

## 3. Purchase Reverse Charge (RCM) & ITC Eligibility (`TAX-RULE-03`)

- Every purchase line and charge records `itc_eligibility` (`EligibleInputs`, `EligibleServices`, `EligibleCapitalGoods`, `Ineligible17_5`, `IneligibleOther`, or `NotApplicable`).
- **Forward Charge Eligible ITC:** Debited to `Input CGST/SGST/IGST/Cess` (excluded from inventory/expense cost).
- **Forward Charge Ineligible ITC (`Ineligible17_5` / `IneligibleOther`):** Capitalized into Inventory cost or expensed per `cost_treatment` (never debited to recoverable Input GST).
- **Reverse Charge (`is_reverse_charge = 1`):**
  - RCM GST is excluded from `vouchers.net_party_amount_money_scaled` (supplier is paid taxable + charges + round-off - TDS only).
  - Credited to `Output RCM GST Liability`.
  - Debited to `Input GST (RCM)` if eligible, or capitalized/expensed if `Ineligible17_5`/`IneligibleOther` (see [accounting-and-fifo-spec.md §3.2](./accounting-and-fifo-spec.md)).

---

## 4. Effective-Dated Tax Rates & Withholding Tax (`TDS` / `TCS`) (`TAX-RULE-04`, `PO-3`)

Per [ADR-001 `PO-3`](../decisions/ADR-001-v1-scope-and-po-decisions.md), **effective-dated TDS/TCS is included in v1**, subject to mandatory CA/tax practitioner review.

1. **Non-Destructive Rate History:**
   - Both `tax_rates` and `withholding_tax_rates` carry `effective_from`, `effective_to`, `source_reference`, and `is_active`.
   - Rate changes create a **new row** with a new `effective_from` and close `effective_to` on the superseded row. Historical vouchers preserve rate snapshots (`gst_percentage_snapshot_scaled`, `tds_percentage_snapshot_scaled`, `tcs_percentage_snapshot_scaled`) and are never altered retroactively.
2. **Withholding Rule Schema (`withholding_tax_rates`):**
   - Stores `applicable_act` (e.g., `'Income-tax Act, 1961'` vs. `'Income-tax Act, 2025'`), `tax_kind` (`'TDS'` | `'TCS'`), `section_code`, `statutory_reference`, `nature_classification`, `effective_from`, `effective_to`, `single_threshold_money_scaled`, `aggregate_threshold_money_scaled`, `rate_percentage_scaled`, `calculation_base` (`'PreTaxTaxableValue'` | `'PostTaxInvoiceTotal'`), `eligibility_conditions_json`, `source_reference`, and `rule_version`.
3. **Transition Across FY Boundary (`2026-03-31` → `2026-04-01`):**
   - Vouchers dated `<= 2026-03-31` resolve rules under `Income-tax Act, 1961`; vouchers dated `>= 2026-04-01` resolve rules under `Income-tax Act, 2025`.
   - Exact seeded rates, thresholds, and annual Finance Act amendments MUST be signed off by a qualified Chartered Accountant prior to production seeding.

---

## 5. GST Reporting & Export Architecture (`TAX-RULE-05`)

Raw SQL projections are **NOT** equivalent to GST return tables; `LedgerDesk.Reporting` applies deterministic post-processing rules over persisted voucher/line/tax-breakup snapshots:

1. **GSTR-1 Report & JSON Export:**
   - **B2B (Table 4):** Outward taxable supplies to GST-registered recipients (`party_gstin_snapshot IS NOT NULL`).
   - **B2CL (Table 5):** Inter-State supplies to unregistered recipients where statutory invoice gross (`grand_total_money_scaled`) exceeds the **effective-dated B2CL threshold** (configured by effective date, never hardcoded).
   - **B2CS (Table 7):** Intra-State unregistered supplies + Inter-State unregistered supplies at or below the effective B2CL threshold, aggregated by `(place_of_supply_code, effective_gst_rate)`.
   - **CDNR / CDNUR (Table 9B):** Registered and large unregistered Sales Returns / Credit & Debit Notes linked to original invoice number & date.
   - **Nil-Rated / Exempt / Non-GST (Table 8):** Grouped by supply type (`IntraState`/`InterState`) and recipient registration status.
   - **HSN/SAC Summary (Table 12):** Split into **B2B (`hsn_b2b`)** and **B2C (`hsn_b2c`)** tables with pre-export validation warning enforcing minimum HSN digit length based on company AATO setting (`UpTo5Cr` → min `4` digits; `Above5Cr` → min `6` digits).
   - **Document Summary (Table 13):** Counts issued, cancelled, and net documents per series using preserved voucher numbers.
2. **Purchase Register & ITC Reconciliation Export (Excel):**
   - Lists inward supplies with supplier GSTIN, invoice number/date, taxable value, CGST/SGST/IGST/Cess, RCM flag, and `itc_eligibility` bucket to facilitate reconciliation against portal GSTR-2B.
3. **GSTR-3B Working Report (Excel / PDF):**
   - Aggregates Table 3.1 (outward taxable, zero-rated, nil/exempt, inward RCM, non-GST), Table 3.2 (inter-state unregistered), and Table 4 (eligible vs. ineligible Sec 17(5) ITC).
   - **Mandatory Labeling:** Every GSTR-3B output MUST display the banner: *"Working Summary Only — Reconcile Against GSTR-2B and Verify with a Chartered Accountant / GST Practitioner Before Portal Filing."*

---

## 6. Statutory Verification Matrix & Open Review Requirements (`TAX-VERIFY-01`)

| Statutory Provision / Rule | Classification | Source Checked & Verification Date | Outstanding Pre-Release Verification Requirement |
|---|---|---|---|
| **GSTR-1 B2CL Threshold (`₹2,50,000 -> ₹1,00,000`)** | Verified Official Notification | **CBIC Notification No. 12/2024–Central Tax** (dated 10 July 2024, effective **1 August 2024**); checked `2026-12-12` | Confirm no subsequent CBIC notification modified the threshold before client go-live; implement as effective-dated setting |
| **GSTR-1 Table 12 Mandatory B2B / B2C HSN Split & 4/6-Digit Rule** | Verified Official Advisory | **GSTN Phase-3 Table 12 Advisory** (effective **May 2025** return period); checked `2026-12-12` | Validate exported `hsn_b2b` / `hsn_b2c` JSON nodes against the **current official GSTN Offline Tool** |
| **Income-tax Act, 2025 TDS/TCS Sections (`392`, `393`, `394`) vs. IT Act 1961 (`192`, `194`-series, `206C`)** | Verified Statutory Framework | **Income-tax Act, 2025** (effective **1 April 2026**, Tax Year 2026–27 onward); checked `2026-12-12` | **Mandatory CA sign-off** on exact sub-section mappings, Finance Act 2026 rates, single/aggregate thresholds, and eligibility conditions before seeding |
| **Exact GSTN GSTR-1 JSON Schema Version & Field Constraints** | **UNVERIFIED ASSUMPTION** | Not yet validated against current live GSTN Offline Tool JSON schema | **Blocks Client Release:** Obtain latest official GSTN GSTR-1 JSON schema specification and pass official GSTN Offline Tool import tests for B2B, B2CL, B2CS, CDNR, CDNUR, Nil, Table 12, and Table 13 |
| **Specific GST Slab Rates, Cess Rates & State-Specific Cesses** | **UNVERIFIED ASSUMPTION** | Pending CA review of current CBIC rate notifications | **Blocks Client Release:** CA/GST Practitioner must review and sign off initial `tax_rates` seed data |
| **MRP Deemed Tax Applicability & Scope** | Business / Niche Statutory Opt-In | Kept disabled by default (`ActualTax`); opt-in per item | Client + CA must confirm if any client SKUs fall under notified MRP valuation rules |
| **Freight Capitalization vs. Expensing & Invoice Round-Off Mode** | Business-Configurable Policy | Explicitly configurable per charge / per company & snapshotted on voucher | Client + CA confirm default accounting policy during onboarding |

