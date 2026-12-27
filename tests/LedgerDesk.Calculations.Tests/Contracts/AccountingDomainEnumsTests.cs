using LedgerDesk.Domain;
using LedgerDesk.Domain.Accounting;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Contracts;

public sealed class AccountingDomainEnumsTests
{
    [Fact]
    public void Po1_ChequeWorkflowDeferred_NoChequeModesActionsOrEnumMembersExistInDomain()
    {
        // ADR-001 PO-1 + DEC-P9-05 Option A: PaymentMode has strictly 5 v1 modes (zero Cheque)
        Assert.Equal(
            [PaymentMode.Cash, PaymentMode.BankTransfer, PaymentMode.Upi, PaymentMode.Card, PaymentMode.SettlementAdjustment],
            Enum.GetValues<PaymentMode>());

        // ADR-001 PO-1: JournalPostingAction has strictly Post and Reverse (no ChequeClear/ChequeBounce)
        Assert.Equal(
            [JournalPostingAction.Post, JournalPostingAction.Reverse],
            Enum.GetValues<JournalPostingAction>());

        // No enum type or member in LedgerDesk.Domain may contain "Cheque"
        Type[] domainEnums = typeof(DomainAssemblyMarker).Assembly
            .GetTypes()
            .Where(static t => t.IsEnum)
            .ToArray();

        Assert.NotEmpty(domainEnums);
        foreach (Type enumType in domainEnums)
        {
            Assert.DoesNotContain("Cheque", enumType.Name, StringComparison.OrdinalIgnoreCase);
            foreach (string name in Enum.GetNames(enumType))
            {
                Assert.DoesNotContain("Cheque", name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void CoreAccountingTaxInventoryAndWithholdingEnums_MatchAuthoritativeCatalog()
    {
        Assert.Equal(5, Enum.GetValues<VoucherType>().Length);
        Assert.Equal(5, Enum.GetValues<DocumentStatus>().Length);
        Assert.Equal(5, Enum.GetValues<PaymentSettlementStatus>().Length);
        Assert.Equal(7, Enum.GetValues<SettlementClassification>().Length);
        Assert.Equal(5, Enum.GetValues<GstTaxType>().Length);
        Assert.Equal(2, Enum.GetValues<TaxCalculationMode>().Length);
        Assert.Equal(6, Enum.GetValues<ItcEligibility>().Length);
        Assert.Equal(3, Enum.GetValues<ChargeCostTreatment>().Length);
        Assert.Equal(2, Enum.GetValues<StatutoryRegime>().Length);
        Assert.Equal(2, Enum.GetValues<WithholdingTaxKind>().Length);
        Assert.Equal(5, Enum.GetValues<WithholdingTriggerEventType>().Length);
        Assert.Equal(8, Enum.GetValues<StockMovementType>().Length);
        Assert.Equal(6, Enum.GetValues<StockAllocationKind>().Length);
        Assert.Equal(2, Enum.GetValues<StockCostingMethod>().Length);

        // MasterDataEnums.cs (DEC-P93B3-02 Option A)
        Assert.Equal(4, Enum.GetValues<CompanySettingValueType>().Length);
        Assert.Equal(10, Enum.GetValues<DocumentSeriesType>().Length);
        Assert.Equal(2, Enum.GetValues<DocumentSeriesResetPolicy>().Length);
        Assert.Equal(3, Enum.GetValues<PartyRole>().Length);

        // P9.3c-2 Ledger Enums (DEC-P93C-03, DEC-P93C-06)
        Assert.Equal(4, Enum.GetValues<StockMovementSourceType>().Length);
        Assert.Equal(8, Enum.GetValues<JournalEntrySourceType>().Length);
        Assert.Equal(3, Enum.GetValues<WithholdingEventStatus>().Length);
    }
}

