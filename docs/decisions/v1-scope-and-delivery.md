# LedgerDesk — v1.0 Scope, Milestones, Delivery Safeguards & Readiness Gates (Phase 7.5.3 Baseline)

**Document ID:** `SCOPE-DEL-7.5.3`  
**Gate Coverage:** `G8` (v1 Scope), `G9` (Delivery Readiness), and Final Reassessed `G1`–`G9` Register  
**Status:** Authoritative Phase 7.5.3 Baseline — Reconciled with [ADR-001 (`PO-1`–`PO-4`)](./ADR-001-v1-scope-and-po-decisions.md), [ADR-002](./ADR-002-architecture-and-toolchain.md), and [Phase 7.5.3 Final Correction & Readiness Report](../audit-history/phase7.5.3-final-correction-and-readiness-report.md)

---

## 1. Authoritative v1.0 Scope Boundary (`G8`)

### 1.1 Approved v1.0 Capabilities
| Functional Area | Included v1.0 Scope |
|---|---|
| **Company Management** | Multiple local offline companies (`registry.db` + isolated `Companies/<uuid>/company.db` derived strictly from canonical 36-char UUID v4), company profile (incl. `entity_type`, `prior_fy_turnover_band`, `aato_tier`), financial-year setup, FY soft-lock & audited privileged reopen, crash-recoverable `.abak` backup & restore (`BKP-SPEC-7.5.3`, incl. `BKP-13` `ArchiveStaged` startup recovery) |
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
| **M1 — Solution Foundation** | Create `LedgerDesk.sln`, 7 `src/` projects (`Application` owns `IUnitOfWork`, repository interfaces, and report query contracts per `ADR-002` & `ARCH-01`; `Reporting` has zero `DataAccess` reference), 3 `tests/` projects, `Directory.Build.props`, `global.json`, Composition Root DI wiring (`Desktop/Composition/`), Serilog | Clean `dotnet build` & `dotnet test` targeting `net10.0-windows` under host SDK `11.0.100`; **`ARCH-TEST-01..06` 100% PASS** |
| **M2 — Domain & Calculations** | `Money`, `Quantity`, `PercentageRate`, `TaxAmount`, 8-context rounding, GST, MRP deemed tax, FIFO calculator, Net AR/AP calculator, structured event-date TDS/TCS engine | 100% PASS on `LedgerDesk.Calculations.Tests` covering all `TST-PUR/SAL/RET/STK/TDS/TCS/RCM/PAYOUT` calculation fixtures |
| **M3 — SQLite Persistence** | `registry.db` (`3` tables) & `company.db` (`30` tables) migration `0001`, SHA-256 migration runner, WAL/FK/FULL connection factory, `WorkspacePathGuard`, `SqliteUnitOfWork`, Dapper repositories & report query implementations, crash-recoverable `.abak` backup/restore (`BKP-13`) | 100% PASS on file-backed SQLite `Integration.Tests`: `DB-001..003`, `TST-DB01-01..04`, `TST-DB02-01..09`, `TST-WHT-EVT-IMM`, `TST-WHT-MULTI-ALLOC`, `TST-WHT-HIST-IMM`, **`BKP-FI-01..15`**, `FY-001..002`, `CMP-001`, `PRAGMA integrity_check = ok`, `PRAGMA foreign_key_check = 0` |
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
6. **Backup & Restore Responsibility:** Define written client vs. vendor responsibilities for backup schedules, offsite storage, and verified restore drills (`BKP-FI-01`–`15`).
7. **Data Migration Responsibility:** Confirm in writing that legacy CSV/third-party data migration is excluded from v1.0 (`PO-4`) and onboarding uses clean Opening Balances and Opening Stock.
8. **Support Period & Defect Handling:** Agree in writing on post-delivery support duration, defect triage SLAs, and escalation paths.
9. **Post-Delivery Statutory Change Policy:** Define how post-delivery GST/CBIC/Income-tax law and GSTN schema changes are scoped, validated, and delivered.
10. **Non-Parity Disclaimer:** Explicitly state that LedgerDesk is an independent accounting application and does not guarantee feature parity with any existing third-party software.

---

## 4. Phase 7.5.3 Final Reassessed Readiness Gate Register (`G1`–`G9`)

> **Distinction Enforced:** Every gate uses the authoritative status scale **`PASS` / `CONDITIONAL` / `FAIL`** and strictly separates pre-Phase 8 specification/SQL/environment readiness from M1–M6 implementation execution and external CA/GSTN sign-off. No C#/.NET application or xUnit test is claimed as passed.

