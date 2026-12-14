# LedgerDesk — Phase 8 Milestone 2.2.1 Implementation Report (Accounting Domain Models & Calculation Contracts)

**Report ID:** `IMPL-P8-M2.2.1`  
**Date:** `2026-12-14`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Accounting domain enums/classifications and immutable calculation input/result contracts (pure models and invariants only; calculation engines excluded).  
**Status:** **COMPLETE — ALL MILESTONE 2.2.1 ACCEPTANCE CRITERIA MET**

---

## 1. Files Created & Authoritative Specification Traceability

### 1.1 Accounting Domain Enums (`LedgerDesk.Domain/Accounting/`)

| File | Types Implemented | Authoritative Spec References |
|---|---|---|
| [VoucherEnums.cs](../../src/LedgerDesk.Domain/Accounting/VoucherEnums.cs) | `VoucherType`, `DocumentStatus`, `PaymentType`, `PaymentMode` *(4 modes, no Cheque)*, `PaymentSettlementStatus`, `SettlementClassification` *(7 states)*, `AccountClass`, `AccountNormalSide`, `JournalPostingAction` *(Post/Reverse only)*, `JournalStatus`, `FinancialYearStatus`, `InvoiceRoundOffMode` | `ACCT-FIFO-SPEC-7.5.2 §1–§3`, `NUM-SPEC-7.5.2 §4 & §6`, `ADR-001 PO-1`, `company-schema.sql` |
| [TaxEnums.cs](../../src/LedgerDesk.Domain/Accounting/TaxEnums.cs) | `GstRegistrationType`, `SupplyClassification`, `GstTaxType`, `TaxCalculationMode`, `ItcEligibility`, `ChargeCostTreatment`, `ItemType`, `AatoTier` | `TAX-SPEC-7.5.3 §1–§3 & §6`, `company-schema.sql` |
| [WithholdingEnums.cs](../../src/LedgerDesk.Domain/Accounting/WithholdingEnums.cs) | `StatutoryRegime`, `WithholdingTaxKind`, `WithholdingEventKind`, `WithholdingSourceEventKind`, `WithholdingTriggerEventType`, `WithholdingThresholdType`, `WithholdingAggregationPeriod`, `WithholdingCalculationBase`, `WithholdingRoundingMethod`, `PartyEntityType`, `ResidencyStatus`, `PanStatus`, `PanCondition`, `WithholdingRuleReviewStatus`, `PriorFyTurnoverBand`, `WithholdingPayerEligibility`, `WithholdingPayeeEligibility` | `TAX-SPEC-7.5.3 §4–§5`, `ADR-001 PO-3`, `company-schema.sql` |
| [InventoryEnums.cs](../../src/LedgerDesk.Domain/Accounting/InventoryEnums.cs) | `StockMovementType`, `StockAllocationKind`, `StockCostingMethod` | `ACCT-FIFO-SPEC-7.5.2 §4`, `company-schema.sql` |

### 1.2 Immutable Calculation Input & Result Contracts (`LedgerDesk.Calculations/Contracts/`)

| File | Types Implemented | Key Invariants Enforced | Spec Reference |
|---|---|---|---|
| [RoundingPolicySnapshot.cs](../../src/LedgerDesk.Calculations/Contracts/RoundingPolicySnapshot.cs) | `RoundingPolicySnapshot` (`DefaultInr`) | Display scale `0..4`, authoritative round-off increments (`1, 5, 10, 50, 100, 1000` or `0` when `Disabled`), settlement tolerance `0..10` ticks. | `NUM-SPEC-7.5.2 §4 & §6` |
| [GstCalculationContracts.cs](../../src/LedgerDesk.Calculations/Contracts/GstCalculationContracts.cs) | `GstRateSpecification`, `TaxableLineInput`, `VoucherChargeInput`, `TaxableLineResult`, `VoucherChargeResult`, `VoucherTaxSummaryResult` | `CGST + SGST == TotalRate` and `IGST == TotalRate` for `Gst`; zero GST rates for `ZeroRated`/`NilRated`/`Exempt`/`NonGst`; no dual discount; positive `EffectiveMrp` required for `MrpDeemedTax`; `LineTotal >= Tax.TotalTax` for `MrpDeemedTax`; `SupplyClassification` vs. `TaxAmount` consistency; defensive copy immutability + sequence-based `Equals`/`GetHashCode`. | `TAX-SPEC-7.5.3 §1–§3` |
| [SettlementCalculationContracts.cs](../../src/LedgerDesk.Calculations/Contracts/SettlementCalculationContracts.cs) | `NetPartyAmountInput`, `NetPartyAmountResult`, `SettlementStatusInput`, `SettlementStatusResult` | Non-negative bases/settlement amounts, `IsCashExpenseWithoutParty` restricted to `Expense`, tolerance & residual ticks validated in `0..10`. | `NUM-SPEC-7.5.2 §5–§6` |
| [FifoCalculationContracts.cs](../../src/LedgerDesk.Calculations/Contracts/FifoCalculationContracts.cs) | `FifoLotSnapshot`, `FifoConsumptionAllocationSnapshot`, `FifoOutboundRequest`, `FifoSalesReturnRequest`, `FifoPurchaseReturnRequest`, `FifoAllocationLineResult`, `FifoValuationResult` | `0 <= RemainingQuantity <= OriginalQuantity`, `0 <= AlreadyRestoredQuantity <= AllocatedQuantity`, item ID consistency across lots, non-empty allocations, defensive copy immutability + sequence equality. | `ACCT-FIFO-SPEC-7.5.2 §4` |
| [WithholdingCalculationContracts.cs](../../src/LedgerDesk.Calculations/Contracts/WithholdingCalculationContracts.cs) | `WithholdingRuleSnapshot`, `WithholdingEvaluationInput`, `WithholdingEvaluationResult` | `EffectiveFrom <= EffectiveTo`, strict `TaxKind` ↔ `TriggerEventType` compatibility (`TDS` vs. `TCS`), at least one statutory trigger date supplied, `DepositDueDate >= WithholdingRecognitionDate`, `RecognitionIdempotencyKey.Length >= 8`, zero hardcoded statutory rate seed data. | `TAX-SPEC-7.5.3 §4–§5` |

