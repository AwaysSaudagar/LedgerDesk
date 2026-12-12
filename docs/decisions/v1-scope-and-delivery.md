# LedgerDesk — v1.0 Scope, Milestones, Delivery Safeguards & Readiness Gates (Phase 7.5.1 Baseline)

**Document ID:** `SCOPE-DEL-7.5.1`  
**Gate Coverage:** `G8` (v1 Scope), `G9` (Delivery Readiness), plus Master `G1`–`G9` Reassessment  
**Status:** Authoritative Phase 7.5.1 Baseline — Reconciled with [ADR-001 (`PO-1`–`PO-4`)](./ADR-001-v1-scope-and-po-decisions.md) and [ADR-002](./ADR-002-architecture-and-toolchain.md)

---

## 1. Authoritative v1.0 Scope Boundary (`G8`)

### 1.1 Approved v1.0 Capabilities
| Functional Area | Included v1.0 Scope |
|---|---|
| **Company Management** | Multiple local offline companies (`registry.db` + isolated `Companies/<id>/company.db`), company profile (incl. AATO tier), financial-year setup, FY soft-lock & audited privileged reopen, crash-recoverable `.abak` backup & restore |
| **Master Data** | Customers, Suppliers, Items (Goods & Services), Units & secondary unit conversions, Item Categories, Effective-dated GST Tax Rates, Effective-dated TDS/TCS Withholding Rates (`PO-3`), Chart of Accounts, Expense Categories, Manual Opening Balances & Opening Stock (`PO-4`) |
| **Billing** | Sales invoices, Purchase invoices (Forward Charge & RCM), Sales returns (Credit Notes), Purchase returns (Debit Notes), Expense vouchers, FY-scoped document numbering (`document_series`), QuestPDF invoice PDF & thermal printing |
| **Inventory (FIFO Only)** | Opening stock, purchase receipts, sales consumption, **FIFO valuation behind `IStockValuationStrategy`** (Weighted Average deferred), deterministic partial sales returns (`lot_allocation_id DESC`), strict purchase return lot checks, stock adjustment documents (`stock_adjustments` + lines), stock valuation summary |
| **Payments & Banking** | Receipts (`Payment-In`), Payments (`Payment-Out`) via `Cash`, `BankTransfer`, `UPI`, `Card`; many-to-many invoice allocation against `net_party_amount_money_scaled`; partial settlements; settlement discounts & write-offs; party advances/overpayments; contra transfers (`bank_transfers`) |
| **Double-Entry Accounting** | 11-step `BEGIN IMMEDIATE` GL posting (`journal_entries` + `journal_lines`), automatic voucher/payment/transfer/stock posting, manual journal entries (usable for manual depreciation in v1), controlled reversals, Day Book, General Ledger, Trial Balance, Profit & Loss, Balance Sheet, **Cash & Bank Book** (`PO-2`) |
| **Tax & Statutory Reports** | CGST/SGST/IGST/Cess, inclusive/exclusive pricing, freight capitalization/expensing, item-level opt-in MRP deemed tax, Purchase RCM & Sec 17(5) ITC classification, **effective-dated TDS/TCS (`PO-3`, subject to CA sign-off)**, GSTR-1 export (after official GSTN schema/validator check), Purchase Register & ITC Reconciliation export, GSTR-3B working summary (explicitly labeled non-filing working report) |

### 1.2 Explicitly Excluded / Deferred (Out of v1.0 Scope)
- **Cheque lifecycle workflow** (`payment_events`, `cheque_status`, Undeposited Cheques, Issued/Cleared/Bounced states, `PAY-004`) — **deferred to v2 (`PO-1`)**
- **Formal Cash Flow Statement** (AS-3 / Ind AS 7 Operating/Investing/Financing indirect method) — **deferred to v2 (`PO-2`)**
- **Client CSV / third-party data migration tools** — **excluded from v1 (`PO-4`)**
- Weighted Average stock valuation (interface ready, implementation deferred)
- Automated fixed-asset depreciation schedules & fixed-asset lifecycle
- Manufacturing / Bill of Materials (BOM), batch & serial number tracking
- Sales orders, Purchase orders, Estimates/Quotations, Delivery challans
- Multi-currency accounting & FX revaluation
- Destructive FY archive condensation / database splitting
- Voucher binary attachments (`voucher_attachments`)
- Cloud sync, web portal, multi-user concurrent access, bank feed reconciliation, automatic online tax-law downloads

---

## 2. Phase 8 Implementation Milestones (Do NOT Start Until Authorized)

Milestone 6 is split into **M6a** and **M6b** to avoid overloading 11 features into one release increment (`AUD-DEL-01`).

