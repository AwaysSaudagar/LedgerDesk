-- LedgerDesk Company Database Migration 0002: Document Series Lifecycle (DEC-P93B3-06 Option A)
-- Preserves all existing document_series rows; initializes is_active = 1 and records a
-- CONSERVATIVE HISTORICAL USAGE MARKER in allocated_count (next_number - 1 where next_number > 1)
-- so previously used pre-0002 series fail closed against physical deletion.
-- Note: For pre-0002 upgraded rows, allocated_count is an estimated historical usage marker,
-- NOT proof of exact successful historical allocations.

ALTER TABLE document_series
    ADD COLUMN is_active INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1));

ALTER TABLE document_series
    ADD COLUMN allocated_count INTEGER NOT NULL DEFAULT 0 CHECK (allocated_count >= 0);

UPDATE document_series
SET allocated_count = next_number - 1
WHERE next_number > 1;

