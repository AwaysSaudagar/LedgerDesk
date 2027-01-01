using System.Collections.Frozen;
using System.Collections.ObjectModel;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Immutable compiled account specification entry in <see cref="SystemChartOfAccountsManifest"/>.
/// </summary>
public sealed record SystemAccountDefinition(
    string AccountCode,
    string AccountName,
    string? ParentAccountCode,
    AccountClass AccountClass,
    string AccountSubType,
    AccountNormalSide NormalSide,
    bool IsNonPostableHeader = false);

/// <summary>
/// Immutable compiled default document-series specification entry (<c>DEC-P101D-02</c> Option A).
/// Strictly a compiled human-readable technical default — NOT GST or statutory numbering (<c>TAX-GATE-01</c> OPEN).
/// </summary>
public sealed record DefaultDocumentSeriesDefinition(
    DocumentSeriesType DocumentType,
    string Prefix,
    long NextNumber,
    int PaddingLength,
    DocumentSeriesResetPolicy ResetPolicy);

/// <summary>
/// Authoritative compiled System Chart of Accounts (<c>COA-IN-V1</c>, <c>DEC-P101D-01</c> Option A)
/// and default document-series technical manifest (<c>DOC-SERIES-DEFAULT-V1</c>, <c>DEC-P101D-02</c> Option A).
/// </summary>
/// <remarks>
/// <para>
/// <b>Schema limitation (<c>DEC-P101D-01</c>):</b> Company schema v2 (<c>accounts</c>) has no
/// <c>is_header</c> / <c>allow_posting</c> column or SQLite trigger blocking <c>journal_lines</c> inserts
/// referencing root class headers (<c>1000</c>–<c>5000</c>). Downstream <c>P10.2</c> (<c>JournalPostingService</c>)
/// and <c>P10.3</c> (<c>AccountService</c>) MUST enforce <see cref="IsNonPostableHeader(AccountRecord)"/>
/// so GL postings can never target non-postable headers.
/// </para>
/// <para>
/// <b>PO-1 &amp; TAX-GATE-01 compliance:</b> Contains ZERO cheque accounts and ZERO statutory tax or
/// withholding rate seeds. Default document-series prefixes are human-readable technical defaults only.
/// </para>
/// </remarks>
public static class SystemChartOfAccountsManifest
{
    public const string ManifestVersion = "COA-IN-V1";
    public const string DefaultDocumentSeriesManifestVersion = "DOC-SERIES-DEFAULT-V1";
    public const string ClassHeaderSubType = "ClassHeader";

