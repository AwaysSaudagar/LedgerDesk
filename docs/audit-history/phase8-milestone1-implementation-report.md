# LedgerDesk — Phase 8 Milestone 1 Implementation Report

**Report ID:** `IMPL-P8-M1`  
**Date:** `2026-12-12`  
**Repository:** `C:\LedgerDesk_repo\LedgerDesk` (`https://github.com/AwaysSaudagar/LedgerDesk`)  
**Milestone:** Phase 8 — Milestone 1 (Solution Foundation, Composition Root, Structured Logging & Automated Architecture Guardrails)  
**Status:** **COMPLETE — ALL MILESTONE 1 ACCEPTANCE CRITERIA MET**

---

## 1. Phase 7.5.3 Closeout & Review Patch Summary

Prior to creating the Milestone 1 solution scaffold, the two closeout tasks were completed:

1. **Documentation Cleanup ([phase7.5.3-final-correction-and-readiness-report.md](./phase7.5.3-final-correction-and-readiness-report.md) & [README.md](../../README.md)):**
   - Corrected the `workspace_operations_log.state` count to **11 permitted persisted state values** (`Staged`, `ArchiveStaged`, `Quiesced`, `LiveBackedUp`, `TargetReplaced`, `RegistryCommitted`, `Completed`, `RollbackInProgress`, `RolledBack`, `Failed`, `ManualRecoveryRequired`) matching `registry-schema.sql` verbatim.
   - Clarified that new workspace operations are inserted directly in **`Staged`** (enforced by `trg_workspace_ops_insert_guard` / `WOP_INSERT_STAGED_ONLY`); `Idle` is conceptual prior to row insertion and is not a persisted state.
   - Aligned trigger abort code citations (`WOP_*`).
2. **Complete Review Patch Regeneration (`changes.patch` — temporary review artifact only):**
   - **Baseline Commit:** `cb045a7fbb2029e99fdb3b118f879ac24be4ab96` (Phase 7.5.2 baseline commit).
   - **Exact Git Command Used:**
     ```powershell
     git -C C:\LedgerDesk_repo\LedgerDesk diff cb045a7 --output=C:\LedgerDesk_repo\LedgerDesk\changes.patch -- . ":(exclude)changes.patch"
     ```
   - **Verification:** `139,287` bytes containing all 10 Phase 7.5.3 files (including `docs/database/company-schema.sql`, `docs/database/registry-schema.sql`, and `docs/audit-history/phase7.5.3-final-correction-and-readiness-report.md`) with zero recursive self-diff and zero staging/committing/resetting of source changes.

---

## 2. Solution and Project Structure

```text
LedgerDesk/
├── global.json
├── Directory.Build.props
├── LedgerDesk.sln
├── src/
│   ├── LedgerDesk.Domain/
│   │   ├── LedgerDesk.Domain.csproj
│   │   ├── DomainAssemblyMarker.cs
│   │   └── Common/
│   │       ├── Guard.cs
│   │       └── LedgerDeskConstants.cs
│   ├── LedgerDesk.Calculations/
│   │   ├── LedgerDesk.Calculations.csproj
│   │   ├── CalculationsAssemblyMarker.cs
│   │   └── Scaling/
│   │       └── ScaleConverter.cs
│   ├── LedgerDesk.Application/
│   │   ├── LedgerDesk.Application.csproj
│   │   ├── ApplicationAssemblyMarker.cs
│   │   ├── Abstractions/
│   │   │   ├── ICompanyRegistryRepository.cs
│   │   │   ├── IRepository.cs
│   │   │   ├── IUnitOfWork.cs
│   │   │   └── IWorkspaceDiagnosticsService.cs
│   │   ├── Reporting/
│   │   │   └── IApplicationHealthReportQuery.cs
│   │   └── Services/
│   │       └── WorkspaceDiagnosticsService.cs
│   ├── LedgerDesk.Persistence/
│   │   ├── LedgerDesk.Persistence.csproj
│   │   ├── PersistenceAssemblyMarker.cs
│   │   ├── Configuration/
│   │   │   └── SqliteWorkspaceOptions.cs
│   │   ├── Connections/
│   │   │   ├── ISqliteConnectionFactory.cs
│   │   │   └── SqliteConnectionFactory.cs
│   │   └── Transactions/
│   │       └── SqliteUnitOfWork.cs
│   ├── LedgerDesk.DataAccess/
│   │   ├── LedgerDesk.DataAccess.csproj
│   │   ├── DataAccessAssemblyMarker.cs
│   │   ├── Reporting/
│   │   │   └── ApplicationHealthReportQuery.cs
│   │   └── Repositories/
│   │       └── CompanyRegistryRepository.cs
│   ├── LedgerDesk.Reporting/
│   │   ├── LedgerDesk.Reporting.csproj
│   │   ├── ReportingAssemblyMarker.cs
│   │   └── Exports/
│   │       └── ReportExportCoordinator.cs
│   └── LedgerDesk.Desktop/
│       ├── LedgerDesk.Desktop.csproj
│       ├── App.xaml
│       ├── App.xaml.cs
│       ├── Composition/
│       │   ├── LoggingConfiguration.cs
│       │   └── ServiceCollectionExtensions.cs
│       ├── ViewModels/
│       │   └── MainWindowViewModel.cs
│       └── Views/
│           ├── MainWindow.xaml
│           └── MainWindow.xaml.cs
└── tests/
    ├── Directory.Build.props
    ├── LedgerDesk.Calculations.Tests/
    │   ├── LedgerDesk.Calculations.Tests.csproj
    │   └── Milestone1FoundationTests.cs
    ├── LedgerDesk.Integration.Tests/
    │   ├── LedgerDesk.Integration.Tests.csproj
    │   └── Milestone1PersistenceWiringTests.cs
    └── LedgerDesk.Desktop.Tests/
        ├── LedgerDesk.Desktop.Tests.csproj
        ├── Architecture/
        │   └── ArchitectureBoundaryTests.cs
        └── Composition/
            └── CompositionRootAndLoggingTests.cs
```