### 1.3 Unit Tests (`tests/LedgerDesk.Calculations.Tests/Contracts/`)

- [AccountingDomainEnumsTests.cs](../../tests/LedgerDesk.Calculations.Tests/Contracts/AccountingDomainEnumsTests.cs) — Verifies `PO-1` zero cheque enums/members in `LedgerDesk.Domain` and exact catalog counts.
- [RoundingPolicyAndGstContractsTests.cs](../../tests/LedgerDesk.Calculations.Tests/Contracts/RoundingPolicyAndGstContractsTests.cs) — Valid/invalid inputs, boundary conditions, defensive collection immutability, sequence equality.
- [SettlementFifoAndWithholdingContractsTests.cs](../../tests/LedgerDesk.Calculations.Tests/Contracts/SettlementFifoAndWithholdingContractsTests.cs) — Settlement bounds, FIFO lot/return invariants & immutability, TDS/TCS regime windows & trigger compatibility.

---

## 2. Architecture Impact

- **Zero changes to `.csproj` files, project references, or NuGet packages.**
- `LedgerDesk.Domain` remains at **0 project references and 0 NuGet dependencies** (pure value objects & enums).
- `LedgerDesk.Calculations` remains at **1 project reference (`LedgerDesk.Domain`) and 0 NuGet dependencies** (pure immutable contracts, zero `float`/`double`, zero I/O, zero system clock).
- **Explicit M2.2.1 Exclusions Respected:** No GST engine, TDS/TCS engine, FIFO engine, Net AR/AP calculator, payment classifier, 8-context rounding executor, freight allocator, SQLite migration, Dapper handler, or UI workflow was implemented.

---

## 3. Verification Commands, Actual Results & Exit Codes

| # | Check | Exact Command | Observed Result | Exit Code |
|---|---|---|---|---:|
| 1 | **Full Build (Warnings as Errors)** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -p:TreatWarningsAsErrors=true -v minimal` | **Build succeeded — `0` Warning(s), `0` Error(s)** (`00:00:57.12`) | `0` |
| 2 | **Full Solution Test Suite** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal` | **`79 / 79` Passed (`0` Failed, `0` Skipped)** — `Calculations.Tests: 70/70`, `Integration.Tests: 1/1`, `Desktop.Tests: 8/8` (`00:00:09.90`) | `0` |
| 3 | **Focused M2.2.1 Contract & Enum Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~LedgerDesk.Calculations.Tests.Contracts" --verbosity normal` | **`9 / 9` Passed** (`00:00:02.48`) | `0` |
| 4 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **`7 / 7` Passed** (`ARCH-TEST-01`–`06` incl. `ARCH-TEST-05` zero `float`/`double` across all new types + DAG acyclicity, `00:00:02.43`) | `0` |

---

## 4. Known Limitations & Specification Notes

1. **Contracts Only (By Design):** None of the pure calculation engines are implemented yet; they belong to M2.2.2+ (GST/Rounding/Freight, Net AR/AP & Settlement Classifier, FIFO Valuation Engine, Event-Date TDS/TCS Engine).
2. **Enum Naming Alignment:** `ItcEligibility.IneligibleSection17Sub5` is used in C# (complying with `.NET` analyzer `CA1707` — no underscores in public `src/` identifiers) mapping cleanly to SQLite string `'Ineligible17_5'` in Milestone 3 Dapper/SQLite serialization; similarly `PaymentMode.Upi` → `'UPI'`, `StatutoryRegime.ItAct1961`/`ItAct2025` → `'IT_ACT_1961'`/`'IT_ACT_2025'`, `PartyEntityType.AopBoi` → `'AOP_BOI'`. Milestone 3 persistence mappers will maintain an explicit bidirectional lookup table rather than relying on raw `Enum.ToString()`.
3. **External Statutory Gates (`UQ-TAX-01`–`06`):** `WithholdingRuleSnapshot` contains zero hardcoded Indian statutory rate seed data; all M2.2 tests use `ReviewStatus = Draft` fixtures until CA sign-off is obtained prior to production seeding.
4. **No Specification Gaps Blocking M2.2.2:** All required enum vocabularies and calculation contract fields matched `NUM-SPEC-7.5.2`, `ACCT-FIFO-SPEC-7.5.2`, `TAX-SPEC-7.5.3`, `ADR-001`, and `company-schema.sql` cleanly.

