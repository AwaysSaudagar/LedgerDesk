# LedgerDesk — Crash-Recoverable Backup & Restore Specification (Phase 7.5.1 Baseline)

**Document ID:** `BKP-SPEC-7.5.1`  
**Gate Coverage:** `G3` (SQLite Database Operations), `G9` (Delivery Readiness)  
**Status:** Authoritative Design Specification — **Requires Fault-Injection Verification (`BKP-FI-01`–`07`) in Milestone 3**  
**Related Documents:** [registry-schema.sql](./registry-schema.sql), [company-schema.sql](./company-schema.sql), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md)

---

## 1. Core Architectural Reality (`BKP-RULE-01`)

> [!IMPORTANT]
> **Two Separate SQLite Databases + Filesystem Renames Are NOT One Atomic Transaction.**
> LedgerDesk maintains two physically separate SQLite databases (`registry.db` and `Companies/<company_id>/company.db`, each with `-wal` and `-shm` sidecar files) plus NTFS filesystem directories. No SQLite transaction can atomically commit writes across two separate databases and filesystem renames as one indivisible operation.
>
> Instead, LedgerDesk guarantees workspace consistency and zero silent data corruption through an **explicit, journaled, crash-recoverable state machine** persisted in `registry.db` (`workspace_operations_log`) combined with **same-volume staging**, **connection-pool clearing**, **WAL/SHM bundle hygiene**, and **mandatory startup recovery**.

---

## 2. Workspace Directory Layout & Path Safety (`BKP-RULE-02`)

```text
%LOCALAPPDATA%\LedgerDesk\
├── registry.db                  (+ -wal, -shm)
├── .lock                        (OS exclusive workspace mutex / lockfile)
├── .staging\
│   └── <operation_uuid>\        (Same NTFS volume — guarantees single-volume rename)
├── .pre-restore\
│   └── <operation_uuid>\        (Complete live company.db + -wal + -shm snapshot prior to swap)
├── Companies\
│   └── <company_id>\
│       └── company.db           (+ -wal, -shm)
├── Backups\
└── Logs\
```

