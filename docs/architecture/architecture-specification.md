# LedgerDesk — Architecture Specification (Phase 7.5.2 Baseline)

**Document ID:** `ARCH-SPEC-7.5.2`  
**Status:** Authoritative Phase 7.5.2 Specification Baseline (Pending Final Documentation Review before M1)  
**Target Platform:** Windows Desktop — `.NET 10` (`net10.0-windows`), `WPF + MVVM`, `SQLite`  
**Related Documents:** [ADR-001-v1-scope-and-po-decisions.md](../decisions/ADR-001-v1-scope-and-po-decisions.md), [ADR-002-architecture-and-toolchain.md](../decisions/ADR-002-architecture-and-toolchain.md), [clean-room-policy.md](../decisions/clean-room-policy.md), [backup-and-restore-spec.md](../database/backup-and-restore-spec.md), [v1-scope-and-delivery.md](../decisions/v1-scope-and-delivery.md)

---

## 1. Architectural Principles

1. **Independent Clean-Room Implementation:** Every project, entity, formula, SQL migration, and UI workflow is independently authored for LedgerDesk ([clean-room-policy.md](../decisions/clean-room-policy.md)).
2. **Offline-First Multi-Company Desktop Architecture:** All billing, inventory, accounting, and reporting execute locally against per-company SQLite databases managed via a local registry database (`registry.db`).
3. **Strict Layer Isolation & Dependency Inversion:** Domain entities and pure calculation logic have zero dependency on WPF, SQLite, Dapper, QuestPDF, ClosedXML, or Serilog.
4. **Application-Owned Persistence Contracts:** Per [ADR-002](../decisions/ADR-002-architecture-and-toolchain.md), `IUnitOfWork` and core repository interfaces are owned by `LedgerDesk.Application` and implemented inward by `LedgerDesk.Persistence` and `LedgerDesk.DataAccess`.
5. **Double-Entry Financial Integrity:** Double-entry journals (`journal_entries`, `journal_lines`) are the financial source of truth; FIFO lots and allocations (`stock_movements`, `stock_lots`, `stock_lot_allocations`) are the inventory source of truth.
6. **Separation of Calculation and Presentation:** Formatting a PDF, Excel workbook, or JSON export must never alter accounting balances or re-implement tax/FIFO logic.

---

## 2. Approved Technology Stack (`ADR-002`)

| Component | Approved Choice | Notes |
|---|---|---|
| Runtime / Target Framework | `.NET 10` (`net10.0-windows` for desktop/UI; `net10.0` for pure class libraries) | Verify compilation under host SDK `11.0.100` in Milestone 1 (`ARCH-ENV-01`) |
| Desktop UI Framework | `WPF` | Final decision; experimental `WinFormsApp1` is permanently excluded |
| UI Pattern & Toolkit | `MVVM` via `CommunityToolkit.Mvvm` | Views bind strictly to ViewModels; ViewModels call Application/Reporting abstractions |
| Local Database Engine | `SQLite 3` (WAL + `PRAGMA foreign_keys = ON` + `PRAGMA synchronous = FULL`) | One `registry.db` + isolated `Companies/<id>/company.db` per company |
| Data Access | `Microsoft.Data.Sqlite` + `Dapper` | Centralized Dapper type handlers for `Money`, `Quantity`, `PercentageRate` |
| PDF & Excel Reporting | `QuestPDF` (PDF/print) + `ClosedXML` (Excel) + `System.Text.Json` (GST JSON) | Presentation & serialization only |
| Structured Logging | `Serilog` (rolling local files) | Zero credentials, secrets, or sensitive PII in logs |
| Automated Testing | `xUnit` + `NSubstitute` (or `Moq`) + Architecture Guard Tests | File-backed temp SQLite DBs for integration tests |

---

## 3. Solution Layout (`LedgerDesk.sln`)