    private static readonly ReadOnlyCollection<SystemAccountDefinition> CompiledAccounts =
        Array.AsReadOnly(
        [
            // 5 Non-Postable Root Class Headers (AccountSubType = "ClassHeader", ParentAccountCode = null)
            new SystemAccountDefinition("1000", "Assets", null, AccountClass.Asset, ClassHeaderSubType, AccountNormalSide.Debit, IsNonPostableHeader: true),
            new SystemAccountDefinition("2000", "Liabilities", null, AccountClass.Liability, ClassHeaderSubType, AccountNormalSide.Credit, IsNonPostableHeader: true),
            new SystemAccountDefinition("3000", "Equity", null, AccountClass.Equity, ClassHeaderSubType, AccountNormalSide.Credit, IsNonPostableHeader: true),
            new SystemAccountDefinition("4000", "Income", null, AccountClass.Income, ClassHeaderSubType, AccountNormalSide.Credit, IsNonPostableHeader: true),
            new SystemAccountDefinition("5000", "Expenses", null, AccountClass.Expense, ClassHeaderSubType, AccountNormalSide.Debit, IsNonPostableHeader: true),

            // 11 Asset Leaf Posting Accounts (Parent = "1000"; zero cheque accounts per PO-1)
            new SystemAccountDefinition("1100", "Cash", "1000", AccountClass.Asset, "Cash", AccountNormalSide.Debit),
            new SystemAccountDefinition("1110", "Primary Bank Account", "1000", AccountClass.Asset, "Bank", AccountNormalSide.Debit),
            new SystemAccountDefinition("1200", "Accounts Receivable", "1000", AccountClass.Asset, "AccountsReceivable", AccountNormalSide.Debit),
            new SystemAccountDefinition("1300", "Inventory Asset", "1000", AccountClass.Asset, "Inventory", AccountNormalSide.Debit),
            new SystemAccountDefinition("1410", "Input CGST", "1000", AccountClass.Asset, "TaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1420", "Input SGST", "1000", AccountClass.Asset, "TaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1430", "Input IGST", "1000", AccountClass.Asset, "TaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1440", "Input GST Cess", "1000", AccountClass.Asset, "TaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1450", "Input GST - RCM", "1000", AccountClass.Asset, "TaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1510", "TDS Receivable", "1000", AccountClass.Asset, "WithholdingTaxAsset", AccountNormalSide.Debit),
            new SystemAccountDefinition("1520", "TCS Receivable", "1000", AccountClass.Asset, "WithholdingTaxAsset", AccountNormalSide.Debit),

            // 8 Liability Leaf Posting Accounts (Parent = "2000")
            new SystemAccountDefinition("2100", "Accounts Payable", "2000", AccountClass.Liability, "AccountsPayable", AccountNormalSide.Credit),
            new SystemAccountDefinition("2210", "Output CGST", "2000", AccountClass.Liability, "TaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2220", "Output SGST", "2000", AccountClass.Liability, "TaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2230", "Output IGST", "2000", AccountClass.Liability, "TaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2240", "Output GST Cess", "2000", AccountClass.Liability, "TaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2250", "Output RCM GST Liability", "2000", AccountClass.Liability, "TaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2310", "TDS Payable", "2000", AccountClass.Liability, "WithholdingTaxLiability", AccountNormalSide.Credit),
            new SystemAccountDefinition("2320", "TCS Payable", "2000", AccountClass.Liability, "WithholdingTaxLiability", AccountNormalSide.Credit),

            // 2 Equity Leaf Posting Accounts (Parent = "3000")
            new SystemAccountDefinition("3100", "Opening Balance Equity", "3000", AccountClass.Equity, "OpeningEquity", AccountNormalSide.Credit),
            new SystemAccountDefinition("3200", "Retained Earnings", "3000", AccountClass.Equity, "RetainedEarnings", AccountNormalSide.Credit),

            // 6 Income Leaf Posting Accounts (Parent = "4000")
            new SystemAccountDefinition("4100", "Sales Revenue", "4000", AccountClass.Income, "OperatingRevenue", AccountNormalSide.Credit),
            new SystemAccountDefinition("4110", "Charge Revenue", "4000", AccountClass.Income, "OperatingRevenue", AccountNormalSide.Credit),
            new SystemAccountDefinition("4210", "Settlement Discount Received", "4000", AccountClass.Income, "OtherIncome", AccountNormalSide.Credit),
            new SystemAccountDefinition("4220", "Round-Off Income", "4000", AccountClass.Income, "OtherIncome", AccountNormalSide.Credit),
            new SystemAccountDefinition("4230", "Inventory Adjustment Gain", "4000", AccountClass.Income, "OtherIncome", AccountNormalSide.Credit),
            new SystemAccountDefinition("4240", "Write-Off Gain", "4000", AccountClass.Income, "OtherIncome", AccountNormalSide.Credit),

            // 8 Expense Leaf Posting Accounts (Parent = "5000")
            new SystemAccountDefinition("5100", "Cost of Goods Sold", "5000", AccountClass.Expense, "CostOfGoodsSold", AccountNormalSide.Debit),
            new SystemAccountDefinition("5110", "Freight-In Expense", "5000", AccountClass.Expense, "DirectExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5120", "Purchase Return Variance", "5000", AccountClass.Expense, "DirectExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5210", "Settlement Discount Allowed", "5000", AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5220", "Write-Off Expense", "5000", AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5230", "Round-Off Expense", "5000", AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5240", "Inventory Shrinkage and Adjustment Loss", "5000", AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit),
            new SystemAccountDefinition("5300", "General Operating Expenses", "5000", AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit)
        ]);

    private static readonly FrozenSet<string> CompiledHeaderCodes =
        CompiledAccounts
            .Where(static a => a.IsNonPostableHeader)
            .Select(static a => a.AccountCode)
            .ToFrozenSet(StringComparer.Ordinal);

    private static readonly ReadOnlyCollection<DefaultDocumentSeriesDefinition> CompiledDocumentSeries =
        Array.AsReadOnly(
        [
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.Sale, "INV-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.Purchase, "PUR-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.SalesReturn, "CN-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.PurchaseReturn, "DN-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.Expense, "EXP-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.Receipt, "RCP-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.Payment, "PMT-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.ContraTransfer, "CTR-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.StockAdjustment, "STK-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear),
            new DefaultDocumentSeriesDefinition(DocumentSeriesType.ManualJournal, "JV-", 1L, 4, DocumentSeriesResetPolicy.PerFinancialYear)
        ]);

    /// <summary>
    /// Exact 40-account hierarchical <c>COA-IN-V1</c> manifest (5 root headers + 35 leaf posting accounts).
    /// </summary>
    public static IReadOnlyList<SystemAccountDefinition> Accounts => CompiledAccounts;

    /// <summary>
    /// Exact set of the 5 non-postable system root class header account codes (<c>1000</c>–<c>5000</c>).
    /// </summary>
    public static IReadOnlySet<string> NonPostableHeaderAccountCodes => CompiledHeaderCodes;

    /// <summary>
    /// Exact 10 compiled human-readable technical default document series (<c>DEC-P101D-02</c> Option A).
    /// </summary>
    public static IReadOnlyList<DefaultDocumentSeriesDefinition> DefaultDocumentSeries => CompiledDocumentSeries;

    /// <summary>
    /// Returns <c>true</c> when <paramref name="account"/> represents a non-postable system root
    /// class header (<c>1000</c>–<c>5000</c> or <c>AccountSubType == "ClassHeader"</c>).
    /// </summary>
    public static bool IsNonPostableHeader(AccountRecord account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return CompiledHeaderCodes.Contains(account.AccountCode)
            || string.Equals(account.AccountSubType, ClassHeaderSubType, StringComparison.Ordinal);
    }
}
