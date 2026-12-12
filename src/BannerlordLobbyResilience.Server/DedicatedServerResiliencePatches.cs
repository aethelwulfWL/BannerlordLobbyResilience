using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Messages.FromCustomBattleServerManager.ToCustomBattleServer;
using TaleWorlds.Diamond;
using TaleWorlds.Diamond.Rest;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.DedicatedCustomServer;
using TaleWorlds.MountAndBlade.Diamond;
using TaleWorlds.PlayerServices;

namespace BannerlordLobbyResilience.Server
{
    [HarmonyPatch]
    public static class CustomBattleServerAliveCheckTimePatch
    {
        private const string AliveCheckTimeEnvironmentVariable = "BLR_CUSTOM_BATTLE_SERVER_ALIVE_CHECK_MS";
        private const int DefaultAliveCheckTimeInMilliseconds = 10000;
        private const int MinimumAliveCheckTimeInMilliseconds = 2000;
        private const int MaximumAliveCheckTimeInMilliseconds = 60000;

        private static readonly int AliveCheckTimeInMilliseconds = ReadAliveCheckTimeInMilliseconds();

        public static MethodBase TargetMethod()
        {
            return AccessTools.PropertyGetter(
                typeof(Client),
                nameof(Client.AliveCheckTimeInMilliSeconds));
        }

        public static void Postfix(Client __instance, ref int __result)
        {
            if (__instance is CustomBattleServer)
            {
                __result = AliveCheckTimeInMilliseconds;
            }
        }

        private static int ReadAliveCheckTimeInMilliseconds()
        {
            string rawValue = Environment.GetEnvironmentVariable(AliveCheckTimeEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                Debug.Print("[LobbyResilience] Custom battle server alive check interval set to " + DefaultAliveCheckTimeInMilliseconds + " ms.");
                return DefaultAliveCheckTimeInMilliseconds;
            }

            if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
                && parsedValue >= MinimumAliveCheckTimeInMilliseconds
                && parsedValue <= MaximumAliveCheckTimeInMilliseconds)
            {
                Debug.Print(
                    "[LobbyResilience] Custom battle server alive check interval set to "
                    + parsedValue
                    + " ms from "
                    + AliveCheckTimeEnvironmentVariable
                    + ".");
                return parsedValue;
            }