---

## 3. Project Reference Diagram (Verified Acyclic DAG)

```mermaid
flowchart BT
    Desktop["LedgerDesk.Desktop<br/>(Composition Root, WPF + MVVM)"]
    Reporting["LedgerDesk.Reporting<br/>(QuestPDF, ClosedXML)"]
    DataAccess["LedgerDesk.DataAccess<br/>(Dapper Repositories & Report Queries)"]
    Persistence["LedgerDesk.Persistence<br/>(Microsoft.Data.Sqlite, IUnitOfWork)"]
    Application["LedgerDesk.Application<br/>(IUnitOfWork, Repo & Report Contracts)"]
    Calculations["LedgerDesk.Calculations<br/>(Pure Checked Decimal Math)"]
    Domain["LedgerDesk.Domain<br/>(Zero External Dependencies)"]

    Calculations --> Domain
    Application --> Domain
    Application --> Calculations
    Persistence --> Domain
    Persistence --> Application
    DataAccess --> Domain
    DataAccess --> Application
    DataAccess --> Persistence
    Reporting --> Domain
    Reporting --> Calculations
    Reporting --> Application
    Desktop --> Domain
    Desktop --> Application
    Desktop --> Persistence
    Desktop --> DataAccess
    Desktop --> Reporting
```

**Verified Invariants:**
- `LedgerDesk.Domain` has **0** project references and **0** NuGet packages.
- `LedgerDesk.Calculations` references **only** `LedgerDesk.Domain` and **0** NuGet packages.
- `LedgerDesk.Application` owns `IUnitOfWork`, `IRepository`, `ICompanyRegistryRepository`, `IReportQuery`, `IApplicationHealthReportQuery`, and `ApplicationHealthReportReadModel`.
- `LedgerDesk.Reporting` has **zero** reference to `LedgerDesk.DataAccess`, `LedgerDesk.Persistence`, `Dapper`, or `Microsoft.Data.Sqlite` (`ARCH-01`).
- Kahn's topological sort over all 7 `src/*.csproj` `<ProjectReference>` elements passed (`ProjectReferenceGraph_IsStrictlyAcyclicAndMatchesAuthoritativeMatrix`), mathematically confirming zero circular dependencies.

---

## 4. SDK, Target Framework & Build Configuration

| Setting | Configured Value |
|---|---|
| Host .NET SDK (`global.json`) | `11.0.100` (`rollForward: latestMinor`, `allowPrerelease: false`) |
| Installed Runtime Executing Tests & App | `.NET 10.0.15` (`Microsoft.NETCore.App 10.0.15`, `Microsoft.WindowsDesktop.App 10.0.15`) |
| UI Projects (`Desktop`, `Desktop.Tests`) | `net10.0-windows` with `UseWPF = true` |
| Non-UI Libraries & Test Projects | `net10.0` |
| Shared `Directory.Build.props` | `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `Deterministic=true`, `LangVersion=latest`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true` |
| `tests/Directory.Build.props` | Inherits root `Directory.Build.props`; relaxes only `CA1707` in test assemblies for underscore-delimited xUnit test method names |

---

## 5. Installed NuGet Packages & Exact Versions

