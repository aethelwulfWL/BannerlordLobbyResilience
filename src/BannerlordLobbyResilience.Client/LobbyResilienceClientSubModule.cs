using System;
using HarmonyLib;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordLobbyResilience.Client
{
    public sealed class LobbyResilienceClientSubModule : MBSubModuleBase
    {
        private static readonly Type[] PatchTypes =
        {
            typeof(LobbyClientOnDisconnectedPatch),
            typeof(LobbyStateAuthorityPatch),
            typeof(LobbyInGamePatch),
            typeof(LobbyDisconnectKeepUdpSessionPatch),
            typeof(PlayerRemovedKeepUdpSessionPatch),
            typeof(LobbyRemovedHandlerKeepUdpSessionPatch),
            typeof(CustomBattleOverKeepMissionPatch),
            typeof(CustomGameQuitAuthorityPatch),
            typeof(EndCustomGameAuthorityPatch),
            typeof(ServerInitializeCustomGamePatch),
            typeof(ServerUnloadAuthorityPatch),
            typeof(ServerLoadMissionPatch),
            typeof(UdpDisconnectAuthorityPatch),
            typeof(LobbyGameStateUdpDisconnectPatch),
            typeof(LobbyGameStateActivateCleanupPatch),
            typeof(LobbyGameStateFinalizeCleanupPatch),
            typeof(MissionTerminationAuthorityPatch),
            typeof(DirectMissionTerminationAuthorityPatch),
            typeof(EndMultiplayerAuthorityPatch),
            typeof(TerminateClientAuthorityPatch),
            typeof(PopStateAuthorityPatch),
            typeof(CleanStatesAuthorityPatch),
            typeof(CleanAndPushStateAuthorityPatch),
            typeof(PostMissionBurstParticlesPatch),
            typeof(MissionScreenPopPatch),
            typeof(MissionScreenCleanPatch),
            typeof(MissionScreenCleanAndPushPatch),
            typeof(MissionScreenReplacePatch),
        };

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();
            PatchTypesSafely(new Harmony("BannerlordLobbyResilience.Client"));
            Debug.Print("[LobbyResilience] Client resilience module loaded.");
        }

        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
            ClientSessionGuard.Tick();
        }

        private static void PatchTypesSafely(Harmony harmony)
        {
            foreach (Type patchType in PatchTypes)
            {
                try
                {
                    harmony.CreateClassProcessor(patchType).Patch();
                }
                catch (Exception ex)
                {
                    Debug.Print(
                        "[LobbyResilience] PATCH FAILED, its feature is inactive: skipped patch type '"
                        + patchType.FullName
                        + "': "
                        + ex.GetType().Name
                        + ": "
                        + ex.Message);
                }
            }
        }
    }
}
