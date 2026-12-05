using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;
using zHitDamage7MC.Config;

namespace zHitDamage7MC.Managers;

public sealed class PlayerManager
{
    private readonly ISwiftlyCore _core;
    private readonly IOptionsMonitor<PluginConfig> _configMonitor;
    private readonly DatabaseManager _databaseManager;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<ulong, bool> _playerEnabled = new();
    private readonly ConcurrentDictionary<ulong, bool> _playerAccess = new();
    private readonly ConcurrentDictionary<ulong, long> _playerSessions = new();
    private readonly ConcurrentDictionary<ulong, long> _loadStartedSessions = new();
    private readonly ConcurrentDictionary<ulong, long> _playerStateRevision = new();

    private long _nextSessionId;

    public PlayerManager(
        ISwiftlyCore core,
        IOptionsMonitor<PluginConfig> configMonitor,
        DatabaseManager databaseManager,
        ILogger logger)
    {
        _core = core;
        _configMonitor = configMonitor;
        _databaseManager = databaseManager;
        _logger = logger;
    }

    public bool HasAccess(IPlayer player)
    {
        var config = _configMonitor.CurrentValue;
        if (config.FreeAccess)
        {
            return true;
        }

        var steamId = player.SteamID;
        if (steamId == 0)
        {
            return false;
        }

        if (_playerAccess.TryGetValue(steamId, out var access) && access)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(config.RequiredPermission))
        {
            return _core.Permission.PlayerHasPermission(steamId, config.RequiredPermission);
        }

        return false;
    }

    public void GiveAccess(IPlayer player)
    {
        if (player.SteamID != 0)
        {
            _playerAccess[player.SteamID] = true;
        }
    }

    public void TakeAccess(IPlayer player)
    {
        if (player.SteamID != 0)
        {
            _playerAccess[player.SteamID] = false;
        }
    }

    /// <summary>
    /// Checks whether hit damage is enabled for this player. Default is true (enabled).
    /// </summary>
    public bool IsEnabled(IPlayer player)
    {
        var steamId = player.SteamID;
        if (steamId == 0)
        {
            return true;
        }

        return _playerEnabled.GetOrAdd(steamId, true);
    }

    public void SetEnabled(IPlayer player, bool enabled)
    {
        var steamId = player.SteamID;
        if (steamId == 0)
        {
            return;
        }

        _playerStateRevision.AddOrUpdate(steamId, 1, (_, current) => current + 1);
        _playerEnabled[steamId] = enabled;

        _ = _databaseManager.SavePlayerEnabledAsync(steamId, enabled);
    }

    public bool ToggleEnabled(IPlayer player)
    {
        var nextState = !IsEnabled(player);
        SetEnabled(player, nextState);
        return nextState;
    }

    public bool IsDebugEnabled => _configMonitor.CurrentValue.Debug;

    public void OnPlayerConnected(IPlayer player)
    {
        if (player.IsFakeClient || player.SteamID == 0)
        {
            return;
        }

        var steamId = player.SteamID;
        var sessionId = _playerSessions.GetOrAdd(steamId, _ => Interlocked.Increment(ref _nextSessionId));

        _playerEnabled.TryAdd(steamId, true);

        if (!_databaseManager.IsEnabled)
        {
            return;
        }

        if (!_loadStartedSessions.TryAdd(steamId, sessionId))
        {
            return;
        }

        var revisionBeforeLoad = _playerStateRevision.GetOrAdd(steamId, 0);

        _ = Task.Run(async () =>
        {
            try
            {
                var savedEnabled = await _databaseManager.GetPlayerEnabledAsync(steamId).ConfigureAwait(false);
                if (!savedEnabled.HasValue)
                {
                    return;
                }

                if (!_playerSessions.TryGetValue(steamId, out var activeSession) || activeSession != sessionId)
                {
                    return;
                }

                var currentRevision = _playerStateRevision.GetOrAdd(steamId, 0);
                if (currentRevision != revisionBeforeLoad)
                {
                    return;
                }

                _playerEnabled[steamId] = savedEnabled.Value;

                if (_configMonitor.CurrentValue.Debug)
                {
                    _logger.LogInformation(
                        "[zHitDamage7MC] Loaded toggle preference from database: SteamID={SteamId}, Enabled={Enabled}.",
                        steamId,
                        savedEnabled.Value);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "[zHitDamage7MC] Unexpected error while loading preference for SteamID {SteamId}.",
                    steamId);
            }
        });
    }

    public void LoadOnlinePlayers()
    {
        foreach (var player in _core.PlayerManager.GetAllPlayers())
        {
            if (player.IsValid && !player.IsFakeClient && player.SteamID != 0)
            {
                OnPlayerConnected(player);
            }
        }
    }

    public void OnPlayerDisconnected(IPlayer player)
    {
        var steamId = player.SteamID;
        if (steamId == 0)
        {
            return;
        }

        _playerSessions.TryRemove(steamId, out _);
        _loadStartedSessions.TryRemove(steamId, out _);
        _playerEnabled.TryRemove(steamId, out _);
        _playerStateRevision.TryRemove(steamId, out _);
    }

    public void ResetAll()
    {
        _playerSessions.Clear();
        _loadStartedSessions.Clear();
        _playerEnabled.Clear();
        _playerStateRevision.Clear();
        _playerAccess.Clear();
    }
}