```text
LedgerDesk/
├── src/
│   ├── LedgerDesk.Domain/          # Entities, Value Objects, Enums, Domain Invariants (0 project refs)
│   ├── LedgerDesk.Calculations/    # Pure stateless decimal tax, rounding, and FIFO math
│   ├── LedgerDesk.Application/     # Use-case services, Posting orchestrators, IUnitOfWork & Repository interfaces
│   ├── LedgerDesk.Persistence/     # SQLite connection factory, WAL/PRAGMAs, Migrations, IUnitOfWork impl, Backup/Restore
│   ├── LedgerDesk.DataAccess/      # Dapper repository implementations & read-model query objects
│   ├── LedgerDesk.Reporting/       # Report builders, QuestPDF, ClosedXML, GST JSON serializers
│   └── LedgerDesk.Desktop/         # WPF Views, ViewModels, and Composition Root (DI startup wiring)
├── tests/
│   ├── LedgerDesk.Calculations.Tests/
│   ├── LedgerDesk.Integration.Tests/
│   └── LedgerDesk.Desktop.Tests/
├── docs/
├── scripts/
└── README.md
```

---

## 4. Authoritative Project Dependency Graph (Verified Acyclic DAG)

This matrix supersedes earlier conflicting statements between Phase 7c and Phase 7.5 drafts regarding interface ownership.

| Project | `Domain` | `Calculations` | `Application` | `Persistence` | `DataAccess` | `Reporting` | Permitted External Packages |
|---|:---:|:---:|:---:|:---:|:---:|:---:|---|
| **`LedgerDesk.Domain`** | — | | | | | | *None* (zero infrastructure dependencies) |
| **`LedgerDesk.Calculations`** | X | — | | | | | *None* (pure BCL `decimal` math only) |
| **`LedgerDesk.Application`** | X | X | — | | | | `Microsoft.Extensions.Logging.Abstractions`, validation abstractions |
| **`LedgerDesk.Persistence`** | X | | X *(implements `IUnitOfWork` & persistence contracts)* | — | | | `Microsoft.Data.Sqlite` |
| **`LedgerDesk.DataAccess`** | X | | X *(implements repository & query contracts)* | X *(connection/UoW infra)* | — | | `Dapper` |
| **`LedgerDesk.Reporting`** | X | X | X *(report DTOs & read contracts)* | | X *(read-only query access or via Application interfaces)* | — | `QuestPDF`, `ClosedXML` |
| **`LedgerDesk.Desktop`** *(Composition Root)* | X | | X | X *(Composition Root DI ONLY)* | X *(Composition Root DI ONLY)* | X | `WPF`, `CommunityToolkit.Mvvm`, `Microsoft.Extensions.DependencyInjection`, `Serilog` |

### Acyclicity Proof
Topological layer order (strictly inward → outward):
1. `LedgerDesk.Domain`
2. `LedgerDesk.Calculations`
3. `LedgerDesk.Application`
4. `LedgerDesk.Persistence`
5. `LedgerDesk.DataAccess`
6. `LedgerDesk.Reporting`
7. `LedgerDesk.Desktop` (Composition Root)

Zero circular references exist because `Domain`, `Calculations`, and `Application` never reference `Persistence`, `DataAccess`, `Reporting`, or `Desktop`.

---

## 5. Composition Root & Boundary Enforcement Rules

### 5.1 Composition Root Isolation (`LedgerDesk.Desktop/Composition/`)
- `LedgerDesk.Desktop` is the **sole Composition Root**.
- All concrete DI registrations binding `LedgerDesk.Persistence` (`SqliteConnectionFactory`, `SqliteUnitOfWork`, `MigrationRunner`, `WorkspaceBackupService`) and `LedgerDesk.DataAccess` (Dapper repositories) to `LedgerDesk.Application` interfaces MUST be isolated inside dedicated startup registration classes under `LedgerDesk.Desktop/Composition/` (e.g., `ServiceCollectionExtensions.cs`).
- WPF `Views` and `ViewModels` MUST depend exclusively on `LedgerDesk.Application` services/DTOs, `LedgerDesk.Reporting` export contracts, and `LedgerDesk.Domain` value types/enums. They must **never** reference `LedgerDesk.Persistence`, `LedgerDesk.DataAccess`, `Microsoft.Data.Sqlite`, or `Dapper`.

