-- ============================================================================
-- LedgerDesk — Phase 7.5.1 Registry Database Schema (registry.db)
-- Document ID : DB-REG-7.5.1
-- Tables      : 3 (schema_migrations, companies, workspace_operations_log)
-- Triggers    : 3 (migration immutability + append-only operation log guard)
--
-- Verification Status: DESIGNED (Phase 7.5.1) — NOT YET EXECUTED AGAINST SQLITE
--   SQL execution is prohibited during the Phase 7.5.1 documentation pass.
--   This DDL MUST pass isolated SQLite integrity, foreign-key, path-guard,
--   and fault-injection verification tests in Milestone 3 before production use.
--
-- Addresses:
--   - AUD-DB-01 : Standalone executable registry DDL (no block comments)
--   - AUD-DB-08 : 8-state crash-recoverable restore journal supporting
--                 new/deleted company restores (company_id nullable + target_company_id)
--   - AUD-DB-09 : Strict DB-level path guard blocking traversal, leading/interior
--                 backslashes, drive letters, nested subdirs, and empty segments
--                 (paired with OS canonical-path & non-reparse-point checks in Persistence)
-- ============================================================================

PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;
PRAGMA busy_timeout = 5000;
PRAGMA temp_store = MEMORY;

CREATE TABLE schema_migrations (
    version         INTEGER PRIMARY KEY,
    name            TEXT    NOT NULL CHECK (length(trim(name)) >= 1),
    sha256_checksum TEXT    NOT NULL CHECK (length(trim(sha256_checksum)) = 64),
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
    company_id      TEXT    PRIMARY KEY CHECK (
                        length(trim(company_id)) >= 8
                        AND company_id = trim(company_id)
                        AND company_id GLOB '[A-Za-z0-9_-]*'
                    ),
    company_name    TEXT    NOT NULL CHECK (length(trim(company_name)) >= 1),
    -- Strictly relative single-level path inside Companies/: Companies/<id>/company.db
    -- Defense-in-depth alongside OS canonical full-path & NTFS reparse-point checks in Persistence.
    database_path   TEXT    NOT NULL UNIQUE
                    CHECK (
                        database_path = trim(database_path)
                        AND length(database_path) >= 22
                        AND database_path NOT LIKE '%..%'
                        AND database_path NOT LIKE '%\%'
                        AND database_path NOT LIKE '/%'
                        AND database_path NOT LIKE '%:%'
                        AND database_path NOT LIKE '%//%'
                        AND database_path GLOB 'Companies/[A-Za-z0-9_-]*/company.db'
                        AND database_path NOT GLOB 'Companies/*/*/company.db'
                    ),
    created_at      TEXT    NOT NULL,
    updated_at      TEXT    NOT NULL,
    is_active       INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    last_opened_at  TEXT    NULL
);

CREATE TABLE workspace_operations_log (
    operation_id          INTEGER PRIMARY KEY AUTOINCREMENT,
    operation_uuid        TEXT    NOT NULL UNIQUE CHECK (length(trim(operation_uuid)) >= 8),
    -- Nullable so restoring a previously deleted or brand-new company does not violate FK before RegistryCommitted.
    company_id            TEXT    NULL REFERENCES companies(company_id),
    target_company_id     TEXT    NOT NULL CHECK (length(trim(target_company_id)) >= 8),
    operation_type        TEXT    NOT NULL CHECK (operation_type IN ('Backup', 'Restore')),
    state                 TEXT    NOT NULL CHECK (state IN (
                              'Staged',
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
    archive_sha256        TEXT    NULL,
    staging_rel_path      TEXT    NULL,
    pre_restore_rel_path  TEXT    NULL,
    details_json          TEXT    NOT NULL DEFAULT '{}',
    started_at            TEXT    NOT NULL,
    updated_at            TEXT    NOT NULL
);

CREATE INDEX idx_workspace_ops_active_state
    ON workspace_operations_log (state, updated_at)
    WHERE state NOT IN ('Completed', 'RolledBack', 'Failed');

CREATE TRIGGER trg_workspace_ops_no_delete
BEFORE DELETE ON workspace_operations_log
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'AUDIT_IMMUTABLE: workspace_operations_log rows cannot be deleted.');
END;

