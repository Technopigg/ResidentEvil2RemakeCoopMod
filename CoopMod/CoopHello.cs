// CoopHello.cs - step 1 of the RE2 co-op mod.
// Logs the local player's position once a second and shows it live in the REFramework menu.
// Drop this file in: <game>\Content\reframework\plugins\source\  (REFramework compiles it on load and on save).

using System;
using System.Diagnostics;
using Hexa.NET.ImGui;
using REFrameworkNET;
using REFrameworkNET.Attributes;
using REFrameworkNET.Callbacks;

public class CoopHello {
    static readonly Stopwatch s_logTimer = Stopwatch.StartNew();
    static string s_status = "Waiting for player...";
    static via.vec3 s_lastPos;
    static bool s_hasPos;

    static string Fmt(via.vec3 v) => $"({v.x:F2}, {v.y:F2}, {v.z:F2})";

    [PluginEntryPoint]
    public static void Main() {
        API.LogInfo("[CoopHello] loaded");
    }

    [PluginExitPoint]
    public static void Unload() {
        API.LogInfo("[CoopHello] unloaded");
    }

    // Runs every frame on the game thread, after behaviours update.
    [Callback(typeof(UpdateBehavior), CallbackType.Post)]
    public static void OnUpdate() {
        try {
            var pm = API.GetManagedSingletonT<app.ropeway.PlayerManager>();
            var player = pm?.CurrentPlayer;   // via.GameObject, null on title screen / loading
            if (player == null) {
                s_hasPos = false;
                s_status = "No player (title screen or loading)";
                return;
            }

            var t = player.Transform;
            s_lastPos = t.Position;
            s_hasPos = true;
            s_status = "Player found";

            if (s_logTimer.ElapsedMilliseconds >= 1000) {
                s_logTimer.Restart();
                API.LogInfo("[CoopHello] pos " + Fmt(s_lastPos));
            }
        } catch (Exception e) {
            s_status = "Error: " + e.Message;
        }
    }

    // Draws inside the REFramework menu (press Insert), under the "Script Generated UI" area.
    [Callback(typeof(ImGuiDrawUI), CallbackType.Pre)]
    public static void OnDrawUI() {
        if (ImGui.CollapsingHeader("Co-op Hello")) {
            ImGui.Text(s_status);
            if (s_hasPos) ImGui.Text("Position: " + Fmt(s_lastPos));
        }
    }
}