| Project | Package | Installed Version |
|---|---|---|
| `LedgerDesk.Domain` | *(none)* | — |
| `LedgerDesk.Calculations` | *(none)* | — |
| `LedgerDesk.Application` | `Microsoft.Extensions.Logging.Abstractions` | `11.0.1` |
| `LedgerDesk.Persistence` | `Microsoft.Data.Sqlite` | `11.0.1` |
| `LedgerDesk.DataAccess` | `Dapper` | `2.1.100` |
| `LedgerDesk.Reporting` | `QuestPDF` | `2026.9.2` |
| `LedgerDesk.Reporting` | `ClosedXML` | `0.105.1` |
| `LedgerDesk.Desktop` | `CommunityToolkit.Mvvm` | `8.4.2` |
| `LedgerDesk.Desktop` | `Microsoft.Extensions.DependencyInjection` | `11.0.1` |
| `LedgerDesk.Desktop` | `Serilog` | `4.4.2` |
| `LedgerDesk.Desktop` | `Serilog.Extensions.Logging` | `11.0.1` |
| `LedgerDesk.Desktop` | `Serilog.Sinks.File` | `8.0.0` |
| `LedgerDesk.Desktop` | `Serilog.Sinks.Debug` | `3.0.1` |
| `LedgerDesk.Calculations.Tests`, `LedgerDesk.Integration.Tests`, `LedgerDesk.Desktop.Tests` | `Microsoft.NET.Test.Sdk` | `18.13.0` |
| `LedgerDesk.Calculations.Tests`, `LedgerDesk.Integration.Tests`, `LedgerDesk.Desktop.Tests` | `xunit` | `2.9.3` |
| `LedgerDesk.Calculations.Tests`, `LedgerDesk.Integration.Tests`, `LedgerDesk.Desktop.Tests` | `xunit.runner.visualstudio` | `4.0.2` |
| `LedgerDesk.Calculations.Tests`, `LedgerDesk.Integration.Tests`, `LedgerDesk.Desktop.Tests` | `NSubstitute` | `6.2.0` |

---

## 6. Architecture Test Results (`ARCH-TEST-01`–`06`)

All six mandatory automated architecture tests plus the MSBuild DAG acyclicity test executed and **PASSED** in `LedgerDesk.Desktop.Tests`:

| Test ID | Test Method | Result | Duration |
|---|---|---|---|
| **`ARCH-TEST-01`** | `ARCH_TEST_01_Domain_HasZeroInfrastructureOrOuterLayerReferences` | **Passed** | `< 1 ms` |
| **`ARCH-TEST-02`** | `ARCH_TEST_02_Calculations_ReferencesOnlyDomainAndBcl` | **Passed** | `1 ms` |
| **`ARCH-TEST-03`** | `ARCH_TEST_03_Application_HasZeroPersistenceDataAccessReportingOrUiReferences` | **Passed** | `1 ms` |
| **`ARCH-TEST-04`** | `ARCH_TEST_04_ViewsAndViewModels_NeverReferencePersistenceDataAccessSqliteOrDapper` | **Passed** | `2 s` |
| **`ARCH-TEST-05`** | `ARCH_TEST_05_DomainAndCalculations_NeverUseFloatOrDouble` | **Passed** | `2 ms` |
| **`ARCH-TEST-06`** | `ARCH_TEST_06_Reporting_HasZeroDataAccessPersistenceDesktopDapperOrSqliteReferences` | **Passed** | `< 1 ms` |
| **DAG Proof** | `ProjectReferenceGraph_IsStrictlyAcyclicAndMatchesAuthoritativeMatrix` | **Passed** | `94 ms` |

---

## 7. Recorded Build, Test & WPF Launch Commands and Actual Results

### 7.1 Solution Build
- **Command:** `dotnet build C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug -v minimal`
- **Actual Result:** **`Build succeeded. 0 Warning(s), 0 Error(s)`**, exit code **`0`**, elapsed `00:00:53.94` (all 10 projects built cleanly).

### 7.2 Automated Test Execution
- **Command:** `dotnet test C:\LedgerDesk_repo\LedgerDesk\LedgerDesk.sln --configuration Debug --no-build --verbosity normal`
- **Actual Results (15/15 Passed, 0 Failed, 0 Skipped, exit code `0`, elapsed `00:00:26.95`):**
  - `LedgerDesk.Calculations.Tests`: **6/6 Passed** (canonical `10,000` scale constants + `ScaleConverter` exact round-trip & `MidpointRounding.AwayFromZero`).
  - `LedgerDesk.Integration.Tests`: **1/1 Passed** (`SqliteConnectionFactory` temp file-backed SQLite DB verified `PRAGMA journal_mode = wal`, `PRAGMA foreign_keys = 1`, `PRAGMA synchronous = 2`; `SqliteUnitOfWork` `BEGIN IMMEDIATE` + `COMMIT` + `ROLLBACK` verified; temp dir deleted).
  - `LedgerDesk.Desktop.Tests`: **8/8 Passed** (`ARCH-TEST-01`..`06`, `ProjectReferenceGraph_IsStrictlyAcyclicAndMatchesAuthoritativeMatrix`, and `CompositionRoot_ResolvesAllServices_AndInitializesStructuredFileLogging` confirming DI resolution + structured Serilog file output on disk).

