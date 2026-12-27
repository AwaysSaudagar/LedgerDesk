-- ============================================================================
-- LedgerDesk — Phase 9 (P9.3b-3) Company Database Schema (company.db, Cumulative v2)
-- Document ID : DB-CMP-7.5.5
-- Total Tables: 30 (27 core incl. structured withholding_tax_rules +
--               withholding_events + 3 approved v1 extensions: bank_transfers,
--               stock_adjustments, stock_adjustment_lines)
-- PO-1 Clean  : ZERO payment_events, ZERO cheque_status, ZERO cheque modes/actions
--
-- Phase 9 (P9.3b-3) Additive Migration 0002 Applied (DEC-P93B3-06 Option A):
--   - document_series: Added is_active (0|1, DEFAULT 1) and allocated_count (>= 0, DEFAULT 0)
--     to support controlled logical retirement, fail-closed unused-only deletion, and
--     post-migration allocation tracking while keeping 0001_InitialCompanySchema.sql immutable.
--
-- Phase 9 (P9.2) Corrections Applied (DEC-P9-05 Option A):
--   - payments: Made account_id nullable, added PaymentMode 'SettlementAdjustment',
--     changed amount_money_scaled CHECK to >= 0, added mutually exclusive
--     positive-cash vs. zero-cash SettlementAdjustment table-level constraints
--     (requiring combined amount + discount + write_off > 0 and zero unallocated
--     cash / withholding on zero-cash adjustments).
--   - trg_payments_fy_and_immutability_update: Replaced OLD.account_id = NEW.account_id
--     with null-safe OLD.account_id IS NEW.account_id so Posted SettlementAdjustment
--     rows with NULL account_id can execute controlled Posted -> Reversed transitions.
--   - payment_allocations: Changed allocated_money_scaled CHECK to >= 0 with
--     CHECK (allocated_money_scaled + discount_money_scaled + write_off_money_scaled > 0).
--   - trg_payment_allocations_insert_guard: Added explicit parent payment existence/status
--     guard (Draft/Validated/Posted only) and zero-cash SettlementAdjustment guard
--     (requiring allocated_money_scaled = 0 and discount + write_off > 0).
--
-- Phase 7.5.3 Corrections Applied:
--   - TAX-03: Full 36-column immutability freeze on Posted withholding_events
--             (every financial, statutory, date, and rule-snapshot column frozen;
--              only status Posted -> Reversed allowed alongside append-only reversal row).
--   - TAX-04: Replaced overbroad (payment_id, tax_kind) unique index with
--             payment_allocation_id + recognition_idempotency_key + scoped
--             allocation/rule unique indexes so one payment allocated across
--             multiple invoices with different TDS/TCS rules records all valid
--             recognition events while blocking genuine duplicates.
--   - TAX-05: Full 29-column freeze on referenced withholding_tax_rules
--             (including effective_to, nature_classification, source_url,
--              source_reference, review_status, reviewed_by, reviewed_at);
--             only retirement is_active 1->0 is allowed; corrections require
--             a new effective-dated rule version.
--
-- Phase 7.5.2 Corrections Applied:
--   - DB-02 : Hardened stock_lots & stock_lot_allocations with insert source
--             validation, immutable lot identity (item, source_movement,
--             original_qty, unit_cost, received_at, created_at), exact algebraic
--             reconciliation of remaining_quantity_scaled against append-only
--             stock_lot_allocations, over-consumption & over-restoration guards
--             (handling repeated and reversed sales returns), purchase-return
--             remaining-lot guard, and ReversalConsume kind for inbound reversals.
--   - TAX-01: Added first-class withholding_events ledger with explicit separate
--             dates (document_date, posting_date, statutory_credit_or_debit_date,
--             payment_or_receipt_date, withholding_recognition_date, deposit_due_date),
--             already_withheld_base tracking (prevents duplicate withholding),
--             rule snapshots, and immutability/FY triggers.
--   - TAX-02: Replaced loosely structured withholding_tax_rates with structured
--             withholding_tax_rules (regime, section, table_item_ref, payer/payee
--             eligibility, PAN condition, trigger_event_type, threshold type &
--             period, calculation_base, surcharge/cess flags, rounding_method,
--             source_url, review_status) + immutability triggers when referenced.
--             Added structured entity_type & pan_status on parties/company_profile.
--
-- Numeric Conventions (NUM-SPEC-7.5.2):
--   MONEY_SCALE    = 10,000  (*_money_scaled INTEGER; Rs 1.0000 = 10,000)
--   QUANTITY_SCALE = 10,000  (*_quantity_scaled INTEGER; 1.0000 = 10,000)
--   RATE_SCALE     = 10,000  (*_percentage_scaled INTEGER; 18.00% = 180,000)
-- ============================================================================

PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;
PRAGMA busy_timeout = 5000;
PRAGMA temp_store = MEMORY;

-- ----------------------------------------------------------------------------
-- A. CORE & CONFIGURATION (6 Tables)
-- ----------------------------------------------------------------------------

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

CREATE TRIGGER trg_schema_migrations_no_update
BEFORE UPDATE ON schema_migrations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'MIGRATION_IMMUTABLE: Applied schema_migrations rows cannot be modified.');
END;

CREATE TRIGGER trg_schema_migrations_no_delete
BEFORE DELETE ON schema_migrations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'MIGRATION_IMMUTABLE: Applied schema_migrations rows cannot be deleted.');
END;

CREATE TABLE company_profile (
    profile_id              INTEGER PRIMARY KEY CHECK (profile_id = 1),
    company_name            TEXT    NOT NULL CHECK (length(trim(company_name)) >= 1),
    trade_name              TEXT    NULL,
    entity_type             TEXT    NOT NULL DEFAULT 'Company'
                            CHECK (entity_type IN ('Individual', 'HUF', 'Company', 'Firm', 'LLP', 'AOP_BOI', 'Government', 'Other')),
    prior_fy_turnover_band  TEXT    NOT NULL DEFAULT 'Unknown'
                            CHECK (prior_fy_turnover_band IN ('Unknown', 'BelowAuditThreshold', 'AuditApplicableBelow10Cr', 'Above10Cr')),
    address_line1           TEXT    NOT NULL DEFAULT '',
    address_line2           TEXT    NOT NULL DEFAULT '',
    city                    TEXT    NOT NULL DEFAULT '',
    postal_code             TEXT    NOT NULL DEFAULT '',
    state_name              TEXT    NOT NULL DEFAULT '',
    state_code              TEXT    NOT NULL DEFAULT '',
    country_code            TEXT    NOT NULL DEFAULT 'IN',
    gst_registration_type   TEXT    NOT NULL DEFAULT 'Regular'
                            CHECK (gst_registration_type IN ('Regular', 'Composition', 'Unregistered')),
    aato_tier               TEXT    NOT NULL DEFAULT 'UpTo5Cr'
                            CHECK (aato_tier IN ('UpTo5Cr', 'Above5Cr')),
    gstin                   TEXT    NULL,
    pan                     TEXT    NULL,
    tan                     TEXT    NULL,
    default_currency_code   TEXT    NOT NULL DEFAULT 'INR',
    currency_display_scale  INTEGER NOT NULL DEFAULT 2 CHECK (currency_display_scale BETWEEN 0 AND 4),
    fy_start_month          INTEGER NOT NULL DEFAULT 4 CHECK (fy_start_month BETWEEN 1 AND 12),
    invoice_display_json    TEXT    NOT NULL DEFAULT '{}',
    created_at              TEXT    NOT NULL,
    updated_at              TEXT    NOT NULL
);

CREATE TABLE company_settings (
    setting_key     TEXT PRIMARY KEY,
    setting_value   TEXT NOT NULL,
    value_type      TEXT NOT NULL DEFAULT 'String'
                    CHECK (value_type IN ('String', 'Integer', 'Boolean', 'Json')),
    updated_at      TEXT NOT NULL
);

CREATE TABLE financial_years (
    financial_year_id   INTEGER PRIMARY KEY AUTOINCREMENT,
    label               TEXT    NOT NULL UNIQUE,
    start_date          TEXT    NOT NULL CHECK (start_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(start_date) IS start_date),
    end_date            TEXT    NOT NULL CHECK (end_date   GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(end_date) IS end_date),
    status              TEXT    NOT NULL DEFAULT 'Open' CHECK (status IN ('Open', 'Locked')),
    lock_date           TEXT    NULL,
    is_default          INTEGER NOT NULL DEFAULT 0 CHECK (is_default IN (0, 1)),
    created_at          TEXT    NOT NULL,
    updated_at          TEXT    NOT NULL,
    CHECK (start_date < end_date)
);

CREATE UNIQUE INDEX uq_financial_years_single_default
    ON financial_years (is_default) WHERE is_default = 1;

CREATE TRIGGER trg_financial_years_no_overlap_insert
BEFORE INSERT ON financial_years
FOR EACH ROW
WHEN EXISTS (
    SELECT 1 FROM financial_years
    WHERE NEW.start_date <= end_date AND NEW.end_date >= start_date
)
BEGIN
    SELECT RAISE(ABORT, 'FY_OVERLAP: Financial year date range overlaps an existing financial year.');
END;

CREATE TRIGGER trg_financial_years_no_overlap_update
BEFORE UPDATE OF start_date, end_date ON financial_years
FOR EACH ROW
WHEN EXISTS (
    SELECT 1 FROM financial_years
    WHERE financial_year_id <> NEW.financial_year_id
      AND NEW.start_date <= end_date AND NEW.end_date >= start_date
)
BEGIN
    SELECT RAISE(ABORT, 'FY_OVERLAP: Financial year date range overlaps an existing financial year.');
END;

CREATE TABLE document_series (
    series_id           INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id   INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    document_type       TEXT    NOT NULL
                        CHECK (document_type IN (
                            'Sale', 'Purchase', 'SalesReturn', 'PurchaseReturn',
                            'Expense', 'Receipt', 'Payment', 'ContraTransfer',
                            'StockAdjustment', 'ManualJournal'
                        )),
    prefix              TEXT    NOT NULL DEFAULT '',
    next_number         INTEGER NOT NULL DEFAULT 1 CHECK (next_number >= 1),
    padding_length      INTEGER NOT NULL DEFAULT 4 CHECK (padding_length BETWEEN 0 AND 12),
    reset_policy        TEXT    NOT NULL DEFAULT 'PerFinancialYear'
                        CHECK (reset_policy IN ('PerFinancialYear', 'Never')),
    is_default          INTEGER NOT NULL DEFAULT 1 CHECK (is_default IN (0, 1)),
    is_active           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    allocated_count     INTEGER NOT NULL DEFAULT 0 CHECK (allocated_count >= 0),
    created_at          TEXT    NOT NULL,
    updated_at          TEXT    NOT NULL,
    UNIQUE (financial_year_id, document_type, prefix)
);

CREATE UNIQUE INDEX uq_document_series_default
    ON document_series (financial_year_id, document_type) WHERE is_default = 1;

CREATE TABLE audit_logs (
    audit_log_id        INTEGER PRIMARY KEY AUTOINCREMENT,
    entity_type         TEXT    NOT NULL,
    entity_id           TEXT    NOT NULL,
    operation           TEXT    NOT NULL,
    occurred_at         TEXT    NOT NULL,
    previous_state_json TEXT    NULL,
    new_state_json      TEXT    NULL,
    reason              TEXT    NULL,
    operator_id         TEXT    NULL
);

CREATE TRIGGER trg_audit_logs_append_only_update
BEFORE UPDATE ON audit_logs
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'AUDIT_IMMUTABLE: audit_logs rows are append-only.');
END;

CREATE TRIGGER trg_audit_logs_append_only_delete
BEFORE DELETE ON audit_logs
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'AUDIT_IMMUTABLE: audit_logs rows cannot be deleted.');
END;

-- ----------------------------------------------------------------------------
-- B. MASTER DATA (7 Tables)
-- ----------------------------------------------------------------------------

