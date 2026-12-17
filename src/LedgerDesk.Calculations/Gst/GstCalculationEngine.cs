using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Rounding;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Gst;

/// <summary>
/// Pure, deterministic implementation of <see cref="IGstCalculationEngine"/> (<c>TAX-SPEC-7.5.3 §1–§3</c>).
/// Adheres strictly to approved decisions <c>DEC-M224-01</c> through <c>DEC-M224-05</c>.
/// </summary>
public sealed class GstCalculationEngine : IGstCalculationEngine
{
    // Five Indian Union Territories without legislature where UTGST applies instead of SGST (DEC-M224-01).
    // Delhi (07), Puducherry (34), and Jammu & Kashmir (01) have legislatures and levy SGST.
    private static readonly HashSet<string> UtgstOnlyStateCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "04", // Chandigarh
        "26", // Dadra & Nagar Haveli and Daman & Diu
        "31", // Lakshadweep
        "35", // Andaman & Nicobar Islands
        "38"  // Ladakh
    };

    private readonly IRoundingPolicyEngine _roundingPolicyEngine;

    public GstCalculationEngine()
        : this(new RoundingPolicyEngine())
    {
    }

    public GstCalculationEngine(IRoundingPolicyEngine roundingPolicyEngine)
    {
        _roundingPolicyEngine = Guard.NotNull(roundingPolicyEngine);
    }

    public SupplyClassification DetermineSupplyClassification(string companyStateCode, string placeOfSupplyStateCode)
    {
        string normalizedCompany = Guard.NotNullOrWhiteSpace(companyStateCode).Trim();
        string normalizedPos = Guard.NotNullOrWhiteSpace(placeOfSupplyStateCode).Trim();

        return string.Equals(normalizedCompany, normalizedPos, StringComparison.OrdinalIgnoreCase)
            ? SupplyClassification.IntraState
            : SupplyClassification.InterState;
    }

    public bool IsUtgstOnlyJurisdiction(string stateCode)
    {
        string normalized = Guard.NotNullOrWhiteSpace(stateCode).Trim();
        return UtgstOnlyStateCodes.Contains(normalized);
    }

    public TaxableLineResult CalculateLine(
        TaxableLineInput line,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot roundingPolicy)
    {
        Guard.NotNull(line);
        Guard.NotNull(roundingPolicy);

        if (!Enum.IsDefined(supplyClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(supplyClassification), supplyClassification, "Invalid supply classification.");
        }

        return line.TaxCalculationMode == TaxCalculationMode.MrpDeemedTax
            ? CalculateMrpDeemedTaxLine(line, supplyClassification, roundingPolicy)
            : CalculateActualTaxLine(line, supplyClassification, roundingPolicy);
    }

    public VoucherChargeResult CalculateCharge(
        VoucherChargeInput charge,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot roundingPolicy)
    {
        Guard.NotNull(charge);
        Guard.NotNull(roundingPolicy);

        if (!Enum.IsDefined(supplyClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(supplyClassification), supplyClassification, "Invalid supply classification.");
        }

        GstRateSpecification rate = charge.RateSpecification;
        decimal specificCessExact = rate.UnitCessAmount.ToDecimal();
        Money taxableAmount;

        if (!charge.IsTaxInclusive)
        {
            taxableAmount = _roundingPolicyEngine.RoundChargeAmount(charge.Amount.ToDecimal(), roundingPolicy);
        }
        else
        {
            decimal inclusiveTotal = charge.Amount.ToDecimal();
            if (inclusiveTotal < specificCessExact)
            {
                throw new InvalidOperationException(
                    $"Tax-inclusive charge amount ({charge.Amount}) cannot be less than fixed specific cess ({rate.UnitCessAmount}).");
            }

            decimal divisor = 1m + ((rate.TotalRate.ToPercent() + rate.CessRate.ToPercent()) / 100m);
            decimal exactTaxable = (inclusiveTotal - specificCessExact) / divisor;
            taxableAmount = _roundingPolicyEngine.RoundChargeAmount(exactTaxable, roundingPolicy);
        }

        TaxAmount chargeTax = ComputeChargeTax(taxableAmount, rate, supplyClassification, roundingPolicy);
        Money totalAmount = taxableAmount + chargeTax.TotalTax;

        return new VoucherChargeResult(
            charge.ChargeCode,
            taxableAmount,
            chargeTax,
            totalAmount,
            charge.CostTreatment,
            charge.ItcEligibility);
    }

    public VoucherTaxSummaryResult CalculateVoucher(VoucherGstCalculationRequest request)
    {
        Guard.NotNull(request);

        ValidateOutwardRegistrationTaxRules(request);
        ValidateUtgstJurisdictionLimitation(request);

        List<TaxableLineResult> lineResults = new(request.Lines.Count);
        decimal totalTaxableTicks = 0m;
        decimal preRoundTicks = 0m;

        foreach (TaxableLineInput line in request.Lines)
        {
            TaxableLineResult lineResult = CalculateLine(line, request.SupplyClassification, request.RoundingPolicy);
            lineResults.Add(lineResult);
            totalTaxableTicks += lineResult.TaxableAmount.ScaledValue;
            preRoundTicks += lineResult.LineTotal.ScaledValue;
        }

        List<VoucherChargeResult> chargeResults = new(request.Charges.Count);
        decimal totalChargesTaxableTicks = 0m;

        foreach (VoucherChargeInput charge in request.Charges)
        {
            VoucherChargeResult chargeResult = CalculateCharge(charge, request.SupplyClassification, request.RoundingPolicy);
            chargeResults.Add(chargeResult);
            totalChargesTaxableTicks += chargeResult.TaxableAmount.ScaledValue;
            preRoundTicks += chargeResult.TotalAmount.ScaledValue;
        }

        // Context 3: exact tax aggregation with zero second rounding
        TaxAmount totalTax = _roundingPolicyEngine.AggregateVoucherTaxesExactly(lineResults, chargeResults);

        // Context 6: final invoice round-off on statutory pre-round total
        Money preRoundTotal = Money.FromScaled(checked((long)preRoundTicks));
        InvoiceRoundOffResult roundOff = _roundingPolicyEngine.ApplyInvoiceRoundOff(preRoundTotal, request.RoundingPolicy);

        return new VoucherTaxSummaryResult(
            SupplyClassification: request.SupplyClassification,
            IsReverseCharge: request.IsReverseCharge,
            Lines: lineResults,
            Charges: chargeResults,
            TotalTaxableAmount: Money.FromScaled(checked((long)totalTaxableTicks)),
            TotalChargesTaxableAmount: Money.FromScaled(checked((long)totalChargesTaxableTicks)),
            TotalTax: totalTax,
            RoundOffAmount: roundOff.RoundOffResidual,
            GrandTotal: roundOff.RoundedTotal);
    }

    private TaxableLineResult CalculateActualTaxLine(
        TaxableLineInput line,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot policy)
    {
        GstRateSpecification rate = line.RateSpecification;
        decimal qtyDecimal = line.Quantity.ToDecimal();
        decimal unitPriceDecimal = line.UnitPrice.ToDecimal();
        Money grossAmount;
        Money discountAmount;

        if (!line.IsTaxInclusive)
        {
            // DEC-M224-02: exclusive gross rounded via Context 1 (CurrencyDisplayScale + LineDiscountRounding)
            decimal exactGross = qtyDecimal * unitPriceDecimal;
            grossAmount = RoundLineCommercialAmount(exactGross, policy);
            discountAmount = ResolveLineDiscount(grossAmount, grossAmount.ToDecimal(), line, policy);
        }
        else
        {
            // TAX-SPEC-7.5.3 §1.2: strip specific per-unit cess before back-calculating ExclusiveBase
            decimal exactInclusiveGross = qtyDecimal * unitPriceDecimal;
            decimal exactSpecificCess = qtyDecimal * rate.UnitCessAmount.ToDecimal();

            if (exactInclusiveGross < exactSpecificCess)
            {
                throw new InvalidOperationException(
                    $"Tax-inclusive line gross ({exactInclusiveGross}) cannot be less than fixed specific cess ({exactSpecificCess}).");
            }

            decimal divisor = 1m + ((rate.TotalRate.ToPercent() + rate.CessRate.ToPercent()) / 100m);
            decimal exactExclusiveBase = (exactInclusiveGross - exactSpecificCess) / divisor;

            // DEC-M224-02: GrossAmount = Round(ExclusiveBase), discount computed on unrounded ExclusiveBase per TAX-SPEC §1.2
            grossAmount = RoundLineCommercialAmount(exactExclusiveBase, policy);
            discountAmount = ResolveLineDiscount(grossAmount, exactExclusiveBase, line, policy);
        }

        Money taxableAmount = grossAmount - discountAmount;
        TaxAmount lineTax = ComputeLineTax(taxableAmount, line.Quantity, rate, supplyClassification, policy);
        Money lineTotal = taxableAmount + lineTax.TotalTax;

        return new TaxableLineResult(
            LineNumber: line.LineNumber,
            TaxCalculationMode: TaxCalculationMode.ActualTax,
            GrossAmount: grossAmount,
            DiscountAmount: discountAmount,
            TaxableAmount: taxableAmount,
            Tax: lineTax,
            LineTotal: lineTotal,
            DeemedTaxableBase: null);
    }

    private TaxableLineResult CalculateMrpDeemedTaxLine(
        TaxableLineInput line,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot policy)
    {
        // DEC-M224-03 & TAX-RULE-02:
        // Step 1 — Compute statutory DeemedTaxableBase and deemed tax strictly from EffectiveMrp & Quantity
        GstRateSpecification rate = line.RateSpecification;
        Money effectiveMrp = line.EffectiveMrp!.Value;
        decimal qtyDecimal = line.Quantity.ToDecimal();
        decimal unitSpecificCess = rate.UnitCessAmount.ToDecimal();

        if (effectiveMrp.ToDecimal() < unitSpecificCess)
        {
            throw new InvalidOperationException(
                $"EffectiveMrp ({effectiveMrp}) cannot be less than per-unit specific cess ({rate.UnitCessAmount}).");
        }

        decimal mrpExSpecificCess = effectiveMrp.ToDecimal() - unitSpecificCess;
        decimal divisor = 1m + ((rate.TotalRate.ToPercent() + rate.CessRate.ToPercent()) / 100m);
        decimal exactDeemedTaxableBase = (mrpExSpecificCess / divisor) * qtyDecimal;
        Money deemedTaxableBase = _roundingPolicyEngine.RoundLineTaxComponent(exactDeemedTaxableBase, policy);
        TaxAmount deemedTax = ComputeLineTax(deemedTaxableBase, line.Quantity, rate, supplyClassification, policy);

        // Step 2 — Compute commercial amounts (GrossAmount, DiscountAmount, TaxableAmount, LineTotal)
        decimal exactCommercialGross = qtyDecimal * line.UnitPrice.ToDecimal();
        Money commercialGross = RoundLineCommercialAmount(exactCommercialGross, policy);
        Money discountAmount = ResolveLineDiscount(commercialGross, commercialGross.ToDecimal(), line, policy);
        Money commercialNetAfterDiscount = commercialGross - discountAmount;

        Money taxableAmount;
        Money lineTotal;

        if (!line.IsTaxInclusive)
        {
            // Exclusive commercial pricing: buyer pays commercial net + statutory deemed tax
            taxableAmount = commercialNetAfterDiscount;
            lineTotal = taxableAmount + deemedTax.TotalTax;
        }
        else
        {
            // Inclusive commercial pricing: commercial net after discount IS total payable; enforce floor guard (TAX-RULE-02 #4)
            lineTotal = commercialNetAfterDiscount;
            if (lineTotal < deemedTax.TotalTax)
            {
                throw new InvalidOperationException(
                    $"Commercial LineTotal ({lineTotal}) cannot be less than statutory deemed tax ({deemedTax.TotalTax}) for MrpDeemedTax line {line.LineNumber} (TAX-RULE-02 #4).");
            }

            taxableAmount = lineTotal - deemedTax.TotalTax;
        }

        return new TaxableLineResult(
            LineNumber: line.LineNumber,
            TaxCalculationMode: TaxCalculationMode.MrpDeemedTax,
            GrossAmount: commercialGross,
            DiscountAmount: discountAmount,
            TaxableAmount: taxableAmount,
            Tax: deemedTax,
            LineTotal: lineTotal,
            DeemedTaxableBase: deemedTaxableBase);
    }

    private Money ResolveLineDiscount(
        Money roundedGrossAmount,
        decimal exactDiscountBase,
        TaxableLineInput line,
        RoundingPolicySnapshot policy)
    {
        Money discount;
        if (line.DiscountRate.HasValue)
        {
            decimal exactDiscount = (exactDiscountBase * line.DiscountRate.Value.ScaledValue) / LedgerDeskConstants.PercentageDivisor;
            discount = _roundingPolicyEngine.RoundLineDiscount(exactDiscount, policy);
        }
        else if (line.ExplicitDiscountAmount.HasValue)
        {
            if (line.ExplicitDiscountAmount.Value > roundedGrossAmount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(line),
                    line.ExplicitDiscountAmount.Value,
                    $"ExplicitDiscountAmount ({line.ExplicitDiscountAmount.Value}) cannot exceed line gross amount ({roundedGrossAmount}).");
            }

            discount = _roundingPolicyEngine.RoundLineDiscount(line.ExplicitDiscountAmount.Value.ToDecimal(), policy);
        }
        else
        {
            discount = Money.Zero;
        }

        if (discount > roundedGrossAmount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(line),
                discount,
                $"Calculated line discount ({discount}) exceeds line gross amount ({roundedGrossAmount}).");
        }

        return discount;
    }

    private TaxAmount ComputeLineTax(
        Money taxBase,
        Quantity quantity,
        GstRateSpecification rate,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot policy)
    {
        Money adValoremCess = rate.CessRate.IsZero
            ? Money.Zero
            : _roundingPolicyEngine.CalculateLineTaxComponent(taxBase, rate.CessRate, policy);
        Money specificCess = rate.UnitCessAmount.IsZero
            ? Money.Zero
            : _roundingPolicyEngine.RoundLineTaxComponent(quantity.ToDecimal() * rate.UnitCessAmount.ToDecimal(), policy);
        Money totalCess = adValoremCess + specificCess;

        if (rate.TaxType != GstTaxType.Gst || rate.TotalRate.IsZero)
        {
            return supplyClassification == SupplyClassification.IntraState
                ? TaxAmount.ForIntraState(Money.Zero, Money.Zero, totalCess)
                : TaxAmount.ForInterState(Money.Zero, totalCess);
        }

        if (supplyClassification == SupplyClassification.IntraState)
        {
            Money cgst = _roundingPolicyEngine.CalculateLineTaxComponent(taxBase, rate.CgstRate, policy);
            Money sgst = _roundingPolicyEngine.CalculateLineTaxComponent(taxBase, rate.SgstRate, policy);
            return TaxAmount.ForIntraState(cgst, sgst, totalCess);
        }

        Money igst = _roundingPolicyEngine.CalculateLineTaxComponent(taxBase, rate.IgstRate, policy);
        return TaxAmount.ForInterState(igst, totalCess);
    }

    private TaxAmount ComputeChargeTax(
        Money chargeTaxableAmount,
        GstRateSpecification rate,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot policy)
    {
        Money adValoremCess = rate.CessRate.IsZero
            ? Money.Zero
            : _roundingPolicyEngine.CalculateChargeTaxComponent(chargeTaxableAmount, rate.CessRate, policy);
        Money specificCess = rate.UnitCessAmount.IsZero
            ? Money.Zero
            : _roundingPolicyEngine.RoundChargeAmount(rate.UnitCessAmount.ToDecimal(), policy);
        Money totalCess = adValoremCess + specificCess;

        if (rate.TaxType != GstTaxType.Gst || rate.TotalRate.IsZero)
        {
            return supplyClassification == SupplyClassification.IntraState
                ? TaxAmount.ForIntraState(Money.Zero, Money.Zero, totalCess)
                : TaxAmount.ForInterState(Money.Zero, totalCess);
        }

        if (supplyClassification == SupplyClassification.IntraState)
        {
            Money cgst = _roundingPolicyEngine.CalculateChargeTaxComponent(chargeTaxableAmount, rate.CgstRate, policy);
            Money sgst = _roundingPolicyEngine.CalculateChargeTaxComponent(chargeTaxableAmount, rate.SgstRate, policy);
            return TaxAmount.ForIntraState(cgst, sgst, totalCess);
        }

        Money igst = _roundingPolicyEngine.CalculateChargeTaxComponent(chargeTaxableAmount, rate.IgstRate, policy);
        return TaxAmount.ForInterState(igst, totalCess);
    }

    private static Money RoundLineCommercialAmount(decimal exactAmount, RoundingPolicySnapshot policy)
    {
        decimal rounded = NumericRounding.Round(exactAmount, policy.CurrencyDisplayScale, policy.LineDiscountRounding);
        return Money.FromDecimalExact(rounded);
    }

    private static void ValidateOutwardRegistrationTaxRules(VoucherGstCalculationRequest request)
    {
        // DEC-M224-04 (Option A): Enforce GST prohibition strictly on outward Sale for Composition & Unregistered companies.
        // Do NOT automatically block SalesReturn (e.g., return against an earlier Regular-regime invoice).
        if (request.VoucherType != VoucherType.Sale)
        {
            return;
        }

        if (request.CompanyRegistrationType is not (GstRegistrationType.Composition or GstRegistrationType.Unregistered))
        {
            return;
        }

        foreach (TaxableLineInput line in request.Lines)
        {
            if (HasAnyGstOrCessLevy(line.RateSpecification))
            {
                throw new InvalidOperationException(
                    $"Company with GstRegistrationType.{request.CompanyRegistrationType} cannot levy GST/Cess on outward Sale line {line.LineNumber} (TAX-SPEC-7.5.3 §1.3).");
            }
        }

        foreach (VoucherChargeInput charge in request.Charges)
        {
            if (HasAnyGstOrCessLevy(charge.RateSpecification))
            {
                throw new InvalidOperationException(
                    $"Company with GstRegistrationType.{request.CompanyRegistrationType} cannot levy GST/Cess on outward Sale charge '{charge.ChargeCode}' (TAX-SPEC-7.5.3 §1.3).");
            }
        }
    }

    private void ValidateUtgstJurisdictionLimitation(VoucherGstCalculationRequest request)
    {
        // DEC-M224-01: Mandatory PlaceOfSupplyStateCode prevents bypassing UTGST checks.
        // Never silently map UTGST to SGST for the 5 UTs without legislature (04, 26, 31, 35, 38).
        string posStateCode = Guard.NotNullOrWhiteSpace(request.PlaceOfSupplyStateCode, nameof(request.PlaceOfSupplyStateCode)).Trim();

        if (request.SupplyClassification != SupplyClassification.IntraState
            || !IsUtgstOnlyJurisdiction(posStateCode))
        {
            return;
        }

        bool hasTaxableGst = request.Lines.Any(static l => l.RateSpecification.TaxType == GstTaxType.Gst && !l.RateSpecification.TotalRate.IsZero)
                             || request.Charges.Any(static c => c.RateSpecification.TaxType == GstTaxType.Gst && !c.RateSpecification.TotalRate.IsZero);

        if (hasTaxableGst)
        {
            throw new NotSupportedException(
                $"Taxable intra-state supplies in Union Territory state code '{posStateCode}' require UTGST, which is an explicit v1 limitation (DEC-M224-01). Inter-state IGST and non-taxable supplies remain supported.");
        }
    }

    private static bool HasAnyGstOrCessLevy(GstRateSpecification rate) =>
        rate.TaxType == GstTaxType.Gst
        || !rate.TotalRate.IsZero
        || !rate.CessRate.IsZero
        || !rate.UnitCessAmount.IsZero;
}

