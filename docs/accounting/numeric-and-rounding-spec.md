# LedgerDesk — Numeric, Scaling, Rounding & Settlement Specification (Phase 7.5.2 / M2.1 Synchronized)

**Document ID:** `NUM-SPEC-7.5.2` (synchronized with Milestone 2.1 Domain API `IMPL-P8-M2.1`)  
**Gate Coverage:** `G2` (Numeric Model)  
**Status:** Authoritative Specification Baseline — Synchronized with Implemented `LedgerDesk.Domain.Numeric` Value Objects  
**Related Documents:** [accounting-and-fifo-spec.md](./accounting-and-fifo-spec.md), [tax-and-statutory-spec.md](./tax-and-statutory-spec.md), [company-schema.sql](../database/company-schema.sql), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md)

---

## 1. Canonical Internal Scales & Naming Conventions

| Domain | Constant | Scale Factor | Example Representation | SQLite Type | Canonical Column Suffix |
|---|---|---:|---|---|---|
| **Monetary values** | `MONEY_SCALE` | `10,000` ($10^4$) | `₹1.0000 = 10,000`; `₹100.00 = 1,000,000` | Signed 64-bit `INTEGER` | `*_money_scaled` |
| **Quantities** | `QUANTITY_SCALE` | `10,000` ($10^4$) | `1.0000 = 10,000`; `1.2500 kg = 12,500` | Signed 64-bit `INTEGER` | `*_quantity_scaled` |
| **Percentage rates** | `RATE_SCALE` | `10,000` ($10^4$) | `18.00% = 180,000`; `0.25% = 2,500` | Signed 64-bit `INTEGER` | `*_percentage_scaled` |
| **Basis points (only if explicitly needed)** | `BPS_SCALE` | `100` ($10^2$) | `18.00% = 1,800 bps` | Signed 64-bit `INTEGER` | `*_rate_bps` |
| **Exchange rates (deferred v2+)** | `FX_SCALE` | `1,000,000` ($10^6$) | `83.452500 = 83,452,500` | Signed 64-bit `INTEGER` | `*_fx_scaled` |

### Strict Prohibitions (`NUM-RULE-01`)
1. **NEVER** use `double`, `float`, or SQLite `REAL` for monetary, tax, quantity, cost, or accounting calculations.
2. **NEVER** name `10,000`-scaled monetary columns `*_minor` (1 storage tick is `₹0.0001`, not 1 paisa `₹0.01`).
3. **NEVER** name `10,000`-scaled percentage columns `*_bps`.
4. **NEVER** scatter `* 10000` / `/ 10000` literals across services or repositories — ALL conversions pass exclusively through `LedgerDesk.Domain` value objects and centralized Dapper type handlers.

---

## 2. Exact Arithmetic, Overflow Protection & SQLite Aggregation Rules

### 2.1 Percentage Rate Multiplication (`RATE_SCALE = 10,000`)
Applying a `PercentageRate` (`rate_percentage_scaled`, where $18\% = 180{,}000$) to a `Money` amount (`amount_money_scaled`):
$$\text{Result}_{\text{money\_scaled}} = \text{Round}\!\left(\frac{(\text{decimal})\,\text{amount\_money\_scaled} \times (\text{decimal})\,\text{rate\_percentage\_scaled}}{1{,}000{,}000\text{m}}\right)$$
*Verification:* `₹2,090.00` (`20,900,000`) × `18%` (`180,000`) ÷ `1,000,000` = `3,762,000` (`₹376.2000`).

### 2.2 Quantity × Unit Price (`QUANTITY_SCALE = 10,000`)
$$\text{Gross}_{\text{money\_scaled}} = \text{Round}\!\left(\frac{(\text{decimal})\,\text{quantity\_scaled} \times (\text{decimal})\,\text{unit\_price\_money\_scaled}}{10{,}000\text{m}}\right)$$
*Verification:* `20.0000` (`200,000`) × `₹110.0000` (`1,100,000`) ÷ `10,000` = `22,000,000` (`₹2,200.0000`).