| Milestone | Scope | Mandatory Exit Acceptance Criteria |
|---|---|---|
| **M1 — Solution Foundation** | Create `LedgerDesk.sln`, 7 `src/` projects, 3 `tests/` projects, `Directory.Build.props`, `global.json`, Composition Root DI wiring (`Desktop/Composition/`), Serilog, CI/build script | Clean `dotnet build` & `dotnet test` targeting `net10.0-windows` under host SDK `11.0.100` (closing `ARCH-ENV-01`); **`ARCH-TEST-01..05` 100% PASS** |
| **M2 — Domain & Calculations** | `Money`, `Quantity`, `PercentageRate`, `TaxAmount`, 8-context rounding, GST, MRP deemed tax, FIFO calculator, Net AR/AP calculator, effective-dated TDS/TCS rules | 100% PASS on `LedgerDesk.Calculations.Tests`: `TST-PUR-01`, `01B`, `SAL-01/02`, `RET-01/02`, `STK-01`, `TST-TDS-SAL-01`, `TST-TCS-SAL-01`, `TST-RCM-PUR-01/02`, `TST-PAYOUT-WO-01`, `TST-STK-RET-02` |
| **M3 — SQLite Persistence** | `registry.db` & `company.db` migration `0001` from Phase 7.5.1 DDL, SHA-256 checksum-verified migration runner, WAL/FK/FULL connection factory, `SqliteUnitOfWork`, Dapper repositories, crash-recoverable `.abak` backup/restore | 100% PASS on file-backed SQLite `Integration.Tests`: `DB-001..003`, `DB-IMM-01..06`, `FY-001..002`, `BKP-001..002`, **`BKP-FI-01..07`**, `CMP-001`, `PRAGMA integrity_check = ok`, `PRAGMA foreign_key_check = 0` |
| **M4 — Accounting Engine** | COA seeder, 11-step `BEGIN IMMEDIATE` journal poster, voucher/payment/transfer/stock posting, controlled reversal, FY lock/reopen, idempotency | 100% PASS on `JRN-001..004`, `PAY-001..003`, `STK-001..004`, `TAX-001..002`, `TST-BAL-01/01B`, `RPT-001..002`, plus SQLite-persisted execution of all M2 fixtures |
| **M5 — First Vertical Slice** | End-to-end WPF + SQLite flow: Company Setup → Party → Item → Purchase → Sale → Receipt → Stock → Journals → Invoice PDF → Ledger Reports | End-to-end flow reconciles to exact `0` ticks across invoices, payments, stock lots, journals, Trial Balance, and Balance Sheet (including rollback & reversal) |
| **M6a — Operational v1 Completion** | Sales/Purchase Returns, Expenses, Contra Transfers, Stock Adjustments, Opening Balances/Opening Stock UI, TDS/TCS voucher UI, Party Statements | Deterministic fixtures & ViewModel tests pass; zero cheque or CSV migration code |
| **M6b — Statutory Reports, Financial Statements & Printing** | P&L, Balance Sheet, Cash & Bank Book (`PO-2`), GSTR-1 JSON export, Purchase Register/ITC Reconciliation Excel, GSTR-3B working summary, Thermal printing | Official GSTN Offline Tool validation passes; CA/GST practitioner sign-off & client acceptance completed |

---

## 3. Ten Mandatory Client Delivery Safeguards (`G9` — Restores All 10 Items, Fixes `AUD-DOC-01`)

Before committing to a production client release:

1. **Written Scope Freeze:** Freeze v1.0 scope (`PO-1`–`PO-4`) in writing with the client.
2. **Written Explicit Exclusions:** Document all excluded/deferred items (cheques, formal Cash Flow, CSV/legacy migration, multi-user, cloud sync, BOM, batch/serial) explicitly in the agreement.
3. **Workflow Sign-Off:** Obtain client approval on invoice, return, payment, Net AR/AP settlement, and reversal workflows.
4. **Independent Tax & Accounting Review:** Obtain review and sign-off on GST calculations, GSTR-1/3B outputs, and effective-dated TDS/TCS rules from a qualified Chartered Accountant / GST practitioner, plus official GSTN Offline Tool validation.
5. **Acceptance Datasets:** Agree on deterministic acceptance tests (`TST-PUR-01`–`TST-STK-RET-02`) and anonymized client sample invoices.
6. **Backup & Restore Responsibility:** Define written client vs. vendor responsibilities for backup frequency, offsite retention, and verified restore drills (`BKP-FI-01`–`07`).
7. **Data Migration Responsibility:** Confirm in writing that legacy CSV/third-party data migration is excluded from v1.0 (`PO-4`) and onboarding uses clean Opening Balances and Opening Stock.
8. **Support Period & Defect Handling:** Agree in writing on post-delivery support duration, severity SLAs, and defect-handling procedures.
9. **Post-Delivery Statutory Change Policy:** Define how future GST/CBIC/Income-tax law and GSTN schema changes after delivery are scoped, tested, and billed.
10. **Non-Parity Disclaimer:** Explicitly state that LedgerDesk is an independent accounting application and does **not** guarantee full feature parity with any existing third-party software.

