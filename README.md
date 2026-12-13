# RE2 Remake co-op mod

REFramework C# plugin for online co-op in Resident Evil 2 Remake (Game Pass build).

## Setup (each PC)
1. Install the .NET 10 SDK (x64). It includes the runtime REFramework needs.
2. REFramework nightly `dinput8.dll` next to `re2.exe` in `...\RESIDENT EVIL 2\Content`.
3. Extract `csharp-api.zip` from the same nightly release into `Content` (it adds `reframework\plugins\...`).
4. Launch the game once so REFramework generates `reframework\plugins\managed\generated\*.dll`.

## Working in Rider
- Open `RE2CoopMod.sln`. If the game is not in `D:\Games\RESIDENT EVIL 2\Content`, change `GameDir` in `CoopMod.csproj`.
- After the first game launch, reload the project so the generated game types (`app.ropeway.*`, `via.*`) resolve.
- Build copies every `.cs` into `Content\reframework\plugins\source\`; REFramework recompiles it while the game runs.
- REFramework compiles each `.cs` file on its own, so keep each plugin self-contained in one file for now.

## Step 1: CoopHello.cs
Logs the player's position to `Content\re2_framework_log.txt` once a second and shows it in the REFramework menu (Insert) under "Co-op Hello".

## Step 3: CoopNet.cs
UDP link between the two PCs (no extra DLLs). In the REFramework menu, "Co-op Net":
- Host: press **Host**. Windows Firewall must allow inbound UDP on the port (default 39500) for re2.exe.
- Guest: type the host's IP (their ZeroTier/Tailscale IP over the internet, or 127.0.0.1 to test alone) and press **Join**.
Both sides then show ping, packet counts and the other player's position 20 times a second.

### Testing alone with FakePeer
`FakePeer` is a console app in the solution that pretends to be the other player.
1. In the game, open the Insert menu and press **Host** under "Co-op Net".
2. In Rider, run the FakePeer configuration (or `dotnet run --project FakePeer`).
3. The game's menu should show "Guest connected", a ping of about 1 ms, and "Them" moving in a circle.
   FakePeer's console prints your in-game position once a second.
To test the game's Join side instead: `dotnet run --project FakePeer -- host`, then press **Join** with IP 127.0.0.1.

## Step 4a: P2 marker
While connected, the other player is drawn over the game as a cyan dot labelled "P2" with the distance.
If the dot is clearly in the wrong place, tick "Marker: other matrix order" in the Co-op Net menu.
FakePeer circles 3 m around you, so the dot should orbit your character.

## Step 4b: body test
"Body test" in Co-op Net lists the survivor prefabs the game has loaded (Player, Npc and Actor versions of Leon, Claire and others).
Press **Spawn** on one to create it as the other player's body; it is pinned to the network position and facing every frame.
Try the Actor and Npc entries first, since a Player copy may react to your controller. Report which one behaves best.
Network protocol is now version 2 (adds facing), so rebuild FakePeer too.

## Known issues
- **Floating flashlight left in the world** (seen 2026-12-13). Bodies spawned before the costume fix, or before a
  Reload Scripts, were never destroyed: early test spawns (e.g. ACTOR PL7800) are only a skeleton plus a flashlight,
  so they show as a floating flashlight. Fixed going forward: every spawned body is tracked and removed by
  "Remove body", on a new spawn, and when the plugin unloads. Orphans from older builds disappear on an area
  change or game restart.
- **Extra Leon copying your every move** (seen 2026-12-13): a PLAYER PL0000 body spawned by an older build. Player
  copies read your controller. Use "Find stray survivors" to list and remove leftovers, or restart the game.
- A Player-prefab body may also react to your controller. "Body components" lets you switch parts off to find which.
- One animation layer uses a motion bank the spawned body lacks; the menu shows its id.
- The P2 marker uses a column-major camera matrix, verified on the Game Pass build.

## Step 4c: animation
State packets carry up to 4 motion layers; the body plays the same motion and frame.
FakePeer now defaults to **follow** mode: it replays you 1 s late and 2 m to your right, animation included,
so the walk cycle matches its movement. Add `circle` to the command for the old circling test.
