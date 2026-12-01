using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Agent.Storage;

namespace SmartCon.Agent.Services.Storage;

public sealed class AgentDatabase
{
    private readonly IReadOnlyList<AgentSchemaMigration> _migrations;

    static AgentDatabase()
    {
        SQLitePCL.Batteries.Init();
    }

    public AgentDatabase()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SmartCon", "Agent", "agent.db"))
    {
    }

    public AgentDatabase(string databasePath)
        : this(databasePath, AgentSchema.All)
    {
    }

    public AgentDatabase(string databasePath, IReadOnlyList<AgentSchemaMigration> migrations)
    {
        DatabasePath = databasePath ?? throw new ArgumentNullException(nameof(databasePath));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
    }

    private const int SchemaVersion = AgentSchema.CurrentVersion;
    private const int MaxBackupsToKeep = 5;
    private const int RetentionDays = 90;
    private const int IncrementalVacuumPages = 200;

    public string DatabasePath { get; }

    public object WriteLock { get; } = new();

    public void Initialize()
    {
        lock (WriteLock)
        {
            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            VerifyIntegrityOrQuarantine();

            using var connection = OpenConnection();
            Execute(connection, "PRAGMA journal_mode=DELETE;");
            Execute(connection, "PRAGMA foreign_keys=ON;");

            var version = Convert.ToInt32(
                ExecuteScalar(connection, "PRAGMA user_version;"), CultureInfo.InvariantCulture);

            if (version > SchemaVersion)
            {
                SmartConLogger.Warn(
                    "Agent database schema version " + version + " is newer than supported " +
                    SchemaVersion + "; leaving it untouched [Action: upgrade SmartCon]");
                return;
            }

            if (version == SchemaVersion)
            {
                SelfHeal(connection, version);
                MaintainStorage(connection);
                SmartConLogger.Info(
                    "Agent database already up to date (v" + version + "): " +
                    Path.GetFileName(DatabasePath));
                return;
            }

            if (version > 0)
                CreateBackup(connection, version);
            else
                // Включаем инкрементальную авто-очистку страниц только до создания таблиц новой БД.
                Execute(connection, "PRAGMA auto_vacuum = INCREMENTAL;");

            var initialVersion = version;
            foreach (var migration in _migrations.OrderBy(m => m.Version))
            {
                if (migration.Version <= version)
                    continue;

                ApplyMigration(connection, migration);
                version = migration.Version;
            }

            // An older database may be marked with a version whose additive
            // column never landed (intermediate build). Repair those columns for
            // every version up to the current one, without another backup.
            if (initialVersion > 0)
                SelfHeal(connection, version);

            MaintainStorage(connection);

            if (initialVersion == 0)
            {
                SmartConLogger.Info(
                    "Agent database initialized (v" + version + "): " +
                    Path.GetFileName(DatabasePath));
            }
            else
            {
                SmartConLogger.Info(
                    "Agent database migrated from v" + initialVersion + " to v" + version + ": " +
                    Path.GetFileName(DatabasePath));
            }
        }
    }

