using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Rounding;

/// <summary>
/// Immutable result of Context 6 final invoice round-off (<c>NUM-SPEC-7.5.2 §4</c>).
/// Guarantees <c>PreRoundTotal + RoundOffResidual == RoundedTotal</c> to the exact storage tick
/// so no round-off residual can ever be silently discarded.
/// </summary>
public sealed record InvoiceRoundOffResult
{
    public InvoiceRoundOffResult(Money PreRoundTotal, Money RoundedTotal, Money RoundOffResidual)
    {
        if (PreRoundTotal + RoundOffResidual != RoundedTotal)
        {
            throw new ArgumentException(
                "Invoice round-off invariant violated: PreRoundTotal + RoundOffResidual must equal RoundedTotal exactly.",
                nameof(RoundOffResidual));
        }

        this.PreRoundTotal = PreRoundTotal;
        this.RoundedTotal = RoundedTotal;
        this.RoundOffResidual = RoundOffResidual;
    }

    public Money PreRoundTotal { get; }

    public Money RoundedTotal { get; }

    public Money RoundOffResidual { get; }

    public bool HasResidual => !RoundOffResidual.IsZero;
}

