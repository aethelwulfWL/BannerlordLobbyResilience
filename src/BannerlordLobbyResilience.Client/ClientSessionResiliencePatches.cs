using System.Linq;
using System.Reflection;
using HarmonyLib;
using Messages.FromLobbyServer.ToClient;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.Diamond;
using TaleWorlds.MountAndBlade.Multiplayer.NetworkComponents;
using TaleWorlds.MountAndBlade.Network.Messages;

namespace BannerlordLobbyResilience.Client
{
    internal static class ClientSessionResiliencePatchHelper
    {
        public static bool HasActiveClientUdpSession()
        {
            if (!GameNetwork.IsClient || !GameNetwork.IsSessionActive)
            {
                return false;
            }

            NetworkCommunicator myPeer = GameNetwork.MyPeer;
            return myPeer != null && myPeer.IsConnectionActive;
        }

        public static bool IsLobbyMissionState(LobbyClient.State state)
        {
            return state == LobbyClient.State.InCustomGame
                || state == LobbyClient.State.HostingCustomGame
                || state == LobbyClient.State.AtBattle;
        }

        public static bool CanRemoveState(GameState state)
        {
            if (state == null
                || !ClientSessionGuard.OwnsClientSession
                || ClientSessionGuard.IsApplicationDestroying)
            {
                return true;
            }

            if (state is MissionState)
            {
                Mission mission = Mission.Current;
                return mission == null
                    || mission.CurrentState == Mission.State.Over
                    || ClientSessionGuard.IsMissionTerminationAuthorized;
            }

            if (ClientSessionGuard.IsProtectedLobbyGameState(state))
            {
                return !HasActiveClientUdpSession()
                    || ClientSessionGuard.IsSessionTerminationAuthorized;
            }

            return true;
        }

        public static bool CanPopState(GameStateManager gameStateManager, int level)
        {
            if (gameStateManager == null)
            {
                return true;
            }

            GameState state = gameStateManager.GameStates.LastOrDefault(candidate => candidate.Level == level);
            return CanRemoveState(state);
        }

        public static bool CanCleanStates(GameStateManager gameStateManager, int level)
        {
            return gameStateManager == null
                || gameStateManager.GameStates
                    .Where(state => state.Level >= level)
                    .All(CanRemoveState);
        }
    }

