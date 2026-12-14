using System.Runtime.CompilerServices;

namespace LedgerDesk.Domain.Common;

/// <summary>
/// Pure domain argument guard helpers with zero infrastructure dependencies.
/// </summary>
public static class Guard
{
    public static T NotNull<T>(
        T? value,
        [CallerArgumentExpression(nameof(value))] string? parameterName = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        return value;
    }

    public static string NotNullOrWhiteSpace(
        string? value,
        [CallerArgumentExpression(nameof(value))] string? parameterName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return value;
    }
}