### 2.3 Checked Arithmetic & SQLite `SUM()` vs. `TOTAL()` Policy (`NUM-RULE-02`)
- Signed 64-bit integers (`long`) span `±922,337,203,685,477.5807` (±₹922.33 trillion).
- **C# Calculation Layer:** Every operation inside `Money`, `Quantity`, and `PercentageRate` uses `checked` integer arithmetic and `System.Decimal` (28–29 exact decimal digits) for intermediate products and quotients, converting back to `long` only at defined rounding/persistence boundaries via checked conversion.
- **SQLite `SUM()` vs. `TOTAL()` Behavior (Verified on SQLite 3, fixes `AUD-NUM-01`):**
  - SQLite `TOTAL(col)` **always** computes in IEEE-754 `REAL` (53-bit significand) and can silently mask a 1-tick imbalance on large sums. **`TOTAL()` is strictly BANNED for all monetary and quantity queries.**
  - SQLite `SUM(col)` preserves exact `Int64` arithmetic and raises `SQLITE_ERROR / integer overflow` if the running sum exceeds `Int64.MaxValue` (`9,223,372,036,854,775,807`). While this prevents silent journal corruption, it represents an availability hazard on extreme multi-year aggregates.
  - **Mandatory Rule:** Journal-posting triggers may use `COALESCE(SUM(debit_money_scaled), 0) - COALESCE(SUM(credit_money_scaled), 0)` for single-voucher safety alongside C# `checked`/`decimal` pre-verification; **all high-volume financial reports** (Trial Balance, General Ledger, P&L, Balance Sheet, Party Statement) MUST accumulate persisted `Int64` row or grouped amounts in **C# `decimal`** inside the `DataAccess`/`Reporting` boundary and never rely on SQLite floating-point aggregation.

---

## 3. Centralized Value Objects (`LedgerDesk.Domain.Numeric`)

All value objects are immutable `readonly record struct` types backed by signed 64-bit integers (`long`, canonical scale `10,000`), use checked arithmetic, expose **zero implicit conversion operators** (`op_Implicit`) to prevent hidden rounding or precision loss, and never use `float` or `double`.