CREATE TABLE parties (
    party_id                     INTEGER PRIMARY KEY AUTOINCREMENT,
    party_code                   TEXT    NULL UNIQUE,
    party_name                   TEXT    NOT NULL CHECK (length(trim(party_name)) >= 1),
    party_role                   TEXT    NOT NULL CHECK (party_role IN ('Customer', 'Supplier', 'Both')),
    entity_type                  TEXT    NOT NULL DEFAULT 'Other'
                                 CHECK (entity_type IN ('Individual', 'HUF', 'Company', 'Firm', 'LLP', 'AOP_BOI', 'Government', 'Other')),
    residency_status             TEXT    NOT NULL DEFAULT 'Resident'
                                 CHECK (residency_status IN ('Resident', 'NonResident')),
    gst_registration_type        TEXT    NOT NULL DEFAULT 'Unregistered'
                                 CHECK (gst_registration_type IN ('Regular', 'Composition', 'Unregistered', 'UIN')),
    gstin                        TEXT    NULL,
    pan                          TEXT    NULL,
    pan_status                   TEXT    NOT NULL DEFAULT 'Missing'
                                 CHECK (pan_status IN ('Valid', 'Missing', 'Inoperative', 'Unverified')),
    state_name                   TEXT    NOT NULL DEFAULT '',
    state_code                   TEXT    NOT NULL DEFAULT '',
    phone                        TEXT    NULL,
    email                        TEXT    NULL,
    billing_address              TEXT    NOT NULL DEFAULT '',
    shipping_address             TEXT    NOT NULL DEFAULT '',
    credit_limit_money_scaled    INTEGER NOT NULL DEFAULT 0 CHECK (credit_limit_money_scaled >= 0),
    credit_days                  INTEGER NOT NULL DEFAULT 0 CHECK (credit_days >= 0),
    opening_balance_money_scaled INTEGER NOT NULL DEFAULT 0,
    opening_balance_date         TEXT    NULL CHECK (
                                     opening_balance_date IS NULL
                                     OR (opening_balance_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'
                                         AND date(opening_balance_date) IS opening_balance_date)
                                 ),
    is_active                    INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    created_at                   TEXT    NOT NULL,
    updated_at                   TEXT    NOT NULL,
    CHECK (pan_status <> 'Valid' OR (pan IS NOT NULL AND length(trim(pan)) = 10))
);

CREATE TABLE units (
    unit_id         INTEGER PRIMARY KEY AUTOINCREMENT,
    unit_code       TEXT    NOT NULL UNIQUE,
    unit_name       TEXT    NOT NULL,
    gst_uqc         TEXT    NOT NULL DEFAULT 'OTH',
    decimal_places  INTEGER NOT NULL DEFAULT 2 CHECK (decimal_places BETWEEN 0 AND 4),
    is_active       INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1))
);

CREATE TABLE item_categories (
    category_id         INTEGER PRIMARY KEY AUTOINCREMENT,
    category_name       TEXT    NOT NULL UNIQUE,
    parent_category_id  INTEGER NULL REFERENCES item_categories(category_id),
    is_active           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1))
);

CREATE TABLE tax_rates (
    tax_rate_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    tax_name                TEXT    NOT NULL,
    tax_type                TEXT    NOT NULL CHECK (tax_type IN ('GST', 'ZeroRated', 'NilRated', 'Exempt', 'NonGst')),
    tax_percentage_scaled   INTEGER NOT NULL DEFAULT 0 CHECK (tax_percentage_scaled >= 0),
    cgst_percentage_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (cgst_percentage_scaled >= 0),
    sgst_percentage_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (sgst_percentage_scaled >= 0),
    igst_percentage_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (igst_percentage_scaled >= 0),
    cess_percentage_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (cess_percentage_scaled >= 0),
    hsn_sac_code            TEXT    NULL,
    effective_from          TEXT    NOT NULL CHECK (effective_from GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(effective_from) IS effective_from),
    effective_to            TEXT    NULL CHECK (
                                effective_to IS NULL
                                OR (effective_to GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'
                                    AND date(effective_to) IS effective_to)
                            ),
    is_active               INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    source_reference        TEXT    NOT NULL DEFAULT 'CBIC',
    created_at              TEXT    NOT NULL,
    CHECK (effective_to IS NULL OR effective_from <= effective_to),
    CHECK (
        tax_type <> 'GST'
        OR (cgst_percentage_scaled + sgst_percentage_scaled = tax_percentage_scaled
            AND igst_percentage_scaled = tax_percentage_scaled)
    ),
    CHECK (
        tax_type = 'GST'
        OR (tax_percentage_scaled = 0 AND cgst_percentage_scaled = 0 AND sgst_percentage_scaled = 0 AND igst_percentage_scaled = 0)
    ),
    UNIQUE (tax_name, tax_type, tax_percentage_scaled, effective_from)
);

-- Structured Withholding Rule Model (TAX-02): replaces loosely structured JSON-only eligibility
CREATE TABLE withholding_tax_rules (
    withholding_rule_id                 INTEGER PRIMARY KEY AUTOINCREMENT,
    rule_code                           TEXT    NOT NULL CHECK (length(trim(rule_code)) >= 3),
    statutory_regime                    TEXT    NOT NULL CHECK (statutory_regime IN ('IT_ACT_1961', 'IT_ACT_2025')),
    tax_kind                            TEXT    NOT NULL CHECK (tax_kind IN ('TDS', 'TCS')),
    section_code                        TEXT    NOT NULL CHECK (length(trim(section_code)) >= 2),
    table_item_ref                      TEXT    NULL,
    nature_classification               TEXT    NOT NULL CHECK (length(trim(nature_classification)) >= 2),
    effective_from                      TEXT    NOT NULL CHECK (effective_from GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(effective_from) IS effective_from),
    effective_to                        TEXT    NULL CHECK (
                                            effective_to IS NULL
                                            OR (effective_to GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'
                                                AND date(effective_to) IS effective_to)
                                        ),
    payer_eligibility                   TEXT    NOT NULL CHECK (payer_eligibility IN (
                                            'Any', 'SpecifiedAuditTurnover', 'TurnoverAbove10Cr', 'CompanyOrFirm', 'IndividualOrHuf', 'SellerTurnoverAbove10Cr'
                                        )),
    payee_eligibility                   TEXT    NOT NULL CHECK (payee_eligibility IN (
                                            'ResidentAny', 'ResidentIndividualOrHuf', 'ResidentOtherThanIndHuf', 'NonResident', 'Any'
                                        )),
    pan_condition                       TEXT    NOT NULL CHECK (pan_condition IN ('ValidPanFurnished', 'PanMissingOrInoperative')),
    trigger_event_type                  TEXT    NOT NULL CHECK (trigger_event_type IN (
                                            'CreditOrPaymentEarlier', 'PaymentOnly', 'DebitOrReceiptEarlier', 'ReceiptOnly', 'PeriodEndOrPayment'
                                        )),
    threshold_type                      TEXT    NOT NULL CHECK (threshold_type IN (
                                            'None', 'SingleTransaction', 'AnnualAggregate', 'SingleOrAnnualAggregate'
                                        )),
    threshold_aggregation_period        TEXT    NOT NULL CHECK (threshold_aggregation_period IN (
                                            'None', 'PerTransaction', 'FinancialYear'
                                        )),
    single_threshold_money_scaled       INTEGER NOT NULL DEFAULT 0 CHECK (single_threshold_money_scaled >= 0),
    aggregate_threshold_money_scaled    INTEGER NOT NULL DEFAULT 0 CHECK (aggregate_threshold_money_scaled >= 0),
    calculation_base                    TEXT    NOT NULL CHECK (calculation_base IN (
                                            'PreTaxTaxableValue', 'PostTaxInvoiceTotal', 'WholeAdvancePayment', 'ExcessOverThreshold'
                                        )),
    rate_percentage_scaled              INTEGER NOT NULL CHECK (rate_percentage_scaled >= 0),
    surcharge_applicable                INTEGER NOT NULL DEFAULT 0 CHECK (surcharge_applicable IN (0, 1)),
    cess_applicable                     INTEGER NOT NULL DEFAULT 0 CHECK (cess_applicable IN (0, 1)),
    rounding_method                     TEXT    NOT NULL DEFAULT 'NearestRupee' CHECK (rounding_method IN (
                                            'CurrencyDisplayScale', 'NearestRupee', 'Section288BNearestTen', 'FloorRupee', 'CeilingRupee'
                                        )),
    source_url                          TEXT    NOT NULL CHECK (length(trim(source_url)) >= 8),
    source_reference                    TEXT    NOT NULL CHECK (length(trim(source_reference)) >= 3),
    rule_version                        INTEGER NOT NULL DEFAULT 1 CHECK (rule_version >= 1),
    review_status                       TEXT    NOT NULL DEFAULT 'PendingProfessionalReview'
                                        CHECK (review_status IN ('Draft', 'PendingProfessionalReview', 'ApprovedByCA', 'Superseded')),
    reviewed_by                         TEXT    NULL,
    reviewed_at                         TEXT    NULL,
    is_active                           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    created_at                          TEXT    NOT NULL,
    CHECK (effective_to IS NULL OR effective_from <= effective_to),
    CHECK (
        (tax_kind = 'TDS' AND trigger_event_type IN ('CreditOrPaymentEarlier', 'PaymentOnly', 'PeriodEndOrPayment'))
        OR (tax_kind = 'TCS' AND trigger_event_type IN ('DebitOrReceiptEarlier', 'ReceiptOnly'))
    ),
    UNIQUE (rule_code, effective_from, rule_version)
);

CREATE TABLE items (
    item_id                             INTEGER PRIMARY KEY AUTOINCREMENT,
    sku                                 TEXT    NULL UNIQUE,
    item_name                           TEXT    NOT NULL CHECK (length(trim(item_name)) >= 1),
    item_type                           TEXT    NOT NULL CHECK (item_type IN ('Goods', 'Service')),
    category_id                         INTEGER NULL REFERENCES item_categories(category_id),
    hsn_sac_code                        TEXT    NULL,
    base_unit_id                        INTEGER NOT NULL REFERENCES units(unit_id),
    sale_price_money_scaled             INTEGER NOT NULL DEFAULT 0 CHECK (sale_price_money_scaled >= 0),
    sale_tax_inclusive                  INTEGER NOT NULL DEFAULT 0 CHECK (sale_tax_inclusive IN (0, 1)),
    purchase_price_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (purchase_price_money_scaled >= 0),
    purchase_tax_inclusive              INTEGER NOT NULL DEFAULT 0 CHECK (purchase_tax_inclusive IN (0, 1)),
    mrp_money_scaled                    INTEGER NOT NULL DEFAULT 0 CHECK (mrp_money_scaled >= 0),
    tax_calculation_mode                TEXT    NOT NULL DEFAULT 'ActualTax' CHECK (tax_calculation_mode IN ('ActualTax', 'MrpDeemedTax')),
    default_tax_rate_id                 INTEGER NULL REFERENCES tax_rates(tax_rate_id),
    opening_quantity_scaled             INTEGER NOT NULL DEFAULT 0 CHECK (opening_quantity_scaled >= 0),
    opening_unit_cost_money_scaled      INTEGER NOT NULL DEFAULT 0 CHECK (opening_unit_cost_money_scaled >= 0),
    min_stock_quantity_scaled           INTEGER NOT NULL DEFAULT 0 CHECK (min_stock_quantity_scaled >= 0),
    cached_stock_quantity_scaled        INTEGER NOT NULL DEFAULT 0 CHECK (cached_stock_quantity_scaled >= 0),
    is_active                           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    created_at                          TEXT    NOT NULL,
    updated_at                          TEXT    NOT NULL
);

CREATE TABLE item_unit_conversions (
    conversion_id               INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id                     INTEGER NOT NULL REFERENCES items(item_id),
    secondary_unit_id           INTEGER NOT NULL REFERENCES units(unit_id),
    conversion_rate_scaled      INTEGER NOT NULL CHECK (conversion_rate_scaled > 0),
    UNIQUE (item_id, secondary_unit_id)
);

