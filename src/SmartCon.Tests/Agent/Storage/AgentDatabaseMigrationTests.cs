using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using SmartCon.Agent.Services.Storage;
using SmartCon.Core.Services.Agent.Storage;
using Xunit;

namespace SmartCon.Tests.Agent.Storage;

public sealed class AgentDatabaseMigrationTests
{
    [Fact]
    public void Initialize_FreshDatabase_AppliesLatestSchema()
    {
        using var fixture = new DatabaseFixture();

        fixture.Database.Initialize();

        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.True(TableExists(fixture.DatabasePath, "compactions"));
        Assert.True(TableExists(fixture.DatabasePath, "tool_result_blobs"));
        Assert.True(TableExists(fixture.DatabasePath, "working_states"));
        Assert.True(TableExists(fixture.DatabasePath, "filter_snapshots"));
        Assert.True(ColumnExists(fixture.DatabasePath, "job_items", "not_verifiable"));

        foreach (var column in new[]
                 {
                     "cached_tokens", "cache_write_tokens", "latency_ms",
                     "status", "request_id", "compaction_id", "estimated_prompt_tokens"
                 })
        {
            Assert.True(ColumnExists(fixture.DatabasePath, "token_usage", column));
        }

        Assert.True(ColumnExists(fixture.DatabasePath, "messages", "turn_id"));
        Assert.True(ColumnExists(fixture.DatabasePath, "tool_calls", "repairs_json"));
        Assert.True(ColumnExists(fixture.DatabasePath, "job_items", "is_saved"));
        Assert.True(ColumnExists(fixture.DatabasePath, "sessions", "frozen_tools_json"));
        Assert.True(ColumnExists(fixture.DatabasePath, "sessions", "sent_skills_json"));
        Assert.True(IndexExists(fixture.DatabasePath, "ix_tool_result_blobs_expires"));
    }

    [Fact]
    public void Initialize_LegacyV8Blobs_MigratesCompositePkWithoutDataLoss()
    {
        using var fixture = new DatabaseFixture();
        CreateLegacyDatabase(fixture.DatabasePath, upToVersion: 8);
        using (var connection = Open(fixture.DatabasePath))
        {
            Execute(connection, @"
INSERT INTO tool_result_blobs (tool_call_id, session_id, result_json, created_at, expires_at)
    VALUES ('call_1', '11111111-1111-1111-1111-111111111111', '{""ok"":true}', '2026-01-01T00:00:00Z', '2099-01-01T00:00:00Z');");
        }

        fixture.Database.Initialize();

        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.True(ColumnExists(fixture.DatabasePath, "job_items", "is_saved"));
        Assert.True(IndexExists(fixture.DatabasePath, "ix_tool_result_blobs_expires"));
        using (var connection = Open(fixture.DatabasePath))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT result_json FROM tool_result_blobs WHERE tool_call_id = 'call_1';";
            Assert.Equal("{\"ok\":true}", cmd.ExecuteScalar() as string);
        }
    }

    [Fact]
    public void Initialize_CorruptDatabaseFile_QuarantinesAndRecreatesCleanDatabase()
    {
        using var fixture = new DatabaseFixture();
        File.WriteAllBytes(fixture.DatabasePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });

        fixture.Database.Initialize();

        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.Single(Directory.GetFiles(fixture.DirectoryPath, "*.corrupt-*"));
    }

    [Fact]
    public void Initialize_LegacyV2_CreatesBackupAndKeepsData()
    {
        using var fixture = new DatabaseFixture();
        CreateLegacyDatabase(fixture.DatabasePath, upToVersion: 2);
        InsertLegacySessionAndMessage(fixture.DatabasePath);

        fixture.Database.Initialize();

        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.Equal("hello", ReadMessageContent(fixture.DatabasePath, "m1"));
        Assert.Equal(1, CountBackups(fixture.DirectoryPath, 2));
        Assert.True(TableExists(fixture.DatabasePath, "compactions"));

        fixture.Database.Initialize();

        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.Equal(1, CountBackups(fixture.DirectoryPath, 2));
        Assert.Equal("hello", ReadMessageContent(fixture.DatabasePath, "m1"));
    }

    [Fact]
    public void Initialize_StaleV3WithoutNewColumn_MigratesAndSelfHeals()
    {
        using var fixture = new DatabaseFixture();
        CreateStaleV3Database(fixture.DatabasePath);
        Assert.False(ColumnExists(fixture.DatabasePath, "token_usage", "estimated_prompt_tokens"));

        fixture.Database.Initialize();

        // v4 is a real upgrade, so the backup policy applies; the missing v3
        // column is repaired by self-heal on top of the new version.
        Assert.True(ColumnExists(fixture.DatabasePath, "token_usage", "estimated_prompt_tokens"));
        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.Equal(1, CountBackups(fixture.DirectoryPath, 3));

        fixture.Database.Initialize();

        Assert.True(ColumnExists(fixture.DatabasePath, "token_usage", "estimated_prompt_tokens"));
        Assert.Equal(AgentSchema.CurrentVersion, ReadUserVersion(fixture.DatabasePath));
        Assert.Equal(1, CountBackups(fixture.DirectoryPath, 3));
    }

    [Fact]
    public void Initialize_NewerSchemaVersion_LeavesDatabaseUntouched()
    {
        using var fixture = new DatabaseFixture();
        using (var connection = Open(fixture.DatabasePath))
        {
            Execute(connection, "PRAGMA user_version=99;");
        }

        fixture.Database.Initialize();

        Assert.Equal(99, ReadUserVersion(fixture.DatabasePath));
        Assert.False(TableExists(fixture.DatabasePath, "sessions"));
    }

    [Fact]
    public void Initialize_FailingMigration_RollsBackToPreviousVersion()
    {
        using var fixture = new DatabaseFixture();
        var migrations = new[]
        {
            AgentSchema.All.Single(migration => migration.Version == 1),
            new AgentSchemaMigration
            {
                Version = 2,
                Name = "broken",
                Statements = new[]
                {
                    new AgentSchemaStatement { Sql = "THIS IS NOT SQL" }
                }
            }
        };
        var database = new AgentDatabase(fixture.DatabasePath, migrations);

        Assert.Throws<SqliteException>(() => database.Initialize());

        Assert.Equal(1, ReadUserVersion(fixture.DatabasePath));
        Assert.True(TableExists(fixture.DatabasePath, "sessions"));
        Assert.False(TableExists(fixture.DatabasePath, "agent_feedback"));
    }

    [Fact]
    public void Initialize_FreshDatabase_EnablesIncrementalAutoVacuumAndPrunesOldData()
    {
        using var fixture = new DatabaseFixture();
        fixture.Database.Initialize();

        using (var connection = Open(fixture.DatabasePath))
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA auto_vacuum;";
            Assert.Equal(2, Convert.ToInt32(pragma.ExecuteScalar(), CultureInfo.InvariantCulture));

            var oldStamp = DateTime.UtcNow.AddDays(-120).ToString("O", CultureInfo.InvariantCulture);
            var recentStamp = DateTime.UtcNow.AddDays(-5).ToString("O", CultureInfo.InvariantCulture);

            Execute(connection,
                $"INSERT INTO audit_log (ts, tool, args_hash, result) VALUES ('{oldStamp}', 't1', 'h1', 'ok');");
            Execute(connection,
                $"INSERT INTO audit_log (ts, tool, args_hash, result) VALUES ('{recentStamp}', 't2', 'h2', 'ok');");

            Execute(connection,
                $"INSERT INTO sessions (id, document_id, title, created_at, updated_at) VALUES ('s-old', 'doc', 'Old', '{oldStamp}', '{oldStamp}');");
            Execute(connection,
                $"INSERT INTO sessions (id, document_id, title, created_at, updated_at) VALUES ('s-new', 'doc', 'New', '{recentStamp}', '{recentStamp}');");

            Execute(connection,
                $"INSERT INTO messages (id, session_id, role, content, attachments_json, created_at) VALUES ('m-old', 's-old', 'user', 'hi', '[{{\"data\":\"abc\"}}]', '{oldStamp}');");
            Execute(connection,
                $"INSERT INTO messages (id, session_id, role, content, attachments_json, created_at) VALUES ('m-new', 's-new', 'user', 'hi', '[{{\"data\":\"xyz\"}}]', '{recentStamp}');");

            Execute(connection,
                $"INSERT INTO tool_calls (id, session_id, tool_name, arguments_json, status, created_at) VALUES ('tc-old', 's-old', 'get_info', '{{}}', 'ok', '{oldStamp}');");
            Execute(connection,
                $"INSERT INTO tool_calls (id, session_id, tool_name, arguments_json, status, created_at) VALUES ('tc-new', 's-new', 'get_info', '{{}}', 'ok', '{recentStamp}');");
        }

        // Повторный Initialize имитирует очередной запуск плагина и запускает MaintainStorage.
        fixture.Database.Initialize();

        using (var connection = Open(fixture.DatabasePath))
        {
            using var auditCmd = connection.CreateCommand();
            auditCmd.CommandText = "SELECT COUNT(*), MIN(tool) FROM audit_log;";
            using (var reader = auditCmd.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal("t2", reader.GetString(1));
            }

            using var tcCmd = connection.CreateCommand();
            tcCmd.CommandText = "SELECT COUNT(*), MIN(id) FROM tool_calls;";
            using (var reader = tcCmd.ExecuteReader())
            {
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal("tc-new", reader.GetString(1));
            }

            using var msgOldCmd = connection.CreateCommand();
            msgOldCmd.CommandText = "SELECT attachments_json FROM messages WHERE id = 'm-old';";
            Assert.Equal(DBNull.Value, msgOldCmd.ExecuteScalar());

            using var msgNewCmd = connection.CreateCommand();
            msgNewCmd.CommandText = "SELECT attachments_json FROM messages WHERE id = 'm-new';";
            Assert.Equal("[{\"data\":\"xyz\"}]", msgNewCmd.ExecuteScalar() as string);
        }
    }

    private static void CreateLegacyDatabase(string databasePath, int upToVersion)
    {
        using var connection = Open(databasePath);
        using var transaction = connection.BeginTransaction();
        foreach (var migration in AgentSchema.All
                     .Where(migration => migration.Version <= upToVersion)
                     .OrderBy(migration => migration.Version))
        {
            foreach (var statement in migration.Statements)
                Execute(connection, statement.Sql, transaction);

            Execute(connection, "PRAGMA user_version=" + migration.Version + ";", transaction);
        }

        transaction.Commit();
    }

    /// <summary>
    /// Simulates a database created by an intermediate build: user_version says 3
    /// but the <c>estimated_prompt_tokens</c> column is missing (MEDIUM-3).
    /// </summary>
    private static void CreateStaleV3Database(string databasePath)
    {
        using var connection = Open(databasePath);
        using var transaction = connection.BeginTransaction();
        foreach (var migration in AgentSchema.All
                     .Where(migration => migration.Version <= 3)
                     .OrderBy(migration => migration.Version))
        {
            foreach (var statement in migration.Statements)
            {
                if (string.Equals(statement.Column, "estimated_prompt_tokens", StringComparison.Ordinal))
                    continue;

                Execute(connection, statement.Sql, transaction);
            }

            Execute(connection, "PRAGMA user_version=" + migration.Version + ";", transaction);
        }

        transaction.Commit();
    }

    private static void InsertLegacySessionAndMessage(string databasePath)
    {
        using var connection = Open(databasePath);
        Execute(connection, @"
INSERT INTO sessions (id, document_id, title, created_at, updated_at)
    VALUES ('s1', 'doc-1', 'Legacy', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');");
        Execute(connection, @"
INSERT INTO messages (id, session_id, role, content, created_at)
    VALUES ('m1', 's1', 'user', 'hello', '2026-01-01T00:00:00Z');");
    }

    private static int CountBackups(string directory, int fromVersion) =>
        Directory.GetFiles(directory, "*.bak-v" + fromVersion + "-*").Length;

    private static int ReadUserVersion(string databasePath)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string? ReadMessageContent(string databasePath, string messageId)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content FROM messages WHERE id = $id;";
        command.Parameters.AddWithValue("$id", messageId);
        return command.ExecuteScalar() as string;
    }

    private static bool TableExists(string databasePath, string table)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool IndexExists(string databasePath, string indexName)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
        command.Parameters.AddWithValue("$name", indexName);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool ColumnExists(string databasePath, string table, string column)
    {
        using var connection = Open(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(\"" + table + "\");";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static SqliteConnection Open(string databasePath)
    {
        var connection = new SqliteConnection("Data Source=" + databasePath);
        connection.Open();
        return connection;
    }

    private static void Execute(
        SqliteConnection connection,
        string sql,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
            command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private sealed class DatabaseFixture : IDisposable
    {
        public DatabaseFixture()
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "smartcon-agent-migration-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            DatabasePath = Path.Combine(DirectoryPath, "agent.db");
            Database = new AgentDatabase(DatabasePath);
        }

        public string DirectoryPath { get; }

        public string DatabasePath { get; }

        public AgentDatabase Database { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
