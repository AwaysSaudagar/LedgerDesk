# LedgerDesk — Phase 8 Milestone 2.1 Implementation Report (Domain Numeric Foundation)

**Report ID:** `IMPL-P8-M2.1`  
**Date:** `2026-12-14`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Domain immutable numeric value objects (`Money`, `Quantity`, `PercentageRate`, `TaxAmount`), numeric guardrails, and comprehensive unit tests.  
**Status:** **COMPLETE — ALL MILESTONE 2.1 ACCEPTANCE CRITERIA MET**

---

## 1. Files Created and Modified

| Action | File Path | Purpose |
|---|---|---|
| Modified | [LedgerDeskConstants.cs](../../src/LedgerDesk.Domain/Common/LedgerDeskConstants.cs) | Expanded canonical scale constants (`MoneyScale`, `QuantityScale`, `RateScale = 10,000`; `PercentageDivisor = 1,000,000m`; distinct `BasisPointsScale = 100`; display/unit precision limits `0..4`; settlement tolerance tick bounds `0..10`; exact `MinScaledDecimal` / `MaxScaledDecimal` Int64 boundaries). |
| Created | [RoundingMode.cs](../../src/LedgerDesk.Domain/Numeric/RoundingMode.cs) | Explicit rounding modes (`AwayFromZero`, `ToEven`, `Floor`, `Ceiling`) per `NUM-SPEC-7.5.2 §4`. |
| Created | [NumericRounding.cs](../../src/LedgerDesk.Domain/Numeric/NumericRounding.cs) | Centralized exact `decimal` rounding & Int64 checked conversion helper (`0..4` decimals; zero `float`/`double`). |
| Created | [Money.cs](../../src/LedgerDesk.Domain/Numeric/Money.cs) | Immutable `readonly record struct` wrapping `long ScaledValue` (`10^4`), checked `+`/`-`/`-x`/`Abs`, `FromScaled`, `FromDecimal`, `FromDecimalExact`, `MultiplyBy(Quantity)`, `RoundTo`, `IsWithinTicks`, `Sum` (accumulated in `decimal`), and `Format`. |
| Created | [Quantity.cs](../../src/LedgerDesk.Domain/Numeric/Quantity.cs) | Immutable `readonly record struct` wrapping `long ScaledValue` (`10^4`), configurable unit precision (`0..4`), `FromDecimalExact`, `FromNonNegativeDecimal`, `FromPositiveDecimal`, checked arithmetic, and `ConvertUnit`. |
| Created | [PercentageRate.cs](../../src/LedgerDesk.Domain/Numeric/PercentageRate.cs) | Immutable non-negative `readonly record struct` wrapping `long ScaledValue` (`percent × 10,000`), explicit true basis-point conversion (`FromBasisPoints`, `ToBasisPointsExact`, `ToBasisPointsDecimal`), `FromBoundedPercent`, and `ApplyTo(Money)` per `NUM-SPEC-7.5.2 §2.1`. |
| Created | [TaxAmount.cs](../../src/LedgerDesk.Domain/Numeric/TaxAmount.cs) | Immutable tax breakdown tuple (`Cgst`, `Sgst`, `Igst`, `Cess`, `AdditionalCess`) enforcing non-negative components, intra-state vs. inter-state GST exclusivity, and checked `TotalGst`/`TotalCess`/`TotalTax` overflow validation at construction. |
| Modified | [ScaleConverter.cs](../../src/LedgerDesk.Calculations/Scaling/ScaleConverter.cs) | Delegated monetary scaling to `Money` to honor `NUM-RULE-01 #4` (no duplicated `* 10000` / `/ 10000` scaling logic outside `LedgerDesk.Domain`). |
| Created | [MoneyTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/MoneyTests.cs) | Exact integer representation, rounding modes, negative values, overflow boundaries, tick tolerance, formatting, equality & comparison. |
| Created | [QuantityTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/QuantityTests.cs) | Exact integer representation, unit precision (`0..4`), non-negative/positive guards, signed deltas, unit conversions, overflow. |
| Created | [PercentageRateTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/PercentageRateTests.cs) | Canonical `RATE_SCALE`, explicit `BPS_SCALE` distinction, negative/bounds rejection, `ApplyTo(Money)` precision & rounding, overflow. |
| Created | [TaxAmountTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/TaxAmountTests.cs) | Zero/default equivalence, intra/inter-state factories, negative rejection, mixed CGST/SGST+IGST rejection, checked add/subtract/overflow. |
| Created | [AuthoritativeNumericFixtureTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/AuthoritativeNumericFixtureTests.cs) | Verifies `NUM-SPEC-7.5.2 §2.1–§2.2`, `TST-PUR-01`, `TST-SAL-01`, and `TST-RET-01` value-object arithmetic, plus reflection check verifying zero implicit conversions (`op_Implicit`). |
| Created | [phase8-milestone2.1-numeric-foundation-report.md](./phase8-milestone2.1-numeric-foundation-report.md) | This Milestone 2.1 completion report. |

---

## 2. Key Design Decisions