-- ----------------------------------------------------------------------------
-- C. ACCOUNTING MASTER DATA (2 Tables)
-- ----------------------------------------------------------------------------

CREATE TABLE accounts (
    account_id          INTEGER PRIMARY KEY AUTOINCREMENT,
    account_code        TEXT    NOT NULL UNIQUE,
    account_name        TEXT    NOT NULL,
    parent_account_id   INTEGER NULL REFERENCES accounts(account_id),
    account_class       TEXT    NOT NULL CHECK (account_class IN ('Asset', 'Liability', 'Equity', 'Income', 'Expense')),
    account_sub_type    TEXT    NOT NULL,
    normal_side         TEXT    NOT NULL CHECK (normal_side IN ('Debit', 'Credit')),
    is_system           INTEGER NOT NULL DEFAULT 0 CHECK (is_system IN (0, 1)),
    is_active           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    created_at          TEXT    NOT NULL,
    updated_at          TEXT    NOT NULL
);

CREATE TABLE expense_categories (
    expense_category_id INTEGER PRIMARY KEY AUTOINCREMENT,
    category_name       TEXT    NOT NULL UNIQUE,
    account_id          INTEGER NOT NULL REFERENCES accounts(account_id),
    is_direct_expense   INTEGER NOT NULL DEFAULT 0 CHECK (is_direct_expense IN (0, 1)),
    is_active           INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1))
);

-- ----------------------------------------------------------------------------
-- D. TRANSACTIONS & WITHHOLDING EVENT LEDGER (7 Tables)
-- ----------------------------------------------------------------------------

CREATE TABLE vouchers (
    voucher_id                      INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id               INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    voucher_type                    TEXT    NOT NULL CHECK (voucher_type IN ('Sale', 'Purchase', 'SalesReturn', 'PurchaseReturn', 'Expense')),
    voucher_number                  TEXT    NOT NULL,
    voucher_date                    TEXT    NOT NULL CHECK (voucher_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(voucher_date) IS voucher_date),
    due_date                        TEXT    NULL CHECK (
                                        due_date IS NULL
                                        OR (due_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'
                                            AND date(due_date) IS due_date)
                                    ),
    party_id                        INTEGER NULL REFERENCES parties(party_id),
    expense_category_id             INTEGER NULL REFERENCES expense_categories(expense_category_id),
    original_voucher_id             INTEGER NULL REFERENCES vouchers(voucher_id),
    original_voucher_number         TEXT    NULL,
    original_voucher_date           TEXT    NULL CHECK (
                                        original_voucher_date IS NULL
                                        OR (original_voucher_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]'
                                            AND date(original_voucher_date) IS original_voucher_date)
                                    ),
    party_name_snapshot             TEXT    NOT NULL DEFAULT '',
    party_gstin_snapshot            TEXT    NULL,
    place_of_supply_code            TEXT    NOT NULL DEFAULT '',
    is_inter_state                  INTEGER NOT NULL DEFAULT 0 CHECK (is_inter_state IN (0, 1)),
    is_reverse_charge               INTEGER NOT NULL DEFAULT 0 CHECK (is_reverse_charge IN (0, 1)),
    is_tax_inclusive                INTEGER NOT NULL DEFAULT 0 CHECK (is_tax_inclusive IN (0, 1)),
    rounding_policy_json            TEXT    NOT NULL DEFAULT '{}',
    subtotal_money_scaled           INTEGER NOT NULL DEFAULT 0 CHECK (subtotal_money_scaled >= 0),
    discount_total_money_scaled     INTEGER NOT NULL DEFAULT 0 CHECK (discount_total_money_scaled >= 0),
    taxable_total_money_scaled      INTEGER NOT NULL DEFAULT 0 CHECK (taxable_total_money_scaled >= 0),
    cgst_total_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (cgst_total_money_scaled >= 0),
    sgst_total_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (sgst_total_money_scaled >= 0),
    igst_total_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (igst_total_money_scaled >= 0),
    cess_total_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (cess_total_money_scaled >= 0),
    charges_total_money_scaled      INTEGER NOT NULL DEFAULT 0 CHECK (charges_total_money_scaled >= 0),
    round_off_money_scaled          INTEGER NOT NULL DEFAULT 0,
    tds_rule_id                     INTEGER NULL REFERENCES withholding_tax_rules(withholding_rule_id),
    tds_percentage_snapshot_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (tds_percentage_snapshot_scaled >= 0),
    tds_money_scaled                INTEGER NOT NULL DEFAULT 0 CHECK (tds_money_scaled >= 0),
    tcs_rule_id                     INTEGER NULL REFERENCES withholding_tax_rules(withholding_rule_id),
    tcs_percentage_snapshot_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (tcs_percentage_snapshot_scaled >= 0),
    tcs_money_scaled                INTEGER NOT NULL DEFAULT 0 CHECK (tcs_money_scaled >= 0),
    -- Statutory Invoice Gross (for tax invoice printing and GSTR-1 invoice value)
    grand_total_money_scaled        INTEGER NOT NULL DEFAULT 0 CHECK (grand_total_money_scaled >= 0),
    -- Collectible AR / Payable AP settlement basis (net of TDS and excluding RCM GST; 0 for Cash Expense)
    net_party_amount_money_scaled   INTEGER NOT NULL DEFAULT 0 CHECK (net_party_amount_money_scaled >= 0),
    cached_paid_money_scaled        INTEGER NOT NULL DEFAULT 0 CHECK (cached_paid_money_scaled >= 0),
    cached_balance_money_scaled     INTEGER NOT NULL DEFAULT 0 CHECK (cached_balance_money_scaled >= 0),
    cached_payment_status           TEXT    NOT NULL DEFAULT 'Unpaid'
                                    CHECK (cached_payment_status IN ('Unpaid', 'Partial', 'Paid', 'ZeroValue', 'Reversed')),
    status                          TEXT    NOT NULL DEFAULT 'Draft'
                                    CHECK (status IN ('Draft', 'Validated', 'Posted', 'Reversed', 'Cancelled')),
    posted_at                       TEXT    NULL,
    reversed_at                     TEXT    NULL,
    reversal_reason                 TEXT    NULL,
    notes                           TEXT    NOT NULL DEFAULT '',
    created_at                      TEXT    NOT NULL,
    updated_at                      TEXT    NOT NULL,
    CHECK (cached_balance_money_scaled <= net_party_amount_money_scaled),
    UNIQUE (financial_year_id, voucher_type, voucher_number)
);

CREATE TRIGGER trg_vouchers_insert_guard
BEFORE INSERT ON vouchers
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status NOT IN ('Draft', 'Validated')
        THEN RAISE(ABORT, 'DOC_INSERT_DRAFT_ONLY: New vouchers must enter as Draft or Validated before lines are attached and posted.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create voucher in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.voucher_date < start_date OR NEW.voucher_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: voucher_date must fall within the financial year date range.') END;
END;

CREATE TRIGGER trg_vouchers_fy_and_immutability_update
BEFORE UPDATE ON vouchers
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify voucher in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.voucher_date < start_date OR NEW.voucher_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: voucher_date must fall within the financial year date range.') END;
    SELECT CASE WHEN OLD.status IN ('Draft', 'Validated') AND NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'DOC_INVALID_TRANSITION: Draft/Validated voucher cannot transition directly to Reversed.') END;
    SELECT CASE WHEN OLD.status IN ('Reversed', 'Cancelled')
        THEN RAISE(ABORT, 'DOC_IMMUTABLE: Reversed or Cancelled vouchers are permanently immutable.') END;
    SELECT CASE WHEN OLD.status = 'Posted' AND NOT (
        NEW.status IN ('Posted', 'Reversed', 'Cancelled')
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.voucher_type = NEW.voucher_type
        AND OLD.voucher_number = NEW.voucher_number
        AND OLD.voucher_date = NEW.voucher_date
        AND OLD.due_date IS NEW.due_date
        AND OLD.party_id IS NEW.party_id
        AND OLD.expense_category_id IS NEW.expense_category_id
        AND OLD.original_voucher_id IS NEW.original_voucher_id
        AND OLD.original_voucher_number IS NEW.original_voucher_number
        AND OLD.original_voucher_date IS NEW.original_voucher_date
        AND OLD.party_name_snapshot = NEW.party_name_snapshot
        AND OLD.party_gstin_snapshot IS NEW.party_gstin_snapshot
        AND OLD.place_of_supply_code = NEW.place_of_supply_code
        AND OLD.is_inter_state = NEW.is_inter_state
        AND OLD.is_reverse_charge = NEW.is_reverse_charge
        AND OLD.is_tax_inclusive = NEW.is_tax_inclusive
        AND OLD.rounding_policy_json = NEW.rounding_policy_json
        AND OLD.subtotal_money_scaled = NEW.subtotal_money_scaled
        AND OLD.discount_total_money_scaled = NEW.discount_total_money_scaled
        AND OLD.taxable_total_money_scaled = NEW.taxable_total_money_scaled
        AND OLD.cgst_total_money_scaled = NEW.cgst_total_money_scaled
        AND OLD.sgst_total_money_scaled = NEW.sgst_total_money_scaled
        AND OLD.igst_total_money_scaled = NEW.igst_total_money_scaled
        AND OLD.cess_total_money_scaled = NEW.cess_total_money_scaled
        AND OLD.charges_total_money_scaled = NEW.charges_total_money_scaled
        AND OLD.round_off_money_scaled = NEW.round_off_money_scaled
        AND OLD.tds_rule_id IS NEW.tds_rule_id
        AND OLD.tds_percentage_snapshot_scaled = NEW.tds_percentage_snapshot_scaled
        AND OLD.tds_money_scaled = NEW.tds_money_scaled
        AND OLD.tcs_rule_id IS NEW.tcs_rule_id
        AND OLD.tcs_percentage_snapshot_scaled = NEW.tcs_percentage_snapshot_scaled
        AND OLD.tcs_money_scaled = NEW.tcs_money_scaled
        AND OLD.grand_total_money_scaled = NEW.grand_total_money_scaled
        AND OLD.net_party_amount_money_scaled = NEW.net_party_amount_money_scaled
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'DOC_IMMUTABLE: Posted voucher core fields cannot be edited; use controlled reversal.') END;
END;

CREATE TRIGGER trg_vouchers_no_delete_posted
BEFORE DELETE ON vouchers
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed', 'Cancelled')
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Posted, Reversed, or Cancelled vouchers cannot be deleted.');
END;

