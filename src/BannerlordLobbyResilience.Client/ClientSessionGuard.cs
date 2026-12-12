using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.Diamond;
using TaleWorlds.MountAndBlade.Network.Messages;

namespace BannerlordLobbyResilience.Client
{
    public enum ClientTerminationAuthority
    {
        None,
        UserExit,
        ServerUnload,
        UdpDisconnect,
    }

    /// <summary>
    /// Tracks whether a client-side mission or session teardown was authorized by the user,
    /// an authoritative server map unload, or an actual UDP disconnect, rather than a
    /// master-server / TaleWorlds lobby disconnect.
    /// </summary>
    public static class ClientSessionGuard
    {
        private static readonly object Sync = new object();

        private static readonly MethodInfo LobbyClientStateSetter =
            AccessTools.PropertySetter(typeof(LobbyClient), nameof(LobbyClient.CurrentState));

        private static ClientTerminationAuthority _missionAuthority;

        private static ClientTerminationAuthority _sessionAuthority;

        private static bool _lobbyDisconnectedDuringSession;

        private static string _authoritySource = string.Empty;

        private static string _leaveSource = string.Empty;

        public static bool IsLeavingCustomGame => IsSessionTerminationAuthorized;

        public static string LeaveSource
        {
            get
            {
                lock (Sync)
                {
                    return _leaveSource;
                }
            }
        }

        public static bool IsMissionTerminationAuthorized
        {
            get
            {
                lock (Sync)
                {
                    return _missionAuthority != ClientTerminationAuthority.None;
                }
            }
        }

        public static bool IsSessionTerminationAuthorized
        {
            get
            {
                lock (Sync)
                {
                    return _sessionAuthority != ClientTerminationAuthority.None;
                }
            }
        }

        public static bool WasLobbyDisconnectedDuringSession
        {
            get
            {
                lock (Sync)
                {
                    return _lobbyDisconnectedDuringSession;
                }
            }
        }

        public static bool CanSendClientMessage =>
            !IsSessionTerminationAuthorized && GameNetwork.IsClient && GameNetwork.IsSessionActive;

        public static bool OwnsClientSession
        {
            get
            {
                GameStateManager gameStateManager = Game.Current?.GameStateManager;
                return GameNetwork.IsClient
                    && gameStateManager != null
                    && gameStateManager.GameStates.Any(IsProtectedLobbyGameState);
            }
        }

        public static bool IsApplicationDestroying =>
            Game.Current == null || Game.Current.CurrentState != Game.State.Running;

        public static bool ShouldKeepLobbyInGame => IsLiveMissionProtected;

        public static bool IsLiveMissionProtected
        {
            get
            {
                Mission mission = Mission.Current;
                return OwnsClientSession
                    && mission != null
                    && mission.CurrentState != Mission.State.Over
                    && !IsMissionTerminationAuthorized
                    && !IsApplicationDestroying;
            }
        }

        public static bool ShouldProtectMissionScreen =>
            OwnsClientSession
            && MissionState.Current?.CurrentMission != null
            && !IsApplicationDestroying;

        public static bool IsProtectedLobbyGameState(GameState state)
        {
            return state is LobbyGameState && !(state is LobbyGameStateMatchmakerClient);
        }

        public static bool RequestLeave(string source, bool allowMatchmakerFallback = false)
        {
            if (!AuthorizeUserExit(source))
            {
                return false;
            }

            CommunityClient communityClient = NetworkMain.CommunityClient;
            LobbyClient lobbyClient = NetworkMain.GameClient;
            if (communityClient != null && communityClient.IsInGame)
            {
                communityClient.QuitFromGame();
            }
            else if (lobbyClient != null && lobbyClient.CurrentState == LobbyClient.State.InCustomGame)
            {
                lobbyClient.QuitFromCustomGame();
            }
            else if (lobbyClient != null && lobbyClient.CurrentState == LobbyClient.State.HostingCustomGame)
            {
                lobbyClient.EndCustomGame();
            }
            else if (allowMatchmakerFallback && lobbyClient != null)
            {
                lobbyClient.QuitFromMatchmakerGame();
            }

            EndLiveMissionOrPopLobbyState();
            return true;
        }

        public static bool AuthorizeUserExit(string source)
        {
            lock (Sync)
            {
                if (_sessionAuthority != ClientTerminationAuthority.None)
                {
                    return false;
                }
            }

            SetAuthority(
                ClientTerminationAuthority.UserExit,
                authorizeSession: true,
                source);
            return true;
        }

        public static void AuthorizeServerUnload()
        {
            SetAuthority(
                ClientTerminationAuthority.ServerUnload,
                authorizeSession: false,
                "server UnloadMission");
        }

