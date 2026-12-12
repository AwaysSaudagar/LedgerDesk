# LedgerDesk — v1.0 Scope, Milestones, Delivery Safeguards & Readiness Gates (Phase 7.5.2 Baseline)

**Document ID:** `SCOPE-DEL-7.5.2`  
**Gate Coverage:** `G8` (v1 Scope), `G9` (Delivery Readiness), and Reassessed `G1`–`G9` Register  
**Status:** Authoritative Phase 7.5.2 Baseline — Reconciled with [ADR-001 (`PO-1`–`PO-4`)](./ADR-001-v1-scope-and-po-decisions.md), [ADR-002](./ADR-002-architecture-and-toolchain.md), and [Phase 7.5.2 Audit Report](../audit-history/phase7.5.2-correction-and-verification-report.md)

---

## 1. Authoritative v1.0 Scope Boundary (`G8`)

### 1.1 Approved v1.0 Capabilities
| Functional Area | Included v1.0 Scope |
|---|---|
| **Company Management** | Multiple local offline companies (`registry.db` + isolated `Companies/<uuid>/company.db` derived strictly from canonical 36-char UUID v4), company profile (incl. `entity_type`, `prior_fy_turnover_band`, `aato_tier`), financial-year setup, FY soft-lock & audited privileged reopen, crash-recoverable `.abak` backup & restore (`BKP-SPEC-7.5.2`) |
| **Master Data** | Customers, Suppliers (incl. `entity_type`, `residency_status`, `pan_status`), Items (Goods & Services), Units & secondary conversions, Item Categories, Effective-dated GST Tax Rates, **Structured Effective-Dated TDS/TCS Withholding Rules (`withholding_tax_rules`, `PO-3`)**, Chart of Accounts, Expense Categories, Manual Opening Balances & Opening Stock (`PO-4`) |
| **Billing** | Sales invoices, Purchase invoices (Forward Charge & RCM), Sales returns (Credit Notes), Purchase returns (Debit Notes), Expense vouchers, FY-scoped document numbering (`document_series`), QuestPDF invoice PDF & thermal printing |
| **Inventory (FIFO Only)** | Opening stock, purchases, sales, **FIFO valuation behind `IStockValuationStrategy`** (Weighted Average deferred), identity-protected `stock_lots` algebraically reconciled against append-only `stock_lot_allocations` (`DB-02`), deterministic partial/repeated/reversed sales returns (`lot_allocation_id DESC`), strict purchase return remaining-lot guard, cross-FY carryover lot consumption, stock adjustment documents, stock valuation summary |
| **Payments & Banking** | Receipts (`Payment-In`), Payments (`Payment-Out`) via `Cash`, `BankTransfer`, `UPI`, `Card`; many-to-many allocation against `net_party_amount_money_scaled`; partial settlements; settlement discounts & write-offs; party advances/overpayments; contra transfers (`bank_transfers`) |
| **Double-Entry Accounting** | 11-step `BEGIN IMMEDIATE` GL posting (`journal_entries` + `journal_lines`), automatic voucher/payment/transfer/stock/withholding posting, manual journal entries (usable for manual depreciation in v1), controlled reversals, Day Book, General Ledger, Trial Balance, Profit & Loss, Balance Sheet, **Cash & Bank Book (`PO-2`)** |
| **Tax & Statutory Reports** | CGST/SGST/IGST/Cess, inclusive/exclusive pricing, freight capitalization/expensing, item-level opt-in MRP deemed tax, Purchase RCM & Sec 17(5) ITC classification, **event-date-driven TDS/TCS (`withholding_events`, `PO-3`, subject to CA sign-off)**, GSTR-1 export (after official GSTN schema/validator check), Purchase Register & ITC Reconciliation export, GSTR-3B working summary (labeled non-filing working report) |

### 1.2 Explicitly Excluded / Deferred (Out of v1.0 Scope)
- **Cheque lifecycle workflow** (`payment_events`, `cheque_status`, `'Cheque'` payment mode, `'ChequeClear'`/`'ChequeBounce'`, `PAY-004`) — **deferred to v2 (`PO-1`)**
- **Formal Cash Flow Statement** (AS-3 / Ind AS 7 Operating/Investing/Financing indirect method) — **deferred to v2 (`PO-2`)**
- **Client CSV / third-party data migration tools** — **excluded from v1 (`PO-4`)**
- Weighted Average stock valuation (interface ready, implementation deferred)
- Automated fixed-asset depreciation schedules & fixed-asset lifecycle
- Manufacturing / BOM, batch & serial tracking, sales/purchase orders, estimates, delivery challans, multi-currency, destructive FY database splitting, voucher binary attachments, cloud sync, web portal, multi-user concurrency, bank feed reconciliation, automatic online tax-law downloads

---

## 2. Phase 8 Implementation Milestones (Not Yet Authorized to Start)

