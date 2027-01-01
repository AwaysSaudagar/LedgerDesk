-- LedgerDesk Registry Database Migration 0002: Company Provisioning State
-- Approved Decisions: DEC-P10-07 Option A, DEC-P10-07.2 Option 3, DEC-P10-07.3 Path 2A,
-- and P10.1d Rev 1 Correction 2 (two-trigger P9.4 restore-over-Provisioning protection).
-- Preserves all existing Registry v1 company rows cleanly as provisioning_state = 'Ready'
-- without altering existing is_active or last_opened_at values.

ALTER TABLE companies
    ADD COLUMN provisioning_state TEXT NOT NULL DEFAULT 'Ready'
    CHECK (provisioning_state IN ('Provisioning', 'Ready'));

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
