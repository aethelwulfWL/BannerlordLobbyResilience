using System;
using HarmonyLib;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordLobbyResilience.Server
{
    public sealed class LobbyResilienceServerSubModule : MBSubModuleBase
    {
        private static readonly Type[] PatchTypes =
        {
            typeof(DedicatedServerManagerDisconnectPatch),
            typeof(DedicatedServerManagerCantConnectPatch),
            typeof(DedicatedServerRestFailurePatch),
            typeof(CustomBattleServerAliveCheckTimePatch),
            typeof(DedicatedServerConnectPatch),
            typeof(DedicatedServerRegisterGamePatch),
            typeof(DedicatedServerUpdateCustomGameDataPatch),
            typeof(DedicatedServerUpdateGamePropertiesPatch),
            typeof(DedicatedServerFinishGamePatch),
            typeof(DedicatedServerSuccessfulGameRegisterPatch),
            typeof(DedicatedServerTerminateOperationPatch),
            typeof(DedicatedServerClientQuitPatch),
        };

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();
            PatchTypesSafely(new Harmony("BannerlordLobbyResilience.Server"));
            Debug.Print("[LobbyResilience] Server resilience module loaded.");
        }

        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
            CustomBattleServerRecovery.Tick();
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