| Value Object | Backing Representation | Implemented Milestone 2.1 Public API & Invariants |
|---|---|---|
| `Money` | `readonly record struct` wrapping `long ScaledValue` (`10^4`; range `±922,337,203,685,477.5807`) | Factories: `FromScaled(long)`, `FromDecimal(decimal, RoundingMode = AwayFromZero)`, `FromDecimalExact(decimal)` *(rejects >4 decimals)*. Conversions/ops: `ToDecimal()`, checked `+`, `-`, unary `+`/`-`, `Add`, `Subtract`, `Negate`, `Abs`, `MultiplyBy(Quantity, RoundingMode)`, `RoundTo(int, RoundingMode)`, `Sum(IEnumerable<Money>)` *(accumulates in exact `decimal`)*, `IsWithinTicks(Money, long)` *(enforces `0..10` ticks)*, `Format(int displayScale = 2, string? currencySymbol = null, IFormatProvider? formatProvider = null)`, `IComparable<Money>`. |
| `Quantity` | `readonly record struct` wrapping `long ScaledValue` (`10^4`) | Factories: `FromScaled(long)`, `FromDecimal(decimal, int unitDecimalPlaces = 4, RoundingMode = AwayFromZero)`, `FromDecimalExact(decimal, int unitDecimalPlaces = 4)`, `FromNonNegativeDecimal(...)`, `FromPositiveDecimal(...)`. Conversions/ops: `ToDecimal()`, checked `+`, `-`, unary `+`/`-`, `Add`, `Subtract`, `Negate`, `Abs`, `ConvertUnit(decimal conversionFactor, int targetUnitDecimalPlaces = 4, RoundingMode = AwayFromZero)` *(rejects `<= 0` factor)*, `Format(int unitDecimalPlaces = 4, IFormatProvider? formatProvider = null)`, `IComparable<Quantity>`. |
| `PercentageRate` | `readonly record struct` wrapping non-negative `long ScaledValue` (`percent × 10^4`; rejects `< 0`) | Factories: `FromScaled(long)`, `FromPercent(decimal, RoundingMode = AwayFromZero)`, `FromPercentExact(decimal)`, `FromBoundedPercent(decimal, decimal maxPercent = 100m, RoundingMode = AwayFromZero)`, explicit true basis-point conversion `FromBasisPoints(long)` (`18% = 1,800 bps -> 180,000`). Conversions/ops: `ToPercent()`, `ToFraction()` (`/ 1,000,000m`), `ToBasisPointsDecimal()`, `ToBasisPointsExact()` *(throws on sub-bps rates)*, `ApplyTo(Money, RoundingMode)` & `ApplyTo(Money, int resultDecimalPlaces, RoundingMode)`, checked `+`, `-` *(rejects negative result)*, `Format(int decimalPlaces = 2, IFormatProvider? formatProvider = null)`, `IComparable<PercentageRate>`. |
| `TaxAmount` | `readonly record struct` (`Cgst`, `Sgst`, `Igst`, `Cess`, `AdditionalCess` as `Money`) | Factories: `Create(cgst, sgst, igst, cess, additionalCess)`, `ForIntraState(cgst, sgst, cess, additionalCess)`, `ForInterState(igst, cess, additionalCess)`, `Zero`. Enforces non-negative components, intra-state (`CGST`/`SGST`) vs. inter-state (`IGST`) exclusivity, and construction-time checked overflow validation. Computed properties: `TotalGst`, `TotalCess`, `TotalTax`, `IsZero`, `IsIntraState`, `IsInterState`. Checked `+`, `-`, `FormatSummary(int displayScale = 2, IFormatProvider? formatProvider = null)`, `IComparable<TaxAmount>`. |
| `RoundingMode` & `NumericRounding` | `enum RoundingMode` (`AwayFromZero`, `ToEven`, `Floor`, `Ceiling`) + exact `decimal` helper | Centralizes validated `0..4` decimal rounding (`NumericRounding.Round`, `RoundToInt64`, `ValidateDecimalPlaces`) across all value objects with zero floating-point math. |
| `ExchangeRate` | `readonly record struct` wrapping `long ScaledValue` (`10^6`) | Reserved for deferred multi-currency (v2+; not implemented in v1). |

---

## 4. Eight-Context Rounding Policy Matrix (`NUM-RULE-03`)

Every rounding stage has an explicit, centralized policy. The active rounding policy snapshot is persisted on every voucher (`vouchers.rounding_policy_json`) so historical documents reproduce identically even if company settings change later.

| # | Context | Default Policy (v1 INR) | Configurable? | Invariant / Notes |
|---|---|---|---|---|
| 1 | **Line-level discount** | Exact `decimal` → round to currency display scale (`2` decimals, `RoundingMode.AwayFromZero`) | Yes | Persisted on `voucher_lines.discount_money_scaled` |
| 2 | **Line-level GST (CGST/SGST/IGST/Cess)** | Exact `decimal` → round each tax component to `2` decimals (`RoundingMode.AwayFromZero`) | Yes | Intra-state splits explicitly via `cgst_percentage_scaled` and `sgst_percentage_scaled` |
| 3 | **Voucher-level tax aggregation** | Exact sum of rounded line-level tax components + charge taxes, grouped by `voucher_tax_breakups` key | Fixed | Guarantees printed line taxes equal voucher tax summary & GSTR-1 rate buckets |
| 4 | **Additional charges (`voucher_charges`)** | Charge taxable & charge tax rounded to `2` decimals (`RoundingMode.AwayFromZero`) | Yes | Included in `voucher_tax_breakups` |
| 5 | **Multi-item landed-cost / freight allocation** | Pro-rata by taxable value in `decimal` using **largest-remainder allocation** so $\sum \text{allocated} = \text{total\_charge}$ to the exact storage tick | Fixed (conservation invariant) | Prevents 1-tick drift between voucher total and FIFO inventory valuation |
| 6 | **Final invoice round-off** | Optional (`Enabled`/`Disabled`); Modes: `Nearest`, `Floor`, `Ceiling`; Increments: `1, 5, 10, 50, 100, 1000` major units | Yes (persisted per voucher) | Residual `round_off = grand_total - pre_round_total` posted explicitly to `Round Off` ledger |
| 7 | **General Ledger posting** | **ZERO rounding during posting** — lines post exact persisted `*_money_scaled` amounts | Fixed (hard invariant) | $\sum \text{debit\_money\_scaled} \equiv \sum \text{credit\_money\_scaled}$ to exact `0` ticks |
| 8 | **Report & UI display** | Formatted to `company_profile.currency_display_scale` (`0..4` decimals, default `2`) | Display-only | Formatting NEVER feeds back into persisted ledger balances |