---

## 4. Honest Phase 7.5.1 Implementation Readiness Gate Register (`G1`–`G9`)

> **Rule:** No gate is marked `READY` without objective verification evidence. Documentation updates close *design* gaps, while *execution* gaps (SQLite DDL run, `.NET 10` build under SDK `11.0.100`, xUnit fixtures, CA/GSTN review) remain explicitly tracked as conditions or blockers.

| Gate | Domain | Current Status | Objective Evidence | Remaining Conditions / Blockers | Blocks |
|---|---|---|---|---|---|
| **G1** | **Architecture** | **`READY WITH CONDITIONS`** | `ADR-002` locks `IUnitOfWork`/repo interfaces in `Application`; DAG verified acyclic; `10.0.15` WindowsDesktop Ref/Runtime packs present. | 1. Empirical `net10.0-windows` WPF + xUnit build verification under SDK `11.0.100` (`ARCH-ENV-01`).<br>2. Implement & pass `ARCH-TEST-01..05`. | M1 exit |
| **G2** | **Numeric Model** | **`READY WITH CONDITIONS`** | Scales (`10,000`), checked `decimal` math, `SUM()` vs `TOTAL()` rule, 8 rounding contexts, and Net AR/AP settlement rule documented cleanly. | Implement & pass xUnit tests for `Money`/`Quantity`/`PercentageRate` and Net AR/AP settlement under TDS/RCM. | M2 exit |
| **G3** | **SQLite Database** | **`NOT READY`** | Hardened Phase 7.5.1 `registry-schema.sql` (`3` tables) & `company-schema.sql` (`29` tables, `PO-1` clean, full immutability triggers, Net AR/AP, calendar-date checks) and 8-state `backup-and-restore-spec.md` authored. | **Not yet executed against SQLite** (prohibited during docs-only pass): MUST verify DDL execution, `date(col) = col` under `Microsoft.Data.Sqlite`, `DB-IMM-01..06`, and fault-injection `BKP-FI-01..07` in isolated SQLite tests. | **M3** *(does NOT block M1/M2)* |
| **G4** | **Accounting & GL** | **`READY WITH CONDITIONS`** | Patches `1A`/`1B`/`1C` merged; Payment-Out Write-Off, Sales TDS/TCS, Purchase RCM, and Net AR/AP equations algebraically closed; cheque legs removed (`PO-1`). | Must be verified end-to-end against SQLite in M4 (`JRN-001..004`, `TST-TDS-SAL-01`, `TST-RCM-PUR-01/02`, `TST-PAYOUT-WO-01`) once `G3` passes. | M4 exit |
| **G5** | **Inventory & FIFO** | **`READY WITH CONDITIONS`** | Patches `2A`/`2B` merged (deterministic `lot_allocation_id DESC` partial Sales Returns; strict Purchase Return rejection); `stock_lot_allocations` immutability trigger added in DDL. | Must be verified against SQLite in M4 (`STK-001..004`, `TST-STK-01`, `TST-STK-RET-02`) once `G3` passes. | M4 exit |
| **G6** | **Tax & Statutory** | **`READY WITH CONDITIONS`** | Clean-room `tax-and-statutory-spec.md` authored; CBIC Notif. 12/2024, GSTN May 2025 Table 12, and IT Act 2025 Sec 392–394 documented with source & date. | **Mandatory before client release:** Verify current official GSTN GSTR-1 JSON schema & pass GSTN Offline Tool; obtain CA/GST practitioner sign-off on `tax_rates` & `withholding_tax_rates` seeds. | M6b / Client Release |
| **G7** | **Test Fixtures** | **`READY WITH CONDITIONS`** | 9 core fixtures mathematically verified (`0` ticks diff); `PAY-004` deferred (`PO-1`); TDS/TCS/RCM/Write-Off/FIFO-partial/BKP-FI fixtures authored. | Core + new fixtures not yet executed in xUnit or against SQLite. | M2/M4 exit |
| **G8** | **v1 Scope** | **`READY`** | All 4 Product Owner decisions (`PO-1`–`PO-4`) formally codified in `ADR-001` and reconciled consistently across every Phase 7.5.1 spec, DDL, and test catalog (zero stale cheque/Cash-Flow/migration references). | None (scope frozen for v1.0). | None |
| **G9** | **Delivery Readiness** | **`READY WITH CONDITIONS`** | Clean-room repo `LedgerDesk` isolated; M6 split into M6a/M6b; all 10 delivery safeguards restored; crash-recoverable restore drill specified for M3. | Complete M3 restore fault-injection drill, CA/GSTN sign-off, and client written sign-off on the 10 safeguards prior to production release. | M6b / Client Release |

