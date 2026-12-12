using HarmonyLib;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.ScreenSystem;

namespace BannerlordLobbyResilience.Client
{
    internal static class MissionScreenLifetimeGuard
    {
        public static bool CanRemoveTopScreen()
        {
            if (!(ScreenManager.TopScreen is MissionScreen)
                || !ClientSessionGuard.ShouldProtectMissionScreen)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked direct removal of the live mission screen.");
            return false;
        }

        public static bool CanCleanScreens()
        {
            if (!ClientSessionGuard.ShouldProtectMissionScreen)
            {
                return true;
            }

            Debug.Print("[LobbyResilience] Blocked cleanup containing the live mission screen.");
            return false;
        }
    }

    [HarmonyPatch(typeof(ScreenManager), nameof(ScreenManager.PopScreen))]
    internal static class MissionScreenPopPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return MissionScreenLifetimeGuard.CanRemoveTopScreen();
        }
    }

    [HarmonyPatch(typeof(ScreenManager), nameof(ScreenManager.CleanScreens))]
    internal static class MissionScreenCleanPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return MissionScreenLifetimeGuard.CanCleanScreens();
        }
    }

    [HarmonyPatch(typeof(ScreenManager), nameof(ScreenManager.CleanAndPushScreen))]
    internal static class MissionScreenCleanAndPushPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return MissionScreenLifetimeGuard.CanCleanScreens();
        }
    }

    [HarmonyPatch(typeof(ScreenManager), nameof(ScreenManager.ReplaceTopScreen))]
    internal static class MissionScreenReplacePatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return MissionScreenLifetimeGuard.CanRemoveTopScreen();
        }
    }
}
