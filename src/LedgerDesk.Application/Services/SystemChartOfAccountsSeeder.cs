using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Deterministic root-to-leaf seeder persisting <see cref="SystemChartOfAccountsManifest.Accounts"/>
/// inside a caller-owned Company <see cref="IUnitOfWork"/> transaction (<c>DEC-P101D-01</c> Option A).
/// </summary>
internal sealed class SystemChartOfAccountsSeeder
{
    private readonly IAccountRepository _accountRepository;

    public SystemChartOfAccountsSeeder(IAccountRepository accountRepository)
    {
        _accountRepository = Guard.NotNull(accountRepository);
    }

    public async Task<IReadOnlyDictionary<string, long>> SeedAsync(
        IUnitOfWork companyUnitOfWork,
        DateTimeOffset seedUtc,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(companyUnitOfWork);

        IReadOnlyList<SystemAccountDefinition> definitions = SystemChartOfAccountsManifest.Accounts;
        if (definitions.Count != 40)
        {
            throw ApplicationServiceException.FromCode("PROVISIONING_MANIFEST_INVALID");
        }

        Dictionary<string, long> codeToId = new(definitions.Count, StringComparer.Ordinal);
        HashSet<string> pendingCodes = new(definitions.Select(static d => d.AccountCode), StringComparer.Ordinal);
        if (pendingCodes.Count != definitions.Count)
        {
            throw ApplicationServiceException.FromCode("PROVISIONING_MANIFEST_INVALID");
        }

        List<SystemAccountDefinition> remaining = [.. definitions];
        while (remaining.Count > 0)
        {
            bool progressed = false;

            for (int i = 0; i < remaining.Count;)
            {
                SystemAccountDefinition def = remaining[i];
                if (def.ParentAccountCode is not null && !codeToId.ContainsKey(def.ParentAccountCode))
                {
                    i++;
                    continue;
                }

                long? parentId = def.ParentAccountCode is null
                    ? null
                    : codeToId[def.ParentAccountCode];

                long createdId = await _accountRepository
                    .CreateAsync(
                        companyUnitOfWork,
                        new AccountRecord
                        {
                            AccountCode = def.AccountCode,
                            AccountName = def.AccountName,
                            ParentAccountId = parentId,
                            AccountClass = def.AccountClass,
                            AccountSubType = def.AccountSubType,
                            NormalSide = def.NormalSide,
                            IsSystem = true,
                            IsActive = true,
                            CreatedAtUtc = seedUtc,
                            UpdatedAtUtc = seedUtc
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                codeToId.Add(def.AccountCode, createdId);
                remaining.RemoveAt(i);
                progressed = true;
            }

            if (!progressed)
            {
                throw ApplicationServiceException.FromCode("PROVISIONING_MANIFEST_INVALID");
            }
        }

        return codeToId;
    }
}
