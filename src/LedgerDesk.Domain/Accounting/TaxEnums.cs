namespace LedgerDesk.Domain.Accounting;

/// <summary>
/// GST registration classification for companies and parties (<c>company-schema.sql</c>, <c>TAX-SPEC-7.5.3 §1</c>).
/// </summary>
public enum GstRegistrationType
{
    Regular = 0,
    Composition = 1,
    Unregistered = 2,
    Uin = 3
}

/// <summary>
/// Place-of-supply tax split classification (<c>TAX-SPEC-7.5.3 §1.1</c>).
/// </summary>
public enum SupplyClassification
{
    IntraState = 0,
    InterState = 1
}

/// <summary>
/// GST taxability bucket (<c>TAX-SPEC-7.5.3 §1.1</c>, <c>company-schema.sql</c>).
/// </summary>
public enum GstTaxType
{
    Gst = 0,
    ZeroRated = 1,
    NilRated = 2,
    Exempt = 3,
    NonGst = 4
}

/// <summary>
/// Line-level tax calculation mode (<c>TAX-SPEC-7.5.3 §2</c>, <c>company-schema.sql</c>).
/// </summary>
public enum TaxCalculationMode
{
    ActualTax = 0,
    MrpDeemedTax = 1
}

/// <summary>
/// Input Tax Credit eligibility classification (<c>TAX-SPEC-7.5.3 §3</c>, <c>company-schema.sql</c>).
/// </summary>
public enum ItcEligibility
{
    NotApplicable = 0,
    EligibleInputs = 1,
    EligibleServices = 2,
    EligibleCapitalGoods = 3,
    IneligibleSection17Sub5 = 4,
    IneligibleOther = 5
}

/// <summary>
/// Accounting treatment of voucher additional charges (<c>TAX-SPEC-7.5.3 §1.3</c>, <c>ACCT-FIFO-SPEC-7.5.2 §3.2</c>).
/// </summary>
public enum ChargeCostTreatment
{
    CapitalizeToInventory = 0,
    Expense = 1,
    Revenue = 2
}

/// <summary>
/// Item classification distinguishing inventory-tracked goods from services (<c>company-schema.sql</c>).
/// </summary>
public enum ItemType
{
    Goods = 0,
    Service = 1
}

/// <summary>
/// Aggregate Annual Turnover (AATO) tier driving GSTR-1 Table 12 HSN minimum digit length (<c>TAX-SPEC-7.5.3 §6</c>).
/// </summary>
public enum AatoTier
{
    UpTo5Cr = 0,
    Above5Cr = 1
}
