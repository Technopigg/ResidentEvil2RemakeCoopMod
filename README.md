# RE2 Remake co-op mod

**Playing with a friend on two PCs:** see [docs/two-pc-setup.md](docs/two-pc-setup.md).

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
- Weapon finds are detected as "first time this gun is in my inventory this session", so taking a gun
  out of the item box for the first time also counts as a find.
- Leon's body re-dressed as Claire may not show if Claire's costume isn't loaded in Leon's campaign;
  if so, Load + Spawn ACTOR PL1000 or PLAYER PL1000 instead (Claire's prefabs, "not loaded" until requested).
- A Leon skeleton holding Claire's guns (and the reverse) may lack the matching aim/shoot animations.
- Items are still per player: there is no shared world yet, so both players can pick up their own copy
  of every item. World sync (step 7) fixes that.
- The P2 marker uses a column-major camera matrix, verified on the Game Pass build.

## Step 4c: animation
State packets carry up to 4 motion layers; the body plays the same motion and frame.
FakePeer now defaults to **follow** mode: it replays you 1 s late and 2 m to your right, animation included,
so the walk cycle matches its movement. Add `circle` to the command for the old circling test.

## Step 5: items and ammo (protocol v4)
Menu: Co-op Net > "Items and ammo".
- **Give to P2**: every slot has buttons (1 / Half / All for items, Give for weapons). The item leaves your
  inventory first; if P2 has no room it comes back, and if P2 never answers it is returned to you.
- **F5** asks P2 for ammo for your equipped gun. P2 answers automatically with up to half their stock
  (untick "Answer ammo requests automatically" to decide yourself). **F6** sends P2 ammo for *their* gun.
- **Weapon finds**: the first time a gun appears in your inventory this session, P2 is told and gets
  a different gun that uses the same ammo (or the same gun, or nothing; set in the menu).
- **Ask before taking gifts** (menu, off by default): each gift waits for **F7** take or **F8** send back
  (or the Take / Send back buttons). A cutscene prompt gets F7/F8 first; an offer unanswered for 30 s is taken.
- **Trade prompt**: stand within hand-over range and look at your partner, and a "E Trade" prompt (A on a pad)
  appears on them, styled like the game's own. Press it to open a trade panel: ask for ammo, send ammo, or
  give any inventory item or gun. Arrows/D-pad choose (left/right sets 1 / Half / All), Enter/A does it,
  Backspace/E/B closes. The game's native prompt isn't reused: those come from level gimmicks with their own
  collision and message text, which the partner body doesn't have.
- On-screen messages appear at the top of the screen for 5 seconds.

FakePeer keys for testing: `a` ask the game for ammo, `g` give the game 10 rounds, `w` pretend FakePeer
found a weapon, `r` refuse gifts (tests the send-back path). FakePeer answers F5 automatically.

## Edge cases handled so far
- **Saving**: the body is removed just before any manual save or autosave and comes back 4 s later
  (hooks on SaveDataManager.requestSaveGameData / requestSaveGameDataAuto).
- **Partner disconnects or times out**: the body is removed. When they reconnect it is spawned again.

## Step 6: Leon + Claire (protocol v5)
Co-op model: in Leon's campaign the partner plays **Claire**, in Claire's campaign the partner plays **Leon**.
The host plays the campaign's lead; joining ticks "I play the partner character" automatically.
- The partner's own player is re-dressed as the other lead, and their body on the host's screen wears the
  look the partner reports (character + costume).
- **Counterpart guns**, paired by role (the person's design choice):

  | Leon | Claire | Role |
  | --- | --- | --- |
  | Matilda (WP0000) | SLS 60 (WP0800) | starting handguns |
  | M19 (WP0100) | JMB Hp3 (WP0200) | second handguns (pairing is a guess) |
  | W-870 shotgun (WP1000) | MQ 11 SMG (WP2000) | close-range power |
  | Lightning Hawk (WP3000) | GM 79 grenade launcher (WP4100) | heavy hitter |
  | Chemical Flamethrower (WP4200) | Spark Shot (WP4300) | sewer cage puzzle |

  When one player finds a gun, the other gets their character's version. If the partner picks up the
  lead's gun in their own world, it is swapped for their version on the spot.
- **Ammo split**: while connected, about half of the world pickups of the lead's paired ammo become the
  partner's counterpart ammo (shells to SMG rounds x10, magnum rounds to grenade rounds x1, fuel to
  needles x0.5: first guesses, tune in play). Which pickups flip is decided from each pickup's GUID, so both
  PCs flip the same ones. It applies to areas loaded after connecting, and both players need it on.
  Handgun ammo is shared and not split. A gun picked up with ammo loaded still converts that ammo.
- FakePeer looks like the other lead by default; add `leon` or `claire` to force one.

## Step 7: world item sync (protocol v6)

- While connected, every item spot in the loaded areas is tracked by its GUID (the same on both PCs).
- When one player picks something up, the other player's copy disappears too. Key items (item ids 67
  and up) stay single: whoever picked it up holds it, and passes it over with Give when the other needs it.
