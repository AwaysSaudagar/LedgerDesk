using System.Diagnostics.CodeAnalysis;

namespace LedgerDesk.Domain.Accounting;

/// <summary>
/// Persisted value-type classification for rows in <c>company_settings.value_type</c> (<c>DEC-P93B3-02</c>).
/// </summary>
public enum CompanySettingValueType
{
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches authoritative company_settings.value_type SQLite CHECK literal 'String' (DEC-P93B3-02).")]
    String = 0,

    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches authoritative company_settings.value_type SQLite CHECK literal 'Integer' (DEC-P93B3-02).")]
    Integer = 1,

    Boolean = 2,
    Json = 3
}

/// <summary>
/// Persisted document classification for rows in <c>document_series.document_type</c> (<c>DEC-P93B3-02</c>).
/// </summary>
public enum DocumentSeriesType
{
    Sale = 0,
    Purchase = 1,
    SalesReturn = 2,
    PurchaseReturn = 3,
    Expense = 4,
    Receipt = 5,
    Payment = 6,
    ContraTransfer = 7,
    StockAdjustment = 8,
    ManualJournal = 9
}

/// <summary>
/// Sequence reset policy for rows in <c>document_series.reset_policy</c> (<c>DEC-P93B3-02</c>, <c>PO-1</c>).
/// <see cref="PerFinancialYear"/> resets independently per financial year; <see cref="Never"/> maintains
/// continuous sequence numbering across financial years and prefix changes.
/// </summary>
public enum DocumentSeriesResetPolicy
{
    PerFinancialYear = 0,
    Never = 1
}

/// <summary>
/// Commercial party role classification for rows in <c>parties.party_role</c> (<c>DEC-P93B3-02</c>).
/// </summary>
public enum PartyRole
{
    Customer = 0,
    Supplier = 1,
    Both = 2
}
