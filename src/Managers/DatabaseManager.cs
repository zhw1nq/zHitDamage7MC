using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwiftlyS2.Shared;
using zHitDamage7MC.Config;

namespace zHitDamage7MC.Managers;

public sealed class DatabaseManager : IDisposable
{
    private const string DefaultConnectionName = "misc";
    private const string DefaultTableName = "zhitdamage_players";
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(30);

    private readonly ISwiftlyCore _core;
    private readonly IOptionsMonitor<PluginConfig> _configMonitor;
    private readonly ILogger _logger;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _playerWriteLocks = new();
    private readonly ConcurrentDictionary<long, Task> _pendingWrites = new();

    private long _nextWriteId;
    private string? _initializedKey;
    private bool _isAvailable;
    private DateTime _lastFailedInitUtc = DateTime.MinValue;
    private bool _disposed;

    private enum DatabaseDriver
    {
        MySql,
        PostgreSql,
        Sqlite
    }

    public DatabaseManager(ISwiftlyCore core, IOptionsMonitor<PluginConfig> configMonitor, ILogger logger)
    {
        _core = core;
        _configMonitor = configMonitor;
        _logger = logger;
    }

    public bool IsEnabled => _configMonitor.CurrentValue.Database.Enabled;

    public async Task<bool> InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        var dbConfig = _configMonitor.CurrentValue.Database;
        if (!dbConfig.Enabled)
        {
            _isAvailable = false;
            _initializedKey = null;
            return false;
        }

        var connectionName = ResolveConnectionName(dbConfig.ConnectionName);
        var tableName = SanitizeTableName(dbConfig.TableName);
        var currentKey = $"{connectionName}:{tableName}";

        if (_isAvailable && _initializedKey == currentKey)
        {
            return true;
        }

        if (_lastFailedInitUtc != DateTime.MinValue && DateTime.UtcNow - _lastFailedInitUtc < RetryCooldown)
        {
            return false;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }

            dbConfig = _configMonitor.CurrentValue.Database;
            if (!dbConfig.Enabled)
            {
                _isAvailable = false;
                _initializedKey = null;
                return false;
            }

            connectionName = ResolveConnectionName(dbConfig.ConnectionName);
            tableName = SanitizeTableName(dbConfig.TableName);
            currentKey = $"{connectionName}:{tableName}";

            if (_isAvailable && _initializedKey == currentKey)
            {
                return true;
            }

            if (_lastFailedInitUtc != DateTime.MinValue && DateTime.UtcNow - _lastFailedInitUtc < RetryCooldown)
            {
                return false;
            }

            using var connection = _core.Database.GetConnection(connectionName);
            await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

            var driver = ResolveDriver(connectionName, connection);
            var createTableSql = BuildCreateTableSql(driver, tableName);

            await connection.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            _initializedKey = currentKey;
            _isAvailable = true;
            _lastFailedInitUtc = DateTime.MinValue;

            _logger.LogInformation(
                "[zHitDamage7MC] Database initialized (Connection: '{ConnectionName}', Driver: {Driver}, Table: '{TableName}').",
                connectionName,
                driver,
                tableName);

