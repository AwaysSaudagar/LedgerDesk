# LedgerDesk — Phase 8 Milestone 2.2.6 Implementation Report
## Pure FIFO Inventory Costing & Lot Allocation Engine

**Document ID:** `IMPL-P8-M2.2.6`  
**Status:** Implemented, Verified & Committed (`f1407e8e82caa63f507661f95f5b53fa4f182030`; Awaiting Product Owner Acceptance)
**Target Framework:** `.NET 10` (`net10.0` / `net10.0-windows`)  
**Authoritative References:** [accounting-and-fifo-spec.md](../accounting/accounting-and-fifo-spec.md) (`§3.2–§3.3`, `§4.1–§4.6`), [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md) (`§1–§2.3`, `§4.1`), [company-schema.sql](../database/company-schema.sql) (`DB-02`, unmodified), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md) (`TST-PUR-01`, `TST-PUR-01B`, `TST-STK-01`, `TST-DB02-04..09`), [ADR-001](../decisions/ADR-001-v1-scope-and-po-decisions.md), [ADR-002](../decisions/ADR-002-architecture-and-toolchain.md)

---

## 1. Six-File Allowlist Summary

All M2.2.6 edits fall strictly inside the authorized six-file allowlist:

| # | File | Change Type | Purpose |
|---|---|---|---|
| 1 | `src/LedgerDesk.Calculations/Inventory/FifoInventoryContracts.cs` | Created | Immutable FIFO request/result contracts (`FifoInboundLotRequest`, `FifoInboundLotEvaluationResult`, `FifoPurchaseReturnValuationResult`, `FifoFallbackValuationResult`, `FifoReversibleAllocationSnapshot`, `FifoClosingValuationResult`) and named `InvalidOperationException` subclasses (`InsufficientStockException`, `InsufficientOriginalLotException`, `BackdatedStockConflictException`). |
| 2 | `src/LedgerDesk.Calculations/Inventory/IStockValuationStrategy.cs` | Created | Authoritative v1 inventory valuation strategy interface (`ACCT-FIFO-SPEC-7.5.2 §4.1`). |
| 3 | `src/LedgerDesk.Calculations/Inventory/FifoStockValuationEngine.cs` | Created | Pure, deterministic FIFO inventory costing and lot allocation engine using checked `Int64` and exact `decimal` intermediates with zero floating-point math. |
| 4 | `tests/LedgerDesk.Calculations.Tests/Inventory/FifoStockValuationEngineTests.cs` | Created | 22 deterministic xUnit test cases (including parameterized theory cases) covering every approved rule, fixture, backdate case, residual sign, fallback metadata, reversal limit, reconciliation bound, and overflow boundary. |
| 5 | `docs/accounting/numeric-and-rounding-spec.md` | Modified | Updated `§4.1` Implementation Status Boundary only (after successful build and tests) to record M2.2.6 as implemented and tested. |
| 6 | `docs/audit-history/phase8-milestone2.2.6-fifo-engine-report.md` | Created | This implementation and verification report. |

*Verified prior to commit via `git status --short -uall` and committed in `f1407e8e82caa63f507661f95f5b53fa4f182030`:* Only the exact six M2.2.6 allowlisted files were included (`M docs/accounting/numeric-and-rounding-spec.md` + 5 new M2.2.6 files). Zero files outside the allowlist were created or modified.

---

## 2. Public API Implemented (`LedgerDesk.Calculations.Inventory`)

Existing M2.2.1 records in `src/LedgerDesk.Calculations/Contracts/FifoCalculationContracts.cs` and enums in `src/LedgerDesk.Domain/Accounting/InventoryEnums.cs` were reused with **zero breaking changes**.

