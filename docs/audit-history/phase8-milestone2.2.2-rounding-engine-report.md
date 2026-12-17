# LedgerDesk — Phase 8 Milestone 2.2.2 Implementation Report (Centralized Rounding Policy Engine)

**Report ID:** `IMPL-P8-M2.2.2`  
**Date:** `2026-12-17`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Scope:** Centralized, deterministic rounding policy engine (`IRoundingPolicyEngine`, `RoundingPolicyEngine`, `InvoiceRoundOffResult`) implementing Contexts 1, 2, 3, 4, 6, 7, and 8 of `NUM-SPEC-7.5.2 §4` driven by `RoundingPolicySnapshot`.  
**Explicit Exclusion:** Context 5 (multi-item largest-remainder freight/landed-cost allocation) is reserved for Milestone 2.2.3.  
**Status:** **COMPLETE — ALL MILESTONE 2.2.2 ACCEPTANCE CRITERIA MET**

---

## 1. Preflight Findings

1. **Contracts & Value Objects Verified:** Inspected `RoundingPolicySnapshot`, `Money`, `Quantity`, `PercentageRate`, `TaxAmount`, `NumericRounding`, `RoundingMode`, and M2.2.1 calculation contracts. Zero contract redesign was required.
2. **Numeric Specification Check:** `docs/accounting/numeric-and-rounding-spec.md` §3, §4, and §6 already matched the M2.1 value-object public APIs with zero obsolete `MidpointRounding` references. Updated the §4 Implementation Status Boundary note to record M2.2.2 completion for Contexts 1–4 & 6–8 while keeping Context 5 explicitly reserved for M2.2.3.

---

## 2. Files Created and Modified

| Action | File Path | Purpose |
|---|---|---|
| Created | [InvoiceRoundOffResult.cs](../../src/LedgerDesk.Calculations/Rounding/InvoiceRoundOffResult.cs) | Immutable Context 6 round-off output (`PreRoundTotal`, `RoundedTotal`, `RoundOffResidual`, `HasResidual`) enforcing `PreRoundTotal + RoundOffResidual == RoundedTotal` to exact storage ticks. |
| Created | [IRoundingPolicyEngine.cs](../../src/LedgerDesk.Calculations/Rounding/IRoundingPolicyEngine.cs) | Centralized rounding engine contract covering Contexts 1, 2, 3, 4, 6, 7, and 8. |
| Created | [RoundingPolicyEngine.cs](../../src/LedgerDesk.Calculations/Rounding/RoundingPolicyEngine.cs) | Pure, stateless, deterministic implementation using exact `decimal` intermediates and checked `Int64` conversions; zero `float`/`double`, I/O, persistence, or system clock calls. |
| Created | [RoundingPolicyEngineTests.cs](../../tests/LedgerDesk.Calculations.Tests/Rounding/RoundingPolicyEngineTests.cs) | 66 deterministic xUnit test cases covering all 4 rounding modes, `0..4` currency scales, all 6 round-off increments (`1, 5, 10, 50, 100, 1000`), `Disabled`, negative/credit-note midpoints, 1-tick boundaries, `Int64` overflow, exact zero-second-rounding tax aggregation, non-mutating display formatting, invalid enums/policies, and authoritative fixtures (`TST-PUR-01`, `TST-SAL-01`, `TST-RET-01`, `TST-RET-02`). |
| Modified | [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md) | Updated §4 Implementation Status Boundary note to distinguish M2.2.2-implemented contexts (`1, 2, 3, 4, 6, 7, 8`) from Context 5 (reserved for M2.2.3) and M2.2.3–M4 planned engines. |
| Created | [phase8-milestone2.2.2-rounding-engine-report.md](./phase8-milestone2.2.2-rounding-engine-report.md) | This Milestone 2.2.2 completion report. |

---

## 3. Eight-Context Coverage Matrix

