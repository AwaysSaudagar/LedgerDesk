-- ============================================================================
-- LedgerDesk — Phase 10 (P10.1d) Registry Database Schema (registry.db, Cumulative v2)
-- Document ID : DB-REG-7.5.4
-- Tables      : 3 (schema_migrations, companies, workspace_operations_log)
-- Triggers    : 9 (migration immutability, company ID/path immutability,
--                  company provisioning insert & update guards,
--                  workspace_operations_log insert guard, provisioning op guard,
--                  state-machine transition guard & identity freeze, append-only delete guard)
--
-- Phase 10 (P10.1d) Additive Migration 0002 Applied (DEC-P10-07 Option A, DEC-P10-07.3 Path 2A):
--   - companies: Added provisioning_state ('Provisioning', 'Ready', DEFAULT 'Ready') to separate
--     incomplete company provisioning from intentional business deactivation while keeping
--     0001_InitialRegistrySchema.sql immutable.
--   - Added trg_companies_provisioning_insert_guard (Path 2A restore-restricted direct Ready insert),
--     trg_companies_provisioning_update_guard (blocks Ready -> Provisioning, blocks any in-place
--     Provisioning mutation, and enforces Provisioning -> Ready invariants), and
--     trg_workspace_ops_provisioning_guard (blocks Backup/Restore staging on Provisioning rows).
--
-- Phase 7.5.3 Corrections Applied:
--   - BKP-13: Added destination_archive_path (mandatory & immutable for Backup)
--             and ArchiveStaged state to close the post-move/pre-Completed
--             backup crash window cleanly with deterministic startup recovery.
--
-- Phase 7.5.2 Corrections Applied:
--   - DB-01 : Replaced weak wildcard GLOB with exact 36-character per-position
--             canonical lowercase UUID v4 validation on company_id,
--             operation_uuid, and target_company_id. Enforced exact derived
--             relative path equality:
--               database_path        = 'Companies/'    || company_id     || '/company.db'
--               staging_rel_path     = '.staging/'     || operation_uuid
--               pre_restore_rel_path = '.pre-restore/' || operation_uuid
--             NOTE: SQLite CHECK constraints provide syntactic defense-in-depth
--             only and do NOT replace mandatory OS canonical-path containment
--             and NTFS reparse-point checks in LedgerDesk.Persistence.
--   - DB-03 : Hardened workspace_operations_log with immutable identity fields,
--             explicit state-transition enforcement (no skipped states, no
--             backward transition after RegistryCommitted), terminal-state
--             freeze, and single active operation per target_company_id.
-- ============================================================================

PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;
PRAGMA busy_timeout = 5000;
PRAGMA temp_store = MEMORY;

CREATE TABLE schema_migrations (
    version         INTEGER PRIMARY KEY,
    name            TEXT    NOT NULL CHECK (length(trim(name)) >= 1),
    sha256_checksum TEXT    NOT NULL CHECK (
                        length(sha256_checksum) = 64
                        AND sha256_checksum NOT GLOB '*[^0-9a-f]*'
                    ),
    app_version     TEXT    NOT NULL CHECK (length(trim(app_version)) >= 1),
    applied_at      TEXT    NOT NULL CHECK (length(trim(applied_at)) >= 19)
);

CREATE TRIGGER trg_reg_schema_migrations_no_update
BEFORE UPDATE ON schema_migrations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'MIGRATION_IMMUTABLE: Applied schema_migrations rows cannot be modified.');
END;

CREATE TRIGGER trg_reg_schema_migrations_no_delete
BEFORE DELETE ON schema_migrations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'MIGRATION_IMMUTABLE: Applied schema_migrations rows cannot be deleted.');
END;