### Strategy & Engine (`IStockValuationStrategy` / `FifoStockValuationEngine`)
1. `StockCostingMethod CostingMethod` → `StockCostingMethod.Fifo`
2. `ValidateNotBackdated(DateOnly candidateMovementDate, DateOnly? latestActiveAllocationDate)`
3. `EvaluateInboundLotCreation(FifoInboundLotRequest request, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
4. `EvaluateUnlinkedSalesReturn(long itemId, DateOnly returnDate, Quantity returnQuantity, Money fallbackUnitCost, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
5. `EvaluateOutboundConsumption(FifoOutboundRequest request, StockAllocationKind allocationKind = StockAllocationKind.Consumption, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
6. `EvaluateLinkedSalesReturn(FifoSalesReturnRequest request, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
7. `EvaluateLinkedPurchaseReturn(FifoPurchaseReturnRequest request, Money? returnDocumentTaxableAmount = null, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
8. `EvaluateUnlinkedPurchaseReturn(FifoOutboundRequest request, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
9. `EvaluateOutboundReversal(long itemId, DateOnly reversalDate, IReadOnlyList<FifoReversibleAllocationSnapshot> allocationsToReverse, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
10. `EvaluateSalesReturnReversal(long itemId, DateOnly reversalDate, IReadOnlyList<FifoReversibleAllocationSnapshot> salesReturnAllocationsToReverse, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
11. `EvaluateInboundLotReversal(FifoLotSnapshot originalLot, DateOnly reversalDate, bool isAlreadyReversed = false, DateOnly? latestActiveAllocationDate = null, RoundingMode roundingMode = RoundingMode.AwayFromZero)`
12. `ReconcileLotRemainingQuantity(Quantity originalQuantity, IEnumerable<FifoAllocationLineResult> allocations)`
13. `CalculateClosingInventoryValuation(IEnumerable<FifoLotSnapshot> openLots, RoundingMode roundingMode = RoundingMode.AwayFromZero)`

---

## 3. Business Rules & Approved Decisions Enforced

- **`DEC-M226-01` (Universal Backdate Guard & Future-Dated Lot Isolation):**
  - `ValidateNotBackdated` is enforced across all 8 `StockMovementType` values: `Opening`, `Purchase`, `AdjustmentAdd`, `Sale`, `AdjustmentReduce`, `SalesReturn` (linked & unlinked), `PurchaseReturn` (linked & unlinked), and `Reversal` (outbound, sales return, and inbound lot).
  - Unused future-dated lots (`ReceivedDate > MovementDate`) are excluded from eligible FIFO consumption without rejecting otherwise valid movements; shortfalls throw `InsufficientStockException` reporting eligible-only `AvailableQuantity`.
- **`DEC-M226-02` & `UQ-FIFO-RESIDUAL-01` (Option A — Zero Schema Changes):**
  - Exact `decimal` intermediates and canonical 4-decimal storage ticks (`10,000` scale) throughout; zero `float`/`double`.
  - Inbound lot creation exposes `UnitCost`, `ReconstructedInventoryCost = UnitCost × Quantity`, and signed `QuantizationResidual = TotalInventoryCost - ReconstructedInventoryCost` (`+1` tick for `₹100 / 3`, `-1` tick for `₹200 / 3`) so M4 GL posting can post `ReconstructedInventoryCost` to Inventory Asset and `QuantizationResidual` to `Inventory Rounding / Cost Variance`.
- **`DEC-M226-03` (Named Exceptions):**
  - `InsufficientStockException`, `InsufficientOriginalLotException`, and `BackdatedStockConflictException` implemented as `InvalidOperationException` subclasses with structured diagnostic properties and CA1032-compliant standard constructors.
- **FIFO Ordering & Linked Returns:**
  - Outbound FIFO strictly orders eligible lots by `(ReceivedDate ASC, StockLotId ASC)`.
  - Linked Sales Returns strictly restore in reverse consumption order (`LotAllocationId DESC`), honoring `RestorableQuantity` across sequential partial returns and preserving `ReferenceAllocationId`.
  - Linked Purchase Returns enforce `ReturnDate >= OriginalLot.ReceivedDate` and `ReturnQuantity <= OriginalLot.RemainingQuantity`, and compute signed `CostVariance = ReturnDocumentTaxableAmount - ReversedInventoryCost` when supplied.
- **Unlinked Return Fallback Metadata:**
  - `EvaluateUnlinkedSalesReturn` sets `RequiresFallbackAuditLog = true` and `FallbackAuditReason = "UnlinkedSalesReturnFallbackCost"`.
  - `EvaluateUnlinkedPurchaseReturn` sets `RequiresFallbackAuditLog = true` and `FallbackAuditReason = "UnlinkedPurchaseReturnFallbackFifo"`.
- **Reversal Safety (Full & Partial):**
  - Outbound reversals emit `ReversalRestore` (`ReferenceAllocationId = orig.LotAllocationId`), enforce cumulative reversal caps against `ReversibleQuantity`, block duplicate full reversals, and enforce parent-lot `OriginalQuantity` restoration ceilings (`STOCK_OVER_RESTORATION`).
  - Linked Sales Return reversals emit `ReversalConsume` (`ReferenceAllocationId = priorRestore.LotAllocationId`), enforce cumulative caps, and block reversal with `InsufficientStockException` when restored stock has already been re-sold.
  - Inbound lot reversals emit `ReversalConsume` (`ReferenceAllocationId = null`), permitted strictly when `RemainingQuantity == OriginalQuantity` and `isAlreadyReversed == false`.

---

## 4. Verification Commands & Observed Results

| # | Check | Command | Actual Result | Exit Code |
|---|---|---|---|---:|
| 1 | **Complete Solution Build** | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln -p:TreatWarningsAsErrors=true` | Build succeeded (all 10 projects; `0 Warning(s)`, `0 Error(s)`) | `0` |
| 2 | **Focused M2.2.6 FIFO Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --no-build --filter "FullyQualifiedName~FifoStockValuationEngineTests" --verbosity normal` | **Passed: 22 / 22** (`Failed: 0`, `Skipped: 0`) | `0` |
| 3 | **Architecture Boundary Tests** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **Passed: 7 / 7** (`ARCH-TEST-01..06` + acyclic DAG) | `0` |
| 4 | **Full Solution Test Suite (incl. Numeric, Rounding, Allocation, GST, Settlement, Integration & Desktop)** | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --no-build --verbosity minimal` | **Passed: 242 / 242** (`Calculations.Tests: 233`, `Desktop.Tests: 8`, `Integration.Tests: 1`; `Failed: 0`, `Skipped: 0`) | `0` |

### Executed Test Categories (`FifoStockValuationEngineTests` — 22 / 22 Passed)
1. Strategy identity (`CostingMethod_IsFifo`).
2. Inbound lot costing & residuals (`TST-PUR-01`, `TST-PUR-01B`, positive `+1` tick & negative `-1` tick residuals).
3. Backdated inbound rejection & same-day/later acceptance (`Opening`, `Purchase`, `AdjustmentAdd` — 3 theory cases).
4. Outbound FIFO consumption (`TST-DB02-04`, same-day `StockLotId ASC` tie-break & depleted lot skipping, `DEC-M226-01` future-dated lot isolation & eligible-only availability, `TST-DB02-05` over-consumption, `TST-DB02-09` cross-FY carryover, `AdjustmentReduce`, backdated outbound rejection).
5. Linked & unlinked Sales Returns (`TST-DB02-06` multi-layer `LotAllocationId DESC`, `TST-DB02-07` sequential partial returns & over-return rejection, unlinked fallback audit metadata & backdate guard).
6. Linked & unlinked Purchase Returns (valid return, cost variance, `TST-DB02-08` over-return, receipt-date/backdate guards, unlinked FIFO fallback audit metadata).
7. Reversal safety (full/partial outbound `ReversalRestore`, cumulative/duplicate reversal blocks, parent-lot ceiling, full/partial linked sales-return `ReversalConsume`, re-sold stock `InsufficientStockException`, unconsumed vs. consumed/duplicate inbound lot reversal).
8. Full `TST-STK-01` end-to-end lifecycle trace (`15 @ ₹104.50 = ₹1,567.50`), `ReconcileLotRemainingQuantity` across all 6 `StockAllocationKind` values & bounds violations, fractional quantity rounding (`AwayFromZero` vs. `Floor`), checked `Int64` overflow boundaries, and contract/guard validations.

---

## 5. Deviations, Unresolved Issues & Boundary Confirmations

- **Deviations / Skipped Tests:** None (`0` skipped tests, `0` deviations from the approved final amended preflight plan).
- **Schema / Project / Dependency Integrity:** Confirmed zero changes to `company-schema.sql`, `registry-schema.sql`, `.csproj`, `.sln`, `global.json`, `Directory.Build.props`, NuGet packages, M2.2.1 contracts, or Domain enums.
- **Clean-Room Policy:** Confirmed `C:\REA-Workspace\Vyapar` was neither accessed nor modified.
- **Git Policy:** The M2.2.6 implementation was committed in `f1407e8e82caa63f507661f95f5b53fa4f182030` (preserved unamended; no push performed).
- **Next Milestone:** Pending Product Owner review of M2.2.5 and M2.2.6, proceed to **M2.2.7 — Pure Event-Date TDS/TCS Statutory Evaluation Engine** (read-only preflight plan first, using Draft test fixtures only per `TAX-GATE-01`).