        public static void AuthorizeUdpDisconnect(string source)
        {
            SetAuthority(
                ClientTerminationAuthority.UdpDisconnect,
                authorizeSession: true,
                source);
        }

        public static void BeginMissionLoad()
        {
            lock (Sync)
            {
                if (_missionAuthority == ClientTerminationAuthority.ServerUnload)
                {
                    _missionAuthority = ClientTerminationAuthority.None;
                    _authoritySource = string.Empty;
                }
            }
        }

        public static void MarkLobbyDisconnectedDuringSession()
        {
            lock (Sync)
            {
                _lobbyDisconnectedDuringSession = true;
            }
        }

        public static void EndLiveMissionOrPopLobbyState()
        {
            Mission mission = Mission.Current;
            if (mission != null && !mission.MissionEnded)
            {
                BannerlordNetwork.EndMultiplayerLobbyMission();
                return;
            }

            GameStateManager gameStateManager = Game.Current?.GameStateManager;
            if (gameStateManager != null && IsProtectedLobbyGameState(gameStateManager.ActiveState))
            {
                gameStateManager.PopState();
            }
        }

        public static void TrySetLobbyClientState(LobbyClient lobbyClient, LobbyClient.State state)
        {
            if (lobbyClient == null || LobbyClientStateSetter == null)
            {
                return;
            }

            LobbyClientStateSetter.Invoke(lobbyClient, new object[] { state });
        }

        public static void SyncDisconnectedLobbyState(LobbyClient lobbyClient)
        {
            if (!WasLobbyDisconnectedDuringSession)
            {
                return;
            }

            if (lobbyClient != null && lobbyClient.CurrentState != LobbyClient.State.Idle)
            {
                TrySetLobbyClientState(lobbyClient, LobbyClient.State.Idle);
            }

            Game.Current?.GameStateManager?.LastOrDefault<LobbyState>()?.SetConnectionState(false);
        }

        public static void Tick()
        {
            if (!IsSessionTerminationAuthorized || IsApplicationDestroying)
            {
                return;
            }

            GameStateManager gameStateManager = Game.Current?.GameStateManager;
            if (gameStateManager != null && IsProtectedLobbyGameState(gameStateManager.ActiveState))
            {
                SyncDisconnectedLobbyState(NetworkMain.GameClient);
                gameStateManager.PopState();
            }
        }

        public static bool TrySendClientMessage(GameNetworkMessage message)
        {
            if (message == null || !CanSendClientMessage)
            {
                return false;
            }

            GameNetwork.BeginModuleEventAsClient();
            GameNetwork.WriteMessage(message);
            GameNetwork.EndModuleEventAsClient();
            return true;
        }

        public static void ResetLeaveState()
        {
            lock (Sync)
            {
                _missionAuthority = ClientTerminationAuthority.None;
                _sessionAuthority = ClientTerminationAuthority.None;
                _lobbyDisconnectedDuringSession = false;
                _authoritySource = string.Empty;
                _leaveSource = string.Empty;
            }
        }

        [CommandLineFunctionality.CommandLineArgumentFunction("disconnect_tw_lobby", "lobbyresilience")]
        private static string DisconnectTaleWorldsLobbyCommand(List<string> args)
        {
            if (args != null && args.Count > 0)
            {
                return "Usage: lobbyresilience.disconnect_tw_lobby";
            }

            if (!IsLiveMissionProtected)
            {
                return "A live protected multiplayer client mission is required.";
            }

            LobbyClient lobbyClient = NetworkMain.GameClient;
            if (lobbyClient == null || !lobbyClient.Connected)
            {
                return "The TaleWorlds lobby is not connected.";
            }

            LobbyClient.State lobbyState = lobbyClient.CurrentState;
            lobbyClient.Logout(new TextObject("Lobby resilience TaleWorlds lobby disconnect test"));
            Debug.Print(
                "[LobbyResilience] Manual TaleWorlds lobby disconnect requested from "
                + lobbyState
                + "; mission UDP was left untouched.");
            return "TaleWorlds lobby disconnect requested; mission UDP was left untouched.";
        }

        private static void SetAuthority(
            ClientTerminationAuthority authority,
            bool authorizeSession,
            string source)
        {
            lock (Sync)
            {
                _missionAuthority = authority;
                if (authorizeSession)
                {
                    _sessionAuthority = authority;
                }

                _authoritySource = source ?? string.Empty;
                if (authority == ClientTerminationAuthority.UserExit)
                {
                    _leaveSource = _authoritySource;
                }
            }

            Debug.Print(
                "[LobbyResilience] Client termination authority "
                + authority
                + " granted by "
                + _authoritySource
                + ".");
        }
    }
}