1. **Canonical `Int64` Representation (`10,000` Scale):** `Money`, `Quantity`, and `PercentageRate` all wrap `long ScaledValue` at scale `10,000` ($10^4$), preserving 4 exact decimal places (`±922,337,203,685,477.5807`) with zero binary floating-point types anywhere in `LedgerDesk.Domain` or `LedgerDesk.Calculations`.
2. **Explicit Basis-Point Distinction (`NUM-SPEC-7.5.2 §1`):** `PercentageRate` uses `RATE_SCALE = 10,000` (`18.00% = 180,000`), while true basis points use `BPS_SCALE = 100` (`18.00% = 1,800 bps`). Conversions between the two require explicit `FromBasisPoints`, `ToBasisPointsDecimal`, or `ToBasisPointsExact` (which throws `InvalidOperationException` on sub-basis-point rates like `0.005%`).
3. **Zero Implicit Conversions:** None of the four value objects define `implicit operator` conversions, preventing hidden rounding or precision loss. Exact constructors (`FromDecimalExact`, `FromPercentExact`) reject excess precision; rounding constructors require an explicit `RoundingMode` (defaulting to commercial `AwayFromZero` per `NUM-SPEC-7.5.2 §4`).
4. **Checked Arithmetic & Exact Intermediate `decimal`:** All additions, subtractions, negations, absolute values, and Int64 casts execute inside `checked` blocks. Intermediate multiplications/divisions (`Money.MultiplyBy(Quantity)`, `PercentageRate.ApplyTo(Money)`, `Money.Sum`, `Money.IsWithinTicks`) compute in exact `System.Decimal` before checked Int64 conversion.
5. **Domain Tax Invariants on `TaxAmount`:** `TaxAmount` rejects negative tax components, prohibits combining intra-state (`CGST`/`SGST`) with inter-state (`IGST`) taxes both at construction and during addition, and validates checked `TotalTax` summation at construction time so an overflowing `TaxAmount` can never exist.
6. **Zero Dependency Graph Changes:** `LedgerDesk.Domain` remains at **0 project references and 0 NuGet packages**; no database schemas, UI logic, cheque types, or production statutory rate seed data were added.

---

## 3. Build Results

- **Command:**
  ```powershell
  dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -v minimal
  ```
- **Observed Result:** **`Build succeeded. 0 Warning(s), 0 Error(s)`**, exit code **`0`**, elapsed `00:01:00.26` (all 10 projects built cleanly under `TreatWarningsAsErrors=true` and `AnalysisLevel=latest-recommended`).

---

## 4. Test Execution Matrix (Designed, Executed, Passed/Failed)

- **Command:**
  ```powershell
  dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal
  ```
- **Observed Overall Result:** **`70 / 70 Passed, 0 Failed, 0 Skipped`**, exit code **`0`**, elapsed `00:00:25.87` (`.NET 10.0.15` 64-bit).

| Test Project | Test Class / Suite | Cases | Designed | Executed | Result |
|---|---|---:|:---:|:---:|:---|
| `LedgerDesk.Calculations.Tests` | `Domain.MoneyTests` (scale, rounding modes, negative, overflow, ticks, formatting, equality/compare) | 28 | Yes | Yes | **28 / 28 Passed** |
| `LedgerDesk.Calculations.Tests` | `Domain.QuantityTests` (scale, unit decimals, positive/non-neg guards, unit conversion, overflow) | 9 | Yes | Yes | **9 / 9 Passed** |
| `LedgerDesk.Calculations.Tests` | `Domain.PercentageRateTests` (scale, true bps distinction, bounds, `ApplyTo`, overflow) | 10 | Yes | Yes | **10 / 10 Passed** |
| `LedgerDesk.Calculations.Tests` | `Domain.TaxAmountTests` (zero/default, intra/inter-state, invalid/mixed rejection, overflow) | 4 | Yes | Yes | **4 / 4 Passed** |
| `LedgerDesk.Calculations.Tests` | `Domain.AuthoritativeNumericFixtureTests` (`NUM-SPEC §2.1/2.2`, `TST-PUR-01`, `TST-SAL-01`, `TST-RET-01`, zero `op_Implicit`) | 4 | Yes | Yes | **4 / 4 Passed** |
| `LedgerDesk.Calculations.Tests` | `Milestone1FoundationTests` (existing M1 scale constants + `ScaleConverter`) | 6 | Yes | Yes | **6 / 6 Passed** |
| `LedgerDesk.Integration.Tests` | `Milestone1PersistenceWiringTests` (file-backed WAL SQLite PRAGMAs + `SqliteUnitOfWork`) | 1 | Yes | Yes | **1 / 1 Passed** |
| `LedgerDesk.Desktop.Tests` | `Architecture.ArchitectureBoundaryTests` (`ARCH-TEST-01`–`06` incl. **`ARCH-TEST-05` no `float`/`double` in Domain** + DAG acyclicity) | 7 | Yes | Yes | **7 / 7 Passed** |
| `LedgerDesk.Desktop.Tests` | `Composition.CompositionRootAndLoggingTests` (DI resolution + Serilog file logging) | 1 | Yes | Yes | **1 / 1 Passed** |