### 5.2 Layer Prohibitions
1. **`LedgerDesk.Domain`:** Must NOT reference `Application`, `Persistence`, `DataAccess`, `Reporting`, `Desktop`, `Microsoft.Data.Sqlite`, `Dapper`, `QuestPDF`, `ClosedXML`, `WPF`, or `Serilog`.
2. **`LedgerDesk.Calculations`:** Must NOT execute SQL, perform file I/O, read system clock (`DateTime.Now`/`UtcNow` — accept `DateOnly` as explicit parameters), or reference UI types.
3. **`LedgerDesk.Application`:** Owns `IUnitOfWork`, repository interfaces, and application use-case orchestrators; must NOT import `Microsoft.Data.Sqlite` or `Dapper`.
4. **`LedgerDesk.Reporting`:** Must NOT own accounting posting rules or re-implement GST/FIFO formulas; delegates calculations to `LedgerDesk.Calculations` and reads posted ledger/voucher projections.
5. **`LedgerDesk.Persistence` Path Containment (`DB-01`):** All workspace, company, staging, `.pre-restore`, backup, and temporary paths MUST be derived from canonical 36-character lowercase UUID v4 identifiers and validated by a centralized `WorkspacePathGuard` enforcing OS canonical containment (`Path.GetFullPath`), same-volume NTFS placement, UNC/device rejection, and zero `FileAttributes.ReparsePoint` junctions/symlinks (see [backup-and-restore-spec.md §2](../database/backup-and-restore-spec.md)). SQLite `CHECK` constraints are defense-in-depth only and never replace OS path containment.

---

## 6. Mandatory Automated Architecture Tests (`ARCH-TEST-01`–`05`)

Every build in `LedgerDesk.Desktop.Tests` (or a dedicated architecture test suite run by `dotnet test`) MUST enforce the following automated reflection / `NetArchTest` assertions:

| Test ID | Assertion | Enforces |
|---|---|---|
| `ARCH-TEST-01` | `LedgerDesk.Domain` assembly has **zero** references to `Application`, `Persistence`, `DataAccess`, `Reporting`, `Desktop`, `Microsoft.Data.Sqlite`, `Dapper`, `QuestPDF`, `ClosedXML`, `Serilog`, or WPF assemblies. | Clean Domain core |
| `ARCH-TEST-02` | `LedgerDesk.Calculations` references **only** `LedgerDesk.Domain` (and BCL). | Pure stateless math |
| `ARCH-TEST-03` | `LedgerDesk.Application` has **zero** references to `Persistence`, `DataAccess`, `Reporting`, `Desktop`, `Microsoft.Data.Sqlite`, or `Dapper`. | Dependency inversion |
| `ARCH-TEST-04` | No type in `LedgerDesk.Desktop.ViewModels` or `LedgerDesk.Desktop.Views` references `LedgerDesk.Persistence`, `LedgerDesk.DataAccess`, `Microsoft.Data.Sqlite`, or `Dapper` (neither via fields, constructor parameters, properties, nor method bodies). | Composition Root containment |
| `ARCH-TEST-05` | No monetary, quantity, or tax property in `LedgerDesk.Domain` or `LedgerDesk.Calculations` uses `float` or `double`. | Numeric safety (`G2`) |

---

## 7. Open Conditions Before Milestone 1 Exit

1. **`ARCH-ENV-01` (Toolchain Verification):** Host machine currently has `.NET SDK 11.0.100` alongside `Microsoft.WindowsDesktop.App 10.0.15` runtime and `10.0.15` reference packs (no `10.0.x` SDK installed). Empirical compilation and `dotnet test` execution targeting `net10.0-windows` under SDK `11.0.100` remain **NOT VERIFIED** until Milestone 1 builds and executes the empty solution scaffold.
2. **Test Enforcement:** `ARCH-TEST-01` through `ARCH-TEST-05` must be implemented and passing as a Milestone 1 exit gate.