    public SqliteConnection CreateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            ForeignKeys = true,
            // Отключаем пул соединений, чтобы файлы SQLite гарантированно закрывались при Dispose
            // и не мешали бэкапам, карантину и удалению в тестах.
            Pooling = false
        };
        return new SqliteConnection(builder.ToString());
    }

    /// <summary>
    /// Открывает соединение с SQLite и выставляет <c>PRAGMA busy_timeout=5000</c>
    /// для защиты от кратковременной конкуренции процессов Revit.
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        var connection = CreateConnection();
        connection.Open();
        Execute(connection, "PRAGMA busy_timeout=5000;");
        return connection;
    }

    private void CreateBackup(SqliteConnection source, int version)
    {
        var backupPath = DatabasePath
            + ".bak-v" + version
            + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        using (var destination = new SqliteConnection(builder.ToString()))
        {
            destination.Open();
            source.BackupDatabase(destination);
        }

        SmartConLogger.Info("Agent database backup created: " + Path.GetFileName(backupPath));
        RotateOldBackups();
    }

    private void VerifyIntegrityOrQuarantine()
    {
        if (!File.Exists(DatabasePath))
            return;

        try
        {
            if (new FileInfo(DatabasePath).Length == 0)
                return;
        }
        catch (IOException)
        {
            return;
        }

        var ok = false;
        string? detail = null;
        try
        {
            using var connection = OpenConnection();
            var result = ExecuteScalar(connection, "PRAGMA integrity_check;") as string;
            ok = string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
            if (!ok)
                detail = result ?? "unknown";
        }
        catch (Exception ex) when (ex is SqliteException || ex is IOException)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
        }

        if (ok)
            return;

        SqliteConnection.ClearAllPools();
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var corruptBase = DatabasePath + ".corrupt-" + stamp;
        MoveFileIfExists(DatabasePath, corruptBase);
        MoveFileIfExists(DatabasePath + "-journal", corruptBase + "-journal");
        MoveFileIfExists(DatabasePath + "-wal", corruptBase + "-wal");
        MoveFileIfExists(DatabasePath + "-shm", corruptBase + "-shm");

        SmartConLogger.Warn(
            "Agent database integrity check failed (" + detail + "); corrupted file moved to '" +
            Path.GetFileName(corruptBase) + "' [Action: a fresh agent database is created automatically]");
    }

    private static void MoveFileIfExists(string source, string destination)
    {
        try
        {
            if (File.Exists(source))
                File.Move(source, destination);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            SmartConLogger.Warn(
                "Agent database failed to move corrupted file '" + Path.GetFileName(source) + "': " +
                ex.Message + " [Action: remove the corrupted file manually if startup fails]");
        }
    }

    private void RotateOldBackups()
    {
        try
        {
            var directory = Path.GetDirectoryName(DatabasePath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;

            var prefix = Path.GetFileName(DatabasePath) + ".bak-";
            var backups = Directory
                .GetFiles(directory, prefix + "*")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.CreationTimeUtc)
                .ThenByDescending(info => info.Name, StringComparer.Ordinal)
                .Skip(MaxBackupsToKeep)
                .ToList();

            foreach (var old in backups)
                old.Delete();
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            SmartConLogger.Warn(
                "Agent database backup rotation failed: " + ex.Message +
                " [Action: old .bak files may be deleted manually]");
        }
    }

    /// <summary>
    /// Выполняет регламентное обслуживание БД при старте: удаляет просроченные блобы,
    /// применяет 90-дневную политику хранения старых логов и вложений и освобождает
    /// до <see cref="IncrementalVacuumPages"/> страниц через <c>PRAGMA incremental_vacuum</c>.
    /// </summary>
    private static void MaintainStorage(SqliteConnection connection)
    {
        PruneExpiredToolResultBlobs(connection);
        PruneOldRecords(connection);
        ExecuteIncrementalVacuum(connection);
    }

    /// <summary>Удаляет просроченные временные блобы результатов инструментов по полю <c>expires_at</c>.</summary>
    private static void PruneExpiredToolResultBlobs(SqliteConnection connection)
    {
        if (!HasTableAndColumns(connection, "tool_result_blobs", "expires_at"))
            return;

        using var prune = connection.CreateCommand();
        prune.CommandText =
            "DELETE FROM tool_result_blobs WHERE expires_at IS NOT NULL AND expires_at < @now;";
        prune.Parameters.AddWithValue(
            "@now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        prune.ExecuteNonQuery();
    }

    /// <summary>
    /// Удаляет записи журналов аудита и вызовов старше 90 дней и очищает тяжёлые Base64-вложения
    /// в сообщениях неактивных сессий старше 90 дней.
    /// </summary>
    private static void PruneOldRecords(SqliteConnection connection)
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays)
            .ToString("O", CultureInfo.InvariantCulture);

        if (HasTableAndColumns(connection, "audit_log", "ts"))
            ExecuteCutoffCommand(connection, "DELETE FROM audit_log WHERE ts < @cutoff;", cutoff);

        if (HasTableAndColumns(connection, "tool_calls", "created_at"))
            ExecuteCutoffCommand(connection, "DELETE FROM tool_calls WHERE created_at < @cutoff;", cutoff);

        if (HasTableAndColumns(connection, "messages", "attachments_json", "session_id")
            && HasTableAndColumns(connection, "sessions", "id", "updated_at"))
        {
            ExecuteCutoffCommand(
                connection,
                "UPDATE messages SET attachments_json = NULL " +
                "WHERE attachments_json IS NOT NULL " +
                "AND session_id IN (SELECT id FROM sessions WHERE updated_at < @cutoff);",
                cutoff);
        }
    }

    /// <summary>Проверяет наличие таблицы и всех ожидаемых колонок перед обслуживающим SQL-запросом.</summary>
    private static bool HasTableAndColumns(
        SqliteConnection connection,
        string tableName,
        params string[] requiredColumns)
    {
        using var check = connection.CreateCommand();
        check.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;";
        check.Parameters.AddWithValue("@name", tableName);
        if (Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            return false;

        if (requiredColumns.Length == 0)
            return true;

        var actualColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var info = connection.CreateCommand();
        info.CommandText = "PRAGMA table_info(\"" + tableName + "\");";
        using var reader = info.ExecuteReader();
        while (reader.Read())
            actualColumns.Add(reader.GetString(1));

        foreach (var column in requiredColumns)
        {
            if (!actualColumns.Contains(column))
                return false;
        }

        return true;
    }

    /// <summary>Выполняет SQL-команду очистки с параметром даты отсечения <paramref name="cutoff"/>.</summary>
    private static void ExecuteCutoffCommand(SqliteConnection connection, string sql, string cutoff)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@cutoff", cutoff);
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            SmartConLogger.Warn(
                "Agent database retention cleanup skipped due to SQLite error: " + ex.Message +
                " [Action: check agent.db permissions or lock state]");
        }
    }

    /// <summary>Частично возвращает свободные страницы файла БД операционной системе.</summary>
    private static void ExecuteIncrementalVacuum(SqliteConnection connection)
    {
        try
        {
            Execute(
                connection,
                "PRAGMA incremental_vacuum(" + IncrementalVacuumPages.ToString(CultureInfo.InvariantCulture) + ");");
        }
        catch (SqliteException ex)
        {
            SmartConLogger.Warn(
                "Agent database incremental vacuum skipped: " + ex.Message +
                " [Action: check agent.db integrity if warnings persist]");
        }
    }

    private static void ApplyMigration(SqliteConnection connection, AgentSchemaMigration migration)
    {
        // An immediate (write) transaction takes the write lock up front. A deferred
        // transaction would read user_version without a lock and could race another
        // SmartCon process that migrates the same database (MEDIUM-4).
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            var currentVersion = Convert.ToInt32(
                ExecuteScalar(connection, "PRAGMA user_version;", transaction),
                CultureInfo.InvariantCulture);

            if (currentVersion >= migration.Version)
            {
                // Another process applied this migration while we were waiting for
                // the write lock: re-checking inside the transaction makes it a no-op.
                transaction.Commit();
                SmartConLogger.Debug(
                    "Agent database migration v" + migration.Version +
                    " skipped: user_version is already " + currentVersion);
                return;
            }

            ApplyStatements(connection, transaction, migration);
            Execute(connection, "PRAGMA user_version=" + migration.Version + ";", transaction);
            transaction.Commit();
        }
        catch
        {
            TryRollback(transaction, migration.Version);
            throw;
        }
    }

    /// <summary>
    /// Repairs a database whose <c>user_version</c> already equals the current
    /// schema version but whose tables/columns are incomplete (a database created
    /// by an intermediate build). Applies only the current migration's statements;
    /// no backup and no user_version change (MEDIUM-3).
    /// </summary>
    private void SelfHeal(SqliteConnection connection, int version)
    {
        var migrations = _migrations
            .Where(candidate => candidate.Version <= version)
            .OrderBy(candidate => candidate.Version)
            .ToList();

        if (migrations.Count == 0)
            return;

        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            foreach (var migration in migrations)
                ApplyStatements(connection, transaction, migration);

            transaction.Commit();
            SmartConLogger.Debug(
                "Agent database schema self-heal completed for v" + version + ": " +
                Path.GetFileName(DatabasePath));
        }
        catch
        {
            TryRollback(transaction, version);
            throw;
        }
    }

    private static void ApplyStatements(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentSchemaMigration migration)
    {
        foreach (var statement in migration.Statements)
        {
            if (statement.Table is not null
                && statement.Column is not null
                && ColumnExists(connection, transaction, statement.Table, statement.Column))
            {
                continue;
            }

            if (statement.SkipIfCompositePrimaryKeyTable is not null
                && CountPrimaryKeyColumns(
                    connection, transaction, statement.SkipIfCompositePrimaryKeyTable) >= 2)
            {
                continue;
            }

            Execute(connection, statement.Sql, transaction);
        }
    }

    private static int CountPrimaryKeyColumns(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(\"" + table + "\");";

        var count = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(5) && reader.GetInt32(5) > 0)
                count++;
        }

        return count;
    }

    private static void TryRollback(SqliteTransaction transaction, int version)
    {
        try
        {
            transaction.Rollback();
        }
        catch (Exception rollbackError)
        {
            SmartConLogger.Warn(
                "Agent database rollback failed for migration v" + version + ": " +
                rollbackError.GetType().Name +
                " [Action: delete the partially migrated agent.db and restart SmartCon]");
        }
    }

    private static bool ColumnExists(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(\"" + table + "\");";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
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

    private static object? ExecuteScalar(
        SqliteConnection connection,
        string sql,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
            command.Transaction = transaction;
        return command.ExecuteScalar();
    }
}