CREATE TABLE voucher_lines (
    voucher_line_id                 INTEGER PRIMARY KEY AUTOINCREMENT,
    voucher_id                      INTEGER NOT NULL REFERENCES vouchers(voucher_id) ON DELETE CASCADE,
    line_no                         INTEGER NOT NULL CHECK (line_no >= 1),
    item_id                         INTEGER NULL REFERENCES items(item_id),
    original_voucher_line_id        INTEGER NULL REFERENCES voucher_lines(voucher_line_id),
    description_snapshot            TEXT    NOT NULL,
    hsn_sac_snapshot                TEXT    NULL,
    unit_id                         INTEGER NULL REFERENCES units(unit_id),
    unit_code_snapshot              TEXT    NOT NULL DEFAULT '',
    unit_conversion_scaled          INTEGER NOT NULL DEFAULT 10000 CHECK (unit_conversion_scaled > 0),
    quantity_scaled                 INTEGER NOT NULL CHECK (quantity_scaled > 0),
    free_quantity_scaled            INTEGER NOT NULL DEFAULT 0 CHECK (free_quantity_scaled >= 0),
    unit_price_money_scaled         INTEGER NOT NULL CHECK (unit_price_money_scaled >= 0),
    mrp_money_scaled                INTEGER NOT NULL DEFAULT 0 CHECK (mrp_money_scaled >= 0),
    tax_calculation_mode            TEXT    NOT NULL DEFAULT 'ActualTax' CHECK (tax_calculation_mode IN ('ActualTax', 'MrpDeemedTax')),
    discount_percentage_scaled      INTEGER NOT NULL DEFAULT 0 CHECK (discount_percentage_scaled >= 0),
    discount_money_scaled           INTEGER NOT NULL DEFAULT 0 CHECK (discount_money_scaled >= 0),
    taxable_money_scaled            INTEGER NOT NULL DEFAULT 0 CHECK (taxable_money_scaled >= 0),
    tax_rate_id                     INTEGER NULL REFERENCES tax_rates(tax_rate_id),
    tax_type_snapshot               TEXT    NOT NULL DEFAULT 'GST' CHECK (tax_type_snapshot IN ('GST', 'ZeroRated', 'NilRated', 'Exempt', 'NonGst')),
    gst_percentage_snapshot_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (gst_percentage_snapshot_scaled >= 0),
    cess_percentage_snapshot_scaled INTEGER NOT NULL DEFAULT 0 CHECK (cess_percentage_snapshot_scaled >= 0),
    cgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cgst_money_scaled >= 0),
    sgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (sgst_money_scaled >= 0),
    igst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (igst_money_scaled >= 0),
    cess_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cess_money_scaled >= 0),
    additional_cess_money_scaled    INTEGER NOT NULL DEFAULT 0 CHECK (additional_cess_money_scaled >= 0),
    itc_eligibility                 TEXT    NOT NULL DEFAULT 'EligibleInputs'
                                    CHECK (itc_eligibility IN ('NotApplicable', 'EligibleInputs', 'EligibleServices', 'EligibleCapitalGoods', 'Ineligible17_5', 'IneligibleOther')),
    line_total_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (line_total_money_scaled >= 0),
    UNIQUE (voucher_id, line_no)
);

CREATE TRIGGER trg_voucher_lines_immutable_posted_insert
BEFORE INSERT ON voucher_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = NEW.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot add lines to a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_lines_immutable_posted_update
BEFORE UPDATE ON voucher_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot modify lines of a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_lines_immutable_posted_delete
BEFORE DELETE ON voucher_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot delete lines of a posted/reversed voucher.');
END;

CREATE TABLE voucher_charges (
    voucher_charge_id               INTEGER PRIMARY KEY AUTOINCREMENT,
    voucher_id                      INTEGER NOT NULL REFERENCES vouchers(voucher_id) ON DELETE CASCADE,
    charge_name                     TEXT    NOT NULL,
    sac_code_snapshot               TEXT    NULL,
    cost_treatment                  TEXT    NOT NULL DEFAULT 'Expense'
                                    CHECK (cost_treatment IN ('CapitalizeToInventory', 'Expense', 'Revenue')),
    taxable_money_scaled            INTEGER NOT NULL DEFAULT 0 CHECK (taxable_money_scaled >= 0),
    tax_rate_id                     INTEGER NULL REFERENCES tax_rates(tax_rate_id),
    gst_percentage_snapshot_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (gst_percentage_snapshot_scaled >= 0),
    cgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cgst_money_scaled >= 0),
    sgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (sgst_money_scaled >= 0),
    igst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (igst_money_scaled >= 0),
    cess_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cess_money_scaled >= 0),
    itc_eligibility                 TEXT    NOT NULL DEFAULT 'EligibleServices'
                                    CHECK (itc_eligibility IN ('NotApplicable', 'EligibleInputs', 'EligibleServices', 'EligibleCapitalGoods', 'Ineligible17_5', 'IneligibleOther')),
    total_money_scaled              INTEGER NOT NULL DEFAULT 0 CHECK (total_money_scaled >= 0)
);

CREATE TRIGGER trg_voucher_charges_immutable_posted_insert
BEFORE INSERT ON voucher_charges
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = NEW.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot add charges to a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_charges_immutable_posted_update
BEFORE UPDATE ON voucher_charges
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot modify charges of a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_charges_immutable_posted_delete
BEFORE DELETE ON voucher_charges
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot delete charges of a posted/reversed voucher.');
END;

CREATE TABLE voucher_tax_breakups (
    tax_breakup_id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    voucher_id                      INTEGER NOT NULL REFERENCES vouchers(voucher_id) ON DELETE CASCADE,
    tax_type                        TEXT    NOT NULL CHECK (tax_type IN ('GST', 'ZeroRated', 'NilRated', 'Exempt', 'NonGst')),
    gst_percentage_scaled           INTEGER NOT NULL DEFAULT 0 CHECK (gst_percentage_scaled >= 0),
    cess_percentage_scaled          INTEGER NOT NULL DEFAULT 0 CHECK (cess_percentage_scaled >= 0),
    supply_classification           TEXT    NOT NULL CHECK (supply_classification IN ('IntraState', 'InterState')),
    itc_eligibility                 TEXT    NOT NULL
                                    CHECK (itc_eligibility IN ('NotApplicable', 'EligibleInputs', 'EligibleServices', 'EligibleCapitalGoods', 'Ineligible17_5', 'IneligibleOther')),
    taxable_money_scaled            INTEGER NOT NULL DEFAULT 0 CHECK (taxable_money_scaled >= 0),
    cgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cgst_money_scaled >= 0),
    sgst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (sgst_money_scaled >= 0),
    igst_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (igst_money_scaled >= 0),
    cess_money_scaled               INTEGER NOT NULL DEFAULT 0 CHECK (cess_money_scaled >= 0),
    UNIQUE (voucher_id, tax_type, gst_percentage_scaled, cess_percentage_scaled, supply_classification, itc_eligibility)
);

CREATE TRIGGER trg_voucher_tax_breakups_immutable_posted_insert
BEFORE INSERT ON voucher_tax_breakups
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = NEW.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot add tax breakups to a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_tax_breakups_immutable_posted_update
BEFORE UPDATE ON voucher_tax_breakups
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot modify tax breakups of a posted/reversed voucher.');
END;

CREATE TRIGGER trg_voucher_tax_breakups_immutable_posted_delete
BEFORE DELETE ON voucher_tax_breakups
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM vouchers WHERE voucher_id = OLD.voucher_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot delete tax breakups of a posted/reversed voucher.');
END;

CREATE TABLE payments (
    payment_id                      INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id               INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    payment_type                    TEXT    NOT NULL CHECK (payment_type IN ('Receipt', 'Payment')),
    payment_number                  TEXT    NOT NULL,
    payment_date                    TEXT    NOT NULL CHECK (payment_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(payment_date) IS payment_date),
    party_id                        INTEGER NOT NULL REFERENCES parties(party_id),
    account_id                      INTEGER NULL REFERENCES accounts(account_id),
    -- Cheque mode & lifecycle excluded from v1 per ADR-001 PO-1; SettlementAdjustment added per DEC-P9-05 Option A
    payment_mode                    TEXT    NOT NULL CHECK (payment_mode IN ('Cash', 'BankTransfer', 'UPI', 'Card', 'SettlementAdjustment')),
    reference_number                TEXT    NULL,
    amount_money_scaled             INTEGER NOT NULL CHECK (amount_money_scaled >= 0),
    discount_money_scaled           INTEGER NOT NULL DEFAULT 0 CHECK (discount_money_scaled >= 0),
    write_off_money_scaled          INTEGER NOT NULL DEFAULT 0 CHECK (write_off_money_scaled >= 0),
    withholding_tax_money_scaled    INTEGER NOT NULL DEFAULT 0 CHECK (withholding_tax_money_scaled >= 0),
    cached_unallocated_money_scaled INTEGER NOT NULL DEFAULT 0 CHECK (cached_unallocated_money_scaled >= 0),
    status                          TEXT    NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Validated', 'Posted', 'Reversed', 'Cancelled')),
    posted_at                       TEXT    NULL,
    notes                           TEXT    NOT NULL DEFAULT '',
    created_at                      TEXT    NOT NULL,
    updated_at                      TEXT    NOT NULL,
    CHECK (amount_money_scaled + discount_money_scaled + write_off_money_scaled > 0),
    CHECK (
        (amount_money_scaled > 0 AND account_id IS NOT NULL AND payment_mode IN ('Cash', 'BankTransfer', 'UPI', 'Card'))
        OR (amount_money_scaled = 0 AND account_id IS NULL AND payment_mode = 'SettlementAdjustment')
    ),
    CHECK (amount_money_scaled > 0 OR (cached_unallocated_money_scaled = 0 AND withholding_tax_money_scaled = 0)),
    UNIQUE (financial_year_id, payment_type, payment_number)
);

CREATE TRIGGER trg_payments_insert_guard
BEFORE INSERT ON payments
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status NOT IN ('Draft', 'Validated')
        THEN RAISE(ABORT, 'DOC_INSERT_DRAFT_ONLY: New payments must enter as Draft or Validated before posting.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create payment in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.payment_date < start_date OR NEW.payment_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: payment_date must fall within the financial year date range.') END;
END;

CREATE TRIGGER trg_payments_fy_and_immutability_update
BEFORE UPDATE ON payments
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify payment in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.payment_date < start_date OR NEW.payment_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: payment_date must fall within the financial year date range.') END;
    SELECT CASE WHEN OLD.status IN ('Draft', 'Validated') AND NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'DOC_INVALID_TRANSITION: Draft/Validated payment cannot transition directly to Reversed.') END;
    SELECT CASE WHEN OLD.status IN ('Reversed', 'Cancelled')
        THEN RAISE(ABORT, 'DOC_IMMUTABLE: Reversed or Cancelled payments are permanently immutable.') END;
    SELECT CASE WHEN OLD.status = 'Posted' AND NOT (
        NEW.status IN ('Posted', 'Reversed', 'Cancelled')
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.payment_type = NEW.payment_type
        AND OLD.payment_number = NEW.payment_number
        AND OLD.payment_date = NEW.payment_date
        AND OLD.party_id = NEW.party_id
        AND OLD.account_id IS NEW.account_id
        AND OLD.payment_mode = NEW.payment_mode
        AND OLD.reference_number IS NEW.reference_number
        AND OLD.amount_money_scaled = NEW.amount_money_scaled
        AND OLD.discount_money_scaled = NEW.discount_money_scaled
        AND OLD.write_off_money_scaled = NEW.write_off_money_scaled
        AND OLD.withholding_tax_money_scaled = NEW.withholding_tax_money_scaled
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'DOC_IMMUTABLE: Posted payment core fields cannot be edited; use controlled reversal.') END;
END;

CREATE TRIGGER trg_payments_no_delete_posted
BEFORE DELETE ON payments
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed', 'Cancelled')
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Posted, Reversed, or Cancelled payments cannot be deleted.');
END;

CREATE TABLE payment_allocations (
    allocation_id               INTEGER PRIMARY KEY AUTOINCREMENT,
    payment_id                  INTEGER NOT NULL REFERENCES payments(payment_id),
    voucher_id                  INTEGER NOT NULL REFERENCES vouchers(voucher_id),
    allocated_money_scaled      INTEGER NOT NULL CHECK (allocated_money_scaled >= 0),
    discount_money_scaled       INTEGER NOT NULL DEFAULT 0 CHECK (discount_money_scaled >= 0),
    write_off_money_scaled      INTEGER NOT NULL DEFAULT 0 CHECK (write_off_money_scaled >= 0),
    allocation_date             TEXT    NOT NULL CHECK (allocation_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(allocation_date) IS allocation_date),
    is_reversed                 INTEGER NOT NULL DEFAULT 0 CHECK (is_reversed IN (0, 1)),
    reversed_at                 TEXT    NULL,
    created_at                  TEXT    NOT NULL,
    CHECK (allocated_money_scaled + discount_money_scaled + write_off_money_scaled > 0)
);