| Milestone | Scope | Mandatory Exit Acceptance Criteria |
|---|---|---|
| **M1 — Solution Foundation** | Create `LedgerDesk.sln`, 7 `src/` projects (`Application` owns `IUnitOfWork` & repository interfaces per `ADR-002`), 3 `tests/` projects, `Directory.Build.props`, `global.json`, Composition Root DI wiring (`Desktop/Composition/`), Serilog | Clean `dotnet build` & `dotnet test` targeting `net10.0-windows` under host SDK `11.0.100`; **`ARCH-TEST-01..05` 100% PASS** |
| **M2 — Domain & Calculations** | `Money`, `Quantity`, `PercentageRate`, `TaxAmount`, 8-context rounding, GST, MRP deemed tax, FIFO calculator, Net AR/AP calculator, structured event-date TDS/TCS engine | 100% PASS on `LedgerDesk.Calculations.Tests` covering all `TST-PUR/SAL/RET/STK/TDS/TCS/RCM/PAYOUT` calculation fixtures |
| **M3 — SQLite Persistence** | `registry.db` (`3` tables) & `company.db` (`30` tables) migration `0001`, SHA-256 migration runner, WAL/FK/FULL connection factory, `WorkspacePathGuard`, `SqliteUnitOfWork`, Dapper repositories, crash-recoverable `.abak` backup/restore | 100% PASS on file-backed SQLite `Integration.Tests`: `DB-001..003`, `TST-DB01-01..04`, `TST-DB02-01..09`, **`BKP-FI-01..12`**, `FY-001..002`, `CMP-001`, `PRAGMA integrity_check = ok`, `PRAGMA foreign_key_check = 0` |
| **M4 — Accounting Engine** | COA seeder, 11-step `BEGIN IMMEDIATE` journal poster, voucher/payment/transfer/stock/withholding posting, controlled reversal, FY lock/reopen, idempotency | 100% PASS on `JRN-001..004`, `PAY-001..003`, `STK-001..004`, `TST-TDS-*`, `TST-TCS-*`, `TST-RCM-*`, `TST-PAYOUT-WO-01`, `TST-BAL-01/01B`, `RPT-001..002` |
| **M5 — First Vertical Slice** | End-to-end WPF + SQLite flow: Company Setup → Party → Item → Purchase → Sale → Receipt → Stock → Journals → Invoice PDF → Ledger Reports | End-to-end flow reconciles to exact `0` ticks across invoices, payments, stock lots, journals, Trial Balance, and Balance Sheet (including rollback & reversal) |
| **M6a — Operational v1 Completion** | Returns, Expenses, Contra Transfers, Stock Adjustments, Opening Balances/Opening Stock UI, Event-Date TDS/TCS UI, Party Statements | Deterministic fixtures & ViewModel tests pass; zero cheque or legacy migration code |
| **M6b — Statutory Reports, Financial Statements & Printing** | P&L, Balance Sheet, Cash & Bank Book (`PO-2`), GSTR-1 JSON export, Purchase Register/ITC Reconciliation Excel, GSTR-3B working summary, Thermal printing | Official GSTN Offline Tool validation passes; CA/GST practitioner sign-off (`UQ-TAX-01..06` resolved) & client acceptance completed |

---

## 3. Ten Mandatory Client Delivery Safeguards (`G9`)

1. **Written Scope Freeze:** Freeze v1.0 scope (`PO-1`–`PO-4`) in writing with the client.
2. **Written Explicit Exclusions:** Document all excluded/deferred features (cheques, formal Cash Flow, CSV/legacy migration, multi-user, cloud sync, BOM, batch/serial) explicitly.
3. **Workflow Sign-Off:** Obtain written client approval on invoice, return, payment, Net AR/AP settlement, and reversal workflows.
4. **Independent Tax & Accounting Review:** Obtain Chartered Accountant / GST practitioner sign-off on GST calculations, GSTR-1/3B outputs, and effective-dated TDS/TCS rules (`UQ-TAX-01`–`06`), plus official GSTN Offline Tool validation.
5. **Acceptance Datasets:** Agree on deterministic acceptance fixtures and anonymized client sample invoices.
6. **Backup & Restore Responsibility:** Define written client vs. vendor responsibilities for backup schedules, offsite storage, and verified restore drills (`BKP-FI-01`–`12`).
7. **Data Migration Responsibility:** Confirm in writing that legacy CSV/third-party data migration is excluded from v1.0 (`PO-4`) and onboarding uses clean Opening Balances and Opening Stock.
8. **Support Period & Defect Handling:** Agree in writing on post-delivery support duration, defect triage SLAs, and escalation paths.
9. **Post-Delivery Statutory Change Policy:** Define how post-delivery GST/CBIC/Income-tax law and GSTN schema changes are scoped, validated, and delivered.
10. **Non-Parity Disclaimer:** Explicitly state that LedgerDesk is an independent accounting application and does not guarantee feature parity with any existing third-party software.

---

## 4. Phase 7.5.2 Reassessed Readiness Gate Register (`G1`–`G9`)

