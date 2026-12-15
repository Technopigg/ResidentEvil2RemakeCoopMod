# Playing on two PCs

You (the host) play the campaign lead, for example Leon in Leon's campaign. Your friend (the guest)
plays the partner, Claire, and joins your game. Both of you stay on Game Pass.

## 1. Install the mod (both PCs)

Your friend doesn't need Rider. On each PC:

1. Install the **.NET 10 Desktop Runtime** (Windows x64) from https://dotnet.microsoft.com/download/dotnet/10.0.
2. Find the game folder: Xbox app > Resident Evil 2 > ... > Manage > Files > Browse. The exe is in `Content`.
3. Copy REFramework nightly `dinput8.dll` into `Content`, and the C# API files from `csharp-api.zip`
   into `Content\reframework\plugins` (the same files the host already has).
4. Copy `CoopMod\CoopNet.cs` from this repo into `Content\reframework\plugins\source\`.
   (`CoopHello.cs` is optional.) REFramework compiles it when the game starts.
5. Start the game and press **Insert**. You should see a **Co-op Net** section.

Both PCs must run the same version of `CoopNet.cs`: take it from the same commit of `main` (the host
can just send the file). The menu shows the protocol version (currently v19), and a mismatch is
reported as "Version mismatch" when you connect. FakePeer must match too, if you use it.

## 2. Connect the two PCs (pick one)

Plain internet play needs the host to forward UDP port 39500 on their router. A free virtual LAN
avoids that. Use one of these:

### Tailscale (easiest)
1. Both install Tailscale from https://tailscale.com/download and sign in (each with your own account is fine).
2. The host shares their PC with the friend: in the Tailscale admin console, open **Machines**, click
   the host PC's **...** menu, choose **Share**, and send the link to the friend. The friend accepts it.
   (If you both sign in to the same account instead, you can skip sharing.) Guide:
   https://tailscale.com/kb/1084/sharing. Sharing lets the friend connect to the host, which is the
   direction this mod needs: the guest presses Join.
3. The host's Tailscale IP starts with `100.` (Tailscale tray icon > the host PC > copy IP).

### ZeroTier
1. The host creates a free network at https://my.zerotier.com and copies the **Network ID**.
2. Both install ZeroTier and **Join** that network ID.
3. In the ZeroTier web page, tick **Auth** for both PCs. Use the host's **Managed IP**.

## 3. Firewall (host PC)

The first time you press Host, Windows may ask to allow network access. Allow it on private
networks. If the guest can't connect, open PowerShell **as administrator** on the host and run:

```
New-NetFirewallRule -DisplayName "RE2 Co-op" -Direction Inbound -Protocol UDP -LocalPort 39500 -Action Allow
```

## 4. Play

1. Both load the **same save point** (or both start a new game). Story flags sync while you play,
   but you should start from the same progress.
2. Host: Co-op Net > **Host**.
3. Guest: type the host's Tailscale/ZeroTier IP into **Host IP**, press **Join**. Joining sets you up
   as the partner character automatically.
4. Both: Status should say connected, with a ping in ms. The host presses **Spawn partner body**
   (Body test) to see the guest; the guest does the same to see the host.

## 5. First session: what to try together

1. Walk around each other: the partner body should walk, run and aim like the real player.
2. Give an item and some ammo (stand within 3 m), and try a key item hand-over.
3. Each pick up something: it should vanish on the other screen too.
4. Zombies: let one go for the guest. On the host's screen it should walk to the guest's body, and a
   grab or bite should play out the same on both screens. Shoot a zombie together and kill it.
5. Trip a trigger as the guest (a door or a new area): the event should happen for the host too.
6. Host starts a cutscene: the guest gets the F7 (join) / F8 (stay) prompt.
7. Let one of you go down (or use "Test: go down now"), and have the other hold E on them to revive.
8. Afterwards, both send `Content\re2_framework_log.txt` so anything odd can be traced.

## Quick troubleshooting

- "Waiting for guest" forever: check the IP, that both are online in Tailscale/ZeroTier, and the firewall rule.
- "Version mismatch": copy the same `CoopNet.cs` to both PCs and restart the game or press Reload Scripts.
- Game crash: send the host's `Content\re2_framework_log.txt`.