- Hand-over range: Give, F5 and F6 only work within 3 m of each other (slider in Items and ammo; 0 = anywhere).
- Disconnect fallback (protocol v8): each side remembers which key items the partner holds. If the
  partner times out, quits, or you press Disconnect, those key items are put in your item box so you
  can carry on solo. The list is saved to %LOCALAPPDATA%\RE2Coop\boxed_keys.txt; when the partner
  reconnects, those key items are taken from wherever they are now (your inventory, then your item box)
  and handed back to them. If their game still has its own copy, they keep just one. Key items only:
  healing items, guns and ammo are not boxed or returned.
- Known gap: door and lock state is not synced yet, so a door one player unlocks is still locked in the
  other's world (they need the key passed to them). Door sync is the next piece.
- Pickups in areas the other player hasn't loaded yet are remembered and removed when that area loads.
- Solo test: Co-op Net > World items > "Test: pretend P2 took the nearest item" runs the same code a
  real partner's pickup would. FakePeer prints a line for every pickup the game reports.

## Step 8: story and trigger flags (protocol v9)

RE2's event triggers (enemies bursting in, lickers, window zombies, Mr. X, doors, cutscenes) run on flags in
`GlobalUserDataManager`: a trigger sets a flag, and spawners such as `EnemySpawnController` wait on flags.
CoopNet hooks `setFlag(Guid, bool)`, so whoever trips a trigger, host or guest, the flag is sent to the other
game and set there too, and the same event fires in both worlds. Flags are idempotent and each change is sent
once, so a trigger both players trip is still one event.

Solo test with FakePeer (use a save you don't mind changing):
1. Connect FakePeer and play a little past an event. FakePeer prints each flag and saves it to `flags.txt`.
2. Load an earlier save, connect again, and press `p` in FakePeer to play the flags back. The game should
   act as if the partner tripped those triggers. `c` clears the file.

## Test tools (debug)

Co-op Net > "Show test tools" (off by default): put any item id into your inventory or item box, drop a
pickup in front of you (re-uses an empty item spot from the area), drop a box of shotgun shells, or pretend
P2 picked up an item (for the key item disconnect test). No teleport yet: the game's room coordinates
aren't mapped.

## Step 9: enemy sync (protocol v13)

- Enemies are matched by `EnemyController.ContextGUID` (from the level data, the same on both PCs).
- Health, lowest wins: each side sends the HP it sees; a lower HP from the partner is applied as damage,
  so either player's shots count and deaths play out normally in both games.
- Position: the player nearer an enemy owns it (ties go to the host). The other game snaps it to the
  owner's position when it drifts more than 1.5 m.
- Targets: RE2's enemy senses only look for the one real player (`EnemyManager.CurrentPlayerObject`), so every
  frame a zombie sees you it re-adds hate for you. For an enemy the partner owns (nearer them), a pre-hook on
  `EnemySensor.checkSightSensor` replaces its sight check with one for the partner's body (game's own
  `isThroughSight` + `EnemyHateController.attention`). Hearing and touch stay normal. Toggle in the menu.
