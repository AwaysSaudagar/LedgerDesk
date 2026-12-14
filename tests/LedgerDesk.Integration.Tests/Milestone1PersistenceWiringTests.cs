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
            string probeDbPath = Path.Combine(tempRoot, "probe.db");

            await using (SqliteConnection conn = await factory.OpenConnectionAsync(probeDbPath))
            {
                await using SqliteCommand walCmd = conn.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode;";
                string? journalMode = Convert.ToString(
                    await walCmd.ExecuteScalarAsync(),
                    System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal("wal", journalMode, StringComparer.OrdinalIgnoreCase);

                await using SqliteCommand fkCmd = conn.CreateCommand();
                fkCmd.CommandText = "PRAGMA foreign_keys;";
                long fk = Convert.ToInt64(
                    await fkCmd.ExecuteScalarAsync(),
                    System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(1L, fk);

                await using SqliteCommand syncCmd = conn.CreateCommand();
                syncCmd.CommandText = "PRAGMA synchronous;";
                long sync = Convert.ToInt64(
                    await syncCmd.ExecuteScalarAsync(),
                    System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(2L, sync);
            }

            await using (SqliteUnitOfWork uow = new(factory, probeDbPath))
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

