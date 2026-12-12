> [!NOTE]
> **Historical Audit Record (Preserved for Provenance Only):** Originally produced on 2026-12-12 during the Phase 7.5 technical audit prior to Phase 7.5.1 consolidation and Product Owner sign-off (ADR-001, ADR-002). This archived report does **NOT** constitute current Phase 8 approval and is superseded wherever it conflicts with the authoritative Phase 7.5.1 baseline in docs/.
# Workstream A — Architecture Audit (Gate `G1`)

**Gate Verdict:** **`READY WITH CONDITIONS`**  
**Audited Sources:** `phase7.5-master-specification.md` (§3), `v1-scope-and-readiness-gates.md` (§3), plus host SDK inspection (`dotnet --info`).

---

## 1. Independent Verification of Architecture Requirements

| Check | Status | Evidence |
|---|---|---|
| WPF + MVVM (`CommunityToolkit.Mvvm`) consistent across all 6 Phase 7.5 docs? | **PASS** | Zero WinForms ambiguity remains; `WinFormsApp1` explicitly separated (`phase7.5-master-specification.md` §2 #1, §3.1) |
| `LedgerDesk.Domain` has zero external/infrastructure dependencies? | **PASS** | Explicit 0-project-ref contract (`§3.2`, `§3.3 #1`) |
| `LedgerDesk.Calculations` depends ONLY on `Domain`? | **PASS** | Pure stateless `decimal` library (`§3.2`, `§3.3 #2`) |
| `LedgerDesk.Application` depends on `Domain`, `Calculations`, and inward-owned abstractions? | **PASS** | Dependency inversion corrected from Phase 7c; never imports `Microsoft.Data.Sqlite` or `Dapper` (`§2 #2`, `§3.3 #3`) |
| `Persistence` & `DataAccess` implement abstractions? | **PASS** | `Persistence` implements `IUnitOfWork`/connection/migrations/backup; `DataAccess` implements repository interfaces |
| `LedgerDesk.Desktop` acts as Composition Root? | **PASS (Condition)** | Wiring lives in `Desktop` startup; requires automated compile/test guard so ViewModels/Views cannot reference `Persistence`/`DataAccess` directly (`AUD-ARCH-01`) |
| `LedgerDesk.Reporting` does not own accounting calculations? | **PASS** | Delegates math to `Calculations`; separates retrieval, calculation, presentation, and serialization (`§3.3 #4`) |
| Acyclic dependency graph (no circular dependencies)? | **PASS** | Verified DAG below |

---

## 2. Verified Project Dependency Matrix (DAG)

| Project | Domain | Calculations | Persistence | DataAccess | Application | Reporting | External NuGet / SDK |
|---|:---:|:---:|:---:|:---:|:---:|:---:|---|
| `LedgerDesk.Domain` | — | | | | | | *None* |
| `LedgerDesk.Calculations` | X | — | | | | | *None* |
| `LedgerDesk.Application` | X | X | | | — | | `FluentValidation` (or built-in), `Microsoft.Extensions.Logging.Abstractions` |
| `LedgerDesk.Persistence` | X | | — | | X *(interfaces)* | | `Microsoft.Data.Sqlite` |
| `LedgerDesk.DataAccess` | X | | X | — | X *(interfaces)* | | `Dapper` |
| `LedgerDesk.Reporting` | X | X | | X *(read queries)* | X *(read DTOs/contracts)* | — | `QuestPDF`, `ClosedXML` |
| `LedgerDesk.Desktop` *(Composition Root)* | X | | X *(DI only)* | X *(DI only)* | X | X | `WPF (net10.0-windows)`, `CommunityToolkit.Mvvm`, `Microsoft.Extensions.DependencyInjection`, `Serilog` |

> [!NOTE]
> **Subtle Dependency Clarification Caught in Audit (`AUD-ARCH-02`):** In `phase7.5-master-specification.md §3.2`, `Persistence` and `DataAccess` list `(refs: Domain)` while `§3.3 #3` says `Application` owns repository/UoW abstractions. If repository & `IUnitOfWork` interfaces live in `Application`, then `Persistence` and `DataAccess` MUST reference `Application` (still acyclic, since `Application` does NOT reference `Persistence` or `DataAccess`). Alternatively, put `IUnitOfWork` and core repository interfaces in `LedgerDesk.Domain.Abstractions` (inside `Domain`), keeping `Persistence -> Domain` and `DataAccess -> Domain, Persistence` completely clean! **Recommended:** Place `IUnitOfWork` and repository abstractions in `LedgerDesk.Domain` (or `LedgerDesk.Application` with `Persistence/DataAccess -> Application`), choosing ONE explicitly before Milestone 1.

---

## 3. Host Environment Check (`.NET 10` Target Readiness)

Executed `dotnet --info`:
- Installed SDK: **`11.0.100`** (`MSBuild 18.12.2`)
- Installed Shared Frameworks:
  - `Microsoft.NETCore.App 10.0.15` & `11.0.0`
  - `Microsoft.WindowsDesktop.App 10.0.15` & `11.0.0`
- **Finding (`AUD-ENV-01`, LOW):** The host machine runs `.NET SDK 11.0.100` (which supports multi-targeting `net10.0-windows` via the installed 10.0.15 desktop runtime). Milestone 1 must verify `dotnet build` & `dotnet test` cleanly target `net10.0-windows` and pin toolchain expectations in `global.json` / `Directory.Build.props`.

---

## 4. Architecture Findings

| Finding ID | Severity | Artifact & Section | Problem | Recommended Correction |
|---|---|---|---|---|
| `AUD-ARCH-01` | **MEDIUM** | `phase7.5-master-specification.md` §3.2 | `Desktop` references `Persistence` & `DataAccess` for DI wiring; nothing prevents ViewModels from accidentally importing SQLite/Dapper types | Isolate DI registration into `LedgerDesk.Desktop/Composition/` (or optional `LedgerDesk.Bootstrap`) and add an automated xUnit architecture guard test failing if `ViewModels`/`Views` reference `Persistence`, `DataAccess`, `Microsoft.Data.Sqlite`, or `Dapper` |
| `AUD-ARCH-02` | **MEDIUM** | `phase7.5-master-specification.md` §3.2 vs §3.3 | Slight ambiguity on whether `IUnitOfWork`/repository interfaces live in `Domain` or `Application` | Standardize: place core persistence/repository interfaces in `LedgerDesk.Domain.Abstractions` so `Persistence -> Domain` and `DataAccess -> Domain, Persistence` hold literally with zero extra edges |
| `AUD-ENV-01` | **LOW** | Environment | Host has `.NET SDK 11.0.100` + `10.0.15` runtimes (no `10.0.x` SDK) | Verify `net10.0-windows` build/test in M1 and document SDK policy in `global.json` |