CREATE TRIGGER trg_payment_allocations_insert_guard
BEFORE INSERT ON payment_allocations
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1 FROM payments
        WHERE payment_id = NEW.payment_id AND status IN ('Draft', 'Validated', 'Posted')
    ) THEN RAISE(ABORT, 'ALLOC_INVALID_PAYMENT: Allocations require an existing Draft, Validated, or Posted parent payment.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM payments
        WHERE payment_id = NEW.payment_id AND amount_money_scaled = 0
    ) AND NOT (
        NEW.allocated_money_scaled = 0
        AND (NEW.discount_money_scaled + NEW.write_off_money_scaled) > 0
    ) THEN RAISE(ABORT, 'ALLOC_ZERO_CASH_PAYMENT: Zero-cash SettlementAdjustment allocations must have allocated_money_scaled = 0 and positive discount or write-off.') END;
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1 FROM vouchers
        WHERE voucher_id = NEW.voucher_id AND status = 'Posted' AND net_party_amount_money_scaled > 0
    ) THEN RAISE(ABORT, 'ALLOC_INVALID_VOUCHER: Allocations may only target Posted vouchers with positive net_party_amount_money_scaled.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM payments p
        JOIN financial_years fy ON fy.financial_year_id = p.financial_year_id
        WHERE p.payment_id = NEW.payment_id AND fy.status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot allocate payment inside a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM vouchers v
        JOIN financial_years fy ON fy.financial_year_id = v.financial_year_id
        WHERE v.voucher_id = NEW.voucher_id AND fy.status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot allocate against voucher inside a locked financial year.') END;
END;

CREATE TRIGGER trg_payment_allocations_immutable_update
BEFORE UPDATE ON payment_allocations
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM payments p
        JOIN financial_years fy ON fy.financial_year_id = p.financial_year_id
        WHERE p.payment_id = OLD.payment_id AND fy.status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify payment allocation inside a locked financial year.') END;
    SELECT CASE WHEN NOT (
        OLD.is_reversed = 0 AND NEW.is_reversed = 1
        AND OLD.payment_id = NEW.payment_id
        AND OLD.voucher_id = NEW.voucher_id
        AND OLD.allocated_money_scaled = NEW.allocated_money_scaled
        AND OLD.discount_money_scaled = NEW.discount_money_scaled
        AND OLD.write_off_money_scaled = NEW.write_off_money_scaled
        AND OLD.allocation_date = NEW.allocation_date
        AND OLD.created_at = NEW.created_at
    ) THEN RAISE(ABORT, 'DOC_IMMUTABLE: payment_allocations can only transition is_reversed 0->1 with all financial fields unchanged.') END;
END;

CREATE TRIGGER trg_payment_allocations_no_delete
BEFORE DELETE ON payment_allocations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: payment_allocations cannot be deleted; mark is_reversed = 1 instead.');
END;

-- ----------------------------------------------------------------------------
-- E. INVENTORY & FIFO LAYERS (3 Tables — Hardened DB-02)
-- ----------------------------------------------------------------------------

CREATE TABLE stock_movements (
    movement_id                 INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id           INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    item_id                     INTEGER NOT NULL REFERENCES items(item_id),
    movement_date               TEXT    NOT NULL CHECK (movement_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(movement_date) IS movement_date),
    movement_type               TEXT    NOT NULL
                                CHECK (movement_type IN (
                                    'Opening', 'Purchase', 'Sale', 'SalesReturn',
                                    'PurchaseReturn', 'AdjustmentAdd', 'AdjustmentReduce', 'Reversal'
                                )),
    source_type                 TEXT    NOT NULL CHECK (source_type IN ('ItemOpening', 'Voucher', 'StockAdjustment', 'Reversal')),
    source_id                   INTEGER NOT NULL,
    source_line_id              INTEGER NULL,
    quantity_delta_scaled       INTEGER NOT NULL CHECK (quantity_delta_scaled <> 0),
    unit_cost_money_scaled      INTEGER NOT NULL CHECK (unit_cost_money_scaled >= 0),
    total_cost_money_scaled     INTEGER NOT NULL,
    is_reversed                 INTEGER NOT NULL DEFAULT 0 CHECK (is_reversed IN (0, 1)),
    notes                       TEXT    NOT NULL DEFAULT '',
    created_at                  TEXT    NOT NULL
);

CREATE TRIGGER trg_stock_movements_fy_guard_insert
BEFORE INSERT ON stock_movements
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot record stock movement in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.movement_date < start_date OR NEW.movement_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: movement_date must fall within the financial year date range.') END;
END;

CREATE TRIGGER trg_stock_movements_immutable_update
BEFORE UPDATE ON stock_movements
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify stock movement in a locked financial year.') END;
    SELECT CASE WHEN NOT (
        OLD.is_reversed = 0 AND NEW.is_reversed = 1
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.item_id = NEW.item_id
        AND OLD.movement_date = NEW.movement_date
        AND OLD.movement_type = NEW.movement_type
        AND OLD.source_type = NEW.source_type
        AND OLD.source_id = NEW.source_id
        AND OLD.source_line_id IS NEW.source_line_id
        AND OLD.quantity_delta_scaled = NEW.quantity_delta_scaled
        AND OLD.unit_cost_money_scaled = NEW.unit_cost_money_scaled
        AND OLD.total_cost_money_scaled = NEW.total_cost_money_scaled
        AND OLD.created_at = NEW.created_at
    ) THEN RAISE(ABORT, 'STOCK_IMMUTABLE: stock_movements cannot be edited after posting.') END;
END;

CREATE TRIGGER trg_stock_movements_no_delete
BEFORE DELETE ON stock_movements
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'STOCK_IMMUTABLE: stock_movements cannot be deleted after posting.');
END;

CREATE TABLE stock_lots (
    stock_lot_id                INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id                     INTEGER NOT NULL REFERENCES items(item_id),
    source_movement_id          INTEGER NOT NULL UNIQUE REFERENCES stock_movements(movement_id),
    original_quantity_scaled    INTEGER NOT NULL CHECK (original_quantity_scaled > 0),
    remaining_quantity_scaled   INTEGER NOT NULL CHECK (remaining_quantity_scaled >= 0),
    unit_cost_money_scaled      INTEGER NOT NULL CHECK (unit_cost_money_scaled >= 0),
    received_at                 TEXT    NOT NULL CHECK (received_at GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(received_at) IS received_at),
    created_at                  TEXT    NOT NULL,
    CHECK (remaining_quantity_scaled <= original_quantity_scaled)
);

CREATE TABLE stock_lot_allocations (
    lot_allocation_id           INTEGER PRIMARY KEY AUTOINCREMENT,
    stock_lot_id                INTEGER NOT NULL REFERENCES stock_lots(stock_lot_id),
    movement_id                 INTEGER NOT NULL REFERENCES stock_movements(movement_id),
    allocation_kind             TEXT    NOT NULL
                                CHECK (allocation_kind IN (
                                    'Consumption',
                                    'SalesReturnRestore',
                                    'PurchaseReturnReverse',
                                    'AdjustmentReduce',
                                    'ReversalRestore',
                                    'ReversalConsume'
                                )),
    quantity_scaled             INTEGER NOT NULL CHECK (quantity_scaled > 0),
    unit_cost_money_scaled      INTEGER NOT NULL CHECK (unit_cost_money_scaled >= 0),
    total_cost_money_scaled     INTEGER NOT NULL CHECK (total_cost_money_scaled >= 0),
    reference_allocation_id     INTEGER NULL REFERENCES stock_lot_allocations(lot_allocation_id),
    created_at                  TEXT    NOT NULL
);

-- DB-02: Validate new stock_lots against their inbound source movement and FY lock
CREATE TRIGGER trg_stock_lots_insert_guard
BEFORE INSERT ON stock_lots
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.remaining_quantity_scaled <> NEW.original_quantity_scaled
        THEN RAISE(ABORT, 'STOCK_LOT_INIT_MISMATCH: New stock_lot must start with remaining_quantity_scaled equal to original_quantity_scaled.') END;
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1 FROM stock_movements sm
        WHERE sm.movement_id = NEW.source_movement_id
          AND sm.item_id = NEW.item_id
          AND sm.movement_type IN ('Opening', 'Purchase', 'AdjustmentAdd', 'SalesReturn')
          AND sm.quantity_delta_scaled = NEW.original_quantity_scaled
          AND sm.unit_cost_money_scaled = NEW.unit_cost_money_scaled
          AND sm.movement_date = NEW.received_at
          AND sm.is_reversed = 0
    ) THEN RAISE(ABORT, 'STOCK_LOT_INVALID_SOURCE: stock_lot must match an active inbound stock_movements row (item, qty, cost, date).') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM stock_movements sm
        JOIN financial_years fy ON fy.financial_year_id = sm.financial_year_id
        WHERE sm.movement_id = NEW.source_movement_id AND fy.status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create stock_lot from a movement in a locked financial year.') END;
END;

-- DB-02: Freeze ALL immutable lot identity fields AND require remaining_quantity_scaled
-- to equal exact algebraic reconciliation against stock_lot_allocations!
-- (Allows legitimate cross-FY consumption of carryover lots from prior locked FYs,
--  because FY locking is enforced on the NEW movement/allocation row!)
CREATE TRIGGER trg_stock_lots_immutable_update
BEFORE UPDATE ON stock_lots
FOR EACH ROW
BEGIN
    SELECT CASE WHEN
        OLD.stock_lot_id <> NEW.stock_lot_id
        OR OLD.item_id <> NEW.item_id
        OR OLD.source_movement_id <> NEW.source_movement_id
        OR OLD.original_quantity_scaled <> NEW.original_quantity_scaled
        OR OLD.unit_cost_money_scaled <> NEW.unit_cost_money_scaled
        OR OLD.received_at <> NEW.received_at
        OR OLD.created_at <> NEW.created_at
    THEN RAISE(ABORT, 'STOCK_LOT_IMMUTABLE: stock_lots identity fields (item, source_movement, original_qty, unit_cost, received_at, created_at) cannot be modified.') END;

    SELECT CASE WHEN NEW.remaining_quantity_scaled <> (
        OLD.original_quantity_scaled
        - COALESCE((SELECT SUM(quantity_scaled) FROM stock_lot_allocations
                    WHERE stock_lot_id = OLD.stock_lot_id
                      AND allocation_kind IN ('Consumption', 'PurchaseReturnReverse', 'AdjustmentReduce', 'ReversalConsume')), 0)
        + COALESCE((SELECT SUM(quantity_scaled) FROM stock_lot_allocations
                    WHERE stock_lot_id = OLD.stock_lot_id
                      AND allocation_kind IN ('SalesReturnRestore', 'ReversalRestore')), 0)
    ) THEN RAISE(ABORT, 'STOCK_LOT_ALLOCATION_MISMATCH: remaining_quantity_scaled must exactly match original_quantity_scaled reconciled against stock_lot_allocations.') END;
END;

CREATE TRIGGER trg_stock_lots_no_delete
BEFORE DELETE ON stock_lots
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'STOCK_IMMUTABLE: stock_lots rows cannot be deleted.');
END;

