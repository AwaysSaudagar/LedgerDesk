# LedgerDesk — Phase 8 Milestone 2.2.4 Implementation Report (Pure GST Calculation Engine)

**Report ID:** `IMPL-P8-M2.2.4`  
**Date:** `2026-12-17`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Pure, deterministic GST line & voucher calculation engine (`TAX-SPEC-7.5.3 §1–§3`, `DEC-M224-01` through `DEC-M224-05`).  
**Exclusions Preserved:** Net AR/AP & 7-state settlement classifier (M2.2.5), FIFO valuation (M2.2.6), TDS/TCS evaluation (M2.2.7), statutory rate seeding, GSTR-1/3B filing exports, persistence, and UI.  
**Status:** **COMPLETE — ALL MILESTONE 2.2.4 ACCEPTANCE CRITERIA MET**

---

## 1. RCM Output-Semantics Clarification

Per `NUM-SPEC-7.5.2 §5`, `ACCT-FIFO-SPEC-7.5.2 §3.2`, `TEST-SPEC-7.5.3` (`TST-RCM-PUR-01` / `TST-RCM-PUR-02`), and `DEC-M224-05`:

- **Pure GST Engine Output (`VoucherTaxSummaryResult` — M2.2.4):**
  - For inward RCM vouchers (`Purchase`, `PurchaseReturn`, `Expense` with `IsReverseCharge = true`), `TaxableLineResult.Tax` and `VoucherTaxSummaryResult.TotalTax` hold the computed statutory RCM GST liability (`CGST+SGST` or `IGST` + `Cess`), and `VoucherTaxSummaryResult.GrandTotal` equals the **statutory gross value including RCM GST** (e.g., `TST-RCM-PUR-01`: `TotalTaxableAmount = ₹5,000.00`, `TotalTax.Igst = ₹900.00`, `IsReverseCharge = true`, `GrandTotal = ₹5,900.00`).
- **Downstream Settlement & GL Boundary (M2.2.5 & M4):**
  - Downstream `NetPartyAmount` calculation (M2.2.5) and GL posting (M4) inspect `IsReverseCharge == true` and **exclude `TotalTax.TotalTax`** when computing supplier payable AP (`NetPartyAmount = ₹5,000.00`), booking `TotalTax.TotalTax` (`₹900.00`) to `Output RCM GST Liability` instead of `Accounts Payable`.
- **Contract Preservation:** Zero breaking modifications to `TaxableLineResult`, `VoucherChargeResult`, or `VoucherTaxSummaryResult`.

---

## 2. Approved Decisions Implemented (`DEC-M224-01`–`05`)

| Decision | Implemented Behavior |
|---|---|
| **`DEC-M224-01` (UTGST)** | Documented UTGST as an explicit v1 limitation in `tax-and-statutory-spec.md §1.1`; `GstCalculationEngine.CalculateVoucher` rejects taxable `IntraState` supplies for the 5 UTs without legislature (`04, 26, 31, 35, 38`) via `NotSupportedException` instead of silently mapping UTGST to SGST. Inter-state IGST, non-taxable supplies, and UTs with legislature (`01, 07, 34`) remain supported. |
| **`DEC-M224-02` (Gross Rounding)** | Exclusive line `Gross` and inclusive `ExclusiveBase` use Context 1 (`CurrencyDisplayScale` + `LineDiscountRounding`); additional charges use Context 4 (`ChargeRounding`); zero new rounding context invented. |
| **`DEC-M224-03` (MRP Deemed Tax)** | `DeemedTaxableBase` holds the statutory MRP-derived base (stripping fixed `UnitCessAmount` before dividing by `1 + (gst + adValoremCess)/100`), `Tax` holds deemed GST + ad-valorem & specific cess, `TaxableAmount` holds net commercial value excluding tax, `LineTotal = TaxableAmount + Tax.TotalTax`, and inclusive commercial pricing enforces the `LineTotal >= Tax.TotalTax` floor guard (`TAX-RULE-02 #4`). |
| **`DEC-M224-04` (Composition Option A)** | Enforces GST/Cess prohibition strictly on outward `VoucherType.Sale` for `Composition` and `Unregistered` companies; allows `VoucherType.SalesReturn` (e.g., against an earlier Regular-regime invoice) and inward `Purchase`/`Expense` vouchers. |
| **`DEC-M224-05` (RCM Guards)** | Permits `IsReverseCharge = true` only on inward `Purchase`, `PurchaseReturn`, and `Expense`; rejects `Sale` and `SalesReturn`. |

---

## 3. Files Created and Modified

