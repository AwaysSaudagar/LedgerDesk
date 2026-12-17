using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Rounding;

/// <summary>
/// Pure, stateless, deterministic implementation of <see cref="IRoundingPolicyEngine"/>.
/// Uses exact <see cref="decimal"/> intermediates and checked <see cref="long"/> conversions only;
/// never uses <c>float</c>, <c>double</c>, I/O, persistence, or system-clock calls.
/// </summary>
public sealed class RoundingPolicyEngine : IRoundingPolicyEngine
{
    public Money CalculateLineDiscount(Money grossAmount, PercentageRate discountRate, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (grossAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(grossAmount), grossAmount, "Gross amount cannot be negative for line discount calculation.");
        }

        if (discountRate > PercentageRate.OneHundredPercent)
        {
            throw new ArgumentOutOfRangeException(nameof(discountRate), discountRate, "Line discount rate cannot exceed 100%.");
        }

        decimal exactDiscount = (grossAmount.ToDecimal() * discountRate.ScaledValue) / LedgerDeskConstants.PercentageDivisor;
        return RoundLineDiscount(exactDiscount, policy);
    }

    public Money RoundLineDiscount(decimal exactDiscountAmount, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (exactDiscountAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(exactDiscountAmount), exactDiscountAmount, "Line discount amount cannot be negative.");
        }

        decimal rounded = NumericRounding.Round(exactDiscountAmount, policy.CurrencyDisplayScale, policy.LineDiscountRounding);
        return Money.FromDecimalExact(rounded);
    }

    public Money RoundLineTaxComponent(decimal exactTaxComponent, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (exactTaxComponent < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(exactTaxComponent), exactTaxComponent, "Line tax component cannot be negative.");
        }

        decimal rounded = NumericRounding.Round(exactTaxComponent, policy.CurrencyDisplayScale, policy.LineTaxRounding);
        return Money.FromDecimalExact(rounded);
    }

    public Money CalculateLineTaxComponent(Money taxableBase, PercentageRate componentRate, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (taxableBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(taxableBase), taxableBase, "Taxable base cannot be negative.");
        }

        decimal exactTax = (taxableBase.ToDecimal() * componentRate.ScaledValue) / LedgerDeskConstants.PercentageDivisor;
        return RoundLineTaxComponent(exactTax, policy);
    }

    public TaxAmount RoundIntraStateLineTax(
        decimal exactCgst,
        decimal exactSgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        return TaxAmount.ForIntraState(
            cgst: RoundLineTaxComponent(exactCgst, policy),
            sgst: RoundLineTaxComponent(exactSgst, policy),
            cess: RoundLineTaxComponent(exactCess, policy),
            additionalCess: RoundLineTaxComponent(exactAdditionalCess, policy));
    }

    public TaxAmount RoundInterStateLineTax(
        decimal exactIgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        return TaxAmount.ForInterState(
            igst: RoundLineTaxComponent(exactIgst, policy),
            cess: RoundLineTaxComponent(exactCess, policy),
            additionalCess: RoundLineTaxComponent(exactAdditionalCess, policy));
    }

    public TaxAmount AggregateTaxesExactly(IEnumerable<TaxAmount> lineTaxes, IEnumerable<TaxAmount>? chargeTaxes = null)
    {
        Guard.NotNull(lineTaxes);

        decimal cgstTicks = 0m;
        decimal sgstTicks = 0m;
        decimal igstTicks = 0m;
        decimal cessTicks = 0m;
        decimal additionalCessTicks = 0m;

        Accumulate(lineTaxes, ref cgstTicks, ref sgstTicks, ref igstTicks, ref cessTicks, ref additionalCessTicks);
        if (chargeTaxes is not null)
        {
            Accumulate(chargeTaxes, ref cgstTicks, ref sgstTicks, ref igstTicks, ref cessTicks, ref additionalCessTicks);
        }

        // Exact checked Int64 conversion with ZERO second rounding; TaxAmount.Create enforces intra/inter exclusivity and total-tax overflow.
        return TaxAmount.Create(
            cgst: Money.FromScaled(checked((long)cgstTicks)),
            sgst: Money.FromScaled(checked((long)sgstTicks)),
            igst: Money.FromScaled(checked((long)igstTicks)),
            cess: Money.FromScaled(checked((long)cessTicks)),
            additionalCess: Money.FromScaled(checked((long)additionalCessTicks)));
    }

    public TaxAmount AggregateVoucherTaxesExactly(
        IReadOnlyList<TaxableLineResult> lines,
        IReadOnlyList<VoucherChargeResult>? charges = null)
    {
        Guard.NotNull(lines);

        IEnumerable<TaxAmount> lineTaxes = lines.Select(static line => Guard.NotNull(line).Tax);
        IEnumerable<TaxAmount>? chargeTaxes = charges?.Select(static charge => Guard.NotNull(charge).Tax);
        return AggregateTaxesExactly(lineTaxes, chargeTaxes);
    }

    public Money RoundChargeAmount(decimal exactChargeAmount, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (exactChargeAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(exactChargeAmount), exactChargeAmount, "Additional charge amount cannot be negative.");
        }

        decimal rounded = NumericRounding.Round(exactChargeAmount, policy.CurrencyDisplayScale, policy.ChargeRounding);
        return Money.FromDecimalExact(rounded);
    }

    public Money CalculateChargeTaxComponent(Money chargeTaxableAmount, PercentageRate componentRate, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (chargeTaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(chargeTaxableAmount), chargeTaxableAmount, "Charge taxable amount cannot be negative.");
        }

        decimal exactTax = (chargeTaxableAmount.ToDecimal() * componentRate.ScaledValue) / LedgerDeskConstants.PercentageDivisor;
        return RoundChargeAmount(exactTax, policy);
    }

    public TaxAmount RoundIntraStateChargeTax(
        decimal exactCgst,
        decimal exactSgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        return TaxAmount.ForIntraState(
            cgst: RoundChargeAmount(exactCgst, policy),
            sgst: RoundChargeAmount(exactSgst, policy),
            cess: RoundChargeAmount(exactCess, policy),
            additionalCess: RoundChargeAmount(exactAdditionalCess, policy));
    }

    public TaxAmount RoundInterStateChargeTax(
        decimal exactIgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        return TaxAmount.ForInterState(
            igst: RoundChargeAmount(exactIgst, policy),
            cess: RoundChargeAmount(exactCess, policy),
            additionalCess: RoundChargeAmount(exactAdditionalCess, policy));
    }

    public InvoiceRoundOffResult ApplyInvoiceRoundOff(Money preRoundTotal, RoundingPolicySnapshot policy)
    {
        Guard.NotNull(policy);

        if (policy.InvoiceRoundOffMode == InvoiceRoundOffMode.Disabled || preRoundTotal.IsZero)
        {
            return new InvoiceRoundOffResult(preRoundTotal, preRoundTotal, Money.Zero);
        }

        decimal increment = policy.InvoiceRoundOffIncrement.ToDecimal();
        decimal quotient = preRoundTotal.ToDecimal() / increment;

        decimal roundedSteps = policy.InvoiceRoundOffMode switch
        {
            // AwayFromZero ensures symmetric midpoint behavior for positive invoices and negative credit notes
            InvoiceRoundOffMode.Nearest => decimal.Round(quotient, 0, MidpointRounding.AwayFromZero),
            InvoiceRoundOffMode.Floor => decimal.Floor(quotient),
            InvoiceRoundOffMode.Ceiling => decimal.Ceiling(quotient),
            _ => throw new ArgumentOutOfRangeException(nameof(policy), policy.InvoiceRoundOffMode, "Unsupported invoice round-off mode.")
        };

        decimal roundedCurrency = roundedSteps * increment;
        Money roundedTotal = Money.FromDecimalExact(roundedCurrency);
        Money residual = roundedTotal - preRoundTotal;

        return new InvoiceRoundOffResult(preRoundTotal, roundedTotal, residual);
    }

    public Money PreserveExactPostingAmount(Money persistedAmount) => persistedAmount;

    public bool IsJournalBalancedExactly(IEnumerable<Money> debits, IEnumerable<Money> credits)
    {
        Guard.NotNull(debits);
        Guard.NotNull(credits);

        decimal debitTicks = 0m;
        foreach (Money debit in debits)
        {
            if (debit.IsNegative)
            {
                throw new ArgumentOutOfRangeException(nameof(debits), debit, "Journal debit amounts cannot be negative.");
            }

            debitTicks += debit.ScaledValue;
        }

        decimal creditTicks = 0m;
        foreach (Money credit in credits)
        {
            if (credit.IsNegative)
            {
                throw new ArgumentOutOfRangeException(nameof(credits), credit, "Journal credit amounts cannot be negative.");
            }

            creditTicks += credit.ScaledValue;
        }

        // Context 7 invariant: exact 0-tick balance with zero rounding
        return debitTicks == creditTicks;
    }

    public string FormatForDisplay(
        Money amount,
        RoundingPolicySnapshot policy,
        string? currencySymbol = null,
        IFormatProvider? formatProvider = null)
    {
        Guard.NotNull(policy);
        return amount.Format(policy.CurrencyDisplayScale, currencySymbol, formatProvider);
    }

    private static void Accumulate(
        IEnumerable<TaxAmount> taxes,
        ref decimal cgstTicks,
        ref decimal sgstTicks,
        ref decimal igstTicks,
        ref decimal cessTicks,
        ref decimal additionalCessTicks)
    {
        foreach (TaxAmount tax in taxes)
        {
            cgstTicks += tax.Cgst.ScaledValue;
            sgstTicks += tax.Sgst.ScaledValue;
            igstTicks += tax.Igst.ScaledValue;
            cessTicks += tax.Cess.ScaledValue;
            additionalCessTicks += tax.AdditionalCess.ScaledValue;
        }
    }
}

