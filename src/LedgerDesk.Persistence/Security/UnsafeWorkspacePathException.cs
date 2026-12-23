namespace LedgerDesk.Persistence.Security;

/// <summary>
/// Raised when a candidate workspace, database, or archive path violates LedgerDesk's
/// canonical containment, UUID v4, reparse-point, or volume-identity security invariants.
/// </summary>
public sealed class UnsafeWorkspacePathException : InvalidOperationException
{
    public UnsafeWorkspacePathException(
        string failureCode,
        string message,
        string? candidatePath = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? "PATH_UNSAFE" : failureCode;
        CandidatePath = candidatePath;
    }

    /// <summary>
    /// Machine-readable failure classification code (e.g. <c>PATH_REPARSE_POINT</c>, <c>PATH_INVALID_UUID</c>).
    /// </summary>
    public string FailureCode { get; }

    /// <summary>
    /// The rejected path or identifier value, when available.
    /// </summary>
    public string? CandidatePath { get; }
}

