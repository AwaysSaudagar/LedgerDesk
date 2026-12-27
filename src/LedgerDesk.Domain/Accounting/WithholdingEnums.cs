namespace LedgerDesk.Domain.Accounting;

/// <summary>
/// Statutory Income-tax legislation regime resolved by <c>withholding_recognition_date</c> (<c>TAX-SPEC-7.5.3 §4–§5</c>).
/// </summary>
public enum StatutoryRegime
{
    ItAct1961 = 0,
    ItAct2025 = 1
}

/// <summary>
/// Withholding tax kind (<c>ADR-001 PO-3</c>, <c>TAX-SPEC-7.5.3 §4</c>).
/// </summary>
public enum WithholdingTaxKind
{
    Tds = 0,
    Tcs = 1
}

/// <summary>
/// Append-only withholding event lifecycle classification (<c>TAX-SPEC-7.5.3 §4.2</c>).
/// </summary>
public enum WithholdingEventKind
{
    Recognition = 0,
    Adjustment = 1,
    Reversal = 2
}

/// <summary>
/// Dedicated statutory withholding event lifecycle status for <c>withholding_events.status</c>,
/// strictly independent of <see cref="JournalStatus"/> (<c>company-schema.sql</c>, <c>DEC-P93C-06</c>).
/// </summary>
public enum WithholdingEventStatus
{
    Draft = 0,
    Posted = 1,
    Reversed = 2
}

/// <summary>
/// Commercial/accounting source event triggering a withholding record (<c>company-schema.sql</c>, <c>TAX-SPEC-7.5.3 §4</c>).
/// </summary>
public enum WithholdingSourceEventKind
{
    VoucherCredit = 0,
    VoucherDebit = 1,
    AdvancePayment = 2,
    AdvanceReceipt = 3,
    PartialPayment = 4,
    PartialReceipt = 5,
    Reversal = 6,
    Adjustment = 7
}

/// <summary>
/// Statutory event-date trigger governing TDS and TCS recognition (<c>TAX-SPEC-7.5.3 §4.2–§4.3</c>).
/// </summary>
public enum WithholdingTriggerEventType
{
    CreditOrPaymentEarlier = 0,
    PaymentOnly = 1,
    DebitOrReceiptEarlier = 2,
    ReceiptOnly = 3,
    PeriodEndOrPayment = 4
}

/// <summary>
/// Threshold evaluation mode for a withholding rule (<c>company-schema.sql</c>, <c>TAX-SPEC-7.5.3 §5</c>).
/// </summary>
public enum WithholdingThresholdType
{
    None = 0,
    SingleTransaction = 1,
    AnnualAggregate = 2,
    SingleOrAnnualAggregate = 3
}

/// <summary>
/// Aggregation period over which withholding thresholds are evaluated (<c>company-schema.sql</c>).
/// </summary>
public enum WithholdingAggregationPeriod
{
    None = 0,
    PerTransaction = 1,
    FinancialYear = 2
}

/// <summary>
/// Statutory base used to compute TDS/TCS (<c>TAX-SPEC-7.5.3 §5</c>).
/// </summary>
public enum WithholdingCalculationBase
{
    PreTaxTaxableValue = 0,
    PostTaxInvoiceTotal = 1,
    WholeAdvancePayment = 2,
    ExcessOverThreshold = 3
}

/// <summary>
/// Explicit rounding policy configured per withholding rule (<c>TAX-SPEC-7.5.3 §5 &amp; §7</c>).
/// </summary>
public enum WithholdingRoundingMethod
{
    CurrencyDisplayScale = 0,
    NearestRupee = 1,
    Section288BNearestTen = 2,
    FloorRupee = 3,
    CeilingRupee = 4
}

/// <summary>
/// Legal entity classification of company or party (<c>company-schema.sql</c>).
/// </summary>
public enum PartyEntityType
{
    Individual = 0,
    Huf = 1,
    Company = 2,
    Firm = 3,
    Llp = 4,
    AopBoi = 5,
    Government = 6,
    Other = 7
}

/// <summary>
/// Tax residency classification of a party (<c>company-schema.sql</c>).
/// </summary>
public enum ResidencyStatus
{
    Resident = 0,
    NonResident = 1
}

/// <summary>
/// Party PAN verification state (<c>company-schema.sql</c>, <c>TAX-SPEC-7.5.3 §5</c>).
/// </summary>
public enum PanStatus
{
    Valid = 0,
    Missing = 1,
    Inoperative = 2,
    Unverified = 3
}

/// <summary>
/// PAN applicability condition on a withholding rule (<c>TAX-SPEC-7.5.3 §5</c>).
/// </summary>
public enum PanCondition
{
    ValidPanFurnished = 0,
    PanMissingOrInoperative = 1
}

/// <summary>
/// Governance review state of a withholding rule (<c>TAX-SPEC-7.5.3 §5</c>; production requires <see cref="ApprovedByCA"/>).
/// </summary>
public enum WithholdingRuleReviewStatus
{
    Draft = 0,
    PendingProfessionalReview = 1,
    ApprovedByCA = 2,
    Superseded = 3
}

/// <summary>
/// Prior-financial-year turnover classification for payer/seller TDS/TCS eligibility (<c>company-schema.sql</c>).
/// </summary>
public enum PriorFyTurnoverBand
{
    Unknown = 0,
    BelowAuditThreshold = 1,
    AuditApplicableBelow10Cr = 2,
    Above10Cr = 3
}

/// <summary>
/// Structured payer/collector eligibility condition (<c>TAX-SPEC-7.5.3 §5</c>, <c>company-schema.sql</c>).
/// </summary>
public enum WithholdingPayerEligibility
{
    Any = 0,
    SpecifiedAuditTurnover = 1,
    TurnoverAbove10Cr = 2,
    CompanyOrFirm = 3,
    IndividualOrHuf = 4,
    SellerTurnoverAbove10Cr = 5
}

/// <summary>
/// Structured payee/collectee eligibility condition (<c>TAX-SPEC-7.5.3 §5</c>, <c>company-schema.sql</c>).
/// </summary>
public enum WithholdingPayeeEligibility
{
    ResidentAny = 0,
    ResidentIndividualOrHuf = 1,
    ResidentOtherThanIndHuf = 2,
    NonResident = 3,
    Any = 4
}
