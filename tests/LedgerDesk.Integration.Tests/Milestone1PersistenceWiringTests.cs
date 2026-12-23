using System.Globalization;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests;

public sealed class Milestone1PersistenceWiringTests
{
    [Fact]
    public async Task SqliteConnectionFactory_ConfiguresMandatoryPragmas_AndUnitOfWorkCommitsCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"ld_m1_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            SqliteWorkspaceOptions options = new(tempRoot);
            SqliteConnectionFactory factory = new(options);
            string canonicalDbPath = factory.RegistryDatabasePath;

            await using (SqliteConnection conn = await factory.OpenConnectionAsync(canonicalDbPath))
            {
                await using SqliteCommand walCmd = conn.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode;";
                string? journalMode = Convert.ToString(
                    await walCmd.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture);
                Assert.Equal("wal", journalMode, StringComparer.OrdinalIgnoreCase);

                await using SqliteCommand fkCmd = conn.CreateCommand();
                fkCmd.CommandText = "PRAGMA foreign_keys;";
                long fk = Convert.ToInt64(
                    await fkCmd.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture);
                Assert.Equal(1L, fk);

                await using SqliteCommand syncCmd = conn.CreateCommand();
                syncCmd.CommandText = "PRAGMA synchronous;";
                long sync = Convert.ToInt64(
                    await syncCmd.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture);
                Assert.Equal(2L, sync);

                await using SqliteCommand tempStoreCmd = conn.CreateCommand();
                tempStoreCmd.CommandText = "PRAGMA temp_store;";
                long tempStore = Convert.ToInt64(
                    await tempStoreCmd.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture);
                Assert.Equal(2L, tempStore);
            }

            await using (SqliteUnitOfWork uow = new(factory, canonicalDbPath))
            {
                Assert.False(uow.HasActiveTransaction);
                await uow.BeginImmediateAsync();
                Assert.True(uow.HasActiveTransaction);
                await uow.CommitAsync();
                Assert.False(uow.HasActiveTransaction);

                await uow.BeginImmediateAsync();
                Assert.True(uow.HasActiveTransaction);
                await uow.RollbackAsync();
                Assert.False(uow.HasActiveTransaction);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