    [HarmonyPatch(typeof(LobbyClient), nameof(LobbyClient.OnDisconnected))]
    internal static class LobbyClientOnDisconnectedPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ClientSessionGuard.IsLiveMissionProtected)
            {
                ClientSessionGuard.MarkLobbyDisconnectedDuringSession();
                Debug.Print("[LobbyResilience] TaleWorlds lobby disconnected during live mission; keeping UDP session alive.");
            }
        }
    }

    [HarmonyPatch(typeof(LobbyClient), "set_CurrentState")]
    internal static class LobbyStateAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(LobbyClient __instance, LobbyClient.State value)
        {
            LobbyClient.State currentState = __instance.CurrentState;
            if (!ClientSessionGuard.IsLiveMissionProtected
                || !ClientSessionResiliencePatchHelper.IsLobbyMissionState(currentState)
                || ClientSessionResiliencePatchHelper.IsLobbyMissionState(value))
            {
                return true;
            }

            Debug.Print(
                "[LobbyResilience] Blocked unauthorized lobby state transition from "
                + currentState
                + " to "
                + value
                + " while the protected mission remains live.");
            return false;
        }
    }

    [HarmonyPatch(typeof(LobbyClient), "get_IsInGame")]
    internal static class LobbyInGamePatch
    {
        [HarmonyPostfix]
        private static void Postfix(ref bool __result)
        {
            if (!__result && ClientSessionGuard.ShouldKeepLobbyInGame)
            {
                __result = true;
            }
        }
    }

    [HarmonyPatch(typeof(LobbyGameClientHandler), "HandleGameClientStateChange")]
    internal static class LobbyDisconnectKeepUdpSessionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(LobbyClient.State oldState)
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            LobbyClient gameClient = NetworkMain.GameClient;
            if (ClientSessionResiliencePatchHelper.IsLobbyMissionState(gameClient.CurrentState))
            {
                return true;
            }

            if (!ClientSessionResiliencePatchHelper.IsLobbyMissionState(oldState))
            {
                return true;
            }

            Debug.Print(
                "[LobbyResilience] Ignored lobby state change to "
                + gameClient.CurrentState
                + " while the protected mission remains live.");
            return false;
        }

        [HarmonyPostfix]
        private static void Postfix(LobbyClient.State oldState)
        {
            LobbyClient gameClient = NetworkMain.GameClient;
            if (gameClient == null || gameClient.CurrentState != LobbyClient.State.Idle)
            {
                return;
            }

            if (!ClientSessionResiliencePatchHelper.IsLobbyMissionState(oldState))
            {
                return;
            }

            if (ClientSessionResiliencePatchHelper.HasActiveClientUdpSession()
                && !ClientSessionGuard.IsSessionTerminationAuthorized)
            {
                return;
            }

            GameStateManager gameStateManager = Game.Current?.GameStateManager;
            if (gameStateManager != null && ClientSessionGuard.IsProtectedLobbyGameState(gameStateManager.ActiveState))
            {
                gameStateManager.PopState();
            }
        }
    }

    [HarmonyPatch(typeof(LobbyClient), "OnPlayerRemovedFromCustomGame")]
    internal static class PlayerRemovedKeepUdpSessionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerRemovedFromCustomGame message)
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print(
                "[LobbyResilience] Ignored lobby removal while the protected mission remains live ("
                + message.DisconnectType
                + ").");
            return false;
        }
    }

    [HarmonyPatch]
    internal static class LobbyRemovedHandlerKeepUdpSessionPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(LobbyGameClientHandler),
                "TaleWorlds.MountAndBlade.Diamond.ILobbyClientSessionHandler.OnRemovedFromCustomGame");
        }

        [HarmonyPrefix]
        private static bool Prefix(DisconnectType disconnectType)
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print(
                "[LobbyResilience] Ignored lobby removal handler while the protected mission remains live ("
                + disconnectType
                + ").");
            return false;
        }
    }

    [HarmonyPatch(typeof(LobbyClient), "OnCustomBattleOverMessage")]
    internal static class CustomBattleOverKeepMissionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Ignored lobby CustomBattleOver while the protected mission remains live.");
            return false;
        }
    }

    [HarmonyPatch(typeof(LobbyClient), nameof(LobbyClient.QuitFromCustomGame))]
    internal static class CustomGameQuitAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(LobbyClient __instance)
        {
            if (!ClientSessionGuard.OwnsClientSession || ClientSessionGuard.IsApplicationDestroying)
            {
                return true;
            }

            ClientSessionGuard.AuthorizeUserExit("LobbyClient.QuitFromCustomGame");
            if (!ClientSessionGuard.WasLobbyDisconnectedDuringSession)
            {
                return true;
            }

            ClientSessionGuard.TrySetLobbyClientState(__instance, LobbyClient.State.Idle);
            ClientSessionGuard.EndLiveMissionOrPopLobbyState();
            Debug.Print("[LobbyResilience] Completed local client exit after TaleWorlds lobby disconnect.");
            return false;
        }
    }

    [HarmonyPatch(typeof(LobbyClient), nameof(LobbyClient.EndCustomGame))]
    internal static class EndCustomGameAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(LobbyClient __instance)
        {
            if (!ClientSessionGuard.OwnsClientSession || ClientSessionGuard.IsApplicationDestroying)
            {
                return true;
            }

            ClientSessionGuard.AuthorizeUserExit("LobbyClient.EndCustomGame");
            if (!ClientSessionGuard.WasLobbyDisconnectedDuringSession)
            {
                return true;
            }

            ClientSessionGuard.TrySetLobbyClientState(__instance, LobbyClient.State.Idle);
            ClientSessionGuard.EndLiveMissionOrPopLobbyState();
            Debug.Print("[LobbyResilience] Completed local custom game end after TaleWorlds lobby disconnect.");
            return false;
        }
    }

    [HarmonyPatch(typeof(BaseNetworkComponent), "HandleServerEventInitializeCustomGame")]
    internal static class ServerInitializeCustomGamePatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ClientSessionGuard.OwnsClientSession)
            {
                ClientSessionGuard.BeginMissionLoad();
            }
        }
    }

    [HarmonyPatch(typeof(BaseNetworkComponent), "HandleServerEventUnloadMission")]
    internal static class ServerUnloadAuthorityPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ClientSessionGuard.OwnsClientSession)
            {
                ClientSessionGuard.AuthorizeServerUnload();
            }
        }
    }

    [HarmonyPatch(typeof(BaseNetworkComponent), "HandleServerEventLoadMission")]
    internal static class ServerLoadMissionPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ClientSessionGuard.OwnsClientSession)
            {
                ClientSessionGuard.BeginMissionLoad();
            }
        }
    }

    [HarmonyPatch(typeof(GameNetwork), "HandleDisconnect")]
    internal static class UdpDisconnectAuthorityPatch
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            if (ClientSessionGuard.OwnsClientSession)
            {
                ClientSessionGuard.AuthorizeUdpDisconnect("native UDP disconnect");
            }
        }
    }

    [HarmonyPatch(typeof(LobbyGameState), "OnDisconnectedFromServer")]
    internal static class LobbyGameStateUdpDisconnectPatch
    {
        [HarmonyPrefix]
        private static void Prefix(LobbyGameState __instance)
        {
            if (ClientSessionGuard.IsProtectedLobbyGameState(__instance))
            {
                ClientSessionGuard.AuthorizeUdpDisconnect("lobby game state UDP disconnect");
            }
        }
    }

    [HarmonyPatch(typeof(LobbyGameState), "OnActivate")]
    internal static class LobbyGameStateActivateCleanupPatch
    {
        [HarmonyPrefix]
        private static void Prefix(LobbyGameState __instance)
        {
            if (!ClientSessionGuard.IsProtectedLobbyGameState(__instance)
                || !ClientSessionGuard.IsSessionTerminationAuthorized
                || !ClientSessionGuard.WasLobbyDisconnectedDuringSession)
            {
                return;
            }

            LobbyClient gameClient = NetworkMain.GameClient;
            if (gameClient != null && gameClient.CurrentState != LobbyClient.State.Idle)
            {
                ClientSessionGuard.TrySetLobbyClientState(gameClient, LobbyClient.State.Idle);
            }
        }

        [HarmonyPostfix]
        private static void Postfix(LobbyGameState __instance)
        {
            if (!ClientSessionGuard.IsProtectedLobbyGameState(__instance)
                || !ClientSessionGuard.IsSessionTerminationAuthorized)
            {
                return;
            }

            GameStateManager gameStateManager = Game.Current?.GameStateManager;
            if (gameStateManager?.ActiveState == __instance)
            {
                gameStateManager.PopState();
            }
        }
    }

    [HarmonyPatch(typeof(LobbyGameState), "OnFinalize")]
    internal static class LobbyGameStateFinalizeCleanupPatch
    {
        [HarmonyPostfix]
        private static void Postfix(LobbyGameState __instance)
        {
            if (!ClientSessionGuard.IsProtectedLobbyGameState(__instance))
            {
                return;
            }

            if (ClientSessionGuard.WasLobbyDisconnectedDuringSession)
            {
                LobbyClient gameClient = NetworkMain.GameClient;
                if (gameClient != null && gameClient.CurrentState != LobbyClient.State.Idle)
                {
                    ClientSessionGuard.TrySetLobbyClientState(gameClient, LobbyClient.State.Idle);
                }
            }

            ClientSessionGuard.ResetLeaveState();
        }
    }

    [HarmonyPatch(typeof(BannerlordNetwork), nameof(BannerlordNetwork.EndMultiplayerLobbyMission))]
    internal static class MissionTerminationAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked unauthorized multiplayer mission termination.");
            return false;
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.EndMission))]
    internal static class DirectMissionTerminationAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Mission __instance)
        {
            if (__instance != Mission.Current || !ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked unauthorized direct Mission.EndMission request.");
            return false;
        }
    }

    [HarmonyPatch(typeof(GameNetwork), nameof(GameNetwork.EndMultiplayer))]
    internal static class EndMultiplayerAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked unauthorized GameNetwork.EndMultiplayer request.");
            return false;
        }
    }

    [HarmonyPatch(typeof(GameNetwork), nameof(GameNetwork.TerminateClientSide))]
    internal static class TerminateClientAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            if (!ClientSessionGuard.IsLiveMissionProtected)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked unauthorized UDP client termination.");
            return false;
        }
    }

    [HarmonyPatch(typeof(GameStateManager), nameof(GameStateManager.PopState))]
    internal static class PopStateAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GameStateManager __instance, int level)
        {
            bool canRemove = ClientSessionResiliencePatchHelper.CanPopState(__instance, level);
            if (!canRemove)
            {
                Debug.Print("[LobbyResilience] Blocked unauthorized active game-state pop.");
            }

            return canRemove;
        }
    }

    [HarmonyPatch(typeof(GameStateManager), nameof(GameStateManager.CleanStates))]
    internal static class CleanStatesAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GameStateManager __instance, int level)
        {
            bool canRemove = ClientSessionResiliencePatchHelper.CanCleanStates(__instance, level);
            if (!canRemove)
            {
                Debug.Print("[LobbyResilience] Blocked unauthorized game-state cleanup.");
            }

            return canRemove;
        }
    }

    [HarmonyPatch(typeof(GameStateManager), nameof(GameStateManager.CleanAndPushState))]
    internal static class CleanAndPushStateAuthorityPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GameStateManager __instance, GameState gameState)
        {
            bool canRemove = ClientSessionResiliencePatchHelper.CanCleanStates(
                __instance,
                gameState?.Level ?? 0);
            if (!canRemove)
            {
                Debug.Print("[LobbyResilience] Blocked unauthorized game-state replacement.");
            }

            return canRemove;
        }
    }

    [HarmonyPatch(typeof(MissionNetworkComponent), "HandleServerEventBurstMissionObjectParticles")]
    internal static class PostMissionBurstParticlesPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(GameNetworkMessage baseMessage)
        {
            _ = baseMessage;
            if (!GameNetwork.IsClient || !GameNetworkMessage.IsClientMissionOver)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Ignored particle message during client mission teardown.");
            return false;
        }
    }
}
