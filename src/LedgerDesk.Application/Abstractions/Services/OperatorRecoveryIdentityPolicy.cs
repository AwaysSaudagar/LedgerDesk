namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Explicit provenance classification for operator identity recorded in provisioning and P3 recovery
/// audit payloads (<c>DEC-P10-07.4</c> Option A, <c>DEC-P10-07.6</c> Option A).
/// <see cref="SelfAttested"/> and <see cref="WindowsProcessIdentity"/> MUST NEVER be represented
/// as cryptographically authenticated human identity (<c>authenticationVerified = false</c>).
/// </summary>
public enum AuditActorIdentitySource
{
    SelfAttested = 0,
    WindowsProcessIdentity = 1,
    AuthenticatedUser = 2
}

/// <summary>
/// Caller-supplied actor metadata for P3 recovery operations.
/// </summary>
public sealed record OperatorRecoveryActor(
    string ActorId,
    AuditActorIdentitySource IdentitySource);

/// <summary>
/// Context supplied to <see cref="IOperatorRecoveryAuthorizationPolicy.AuthorizeInitialActivationAsync"/>
/// during Shape A P3 Phase 2 activation.
/// </summary>
public sealed record OperatorRecoveryActivationAuthorizationContext(
    string CompanyId,
    OperatorRecoveryActor Actor,
    string Reason,
    string ReviewStateFingerprint);

/// <summary>
/// Context supplied to <see cref="IOperatorRecoveryAuthorizationPolicy.EvaluateRetryContinuationAsync"/>
/// during Shape B retry (Branch 1) and Already-Ready reconciliation (Branch 2).
/// Evaluation is strictly transient under locked <c>DEC-P10-07.8</c> Option A and <c>DEC-P10-07.9</c> Option A.
/// </summary>
public sealed record OperatorRecoveryContinuationContext(
    string CompanyId,
    OperatorRecoveryActor RetryActor,
    long OriginalAuthorizationAuditLogId,
    string OriginalOperatorId,
    AuditActorIdentitySource OriginalIdentitySource,
    bool OriginalAuthenticationVerified,
    string OriginalAuthorizationMechanism,
    bool IsAlreadyReadyReconciliation);

/// <summary>
/// Outcome returned by <see cref="IOperatorRecoveryAuthorizationPolicy"/>.
/// </summary>
public sealed record OperatorRecoveryAuthorizationDecision
{
    public required bool IsAuthorized { get; init; }

    public required bool AuthenticationVerified { get; init; }

    public required string AuthorizationMechanism { get; init; }

    public string? DenialErrorCode { get; init; }

    public static OperatorRecoveryAuthorizationDecision Denied(
        string errorCode,
        string authorizationMechanism = "FailClosedProductionV1Policy") =>
        new()
        {
            IsAuthorized = false,
            AuthenticationVerified = false,
            AuthorizationMechanism = authorizationMechanism,
            DenialErrorCode = errorCode
        };

    public static OperatorRecoveryAuthorizationDecision Authorized(
        bool authenticationVerified,
        string authorizationMechanism) =>
        new()
        {
            IsAuthorized = true,
            AuthenticationVerified = authenticationVerified,
            AuthorizationMechanism = authorizationMechanism
        };
}

/// <summary>
/// Authorization policy gate for P3 operator-confirmed crash recovery activation and continuation
/// (<c>DEC-P10-07.4</c> Option A, Phase 10 Rev 14 Clarification A).
/// Production Desktop DI binds <see cref="FailClosedOperatorRecoveryAuthorizationPolicy"/> exclusively.
/// </summary>
public interface IOperatorRecoveryAuthorizationPolicy
{
    Task<OperatorRecoveryAuthorizationDecision> AuthorizeInitialActivationAsync(
        OperatorRecoveryActivationAuthorizationContext context,
        CancellationToken cancellationToken = default);

    Task<OperatorRecoveryAuthorizationDecision> EvaluateRetryContinuationAsync(
        OperatorRecoveryContinuationContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Sole production v1 implementation of <see cref="IOperatorRecoveryAuthorizationPolicy"/>
/// (<c>DEC-P10-07.4</c> Option A, Phase 10 Rev 14). Unconditionally rejects unauthenticated P3
/// activation and unauthenticated P3 continuation (including Branch 2 Already-Ready reconciliation)
/// until a separately designed, Product Owner-approved, and implemented authentication/authorization
/// subsystem exists.
/// </summary>
public sealed class FailClosedOperatorRecoveryAuthorizationPolicy : IOperatorRecoveryAuthorizationPolicy
{
    public Task<OperatorRecoveryAuthorizationDecision> AuthorizeInitialActivationAsync(
        OperatorRecoveryActivationAuthorizationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            OperatorRecoveryAuthorizationDecision.Denied(
                "P3_OPERATOR_AUTHORIZATION_DENIED",
                "FailClosedProductionV1Policy"));
    }

    public Task<OperatorRecoveryAuthorizationDecision> EvaluateRetryContinuationAsync(
        OperatorRecoveryContinuationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            OperatorRecoveryAuthorizationDecision.Denied(
                "P3_CONTINUATION_POLICY_REJECTED",
                "FailClosedProductionV1Policy"));
    }
}
