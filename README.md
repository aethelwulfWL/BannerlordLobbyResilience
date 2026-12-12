# Bannerlord Lobby Resilience

Open-source Harmony patches for **Mount & Blade II: Bannerlord (v1.5.7)** that keep custom multiplayer dedicated servers and connected clients alive when TaleWorlds' master server / lobby manager disconnects, drops REST heartbeats, or sends a remote termination message.

## Problem Solved

In vanilla Bannerlord multiplayer:

1. **Dedicated Server Remote Kill (`TerminateOperationCustomMessage`)**: `CustomBattleServer.OnTerminateOperationCustomMessage` schedules a delayed unhandled exception (`"Now I am become Death, the destroyer of worlds"`) that crashes the server process.
2. **Dedicated Server Manager Disconnect**: When `DedicatedCustomGameServerHandler` receives `OnDisconnected` or `OnCantConnect` from the TaleWorlds custom battle server manager, the server tears down even when a live match and UDP players are still active.
3. **Client Lobby Kick / Teardown**: When a player's `LobbyClient` loses its connection to the TaleWorlds lobby or receives `PlayerRemovedFromCustomGame` / `CustomBattleOverMessage`, `LobbyGameClientHandler` ends the live mission and pops the client's `LobbyGameState`, disconnecting them from an otherwise healthy custom server UDP session.

## Architecture

### Server Module (`BannerlordLobbyResilience.Server`)

- **Terminate Operation Bypass** (`DedicatedServerTerminateOperationPatch`): Intercepts `CustomBattleServer.OnTerminateOperationCustomMessage` and suppresses the scheduled crash.
- **Manager Disconnect Suppression & Hot Relink** (`DedicatedServerManagerDisconnectPatch`, `DedicatedServerManagerCantConnectPatch`, `CustomBattleServerRecovery`):
  - Ignores unplanned `OnDisconnected` / `OnCantConnect` callbacks once a game has registered.
  - Waits a 15-second grace period, then refreshes the manager endpoint via `ServiceAddressManager.ResolveAddress`, updates `ClientRestSession._address`, reconnects `CustomBattleServer`, and re-registers the game using captured `Connect` / `RegisterGame` / `UpdateCustomGameData` / `UpdateGameProperties` snapshots without interrupting live UDP players.
  - Classifies REST failures (`DedicatedServerRestFailurePatch`) to distinguish transient transport failures from explicit manager rejections, falling back to a **dormant unlisted state** (live UDP server, no longer hammering the manager) if recovery expires or is rejected repeatedly.
- **Configurable Alive Check** (`CustomBattleServerAliveCheckTimePatch`): Sets `Client.AliveCheckTimeInMilliSeconds` for `CustomBattleServer` (default `10000` ms, configurable via `BLR_CUSTOM_BATTLE_SERVER_ALIVE_CHECK_MS` between `2000` and `60000` ms).
- **Duplicate Peer Quit Cleanup** (`DedicatedServerClientQuitPatch`): Cleans up all non-server peers matching a quitting `PlayerId`.

### Client Module (`BannerlordLobbyResilience.Client`)

- **Termination Authority Guard** (`ClientSessionGuard`): Protects non-matchmaker `LobbyGameState` sessions (`LobbyGameStateCustomGameClient`, `LobbyGameStateCommunityClient`, and custom mod `LobbyGameState` subclasses; official `LobbyGameStateMatchmakerClient` is intentionally excluded). Tracks explicit termination authority:
  - `UserExit` — player clicks Quit (`LobbyClient.QuitFromCustomGame`, `LobbyClient.EndCustomGame`, or `ClientSessionGuard.RequestLeave`).
  - `ServerUnload` — server sends `UnloadMission` for map changes (re-armed on `LoadMission` / `InitializeCustomGame`).
  - `UdpDisconnect` — actual UDP disconnect (`GameNetwork.HandleDisconnect` / `LobbyGameState.OnDisconnectedFromServer`).
