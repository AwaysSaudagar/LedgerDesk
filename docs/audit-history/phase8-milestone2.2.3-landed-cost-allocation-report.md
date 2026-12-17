# LedgerDesk — Phase 8 Milestone 2.2.3 Implementation Report (Context 5: Multi-Item Landed-Cost & Freight Allocation)

**Report ID:** `IMPL-P8-M2.2.3`  
**Date:** `2026-12-17`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Context 5 of the eight-context rounding matrix — pure, deterministic pro-rata freight and landed-cost allocation using the exact rational Hamilton largest-remainder algorithm (`NUM-SPEC-7.5.2 §4`, `ACCT-FIFO-SPEC-7.5.2 §3.2 & §4.2`).  
**Status:** **COMPLETE — ALL MILESTONE 2.2.3 ACCEPTANCE CRITERIA MET (ALL 8 ROUNDING CONTEXTS NOW IMPLEMENTED)**

---

## 1. Files Created and Modified

| Action | File Path | Purpose |
|---|---|---|
| Created | [LandedCostAllocationContracts.cs](../../src/LedgerDesk.Calculations/Allocation/LandedCostAllocationContracts.cs) | Immutable contracts (`LandedCostLineInput`, `LandedCostChargeInput`, `LandedCostAllocationRequest`, `LandedCostLineAllocationResult`, `LandedCostAllocationResult`) enforcing positive quantities, non-negative bases, unique `LineNumber`s, defensive copy immutability, sequence equality, and exact-tick conservation (`TotalAllocatedCharge == TotalCapitalizedCharge`). |
| Created | [ILandedCostAllocator.cs](../../src/LedgerDesk.Calculations/Allocation/ILandedCostAllocator.cs) | Pure Context 5 allocation contract exposing `Allocate(LandedCostAllocationRequest)` and reusable `AllocateProRata(Money, IReadOnlyList<Money>)`. |
| Created | [LargestRemainderLandedCostAllocator.cs](../../src/LedgerDesk.Calculations/Allocation/LargestRemainderLandedCostAllocator.cs) | Stateless Hamilton largest-remainder allocator using exact rational `BigInteger.DivRem(totalTicks * weight, totalWeight, out remainderNumerator)` (zero decimal repeating-fraction truncation error, zero intermediate overflow, deterministic tie-breaking by `LineNumber ASC` / index ASC, goods-only capitalization). |
| Created | [LargestRemainderLandedCostAllocatorTests.cs](../../tests/LedgerDesk.Calculations.Tests/Allocation/LargestRemainderLandedCostAllocatorTests.cs) | 8 comprehensive deterministic tests covering `TST-PUR-01`, `TST-PUR-01B`, 3-way/7-way/5-tick indivisible conservation, unequal-weight remainder ordering, input-order independence, mixed Goods/Service + ineligible Sec 17(5) tax + capitalized/expensed charges, extreme `10^14`-tick intermediate overflow immunity, final `Int64` overflow rejection, and invalid/conservation guards. |
| Modified | [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md) | Updated §4.1 Implementation Status Boundary to move Context 5 into **Implemented and tested (M2.2.3)** (all 8 rounding contexts now implemented). |
| Created | [phase8-milestone2.2.3-landed-cost-allocation-report.md](./phase8-milestone2.2.3-landed-cost-allocation-report.md) | This Milestone 2.2.3 completion report. |

---

## 2. Key Design Decisions

1. **Exact Rational Largest-Remainder (`BigInteger.DivRem`):** Instead of floating-point or truncated decimal division, each eligible goods line computes exact floor ticks and exact remainder numerator via `BigInteger.DivRem(totalTicks * weightTicks, totalWeightTicks, out remainderNumerator)`. This guarantees zero precision bias on repeating fractions ($1/3, 1/7$, etc.), zero intermediate overflow even for multi-billion rupee totals/weights, and exact conservation $\sum \text{allocated\_ticks}_i \equiv \text{total\_charge\_ticks}$.
2. **Deterministic Tie-Breaking:** Ties in exact remainder numerator break deterministically by `LineNumber ASC` (and by index ascending in `AllocateProRata`), making output strictly independent of input list order.
3. **Accounting Separation (`CapitalizeToInventory` vs. `Expense` & `Goods` vs. `Service`):**
   - Only `ChargeCostTreatment.CapitalizeToInventory` charges (including any ineligible tax on those charges) are capitalized into inventory cost; `ChargeCostTreatment.Expense` charges remain separated in `TotalExpensedCharge` (`TST-PUR-01` vs. `TST-PUR-01B`).
   - Only `ItemType.Goods` lines receive capitalized inventory freight; `ItemType.Service` lines always receive `Money.Zero` allocated charge.
   - Positive capitalized charges on a service-only or zero-goods-basis voucher are explicitly rejected (`InvalidOperationException`).

---

## 3. Architecture Impact

- **Zero project-reference or NuGet changes:** `LedgerDesk.Domain` (`0` refs / `0` packages) and `LedgerDesk.Calculations` (`LedgerDesk.Domain` only / `0` packages — `System.Numerics.BigInteger` is built into the .NET BCL).
- **Zero floating-point types (`ARCH-TEST-05` passed):** Zero `float` or `double` anywhere in `Domain` or `Calculations`.
- **Zero persistence/UI/engine leakage:** Strictly scoped to Context 5; GST orchestration, Net AR/AP, 7-state payment classification, FIFO valuation, TDS/TCS evaluation, persistence, and UI remain untouched.

---

## 4. Verification Commands, Actual Results, Durations & Exit Codes

| # | Check | Exact Command | Observed Result | Duration | Exit Code |
|---|---|---|---|---|---:|
| 1 | **Full Build (Warnings as Errors)** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -p:TreatWarningsAsErrors=true -v minimal` | **Build succeeded — `0` Warning(s), `0` Error(s)** | `00:01:01.29` | `0` |
| 2 | **Full Solution Test Suite** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal` | **`153 / 153` Passed (`0` Failed, `0` Skipped)** — `Calculations.Tests: 144/144` (`8.4288s`), `Integration.Tests: 1/1` (`6.0429s`), `Desktop.Tests: 8/8` (`6.5737s`) | `00:00:17.86` | `0` |
| 3 | **Focused M2.2.3 Allocation Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~LedgerDesk.Calculations.Tests.Allocation" --verbosity normal` | **`8 / 8` Passed** (`1.8503s` xUnit execution) | `00:00:03.69` | `0` |
| 4 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **`7 / 7` Passed** (`ARCH-TEST-01`–`06` + DAG acyclicity, `2.1015s` xUnit execution) | `00:00:03.81` | `0` |

---

## 5. Limitations & Next Milestone Readiness

- **Unit Cost Rounding Note:** `TotalLandedCost` preserves exact `0`-tick conservation across the voucher; `EffectiveUnitLandedCost` is computed as `TotalLandedCost / Quantity` rounded to 4 storage decimals (`AwayFromZero`) for FIFO lot unit-cost preview. When downstream FIFO valuation (M2.2.5) consumes a lot completely, it should reconcile against exact `TotalLandedCost` where needed.
- **Next Suggested Sub-Milestone (M2.2.4 — Do Not Start Until Authorized):** Pure GST Line & Voucher Calculation Engine (exclusive, tax-inclusive `TST-SAL-02`, opt-in MRP deemed tax, Purchase RCM `TST-RCM-PUR-01`/`02`, plus Net AR/AP & 7-state settlement classifier — consuming `IRoundingPolicyEngine` and `ILandedCostAllocator`).
- **Hygiene:** No Git commits or pushes made; `C:\REA-Workspace\Vyapar` remained strictly untouched.

