namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Multi-company factory contract owned by <c>LedgerDesk.Application</c> for opening
/// workspace-lock-coordinated, schema-readiness-verified <see cref="IUnitOfWork"/> instances.
/// </summary>
public interface IUnitOfWorkFactory
{
    /// <summary>
    /// Acquires the workspace lock, verifies registry schema readiness, and returns a
    /// <see cref="IUnitOfWork"/> that retains the lock until disposed.
    /// </summary>
    Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates caller ownership of <paramref name="heldWorkspaceLock"/>, verifies registry schema
    /// readiness, and returns a <see cref="IUnitOfWork"/> bound to the caller's lock without
    /// taking ownership of its disposal.
    /// </summary>
    Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acquires the workspace lock, verifies company schema readiness for <paramref name="companyId"/>,
    /// and returns a <see cref="IUnitOfWork"/> that retains the lock until disposed.
    /// </summary>
    Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates caller ownership of <paramref name="heldWorkspaceLock"/>, verifies company schema
    /// readiness for <paramref name="companyId"/>, and returns a <see cref="IUnitOfWork"/> bound to
    /// the caller's lock without taking ownership of its disposal.
    /// </summary>
    Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);
}