> [!NOTE]
> `RoundingMode.AwayFromZero` is the default v1 commercial invoicing convention, NOT an unchangeable assumption of statutory law. All rounding helpers and value-object rounding methods accept an explicit `RoundingMode` (`AwayFromZero`, `ToEven`, `Floor`, or `Ceiling`) so alternative policies can be selected cleanly where required.

### 4.1 Implementation Status Boundary

**Implemented and tested:**
- **M2.1:** Domain numeric value objects (`Money`, `Quantity`, `PercentageRate`, `TaxAmount`), canonical scales (`LedgerDeskConstants`), rounding primitives (`RoundingMode`, `NumericRounding`), and settlement tick tolerance (`Money.IsWithinTicks`, `0..10` ticks inclusive).
- **M2.2.1:** Accounting domain enums (`LedgerDesk.Domain.Accounting`) and immutable calculation contracts (`RoundingPolicySnapshot` and GST, settlement, FIFO, and withholding input/result contracts).
- **M2.2.2:** Centralized rounding engine (`IRoundingPolicyEngine` / `RoundingPolicyEngine`, `InvoiceRoundOffResult`) implementing **Contexts 1, 2, 3, 4, 6, 7, and 8**.
- **M2.2.3:** Context 5 multi-item freight and landed-cost allocation (`ILandedCostAllocator` / `LargestRemainderLandedCostAllocator`) using exact rational `BigInteger.DivRem` Hamilton largest-remainder allocation with exact `0`-tick conservation ($\sum \text{allocated} = \text{total\_charge}$). *(All 8 rounding contexts are now implemented and tested.)*
- **M2.2.4:** Pure GST calculation engine (`IGstCalculationEngine` / `GstCalculationEngine`, `VoucherGstCalculationRequest`) covering actual tax, MRP deemed tax, inclusive/exclusive pricing, additional charges, composition-scheme rules, RCM statutory totals, and UTGST v1 jurisdiction guards.
- **M2.2.5:** Pure Net AR/AP settlement calculator and 7-state integer-tick settlement classifier (`ISettlementCalculationEngine` / `SettlementCalculationEngine`, `PaymentAllocationContracts`) covering Statutory Gross vs. Net Party Amount separation, voucher-level settlement classification (`DEC-M225-01..03`), payment-level cash/discount/write-off allocation and unallocated advance evaluation, and normal-side-aware party balance standing (`§6.1`).
- **M2.2.6:** Pure FIFO inventory costing and lot allocation engine (`IStockValuationStrategy` / `FifoStockValuationEngine`, `FifoInventoryContracts`) covering inbound lot costing with signed quantization residual (`DEC-M226-02`, `UQ-FIFO-RESIDUAL-01` Option A), universal backdate guard coverage across all 8 `StockMovementType` values and future-dated lot isolation (`DEC-M226-01`), deterministic FIFO outbound consumption, linked/unlinked Sales & Purchase Returns with fallback audit metadata, full/partial controlled reversals with cumulative reversal caps, `DB-02` algebraic lot reconciliation, and closing inventory valuation.
- **M2.2.7:** Pure event-date TDS/TCS statutory evaluation engine (`IWithholdingCalculationEngine` / `WithholdingCalculationEngine`, `WithholdingEngineContracts`) covering explicit statutory trigger-date resolution including `PeriodEndDate` (zero `DocumentDate`/`PostingDate` fallback), `IT_ACT_1961`/`IT_ACT_2025` regime cutover (`2026-04-01`), ordered fail-closed rule selection (`DEC-M227-01..02`, `DEC-M227-06`), non-triggering cash-only outcomes (`DEC-M227-03`), annual-aggregate catch-up & separated `ExcessOverThreshold` calculations (`DEC-M227-04..05`), all five withholding rounding modes (including statutory Section `288B`), regime-aware deposit due dates with provisional March TCS flagging (`UQ-TAX-05`), `TAX-04` idempotency keys, and `TAX-03` append-only reversal evaluation — with zero hardcoded production statutory rate tables (`TAX-GATE-01` CA/practitioner review gate remains in force).
- **Phase 9 (`P9.1`–`P9.5`):** SQLite persistence foundation, Dapper numeric (`Money`, `Quantity`, `PercentageRate`), strict UTC ISO-8601 date/timestamp (`DateOnly`, `DateTimeOffset` with `DateTimeStyles.None`), and 47 persisted enum type handlers (`SqlEnumCodec`, `DapperTypeHandlerRegistrar`, `60/60` `CHECK IN` schema drift coverage), `WorkspacePathGuard`, dedicated-thread `WorkspaceMutexLock`, versioned `SqliteMigrationRunner` (Registry v1 + Company v1–v2 including `DEC-P9-05` zero-cash `SettlementAdjustment`), hardened `SqliteUnitOfWorkFactory` & `SqliteExceptionTranslator` (41 canonical trigger codes), all 20 company master-data and transactional Dapper repositories, crash-recoverable `.abak` backup/restore/startup recovery (`P9.4` + fail-closed safety correction), and Desktop Composition Root DI wiring, mandatory startup recovery, and deterministic `--smoke-test` (`P9.5`).