| Context | Scope in M2.2.2 | Implemented API / Behavior |
|---|---|---|
| **Context 1 — Line-level discount** | **Implemented** | `CalculateLineDiscount`, `RoundLineDiscount` — exact `decimal` intermediate, `policy.LineDiscountRounding`, `policy.CurrencyDisplayScale` (`0..4`), rejects `< 0` and `> 100%` discount rates. |
| **Context 2 — Line-level GST** | **Implemented** | `RoundLineTaxComponent`, `CalculateLineTaxComponent`, `RoundIntraStateLineTax`, `RoundInterStateLineTax` — applies `policy.LineTaxRounding`, preserves CGST/SGST vs. IGST separation via `TaxAmount`, zero hardcoded statutory rates. |
| **Context 3 — Voucher tax aggregation** | **Implemented** | `AggregateTaxesExactly`, `AggregateVoucherTaxesExactly` — exact `decimal`-tick accumulation with **zero second rounding**; preserves sub-display-scale ticks and enforces intra/inter-state exclusivity and overflow checks. |
| **Context 4 — Additional charges** | **Implemented** | `RoundChargeAmount`, `CalculateChargeTaxComponent`, `RoundIntraStateChargeTax`, `RoundInterStateChargeTax` — applies `policy.ChargeRounding`; strictly separated from multi-item charge allocation. |
| **Context 5 — Multi-item freight / landed-cost allocation** | **Explicitly Excluded (Reserved for M2.2.3)** | Exact-tick largest-remainder conservation invariant preserved in `numeric-and-rounding-spec.md` for M2.2.3. |
| **Context 6 — Final invoice round-off** | **Implemented** | `ApplyInvoiceRoundOff` — supports `Disabled`, `Nearest` (symmetric `AwayFromZero` midpoints for positive invoices & negative credit notes), `Floor` (toward $-\infty$), and `Ceiling` (toward $+\infty$) across increments `1, 5, 10, 50, 100, 1000`; exact residual always returned (`PreRoundTotal + RoundOffResidual == RoundedTotal`). |
| **Context 7 — General Ledger posting** | **Implemented** | `PreserveExactPostingAmount` (identity — zero rounding) and `IsJournalBalancedExactly` (exact `0`-tick `decimal` accumulation, rejects negative debits/credits and 1-tick imbalances). |
| **Context 8 — Report & UI display** | **Implemented** | `FormatForDisplay` — delegates to `Money.Format(policy.CurrencyDisplayScale, ...)` across `0..4` decimals without altering the underlying `Money.ScaledValue`. |

---

## 4. Architecture Impact

- **Zero changes to `.csproj` files, project references, or NuGet packages.**
- `LedgerDesk.Domain`: `0` project references, `0` NuGet dependencies.
- `LedgerDesk.Calculations`: `1` project reference (`LedgerDesk.Domain`), `0` NuGet dependencies, zero `float`/`double` (`ARCH-TEST-05` passed).
- Zero persistence, SQLite, Dapper, WPF, logging, or system-clock dependencies introduced into `Domain` or `Calculations`.

---

## 5. Verification Commands, Actual Results, Durations & Exit Codes

| # | Check | Exact Command | Observed Result | Duration | Exit Code |
|---|---|---|---|---|---:|
| 1 | **Full Build (Warnings as Errors)** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -p:TreatWarningsAsErrors=true -v minimal` | **Build succeeded — `0` Warning(s), `0` Error(s)** | `00:00:58.82` | `0` |
| 2 | **Full Solution Test Suite** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal` | **`145 / 145` Passed (`0` Failed, `0` Skipped)** — `Calculations.Tests: 136/136` (`7.6450s`), `Integration.Tests: 1/1` (`8.1604s`), `Desktop.Tests: 8/8` (`8.2976s`) | `00:00:13.78` | `0` |
| 3 | **Focused Rounding Engine Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~LedgerDesk.Calculations.Tests.Rounding" --verbosity normal` | **`66 / 66` Passed** (`2.1936s` xUnit execution) | `00:00:03.76` | `0` |
| 4 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --configuration Debug --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **`7 / 7` Passed** (`ARCH-TEST-01`–`06` + DAG acyclicity, `1.7252s` xUnit execution) | `00:00:03.12` | `0` |

---

## 6. Known Limitations & Next Step Boundary

- **Context 5 Deferred to M2.2.3:** Largest-remainder multi-item freight / landed-cost allocation (`\sum allocated == total_charge` to exact storage ticks) is intentionally not implemented yet.
- **No End-to-End Tax/FIFO/Settlement Engines:** GST line/voucher orchestration, MRP deemed tax, Net AR/AP settlement, 7-state payment classification, FIFO valuation, and event-date TDS/TCS engines remain reserved for M2.2.3+.
- **DI Registration in Desktop Composition Root:** `IRoundingPolicyEngine` / `RoundingPolicyEngine` will be wired into `ServiceCollectionExtensions` when Application services consume it in later milestones (not needed in M2.2.2 pure calculation scope).
- **Hygiene:** No Git commits or pushes made; `C:\REA-Workspace\Vyapar` remained strictly untouched.