| Action | File Path | Purpose |
|---|---|---|
| Created | [VoucherGstCalculationRequest.cs](../../src/LedgerDesk.Calculations/Gst/VoucherGstCalculationRequest.cs) | Immutable voucher-level GST request enforcing company registration (`Regular`/`Composition`/`Unregistered`, rejecting party-only `Uin`), RCM voucher-type guard (`DEC-M224-05`), MRP lump-sum discount prohibition (`TAX-RULE-02 #4`), non-empty lines, unique `LineNumber`s, defensive copy, and sequence equality. |
| Created | [IGstCalculationEngine.cs](../../src/LedgerDesk.Calculations/Gst/IGstCalculationEngine.cs) | Pure GST engine contract (`DetermineSupplyClassification`, `IsUtgstOnlyJurisdiction`, `CalculateLine`, `CalculateCharge`, `CalculateVoucher`). |
| Created | [GstCalculationEngine.cs](../../src/LedgerDesk.Calculations/Gst/GstCalculationEngine.cs) | Stateless deterministic implementation delegating rounding/aggregation/round-off to `IRoundingPolicyEngine`; zero hardcoded statutory rates, zero `float`/`double`, zero I/O/persistence/clock. |
| Created | [GstCalculationEngineTests.cs](../../tests/LedgerDesk.Calculations.Tests/Gst/GstCalculationEngineTests.cs) | 23 deterministic xUnit tests verifying exact storage ticks for `TST-PUR-01`, `TST-SAL-01`, `TST-SAL-02`, `TST-RET-01`, `TST-RET-02`, `TST-RCM-PUR-01`/`02`, `DEC-M224-01` through `DEC-M224-05`, fractional quantities, inclusive charges, MRP exclusive/inclusive + ad-valorem/specific cess, composition returns, explicit discount bounds, and `Int64` overflow. |
| Modified | [tax-and-statutory-spec.md](../accounting/tax-and-statutory-spec.md) | Documented approved `DEC-M224-01` UTGST v1 limitation (§1.1) and RCM statutory-gross vs. Net AP output semantics (§3), preserving `TAX-GATE-01` caution verbatim. |
| Created | [phase8-milestone2.2.4-gst-engine-report.md](./phase8-milestone2.2.4-gst-engine-report.md) | This Milestone 2.2.4 completion report. |

---

## 4. Architecture Impact

- **Zero project-reference or NuGet changes:** `LedgerDesk.Domain` (`0` refs / `0` packages) and `LedgerDesk.Calculations` (`LedgerDesk.Domain` only / `0` packages).
- **Zero existing contract modifications:** M2.1 numeric value objects, M2.2.1 GST/settlement contracts, M2.2.2 `IRoundingPolicyEngine`, and M2.2.3 `ILandedCostAllocator` remain untouched.
- **Zero floating-point types (`ARCH-TEST-05` passed).**

---

## 5. Verification Commands, Actual Results, Durations & Exit Codes

| # | Check | Exact Command | Observed Result | Duration | Exit Code |
|---|---|---|---|---|---:|
| 1 | **Full Build (Warnings as Errors)** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -p:TreatWarningsAsErrors=true -v minimal` | **Build succeeded — `0` Warning(s), `0` Error(s)** | `00:00:40.90` | `0` |
| 2 | **Full Solution Test Suite** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal` | **`176 / 176` Passed (`0` Failed, `0` Skipped)** — `Calculations.Tests: 167/167` (`4.3744s`), `Integration.Tests: 1/1` (`3.5661s`), `Desktop.Tests: 8/8` (`4.2042s`) | `00:00:08.35` | `0` |
| 3 | **Focused M2.2.4 GST Engine Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~LedgerDesk.Calculations.Tests.Gst" --verbosity normal` | **`23 / 23` Passed** (`1.5894s` xUnit execution) | `00:00:02.52` | `0` |
| 4 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **`7 / 7` Passed** (`ARCH-TEST-01`–`06` + DAG acyclicity, `1.6009s` xUnit execution) | `00:00:02.59` | `0` |

---

## 6. Known Limitations & Next Step Boundary

- **UTGST Deferred (`DEC-M224-01`):** Taxable intra-state supplies in UT codes `04, 26, 31, 35, 38` are explicitly rejected in v1 rather than silently mapped to SGST.
- **No Statutory Compliance Claim (`TAX-GATE-01`):** M2.2.4 executes pure math on caller-supplied `GstRateSpecification` inputs only; statutory rate seeding and GSTR-1/3B filing exports remain strictly gated on CA/GST practitioner sign-off and official GSTN Offline Tool validation.
- **Next Sub-Milestone (M2.2.5 — Do Not Start Until Authorized):** Net AR/AP Settlement Calculator & 7-State Integer-Tick Payment Classifier (`NUM-SPEC-7.5.2 §5–§6`).
- **Hygiene:** No Git commits or pushes made; `C:\REA-Workspace\Vyapar` remained untouched.