**Still planned:**
- Phase 10+ Application-layer posting/use-case orchestrators, interactive WPF workflows/dialogs, and final statutory release verification (`TAX-GATE-01` remains open).

---

## 5. Statutory Invoice Gross vs. Net Party Settlement Basis (`NUM-RULE-04`)

A voucher has **two distinct monetary totals** whenever statutory withholding (`TDS`) or Reverse Charge (`RCM`) applies:

1. **Statutory Invoice Gross (`vouchers.grand_total_money_scaled`):**
   - Represents the gross statutory invoice value printed on the tax invoice and reported in GST returns (e.g., GSTR-1 `val`).
   - Formula: `taxable_total + charges_total + cgst_total + sgst_total + igst_total + cess_total + tcs_money_scaled + round_off_money_scaled`.
2. **Collectible AR / Payable AP (`vouchers.net_party_amount_money_scaled`):**
   - Represents the **exact amount owed by the customer (`AR`) or owed to the supplier (`AP`)**, and is the **sole authoritative settlement basis** for `cached_balance_money_scaled`, `payment_allocations`, and `cached_payment_status`:

| Voucher Scenario | `grand_total_money_scaled` (Invoice Gross) | `net_party_amount_money_scaled` (Settlement & AR/AP Basis) |
|---|---|---|
| **Standard Sale (no TDS)** | `InvoiceGross` (incl. GST, Cess, Charges, TCS if debit-triggered, Round-Off) | `InvoiceGross` *(for `ReceiptOnly` TCS rules, TCS is recognized on receipt, not added to invoice AR)* |
| **Sale with Customer-Deducted TDS** | `InvoiceGross` | `InvoiceGross - tds_money_scaled` *(TDS is debited to `TDS Receivable`, not `AR`)* |
| **Standard Purchase (Forward Charge, no TDS)** | `InvoiceGross` | `InvoiceGross` |
| **Standard Purchase with TDS Deducted by Us** | `InvoiceGross` | `InvoiceGross - tds_money_scaled` *(if advance TDS was already deducted earlier on `payment_date`, only the incremental voucher TDS reduces remaining AP; see [tax-and-statutory-spec.md §4.2](./tax-and-statutory-spec.md))* |
| **Purchase under Reverse Charge (`is_reverse_charge = 1`)** | `InvoiceGross` *(or taxable + charges + RCM GST + RO)* | `taxable_total + charges_total + round_off_money_scaled - tds_money_scaled` *(RCM GST is payable to Government via `Output RCM GST Liability`, NEVER to supplier)* |
| **Sales Return / Purchase Return** | `ReturnGross` | Net return credit/debit reducing AR/AP (adjusted for any reversed TDS/RCM) |
| **Cash Expense (no Party)** | `ExpenseGross` | `0` *(settled immediately at posting; no AR/AP balance)* |
| **Credit Expense (with Party)** | `ExpenseGross` | `ExpenseGross - tds_money_scaled` (excluding RCM GST if RCM applies) |