-- DB-02: Guard stock_lot_allocations inserts (FY lock, item/cost match, over-consumption,
-- deterministic return reference & cumulative return cap accounting for reversed returns!)
CREATE TRIGGER trg_stock_lot_allocations_insert_guard
BEFORE INSERT ON stock_lot_allocations
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM stock_movements sm
        JOIN financial_years fy ON fy.financial_year_id = sm.financial_year_id
        WHERE sm.movement_id = NEW.movement_id AND fy.status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot insert stock_lot_allocations in a locked financial year.') END;

    SELECT CASE WHEN NOT EXISTS (
        SELECT 1 FROM stock_lots sl
        JOIN stock_movements sm ON sm.movement_id = NEW.movement_id
        WHERE sl.stock_lot_id = NEW.stock_lot_id AND sl.item_id = sm.item_id
    ) THEN RAISE(ABORT, 'STOCK_ALLOC_ITEM_MISMATCH: Allocation lot item_id must match movement item_id.') END;

    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM stock_lots sl
        WHERE sl.stock_lot_id = NEW.stock_lot_id AND sl.unit_cost_money_scaled <> NEW.unit_cost_money_scaled
    ) THEN RAISE(ABORT, 'STOCK_ALLOC_COST_MISMATCH: Allocation unit_cost_money_scaled must match parent stock_lot unit cost.') END;

    -- Deducting allocations cannot exceed current lot remaining quantity
    SELECT CASE WHEN NEW.allocation_kind IN ('Consumption', 'PurchaseReturnReverse', 'AdjustmentReduce', 'ReversalConsume')
                AND NEW.quantity_scaled > (SELECT remaining_quantity_scaled FROM stock_lots WHERE stock_lot_id = NEW.stock_lot_id)
        THEN RAISE(ABORT, 'STOCK_OVER_CONSUMPTION: Outbound or purchase-return allocation exceeds lot remaining_quantity_scaled.') END;

    -- Restoring allocations cannot cause lot remaining_quantity_scaled to exceed original_quantity_scaled
    SELECT CASE WHEN NEW.allocation_kind IN ('SalesReturnRestore', 'ReversalRestore')
                AND ((SELECT remaining_quantity_scaled FROM stock_lots WHERE stock_lot_id = NEW.stock_lot_id) + NEW.quantity_scaled)
                    > (SELECT original_quantity_scaled FROM stock_lots WHERE stock_lot_id = NEW.stock_lot_id)
        THEN RAISE(ABORT, 'STOCK_OVER_RESTORATION: Restoration exceeds stock_lot original_quantity_scaled.') END;

    -- Linked SalesReturnRestore MUST reference an existing Consumption row on the same lot
    -- and net cumulative restores (minus any reversed returns) cannot exceed original consumed quantity
    SELECT CASE WHEN NEW.allocation_kind = 'SalesReturnRestore' AND NOT EXISTS (
        SELECT 1 FROM stock_lot_allocations orig
        WHERE orig.lot_allocation_id = NEW.reference_allocation_id
          AND orig.stock_lot_id = NEW.stock_lot_id
          AND orig.allocation_kind = 'Consumption'
    ) THEN RAISE(ABORT, 'STOCK_RETURN_INVALID_REF: SalesReturnRestore must reference a Consumption allocation on the same stock_lot.') END;

    SELECT CASE WHEN NEW.allocation_kind = 'SalesReturnRestore' AND (
        COALESCE((SELECT SUM(quantity_scaled) FROM stock_lot_allocations
                  WHERE reference_allocation_id = NEW.reference_allocation_id
                    AND allocation_kind IN ('SalesReturnRestore', 'ReversalRestore')), 0)
        - COALESCE((SELECT SUM(rc.quantity_scaled) FROM stock_lot_allocations rc
                    JOIN stock_lot_allocations sr ON sr.lot_allocation_id = rc.reference_allocation_id
                    WHERE rc.allocation_kind = 'ReversalConsume'
                      AND sr.reference_allocation_id = NEW.reference_allocation_id), 0)
        + NEW.quantity_scaled
    ) > (SELECT quantity_scaled FROM stock_lot_allocations WHERE lot_allocation_id = NEW.reference_allocation_id)
        THEN RAISE(ABORT, 'STOCK_RETURN_EXCEEDS_CONSUMED: Cumulative net sales return quantity exceeds referenced sale allocation.') END;
END;

CREATE TRIGGER trg_stock_lot_allocations_no_update
BEFORE UPDATE ON stock_lot_allocations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'STOCK_IMMUTABLE: stock_lot_allocations are append-only and cannot be updated.');
END;

CREATE TRIGGER trg_stock_lot_allocations_no_delete
BEFORE DELETE ON stock_lot_allocations
FOR EACH ROW
BEGIN
    SELECT RAISE(ABORT, 'STOCK_IMMUTABLE: stock_lot_allocations are append-only and cannot be deleted.');
END;

-- ----------------------------------------------------------------------------
-- F. FINANCIAL GENERAL LEDGER (2 Tables)
-- ----------------------------------------------------------------------------

CREATE TABLE journal_entries (
    journal_entry_id            INTEGER PRIMARY KEY AUTOINCREMENT,
    entry_number                TEXT    NOT NULL,
    financial_year_id           INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    entry_date                  TEXT    NOT NULL CHECK (entry_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(entry_date) IS entry_date),
    source_type                 TEXT    NOT NULL
                                CHECK (source_type IN (
                                    'OpeningBalance', 'Voucher', 'Payment', 'BankTransfer',
                                    'StockAdjustment', 'WithholdingEvent', 'ManualJournal', 'Reversal'
                                )),
    source_id                   INTEGER NULL,
    -- ChequeClear / ChequeBounce excluded from v1 per ADR-001 PO-1
    posting_action              TEXT    NOT NULL DEFAULT 'Post'
                                CHECK (posting_action IN ('Post', 'Reverse')),
    posting_key                 TEXT    NOT NULL UNIQUE,
    reversed_entry_id           INTEGER NULL REFERENCES journal_entries(journal_entry_id),
    status                      TEXT    NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Posted', 'Reversed')),
    narration                   TEXT    NOT NULL DEFAULT '',
    created_at                  TEXT    NOT NULL,
    posted_at                   TEXT    NULL,
    UNIQUE (financial_year_id, entry_number),
    CHECK (
        (source_type = 'ManualJournal' AND source_id IS NULL)
        OR (source_type <> 'ManualJournal' AND source_id IS NOT NULL)
    )
);

CREATE UNIQUE INDEX uq_journal_entries_source_action
    ON journal_entries (source_type, source_id, posting_action)
    WHERE source_id IS NOT NULL;

CREATE TABLE journal_lines (
    journal_line_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    journal_entry_id            INTEGER NOT NULL REFERENCES journal_entries(journal_entry_id),
    account_id                  INTEGER NOT NULL REFERENCES accounts(account_id),
    party_id                    INTEGER NULL REFERENCES parties(party_id),
    debit_money_scaled          INTEGER NOT NULL DEFAULT 0 CHECK (debit_money_scaled >= 0),
    credit_money_scaled         INTEGER NOT NULL DEFAULT 0 CHECK (credit_money_scaled >= 0),
    narration                   TEXT    NOT NULL DEFAULT '',
    CHECK (
        (debit_money_scaled > 0 AND credit_money_scaled = 0)
        OR (credit_money_scaled > 0 AND debit_money_scaled = 0)
    )
);

CREATE TRIGGER trg_journal_entries_insert_guard
BEFORE INSERT ON journal_entries
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status <> 'Draft'
        THEN RAISE(ABORT, 'JRN_INSERT_DRAFT_ONLY: New journal entries must be inserted as Draft and posted after lines are added.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create journal entry in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.entry_date < start_date OR NEW.entry_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: Journal entry_date must fall within the inclusive financial year date range.') END;
END;

CREATE TRIGGER trg_journal_entries_draft_update_guard
BEFORE UPDATE ON journal_entries
FOR EACH ROW
WHEN OLD.status = 'Draft'
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot update or post journal entry in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.entry_date < start_date OR NEW.entry_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: Journal entry_date must fall within the inclusive financial year date range.') END;
    SELECT CASE WHEN NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'JRN_INVALID_TRANSITION: Draft journal cannot transition directly to Reversed.') END;
    SELECT CASE WHEN NEW.status = 'Posted' AND (
        SELECT COUNT(*) FROM journal_lines WHERE journal_entry_id = NEW.journal_entry_id
    ) < 2 THEN RAISE(ABORT, 'JRN_MIN_LINES: Posted journal entry must have at least 2 lines.') END;
    SELECT CASE WHEN NEW.status = 'Posted' AND (
        SELECT COALESCE(SUM(debit_money_scaled), 0) - COALESCE(SUM(credit_money_scaled), 0)
        FROM journal_lines WHERE journal_entry_id = NEW.journal_entry_id
    ) <> 0 THEN RAISE(ABORT, 'JRN_UNBALANCED: Total debits must equal total credits before posting.') END;
END;

CREATE TRIGGER trg_journal_entries_immutable_update
BEFORE UPDATE ON journal_entries
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed')
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = OLD.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot reverse or modify journal entry inside a locked financial year.') END;
    SELECT CASE WHEN NOT (
        OLD.status = 'Posted' AND NEW.status = 'Reversed'
        AND OLD.entry_number = NEW.entry_number
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.entry_date = NEW.entry_date
        AND OLD.source_type = NEW.source_type
        AND OLD.source_id IS NEW.source_id
        AND OLD.posting_action = NEW.posting_action
        AND OLD.posting_key = NEW.posting_key
        AND OLD.reversed_entry_id IS NEW.reversed_entry_id
        AND OLD.narration = NEW.narration
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'JRN_IMMUTABLE: Posted journal entries cannot be edited; only Posted->Reversed is permitted with all other fields unchanged.') END;
END;

CREATE TRIGGER trg_journal_entries_no_delete
BEFORE DELETE ON journal_entries
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed')
BEGIN
    SELECT RAISE(ABORT, 'JRN_IMMUTABLE: Posted or Reversed journal entries cannot be deleted.');
END;

CREATE TRIGGER trg_journal_lines_no_mutate_posted_insert
BEFORE INSERT ON journal_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM journal_entries WHERE journal_entry_id = NEW.journal_entry_id AND status IN ('Posted', 'Reversed'))
BEGIN
    SELECT RAISE(ABORT, 'JRN_IMMUTABLE: Cannot add lines to a posted/reversed journal entry.');
END;

CREATE TRIGGER trg_journal_lines_no_mutate_posted_update
BEFORE UPDATE ON journal_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM journal_entries WHERE journal_entry_id = OLD.journal_entry_id AND status IN ('Posted', 'Reversed'))
BEGIN
    SELECT RAISE(ABORT, 'JRN_IMMUTABLE: Cannot update lines of a posted/reversed journal entry.');
END;

CREATE TRIGGER trg_journal_lines_no_mutate_posted_delete
BEFORE DELETE ON journal_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM journal_entries WHERE journal_entry_id = OLD.journal_entry_id AND status IN ('Posted', 'Reversed'))
BEGIN
    SELECT RAISE(ABORT, 'JRN_IMMUTABLE: Cannot delete lines of a posted/reversed journal entry.');
END;

-- ----------------------------------------------------------------------------
-- D2. STATUTORY WITHHOLDING EVENT LEDGER (TAX-01 — Linked to GL & Rules)
-- ----------------------------------------------------------------------------

