# LedgerDesk — Phase 8 Milestone 2.2.5 Implementation Report
## Net AR/AP and Settlement Calculation Engine

**Document ID:** `IMPL-P8-M2.2.5`  
**Status:** Implemented & Verified (Pending Product Owner Review; Uncommitted Working Tree)  
**Target Framework:** `.NET 10` (`net10.0` / `net10.0-windows`)  
**Authoritative References:** [numeric-and-rounding-spec.md](../accounting/numeric-and-rounding-spec.md) (`§5`, `§6`, `§6.1`), [accounting-and-fifo-spec.md](../accounting/accounting-and-fifo-spec.md), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md), [ADR-001](../decisions/ADR-001-v1-scope-and-po-decisions.md), [ADR-002](../decisions/ADR-002-architecture-and-toolchain.md)

---

## 1. Scope & Six-File Allowlist Summary

All changes stay strictly within the authorized six-file allowlist:

| # | File | Change Type | Purpose |
|---|---|---|---|
| 1 | `src/LedgerDesk.Calculations/Settlement/PaymentAllocationContracts.cs` | Created | Immutable contracts for payment-level allocation (`VoucherAllocationLineInput`, `VoucherAllocationLineResult`, `PaymentAllocationCalculationInput`, `PaymentAllocationCalculationResult`) and normal-side-aware party balance evaluation (`PartyBalanceStanding`, `PartyBalanceEvaluationInput`, `PartyBalanceEvaluationResult`). |
| 2 | `src/LedgerDesk.Calculations/Settlement/ISettlementCalculationEngine.cs` | Created | Pure calculation contract for Net AR/AP separation, voucher settlement classification, payment allocation evaluation, party balance evaluation, and signed party-ledger impact helpers. |
| 3 | `src/LedgerDesk.Calculations/Settlement/SettlementCalculationEngine.cs` | Created | Deterministic, pure implementation using checked `Int64` arithmetic and exact `decimal` intermediates with zero floating-point usage. |
| 4 | `tests/LedgerDesk.Calculations.Tests/Settlement/SettlementCalculationEngineTests.cs` | Created | 40 deterministic xUnit test cases covering authoritative fixtures, `DEC-M225-01..03`, payment allocation cash/discount/write-off separation, normal-side-aware party standing, and overflow/guard boundaries. |
| 5 | `docs/accounting/numeric-and-rounding-spec.md` | Modified | Added `§6.1` normal-side-aware party balance rule (preflight closeout) and updated `§4.1` Implementation Status Boundary after tests passed to record M2.2.4 and M2.2.5 as implemented and tested. |
| 6 | `docs/audit-history/phase8-milestone2.2.5-settlement-engine-report.md` | Created | This implementation and verification report. |

Zero project files, NuGet dependencies, solution files, existing M2.1/M2.2.1–M2.2.4 source files, schemas, or UI files were modified.

---

## 2. Implemented Behavior & Approved Decisions Preserved

### 2.1 Net AR/AP Separation (`CalculateNetPartyAmount`)
- Reuses existing M2.2.1 `NetPartyAmountInput` and `NetPartyAmountResult` contracts without breaking changes.
- Computes `GrandTotal = TaxableTotal + ChargesTaxableTotal + TotalTax.TotalTax + TcsAmount + RoundOffAmount` in exact `decimal` ticks with checked `Int64` conversion.
- Excludes Reverse Charge (`RCM`) GST from supplier payable (`SupplierExcludedRcmTax = TotalTax.TotalTax` when `IsReverseCharge == true`), while preserving RCM GST in statutory `GrandTotal`. Rejects `IsReverseCharge == true` on outward `Sale` and `SalesReturn` vouchers.
- Deducts caller-supplied effective/incremental `TdsAmount` from `NetPartyAmount` without implementing statutory M2.2.7 withholding rule evaluation and without double-deducting prior advance TDS.
- Applies caller-supplied debit-triggered `TcsAmount` (with `ReceiptOnly` TCS omitted from invoice AR by passing `Money.Zero`).
- Returns `NetPartyAmount = Money.Zero` for cash expenses without a party (`IsCashExpenseWithoutParty = true`) and rejects party TDS on party-less cash expenses.
- Computes positive voucher settlement basis for `SalesReturn` and `PurchaseReturn`, paired with explicit signed party-ledger helpers (`CalculateSignedVoucherPartyImpact`, `CalculateSignedPaymentPartyImpact`):
  - `Debit = +` (`Sale`, `PurchaseReturn`, `Payment`)
  - `Credit = -` (`SalesReturn`, `Purchase`, `Expense`, `Receipt`)

