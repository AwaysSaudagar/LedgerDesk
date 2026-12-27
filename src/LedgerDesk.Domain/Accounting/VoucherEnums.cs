namespace LedgerDesk.Domain.Accounting;

/// <summary>
/// Authoritative v1 voucher types (<c>company-schema.sql</c>, <c>ACCT-FIFO-SPEC-7.5.2 §3</c>).
/// </summary>
public enum VoucherType
{
    Sale = 0,
    Purchase = 1,
    SalesReturn = 2,
    PurchaseReturn = 3,
    Expense = 4
}

/// <summary>
/// Strict financial and inventory document lifecycle (<c>ACCT-FIFO-SPEC-7.5.2 §1</c>).
/// </summary>
public enum DocumentStatus
{
    Draft = 0,
    Validated = 1,
    Posted = 2,
    Reversed = 3,
    Cancelled = 4
}

/// <summary>
/// Direction of a cash/bank settlement document (<c>company-schema.sql</c>).
/// </summary>
public enum PaymentType
{
    Receipt = 0,
    Payment = 1
}

/// <summary>
/// Approved v1 payment modes (<c>ADR-001 PO-1</c>; Cheque mode is deferred to v2;
/// <see cref="SettlementAdjustment"/> added per <c>DEC-P9-05</c> Option A for zero-cash
/// voucher-linked discount and write-off settlements).
/// </summary>
public enum PaymentMode
{
    Cash = 0,
    BankTransfer = 1,
    Upi = 2,
    Card = 3,
    SettlementAdjustment = 4
}

/// <summary>
/// Persisted voucher settlement status (<c>vouchers.cached_payment_status</c>, <c>NUM-SPEC-7.5.2 §6</c>).
/// </summary>
public enum PaymentSettlementStatus
{
    Unpaid = 0,
    Partial = 1,
    Paid = 2,
    ZeroValue = 3,
    Reversed = 4
}

/// <summary>
/// Seven-state settlement classification vocabulary (<c>NUM-SPEC-7.5.2 §6</c>).
/// </summary>
public enum SettlementClassification
{
    ZeroValue = 0,
    Unpaid = 1,
    Partial = 2,
    Paid = 3,
    OverpaymentAdvance = 4,
    CreditBalance = 5,
    Reversed = 6
}

/// <summary>
/// Chart of Accounts top-level financial statement classification (<c>company-schema.sql</c>).
/// </summary>
public enum AccountClass
{
    Asset = 0,
    Liability = 1,
    Equity = 2,
    Income = 3,
    Expense = 4
}

/// <summary>
/// Natural balance side of a ledger account (<c>company-schema.sql</c>).
/// </summary>
public enum AccountNormalSide
{
    Debit = 0,
    Credit = 1
}

/// <summary>
/// Permitted General Ledger posting actions (<c>ACCT-FIFO-SPEC-7.5.2 §2</c>; cheque actions excluded per <c>PO-1</c>).
/// </summary>
public enum JournalPostingAction
{
    Post = 0,
    Reverse = 1
}

/// <summary>
/// Journal entry lifecycle states (<c>company-schema.sql</c>).
/// </summary>
public enum JournalStatus
{
    Draft = 0,
    Posted = 1,
    Reversed = 2
}

/// <summary>
/// Persisted source aggregate classification for <c>journal_entries.source_type</c>
/// (<c>company-schema.sql</c>, <c>DEC-P93C-03</c>).
/// </summary>
public enum JournalEntrySourceType
{
    OpeningBalance = 0,
    Voucher = 1,
    Payment = 2,
    BankTransfer = 3,
    StockAdjustment = 4,
    WithholdingEvent = 5,
    ManualJournal = 6,
    Reversal = 7
}

/// <summary>
/// Financial year lock status (<c>company-schema.sql</c>).
/// </summary>
public enum FinancialYearStatus
{
    Open = 0,
    Locked = 1
}

/// <summary>
/// Final invoice round-off behavior (<c>NUM-SPEC-7.5.2 §4</c> Context 6).
/// </summary>
public enum InvoiceRoundOffMode
{
    Disabled = 0,
    Nearest = 1,
    Floor = 2,
    Ceiling = 3
}