### Mandatory Path Validation Rules (`BKP-PATH-01`)
1. `registry.db` stores strictly relative paths matching `Companies/<company_id>/company.db` (enforced by SQLite `CHECK` blocking `..`, `/`, `\`, `:`, `//`, and multi-level subdirectories).
2. `LedgerDesk.Persistence` MUST resolve every path via `Path.GetFullPath(Path.Combine(workspaceRoot, relativePath))`, confirm it starts strictly with `Path.GetFullPath(Path.Combine(workspaceRoot, "Companies")) + Path.DirectorySeparatorChar`, reject UNC paths (`\\server\...`), and reject any directory/file carrying `FileAttributes.ReparsePoint` (NTFS junctions or symlinks).

---

## 3. Consistent Workspace Backup Protocol (`BKP-RULE-03`)

Because `registry.db` and `company.db` are separate files, backup consistency requires explicit coordination:

1. **Acquire Exclusive Workspace/Company Lock:** Block concurrent writes to both the target company and its `registry.db` metadata row (in-process lock + OS single-instance named mutex).
2. **Record Backup Operation:** Insert a `workspace_operations_log` row (`operation_type = 'Backup'`, `state = 'Staged'`, `operation_uuid`).
3. **Snapshot `company.db` via SQLite Online Backup API:** Use `SqliteConnection.BackupDatabase` into `.staging/<op_uuid>/company.db` (which produces a self-contained, checkpointed, single-file SQLite snapshot with no dangling `-wal` dependency).
4. **Verify Snapshot Integrity:** Open the staged snapshot read-only (`Pooling=False`) and execute `PRAGMA integrity_check;` (must return `ok`) and `PRAGMA foreign_key_check;` (must return `0` rows).
5. **Snapshot Matching Registry Metadata:** Read the matching `companies` row from `registry.db` (while still holding the exclusive company lock) and serialize `registry_entry.json`.
6. **Compute Checksums & Build `.abak` Archive:** Compute SHA-256 of `company.db` and `registry_entry.json`, write `manifest.json` (`formatVersion`, `appVersion`, `companySchemaVersion`, `registrySchemaVersion`, `companyId`, `createdAtUtc`, `companyDbSha256`, `registryEntrySha256`), package into `.staging/<op_uuid>/backup.abak.tmp`, flush to disk (`Flush(flushToDisk: true)`), move to final destination, delete staging dir, and mark `workspace_operations_log.state = 'Completed'`.

---

## 4. Crash-Recoverable Restore State Machine (`BKP-RULE-04`)

### 4.1 Forward State Transitions

```text
Idle
  └─► Staged
        └─► Quiesced
              └─► LiveBackedUp
                    └─► TargetReplaced
                          └─► RegistryCommitted
                                └─► CleanedUp (state = 'Completed')
```

| State | Exact Operations Performed | Durable Invariant Guaranteed |
|---|---|---|
| **`Staged`** | 1. Validate `.abak` ZIP structure & `manifest.json` (reject zip-slip paths).<br>2. Extract payload to same-volume `.staging/<op_uuid>/`.<br>3. Verify SHA-256 of `company.db` and `registry_entry.json`.<br>4. Open staged `company.db` read-only (`Pooling=False`) and pass `PRAGMA integrity_check` (`ok`) + `PRAGMA foreign_key_check` (`0` rows).<br>5. Verify `companySchemaVersion <= currentAppSchemaVersion` (reject unknown future schemas).<br>6. Validate target `company_id` & relative path (`BKP-PATH-01`).<br>7. Insert `workspace_operations_log` row with `state = 'Staged'`, `company_id = NULL` *(avoids FK failure on new/deleted companies)*, `target_company_id`, `staging_rel_path`, `pre_restore_rel_path`, `archive_sha256`. | Untrusted, corrupt, tampered, or incompatible archives are rejected **before** touching any live file. |
| **`Quiesced`** | 1. Acquire exclusive workspace/company lock.<br>2. Close all active sessions/connections to the target company.<br>3. Call `SqliteConnection.ClearPool(conn)` (or `ClearAllPools()` during restore maintenance) and verify zero OS file locks remain on `company.db`, `company.db-wal`, and `company.db-shm`.<br>4. If live `company.db` exists and is openable, run `PRAGMA wal_checkpoint(TRUNCATE)` using a non-pooled connection and close it.<br>5. Update `workspace_operations_log.state = 'Quiesced'`. | Live DB handles and WAL frames are cleanly released before any file move. If a handle stays locked (e.g., AV/external lock), abort cleanly with zero partial move. |
| **`LiveBackedUp`** | 1. If target company directory exists, move live `company.db` **AND** any existing `company.db-wal` / `company.db-shm` into `.pre-restore/<op_uuid>/` (same volume).<br>2. Verify **zero** `company.db`, `-wal`, or `-shm` files remain in the target directory.<br>3. Update `workspace_operations_log.state = 'LiveBackedUp'`. | Complete pre-restore state is preserved on disk; stale `-wal`/`-shm` cannot corrupt the incoming DB. |
| **`TargetReplaced`** | 1. Move verified `.staging/<op_uuid>/company.db` into `Companies/<target_company_id>/company.db` (same-volume NTFS move).<br>2. Confirm zero stale `-wal`/`-shm` exist alongside the newly placed `company.db`.<br>3. Flush file/directory metadata and update `workspace_operations_log.state = 'TargetReplaced'`. | New `company.db` is in place; `registry.db` still points to the old state until the next step. |
| **`RegistryCommitted`** | Inside **one SQLite `BEGIN IMMEDIATE` transaction** on `registry.db`:<br>1. `INSERT ... ON CONFLICT(company_id) DO UPDATE` the restored `companies` row.<br>2. Update `workspace_operations_log` setting `company_id = target_company_id`, `state = 'RegistryCommitted'`.<br>3. `COMMIT`. | **Commit Point:** Once `RegistryCommitted` commits in `registry.db`, the restore is authoritative; any later crash rolls **forward** (cleanup only), never backward. |
| **`CleanedUp` (`Completed`)** | 1. Open restored `company.db`, verify `PRAGMA integrity_check = ok`, run pending forward migrations if older supported schema.<br>2. Delete `.pre-restore/<op_uuid>/` and `.staging/<op_uuid>/`.<br>3. Update `workspace_operations_log.state = 'Completed'`. | Workspace clean and ready for user operation. |

### 4.2 Mandatory Startup Crash Recovery (`BKP-RULE-05`)

On **every application startup**, BEFORE opening any company UI or allowing user writes, `WorkspaceRecoveryService` queries `workspace_operations_log` for any row where `state NOT IN ('Completed', 'RolledBack', 'Failed')`:

| Recovered State at Startup | Deterministic Recovery Action | Final State |
|---|---|---|
| **`Staged`** or **`Quiesced`** | Live files were never moved. Delete `.staging/<op_uuid>/` if present. | `RolledBack` |
| **`LiveBackedUp`** or **`TargetReplaced`** or **`RollbackInProgress`** | Restore did **not** reach `RegistryCommitted`. Set `state = 'RollbackInProgress'`. Move any partial target files out of `Companies/<target_company_id>/`, verify `.pre-restore/<op_uuid>/` integrity, move `.pre-restore/<op_uuid>/*` back into `Companies/<target_company_id>/` (if live DB existed prior to restore), delete `.staging/<op_uuid>/`. If `.pre-restore` is missing or unreadable, halt company open and surface explicit recovery instructions (`ManualRecoveryRequired`). | `RolledBack` *(or `ManualRecoveryRequired`)* |
| **`RegistryCommitted`** | Restore **already succeeded** before crash. Verify `Companies/<target_company_id>/company.db` passes `PRAGMA integrity_check = ok`, delete leftover `.pre-restore/<op_uuid>/` and `.staging/<op_uuid>/`. | `Completed` |

---

## 5. Mandatory Fault-Injection Verification Matrix (`BKP-FI-01`–`07`, Milestone 3)

Every case below MUST be implemented in `LedgerDesk.Integration.Tests` against real file-backed SQLite databases with simulated crash/interruption hooks before `G3` can move to `READY`:

| Test ID | Simulated Failure / Edge Case | Required Observed Outcome |
|---|---|---|
| **`BKP-FI-01`** | Process terminates immediately after `Staged` (before `Quiesced`) | Startup recovery removes `.staging/<op_uuid>/`, marks `RolledBack`; live DB & registry untouched. |
| **`BKP-FI-02`** | Process terminates immediately after `LiveBackedUp` (target dir empty) | Startup recovery restores `.pre-restore/<op_uuid>/` back to target path, marks `RolledBack`; original data passes `integrity_check` & `foreign_key_check`. |
| **`BKP-FI-03`** | Process terminates immediately after `TargetReplaced` (before `RegistryCommitted`) | Startup recovery rolls back target to `.pre-restore/<op_uuid>/`, marks `RolledBack`; registry and company DB match pre-restore state cleanly. |
| **`BKP-FI-04`** | Process terminates immediately after `RegistryCommitted` (before `CleanedUp`) | Startup recovery rolls forward, verifies restored DB integrity, removes `.pre-restore` & `.staging`, marks `Completed`; restored company opens cleanly. |
| **`BKP-FI-05`** | External handle locks live `company.db-wal` during `Quiesced` | Restore aborts cleanly before moving `company.db` (zero partial swap, zero stale-WAL replay corruption). |
| **`BKP-FI-06`** | Restore archive for a `company_id` that does **not** exist in `registry.db` (deleted or fresh machine) | `Staged` succeeds with `company_id = NULL` (`target_company_id` populated), `RegistryCommitted` inserts `companies` row cleanly with zero FK error. |
| **`BKP-FI-07`** | Corrupt/tampered `.abak` archive, zip-slip entry (`../evil`), or future `companySchemaVersion > appVersion` | Rejected in `Staged` before quiescing or modifying any live file. |

