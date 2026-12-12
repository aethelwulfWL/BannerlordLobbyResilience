using System;
using System.Collections;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using TaleWorlds.Diamond;
using TaleWorlds.Diamond.Rest;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.DedicatedCustomServer;
using TaleWorlds.MountAndBlade.Diamond;
using TaleWorlds.ServiceDiscovery.Client;

namespace BannerlordLobbyResilience.Server
{
    /// <summary>
    /// Maintains dedicated custom battle server uptime across master-server / custom-battle-server-manager outages
    /// by suppressing teardown on disconnect and hot-relinking via TaleWorlds service discovery.
    /// </summary>
    internal static class CustomBattleServerRecovery
    {
        private const int GracePeriodSeconds = 15;
        private const int RecoveryWindowSeconds = 15 * 60;
        private const int RetryDelaySeconds = 5;
        private const int TransportRetryDelaySeconds = 60;
        private const int RejectedRetryDelaySeconds = 30;
        private const int RejectedRecoveryAttemptLimit = 3;
        private const int SessionRequestedResetSeconds = 15;

        private static readonly MethodInfo BeginDisconnectMethod =
            AccessTools.Method(typeof(Client), "BeginDisconnect");

        private static readonly FieldInfo CustomBattleServerField =
            AccessTools.Field(typeof(DedicatedCustomGameServerHandler), "_customBattleServer");

        private static readonly FieldInfo ClientSessionField =
            AccessTools.Field(typeof(Client), "_clientSession");

        private static readonly FieldInfo ThreadedClientSessionField =
            AccessTools.Field(typeof(ThreadedClientSession), "_session");

        private static readonly FieldInfo RestSessionAddressField =
            AccessTools.Field(typeof(ClientRestSession), "_address");

        private static readonly FieldInfo ServiceAddressCacheField =
            AccessTools.Field(typeof(ServiceAddressManager), "_serviceAddressCache");

        private static ConnectSnapshot _connectSnapshot;
        private static RegisterGameSnapshot _registerGameSnapshot;
        private static CustomBattleServer _server;
        private static RecoveryState _state;
        private static Task _registerGameTask;
        private static Task<ManagerAddressRefreshResult> _managerAddressRefreshTask;
        private static DateTime _recoveryStartedUtc;
        private static DateTime _nextAttemptUtc;
        private static DateTime _observedStateSinceUtc;
        private static CustomBattleServer.State _observedServerState;
        private static bool _hasObservedServerState;
        private static bool _hasRegisteredGame;
        private static bool _plannedDisconnect;
        private static bool _resetRequested;
        private static bool _suppressRecoveryRegisterCallback;
        private static ManagerFailureKind _lastManagerFailureKind;
        private static int _consecutiveRejectedFailures;
        private static string _lastManagerRejectionReason;

        private enum RecoveryState
        {
            Inactive,
            WaitingForGracePeriod,
            Recovering,
            Dormant,
        }

        private enum ManagerFailureKind
        {
            Unknown,
            Transport,
            Rejected,
        }

        public static void CaptureConnect(
            CustomBattleServer server,
            ICustomBattleServerSessionHandler handler,
            string authToken,
            bool isSinglePlatformServer,
            string[] loadedModuleIDs,
            bool allowsOptionalModules,
            bool isPlayerHosted)
        {
            _server = server;
            _connectSnapshot = new ConnectSnapshot(
                handler,
                authToken,
                isSinglePlatformServer,
                loadedModuleIDs,
                allowsOptionalModules,
                isPlayerHosted);
        }

        public static void CaptureRegisterGame(
            CustomBattleServer server,
            int gameDefinitionId,
            string gameModule,
            string gameType,
            string serverName,
            int maxPlayerCount,
            string scene,
            string uniqueSceneId,
            int port,
            string region,
            string gamePassword,
            string adminPassword,
            string streamerPassword,
            int permission,
            string overriddenIP,
            int maxStreamerCount)
        {
            _server = server;
            _registerGameSnapshot = new RegisterGameSnapshot(
                gameDefinitionId,
                gameModule,
                gameType,
                serverName,
                maxPlayerCount,
                scene,
                uniqueSceneId,
                port,
                region,
                gamePassword,
                adminPassword,
                streamerPassword,
                permission,
                overriddenIP,
                maxStreamerCount);
        }