            Debug.Print(
                "[LobbyResilience] Ignoring invalid "
                + AliveCheckTimeEnvironmentVariable
                + " value '"
                + rawValue
                + "'. Expected "
                + MinimumAliveCheckTimeInMilliseconds
                + "-"
                + MaximumAliveCheckTimeInMilliseconds
                + " ms; using "
                + DefaultAliveCheckTimeInMilliseconds
                + " ms.");
            return DefaultAliveCheckTimeInMilliseconds;
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerManagerDisconnectPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DedicatedCustomGameServerHandler),
                "TaleWorlds.MountAndBlade.Diamond.ICustomBattleServerSessionHandler.OnDisconnected");
        }

        public static bool Prefix(DedicatedCustomGameServerHandler __instance)
        {
            return !CustomBattleServerRecovery.OnManagerDisconnected(__instance);
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerManagerCantConnectPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DedicatedCustomGameServerHandler),
                "TaleWorlds.MountAndBlade.Diamond.ICustomBattleServerSessionHandler.OnCantConnect");
        }

        public static bool Prefix(DedicatedCustomGameServerHandler __instance)
        {
            return !CustomBattleServerRecovery.OnManagerCantConnect(__instance);
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerRestFailurePatch
    {
        public static MethodBase TargetMethod()
        {
            Type clientRestSessionTaskType = AccessTools.TypeByName("TaleWorlds.Diamond.Rest.ClientRestSessionTask");
            return AccessTools.Method(
                clientRestSessionTaskType,
                "SetFinishedAsFailed",
                new[] { typeof(RestResponse) });
        }

        public static void Prefix(RestResponse restResponse)
        {
            CustomBattleServerRecovery.CaptureManagerRestFailure(restResponse);
        }
    }

    [HarmonyPatch(typeof(CustomBattleServer), nameof(CustomBattleServer.Connect))]
    public static class DedicatedServerConnectPatch
    {
        public static void Prefix(
            CustomBattleServer __instance,
            ICustomBattleServerSessionHandler handler,
            string authToken,
            bool isSinglePlatformServer,
            string[] loadedModuleIDs,
            bool allowsOptionalModules,
            bool isPlayerHosted)
        {
            CustomBattleServerRecovery.CaptureConnect(
                __instance,
                handler,
                authToken,
                isSinglePlatformServer,
                loadedModuleIDs,
                allowsOptionalModules,
                isPlayerHosted);
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerRegisterGamePatch
    {
        private static readonly Type[] ParameterTypes =
        {
            typeof(int),
            typeof(string),
            typeof(string),
            typeof(string),
            typeof(int),
            typeof(string),
            typeof(string),
            typeof(int),
            typeof(string),
            typeof(string),
            typeof(string),
            typeof(string),
            typeof(int),
            typeof(string),
            typeof(int),
        };

        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(CustomBattleServer),
                nameof(CustomBattleServer.RegisterGame),
                ParameterTypes);
        }

        public static void Prefix(
            CustomBattleServer __instance,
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
            CustomBattleServerRecovery.CaptureRegisterGame(
                __instance,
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
    }

    [HarmonyPatch(typeof(CustomBattleServer), nameof(CustomBattleServer.UpdateCustomGameData))]
    public static class DedicatedServerUpdateCustomGameDataPatch
    {
        public static void Prefix(CustomBattleServer __instance, string newGameType, string newMap, int newCount)
        {
            CustomBattleServerRecovery.CaptureCustomGameData(__instance, newGameType, newMap, newCount);
        }
    }

    [HarmonyPatch(typeof(CustomBattleServer), nameof(CustomBattleServer.UpdateGameProperties))]
    public static class DedicatedServerUpdateGamePropertiesPatch
    {
        public static void Prefix(CustomBattleServer __instance, string gameType, string scene, string uniqueSceneId, int maxStreamerCount, string streamerPassword)
        {
            CustomBattleServerRecovery.CaptureGameProperties(__instance, gameType, scene, uniqueSceneId, maxStreamerCount, streamerPassword);
        }
    }

    [HarmonyPatch(typeof(CustomBattleServer), nameof(CustomBattleServer.FinishGame))]
    public static class DedicatedServerFinishGamePatch
    {
        public static void Prefix(CustomBattleServer __instance)
        {
            CustomBattleServerRecovery.MarkPlannedDisconnect(__instance);
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerSuccessfulGameRegisterPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DedicatedCustomGameServerHandler),
                "TaleWorlds.MountAndBlade.Diamond.ICustomBattleServerSessionHandler.OnSuccessfulGameRegister");
        }

        [HarmonyPriority(Priority.First)]
        public static bool Prefix(DedicatedCustomGameServerHandler __instance)
        {
            return !CustomBattleServerRecovery.OnSuccessfulGameRegister(__instance);
        }
    }

    [HarmonyPatch]
    public static class DedicatedServerClientQuitPatch
    {
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DedicatedCustomGameServerHandler),
                "HandleClientQuitFromCustomGame",
                new[] { typeof(PlayerId) });
        }

        public static bool Prefix(PlayerId playerId)
        {
            HandleClientQuitFromCustomGame(playerId);
            return false;
        }

        private static async void HandleClientQuitFromCustomGame(PlayerId playerId)
        {
            while (Mission.Current != null && Mission.Current.CurrentState != Mission.State.Continuing)
            {
                await Task.Delay(1);
            }

            List<NetworkCommunicator> networkCommunicators = GameNetwork.NetworkPeers
                .Where((NetworkCommunicator x) => x.VirtualPlayer.Id == playerId && !x.IsServerPeer)
                .ToList();
            if (networkCommunicators.Count == 0)
            {
                return;
            }

            foreach (NetworkCommunicator networkCommunicator in networkCommunicators)
            {
                networkCommunicator.QuitFromMission = true;
                GameNetwork.AddNetworkPeerToDisconnectAsServer(networkCommunicator);
            }

            PlayerId playerId2 = playerId;
            Debug.Print("player with id " + playerId2.ToString() + " quit from game");

            if (networkCommunicators.Count > 1)
            {
                Debug.Print(
                    "[LobbyResilience] Disconnected "
                    + networkCommunicators.Count
                    + " duplicate network peers for quitting player id "
                    + playerId2.ToString()
                    + ".");
            }
        }
    }

    [HarmonyPatch(typeof(CustomBattleServer), "OnTerminateOperationCustomMessage")]
    public static class DedicatedServerTerminateOperationPatch
    {
        public static bool Prefix(TerminateOperationCustomMessage message)
        {
            _ = message;
            Debug.Print(
                "[LobbyResilience] Ignored custom battle server manager terminate operation; keeping active game server alive.",
                0,
                Debug.DebugColor.White,
                17179869184UL);
            return false;
        }
    }
}