> [!IMPORTANT]
> Never use `grand_total_money_scaled` as the settlement basis when `tds_money_scaled > 0` or `is_reverse_charge = 1`. Doing so leaves a permanent unpaid ghost balance equal to the statutory deduction or RCM tax.

---

## 6. Tick-Based Settlement Tolerance & 7-State Classification (`NUM-RULE-05`)

With `MONEY_SCALE = 10,000`, 1 storage tick equals `₹0.0001`. Settlement comparisons NEVER use floating-point epsilons smaller than 1 tick.

- **Default Tolerance (`LedgerDeskConstants.DefaultSettlementToleranceTicks`):** `0` ticks (exact integer match).
- **Optional Dust Close-Out Tolerance (`0..10` ticks, enforced by `Money.IsWithinTicks` against `LedgerDeskConstants.MaxSettlementToleranceTicks = 10`):** `0..10` integer ticks (`₹0.0000`–`₹0.0010`); values `< 0` or `> 10` throw `ArgumentOutOfRangeException`. Any residual closed out within tolerance MUST be explicitly recorded in `write_off_money_scaled` and posted to the `Write-Off / Round-Off` ledger account — never silently discarded.

Let $N = \text{net\_party\_amount\_money\_scaled}$, $A = \sum(\text{allocated} + \text{discount} + \text{write\_off})$ across non-reversed `payment_allocations`, and $B = N - A$:

| # | Settlement State | Exact Condition | Persisted / Ledger Behavior |
|---|---|---|---|
| 1 | **Zero-Value / Non-Credit** | $N = 0$ and `status = 'Posted'` | `cached_payment_status = 'ZeroValue'`, `cached_balance_money_scaled = 0`; cannot receive payment allocations |
| 2 | **Unpaid** | $N > 0$ and $A = 0$ | `cached_payment_status = 'Unpaid'`, `cached_balance_money_scaled = N` |
| 3 | **Partial** | $N > 0$ and $0 < A < N$ | `cached_payment_status = 'Partial'`, `cached_balance_money_scaled = B` |
| 4 | **Paid** | $N > 0$ and $A = N$ ($B = 0$) | `cached_payment_status = 'Paid'`, `cached_balance_money_scaled = 0` |
| 5 | **Overpayment (Advance)** | Payment amount $P > \sum \text{allocated}$ | Allocation to each voucher is capped at remaining balance $B$; excess $P - \sum \text{allocated} > 0$ is explicitly preserved in `payments.cached_unallocated_money_scaled` as Party Advance — **never silently dropped** |
| 6 | **Credit Balance (Returns / Advances)** | Party signed net balance lies on the opposite side of the party's normal account balance (Customer Credit $< 0$; Supplier Debit $> 0$) | Surfaced explicitly as Customer Credit Advance / Supplier Debit Advance on Party Statement & Balance Sheet |
| 7 | **Reversed / Cancelled** | Voucher `status IN ('Reversed', 'Cancelled')` or Payment reversed | Linked `payment_allocations` marked `is_reversed = 1`, voucher balances recomputed from remaining active allocations, reversed voucher marked `cached_payment_status = 'Reversed'` |