        public static void CaptureCustomGameData(CustomBattleServer server, string gameType, string scene, int maxPlayerCount)
        {
            if (server == _server && _registerGameSnapshot != null)
            {
                _registerGameSnapshot.GameType = gameType;
                _registerGameSnapshot.Scene = scene;
                _registerGameSnapshot.MaxPlayerCount = maxPlayerCount;
            }
        }

        public static void CaptureGameProperties(CustomBattleServer server, string gameType, string scene, string uniqueSceneId, int maxStreamerCount, string streamerPassword)
        {
            if (server == _server && _registerGameSnapshot != null)
            {
                _registerGameSnapshot.GameType = gameType;
                _registerGameSnapshot.Scene = scene;
                _registerGameSnapshot.UniqueSceneId = uniqueSceneId;
                _registerGameSnapshot.MaxStreamerCount = maxStreamerCount;
                _registerGameSnapshot.StreamerPassword = streamerPassword;
            }
        }

        public static void MarkPlannedDisconnect(CustomBattleServer server)
        {
            if (server == _server)
            {
                _plannedDisconnect = true;
                _state = RecoveryState.Inactive;
            }
        }

        public static void CaptureManagerRestFailure(RestResponse restResponse)
        {
            if (restResponse == null)
            {
                _lastManagerFailureKind = ManagerFailureKind.Transport;
                _lastManagerRejectionReason = null;
                return;
            }

            _lastManagerFailureKind = ManagerFailureKind.Rejected;
            _lastManagerRejectionReason = restResponse.SuccessfulReason;
        }

        public static bool OnManagerDisconnected(DedicatedCustomGameServerHandler handler)
        {
            return OnManagerConnectionLost(handler, GetCustomBattleServer(handler));
        }

        public static bool OnManagerCantConnect(DedicatedCustomGameServerHandler handler)
        {
            return OnManagerConnectionLost(handler, GetCustomBattleServer(handler));
        }

        public static bool OnSuccessfulGameRegister(DedicatedCustomGameServerHandler handler)
        {
            CustomBattleServer server = GetCustomBattleServer(handler);
            if (server == null)
            {
                return false;
            }

            _server = server;
            _hasRegisteredGame = true;
            if (!_suppressRecoveryRegisterCallback)
            {
                return false;
            }

            _suppressRecoveryRegisterCallback = false;
            _registerGameTask = null;
            _state = RecoveryState.Inactive;
            _resetRequested = false;
            ResetFailureCounters();
            Debug.Print("[LobbyResilience] Custom battle server manager relink recovered successfully.");
            return true;
        }

        public static void Tick()
        {
            if (_server == null || _state == RecoveryState.Inactive || _state == RecoveryState.Dormant)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            ObserveServerState(nowUtc);

            if (_managerAddressRefreshTask != null)
            {
                if (!_managerAddressRefreshTask.IsCompleted)
                {
                    return;
                }

                CompleteManagerAddressRefresh(nowUtc);
                return;
            }

            if (_registerGameTask != null)
            {
                if (!_registerGameTask.IsCompleted)
                {
                    return;
                }

                if (_registerGameTask.IsFaulted || _registerGameTask.IsCanceled)
                {
                    _registerGameTask = null;
                    _suppressRecoveryRegisterCallback = false;
                    ScheduleRetryOrBecomeDormant(nowUtc);
                }

                return;
            }

            if (_resetRequested)
            {
                return;
            }

            if (_server.CurrentState == CustomBattleServer.State.RegisteredGame)
            {
                _state = RecoveryState.Inactive;
                return;
            }

            if (_server.CurrentState == CustomBattleServer.State.RegisteredServer)
            {
                StartRegisterGame();
                return;
            }

            if (_state == RecoveryState.WaitingForGracePeriod)
            {
                if (nowUtc >= _nextAttemptUtc)
                {
                    StartReconnect(nowUtc);
                }

                return;
            }

            if (_server.CurrentState == CustomBattleServer.State.Idle)
            {
                if (IsRecoveryWindowExpired(nowUtc))
                {
                    BecomeDormant("[LobbyResilience] Custom battle server manager recovery window expired; server remains alive in dormant unlisted state.");
                }
                else if (nowUtc >= _nextAttemptUtc)
                {
                    StartReconnect(nowUtc);
                }

                return;
            }

            if (_server.CurrentState == CustomBattleServer.State.SessionRequested
                && nowUtc - _observedStateSinceUtc >= TimeSpan.FromSeconds(SessionRequestedResetSeconds))
            {
                RequestOrderlyDisconnect();
            }
        }

