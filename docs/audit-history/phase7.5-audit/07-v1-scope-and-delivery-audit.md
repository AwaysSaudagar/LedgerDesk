> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstreams H & I — v1 Scope & Delivery Readiness Audit (Gates `G8`, `G9`)

**Gate `G8` Verdict:** **`NOT READY`** *(1 HIGH scope ambiguity finding `AUD-SCOPE-01` requiring explicit Product Owner freeze before M1)*  
**Gate `G9` Verdict:** **`READY WITH CONDITIONS`** *(Strong 6-milestone vertical-slice ordering; 1 LOW doc count mismatch + restore crash-recovery drill + migration ownership clarification required)*  
**Audited Sources:** `v1-scope-and-readiness-gates.md`, `revised-sqlite-schema.sql`, `phase7.5-master-specification.md`.

---

## 1. Workstream H — Cross-Document Scope Consistency Audit (`G8`)

### 1.1 Scope Discrepancies Identified (`AUD-SCOPE-01`, HIGH)

| Area | What Phase 7.5 Docs Say | Detected Conflict / Ambiguity | Resolution Required from Product Owner |
|---|---|---|---|
| **1. Cheque Workflow (`payment_events`)** | `v1-scope-and-readiness-gates.md` §1.1 says *"subject to agreed client scope"*, yet `revised-sqlite-schema.sql` unconditionally creates `payment_events` (`Table #30`) and M6 lists *"Cheque workflow"* unconditionally | Violates Phase 7.5 §4.3 rule: *"Do not create unused tables simply to make the schema appear complete"* | **Decision PO-1:** Include Cheque Status & Bounce (`payment_events`) in v1? *(Proposed fix already moved `payment_events` into `optional-cheque-events-schema.sql`!)* |
| **2. Cash Flow vs. Basic Cash/Bank Reporting** | §1.1 lists *"Basic cash/bank reporting"* / *"Cash/Bank Book"*, whereas §3 Milestone 6 lists *"Cash Flow"* | "Cash Flow" implies a full AS-3/Ind AS 7 Operating/Investing/Financing statement (non-trivial classification), whereas "Cash/Bank Book" is a simple direct cash movement ledger | **Decision PO-2:** Confirm v1 delivers **Cash & Bank Book (Direct Cash Summary)** and explicitly defer formal Indirect-Method Cash Flow Statement to v2. |
| **3. TDS/TCS in v1** | §1.1 says *"effective-dated TDS/TCS rules (subject to approved v1 scope)"*, yet `vouchers` & `withholding_tax_rates` include full TDS/TCS columns and Milestone 2 builds it unconditionally | Unclear whether v1 UI exposes TDS/TCS entry or only backend schema/engine | **Decision PO-3:** Confirm TDS/TCS is **IN v1** (with effective-dated IT Act 2025 + 1961 catalog and CA review gate) OR **DEFERRED** to v1.1/v2. |
| **4. Client Data Migration / CSV Import** | §4 #6 mentions *"external data migration"* responsibility, yet Milestones M1–M6 include zero migration/CSV import deliverable | Risk of late-stage scope creep if client expects Vyapar/Excel import on go-live | **Decision PO-4:** Confirm client data import is **Out of v1 core app** (fresh opening balances only), OR scope a separate Milestone 6b CSV master importer. |
| **5. Manual Depreciation** | §1.1 & §1.2 agree: automated depreciation schedules are deferred; manual Journal Entries handle depreciation in v1 | **Consistent** — verify client agrees manual JE suffices for v1 | Confirmed consistent. |
| **6. Backup & Restore** | Included in v1 & M3; needs two-database WAL crash-recovery drill | **Consistent** (hardened in Patch 3B) | Confirmed consistent. |
| **7. GST Statutory Exports** | GSTR-1 JSON + Purchase Register/ITC Reconciliation + GSTR-3B working summary in v1 with CA/GSTN validation gate | **Consistent** (ensure UI labels GSTR-3B as *"Working Report"*) | Confirmed consistent. |

---

## 2. Workstream I — Delivery Readiness & Milestone Audit (`G9`)

### 2.1 Milestone Dependency & Realism Check (`M1–M6`)
- **M1 (Solution Foundation) -> M2 (Domain & Calculations) -> M3 (SQLite Persistence) -> M4 (Accounting Engine) -> M5 (First Vertical Slice) -> M6 (Remaining v1 Features):**
  - **Strength:** Putting M1–M4 (pure math + SQLite + atomic double-entry GL) BEFORE M5 (WPF vertical slice) is the right risk-minimizing engineering order.
  - **Gap 1 — M3 Missing Crash-Recovery Restore Drill:** M3 tests `BKP-001` / `BKP-002`, but should explicitly add a simulated mid-restore interruption test verifying `workspace_operations_log` automatic startup rollback.
  - **Gap 2 — M5/M6 Effort Compression Risk:** M6 bundles 11 distinct features (Returns, Expenses, Contra Transfers, Stock Adjustments, Cheques, P&L, Balance Sheet, Cash/Bank Book, GST exports, GSTN validation, Thermal ESC/POS printing) into a single milestone! Recommend splitting M6 into **M6a (Operational Vouchers: Returns, Expenses, Contra, Stock Adj, Cheques)** and **M6b (Financial Statements, Validated GST Exports & Printing)** for realistic incremental acceptance.
  - **Gap 3 (`AUD-DOC-01`, LOW):** `v1-scope-and-readiness-gates.md` Line 99 claims *"10 client delivery safeguards"*, whereas Section 4 only enumerates **7 items** (compressing Phase 7.5 §14's 10 safeguards). Patch 3A restores all 10 explicit sign-off items.

### 2.2 Findings Summary (`G8`, `G9`)

| Finding ID | Severity | Gate | Artifact | Summary |
|---|---|---|---|---|
| `AUD-SCOPE-01` | **HIGH** | `G8` | `v1-scope-and-readiness-gates.md`, `revised-sqlite-schema.sql` | 4 conditional v1 items (Cheques/`payment_events`, Cash Flow wording, TDS/TCS inclusion, Client data migration) not yet frozen with explicit Yes/No decisions |
| `AUD-DEL-01` | **MEDIUM** | `G9` | `v1-scope-and-readiness-gates.md` §3 | Milestone 6 overloads 11 features into one increment and M3 omits mid-restore crash recovery test; split M6 into M6a/M6b |
| `AUD-DOC-01` | **LOW** | `G9` | `v1-scope-and-readiness-gates.md` §4 vs §5 | Table cites "10 client delivery safeguards" while §4 lists 7 merged items |

