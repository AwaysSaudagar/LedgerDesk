# LedgerDesk — Phase 8 Milestone 2.2.7 Implementation Report
## Pure Event-Date TDS/TCS Statutory Evaluation Engine

**Document ID:** `IMPL-P8-M2.2.7`
**Status:** Accepted by Product Owner (Code Review Passed; Subject to Continuing `TAX-GATE-01` / CA Review Requirement) — Initial Implementation Manually Pushed in `d0512e01eda1b241cb087179570c693172df19bb`; `AggregationPeriod` Corrective Patch Manually Pushed in `dcd740d241ca4035bd129890a5b6fc4ce1cbb417`
**Target Framework:** `.NET 10` (`net10.0` / `net10.0-windows`)
**Authoritative References:** [tax-and-statutory-spec.md](../accounting/tax-and-statutory-spec.md) (`§4–§5`, `§7`), [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md) (`§4.1`), [company-schema.sql](../database/company-schema.sql) (`TAX-01`–`TAX-06`, unmodified), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md) (`TST-TDS-*`, `TST-TCS-*`, `TST-WHT-MULTI-ALLOC`), [ADR-001](../decisions/ADR-001-v1-scope-and-po-decisions.md) (`PO-3`), [ADR-002](../decisions/ADR-002-architecture-and-toolchain.md)

> [!CAUTION]
> **Statutory Compliance Gate (`TAX-GATE-01`):** M2.2.7 implements a pure, rule-driven evaluation engine only and makes **no claim of statutory or legal filing compliance**. Zero production statutory TDS/TCS rate tables or seed data are included. External Chartered Accountant / tax practitioner review (`UQ-TAX-01`–`UQ-TAX-06`) remains mandatory prior to production activation.

---

## 1. Six-File Allowlist Summary

All M2.2.7 changes fall strictly within the authorized six-file allowlist:

| # | File | Change Type | Purpose |
|---|---|---|---|
| 1 | `src/LedgerDesk.Calculations/Withholding/WithholdingEngineContracts.cs` | Created | Immutable profiles, FY context with three prior-withheld invariants, recognition unit, options, request (with explicit `PeriodEndDate`), deposit due-date result, non-triggering outcome, rule-selection request, reversal contracts, and typed exceptions (`UnverifiedPanException`, `WithholdingRuleEffectiveDateException`, `UnapprovedWithholdingRuleException`, `AmbiguousWithholdingRuleException`). |
| 2 | `src/LedgerDesk.Calculations/Withholding/IWithholdingCalculationEngine.cs` | Created | Pure event-date TDS/TCS evaluation engine contract. |
| 3 | `src/LedgerDesk.Calculations/Withholding/WithholdingCalculationEngine.cs` | Created | Deterministic implementation using checked `Int64` and exact `decimal` arithmetic, zero floating-point math, zero hardcoded production statutory rates. |
| 4 | `tests/LedgerDesk.Calculations.Tests/Withholding/WithholdingCalculationEngineTests.cs` | Created / Updated | 28 deterministic xUnit test cases (synthetic, non-production rules only), including 12 cases validating all 4 valid and all 8 invalid `ThresholdType`/`AggregationPeriod` combinations across `ResolveApplicableRule` and `Evaluate`. |
| 5 | `docs/accounting/numeric-and-rounding-spec.md` | Modified | Updated `§4.1` Implementation Status Boundary only (after build and tests passed) to record M2.2.7 as implemented and tested while preserving `TAX-GATE-01`. |
| 6 | `docs/audit-history/phase8-milestone2.2.7-withholding-engine-report.md` | Created | This implementation and verification report. |

---

## 2. Locked Decisions & Invariants Implemented