- Attacks: an enemy the partner owns runs on the partner's PC. In your game its AI is paused
  (`ThinkEnable = false`) and it copies the owner's motion layer 0 (bank, motion, frame) and position,
  so grabs, bites, staggers and deaths look the same on both screens. Its AI resumes 1.5 s after the
  partner stops owning it, on disconnect, and on script unload. Toggle in the menu.
- Mid-game spawns: enemies that spawn from triggers can get different ids on each PC. Each enemy carries its
  `KindID`, and an unknown id is paired with your nearest unclaimed enemy of the same kind within 4 m.
- Kills from the partner: a copy of a real bullet hit (captured from your own shots) with `IsKill` and lethal damage, fired through the enemy's `HitController.callbackDamageHit` so every hit listener runs. `dead()` throws inside the game, and HP 0 alone leaves zombies idle.
- FakePeer: `k` kills the enemy nearest you, `j` halves its health, `n` moves it 3 m, `t` claims it like a
  nearer partner (press again to let go), `y` makes the claimed one copy another zombie's animation, `u` halves its health under a different id (pairing test).

## Step 10: cutscenes, boss fights and teleport (protocol v11)

- Hooks `TimelineEventManager.setCurrentEventID` / `clearCurrentEventID` to see cutscenes start and end.
- When yours starts, P2 gets an on-screen prompt: **F7** teleports them next to you (in time for the scene,
  or the boss fight it leads into), **F8** lets them carry on. The scene's story flags sync on their own.
- While a cutscene plays on your screen, P2's body is hidden so it doesn't stand in the scene.
- "Teleport to P2" in the menu works any time. Teleport uses `CharacterHandler.warp`.
- FakePeer: `v` starts a pretend cutscene where FakePeer stands, `b` ends it.

## Step 11: downed and revive (protocol v14)

- While a partner is connected, a hit that would kill you leaves you on 1 HP and **downed** instead: you're
  held in place, invincible, enemies leave you to your partner, and a bleed-out timer runs (60 s, adjustable).
- Your partner walks up (within 2 m), looks at you and **holds E** (A on a pad) for 3 s to pick you up.
  You get back a third of your max health.
- If the timer runs out, or both of you are down, the hit lands for real and the game's own death plays.
- How: pre-hooks on `HitPointController.checkDead` / `addDamage` and `SurvivorCondition.addDamageHitPoint`
  lower a lethal hit to leave 1 HP, only for your own player; finishing moves that call
  `SurvivorCondition.deadHitPoint` or `HitPointController.dead` directly are skipped and turned into a down.
- Menu: Co-op Net > "Downed and revive" (on/off, bleed-out time, test buttons).
- FakePeer: `d` FakePeer goes down (revive it in game), `l` picks the game's player up.
- While down: your guns are put away (and kept away) so you can't aim or shoot, and re-equipped when you get up;
  you play a lying-down animation found by name in your own motion banks (dead/down/crawl...; pick another
  in the menu; full list in `%LOCALAPPDATA%\RE2Coop\player_motions.txt`) and hold its last frame, facing and
  position locked; grabs and knockbacks are off (survivor restriction, Debug layer); enemies can't see you and
  keep dropping you from their hate lists, so they go for your partner.
- FakePeer pretends to carry 60 rounds and answers F5 with up to half (`m` refills).

### Out and spectating (protocol v16)

- Bleeding out while your partner is still up doesn't end the game: you're **out**. Your character is hidden,
  invincible and ungrabbable (survivor restriction, Npc layer), is warped along with your partner every second
  so their area stays loaded on your PC, and your camera follows their body from behind (menu: distance,
  height, flip if it faces the wrong way).
- Your body stays where you fell, lying down, on your partner's screen (trading with it is off). A downed
  partner's body also lies down with the same animation.
- Your partner brings you back with **F9** from anywhere (or the Downed menu), using up one healing item (green herb, then a
  mixed herb, then first aid spray; can be switched off). You reappear next to whoever brought you back, with a third of your health.