        private static bool OnManagerConnectionLost(DedicatedCustomGameServerHandler handler, CustomBattleServer server)
        {
            if (server == null || _plannedDisconnect || !_hasRegisteredGame)
            {
                return false;
            }

            _server = server;
            _registerGameTask = null;
            _suppressRecoveryRegisterCallback = false;
            _resetRequested = false;
            RefreshConnectSnapshot(handler);

            DateTime nowUtc = DateTime.UtcNow;
            UpdateFailureCounters();

            if (ShouldStopRejectedRecovery(nowUtc))
            {
                BecomeDormant(GetRejectedRecoveryStoppedMessage());
                return true;
            }

            if (_state == RecoveryState.Inactive
                || (_state != RecoveryState.Dormant
                    && _lastManagerFailureKind == ManagerFailureKind.Transport
                    && IsRecoveryWindowExpired(nowUtc)))
            {
                _recoveryStartedUtc = nowUtc;
                _nextAttemptUtc = _recoveryStartedUtc.AddSeconds(GracePeriodSeconds);
                _state = RecoveryState.WaitingForGracePeriod;
                Debug.Print("[LobbyResilience] Custom battle server manager link lost; preserving active game server. Hot relink will start in 15 seconds.");
            }
            else if (_state != RecoveryState.Dormant)
            {
                ScheduleRetryOrBecomeDormant(nowUtc);
            }

            return true;
        }

        private static void StartReconnect(DateTime nowUtc)
        {
            if (_connectSnapshot == null || _registerGameSnapshot == null)
            {
                BecomeDormant(
                    "[LobbyResilience] Custom battle server manager hot relink cannot start because "
                    + GetMissingSnapshotDescription()
                    + " was not captured; server remains alive in dormant unlisted state.");
                return;
            }

            if (IsRecoveryWindowExpired(nowUtc))
            {
                if (_lastManagerFailureKind != ManagerFailureKind.Transport)
                {
                    BecomeDormant("[LobbyResilience] Custom battle server manager recovery window expired; server remains alive in dormant unlisted state.");
                    return;
                }
            }

            _state = RecoveryState.Recovering;
            _nextAttemptUtc = nowUtc.AddSeconds(GetRetryDelaySeconds());

            if (_lastManagerFailureKind == ManagerFailureKind.Transport)
            {
                Debug.Print("[LobbyResilience] Refreshing custom battle server manager endpoint before hot relink.");
                CustomBattleServer server = _server;
                _managerAddressRefreshTask = Task.Run(() => RefreshManagerAddress(server));
                return;
            }

            StartReconnectWithCurrentAddress(nowUtc);
        }

        private static void CompleteManagerAddressRefresh(DateTime nowUtc)
        {
            ManagerAddressRefreshResult result;
            if (_managerAddressRefreshTask.IsFaulted || _managerAddressRefreshTask.IsCanceled)
            {
                result = ManagerAddressRefreshResult.Failed("endpoint refresh task did not complete");
            }
            else
            {
                result = _managerAddressRefreshTask.Result;
            }

            _managerAddressRefreshTask = null;
            if (result.Successful)
            {
                if (TrySetManagerAddress(_server, result.Address))
                {
                    Debug.Print("[LobbyResilience] Refreshed custom battle server manager endpoint from TaleWorlds discovery.");
                }
                else
                {
                    Debug.Print("[LobbyResilience] Could not apply refreshed custom battle server manager endpoint; retrying the previous endpoint.");
                }
            }
            else
            {
                Debug.Print("[LobbyResilience] TaleWorlds service discovery refresh failed (" + result.FailureReason + "); retrying the previous custom battle server manager endpoint.");
            }

            StartReconnectWithCurrentAddress(nowUtc);
        }

        private static void StartReconnectWithCurrentAddress(DateTime nowUtc)
        {
            Debug.Print("[LobbyResilience] Starting custom battle server manager hot relink.");
            _connectSnapshot.Connect(_server);
            ObserveServerState(nowUtc);
        }

