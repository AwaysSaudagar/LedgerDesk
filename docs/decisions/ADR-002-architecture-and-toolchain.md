# ADR-002 — Layer Interface Ownership, Composition Root & .NET 10 Toolchain Policy

**Decision ID:** `ADR-002`  
**Status:** **ACCEPTED (Implementation Architecture Decision)**  
**Date:** 2026-12-12  
**Related Documents:** [architecture-specification.md](../architecture/architecture-specification.md), [phase8-preflight-audit.md](../audit-history/phase8-preflight-audit.md)

---

## 1. Context

Two architectural and toolchain items required an explicit decision prior to Milestone 1:
1. **Interface Ownership (`AUD-ARCH-02`):** Phase 7.5 drafts conflicted on whether `IUnitOfWork` and core repository interfaces reside in `LedgerDesk.Domain` or `LedgerDesk.Application`.
2. **Host Toolchain (`AUD-ENV-01`):** Preflight verification confirmed the development workstation currently has `.NET SDK 11.0.100` installed alongside `Microsoft.NETCore.App 10.0.15`, `Microsoft.WindowsDesktop.App 10.0.15`, and the `10.0.15` targeting/reference packs (`Microsoft.NETCore.App.Ref 10.0.15`, `Microsoft.WindowsDesktop.App.Ref 10.0.15`), with no `10.0.x` SDK installed and no `global.json`.

---

## 2. Decisions

### 2.1 Interface Ownership & Reporting Boundary (`ARCH-DEC-01`, `ARCH-01`)
- **`IUnitOfWork`, core repository interfaces, AND report query contracts + read-model DTOs belong to `LedgerDesk.Application`** (under `LedgerDesk.Application.Abstractions` and `LedgerDesk.Application.Reporting`).
- **`LedgerDesk.Domain`** contains pure entities, value objects (`Money`, `Quantity`, `PercentageRate`, `TaxAmount`), enums, and domain invariants, with **zero** project references and zero infrastructure dependencies.
- **`LedgerDesk.Persistence`** references `LedgerDesk.Domain` and `LedgerDesk.Application` to implement `IUnitOfWork`, connection management, migrations, and crash-recoverable backup/restore.
- **`LedgerDesk.DataAccess`** references `LedgerDesk.Domain`, `LedgerDesk.Application`, and `LedgerDesk.Persistence` to implement Dapper repositories and report query interfaces.
- **`LedgerDesk.Reporting`** references ONLY `LedgerDesk.Domain`, `LedgerDesk.Calculations`, and `LedgerDesk.Application` (+ `QuestPDF`, `ClosedXML`) — **zero direct reference to `LedgerDesk.DataAccess`, `LedgerDesk.Persistence`, `Dapper`, or `Microsoft.Data.Sqlite`**.
- **`LedgerDesk.Desktop`** is the sole Composition Root; DI wiring is isolated in `LedgerDesk.Desktop/Composition/`. ViewModels and Views must never reference `Persistence`, `DataAccess`, `Microsoft.Data.Sqlite`, or `Dapper`.
- Automated architecture tests (`ARCH-TEST-01`–`06`) are mandatory in Milestone 1.

### 2.2 Target Framework & SDK Policy (`ARCH-DEC-02`)
- **Production Target Framework:** `.NET 10` (`net10.0-windows` for `LedgerDesk.Desktop` and `LedgerDesk.Desktop.Tests`; `net10.0` for non-UI class libraries and non-UI test projects, or `net10.0-windows` where Windows-specific APIs are explicitly required).
- **Phase 7.5.3 Empirical Build Probe (`PASSED`):** An isolated disposable `%TEMP%` minimal `net10.0-windows` WPF (`UseWPF=true`, zero NuGet packages) build under host `.NET SDK 11.0.100` succeeded (`0` warnings, `0` errors, exit code `0`; temp folder deleted). Full multi-project `LedgerDesk.sln` compilation and xUnit test execution remain **Not Executed** until Milestone 1 scaffolding is authorized.
- **Mandatory Milestone 1 Exit Check:** Before Milestone 1 closes, verify clean `dotnet build` and `dotnet test` targeting `net10.0-windows` across all 10 projects on the host machine and commit an explicit `global.json` (either pinning installed SDK `11.0.100` with explicit roll-forward policy or adopting an installed `.NET 10` LTS SDK if the developer elects to install one).

---

## 3. Consequences

- Resolves `AUD-ARCH-02` and `ARCH-01` permanently with a verified acyclic dependency graph (`Domain` → `Calculations` → `Application` → `{Persistence → DataAccess} ║ {Reporting}` → `Desktop`).
- Prevents infrastructure leakage into `Domain`, `Calculations`, `Application`, `Reporting`, and WPF `ViewModels` via automated test enforcement (`ARCH-TEST-01`–`06`).