CREATE TABLE companies (
    -- Canonical Company ID Format (DB-01):
    -- Strictly 36-character lowercase RFC 4122 UUID v4 (xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx).
    -- Every single character position is validated with zero '*' wildcards.
    company_id      TEXT    PRIMARY KEY
                    CHECK (
                        length(company_id) = 36
                        AND company_id GLOB '[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-4[0-9a-f][0-9a-f][0-9a-f]-[89ab][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
                    ),
    company_name    TEXT    NOT NULL CHECK (length(trim(company_name)) >= 1),
    -- Never trust user-supplied paths: database_path MUST equal the exact
    -- relative path derived from the validated canonical company_id.
    -- Paired with OS canonical containment + NTFS reparse-point checks in Persistence.
    database_path   TEXT    NOT NULL UNIQUE
                    CHECK (database_path = ('Companies/' || company_id || '/company.db')),
    created_at      TEXT    NOT NULL,
    updated_at      TEXT    NOT NULL,
    is_active           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    last_opened_at      TEXT    NULL,
    provisioning_state  TEXT    NOT NULL DEFAULT 'Ready' CHECK (provisioning_state IN ('Provisioning', 'Ready'))
);

CREATE TRIGGER trg_companies_immutable_identity_update
BEFORE UPDATE ON companies
FOR EACH ROW
WHEN OLD.company_id <> NEW.company_id
  OR OLD.database_path <> NEW.database_path
  OR OLD.created_at <> NEW.created_at
BEGIN
    SELECT RAISE(ABORT, 'COMPANY_IDENTITY_IMMUTABLE: company_id, database_path, and created_at cannot be modified.');
END;

CREATE TRIGGER trg_companies_provisioning_insert_guard
BEFORE INSERT ON companies
FOR EACH ROW
BEGIN
    SELECT CASE
        WHEN NEW.provisioning_state = 'Provisioning'
             AND (NEW.is_active <> 0 OR NEW.last_opened_at IS NOT NULL)
        THEN RAISE(ABORT, 'COMPANY_PROVISIONING_INVALID_INSERT: Provisioning company rows must have is_active = 0 and last_opened_at IS NULL.')
    END;

    SELECT CASE
        WHEN NEW.provisioning_state = 'Ready'
             AND NOT EXISTS (
                 SELECT 1
                 FROM workspace_operations_log
                 WHERE target_company_id = NEW.company_id
                   AND operation_type = 'Restore'
                   AND state = 'TargetReplaced'
             )
        THEN RAISE(ABORT, 'COMPANY_DIRECT_READY_INSERT_FORBIDDEN: Direct Ready company insert is permitted only during an active Restore in TargetReplaced state.')
    END;
END;

CREATE TRIGGER trg_companies_provisioning_update_guard
BEFORE UPDATE ON companies
FOR EACH ROW
BEGIN
    SELECT CASE
        WHEN OLD.provisioning_state = 'Ready'
             AND NEW.provisioning_state <> 'Ready'
        THEN RAISE(ABORT, 'COMPANY_PROVISIONING_STATE_IMMUTABLE: Ready companies cannot revert to Provisioning.')
    END;

    SELECT CASE
        WHEN OLD.provisioning_state = 'Provisioning'
             AND NEW.provisioning_state = 'Provisioning'
        THEN RAISE(ABORT, 'COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN: Provisioning company rows cannot be updated in place; they may only transition to Ready.')
    END;

    SELECT CASE
        WHEN OLD.provisioning_state = 'Provisioning'
             AND NEW.provisioning_state = 'Ready'
             AND (
                 NEW.is_active <> 1
                 OR NEW.last_opened_at IS NOT NULL
                 OR EXISTS (
                     SELECT 1
                     FROM workspace_operations_log
                     WHERE target_company_id = NEW.company_id
                       AND state NOT IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired')
                 )
             )
        THEN RAISE(ABORT, 'COMPANY_PROVISIONING_INVALID_ACTIVATION: Provisioning -> Ready requires is_active = 1, last_opened_at IS NULL, and zero active workspace operations.')
    END;
END;