        private static ManagerAddressRefreshResult RefreshManagerAddress(CustomBattleServer server)
        {
            const string clientName = "CustomBattleServer";

            try
            {
                if (server?.Application?.Parameters == null
                    || !server.Application.Parameters.TryGetParameter(clientName + ".Address", out string serviceAddress)
                    || !server.Application.Parameters.TryGetParameter(clientName + ".ServiceDiscovery.Address", out string discoveryAddress)
                    || !ServiceAddress.TryGetAddressName(serviceAddress, out string serviceName))
                {
                    return ManagerAddressRefreshResult.Failed("service discovery configuration is unavailable");
                }

                RemoveCachedServiceAddress(serviceName);
                string refreshedAddress = serviceAddress;
                if (!ServiceAddressManager.ResolveAddress(discoveryAddress, ref refreshedAddress)
                    || string.IsNullOrWhiteSpace(refreshedAddress)
                    || ServiceAddress.IsServiceAddress(refreshedAddress))
                {
                    return ManagerAddressRefreshResult.Failed("no resolved endpoint was returned");
                }

                return ManagerAddressRefreshResult.Succeeded(refreshedAddress);
            }
            catch (Exception ex)
            {
                return ManagerAddressRefreshResult.Failed(ex.Message);
            }
        }

        private static void RemoveCachedServiceAddress(string serviceName)
        {
            if (!(ServiceAddressCacheField?.GetValue(null) is IList serviceAddressCache))
            {
                throw new InvalidOperationException("TaleWorlds service address cache was not found");
            }

            for (int i = serviceAddressCache.Count - 1; i >= 0; i--)
            {
                object cachedAddress = serviceAddressCache[i];
                PropertyInfo serviceNameProperty = AccessTools.Property(cachedAddress?.GetType(), "ServiceName");
                string cachedServiceName = serviceNameProperty?.GetValue(cachedAddress) as string;
                if (string.Equals(cachedServiceName, serviceName, StringComparison.Ordinal))
                {
                    serviceAddressCache.RemoveAt(i);
                }
            }
        }

