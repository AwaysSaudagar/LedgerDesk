> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstream F — Tax & Statutory Logic Audit (Gate `G6`)

**Gate Verdict:** **`READY WITH CONDITIONS`** *(Technical design is clean and effective-dated; mandatory pre-release conditions: merge `tax_rates` split `CHECK` from `proposed-corrections/`, validate GSTR-1 JSON against official GSTN offline schema tool, and obtain CA/GST practitioner sign-off before client release)*  
**Audited Sources:** `accounting-and-fifo-posting-spec.md` (§5), `revised-sqlite-schema.sql` (`tax_rates`, `withholding_tax_rates`, `vouchers`, `voucher_lines`, `voucher_tax_breakups`), Phase 7 `gst-report-post-processing.md` & `tds-tcs-seed-analysis.md` (historical reference), plus independent CBIC/GSTN/CBDT statutory verification.

---

## 1. Classification Matrix: Statutory Law vs. Historical Behavior vs. Configurable vs. Unverified

| Tax / Compliance Area | Classification | Verification Evidence & Implementation Impact |
|---|---|---|
| **B2CL Threshold Cutover (`₹2.5L -> ₹1.0L` effective 1 Aug 2024)** | **Verified Statutory Requirement** | Verified via **CBIC Notification No. 12/2024–Central Tax** (dated 10 July 2024, effective **1 August 2024**). Inter-State unregistered invoices with total invoice value (incl. GST/cess) `> ₹1,00,000` report under Table 5 (B2CL); `<= ₹1,00,000` and all intra-State B2C report under Table 7 (B2CS). Must be driven by effective-dated threshold table/config, not hardcoded. |
| **GSTR-1 Table 12 Mandatory B2B / B2C HSN Split & Dropdown Validation** | **Verified Statutory Requirement** | Verified via **GSTN Phase-3 Table 12 Advisory** (effective **May 2025 return period**). Table 12 splits into `hsn_b2b` and `hsn_b2c`; 4-digit HSN required for AATO `<= ₹5 Cr` and 6-digit for AATO `> ₹5 Cr`. LedgerDesk must maintain validated HSN/SAC master codes and enforce digit-length warnings based on company AATO setting. |
| **Income-tax Act, 2025 TDS/TCS Sections 392, 393, 394 (effective 1 Apr 2026)** | **Verified Statutory Requirement** | Verified via CBDT / Income-tax Act, 2025 framework (in force **April 1, 2026**, Tax Year 2026–27 onwards): Section `392` replaces `192` (Salary), `393` replaces `194`-series (Non-salary TDS), `394` replaces `206C` (TCS). FY 2025–26 and prior periods remain governed by Income-tax Act, 1961 (`192`/`194C`/`194J`/`206C`). Confirms Phase 7.5's effective-dated `withholding_tax_rates` (`applicable_act`, `effective_from`, `effective_to`) is **mandatory**! |
| **CGST + SGST (Intra-State) vs. IGST (Inter-State) + Cess + Reverse Charge + Sec 17(5) Ineligible ITC** | **Verified Statutory Requirement** | Core CGST/IGST Act rules. Must enforce `cgst + sgst == total_gst` and `igst == total_gst` via DB `CHECK` (added in `proposed-corrections/company-schema.sql`). |
| **Freight Capitalization vs. Freight Expensing** | **Business-Configurable Rule** | Accounting policy choice per charge (`voucher_charges.cost_treatment`: `CapitalizeToInventory` vs `Expense`). Both treatments are supported cleanly (`TST-PUR-01` vs `TST-PUR-01B`). |
| **MRP-Based Deemed Tax (`MrpDeemedTax`)** | **Historical Application Behavior + Opt-In Statutory Niche** | Identified in historical desktop accounting analysis (independently re-specified in clean-room form), relevant for specific notified MRP-valuation goods (e.g., pan masala/tobacco). Kept behind an explicit item-level opt-in (`tax_calculation_mode`). |
| **Invoice-Level Round-Off Mode (`Nearest`/`Floor`/`Ceiling`, Increments `1..1000`)** | **Business-Configurable Rule** | Commercial invoicing convention (not a single statutory mandate); persisted per voucher via `rounding_policy_json`. |
| **Exact GSTN JSON Schema Version (`GST3.2.2`) & Field Set** | **Unverified Assumption (Requires Pre-Release Validation)** | `version: "GST3.2.2"` was noted from historical desktop accounting analysis, NOT independently validated against the latest GSTN Offline Tool schema for 2026–27. Must be validated against the current official GSTN JSON schema before v1 client export release! |
| **Specific TDS/TCS Rates & Thresholds (e.g., 1%/2%/10%, single/aggregate limits)** | **Unverified Assumption (Requires CA Sign-Off)** | Historical research cataloged 5 sample TDS & 5 sample TCS entries; statutory thresholds and annual Finance Act amendments MUST be verified and signed off by a qualified Chartered Accountant prior to production seeding. |

---

## 2. Tax & Statutory Findings

| Finding ID | Severity | Artifact & Section | Problem | Recommended Correction |
|---|---|---|---|---|
| `AUD-TAX-01` | **MEDIUM** | `revised-sqlite-schema.sql` (`tax_rates`) | Allowed invalid GST split rows (e.g. `total=18%`, `cgst=5%`, `sgst=5%`) and non-zero rates on `Exempt`/`NilRated`/`ZeroRated`/`NonGst` rows. | Fixed in `proposed-corrections/company-schema.sql` via explicit GST component-sum and zero-rate `CHECK` constraints. |
| `AUD-TAX-02` | **MEDIUM** | `accounting-and-fifo-posting-spec.md` §5 | Does not explicitly mention AATO-based 4-digit vs. 6-digit HSN validation rule (GSTN Phase-3 Table 12 requirement effective May 2025). | Add optional `company_profile` / `company_settings` AATO tier (`UpTo5Cr` -> min 4 digits; `Above5Cr` -> min 6 digits) for GSTR-1 pre-export validation warnings. |

---

## 3. Mandatory Pre-Release Statutory Gate

> [!IMPORTANT]
> **Mandatory Practitioner Sign-Off:** Before any client uses LedgerDesk exports for GST or Income-tax compliance, a **qualified Chartered Accountant / GST Practitioner** MUST:
> 1. Sign off on the effective-dated `tax_rates` and `withholding_tax_rates` seed catalog (both IT Act 1961 for `<= 2026-03-31` and IT Act 2025 for `>= 2026-04-01`).
> 2. Validate generated **GSTR-1 JSON** files through the official **GSTN Offline Tool** covering B2B, B2CL, B2CS, CDNR, CDNUR, Nil/Exempt, and Table 12 B2B/B2C HSN summaries.
> 3. Review **Purchase Register / ITC Reconciliation** and **GSTR-3B working reports** (explicitly labeled *"Working Summary — Verify Against GSTR-2B Before Filing"*).