- **Lobby Teardown Blocking** (`ClientSessionResiliencePatches`, `MissionScreenLifetimePatches`):
  - Prevents `LobbyClient` state transitions out of `InCustomGame` / `HostingCustomGame` / `AtBattle` and keeps `LobbyClient.IsInGame` `true` while the mission is live.
  - Ignores `LobbyGameClientHandler.HandleGameClientStateChange`, `OnPlayerRemovedFromCustomGame`, `ILobbyClientSessionHandler.OnRemovedFromCustomGame`, and `OnCustomBattleOverMessage` while protected.
  - Blocks unauthorized calls to `BannerlordNetwork.EndMultiplayerLobbyMission`, `Mission.EndMission`, `GameNetwork.EndMultiplayer`, `GameNetwork.TerminateClientSide`, `GameStateManager.PopState` / `CleanStates` / `CleanAndPushState`, and `ScreenManager` mission screen removal.
  - Cleanly handles local Quit after the TaleWorlds lobby has already disconnected (restoring `LobbyClient` to `Idle` and ending the mission locally).
  - Guards `MissionNetworkComponent.HandleServerEventBurstMissionObjectParticles` during client mission teardown.

## Installation

### Dedicated Custom Server

1. Copy `modules/BannerlordLobbyResilience.Server` into `<BannerlordDedicatedServer>/Modules/BannerlordLobbyResilience.Server`.
2. Add `BannerlordLobbyResilience.Server` to your server's `_MODULES_` launch argument (after `Native` and `Multiplayer`, e.g. `_MODULES_*Native*Multiplayer*BannerlordLobbyResilience.Server*_MODULES_`).

### Client (Optional / Custom Mods)

1. Ensure [Bannerlord.Harmony](https://www.nexusmods.com/mountandblade2bannerlord/mods/2006) (or `0Harmony.dll` in the module `bin/Win64_Shipping_Client` folder) is available.
2. Copy `modules/BannerlordLobbyResilience.Client` into `<Bannerlord>/Modules/BannerlordLobbyResilience.Client`.
3. Enable **Bannerlord Lobby Resilience (Client)** in the launcher.

> **Note for Mod Authors**: You can either ship the compiled module or copy `src/BannerlordLobbyResilience.Client` / `src/BannerlordLobbyResilience.Server` directly into your mod assembly. If your custom UI has a leave button that bypasses `LobbyClient.QuitFromCustomGame()`, call `ClientSessionGuard.RequestLeave("your reason")` before ending the mission.

## Building from Source

Requires the .NET Framework 4.7.2 targeting pack and .NET SDK (`dotnet build`).

```powershell
# Point to a local Bannerlord install (client + dedicated server DLLs)
dotnet build BannerlordLobbyResilience.sln -c Release `
  -p:BannerlordGameDir="C:\Program Files (x86)\Steam\steamapps\common\Mount & Blade II Bannerlord" `
  -p:BannerlordServerDir="C:\Program Files (x86)\Steam\steamapps\common\Mount & Blade II Bannerlord Dedicated Server"
```

Or pass a single folder containing all required TaleWorlds DLLs:

```powershell
dotnet build BannerlordLobbyResilience.sln -c Release -p:BannerlordReferenceDir="path\to\Taleworlds" -p:HarmonyDllPath="path\to\0Harmony.dll"
```

Build outputs are written directly into:
- `modules/BannerlordLobbyResilience.Server/bin/Win64_Shipping_Server/`
- `modules/BannerlordLobbyResilience.Client/bin/Win64_Shipping_Client/`

## Configuration & Testing

- **Server Alive Check Interval**: Set environment variable `BLR_CUSTOM_BATTLE_SERVER_ALIVE_CHECK_MS` (integer milliseconds in `[2000, 60000]`, default `10000`).
- **Client Live Disconnect Test**: While connected to a custom server mission, open the in-game console (`Alt + ~`) and run:
  ```
  lobbyresilience.disconnect_tw_lobby
  ```
  This logs out of the TaleWorlds lobby client while verifying that your UDP mission session remains connected and playable, and that quitting afterward returns cleanly to the menu.

## Compatibility

- Targets **Mount & Blade II: Bannerlord v1.5.7**.
- Official matchmaking (`LobbyGameStateMatchmakerClient`) is intentionally excluded from client resilience guards.
- Modules that already embed these patches (such as Warlords / The Last Concord) should not load `BannerlordLobbyResilience.*` alongside their built-in copies.

## License

MIT — see [LICENSE](LICENSE).