> **Distinction Enforced:** Every gate below separates **Documentation Readiness** from **Implementation & Test Readiness**. No gate requiring `.NET 10` build verification, file-backed SQLite integration tests, xUnit execution, or CA/GSTN review is marked `READY`.

| Gate | Domain | Documentation Readiness | Overall Implementation Readiness | Observed Evidence (Phase 7.5.2) | Remaining Conditions / Blockers | Blocks |
|---|---|---|---|---|---|---|
| **G1** | **Architecture** | `READY` | **`READY WITH CONDITIONS`** | `ADR-002` locks `Application`-owned interfaces; acyclic DAG; `WorkspacePathGuard` containment specified (`DB-01`). | 1. Empirical `net10.0-windows` build under host SDK `11.0.100` (`NOT VERIFIED`).<br>2. Implement & pass `ARCH-TEST-01..05`. | M1 exit |
| **G2** | **Numeric Model** | `READY` | **`READY WITH CONDITIONS`** | `10,000` scales, checked `decimal`, `SUM()` vs `TOTAL()`, 8 rounding contexts, and Net AR/AP settlement basis documented. | Implement & pass xUnit numeric tests (`Money`/`Quantity`/`PercentageRate` + Net AR/AP under TDS/RCM). | M2 exit |
| **G3** | **SQLite Database** | `READY` | **`READY WITH CONDITIONS`** | Transient SQLite `3.45.3` `:memory:` validation **PASSED `9/9` suites** on `registry-schema.sql` (`3` tables, `6` triggers, `2` indexes) & `company-schema.sql` (`30` tables, `54` triggers, `23` indexes) covering `DB-01`, `DB-02`, `DB-03`, `TAX-01/02` SQL guards, and `date(col) IS col`! | 1. File-backed `Microsoft.Data.Sqlite` (`e_sqlite3`) execution + `PRAGMA` & migration runner tests in M3.<br>2. OS `WorkspacePathGuard` NTFS reparse-point test (`TST-DB01-04`).<br>3. Full filesystem fault-injection suite `BKP-FI-01..12`. | M3 exit *(does NOT block M1/M2)* |
| **G4** | **Accounting & GL** | `READY` | **`READY WITH CONDITIONS`** | Closed posting matrices (Payment-Out Write-Off, Sales TDS/TCS, Purchase RCM, Advance Payment/Receipt TDS/TCS, Net AR/AP); cheque legs removed (`PO-1`). | End-to-end SQLite + xUnit posting & reversal tests (`JRN-001..004`, `TST-PAYOUT-WO-01`, `TST-RCM-*`, `TST-TDS-*`). | M4 exit |
| **G5** | **Inventory & FIFO** | `READY` | **`READY WITH CONDITIONS`** | `DB-02` `stock_lots` immutability, algebraic reconciliation, partial/repeated/reversed returns, purchase-return cap, and cross-FY carryover **verified in SQLite `:memory:`**. | C# `IStockValuationStrategy` FIFO ordering, backdating rejection (`STK-004`), and GL COGS integration tests in M2/M4. | M4 exit |
| **G6** | **Tax & Statutory** | `READY WITH CONDITIONS` | **`NOT READY`** *(for client release; `READY WITH CONDITIONS` for M1–M4 dev)* | `TAX-01` event-date resolution (`withholding_events`) & `TAX-02` structured `withholding_tax_rules` grounded in official `incometax.gov.in`, `indiacode.nic.in`, `cbic.gov.in`, `gst.gov.in` sources (`2026-12-12`) and verified in SQLite `:memory:`. | **Mandatory before production seeding / client release:** Resolve `UQ-TAX-01..06` with a qualified CA / GST Practitioner; validate GSTR-1 JSON against current official GSTN Offline Tool; never ship unapproved production tax rates. | M6b / Client Release *(does NOT block M1)* |
| **G7** | **Testing** | `READY` | **`READY WITH CONDITIONS`** | Traceable fixtures covering core accounting, `DB-01..03`, `TAX-01..02`, and `BKP-FI-01..12`; `PAY-004` deferred (`PO-1`); strict `Designed` vs. `Passed (SQLite :memory:)` separation. | Implement & pass all xUnit calculation, integration, and ViewModel tests across M1–M6. | M1–M6 exits |
| **G8** | **v1 Scope** | `READY` | **`READY`** | All 4 Product Owner decisions (`PO-1`–`PO-4`) formally encoded across every spec, DDL, and fixture with zero contradictions. | None (v1.0 scope frozen). | None |
| **G9** | **Delivery** | `READY` | **`READY WITH CONDITIONS`** | Clean-room repo isolated; M6 split into M6a/M6b; all 10 client delivery safeguards documented; `BKP-FI-01..12` specified. | Execute M3 restore crash drills, obtain CA/GSTN sign-off, and obtain written client sign-off on the 10 safeguards prior to production delivery. | M6b / Client Release |
