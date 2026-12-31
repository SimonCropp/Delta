using System.Data.Common;

// Which of the two SQL Server markers GetLastTimeStamp reads is decided by who is asking: where
// the log ends for a login with VIEW SERVER STATE, the row version beside the change tracking
// version for one without. Every other test here signs in as the owner of the LocalDb instance,
// who has it, and reads the second marker by calling its query directly.
[NotInParallel]
public class ViewServerStateTests :
    LocalDbTestBase
{
    const string login = "DeltaWithoutViewServerState";

    [Test]
    public async Task WithViewServerState_ReadsLogEnd()
    {
        await using var database = await LocalDb();
        var connection = database.Connection;

        var timeStamp = await connection.GetLastTimeStamp();

        await Assert.That(timeStamp).IsEqualTo(await Read(connection, DeltaExtensions.ExecuteSqlLsn));
        await Assert.That(timeStamp).IsNotEqualTo(await Read(connection, DeltaExtensions.ExecuteSqlTimeStamp));
    }

    [Test]
    public async Task WithoutViewServerState_ReadsRowVersionAndChangeTracking()
    {
        await using var database = await LocalDb();
        var connectionString = await AddLogin(database);
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            var timeStamp = await connection.GetLastTimeStamp();

            // The log's end is refused to this login, so reading it here would have thrown.
            await Assert.That(timeStamp).IsEqualTo(await Read(connection, DeltaExtensions.ExecuteSqlTimeStamp));
            await Assert.That(timeStamp).IsNotEqualTo(await Read(database.Connection, DeltaExtensions.ExecuteSqlLsn));

            // A write somebody else made, to a table that is tracked, is one this login hears of.
            await using var command = database.Connection.CreateCommand();
            command.CommandText =
                $"""
                 insert into [Companies] (Id, Content)
                 values ('{Guid.NewGuid()}', 'The company')
                 """;
            await command.ExecuteNonQueryAsync();

            var changed = await connection.GetLastTimeStamp();

            await Assert.That(changed).IsNotEqualTo(timeStamp);
            await Assert.That(changed).IsEqualTo(await Read(connection, DeltaExtensions.ExecuteSqlTimeStamp));
        }
        finally
        {
            await Run(database.Connection, $"drop login [{login}]");
        }
    }

    // A login that owns this database and is nobody on the server, which is what a host signed in
    // as a managed identity is in Azure SQL. The instance outlives a test, so a login a stopped
    // run left behind is dropped first, and each run has a password of its own.
    static async Task<string> AddLogin(SqlDatabase database)
    {
        var password = $"Delta-{Guid.NewGuid():N}";
        await Run(
            database.Connection,
            $"""
             if exists (select 1 from sys.server_principals where name = '{login}')
               drop login [{login}];
             create login [{login}] with password = '{password}', check_policy = off;
             create user [{login}] for login [{login}];
             alter role db_owner add member [{login}];
             """);

        var builder = new SqlConnectionStringBuilder(database.ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = login,
            Password = password,

            // A pooled connection would still be signed in when the login is dropped.
            Pooling = false
        };
        return builder.ConnectionString;
    }

    static async Task Run(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    static async Task<string> Read(SqlConnection connection, Func<DbCommand, Cancel, Task<string>> query)
    {
        await using var command = connection.CreateCommand();
        return await query(command, Cancel.None);
    }
}