### 2.2 Voucher-Level 7-State Integer-Tick Classification (`ClassifyVoucherSettlement`)
- Reuses existing M2.2.1 `SettlementStatusInput`, `SettlementStatusResult`, `PaymentSettlementStatus`, and `SettlementClassification` contracts.
- **`DEC-M225-03`:** Rejects `DocumentStatus.Draft` and `DocumentStatus.Validated` vouchers with `InvalidOperationException`.
- **`DEC-M225-02`:** Rejects `DocumentStatus.Reversed` and `DocumentStatus.Cancelled` vouchers if `Allocated + SettlementDiscount + WriteOff > 0`; returns `Reversed` with `0` settled and `0` remaining when active allocations are zero.
- **Posted vouchers:**
  - `NetPartyAmount == 0`: classifies as `ZeroValue` (rejects any positive allocation/discount/write-off).
  - `TotalSettled > NetPartyAmount`: rejects per-voucher over-settlement (excess cash belongs to payment-level `OverpaymentAdvance`).
  - `TotalSettled == 0`: classifies as `Unpaid` (`RemainingBalance = NetPartyAmount`).
  - `RemainingBalance == 0`: classifies as `Paid` (`RemainingBalance = 0`).
  - `0 < TotalSettled < NetPartyAmount`: classifies as `Partial`.
- **`DEC-M225-01`:** When `ToleranceTicks` is in `1..10` and `0 < RemainingBalance <= ToleranceTicks`, the voucher **remains `Partial`** with `RemainingBalance` preserved and `ResidualTicksWithinTolerance` populated; it transitions to `Paid` only once an explicit `WriteOffAmount` reduces `RemainingBalance` to exact `0` ticks.

### 2.3 Payment-Level Allocation Evaluation (`EvaluatePaymentAllocation`)
- Rejects `Draft` and `Validated` payments (`DEC-M225-03`).
- Rejects `Reversed` and `Cancelled` payments that still contain any active (`!IsReversed`) allocation (`DEC-M225-02`).
- Strictly excludes reversed allocation lines (`IsReversed == true`) from totals, per-voucher caps, and duplicate-voucher checks while reporting `ReversedAllocationCount`.
- Enforces per-voucher cap (`AllocatedAmount + DiscountAmount + WriteOffAmount <= RemainingVoucherBalance`), rejects duplicate active `VoucherKey` entries and zero-total active lines, and enforces cash conservation (`TotalCashAllocated <= PaymentAmount`).
- Separates actual cash allocated (`TotalCashAllocated`) from `TotalDiscountAmount`, `TotalWriteOffAmount`, and `TotalVoucherSettlementAmount`.
- Computes `UnallocatedAdvanceAmount = PaymentAmount - TotalCashAllocated` strictly from actual cash — never treating discounts or write-offs as cash. Emits `OverpaymentAdvance` (State 5) when `UnallocatedAdvanceAmount > 0`, `Paid` when actual cash is fully allocated, and `ZeroValue` when both payment amount and settled total are zero.

### 2.4 Normal-Side-Aware Party Balance Evaluation (`EvaluatePartyBalance`)
- Uses signed accounting convention (`Debit > 0`, `Credit < 0`, `Zero = 0`) against explicit `AccountNormalSide`:
  - Customer (`Debit`) `> 0` → `PartyBalanceStanding.OrdinaryReceivable`, `SettlementState = null` (not State 6).
  - Customer (`Debit`) `< 0` → `PartyBalanceStanding.CustomerCreditAdvance`, `IsOppositeSideAdvance = true`, `SettlementState = SettlementClassification.CreditBalance` (State 6).
  - Supplier (`Credit`) `< 0` → `PartyBalanceStanding.OrdinaryPayable`, `SettlementState = null` (not State 6 — e.g., `TST-BAL-01` Beta `-₹753.00 Cr`).
  - Supplier (`Credit`) `> 0` → `PartyBalanceStanding.SupplierDebitAdvance`, `IsOppositeSideAdvance = true`, `SettlementState = SettlementClassification.CreditBalance` (State 6).
  - Either party `== 0` → `PartyBalanceStanding.Zero`, `BalanceSide = null`, `SettlementState = null` (explicitly `Zero`, never `Paid`).