CREATE TABLE withholding_events (
    withholding_event_id                 INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id                    INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    party_id                             INTEGER NOT NULL REFERENCES parties(party_id),
    tax_kind                             TEXT    NOT NULL CHECK (tax_kind IN ('TDS', 'TCS')),
    event_kind                           TEXT    NOT NULL CHECK (event_kind IN ('Recognition', 'Adjustment', 'Reversal')),
    source_event_kind                    TEXT    NOT NULL CHECK (source_event_kind IN (
                                             'VoucherCredit', 'VoucherDebit', 'AdvancePayment', 'AdvanceReceipt',
                                             'PartialPayment', 'PartialReceipt', 'Reversal', 'Adjustment'
                                         )),
    voucher_id                           INTEGER NULL REFERENCES vouchers(voucher_id),
    payment_id                           INTEGER NULL REFERENCES payments(payment_id),
    -- TAX-04: Links payment-triggered withholding to the exact invoice allocation when one payment spans multiple invoices/rules
    payment_allocation_id                INTEGER NULL REFERENCES payment_allocations(allocation_id),
    -- TAX-04: Deterministic statutory recognition unit idempotency key (unique across non-reversed rows)
    recognition_idempotency_key          TEXT    NOT NULL CHECK (length(trim(recognition_idempotency_key)) >= 8),
    reversed_event_id                    INTEGER NULL REFERENCES withholding_events(withholding_event_id),
    journal_entry_id                     INTEGER NULL REFERENCES journal_entries(journal_entry_id),
    -- Separate statutory date columns (TAX-01: never collapse into voucher_date alone)
    document_date                        TEXT    NULL CHECK (document_date IS NULL OR (document_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(document_date) IS document_date)),
    posting_date                         TEXT    NOT NULL CHECK (posting_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(posting_date) IS posting_date),
    statutory_credit_or_debit_date       TEXT    NULL CHECK (statutory_credit_or_debit_date IS NULL OR (statutory_credit_or_debit_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(statutory_credit_or_debit_date) IS statutory_credit_or_debit_date)),
    payment_or_receipt_date              TEXT    NULL CHECK (payment_or_receipt_date IS NULL OR (payment_or_receipt_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(payment_or_receipt_date) IS payment_or_receipt_date)),
    withholding_recognition_date         TEXT    NOT NULL CHECK (withholding_recognition_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(withholding_recognition_date) IS withholding_recognition_date),
    deposit_due_date                     TEXT    NOT NULL CHECK (deposit_due_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(deposit_due_date) IS deposit_due_date),
    -- Rule reference + immutable statutory rule snapshot (TAX-02 historical reproducibility)
    withholding_rule_id                  INTEGER NOT NULL REFERENCES withholding_tax_rules(withholding_rule_id),
    rule_code_snapshot                   TEXT    NOT NULL,
    statutory_regime_snapshot            TEXT    NOT NULL CHECK (statutory_regime_snapshot IN ('IT_ACT_1961', 'IT_ACT_2025')),
    section_code_snapshot                TEXT    NOT NULL,
    table_item_ref_snapshot              TEXT    NULL,
    trigger_event_type_snapshot          TEXT    NOT NULL,
    pan_condition_snapshot               TEXT    NOT NULL CHECK (pan_condition_snapshot IN ('ValidPanFurnished', 'PanMissingOrInoperative')),
    calculation_base_snapshot            TEXT    NOT NULL,
    rounding_method_snapshot             TEXT    NOT NULL,
    rate_percentage_snapshot_scaled      INTEGER NOT NULL CHECK (rate_percentage_snapshot_scaled >= 0),
    rule_version_snapshot                INTEGER NOT NULL CHECK (rule_version_snapshot >= 1),
    -- Base & duplicate-prevention amounts
    gross_event_amount_money_scaled      INTEGER NOT NULL CHECK (gross_event_amount_money_scaled >= 0),
    taxable_base_money_scaled            INTEGER NOT NULL CHECK (taxable_base_money_scaled >= 0),
    already_withheld_base_money_scaled   INTEGER NOT NULL DEFAULT 0 CHECK (already_withheld_base_money_scaled >= 0),
    net_withholding_base_money_scaled    INTEGER NOT NULL CHECK (net_withholding_base_money_scaled >= 0),
    withholding_tax_money_scaled         INTEGER NOT NULL CHECK (withholding_tax_money_scaled >= 0),
    status                               TEXT    NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Posted', 'Reversed')),
    created_at                           TEXT    NOT NULL,
    posted_at                            TEXT    NULL,
    CHECK (voucher_id IS NOT NULL OR payment_id IS NOT NULL),
    CHECK (payment_allocation_id IS NULL OR (payment_id IS NOT NULL AND voucher_id IS NOT NULL)),
    CHECK (event_kind <> 'Reversal' OR reversed_event_id IS NOT NULL)
);

-- TAX-04: Precise statutory recognition uniqueness (allows 1 payment across N invoices/rules; blocks genuine duplicates; allows reversal + reprocessing)
CREATE UNIQUE INDEX uq_wht_event_active_idempotency_key
    ON withholding_events (recognition_idempotency_key)
    WHERE status <> 'Reversed';

CREATE UNIQUE INDEX uq_wht_event_voucher_rule_recognition
    ON withholding_events (voucher_id, tax_kind, withholding_rule_id)
    WHERE voucher_id IS NOT NULL AND payment_id IS NULL AND event_kind = 'Recognition' AND status <> 'Reversed';

CREATE UNIQUE INDEX uq_wht_event_payment_alloc_rule_recognition
    ON withholding_events (payment_id, payment_allocation_id, tax_kind, withholding_rule_id)
    WHERE payment_allocation_id IS NOT NULL AND event_kind = 'Recognition' AND status <> 'Reversed';

CREATE UNIQUE INDEX uq_wht_event_unalloc_advance_rule_recognition
    ON withholding_events (payment_id, tax_kind, withholding_rule_id)
    WHERE payment_id IS NOT NULL AND voucher_id IS NULL AND payment_allocation_id IS NULL AND event_kind = 'Recognition' AND status <> 'Reversed';

CREATE TRIGGER trg_wht_events_insert_guard
BEFORE INSERT ON withholding_events
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status <> 'Draft'
        THEN RAISE(ABORT, 'WHT_INSERT_DRAFT_ONLY: New withholding_events must enter as Draft before posting.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create withholding event in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.withholding_recognition_date < start_date OR NEW.withholding_recognition_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: withholding_recognition_date must fall within the financial year date range.') END;
    -- Enforce effective-date validity of selected rule on withholding_recognition_date
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1 FROM withholding_tax_rules r
        WHERE r.withholding_rule_id = NEW.withholding_rule_id
          AND r.tax_kind = NEW.tax_kind
          AND NEW.withholding_recognition_date >= r.effective_from
          AND (r.effective_to IS NULL OR NEW.withholding_recognition_date <= r.effective_to)
    ) THEN RAISE(ABORT, 'WHT_RULE_EFFECTIVE_DATE_MISMATCH: Selected withholding rule is not effective on withholding_recognition_date.') END;
    -- TAX-04: Validate payment_allocation_id matches payment_id and voucher_id on an active allocation
    SELECT CASE WHEN NEW.payment_allocation_id IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM payment_allocations pa
        WHERE pa.allocation_id = NEW.payment_allocation_id
          AND pa.payment_id = NEW.payment_id
          AND pa.voucher_id = NEW.voucher_id
          AND pa.is_reversed = 0
    ) THEN RAISE(ABORT, 'WHT_ALLOC_MISMATCH: payment_allocation_id must reference an active allocation matching payment_id and voucher_id.') END;
END;

-- TAX-03: COMPLETE immutability freeze on Posted/Reversed withholding_events (ALL 36 non-status columns frozen)
CREATE TRIGGER trg_wht_events_update_guard
BEFORE UPDATE ON withholding_events
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify withholding event in a locked financial year.') END;
    SELECT CASE WHEN OLD.status = 'Draft' AND NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'WHT_INVALID_TRANSITION: Draft withholding event cannot transition directly to Reversed.') END;
    SELECT CASE WHEN OLD.status = 'Reversed'
        THEN RAISE(ABORT, 'WHT_IMMUTABLE: Reversed withholding events are permanently immutable.') END;
    SELECT CASE WHEN OLD.status = 'Posted' AND NOT (
        NEW.status = 'Reversed'
        AND OLD.withholding_event_id = NEW.withholding_event_id
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.party_id = NEW.party_id
        AND OLD.tax_kind = NEW.tax_kind
        AND OLD.event_kind = NEW.event_kind
        AND OLD.source_event_kind = NEW.source_event_kind
        AND OLD.voucher_id IS NEW.voucher_id
        AND OLD.payment_id IS NEW.payment_id
        AND OLD.payment_allocation_id IS NEW.payment_allocation_id
        AND OLD.recognition_idempotency_key = NEW.recognition_idempotency_key
        AND OLD.reversed_event_id IS NEW.reversed_event_id
        AND OLD.journal_entry_id IS NEW.journal_entry_id
        AND OLD.document_date IS NEW.document_date
        AND OLD.posting_date = NEW.posting_date
        AND OLD.statutory_credit_or_debit_date IS NEW.statutory_credit_or_debit_date
        AND OLD.payment_or_receipt_date IS NEW.payment_or_receipt_date
        AND OLD.withholding_recognition_date = NEW.withholding_recognition_date
        AND OLD.deposit_due_date = NEW.deposit_due_date
        AND OLD.withholding_rule_id = NEW.withholding_rule_id
        AND OLD.rule_code_snapshot = NEW.rule_code_snapshot
        AND OLD.statutory_regime_snapshot = NEW.statutory_regime_snapshot
        AND OLD.section_code_snapshot = NEW.section_code_snapshot
        AND OLD.table_item_ref_snapshot IS NEW.table_item_ref_snapshot
        AND OLD.trigger_event_type_snapshot = NEW.trigger_event_type_snapshot
        AND OLD.pan_condition_snapshot = NEW.pan_condition_snapshot
        AND OLD.calculation_base_snapshot = NEW.calculation_base_snapshot
        AND OLD.rounding_method_snapshot = NEW.rounding_method_snapshot
        AND OLD.rate_percentage_snapshot_scaled = NEW.rate_percentage_snapshot_scaled
        AND OLD.rule_version_snapshot = NEW.rule_version_snapshot
        AND OLD.gross_event_amount_money_scaled = NEW.gross_event_amount_money_scaled
        AND OLD.taxable_base_money_scaled = NEW.taxable_base_money_scaled
        AND OLD.already_withheld_base_money_scaled = NEW.already_withheld_base_money_scaled
        AND OLD.net_withholding_base_money_scaled = NEW.net_withholding_base_money_scaled
        AND OLD.withholding_tax_money_scaled = NEW.withholding_tax_money_scaled
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'WHT_IMMUTABLE: Posted withholding_events cannot be edited; only Posted->Reversed is permitted with all 36 historical columns unchanged.') END;
END;

CREATE TRIGGER trg_wht_events_no_delete
BEFORE DELETE ON withholding_events
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed')
BEGIN
    SELECT RAISE(ABORT, 'WHT_IMMUTABLE: Posted or Reversed withholding_events cannot be deleted.');
END;

-- TAX-05: COMPLETE immutability freeze on referenced withholding_tax_rules (ALL 29 historical/provenance/date/review columns frozen; only retirement is_active 1->0 allowed)
CREATE TRIGGER trg_wht_rules_immutable_if_referenced_update
BEFORE UPDATE ON withholding_tax_rules
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM withholding_events WHERE withholding_rule_id = OLD.withholding_rule_id)
  OR EXISTS (SELECT 1 FROM vouchers WHERE tds_rule_id = OLD.withholding_rule_id OR tcs_rule_id = OLD.withholding_rule_id)
BEGIN
    SELECT CASE WHEN NOT (
        OLD.is_active = 1 AND NEW.is_active = 0
        AND OLD.withholding_rule_id = NEW.withholding_rule_id
        AND OLD.rule_code = NEW.rule_code
        AND OLD.statutory_regime = NEW.statutory_regime
        AND OLD.tax_kind = NEW.tax_kind
        AND OLD.section_code = NEW.section_code
        AND OLD.table_item_ref IS NEW.table_item_ref
        AND OLD.nature_classification = NEW.nature_classification
        AND OLD.effective_from = NEW.effective_from
        AND OLD.effective_to IS NEW.effective_to
        AND OLD.payer_eligibility = NEW.payer_eligibility
        AND OLD.payee_eligibility = NEW.payee_eligibility
        AND OLD.pan_condition = NEW.pan_condition
        AND OLD.trigger_event_type = NEW.trigger_event_type
        AND OLD.threshold_type = NEW.threshold_type
        AND OLD.threshold_aggregation_period = NEW.threshold_aggregation_period
        AND OLD.single_threshold_money_scaled = NEW.single_threshold_money_scaled
        AND OLD.aggregate_threshold_money_scaled = NEW.aggregate_threshold_money_scaled
        AND OLD.calculation_base = NEW.calculation_base
        AND OLD.rate_percentage_scaled = NEW.rate_percentage_scaled
        AND OLD.surcharge_applicable = NEW.surcharge_applicable
        AND OLD.cess_applicable = NEW.cess_applicable
        AND OLD.rounding_method = NEW.rounding_method
        AND OLD.source_url = NEW.source_url
        AND OLD.source_reference = NEW.source_reference
        AND OLD.rule_version = NEW.rule_version
        AND OLD.review_status = NEW.review_status
        AND OLD.reviewed_by IS NEW.reviewed_by
        AND OLD.reviewed_at IS NEW.reviewed_at
        AND OLD.created_at = NEW.created_at
    ) THEN RAISE(ABORT, 'WHT_RULE_IMMUTABLE: Referenced withholding rules are frozen across all statutory, date, provenance, and review fields; only retirement (is_active 1->0) is permitted — create a new effective-dated rule version instead.') END;