### 6.1 Normal-Side-Aware Party Balance Rule & Scope Separation

Settlement classification operates across **three distinct scopes** that must never be conflated:

1. **Voucher-Level Classification (`ZeroValue`, `Unpaid`, `Partial`, `Paid`, `Reversed`):** Determined solely from a single voucher's `net_party_amount_money_scaled`, its active non-reversed allocations (`allocated + discount + write_off`), and its lifecycle status. Draft and Validated vouchers are excluded from settlement classification. Reversed or Cancelled vouchers must have zero active allocations. Dust residuals within `0..10` ticks keep the voucher `Partial` until closed by an explicit `write_off_money_scaled` entry.
2. **Payment-Level Classification (`OverpaymentAdvance`, `Paid`):** Determined from a payment document's actual cash/bank amount $P$ versus actual cash allocated $\sum \text{allocated}$ (settlement discounts and write-offs reduce voucher balances without consuming cash). Excess $P - \sum \text{allocated} > 0$ is classified as `OverpaymentAdvance` (State 5); $P = \sum \text{allocated}$ is `Paid`.
3. **Party-Level Aggregate Balance Classification (`OrdinaryReceivable`, `OrdinaryPayable`, `Zero`, `CustomerCreditAdvance`, `SupplierDebitAdvance`):** Evaluated using the standard accounting sign convention (**Debit `> 0`**, **Credit `< 0`**, **Zero `= 0`**) against the party's explicit normal balance side.

| Party Account Role | Normal Side | Signed Net Balance | Party Balance Standing | State 6 (`CreditBalance`)? | Accounting Meaning |
|---|---|---|---|---|---|
| **Customer (AR)** | `Debit` (`+`) | `> 0` (Debit) | `OrdinaryReceivable` | **No** (`null`) | Ordinary Accounts Receivable owed by the customer; does not imply whether underlying invoices are `Unpaid` or `Partial`. |
| **Customer (AR)** | `Debit` (`+`) | `= 0` (Zero) | `Zero` | **No** (`null`) | Zero net aggregate balance — defined as **`Zero`**, **never `Paid`** (offsetting invoices, returns, credit notes, or advances may net to zero without individual vouchers being settled). |
| **Customer (AR)** | `Debit` (`+`) | `< 0` (Credit) | `CustomerCreditAdvance` | **Yes** (`CreditBalance`) | Opposite-side balance: Customer Credit Advance / unadjusted credit note liability. |
| **Supplier (AP)** | `Credit` (`-`) | `< 0` (Credit) | `OrdinaryPayable` | **No** (`null`) | Ordinary Accounts Payable owed to the supplier (e.g., `-₹753.00 Cr` is ordinary AP, never State 6); does not imply whether underlying bills are `Unpaid` or `Partial`. |
| **Supplier (AP)** | `Credit` (`-`) | `= 0` (Zero) | `Zero` | **No** (`null`) | Zero net aggregate balance — defined as **`Zero`**, **never `Paid`** (offsetting bills, purchase returns, debit notes, or advances may net to zero without individual vouchers being settled). |
| **Supplier (AP)** | `Credit` (`-`) | `> 0` (Debit) | `SupplierDebitAdvance` | **Yes** (`CreditBalance`) | Opposite-side balance: Supplier Debit Advance / unadjusted debit note asset. |

> [!IMPORTANT]
> An aggregate party balance of `0` MUST be reported as **`Zero`**, never as voucher status `Paid`, and an ordinary AR/AP balance MUST NOT be mapped to voucher statuses `Unpaid` or `Partial`. State 6 (`CreditBalance`) is emitted **only** when a party's signed aggregate balance is on the opposite side of its normal account balance (`Customer Credit < 0` or `Supplier Debit > 0`).

