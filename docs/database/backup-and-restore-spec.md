# LedgerDesk — Crash-Recoverable Backup, Restore & Path Security Specification (Phase 7.5.3 Baseline)

**Document ID:** `BKP-SPEC-7.5.3`  
**Gate Coverage:** `G3` (SQLite Database Operations), `G9` (Delivery Readiness)  
**Status:** Authoritative Design Specification — **Requires Executable File-Backed Integration & Fault-Injection Verification (`BKP-FI-01`–`15`) in Milestone 3**  
**Related Documents:** [registry-schema.sql](./registry-schema.sql), [company-schema.sql](./company-schema.sql), [architecture-specification.md](../architecture/architecture-specification.md), [authoritative-test-fixtures.md](../testing/authoritative-test-fixtures.md)

---

## 1. Core Architectural Reality (`BKP-RULE-01`)

> [!IMPORTANT]
> **Two Separate SQLite Databases + Filesystem Operations Are NOT One Atomic Transaction.**
> LedgerDesk maintains `registry.db`, isolated per-company `Companies/<company_id>/company.db` files (each with `-wal` and `-shm` sidecars), and NTFS staging/backup directories. No SQLite transaction can atomically commit writes across two separate databases and NTFS file renames as one indivisible operation.
>
> Consistency and zero silent corruption are guaranteed instead by:
> 1. Strict canonical identity & derived-path enforcement (`DB-01`),
> 2. An immutable-identity, transition-guarded operation journal (`workspace_operations_log`, `DB-03`),
> 3. Same-volume NTFS staging and `.pre-restore` preservation,
> 4. Mandatory connection-pool clearing (`SqliteConnection.ClearPool`) and WAL/SHM bundle hygiene, and
> 5. Mandatory startup crash recovery that runs before any company is opened.

---

## 2. Canonical Company Identity & Path Containment (`DB-01`, `BKP-PATH-01`)

### 2.1 Single Canonical Company ID Format
- **Format:** Lowercase RFC 4122 UUID v4 (exact length `36` characters):
  `^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$`
- Generated exclusively by the application (`Guid.NewGuid().ToString("D").ToLowerInvariant()`).
- Applied identically to:
  - `companies.company_id`
  - `workspace_operations_log.target_company_id`
  - `workspace_operations_log.operation_uuid`

### 2.2 Derived Paths — Never Trust User-Supplied Database Paths
User input or backup manifest strings MUST NEVER directly specify filesystem paths. All workspace paths are **derived deterministically** from validated canonical UUIDs:

| Artifact | Canonical Derived Relative Path | Derived Absolute Path Under `<WorkspaceRoot>` |
|---|---|---|
| Company DB | `Companies/<company_id>/company.db` | `<WorkspaceRoot>\Companies\<company_id>\company.db` |
| Staging Dir | `.staging/<operation_uuid>` | `<WorkspaceRoot>\.staging\<operation_uuid>\` |
| Pre-Restore Dir | `.pre-restore/<operation_uuid>` | `<WorkspaceRoot>\.pre-restore\<operation_uuid>\` |
| Default Backup Dir | `Backups/` | `<WorkspaceRoot>\Backups\<company_id>_<utc_ts>.abak` |

### 2.3 Separation of SQL Constraints vs. Application Filesystem Checks

> [!WARNING]
> **SQLite Constraints Alone Do NOT Provide Complete Filesystem Security.**
> SQLite has zero visibility into OS mount points, NTFS junctions, symlinks, UNC paths, or external directory tampering. Both layers below are mandatory.

| Security Layer | Exact Responsibilities | Attacks / Defects Blocked |
|---|---|---|
| **Layer 1 — SQLite Constraints (`registry-schema.sql`)** | 1. Per-character 36-char UUID v4 `GLOB` (zero `*` wildcards) on `company_id`, `target_company_id`, `operation_uuid`.<br>2. Exact derived-path `CHECK`: `database_path = ('Companies/' \|\| company_id \|\| '/company.db')`, `staging_rel_path = ('.staging/' \|\| operation_uuid)`, `pre_restore_rel_path = ('.pre-restore/' \|\| operation_uuid)`.<br>3. `trg_companies_immutable_identity_update` preventing post-creation `company_id`/`database_path` mutation. | `..` traversal, leading/interior `/` or `\`, drive letters (`C:`), UNC `\\`, wildcards (`*`, `?`, `[`), whitespace/control chars, uppercase drift, mismatched `company_id` vs. `database_path`. |
| **Layer 2 — Application Filesystem Validation (`LedgerDesk.Persistence.WorkspacePathGuard`)** | 1. Validate UUID v4 regex before constructing any path.<br>2. Resolve `<WorkspaceRoot>` via `Path.GetFullPath` and verify it is not a UNC/device path (`\\?\`, `\\.\`, `\\server\`).<br>3. Resolve every target, staging, `.pre-restore`, backup, and temporary file path via `Path.GetFullPath(Path.Combine(root, derivedRelPath))`.<br>4. Assert canonical full path begins strictly with `canonicalRoot + Path.DirectorySeparatorChar` (`StringComparison.OrdinalIgnoreCase` on Windows) and shares the **same NTFS volume root** (`Path.GetPathRoot`) for `.staging`, `.pre-restore`, and `Companies`.<br>5. Walk **every directory segment** from `<WorkspaceRoot>` down to the target file and reject any entry carrying `FileAttributes.ReparsePoint` (blocks NTFS junctions & symlinks).<br>6. When reading `.abak` ZIP entries, reject any entry name containing `..`, `/`, `\`, `:`, or not strictly in `{manifest.json, company.db, registry_entry.json}` (blocks Zip-Slip).<br>7. When the user selects an external backup `.abak` file to export/import, validate it is a normal local file (not a device path or reparse point) and never use its filename as a company ID or DB path. | NTFS junction/symlink escapes, cross-volume non-atomic renames, Zip-Slip archive traversal, UNC/device path injection, tampered `registry.db` bypasses. |

---

## 3. Crash-Recoverable Workspace Backup Protocol (`BKP-RULE-03`, `BKP-13`)

Because `registry.db`, `company.db`, and the final `.abak` file are separate artifacts, backup MUST also be crash-recoverable (including when the process terminates after writing the final `.abak` and removing `.staging/`, before updating `workspace_operations_log` to `Completed`):

### 3.1 Forward Backup State Machine
```text
Idle ──► Staged ──► ArchiveStaged ──► Completed
```

1. **Acquire Exclusive Lock:** Acquire in-process exclusive company/workspace lock + OS single-instance named mutex so neither `company.db` nor its `companies` row in `registry.db` can mutate during backup.
2. **Validate Destination Path & Create Journal Entry (`Staged`):**
   - Validate `destination_archive_path` via `WorkspacePathGuard` (local non-reparse-point file path, no `..`, no UNC/device path).
   - Generate `operation_uuid` (UUID v4) and insert `workspace_operations_log(operation_uuid, company_id = id, target_company_id = id, operation_type = 'Backup', state = 'Staged', staging_rel_path = '.staging/' || uuid, destination_archive_path = validatedDestPath)`.
3. **Online Backup Snapshot & Verification:**
   - Run `SqliteConnection.BackupDatabase` from live `company.db` to `.staging/<op_uuid>/company.db`.
   - Open staged `company.db` read-only (`Pooling=False`) and assert `PRAGMA integrity_check = ok` and `PRAGMA foreign_key_check = 0` rows.
   - While still holding the exclusive lock, read the matching `companies` row from `registry.db` and serialize `registry_entry.json`.
4. **Build `.abak.tmp`, Compute SHA-256 & Checkpoint (`ArchiveStaged`):**
   - Compute 64-char lowercase SHA-256 of `company.db` and `registry_entry.json`; write `manifest.json` (`formatVersion`, `appVersion`, `companySchemaVersion`, `registrySchemaVersion`, `companyId`, `createdAtUtc`, `companyDbSha256`, `registryEntrySha256`).
   - Package into `.staging/<op_uuid>/backup.abak.tmp`, flush to disk (`Flush(flushToDisk: true)`), compute `archive_sha256`.
   - Update `workspace_operations_log SET state = 'ArchiveStaged', archive_sha256 = @sha, updated_at = @utc` **BEFORE** moving the archive to `destination_archive_path` and deleting `.staging/<op_uuid>/`.
5. **Move to Destination, Clean Staging & Finalize (`Completed`):**
   - Move `.staging/<op_uuid>/backup.abak.tmp` to `destination_archive_path` (flushed to disk).
   - Remove `.staging/<op_uuid>/`.
   - Update `workspace_operations_log SET state = 'Completed', updated_at = @utc`.
   - On any exception prior to moving the final archive: log error via Serilog, remove `.staging/<op_uuid>/`, and transition journal `-> Failed` (details in `details_json`).

### 3.2 Deterministic Backup Startup Crash Recovery (`BKP-13`)
On every startup, `WorkspaceRecoveryService` also inspects any non-terminal `operation_type = 'Backup'` row (`state IN ('Staged', 'ArchiveStaged')`):

1. **Check `destination_archive_path`:**
   - **Case A — Final `.abak` exists at `destination_archive_path` (exact `BKP-13` crash window: archive created + staging removed, journal not yet `Completed`):**
     1. Compute actual SHA-256 of `destination_archive_path`. If `archive_sha256` was already persisted (`ArchiveStaged`), require exact match!
     2. Validate ZIP entry allowlist (`manifest.json`, `company.db`, `registry_entry.json`), parse `manifest.json`, verify `manifest.companyId == target_company_id`, verify internal SHA-256 of `company.db` and `registry_entry.json`, extract `company.db` to an isolated temp verification dir and verify `PRAGMA integrity_check = ok` and `PRAGMA foreign_key_check = 0` (then delete only the temp verification dir).
     3. **If demonstrably valid:** Delete any leftover `.staging/<op_uuid>/`, persist verified `archive_sha256` (if previously `NULL`), and finalize `workspace_operations_log SET state = 'Completed'`. **Never delete the valid `.abak`!**
     4. **If invalid / truncated / checksum mismatch / corrupt:** **NEVER silently delete an unknown file and NEVER mark `Completed`!** Quarantine the invalid artifact to `<WorkspaceRoot>\.quarantine\<op_uuid>.corrupt.abak` (or record its untouched path & failure reason in `details_json` if quarantine move fails), clean `.staging/<op_uuid>/`, and transition journal `-> Failed`.
   - **Case B — `destination_archive_path` does NOT exist:**
     - Backup was interrupted before writing the final archive. Clean `.staging/<op_uuid>/` and transition journal `-> Failed` (`BackupInterruptedBeforeMove`).
2. **Idempotency:** Once finalized to `Completed` or `Failed` (terminal states), repeated startup recovery passes are strict no-ops and never alter or delete the valid `.abak`.

---

## 4. Crash-Recoverable Restore State Machine & Journal Protection (`DB-03`, `BKP-RULE-04`)

### 4.1 Immutable vs. Mutable Journal Fields (`workspace_operations_log`)
- **Immutable Forever (frozen by `trg_workspace_ops_transition_guard`):** `operation_id`, `operation_uuid`, `operation_type`, `target_company_id`, `staging_rel_path`, `pre_restore_rel_path`, `started_at`, and `archive_sha256` (once non-NULL; mandatory at `Staged` for `Restore`).
- **Controlled-Bind Field:** `company_id` starts `NULL` when restoring a deleted/new company and may only transition `NULL -> target_company_id` at `Restore -> RegistryCommitted`.
- **Mutable Operational Fields:** `state` (strictly governed by the transition graph below), `details_json` (append/update recovery telemetry & failure reasons), and `updated_at`.
- **Concurrency & Idempotency:** `operation_uuid` is `UNIQUE` (re-submitting the same `operation_uuid` is idempotently rejected/detected), and partial unique index `uq_workspace_ops_single_active_per_company` permits **at most one active (non-terminal) operation per `target_company_id`**.

### 4.2 Forward State Machine & Permitted Transition Graph

```text
Idle
  └─► Staged
        └─► Quiesced
              └─► LiveBackedUp
                    └─► TargetReplaced
                          └─► RegistryCommitted
                                └─► CleanedUp (state = 'Completed')
```

| Current State | Permitted Next States (Enforced by DB Trigger) | Exact Step Responsibilities |
|---|---|---|
| *(Insert)* | **`Staged`** only | Validate `.abak` ZIP entries (allowlist only), `manifest.json`, SHA-256 of archive + `company.db` + `registry_entry.json`, `manifest.companyId == registry_entry.company_id` (UUID v4) == expected restore target, `PRAGMA integrity_check = ok`, `PRAGMA foreign_key_check = 0`, `companySchemaVersion <= currentAppSchemaVersion`. Extract to same-volume `.staging/<op_uuid>/`. Insert `Staged` row. |
| **`Staged`** | `Quiesced`, `Failed`, `RolledBack` | Acquire exclusive workspace lock; close all open company sessions; call `SqliteConnection.ClearPool` (or `ClearAllPools()`); verify zero open OS handles on live `company.db`, `-wal`, `-shm`; checkpoint live DB (`PRAGMA wal_checkpoint(TRUNCATE)`) if it exists and opens cleanly; update `state = 'Quiesced'`. |
| **`Quiesced`** | `LiveBackedUp`, `Failed`, `RolledBack` | If live company dir exists, move live `company.db`, `company.db-wal`, and `company.db-shm` into same-volume `.pre-restore/<op_uuid>/`; verify **zero** DB/WAL/SHM files remain in target dir; record `hadLiveDatabase: true/false` in `details_json`; update `state = 'LiveBackedUp'`. |
| **`LiveBackedUp`** | `TargetReplaced`, `RollbackInProgress` | Ensure target dir exists (verified non-reparse-point); move `.staging/<op_uuid>/company.db` into `Companies/<target_company_id>/company.db`; verify zero stale `-wal`/`-shm` exist alongside it; flush directory/file; update `state = 'TargetReplaced'`. |
| **`TargetReplaced`** | `RegistryCommitted`, `RollbackInProgress` | Execute **single SQLite `BEGIN IMMEDIATE` transaction** in `registry.db`: (1) `INSERT ... ON CONFLICT(company_id) DO UPDATE` the `companies` row matching `target_company_id` and derived `database_path`; (2) update `workspace_operations_log SET company_id = target_company_id, state = 'RegistryCommitted'`. **Commit Point.** |
| **`RegistryCommitted`** | `RegistryCommitted` *(cleanup retry)*, `Completed`, `ManualRecoveryRequired` | Open restored `company.db`, confirm `PRAGMA integrity_check = ok` and `PRAGMA foreign_key_check = 0`, run pending forward migrations if older supported schema, **only then** delete `.pre-restore/<op_uuid>/` and `.staging/<op_uuid>/`, and update `state = 'Completed'`. **Backward rollback is strictly prohibited once `RegistryCommitted` commits.** |
| **`RollbackInProgress`** | `RollbackInProgress` *(retry)*, `RolledBack`, `ManualRecoveryRequired` | Move any partial target files to quarantine, restore `.pre-restore/<op_uuid>/*` back to target path (if `hadLiveDatabase = true`), verify restored live DB passes `integrity_check = ok`, delete `.staging/<op_uuid>/`, and mark `RolledBack`. |
| **Terminal (`Completed`, `RolledBack`, `Failed`, `ManualRecoveryRequired`)** | *None* (permanently frozen by trigger) | Logged via Serilog; `workspace_operations_log` rows are never deleted. |

### 4.3 Startup Crash Recovery & Registry/Company Disagreement Policy (`DB-03 #8–#10`)

On **every application startup**, BEFORE opening any company UI or enabling user writes, `WorkspaceRecoveryService` inspects `workspace_operations_log` for any non-terminal row:

1. **Incomplete Before Commit (`Staged`, `Quiesced`):** Live files were never moved. Delete `.staging/<op_uuid>/` (if present) and transition to `RolledBack`.
2. **Interrupted During File Swap (`LiveBackedUp`, `TargetReplaced`, `RollbackInProgress`):**
   - Transition to (or remain in) `RollbackInProgress` and increment `recoveryAttempts` in `details_json`.
   - **Never delete `.pre-restore/<op_uuid>/` until the live target is restored and passes `PRAGMA integrity_check = ok`!**
   - If `hadLiveDatabase = true` and `.pre-restore/<op_uuid>/company.db` is missing or fails `integrity_check`, **STOP**, preserve all files intact, transition to `ManualRecoveryRequired`, log full diagnostic paths, and block opening that company until an administrator intervenes.
3. **Committed Restore Whose Cleanup Was Interrupted (`RegistryCommitted`):**
   - Distinguished unambiguously from incomplete restores by `state = 'RegistryCommitted'` in `registry.db`!
   - Re-verify that `Companies/<target_company_id>/company.db` exists and passes `PRAGMA integrity_check = ok` + `PRAGMA foreign_key_check = 0`.
   - **Registry vs. Company Disagreement Check:** If `state = 'RegistryCommitted'` yet target `company.db` is missing, corrupt, or fails integrity check (e.g., external disk tampering after commit), **DO NOT delete `.pre-restore/<op_uuid>/`** — transition to `ManualRecoveryRequired` so the only recoverable copy is never destroyed!
   - If target DB passes all checks, retry deleting `.pre-restore/<op_uuid>/` and `.staging/<op_uuid>/`. If cleanup fails transiently (e.g., AV lock), remain in `RegistryCommitted` (retrying on next startup) rather than falsely marking `Failed` or deleting the live DB. Once cleanup succeeds, transition to `Completed`.

---

## 5. Complete Fault-Injection Verification Matrix (`BKP-FI-01`–`15`, Milestone 3)

| Test ID | Simulated Failure / Adversarial Condition | Expected Verified Outcome |
|---|---|---|
| **`BKP-FI-01`** | Crash after `Staged` (before `Quiesced`) | Startup deletes `.staging/<op_uuid>/`, marks `RolledBack`; live DB & registry untouched. |
| **`BKP-FI-02`** | Crash after `LiveBackedUp` (target dir empty) | Startup enters `RollbackInProgress`, restores `.pre-restore` to target, verifies integrity, marks `RolledBack`. |
| **`BKP-FI-03`** | Crash after `TargetReplaced` (before `RegistryCommitted`) | Startup rolls back target from `.pre-restore`, marks `RolledBack`; registry and company DB agree on pre-restore state. |
| **`BKP-FI-04`** | Crash after `RegistryCommitted` (before `CleanedUp`) | Startup recognizes committed restore, verifies target integrity, cleans `.pre-restore`/`.staging`, marks `Completed`. |
| **`BKP-FI-05`** | External lock on live `company.db-wal` during `Quiesced` | Restore aborts cleanly (`Quiesced -> Failed`) before moving `company.db`; zero partial swap or WAL corruption. |
| **`BKP-FI-06`** | Restore archive for a `company_id` absent from `registry.db` (deleted/new company) | `Staged` inserts with `company_id = NULL`; `RegistryCommitted` upserts `companies` and binds `company_id = target_company_id` cleanly. |
| **`BKP-FI-07`** | Corrupt `.abak` SHA-256, Zip-Slip entry (`../evil`), or `companySchemaVersion > appVersion` | Rejected in `Staged` before quiescing or touching live files. |
| **`BKP-FI-08`** | Crash *during* `RollbackInProgress`, followed by second startup restart | Recovery is idempotent: second startup resumes `RollbackInProgress`, restores `.pre-restore` cleanly, marks `RolledBack`. |
| **`BKP-FI-09`** | Locked file inside `.pre-restore/<op_uuid>/` causes cleanup deletion failure after `RegistryCommitted` | State remains `RegistryCommitted` (logged warning, live restored DB intact); subsequent restart completes cleanup → `Completed`. |
| **`BKP-FI-10`** | Archive `manifest.companyId` disagrees with `registry_entry.json` or target `company.db` is corrupt at `RegistryCommitted` | Rejected at `Staged` (manifest mismatch) or escalates to `ManualRecoveryRequired` preserving `.pre-restore` (never deletes only recoverable copy). |
| **`BKP-FI-11`** | Second concurrent Backup/Restore launched for same `target_company_id` while first is non-terminal | Rejected immediately by `uq_workspace_ops_single_active_per_company` (and exclusive lock). |
| **`BKP-FI-12`** | Attempted skipped transition (`Staged -> Completed`, `TargetReplaced -> Completed`), backward transition (`RegistryCommitted -> RolledBack`), or mutating `operation_uuid`/`target_company_id`/`staging_rel_path`/`destination_archive_path` | Rejected immediately by `trg_workspace_ops_transition_guard` (`WOP_INVALID_TRANSITION` / `WOP_IDENTITY_IMMUTABLE`). |
| **`BKP-FI-13`** | **(`BKP-13`)** Process crashes *after* final valid `.abak` is moved to `destination_archive_path` and `.staging/` is removed, *before* journal updates to `Completed` | Startup recovery detects `destination_archive_path`, validates ZIP allowlist + manifest + SHA-256 + SQLite integrity/FK checks, preserves the valid `.abak`, and finalizes journal `-> Completed`. |
| **`BKP-FI-14`** | **(`BKP-13`)** Process crashes at same window with truncated/corrupt/checksum-mismatched `.abak` at `destination_archive_path` | Startup recovery refuses `Completed`, quarantines invalid artifact safely to `.quarantine/<op_uuid>.corrupt.abak` (with diagnostics in `details_json`), cleans `.staging/`, and transitions journal `-> Failed`. |
| **`BKP-FI-15`** | **(`BKP-13`)** Startup recovery executes multiple times after `BKP-FI-13` finalization (or retries after transient recovery interruption) | Strictly idempotent: valid `.abak` is untouched and never deleted; terminal `Completed` row remains unchanged. |