END;

CREATE TRIGGER trg_wht_rules_no_delete_if_referenced
BEFORE DELETE ON withholding_tax_rules
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM withholding_events WHERE withholding_rule_id = OLD.withholding_rule_id)
  OR EXISTS (SELECT 1 FROM vouchers WHERE tds_rule_id = OLD.withholding_rule_id OR tcs_rule_id = OLD.withholding_rule_id)
BEGIN
    SELECT RAISE(ABORT, 'WHT_RULE_IMMUTABLE: Referenced withholding rules cannot be deleted.');
END;

-- ----------------------------------------------------------------------------
-- G. APPROVED v1 OPERATIONAL EXTENSION TABLES (3 Tables)
-- ----------------------------------------------------------------------------

CREATE TABLE bank_transfers (
    transfer_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id       INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    transfer_number         TEXT    NOT NULL,
    transfer_date           TEXT    NOT NULL CHECK (transfer_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(transfer_date) IS transfer_date),
    from_account_id         INTEGER NOT NULL REFERENCES accounts(account_id),
    to_account_id           INTEGER NOT NULL REFERENCES accounts(account_id),
    amount_money_scaled     INTEGER NOT NULL CHECK (amount_money_scaled > 0),
    reference_number        TEXT    NULL,
    status                  TEXT    NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Validated', 'Posted', 'Reversed', 'Cancelled')),
    posted_at               TEXT    NULL,
    notes                   TEXT    NOT NULL DEFAULT '',
    created_at              TEXT    NOT NULL,
    updated_at              TEXT    NOT NULL,
    CHECK (from_account_id <> to_account_id),
    UNIQUE (financial_year_id, transfer_number)
);

CREATE TRIGGER trg_bank_transfers_insert_guard
BEFORE INSERT ON bank_transfers
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status NOT IN ('Draft', 'Validated')
        THEN RAISE(ABORT, 'DOC_INSERT_DRAFT_ONLY: New bank transfers must enter as Draft or Validated before posting.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create bank transfer in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.transfer_date < start_date OR NEW.transfer_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: transfer_date must fall within the financial year date range.') END;
END;

CREATE TRIGGER trg_bank_transfers_fy_and_immutability_update
BEFORE UPDATE ON bank_transfers
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify bank transfer in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.transfer_date < start_date OR NEW.transfer_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: transfer_date must fall within the financial year date range.') END;
    SELECT CASE WHEN OLD.status IN ('Draft', 'Validated') AND NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'DOC_INVALID_TRANSITION: Draft/Validated bank transfer cannot transition directly to Reversed.') END;
    SELECT CASE WHEN OLD.status IN ('Reversed', 'Cancelled')
        THEN RAISE(ABORT, 'DOC_IMMUTABLE: Reversed or Cancelled bank transfers are permanently immutable.') END;
    SELECT CASE WHEN OLD.status = 'Posted' AND NOT (
        NEW.status IN ('Reversed', 'Cancelled')
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.transfer_number = NEW.transfer_number
        AND OLD.transfer_date = NEW.transfer_date
        AND OLD.from_account_id = NEW.from_account_id
        AND OLD.to_account_id = NEW.to_account_id
        AND OLD.amount_money_scaled = NEW.amount_money_scaled
        AND OLD.reference_number IS NEW.reference_number
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'DOC_IMMUTABLE: Posted bank transfers cannot be edited; use controlled reversal.') END;
END;

CREATE TRIGGER trg_bank_transfers_no_delete_posted
BEFORE DELETE ON bank_transfers
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed', 'Cancelled')
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Posted, Reversed, or Cancelled bank transfers cannot be deleted.');
END;

CREATE TABLE stock_adjustments (
    adjustment_id           INTEGER PRIMARY KEY AUTOINCREMENT,
    financial_year_id       INTEGER NOT NULL REFERENCES financial_years(financial_year_id),
    adjustment_number       TEXT    NOT NULL,
    adjustment_date         TEXT    NOT NULL CHECK (adjustment_date GLOB '[0-9][0-9][0-9][0-9]-[0-1][0-9]-[0-3][0-9]' AND date(adjustment_date) IS adjustment_date),
    reason                  TEXT    NOT NULL CHECK (length(trim(reason)) >= 1),
    status                  TEXT    NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Validated', 'Posted', 'Reversed', 'Cancelled')),
    posted_at               TEXT    NULL,
    operator_id             TEXT    NULL,
    notes                   TEXT    NOT NULL DEFAULT '',
    created_at              TEXT    NOT NULL,
    updated_at              TEXT    NOT NULL,
    UNIQUE (financial_year_id, adjustment_number)
);

CREATE TRIGGER trg_stock_adjustments_insert_guard
BEFORE INSERT ON stock_adjustments
FOR EACH ROW
BEGIN
    SELECT CASE WHEN NEW.status NOT IN ('Draft', 'Validated')
        THEN RAISE(ABORT, 'DOC_INSERT_DRAFT_ONLY: New stock adjustments must enter as Draft or Validated before posting.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot create stock adjustment in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.adjustment_date < start_date OR NEW.adjustment_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: adjustment_date must fall within the financial year date range.') END;
END;

CREATE TRIGGER trg_stock_adjustments_fy_and_immutability_update
BEFORE UPDATE ON stock_adjustments
FOR EACH ROW
BEGIN
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years
        WHERE financial_year_id IN (OLD.financial_year_id, NEW.financial_year_id) AND status = 'Locked'
    ) THEN RAISE(ABORT, 'FY_LOCKED: Cannot modify stock adjustment in a locked financial year.') END;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM financial_years WHERE financial_year_id = NEW.financial_year_id
          AND (NEW.adjustment_date < start_date OR NEW.adjustment_date > end_date)
    ) THEN RAISE(ABORT, 'FY_DATE_RANGE: adjustment_date must fall within the financial year date range.') END;
    SELECT CASE WHEN OLD.status IN ('Draft', 'Validated') AND NEW.status = 'Reversed'
        THEN RAISE(ABORT, 'DOC_INVALID_TRANSITION: Draft/Validated stock adjustment cannot transition directly to Reversed.') END;
    SELECT CASE WHEN OLD.status IN ('Reversed', 'Cancelled')
        THEN RAISE(ABORT, 'DOC_IMMUTABLE: Reversed or Cancelled stock adjustments are permanently immutable.') END;
    SELECT CASE WHEN OLD.status = 'Posted' AND NOT (
        NEW.status IN ('Reversed', 'Cancelled')
        AND OLD.financial_year_id = NEW.financial_year_id
        AND OLD.adjustment_number = NEW.adjustment_number
        AND OLD.adjustment_date = NEW.adjustment_date
        AND OLD.reason = NEW.reason
        AND OLD.created_at = NEW.created_at
        AND OLD.posted_at IS NEW.posted_at
    ) THEN RAISE(ABORT, 'DOC_IMMUTABLE: Posted stock adjustments cannot be edited; use controlled reversal.') END;
END;

CREATE TRIGGER trg_stock_adjustments_no_delete_posted
BEFORE DELETE ON stock_adjustments
FOR EACH ROW
WHEN OLD.status IN ('Posted', 'Reversed', 'Cancelled')
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Posted, Reversed, or Cancelled stock adjustments cannot be deleted.');
END;

CREATE TABLE stock_adjustment_lines (
    adjustment_line_id      INTEGER PRIMARY KEY AUTOINCREMENT,
    adjustment_id           INTEGER NOT NULL REFERENCES stock_adjustments(adjustment_id) ON DELETE CASCADE,
    line_no                 INTEGER NOT NULL CHECK (line_no >= 1),
    item_id                 INTEGER NOT NULL REFERENCES items(item_id),
    quantity_delta_scaled   INTEGER NOT NULL CHECK (quantity_delta_scaled <> 0),
    costing_method          TEXT    NOT NULL DEFAULT 'FIFO' CHECK (costing_method IN ('FIFO', 'ExplicitUnitCost')),
    unit_cost_money_scaled  INTEGER NOT NULL DEFAULT 0 CHECK (unit_cost_money_scaled >= 0),
    target_stock_lot_id     INTEGER NULL REFERENCES stock_lots(stock_lot_id),
    notes                   TEXT    NOT NULL DEFAULT '',
    UNIQUE (adjustment_id, line_no)
);

CREATE TRIGGER trg_stock_adjustment_lines_immutable_posted_insert
BEFORE INSERT ON stock_adjustment_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM stock_adjustments WHERE adjustment_id = NEW.adjustment_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot add lines to a posted/reversed stock adjustment.');
END;

CREATE TRIGGER trg_stock_adjustment_lines_immutable_posted_update
BEFORE UPDATE ON stock_adjustment_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM stock_adjustments WHERE adjustment_id = OLD.adjustment_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot modify lines of a posted/reversed stock adjustment.');
END;

CREATE TRIGGER trg_stock_adjustment_lines_immutable_posted_delete
BEFORE DELETE ON stock_adjustment_lines
FOR EACH ROW
WHEN EXISTS (SELECT 1 FROM stock_adjustments WHERE adjustment_id = OLD.adjustment_id AND status IN ('Posted', 'Reversed', 'Cancelled'))
BEGIN
    SELECT RAISE(ABORT, 'DOC_IMMUTABLE: Cannot delete lines of a posted/reversed stock adjustment.');
END;

-- ----------------------------------------------------------------------------
-- H. HIGH-IMPACT INDEXES
-- ----------------------------------------------------------------------------

CREATE INDEX idx_vouchers_fy_type_date       ON vouchers(financial_year_id, voucher_type, voucher_date);
CREATE INDEX idx_vouchers_party_status       ON vouchers(party_id, cached_payment_status, status);
CREATE INDEX idx_voucher_lines_voucher       ON voucher_lines(voucher_id);
CREATE INDEX idx_voucher_lines_item          ON voucher_lines(item_id);
CREATE INDEX idx_payments_party_date         ON payments(party_id, payment_date);
CREATE INDEX idx_allocations_voucher         ON payment_allocations(voucher_id) WHERE is_reversed = 0;
CREATE INDEX idx_allocations_payment         ON payment_allocations(payment_id) WHERE is_reversed = 0;
CREATE INDEX idx_stock_movements_item_dt     ON stock_movements(item_id, movement_date, movement_id);
CREATE INDEX idx_stock_lots_fifo             ON stock_lots(item_id, received_at, stock_lot_id) WHERE remaining_quantity_scaled > 0;
CREATE INDEX idx_stock_lot_alloc_movement    ON stock_lot_allocations(movement_id);
CREATE INDEX idx_stock_lot_alloc_lot         ON stock_lot_allocations(stock_lot_id);
CREATE INDEX idx_journal_entries_date        ON journal_entries(entry_date, financial_year_id);
CREATE INDEX idx_journal_lines_account       ON journal_lines(account_id, journal_entry_id);
CREATE INDEX idx_journal_lines_party         ON journal_lines(party_id) WHERE party_id IS NOT NULL;
CREATE INDEX idx_tax_rates_effective         ON tax_rates(tax_type, effective_from, effective_to);
CREATE INDEX idx_wht_rules_effective         ON withholding_tax_rules(tax_kind, statutory_regime, section_code, effective_from, effective_to);
CREATE INDEX idx_wht_events_party_fy_date    ON withholding_events(party_id, financial_year_id, tax_kind, withholding_recognition_date);
CREATE INDEX idx_audit_logs_entity           ON audit_logs(entity_type, entity_id, occurred_at);