        private static bool TrySetManagerAddress(CustomBattleServer server, string address)
        {
            if (server == null || string.IsNullOrWhiteSpace(address))
            {
                return false;
            }

            try
            {
                object clientSession = ClientSessionField?.GetValue(server);
                object restSession = clientSession is ThreadedClientSession
                    ? ThreadedClientSessionField?.GetValue(clientSession)
                    : clientSession;
                if (!(restSession is ClientRestSession) || RestSessionAddressField == null)
                {
                    return false;
                }

                RestSessionAddressField.SetValue(restSession, address);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void StartRegisterGame()
        {
            if (_registerGameSnapshot == null)
            {
                BecomeDormant("[LobbyResilience] Custom battle server manager hot relink cannot re-register because register game data was not captured; server remains alive in dormant unlisted state.");
                return;
            }

            _suppressRecoveryRegisterCallback = true;
            _registerGameTask = _registerGameSnapshot.Register(_server);
        }

        private static void RequestOrderlyDisconnect()
        {
            if (BeginDisconnectMethod == null)
            {
                BecomeDormant("[LobbyResilience] Could not reset custom battle server manager session because Client.BeginDisconnect was not found; server remains alive in dormant unlisted state.");
                return;
            }

            try
            {
                _resetRequested = true;
                BeginDisconnectMethod.Invoke(_server, null);
            }
            catch (Exception ex)
            {
                Debug.Print("[LobbyResilience] Could not reset custom battle server manager session: " + ex.Message);
                BecomeDormant("[LobbyResilience] Custom battle server manager recovery stopped after session reset failed; server remains alive in dormant unlisted state.");
            }
        }

        private static void ScheduleRetryOrBecomeDormant(DateTime nowUtc)
        {
            if (ShouldStopRejectedRecovery(nowUtc))
            {
                BecomeDormant(GetRejectedRecoveryStoppedMessage());
                return;
            }

            if (_lastManagerFailureKind != ManagerFailureKind.Transport && IsRecoveryWindowExpired(nowUtc))
            {
                BecomeDormant("[LobbyResilience] Custom battle server manager recovery window expired; server remains alive in dormant unlisted state.");
                return;
            }

            _state = RecoveryState.Recovering;
            _nextAttemptUtc = nowUtc.AddSeconds(GetRetryDelaySeconds());
            _resetRequested = false;
        }

        private static bool IsRecoveryWindowExpired(DateTime nowUtc)
        {
            return nowUtc - _recoveryStartedUtc >= TimeSpan.FromSeconds(RecoveryWindowSeconds);
        }

        private static void BecomeDormant(string message)
        {
            if (_state != RecoveryState.Dormant)
            {
                Debug.Print(message);
            }

            _state = RecoveryState.Dormant;
            _registerGameTask = null;
            _managerAddressRefreshTask = null;
            _suppressRecoveryRegisterCallback = false;
            _resetRequested = false;
        }

        private static int GetRetryDelaySeconds()
        {
            if (_lastManagerFailureKind == ManagerFailureKind.Transport)
            {
                return TransportRetryDelaySeconds;
            }

            if (_lastManagerFailureKind == ManagerFailureKind.Rejected)
            {
                return RejectedRetryDelaySeconds;
            }

            return RetryDelaySeconds;
        }

        private static void UpdateFailureCounters()
        {
            if (_lastManagerFailureKind == ManagerFailureKind.Rejected)
            {
                _consecutiveRejectedFailures++;
                return;
            }

            if (_lastManagerFailureKind == ManagerFailureKind.Transport)
            {
                _consecutiveRejectedFailures = 0;
            }
        }

        private static bool ShouldStopRejectedRecovery(DateTime nowUtc)
        {
            if (_lastManagerFailureKind != ManagerFailureKind.Rejected)
            {
                return false;
            }

            bool recoveryWindowStarted = _state != RecoveryState.Inactive && _recoveryStartedUtc != default(DateTime);
            return _consecutiveRejectedFailures >= RejectedRecoveryAttemptLimit
                || (recoveryWindowStarted && IsRecoveryWindowExpired(nowUtc));
        }

        private static string GetRejectedRecoveryStoppedMessage()
        {
            string reason = string.IsNullOrWhiteSpace(_lastManagerRejectionReason)
                ? "unknown rejection"
                : _lastManagerRejectionReason;
            return "[LobbyResilience] Custom battle server manager rejected relink attempt ("
                + reason
                + ") "
                + _consecutiveRejectedFailures
                + " time(s); server remains alive in dormant unlisted state.";
        }

        private static void ResetFailureCounters()
        {
            _lastManagerFailureKind = ManagerFailureKind.Unknown;
            _consecutiveRejectedFailures = 0;
            _lastManagerRejectionReason = null;
        }

        private static void RefreshConnectSnapshot(ICustomBattleServerSessionHandler handler)
        {
            if (_connectSnapshot != null || handler == null)
            {
                return;
            }

            try
            {
                string authToken = TaleWorlds.MountAndBlade.Module.CurrentModule.StartupInfo.CustomGameServerAuthToken;
                if (string.IsNullOrEmpty(authToken))
                {
                    PlatformDirectoryPath folderPath = new PlatformDirectoryPath(PlatformFileType.User, "Tokens");
                    authToken = FileHelper.GetFileContentString(new PlatformFilePath(folderPath, "DedicatedCustomServerAuthToken.txt"));
                }

                _connectSnapshot = new ConnectSnapshot(
                    handler,
                    authToken,
                    TaleWorlds.MountAndBlade.Module.CurrentModule.StartupInfo.IsSinglePlatformServer,
                    Utilities.GetModulesNames(),
                    TaleWorlds.MountAndBlade.Module.CurrentModule.StartupInfo.CustomGameServerAllowsOptionalModules,
                    TaleWorlds.MountAndBlade.Module.CurrentModule.StartupInfo.PlayerHostedDedicatedServer);
                Debug.Print("[LobbyResilience] Refreshed custom battle server manager connect data from current startup info.");
            }
            catch (Exception ex)
            {
                Debug.Print("[LobbyResilience] Could not refresh custom battle server manager connect data: " + ex.Message);
            }
        }

        private static string GetMissingSnapshotDescription()
        {
            if (_connectSnapshot == null && _registerGameSnapshot == null)
            {
                return "connect and register game data";
            }

            if (_connectSnapshot == null)
            {
                return "connect data";
            }

            return "register game data";
        }

        private static void ObserveServerState(DateTime nowUtc)
        {
            if (!_hasObservedServerState || _observedServerState != _server.CurrentState)
            {
                _hasObservedServerState = true;
                _observedServerState = _server.CurrentState;
                _observedStateSinceUtc = nowUtc;
            }
        }

        private static CustomBattleServer GetCustomBattleServer(DedicatedCustomGameServerHandler handler)
        {
            return CustomBattleServerField?.GetValue(handler) as CustomBattleServer;
        }

        private sealed class ConnectSnapshot
        {
            private readonly ICustomBattleServerSessionHandler _handler;
            private readonly string _authToken;
            private readonly bool _isSinglePlatformServer;
            private readonly string[] _loadedModuleIDs;
            private readonly bool _allowsOptionalModules;
            private readonly bool _isPlayerHosted;

            public ConnectSnapshot(
                ICustomBattleServerSessionHandler handler,
                string authToken,
                bool isSinglePlatformServer,
                string[] loadedModuleIDs,
                bool allowsOptionalModules,
                bool isPlayerHosted)
            {
                this._handler = handler;
                this._authToken = authToken;
                this._isSinglePlatformServer = isSinglePlatformServer;
                this._loadedModuleIDs = (string[])loadedModuleIDs.Clone();
                this._allowsOptionalModules = allowsOptionalModules;
                this._isPlayerHosted = isPlayerHosted;
            }

            public void Connect(CustomBattleServer server)
            {
                server.Connect(
                    this._handler,
                    this._authToken,
                    this._isSinglePlatformServer,
                    this._loadedModuleIDs,
                    this._allowsOptionalModules,
                    this._isPlayerHosted);
            }
        }

        private sealed class ManagerAddressRefreshResult
        {
            private ManagerAddressRefreshResult(bool successful, string address, string failureReason)
            {
                this.Successful = successful;
                this.Address = address;
                this.FailureReason = failureReason;
            }

            public bool Successful { get; }

            public string Address { get; }

            public string FailureReason { get; }

            public static ManagerAddressRefreshResult Succeeded(string address)
            {
                return new ManagerAddressRefreshResult(true, address, null);
            }

            public static ManagerAddressRefreshResult Failed(string failureReason)
            {
                return new ManagerAddressRefreshResult(false, null, failureReason);
            }
        }

        private sealed class RegisterGameSnapshot
        {
            private readonly int _gameDefinitionId;
            private readonly string _gameModule;
            private readonly string _serverName;
            private readonly int _port;
            private readonly string _region;
            private readonly string _gamePassword;
            private readonly string _adminPassword;
            private readonly int _permission;
            private readonly string _overriddenIP;

            public RegisterGameSnapshot(
                int gameDefinitionId,
                string gameModule,
                string gameType,
                string serverName,
                int maxPlayerCount,
                string scene,
                string uniqueSceneId,
                int port,
                string region,
                string gamePassword,
                string adminPassword,
                string streamerPassword,
                int permission,
                string overriddenIP,
                int maxStreamerCount)
            {
                this._gameDefinitionId = gameDefinitionId;
                this._gameModule = gameModule;
                this.GameType = gameType;
                this._serverName = serverName;
                this.MaxPlayerCount = maxPlayerCount;
                this.Scene = scene;
                this.UniqueSceneId = uniqueSceneId;
                this._port = port;
                this._region = region;
                this._gamePassword = gamePassword;
                this._adminPassword = adminPassword;
                this.StreamerPassword = streamerPassword;
                this._permission = permission;
                this._overriddenIP = overriddenIP;
                this.MaxStreamerCount = maxStreamerCount;
            }

            public string GameType { get; set; }

            public int MaxPlayerCount { get; set; }

            public string Scene { get; set; }

            public string UniqueSceneId { get; set; }

            public string StreamerPassword { get; set; }

            public int MaxStreamerCount { get; set; }

            public Task Register(CustomBattleServer server)
            {
                return server.RegisterGame(
                    this._gameDefinitionId,
                    this._gameModule,
                    this.GameType,
                    this._serverName,
                    this.MaxPlayerCount,
                    this.Scene,
                    this.UniqueSceneId,
                    this._port,
                    this._region,
                    this._gamePassword,
                    this._adminPassword,
                    this.StreamerPassword,
                    this._permission,
                    this._overriddenIP,
                    this.MaxStreamerCount);
            }
        }
    }
}