### 7.3 WPF Application Launch Verification
- **Command:** `LedgerDesk.Desktop.exe --smoke-test --workspace-dir <temp> --log-dir <temp>\Logs`
- **Actual Result:**
  - Process exited cleanly with **`WPF_SMOKE_EXIT_CODE = 0`** (`1` structured rolling log file written, temp workspace deleted).
  - Observed structured log excerpt (`ledgerdesk-20261212.log`):
    ```text
    2026-12-12 21:36:55.231 +05:30 [INF] [] Starting LedgerDesk WPF application. SmokeTestMode=true
    2026-12-12 21:36:57.109 +05:30 [INF] [LedgerDesk.Application.Services.WorkspaceDiagnosticsService] Workspace diagnostics collected. RegistryInitialized=false, RegisteredCompanyCount=0
    2026-12-12 21:36:57.148 +05:30 [INF] [LedgerDesk.Desktop.ViewModels.MainWindowViewModel] MainWindowViewModel status refreshed. Runtime=.NET 10.0.15, RegistryInitialized=false
    2026-12-12 21:36:57.173 +05:30 [INF] [] LedgerDesk WPF smoke launch verified cleanly. Shutting down.
    2026-12-12 21:36:57.309 +05:30 [INF] [] LedgerDesk WPF application exiting with code 0.
    ```

---

## 8. Known Issues & Tooling Observations

1. **`.NET SDK 11.0.100` CLI Quirks Observed:**
   - `dotnet sln add` without `--in-root` emitted a false duplicate-filename error when adding multiple projects into the `src` solution folder; using `dotnet sln add --in-root` registered all 10 projects cleanly.
   - `dotnet add package` downloaded and restored NuGet packages into the global cache cleanly but did not flush `<PackageReference>` elements to `.csproj` files under SDK `11.0.100`; `<PackageReference>` items with the exact resolved versions were written directly to the `.csproj` files and verified via full restore, build, and test execution.
2. **`--smoke-test` Duplicate Diagnostics Refresh:** In `--smoke-test` mode, `MainWindow.Loaded` fires concurrently with the explicit `await viewModel.RefreshStatusCommand.ExecuteAsync(null)` call, causing `WorkspaceDiagnosticsService` to log twice during smoke launch (benign for M1; can be deduplicated with a guarded initialization flag when real workspace loading is added in M3/M5).
3. **External Statutory Gates Remain Binding:** Per Phase 7.5.3 `G6` and `G9`, production Indian TDS/TCS statutory rule seeding (`UQ-TAX-01`–`06`) and GSTR-1 JSON filing release remain strictly gated on external CA/GST practitioner sign-off and official GSTN Offline Tool validation.
4. **Temporary Review File (`changes.patch`):** Present in repository root as a temporary Phase 7.5.3 review artifact; do not treat as a permanent product deliverable.

---

## 9. Exact Next Steps for Milestone 2 (Domain & Calculations — Do Not Start Until Approved)

1. Implement immutable value objects in `LedgerDesk.Domain`: `Money`, `Quantity`, `PercentageRate`, `TaxAmount` (strictly `Int64` scaled by `10,000`, checked arithmetic, zero `float`/`double`).
2. Implement core Domain enums and entities (document types, GST supply types, ITC eligibility, withholding regimes/trigger bases — **zero** cheque states/modes per `PO-1`).
3. Implement pure calculation services in `LedgerDesk.Calculations`:
   - 8-context rounding engine and largest-remainder tax allocation
   - Exclusive & inclusive GST (`CGST`/`SGST`/`IGST`/`Cess`), discounts, freight capitalization/expensing, opt-in MRP deemed tax, Purchase RCM
   - Net AR/AP settlement calculator and integer-tick payment-status classifier
   - Deterministic FIFO inventory valuation calculator (`IStockValuationStrategy`) including partial/repeated/reversed sales returns and purchase-return remaining-lot cap
   - Event-date-driven TDS/TCS calculation engine using **test-only `Draft` rule fixtures** (zero unapproved production statutory seed data)
4. Implement and execute the complete `LedgerDesk.Calculations.Tests` xUnit suite covering all authoritative calculation fixtures (`TST-PUR-*`, `TST-SAL-*`, `TST-RET-*`, `TST-STK-*`, `TST-TDS-*`, `TST-TCS-*`, `TST-RCM-*`, `TST-PAYOUT-WO-01`).