---

## 5. Remaining Work (Milestone 2.2+ — Do Not Start Until Approved)

1. **Milestone 2.2 (Domain Core Models & Pure Calculation Engines):**
   - Domain enums and immutable calculation input/result models (document types, supply type, ITC eligibility, withholding regimes/triggers — strictly excluding deferred v2 cheque types per `PO-1`).
   - Centralized 8-context rounding policy and largest-remainder landed-cost/freight allocation engine (`NUM-SPEC-7.5.2 §4`).
   - Full GST calculation engine (exclusive, tax-inclusive `TST-SAL-02`, discounts, freight capitalization vs. expensing `TST-PUR-01`/`TST-PUR-01B`, opt-in MRP deemed tax, Purchase RCM `TST-RCM-PUR-01`/`02`).
   - Net AR/AP settlement calculator and 7-state integer-tick payment status classifier (`NUM-SPEC-7.5.2 §5–§6`).
   - Deterministic FIFO inventory valuation calculator (`IStockValuationStrategy`, `TST-STK-01`, partial/repeated/reversed sales returns, purchase-return cap).
   - Event-date-driven TDS/TCS calculation engine tested strictly with `Draft` test rules (production statutory seed data remains gated on CA review `UQ-TAX-01`–`06`).
2. **Milestone 3+:** SQLite schema migrations (`registry.db` & `company.db`), `WorkspacePathGuard`, Dapper `Money`/`Quantity`/`PercentageRate` type handlers, and crash-recoverable `.abak` backup/restore (`BKP-FI-01`–`15`).


---

## 6. Milestone 2.1 Closeout Corrections Addendum (`2026-12-14`)

Two narrowly scoped closeout corrections were applied prior to Milestone 2.2:

1. **Settlement Tolerance Upper Bound ([Money.cs](../../src/LedgerDesk.Domain/Numeric/Money.cs) & [MoneyTests.cs](../../tests/LedgerDesk.Calculations.Tests/Domain/MoneyTests.cs)):**
   - Hardened `Money.IsWithinTicks(Money other, long toleranceTicks)` to enforce the authoritative range `[0, LedgerDeskConstants.MaxSettlementToleranceTicks]` (`0..10` ticks inclusive), throwing `ArgumentOutOfRangeException` for values `< 0` or `> 10`.
   - Expanded `IsWithinTicks_EnforcesZeroToTenTickRange_AndBoundaryDifferences` to test `-1` tick (rejected), `0` ticks (accepted: exact match vs. 1-tick diff), `5` ticks (exact vs. 6-tick diff), `10` ticks (accepted: `±10` ticks vs. `±11` ticks), `11` ticks (rejected), and `MaxValue` vs. `MinValue` overflow safety.
2. **Numeric Specification Synchronization ([numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md)):**
   - Synchronized §3, §4, and §6 with the exact implemented Milestone 2.1 public APIs (`Money`, `Quantity`, `PercentageRate`, `TaxAmount`, `RoundingMode`, `NumericRounding`), explicit true basis-point conversions (`FromBasisPoints`, `ToBasisPointsDecimal`, `ToBasisPointsExact`), exact `Int64` scale & conversion boundaries, zero `op_Implicit`, `0..10` tick bound enforcement, and preserved SQLite `SUM()` vs. `TOTAL()` rules.

### Closeout Verification Results
1. **Full Solution Build (`TreatWarningsAsErrors=true`):**
   - Command: `dotnet build LedgerDesk.sln --configuration Debug -p:TreatWarningsAsErrors=true -v minimal`
   - Result: **`Build succeeded. 0 Warning(s), 0 Error(s)`**, exit code **`0`** (`00:00:29.34`).
2. **Full Solution Test Suite:**
   - Command: `dotnet test LedgerDesk.sln --configuration Debug --no-build --verbosity normal`
   - Result: **`70 / 70 Passed, 0 Failed, 0 Skipped`**, exit code **`0`** (`00:00:11.36`) — `LedgerDesk.Calculations.Tests: 61/61`, `LedgerDesk.Integration.Tests: 1/1`, `LedgerDesk.Desktop.Tests: 8/8`.
3. **Focused Money Tolerance Tests:**
   - Command: `dotnet test tests/LedgerDesk.Calculations.Tests/LedgerDesk.Calculations.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~IsWithinTicks" --verbosity normal`
   - Result: **`1 / 1 Passed`** (`MoneyTests.IsWithinTicks_EnforcesZeroToTenTickRange_AndBoundaryDifferences`), exit code **`0`** (`00:00:02.75`).
4. **Architecture Boundary Tests:**
   - Command: `dotnet test tests/LedgerDesk.Desktop.Tests/LedgerDesk.Desktop.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal`
   - Result: **`7 / 7 Passed`** (`ARCH-TEST-01` through `ARCH-TEST-06`, including `ARCH-TEST-05` zero `float`/`double`, plus `ProjectReferenceGraph_IsStrictlyAcyclicAndMatchesAuthoritativeMatrix`), exit code **`0`** (`00:00:02.76`).