            return true;
        }
        catch (Exception ex)
        {
            _isAvailable = false;
            _initializedKey = null;
            _lastFailedInitUtc = DateTime.UtcNow;

            _logger.LogError(
                ex,
                "[zHitDamage7MC] Failed to initialize database connection '{ConnectionName}'. Falling back to in-memory state.",
                connectionName);
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<bool?> GetPlayerEnabledAsync(ulong steamId, CancellationToken cancellationToken = default)
    {
        if (steamId == 0 || !IsEnabled)
        {
            return null;
        }

        if (!await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var dbConfig = _configMonitor.CurrentValue.Database;
        var connectionName = ResolveConnectionName(dbConfig.ConnectionName);
        var tableName = SanitizeTableName(dbConfig.TableName);

        try
        {
            using var connection = _core.Database.GetConnection(connectionName);
            await OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

            var driver = ResolveDriver(connectionName, connection);
            var quotedTable = QuoteIdentifier(driver, tableName);
            var sql = $"SELECT enabled FROM {quotedTable} WHERE steam_id = @SteamId;";

            var result = await connection.QuerySingleOrDefaultAsync<object?>(
                new CommandDefinition(
                    sql,
                    new { SteamId = unchecked((long)steamId) },
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (result is null or DBNull)
            {
                return null;
            }

            return Convert.ToBoolean(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[zHitDamage7MC] Failed to load toggle preference for SteamID {SteamId} from database '{ConnectionName}'.",
                steamId,
                connectionName);
            return null;
        }
    }

    public Task SavePlayerEnabledAsync(ulong steamId, bool enabled)
    {
        if (_disposed || steamId == 0 || !IsEnabled)
        {
            return Task.CompletedTask;
        }

        var writeId = Interlocked.Increment(ref _nextWriteId);
        var task = SavePlayerEnabledInternalAsync(steamId, enabled);
        _pendingWrites[writeId] = task;

        _ = task.ContinueWith(
            _completed => _pendingWrites.TryRemove(writeId, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return task;
    }

    public async Task FlushPendingSavesAsync(TimeSpan timeout)
    {
        var pending = _pendingWrites.Values.ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "[zHitDamage7MC] Timed out waiting for {Count} pending database save(s) during unload.",
                _pendingWrites.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[zHitDamage7MC] Error while flushing pending database saves.");
        }
    }

    private async Task SavePlayerEnabledInternalAsync(ulong steamId, bool enabled)
    {
        var playerLock = _playerWriteLocks.GetOrAdd(steamId, _ => new SemaphoreSlim(1, 1));
        await playerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !IsEnabled)
            {
                return;
            }

            if (!await EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            var dbConfig = _configMonitor.CurrentValue.Database;
            var connectionName = ResolveConnectionName(dbConfig.ConnectionName);
            var tableName = SanitizeTableName(dbConfig.TableName);

            using var connection = _core.Database.GetConnection(connectionName);
            await OpenConnectionAsync(connection, CancellationToken.None).ConfigureAwait(false);

            var driver = ResolveDriver(connectionName, connection);
            var upsertSql = BuildUpsertSql(driver, tableName);

            await connection.ExecuteAsync(
                new CommandDefinition(
                    upsertSql,
                    new { SteamId = unchecked((long)steamId), Enabled = enabled })).ConfigureAwait(false);

            if (_configMonitor.CurrentValue.Debug)
            {
                _logger.LogInformation(
                    "[zHitDamage7MC] Saved toggle preference to database: SteamID={SteamId}, Enabled={Enabled}.",
                    steamId,
                    enabled);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[zHitDamage7MC] Failed to save toggle preference for SteamID {SteamId} (Enabled={Enabled}).",
                steamId,
                enabled);
        }
        finally
        {
            playerLock.Release();
        }
    }

    private Task<bool> EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        var dbConfig = _configMonitor.CurrentValue.Database;
        if (!dbConfig.Enabled)
        {
            return Task.FromResult(false);
        }

        var connectionName = ResolveConnectionName(dbConfig.ConnectionName);
        var tableName = SanitizeTableName(dbConfig.TableName);
        var currentKey = $"{connectionName}:{tableName}";

        if (_isAvailable && _initializedKey == currentKey)
        {
            return Task.FromResult(true);
        }

        return InitializeAsync(cancellationToken);
    }

    private string ResolveConnectionName(string? configuredName)
    {
        return string.IsNullOrWhiteSpace(configuredName) ? DefaultConnectionName : configuredName.Trim();
    }

    private string SanitizeTableName(string? configuredTableName)
    {
        if (string.IsNullOrWhiteSpace(configuredTableName))
        {
            return DefaultTableName;
        }

        var trimmed = configuredTableName.Trim();
        if (!char.IsAsciiLetter(trimmed[0]) && trimmed[0] != '_')
        {
            _logger.LogWarning(
                "[zHitDamage7MC] Invalid Database.TableName '{TableName}'. Falling back to '{DefaultTableName}'.",
                configuredTableName,
                DefaultTableName);
            return DefaultTableName;
        }

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_')
            {
                _logger.LogWarning(
                    "[zHitDamage7MC] Invalid Database.TableName '{TableName}'. Falling back to '{DefaultTableName}'.",
                    configuredTableName,
                    DefaultTableName);
                return DefaultTableName;
            }
        }

        return trimmed;
    }

    private DatabaseDriver ResolveDriver(string connectionName, IDbConnection connection)
    {
        try
        {
            var info = _core.Database.GetConnectionInfo(connectionName);
            var driver = info.Driver?.Trim().ToLowerInvariant() ?? string.Empty;

            if (driver.Contains("postgres") || driver.Contains("npgsql"))
            {
                return DatabaseDriver.PostgreSql;
            }

            if (driver.Contains("sqlite"))
            {
                return DatabaseDriver.Sqlite;
            }

            if (driver.Contains("mysql") || driver.Contains("mariadb"))
            {
                return DatabaseDriver.MySql;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[zHitDamage7MC] Could not read connection info for '{ConnectionName}'. Inspecting connection type.", connectionName);
        }

        var typeName = connection.GetType().Name.ToLowerInvariant();
        if (typeName.Contains("npgsql"))
        {
            return DatabaseDriver.PostgreSql;
        }

        if (typeName.Contains("sqlite"))
        {
            return DatabaseDriver.Sqlite;
        }

        return DatabaseDriver.MySql;
    }

    private static string QuoteIdentifier(DatabaseDriver driver, string identifier)
    {
        return driver == DatabaseDriver.MySql ? $"`{identifier}`" : $"\"{identifier}\"";
    }

    private static string BuildCreateTableSql(DatabaseDriver driver, string tableName)
    {
        var quoted = QuoteIdentifier(driver, tableName);

        return driver switch
        {
            DatabaseDriver.MySql => $"""
                CREATE TABLE IF NOT EXISTS {quoted} (
                    steam_id BIGINT NOT NULL PRIMARY KEY,
                    enabled TINYINT(1) NOT NULL DEFAULT 1,
                    updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
                );
                """,
            DatabaseDriver.PostgreSql => $"""
                CREATE TABLE IF NOT EXISTS {quoted} (
                    steam_id BIGINT NOT NULL PRIMARY KEY,
                    enabled BOOLEAN NOT NULL DEFAULT TRUE,
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                """,
            DatabaseDriver.Sqlite => $"""
                CREATE TABLE IF NOT EXISTS {quoted} (
                    steam_id INTEGER NOT NULL PRIMARY KEY,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(driver), driver, null)
        };
    }

    private static string BuildUpsertSql(DatabaseDriver driver, string tableName)
    {
        var quoted = QuoteIdentifier(driver, tableName);

        return driver switch
        {
            DatabaseDriver.MySql => $"""
                INSERT INTO {quoted} (steam_id, enabled)
                VALUES (@SteamId, @Enabled)
                ON DUPLICATE KEY UPDATE enabled = VALUES(enabled);
                """,
            DatabaseDriver.PostgreSql => $"""
                INSERT INTO {quoted} (steam_id, enabled, updated_at)
                VALUES (@SteamId, @Enabled, CURRENT_TIMESTAMP)
                ON CONFLICT (steam_id) DO UPDATE
                SET enabled = EXCLUDED.enabled,
                    updated_at = CURRENT_TIMESTAMP;
                """,
            DatabaseDriver.Sqlite => $"""
                INSERT INTO {quoted} (steam_id, enabled, updated_at)
                VALUES (@SteamId, @Enabled, CURRENT_TIMESTAMP)
                ON CONFLICT(steam_id) DO UPDATE
                SET enabled = excluded.enabled,
                    updated_at = CURRENT_TIMESTAMP;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(driver), driver, null)
        };
    }

    private static async Task OpenConnectionAsync(IDbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is DbConnection dbConnection)
        {
            await dbConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            connection.Open();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _initLock.Dispose();

        foreach (var semaphore in _playerWriteLocks.Values)
        {
            semaphore.Dispose();
        }
        _playerWriteLocks.Clear();
    }
}