- **`DEC-M227-01` (Governance & Fail-Closed Version Selection):** `ResolveApplicableRule` executes strict ordered filtering: Step 0 PAN validation → Stage 1 identity → Stage 2 payer/payee/PAN eligibility → Stage 3 statutory regime & effective window → Stage 4 unconditional `Superseded` exclusion → Stage 5 cross-`RuleCode` & equal-highest-version ambiguity rejection + highest-version selection → Stage 6 `ApprovedByCA` governance check (failing closed when v2 is `Draft`/`PendingProfessionalReview` rather than silently falling back to v1) → Stage 7 surcharge/cess guard → Stage 8 fail-closed `ThresholdType`/`AggregationPeriod` validation.
- **Fail-Closed `ThresholdType`/`AggregationPeriod` Validation (Corrective Review Patch):** Enforced independently in both `ResolveApplicableRule` and `Evaluate` (`None → None`, `SingleTransaction → PerTransaction`, `AnnualAggregate → FinancialYear`, `SingleOrAnnualAggregate → FinancialYear`); any mismatched combination is rejected with `InvalidOperationException` and never silently normalized.
- **`DEC-M227-02` (Explicit Unverified PAN Rejection):** `PanStatus.Unverified` throws `UnverifiedPanException` (`: ArgumentException`) in both `ResolveApplicableRule` and `Evaluate`, never auto-mapping to `Missing` or `Inoperative`.
- **`DEC-M227-03` (Non-Triggering Cash-Only Outcomes):** `ReceiptOnly` TCS on `VoucherDebit` and `PaymentOnly` TDS on `VoucherCredit` return `IsTriggerEventMatched = false`, `NonTriggerReason = TriggerLegNotPresent`, `RecognitionResult = null`, and `DepositDueDateDetails = null`.
- **`DEC-M227-04` (Annual Aggregate Catch-Up & Duplicate Protection):** Explicit `WithholdingFinancialYearContext` separates `PriorFinancialYearAggregateBase`, `PriorFinancialYearAlreadyWithheldBase`, and `PriorFinancialYearAlreadyWithheldExcessBase`, enforcing all three invariants (`PriorAlreadyWithheldBase <= PriorAggregateBase`, `PriorAlreadyWithheldExcessBase <= PriorAlreadyWithheldBase`, and `PriorAlreadyWithheldExcessBase <= MAX(0, PriorAggregateBase - AggregateThreshold)`).
- **`DEC-M227-05` (Strict `>` Threshold & Explicit Excess Already-Withheld):** Threshold crossing requires strict greater-than (`>`). When `AlreadyWithheldBase > SelectedBase`, `NetWithholdingBase` clamps to `Money.Zero` and `ExcessAlreadyWithheldBase` is surfaced explicitly. `SingleOrAnnualAggregate` with `ExcessOverThreshold` separates single-only (`SingleThreshold`), aggregate-only (`AggregateThreshold`), and simultaneous crossings cleanly.
- **`DEC-M227-06` (Fail-Closed Surcharge/Cess):** Rules with `SurchargeApplicable == true` or `CessApplicable == true` throw `NotSupportedException` in both `ResolveApplicableRule` and `Evaluate`.
- **Explicit `PeriodEndDate` & Zero Fallback:** `PeriodEndOrPayment` uses explicit `PeriodEndDate` and `PaymentOrReceiptDate` only; `DocumentDate` and `PostingDate` never act as fallbacks under any trigger type.
- **Deposit Due Dates & Provisional March TCS (`UQ-TAX-05`):** Rejects invalid `Tcs` + `ChallanCumStatement` combinations; marks March `IT_ACT_2025` TCS (`April 7` conservative default) with `IsProvisionalPendingCaConfirmation = true` and rule basis `ITRules2026.Rule218.MarchTcsProvisionalApril7_UQ_TAX_05`.
- **Rounding, Idempotency & Reversals:** Implements all 5 `WithholdingRoundingMethod` modes (including statutory Section `288B` ignoring paise and rounding to nearest `₹10`, `>= 5` up), `TAX-04` deterministic idempotency keys (`Voucher:...`, `PaymentAlloc:...`, `AdvancePayment:...`), and `TAX-03` append-only reversal descriptors.

---

## 3. Verification Commands & Observed Results

| # | Check | Command | Actual Result | Exit Code |
|---|---|---|---|---:|
| 1 | **Full Solution Build** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln -p:TreatWarningsAsErrors=true` | Build succeeded (all 10 projects; `0 Warning(s)`, `0 Error(s)`) | `0` |
| 2 | **Focused M2.2.7 Withholding Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --no-build --filter "FullyQualifiedName~WithholdingCalculationEngineTests" --verbosity normal` | **Passed: 28 / 28** (`Failed: 0`, `Skipped: 0`) | `0` |
| 3 | **M2.2.1 Contract Compatibility** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --no-build --filter "FullyQualifiedName~SettlementFifoAndWithholdingContractsTests" --verbosity normal` | **Passed: 3 / 3** (`Failed: 0`, `Skipped: 0`) | `0` |
| 4 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **Passed: 7 / 7** (`ARCH-TEST-01..06` + acyclic DAG) | `0` |
| 5 | **Full Solution Test Suite** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --no-build --verbosity minimal` | **Passed: 270 / 270** (`Calculations.Tests: 261`, `Desktop.Tests: 8`, `Integration.Tests: 1`; `Failed: 0`, `Skipped: 0`) | `0` |

---

## 4. Boundary Confirmations & Remaining Milestones

- **Deviations / Skipped Tests:** None (`0` skipped tests; `0` deviations from the approved preflight plan and final two-point resolution).
- **Protected Boundaries:** Zero changes to M2.2.1 contracts, Domain enums, completed M2.1–M2.2.6 code, SQLite schemas, `.csproj`, `.sln`, NuGet dependencies, WPF UI, or `C:\REA-Workspace\Vyapar`.
- **Git Policy:** The initial M2.2.7 implementation was committed and manually pushed by the Product Owner in `d0512e01eda1b241cb087179570c693172df19bb`, and the `AggregationPeriod` corrective review patch was committed and manually pushed by the Product Owner in `dcd740d241ca4035bd129890a5b6fc4ce1cbb417`. Antigravity did not commit or push either change (nor this final report synchronization).
- **Pure Calculation Layer Complete & Accepted (M2.1–M2.2.7):** M2.2.7 has passed Product Owner code review and is accepted, subject to the continuing `TAX-GATE-01` / external CA review requirement (`UQ-TAX-01`–`UQ-TAX-06`). The next implementation milestone is **Milestone 3 (Persistence, SQLite Migrations, `WorkspacePathGuard`, Dapper Type Handlers, and `.abak` Backup/Restore)**.

