namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Persisted company provisioning lifecycle state stored in <c>registry.db</c>
/// (<c>companies.provisioning_state</c>, <c>DEC-P10-07</c> Option A).
/// Separates incomplete company provisioning (<see cref="Provisioning"/>) from intentional
/// business deactivation (<see cref="Ready"/> with <c>is_active = 0</c>).
/// </summary>
public enum CompanyProvisioningState
{
    Provisioning = 0,
    Ready = 1
}
