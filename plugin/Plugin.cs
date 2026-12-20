using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;

namespace ShardJump
{
    // Shard Tactical Boosters.
    // Why code: ships have no hardpoints and nothing in the game makes a ship fly, so no data change can give a jump.
    // The boosters push the hull the way the Mercator's JATO bottles push the aircraft (a force on the rigidbody every
    // physics step, on the host only) and show the JATO's own fire, smoke and sound, copied from the game's JATO_F.
    [BepInPlugin("nick.nuclearoption.shardjump", "Shard Tactical Boosters", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static BepInEx.Logging.ManualLogSource Log;
        internal static ConfigEntry<KeyCode> JumpKey;
        internal static ConfigEntry<float> MinRangeKm, MaxRangeKm, CooldownSeconds, MaxG, ArcHeight, CruiseSpeed, RoarPitch, CrackleVolume, FireSize, RunUpSeconds;
        internal static ConfigEntry<bool> AIJumps;

        // A jump order travels as an ordinary destination order with this height, so players who are not the host
        // can order jumps without a new network message. Only the host (which runs this mod) reads it.
        internal const float JumpMarkerY = -99999f;

        private void Awake()
        {
            Log = Logger;
            JumpKey = Config.Bind("Controls", "JumpKey", KeyCode.J, "Hold this key and right-click water on the map to make the selected Shards jump.");
            MinRangeKm = Config.Bind("Jump", "MinRangeKm", 3f, "Shortest jump.");
            MaxRangeKm = Config.Bind("Jump", "MaxRangeKm", 40f, "Longest jump.");
            CooldownSeconds = Config.Bind("Jump", "CooldownSeconds", 300f, "Time after a splashdown before the Shard can jump again.");
            ArcHeight = Config.Bind("Jump", "ArcHeight", 0.03f, "Lowest top of the arc as a share of the jump distance; land, bridges and buildings on the way raise it.");
            CruiseSpeed = Config.Bind("Jump", "CruiseSpeed", 150f, "Planned speed over the ground in m/s; the boosters keep burning to hold a low arc at this speed.");
            MaxG = Config.Bind("Jump", "MaxG", 2f, "Booster acceleration limit in g.");
            AIJumps = Config.Bind("AI", "AIJumps", true, "AI Shards jump on their own: to shorten long sea routes, to break away when badly damaged, and to escape salvos of more than 6 missiles. Nearby Shards join in.");
            RunUpSeconds = Config.Bind("Jump", "RunUpSeconds", 90f, "Longest run-up in the water before the boosters fire; the Shard launches sooner once it points at the target and stops gaining speed.");
            RoarPitch = Config.Bind("Sound", "RoarPitch", 0.45f, "Pitch of the booster roar against the JATO's own; lower is deeper.");
            FireSize = Config.Bind("Effects", "FireSize", 3f, "Size of the booster flames against the JATO's own (on top of the nozzle size).");
            CrackleVolume = Config.Bind("Sound", "CrackleVolume", 0.5f, "Loudness of the crackle layered over the roar, against the roar.");

            var h = new Harmony("nick.nuclearoption.shardjump");
            int ok = 0, want = 0;
            void Patch(Type t, string name, string prefix, string postfix = null)
            {
                want++;
                var m = AccessTools.Method(t, name);
                if (m == null) { Logger.LogWarning($"{t.Name}.{name} not found, part of the mod is off"); return; }
                h.Patch(m, prefix: prefix == null ? null : new HarmonyMethod(typeof(Plugin), prefix),
                           postfix: postfix == null ? null : new HarmonyMethod(typeof(Plugin), postfix));
                ok++;
            }
            Patch(typeof(Ship), "OnStartClient", null, nameof(PostShipStart));
            Patch(typeof(Ship), "CheckShipBuoyancy", nameof(PreCheckBuoyancy));
            Patch(typeof(Ship), "Ship_OnObjectiveStarted", nameof(PreObjectiveStarted));
            Patch(typeof(ShipAI), "ShipAI_DelayedUpdate", nameof(PreShipAIUpdate));
            Patch(typeof(ShipAI), "ShipAI_ProcessSetDestination", nameof(PreProcessSetDestination));
            Patch(typeof(UnitCommand), "SetDestination", nameof(PreSetDestination));
            Patch(typeof(Ship), "UpdateParticles", nameof(PreShipParticles));
            Patch(typeof(UnitDebug), "Update", null, nameof(PostUnitDebugUpdate));
            Logger.LogInfo($"Shard jump boosters: {ok}/{want} patches applied");
        }

        internal static bool IsShard(Ship ship) => ship != null && ship.definition != null && ship.definition.jsonKey == "Corvette1";

        private static void PostShipStart(Ship __instance)
        {
            if (!IsShard(__instance) || __instance.GetComponent<ShardJumper>() != null) return;
            __instance.gameObject.AddComponent<ShardJumper>();
            __instance.gameObject.AddComponent<ShardJumpAI>();
        }

        // The ship reports itself destroyed when tilted more than about 14 degrees; skip that while it flies.
        private static bool PreCheckBuoyancy(Ship __instance)
        {
            var j = __instance.GetComponent<ShardJumper>();
            return j == null || !j.Busy || j.phase == ShardJumper.Phase.RunUp;
        }

        private static readonly FieldInfo wakeField = AccessTools.Field(typeof(Ship), "wakeParticles");
        private static MethodInfo wakeStop;

        // The bow spray and wake follow the ship's speed; in the air they would pour out at 150 m/s. Off while airborne
        // (judged by height, so it works the same on every machine).
        private static bool PreShipParticles(Ship __instance)
        {
            if (!IsShard(__instance) || __instance.rb == null) return true;
            if (WaterManager.GetHeightAboveWater(__instance.rb.worldCenterOfMass, 1000f) < 12f) return true;
            if (wakeField?.GetValue(__instance) is Array wakes)
                foreach (var w in wakes)
                {
                    if (w == null) continue;
                    wakeStop = wakeStop ?? AccessTools.Method(w.GetType(), "Stop");
                    wakeStop?.Invoke(w, null);
                }
            return false;
        }

        private static readonly FieldInfo debugUnit = AccessTools.Field(typeof(UnitDebug), "followingUnit");
        private static readonly FieldInfo debugState = AccessTools.Field(typeof(UnitDebug), "state");
        private static PropertyInfo textProp;

        // The unit info panel shows the ship AI's state; during a jump it reads "aligning to jump" or "jumping".
        private static void PostUnitDebugUpdate(UnitDebug __instance)
        {
            if (!(debugUnit?.GetValue(__instance) is Ship ship) || !IsShard(ship)) return;
            var j = ship.GetComponent<ShardJumper>();
            string text = j != null ? j.StatusText : null;
            if (text == null) return;
            var label = debugState?.GetValue(__instance);
            if (label == null) return;
            textProp = textProp ?? label.GetType().GetProperty("text");
            textProp?.SetValue(label, text, null);
        }

        // While flying, the ship AI neither chooses targets nor steers.
        private static bool PreShipAIUpdate(ShipAI __instance)
        {
            var j = __instance.GetComponent<ShardJumper>();
            return j == null || !j.Busy;
        }

        // Player side: holding the jump key while ordering a Shard marks the order as a jump.
        private static bool PreSetDestination(UnitCommand __instance, ref GlobalPosition waypoint, bool playerCommand)
        {
            if (!playerCommand || !Input.GetKey(JumpKey.Value)) return true;
            var j = __instance.GetComponent<ShardJumper>();
            if (j == null) return true;
            if (!ShardJumper.TryPlan(j.ship, waypoint, out _, out _, out string why))
            {
                ShardJumper.LocalMessage($"{j.ship.unitName}: {why}");
                return false;
            }
            waypoint.y = JumpMarkerY;
            return true;
        }

        // Host side: a marked order starts a jump; any order is ignored while the Shard is in the air.
        private static bool PreProcessSetDestination(ShipAI __instance, ref UnitCommand.Command command)
        {
            var j = __instance.GetComponent<ShardJumper>();
            bool marked = command.position.y < JumpMarkerY * 0.9f;
            if (marked) command.position.y = 0f;
            if (j == null) return true;
            if (j.phase == ShardJumper.Phase.RunUp && !marked) { j.CancelRunUp(); return true; }
            if (j.Busy && j.phase != ShardJumper.Phase.RunUp) return false;
            if (!marked) return true;
            j.TryStart(command.position, announceFailure: true);
            return false;
        }

        private static readonly FieldInfo savedWaypointsField = AccessTools.Field(typeof(Ship), "savedWaypoints");

        // Missions: a ship waypoint tied to an objective whose name starts with JUMP is reached by a jump.
        private static bool PreObjectiveStarted(Ship __instance, Objective objective)
        {
            var j = __instance.GetComponent<ShardJumper>();
            string name = objective?.SavedObjective?.UniqueName;
            if (j == null || name == null || !name.StartsWith("JUMP", StringComparison.OrdinalIgnoreCase)) return true;
            if (!(savedWaypointsField?.GetValue(__instance) is List<VehicleWaypoint> list)) return true;
            VehicleWaypoint hit = null;
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].objective == name) { hit = list[i]; list.RemoveAt(i); }
            if (hit == null) return true;
            if (!j.TryStart(hit.position, announceFailure: false))
                __instance.UnitCommand.SetDestination(hit.position, playerCommand: false);
            return true;
        }
    }
}