| Gate | Domain | Status | Observed Evidence (Phase 7.5.3) | Remaining Condition / Blocker | Blocks Phase 8 Start? |
|---|---|---|---|---|---|
| **G1** | **Architecture** | **`PASS`** | `ARCH-01` closed (`Reporting` consumes `Application` report query contracts; zero `DataAccess` ref; `ARCH-TEST-06` defined). Acyclic DAG verified (`Domain` independent). Isolated `%TEMP%` minimal `net10.0-windows` WPF build under SDK `11.0.100` **PASSED (`0` warnings, `0` errors)**. | Implement & pass `ARCH-TEST-01..06` and commit `global.json` at M1 exit. | **No** |
| **G2** | **Numeric Model** | **`PASS`** | `10,000` scales, signed 64-bit integers, checked `decimal`, `SUM()` vs `TOTAL()`, 8 rounding contexts, tick settlement tolerance, and Net AR/AP basis fully reconciled with zero contradictions. | Implement & pass `LedgerDesk.Calculations.Tests` at M2 exit. | **No** |
| **G3** | **SQLite Database** | **`PASS`** | **File-backed WAL SQLite `3.45.3`** live verification **PASSED `5/5` suites** (`registry-schema.sql`: `3` tables, `6` triggers, `2` indexes; `company-schema.sql`: `30` tables, `54` triggers, `25` indexes): `BKP-13` `ArchiveStaged` recovery & quarantine, `TAX-03` (`36/36` columns frozen), `TAX-04` (1-payment multi-invoice dual-rule recognition + idempotency), `TAX-05` (`29/29` rule columns frozen), `PRAGMA integrity_check = ok`, `foreign_key_check = 0` — plus prior `:memory:` `9/9` suites (`DB-01..03`). | Execute full `Microsoft.Data.Sqlite` (`e_sqlite3`) migration runner, `WorkspacePathGuard` NTFS reparse test, and `BKP-FI-01..15` C# crash drills at M3 exit. | **No** |
| **G4** | **Accounting & GL** | **`PASS`** | Complete balanced double-entry posting matrices (Sales/Purchase/Returns/Payments/Write-Off/RCM/TDS/TCS/Advances/Reversals), `BEGIN IMMEDIATE` 11-step posting, zero cheque legs (`PO-1`), exact Net AR/AP settlement consistency. | Implement & pass C# GL posting & reversal integration tests (`JRN-001..004`, `TST-*`) at M4 exit. | **No** |
| **G5** | **Inventory & FIFO** | **`PASS`** | `DB-02` `stock_lots` immutability, algebraic reconciliation with `stock_lot_allocations`, partial/repeated/reversed sales returns (`lot_allocation_id DESC`), purchase-return cap, and cross-FY carryover verified in SQLite. | Implement & pass C# `IStockValuationStrategy` FIFO & backdating rejection (`STK-004`) tests in M2/M4. | **No** |
| **G6** | **Tax & Statutory** | **`CONDITIONAL`** | `TAX-03`, `TAX-04`, `TAX-05` verified on file-backed WAL SQLite. `TAX-06` updated to verified **Income-tax Act, 2025** & **Income-tax Rules, 2026** (`G.S.R. 198(E)` dated `20 March 2026`, `Rule 218` & `Rule 219`, accessed `2026-12-12`) with conservative March TCS CA verification caveat (`UQ-TAX-05`). | **Mandatory before production statutory rate seeding / M6b client release:** Qualified CA / GST practitioner sign-off on `UQ-TAX-01..06` (incl. `Rule 218(2)` March TCS date) and official GSTN Offline Tool validation of GSTR-1 JSON. | **No** for M1–M5 & M6a engine dev; **YES** for M6b release / production tax-rate shipping |
| **G7** | **Testing** | **`CONDITIONAL`** | Complete deterministic fixture catalog (`TEST-SPEC-7.5.3`) with `TST-WHT-EVT-IMM`, `TST-WHT-MULTI-ALLOC`, `TST-WHT-HIST-IMM`, `BKP-FI-01..15`, `ARCH-TEST-01..06`, and strict execution-state tracking (`Passed (File-Backed WAL SQLite)` vs `Designed / Not executed`). | Implement and execute C# xUnit test suites across M1–M6 (`LedgerDesk.Calculations.Tests`, `Integration.Tests`, `Desktop.Tests`). | **No** (implementation deliverable) |
| **G8** | **v1 Scope** | **`PASS`** | All four Product Owner decisions (`PO-1`–`PO-4`) enforced consistently across every specification, DDL, ADR, and test fixture; zero cheque leakage; zero legacy migration leakage. | None (v1.0 scope frozen). | **No** |
| **G9** | **Delivery** | **`CONDITIONAL`** | Clean-room policy verified; M6 split into M6a/M6b; 10 client delivery safeguards documented; `BKP-13` startup crash-recovery state machine closed. | Complete M3 `BKP-FI-01..15` OS drills, external CA/GSTN sign-off, and written client sign-off on the 10 safeguards prior to production release. | **No** for M1–M6a engineering; **YES** for production delivery |