- Multi-entry overload sums signed ledger entries using `Money.Sum` (exact `decimal` accumulation + checked `Int64` conversion).

---

## 3. Verification Commands & Observed Results

| # | Command | Result | Warnings / Errors | Exit Code |
|---|---|---|---|---:|
| 1 | `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln -p:TreatWarningsAsErrors=true` | Build succeeded (all 10 projects) | `0 Warning(s)`, `0 Error(s)` | `0` |
| 2 | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Calculations.Tests\LedgerDesk.Calculations.Tests.csproj --no-build --filter "FullyQualifiedName~SettlementCalculationEngineTests" --verbosity normal` | **Passed: 40 / 40** (`Failed: 0`, `Skipped: 0`) | `0 Warning(s)`, `0 Error(s)` | `0` |
| 3 | `dotnet test C:\LedgerDesk_repo\LedgerDesk\tests\LedgerDesk.Desktop.Tests\LedgerDesk.Desktop.Tests.csproj --no-build --filter "FullyQualifiedName~ArchitectureBoundaryTests" --verbosity normal` | **Passed: 7 / 7** (`ARCH-TEST-01..06` + acyclic DAG) | `0 Warning(s)`, `0 Error(s)` | `0` |
| 4 | `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --no-build --verbosity minimal` | **Passed: 220 / 220** (`Calculations.Tests: 211`, `Desktop.Tests: 8`, `Integration.Tests: 1`; `Failed: 0`, `Skipped: 0`) | `0 Warning(s)`, `0 Error(s)` | `0` |

### Fixture Coverage Executed & Passed in xUnit
- `TST-TDS-SAL-01` (Customer Sale Net AR after TDS + exact Paid settlement)
- `TST-SAL-01`, `TST-PUR-01` (Gross & Net Party Amount with cess, freight charges, round-off)
- `TST-RCM-PUR-01` / `TST-RCM-PUR-02` (RCM GST included in statutory Gross, excluded from supplier Net AP)
- `TST-RET-01`, `TST-RET-02` (SalesReturn & PurchaseReturn positive settlement amounts + opposite signed ledger impacts)
- `TST-PAYOUT-WO-01` (Payment-Out with cash + settlement discount + write-off separated cleanly)
- `TST-BAL-01` & `TST-BAL-01B` (Alpha `+₹916.00 Dr` ordinary AR, Beta `-₹753.00 Cr` ordinary AP, Alpha `-₹84.00 Cr` State 6 Customer Credit Advance & payment-level `₹84.00` unallocated advance)
- Plus deterministic regression tests for `DEC-M225-01` (dust ticks `5`, `10`, `11`, `0`-tick default, explicit write-off close-out), `DEC-M225-02` (reversed/cancelled allocation invariant), `DEC-M225-03` (Draft/Validated rejection), Supplier Debit Advance (State 6), Zero aggregate balance from offsetting vouchers/returns (`Zero`, never `Paid`), reversed allocation exclusion, and checked `Int64` overflow boundaries.

---

## 4. Known Limitations & Explicit Out-of-Scope Boundaries

- **Pure calculation layer only:** Persistence (`payment_allocations`, `vouchers.cached_balance_money_scaled`, `payments.cached_unallocated_money_scaled`), General Ledger posting, and UI workflows belong to Milestones M3–M5.
- **No statutory TDS/TCS rule evaluation:** M2.2.5 consumes caller-supplied effective/incremental TDS and debit-triggered TCS amounts; statutory threshold/regime/date evaluation remains reserved for M2.2.7 (subject to `TAX-GATE-01` external CA review).
- **No FIFO inventory costing:** Reserved for M2.2.6.
- **No cheque workflow (`ADR-001 PO-1`):** Deferred to v2.

---

## 5. Next Steps

1. Product Owner review of the uncommitted M2.2.5 diff and verification results.
2. Upon M2.2.5 acceptance, proceed to **M2.2.6 — Pure FIFO Inventory Costing & Lot Allocation Engine** (starting with read-only preflight plan).