- Game over only when both are out of action: you're both down, or one is out and the other bleeds out or dies.
- If the partner disconnects while you're out, you're put back in the game where they were.
- FakePeer: `z` FakePeer is out (bring it back with F9), `l` brings the game's player back.

## Step 12: saves, loads and the trade box (protocol v17)

- **Host-only saves**: the guest's typewriter is refused (the game shows its own message) and the host is asked
  to save. When the host saves, the guest's game autosaves at the same moment (autosave slot), so both PCs have
  a save from the same point. P2's body is removed around every save as before. Menu toggle.
- **After a load or respawn** (new player object): the guest is teleported to the host if more than 20 m away,
  and P2's body, which goes away with the old scene, is noticed and respawned. Menu toggle.
- **Trade box (experimental)**: the trade panel's third row (or the Items menu button) opens the game's own item
  box screen with an empty 8-slot box. Whatever you move into it is sent to P2 when you close it. It calls
  `GUIMaster.openInventoryItemBoxMode` with our own list; every step is logged, and opening a real item box logs
  the list type the game uses, so the trade box can copy it.
- FakePeer: `c` pretends FakePeer (as host) saved; start FakePeer with `host` so the game joins as the guest.
- The debug shell drop stays hidden: the game's item spots can't create working pickups at a new place
  (they float and can't be picked up). "Simulate partner-marked shell pickup" covers that test instead.
- **Menus don't pause in co-op**: with a partner connected, the inventory, map, item box, item inspection and
  pause menu no longer freeze the world. Their `ObjectUpdateAndDrawRestrictManager.requestRestrictStart`
  (MENU_PAUSE / INVENTORY / ITEM_DETAIL) is rewritten to NONE, and the matching end too. The menu opens as
  usual, but zombies keep moving and can hurt you while you're in it. Cutscene, loading and event pauses are
  untouched. Menu toggle (Downed and revive section).

## After the first two-PC session (protocol v18)

- P2's body holds P2's equipped gun (its own copy of the weapon prefab, scripts and colliders off,
  hung from the joint your own gun uses), and its flashlight piece is attached like yours.
- Colliders on P2's body are switched off so it no longer blocks aiming beside it.
- Doors: pushing a door open and unlocking one with a key are sent to the other game and replayed.
  An unlock for a door that isn't loaded yet waits until it is. Fallback button: Doors > Unlock the
  nearest locked door.
- Smoother partner animation: motion changes blend over a few frames (slider), and small frame drift
  is left alone. Zombies P2 is fighting copy P2's position and facing every packet, and P2's body is
  placed unsmoothed while one is on them, so grabs line up better.
- The body's object tree is written to `%LOCALAPPDATA%\RE2Coop\hierarchy.txt` once per game run.

## Protocol v19

- Levers (GimmickLever.OnChangeLever, replayed with applyTurnedOn) and key item uses on gimmicks
  (TriggerUseItem.setHasUsed, replayed with forceSetHasUsed + onDoneAll) count in both games. Key items
  themselves stay one copy.
- Files (UIFileManager.getFile) and maps (UIMapManager.getMap) go to both players.
- Zombie ownership is sticky (1.5 m margin, host wins a double claim), so a zombie doesn't change
  hands mid-attack.
- Cutscene detection asks ObjectUpdateAndDrawRestrictManager.isRestricted instead of counting calls
  (the guest stayed dressed as the lead after a cutscene).
- F10 teleport to P2, F11 bring P2 to you.

## Ammo goes to your own guns (2026-12-15)
The old split (every other ammo pickup marked for the partner) is gone. Now every pickup of
ammo for the other character's gun becomes your counterpart ammo: Claire picking up shotgun
shells gets MQ 11 rounds, Leon keeps them. Ammo one of your own guns uses (handgun ammo) is
never converted. Toggle: Characters (step 6) > "Ammo for the other character's guns turns into
ammo for yours". No protocol change; it runs on each PC by itself.