CREATE TABLE workspace_operations_log (
    operation_id          INTEGER PRIMARY KEY AUTOINCREMENT,
    -- Canonical 36-character lowercase UUID v4 (every character position validated)
    operation_uuid        TEXT    NOT NULL UNIQUE
                          CHECK (
                              length(operation_uuid) = 36
                              AND operation_uuid GLOB '[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-4[0-9a-f][0-9a-f][0-9a-f]-[89ab][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
                          ),
    -- Nullable so restoring a previously deleted or brand-new company does not violate FK before RegistryCommitted.
    company_id            TEXT    NULL REFERENCES companies(company_id)
                          CHECK (company_id IS NULL OR company_id = target_company_id),
    -- Equivalent canonical 36-char UUID v4 validation (DB-01 #4)
    target_company_id     TEXT    NOT NULL
                          CHECK (
                              length(target_company_id) = 36
                              AND target_company_id GLOB '[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-4[0-9a-f][0-9a-f][0-9a-f]-[89ab][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]'
                          ),
    operation_type        TEXT    NOT NULL CHECK (operation_type IN ('Backup', 'Restore')),
    state                 TEXT    NOT NULL CHECK (state IN (
                              'Staged',
                              'ArchiveStaged',
                              'Quiesced',
                              'LiveBackedUp',
                              'TargetReplaced',
                              'RegistryCommitted',
                              'Completed',
                              'RollbackInProgress',
                              'RolledBack',
                              'Failed',
                              'ManualRecoveryRequired'
                          )),
    -- 64-character lowercase SHA-256 hex digest of the .abak archive (mandatory at Staged for Restore; at ArchiveStaged/Completed for Backup)
    archive_sha256        TEXT    NULL
                          CHECK (
                              archive_sha256 IS NULL
                              OR (length(archive_sha256) = 64 AND archive_sha256 NOT GLOB '*[^0-9a-f]*')
                          ),
    -- Derived strictly from operation_uuid; NULL permitted only when stage not applicable
    staging_rel_path      TEXT    NOT NULL
                          CHECK (staging_rel_path = ('.staging/' || operation_uuid)),
    pre_restore_rel_path  TEXT    NULL
                          CHECK (
                              (operation_type = 'Backup' AND pre_restore_rel_path IS NULL)
                              OR (operation_type = 'Restore' AND pre_restore_rel_path = ('.pre-restore/' || operation_uuid))
                          ),
    -- Final destination archive path for Backup operations (mandatory & immutable; enables BKP-13 crash recovery)
    destination_archive_path TEXT NULL
                          CHECK (
                              (operation_type = 'Restore' AND destination_archive_path IS NULL)
                              OR (operation_type = 'Backup'
                                  AND destination_archive_path IS NOT NULL
                                  AND length(trim(destination_archive_path)) >= 5
                                  AND destination_archive_path NOT LIKE '%..%')
                          ),
    details_json          TEXT    NOT NULL DEFAULT '{}',
    started_at            TEXT    NOT NULL CHECK (length(trim(started_at)) >= 19),
    updated_at            TEXT    NOT NULL CHECK (length(trim(updated_at)) >= 19),
    CHECK (operation_type <> 'Restore' OR archive_sha256 IS NOT NULL)
);

-- Enforce at most ONE active (non-terminal) Backup/Restore operation per target company (DB-03 #7).
CREATE UNIQUE INDEX uq_workspace_ops_single_active_per_company
    ON workspace_operations_log (target_company_id)
    WHERE state NOT IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired');

CREATE INDEX idx_workspace_ops_active_state
    ON workspace_operations_log (state, updated_at)
    WHERE state NOT IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired');

-- Every operation MUST enter the journal in 'Staged' state (cannot skip directly to Completed/RegistryCommitted).
CREATE TRIGGER trg_workspace_ops_insert_guard
BEFORE INSERT ON workspace_operations_log
FOR EACH ROW
WHEN NEW.state <> 'Staged'
BEGIN
    SELECT RAISE(ABORT, 'WOP_INSERT_STAGED_ONLY: New workspace operations must begin in Staged state.');
END;

-- Enforce immutable identity fields AND the exact permitted state-transition graph (DB-03 #1-#6).
CREATE TRIGGER trg_workspace_ops_transition_guard
BEFORE UPDATE ON workspace_operations_log
FOR EACH ROW
BEGIN
    -- 1. Freeze all immutable identity & path fields
    SELECT CASE WHEN
        OLD.operation_id <> NEW.operation_id
        OR OLD.operation_uuid <> NEW.operation_uuid
        OR OLD.operation_type <> NEW.operation_type
        OR OLD.target_company_id <> NEW.target_company_id
        OR OLD.staging_rel_path <> NEW.staging_rel_path
        OR OLD.pre_restore_rel_path IS NOT NEW.pre_restore_rel_path
        OR OLD.destination_archive_path IS NOT NEW.destination_archive_path
        OR OLD.started_at <> NEW.started_at
        OR (OLD.archive_sha256 IS NOT NULL AND OLD.archive_sha256 IS NOT NEW.archive_sha256)
    THEN RAISE(ABORT, 'WOP_IDENTITY_IMMUTABLE: Operation identity, type, target, archive hash, paths, and started_at are immutable.') END;

    -- 2. company_id may only change from NULL -> target_company_id (at RegistryCommitted for new-company restore)
    SELECT CASE WHEN OLD.company_id IS NOT NULL AND OLD.company_id IS NOT NEW.company_id
        THEN RAISE(ABORT, 'WOP_COMPANY_IMMUTABLE: Once bound, company_id cannot be changed.') END;
    SELECT CASE WHEN OLD.company_id IS NULL AND NEW.company_id IS NOT NULL
                AND NOT (OLD.operation_type = 'Restore' AND NEW.state = 'RegistryCommitted' AND NEW.company_id = OLD.target_company_id)
        THEN RAISE(ABORT, 'WOP_COMPANY_BIND_INVALID: company_id may only be bound to target_company_id during Restore -> RegistryCommitted.') END;

    -- 3. Terminal states are permanently immutable
    SELECT CASE WHEN OLD.state IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired')
        THEN RAISE(ABORT, 'WOP_TERMINAL_IMMUTABLE: Terminal workspace operation states cannot transition further.') END;

    -- 4. Backup permitted transitions (BKP-13 crash-recoverable backup lifecycle):
    --    Staged -> ArchiveStaged | Completed (verified startup recovery only) | Failed
    --    ArchiveStaged -> Completed | Failed
    SELECT CASE WHEN OLD.operation_type = 'Backup' AND NOT (
        (OLD.state = 'Staged'        AND NEW.state IN ('ArchiveStaged', 'Completed', 'Failed'))
        OR (OLD.state = 'ArchiveStaged' AND NEW.state IN ('Completed', 'Failed'))
    ) THEN RAISE(ABORT, 'WOP_INVALID_TRANSITION: Invalid Backup state transition.') END;

    -- 5. Restore permitted transitions (forward state machine + documented startup recovery transitions only)
    SELECT CASE WHEN OLD.operation_type = 'Restore' AND NOT (
        (OLD.state = 'Staged'             AND NEW.state IN ('Quiesced', 'Failed', 'RolledBack'))
        OR (OLD.state = 'Quiesced'        AND NEW.state IN ('LiveBackedUp', 'Failed', 'RolledBack'))
        OR (OLD.state = 'LiveBackedUp'    AND NEW.state IN ('TargetReplaced', 'RollbackInProgress'))
        OR (OLD.state = 'TargetReplaced'  AND NEW.state IN ('RegistryCommitted', 'RollbackInProgress'))
        OR (OLD.state = 'RegistryCommitted' AND NEW.state IN ('RegistryCommitted', 'Completed', 'ManualRecoveryRequired'))
        OR (OLD.state = 'RollbackInProgress' AND NEW.state IN ('RollbackInProgress', 'RolledBack', 'ManualRecoveryRequired'))
    ) THEN RAISE(ABORT, 'WOP_INVALID_TRANSITION: Invalid or skipped Restore state transition.') END;

    -- 6. Backup ArchiveStaged / Completed requires non-null SHA-256
    SELECT CASE WHEN OLD.operation_type = 'Backup' AND NEW.state IN ('ArchiveStaged', 'Completed') AND NEW.archive_sha256 IS NULL
        THEN RAISE(ABORT, 'WOP_ARCHIVE_HASH_REQUIRED: ArchiveStaged or Completed Backup must record archive_sha256.') END;
END;

CREATE TRIGGER trg_workspace_ops_no_delete
BEFORE DELETE ON workspace_operations_log
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'AUDIT_IMMUTABLE: workspace_operations_log rows cannot be deleted.');
END;

CREATE TRIGGER trg_workspace_ops_provisioning_guard
BEFORE INSERT ON workspace_operations_log
FOR EACH ROW
WHEN EXISTS (
    SELECT 1
    FROM companies
    WHERE company_id = NEW.target_company_id
      AND provisioning_state = 'Provisioning'
)
BEGIN
    SELECT RAISE(ABORT, 'COMPANY_PROVISIONING_OPERATION_FORBIDDEN: Backup and Restore operations cannot target a company in Provisioning state.');
END;
