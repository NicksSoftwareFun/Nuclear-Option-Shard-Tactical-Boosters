using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using NuclearOption.Jobs;
using UnityEngine;

namespace ShardJump
{
    // Flies one Shard from where it floats to an ordered water point.
    // The arc is the lowest that clears land, bridges and buildings on the way. To keep it low and slow (about
    // 150 m/s), it is flown as if gravity were weaker and the boosters hold up the rest of the weight.
    // Boost: thrust steers the velocity onto the arc so it reaches the target at a set time.
    // Coast: the boosters hold the weight share, small trims keep the arc. Retro: one suicide burn along the line to the target that
    // puts the levelled hull into the water at a few m/s and cuts out on contact. The host runs the physics; every
    // machine shows the boosters.
    public class ShardJumper : MonoBehaviour
    {
        public enum Phase { Idle, RunUp, Boost, Coast, Retro, Settle }

        private const float G = 9.81f;
        private const float PlanHeight = 10f;      // the arc is planned to a point this high over the water
        private const float TouchSpeed = 6f;       // the suicide burn puts the hull into the water at about this speed
        private const float ObstacleClearance = 100f; // the arc passes this high over land, bridges and buildings
        private const float MinWaterDepth = 8f;

        internal Ship ship;
        private Rigidbody rb;
        private ShardJumpFx fx;

        public Phase phase = Phase.Idle;
        public bool Busy => phase != Phase.Idle;

        private GlobalPosition aimPoint;           // the hull's centre of mass when afloat at the target
        private float floatHeight;                 // centre of mass above the water when afloat
        private GlobalPosition landPoint;          // on the water
        private float arriveTime, phaseStart, cooldownUntil;
        private GlobalPosition ordered;            // where the jump was asked to go
        private bool orderAnnounce;
        private float runSpeedAt, runSpeedRef;     // run-up: forward speed sampled once a second, to see it stop rising
        private float gEff = 9.81f;                // the arc is flown as if gravity were this; the boosters carry the rest
        internal bool Sustaining => phase == Phase.Coast && gEff < G - 2f;
        private readonly Dictionary<ShipPart, Vector3> savedDrag = new Dictionary<ShipPart, Vector3>();

        // thrust acceleration this step, for the effects on the host
        internal Vector3 thrustAccel;

        private void Start()
        {
            ship = GetComponent<Ship>();
            rb = ship.rb;
            fx = gameObject.AddComponent<ShardJumpFx>();
            fx.Init(this);
        }

        private static float MaxAccel => Mathf.Max(Plugin.MaxG.Value, 1.3f) * G;
        // planned braking for the suicide burn: most of what is left of the booster limit after holding the weight
        private static float BrakeAccel => 0.8f * (MaxAccel - G);

        internal static void LocalMessage(string text)
        {
            var ui = SceneSingleton<GameplayUI>.i;
            if (ui != null) ui.GameMessage(text);
        }

        private void Announce(string text)
        {
            Plugin.Log.LogInfo(text);
            if (ship.NetworkHQ != null) MissionMessages.ShowMessage(text, false, ship.NetworkHQ, true);
        }

        // ---------- planning ----------

        private static readonly int GroundMask = (1 << PhysicsLayers.Default) | (1 << PhysicsLayers.Statics);

        // Global height of the ground at a global x/z (or -1000 when there is none, open sea)
        private static float GroundY(float gx, float gz)
        {
            var top = new GlobalPosition(gx, 9000f, gz).ToLocalPosition();
            return Physics.Raycast(top, Vector3.down, out var hit, 12000f, GroundMask, QueryTriggerInteraction.Ignore)
                ? hit.point.ToGlobalPosition().y : -1000f;
        }

        // Water surface (global y) at a global x/z deep enough to float a Shard
        private static bool WaterSurface(float gx, float gz, out float surfaceY)
        {
            surfaceY = 0f;
            float ground = GroundY(gx, gz);
            if (ground < -MinWaterDepth) return true;                     // the sea
            var probe = new GlobalPosition(gx, ground + 0.5f, gz).ToLocalPosition();
            if (WaterManager.IsUnderWater(probe, out float depth) && depth >= MinWaterDepth)
            {
                surfaceY = ground + 0.5f + depth;                          // a lake or reservoir
                return true;
            }
            return false;
        }

        internal static bool WaterSurfaceAt(float gx, float gz, out float surfaceY) => WaterSurface(gx, gz, out surfaceY);

        // A slow, low arc needs less gravity than the real one: the arc is planned under gEff so that the
        // horizontal speed stays near the cruise speed, and the boosters hold up the rest of the weight.
        private static float GEff(float d, float height)
        {
            float T = d / Mathf.Max(Plugin.CruiseSpeed.Value, 20f);
            return Mathf.Clamp(8f * Mathf.Max(height, 1f) / (T * T), 0.05f, G);
        }

        private static float FlightTime(float y0, float y1, float apexY, float ge)
            => Mathf.Sqrt(2f * (apexY - y0) / ge) + Mathf.Sqrt(2f * (apexY - y1) / ge);

        // time from launch to the aim point, allowing for half the boost
        private static float ArrivalTime(float d, float y0, float y1, float apexY, out float ge)
        {
            ge = GEff(d, apexY - Mathf.Max(y0, y1));
            float T = FlightTime(y0, y1, apexY, ge);
            float vz = Mathf.Sqrt(2f * ge * (apexY - y0)), vh = d / T;
            return T + 0.5f * Mathf.Sqrt(vz * vz + vh * vh) / Mathf.Max(MaxAccel - (G - ge), 1f);
        }

        // Flies the guidance below in 2D (distance along the line, height) and checks it clears the ground samples.
        private static bool FlyClear(float d, float y0, float y1, float apexY, float[] ground)
        {
            int n = ground.Length - 1;
            float arr = ArrivalTime(d, y0, y1, apexY, out float ge), sus = G - ge;
            float s = 0f, y = y0, vs = 0f, vy = 0f, t = 0f, dt = 0.05f;
            int ph = 0; // 0 boost, 1 coast, 2 retro
            while (t < arr + 300f)
            {
                float a_s, a_y;
                if (ph < 2)
                {
                    float tgo = Mathf.Max(arr - t, 2f);
                    float rs = (d - s) / tgo - vs, ry = (y1 - y + 0.5f * ge * tgo * tgo) / tgo - vy;
                    if (ph == 0)
                    {
                        a_y = Mathf.Clamp(ry / 0.4f + sus, -MaxAccel, MaxAccel);
                        float rem = Mathf.Sqrt(Mathf.Max(0f, MaxAccel * MaxAccel - a_y * a_y));
                        a_s = Mathf.Clamp(rs / 0.4f, -rem, rem);
                        if ((Mathf.Sqrt(rs * rs + ry * ry) < 1f && y - y0 > 15f) || t > 90f) ph = 1;
                    }
                    else
                    {
                        var a = Vector2.ClampMagnitude(new Vector2(rs / 2f, ry / 2f), 0.3f * G);
                        a_s = a.x; a_y = a.y + sus;
                        float ds = d - s, dy = y1 - y, dist = Mathf.Max(Mathf.Sqrt(ds * ds + dy * dy), 1f), vin = (vs * ds + vy * dy) / dist;
                        if (vy <= 0f && vin > 0f && vin * vin / (2f * dist) >= BrakeAccel) ph = 2;
                    }
                }
                else
                {
                    float ds = d - s, dy = y1 - y, dist = Mathf.Max(Mathf.Sqrt(ds * ds + dy * dy), 1f), us = ds / dist, uy = dy / dist;
                    float vin = vs * us + vy * uy, os = vs - vin * us, oy = vy - vin * uy;
                    float br = Mathf.Max(vin * vin - TouchSpeed * TouchSpeed, 0f) / (2f * dist);
                    var a = Vector2.ClampMagnitude(new Vector2(-br * us - os / 0.5f, -br * uy - oy / 0.5f + G), MaxAccel);
                    a_s = a.x; a_y = a.y;
                    if (y < y1 + 2f || s >= d) return true;
                }
                vs += a_s * dt; vy += (a_y - G) * dt; s += vs * dt; y += vy * dt; t += dt;
                int i = Mathf.Clamp(Mathf.RoundToInt(s / d * n), 0, n);
                if (y < ground[i] || (ground[i] > 0f && y < ground[i] + ObstacleClearance)) return false;
            }
            return false;
        }

        internal static bool TryPlan(Ship ship, GlobalPosition dest, out GlobalPosition land, out float apexY, out string why)
        {
            land = dest; apexY = 0f;
            var from = ship.GlobalPosition();
            var flat = new Vector3(dest.x - from.x, 0f, dest.z - from.z);
            float d = flat.magnitude;
            if (d < Plugin.MinRangeKm.Value * 1000f) { why = $"jump target is closer than {Plugin.MinRangeKm.Value:0} km"; return false; }
            if (d > Plugin.MaxRangeKm.Value * 1000f) { why = $"jump target is farther than {Plugin.MaxRangeKm.Value:0} km"; return false; }
            if (!WaterSurface(dest.x, dest.z, out float surf)) { why = "jump target is not deep water"; return false; }
            land = new GlobalPosition(dest.x, surf, dest.z);

            float y0 = ship.rb != null ? ship.rb.worldCenterOfMass.ToGlobalPosition().y : from.y, y1 = surf + PlanHeight;
            // ground, bridges and buildings along the way, every ~50 m
            int n = Mathf.Clamp(Mathf.CeilToInt(d / 50f), 8, 1000);
            var ground = new float[n + 1];
            for (int i = 0; i <= n; i++)
            {
                float s = (float)i / n;
                ground[i] = GroundY(from.x + flat.x * s, from.z + flat.z * s);
            }
            float baseY = Mathf.Max(y0, y1);
            // the lowest arc that clears everything on the way (and no lower than ArcHeight x distance)
            for (apexY = baseY + Mathf.Max(30f, d * Plugin.ArcHeight.Value); apexY <= baseY + 20000f; apexY += Mathf.Max(20f, 0.05f * (apexY - baseY)))
                if (FlyClear(d, y0, y1, apexY, ground)) { why = null; return true; }
            why = "terrain on the way is too high";
            return false;
        }

        // ---------- control ----------

        // A jump starts with a run-up: turn toward the landing point and sail at full throttle until the Shard points
        // at it and has stopped gaining speed, then launch from where it is. The checks run now and again at launch.
        // AI jumps: `ai` resumes the ship AI's own destination after the splash instead of holding there. `quick`
        // (escaping a missile salvo) launches as soon as the bow is roughly on the line, at whatever speed it has.
        internal bool TryStart(GlobalPosition dest, bool announceFailure, bool ai = false, bool quick = false)
        {
            if (ship.disabled || !ship.LocalSim) return false;
            if (Busy && phase != Phase.RunUp) return false;
            float now = Time.timeSinceLevelLoad;
            if (now < cooldownUntil)
            {
                if (announceFailure) Announce($"{ship.unitName}: jump boosters ready in {Mathf.CeilToInt(cooldownUntil - now)} s");
                return false;
            }
            if (!TryPlan(ship, dest, out _, out _, out string why))
            {
                if (announceFailure) Announce($"{ship.unitName}: {why}");
                return false;
            }
            LeaveGroup();
            ordered = dest;
            orderAnnounce = announceFailure;
            aiJump = ai;
            quickRun = quick;
            resume = ai && ship.unitAI is ShipAI sa && aiDestination?.GetValue(sa) is GlobalPosition gp ? gp : (GlobalPosition?)null;
            runSpeedAt = Time.fixedTime; runSpeedRef = -1f; runReady = false; launchAt = -1f;
            SetPhase(Phase.RunUp);
            return true;
        }

        // what the unit info panel shows as the AI state while a jump is under way
        internal string StatusText
        {
            get
            {
                if (ship == null || rb == null) return null;
                if (ship.LocalSim)
                    return phase == Phase.RunUp ? "aligning to jump" : phase == Phase.Idle ? null : "jumping";
                return !ship.disabled && HeightAboveWater(rb.worldCenterOfMass) > 15f ? "jumping" : null;
            }
        }

        internal bool OffCooldown => Time.timeSinceLevelLoad >= cooldownUntil;
        internal GlobalPosition Ordered => ordered;

        // ---------- group jumps: the leader waits for the group's run-ups and fires them all on the same step ----------
        private ShardJumper groupLeader;
        private List<ShardJumper> groupMembers;
        private bool runReady, aiJump, quickRun;
        private float launchAt = -1f;               // a group member's turn to launch, staggered after the leader
        private GlobalPosition? resume;

        internal void LeadGroup(List<ShardJumper> members)
        {
            groupMembers = members;
            foreach (var m in members) m.groupLeader = this;
        }

        private void LeaveGroup()
        {
            if (groupLeader != null && groupLeader.groupMembers != null) groupLeader.groupMembers.Remove(this);
            groupLeader = null;
            if (groupMembers != null)
                foreach (var m in groupMembers) if (m != null && m.groupLeader == this) m.groupLeader = null;
            groupMembers = null;
        }

        // A plain move order during the run-up calls the jump off; the ship AI takes over again.
        internal void CancelRunUp()
        {
            if (phase != Phase.RunUp) return;
            StopInputs();
            LeaveGroup();
            phase = Phase.Idle;
            Plugin.Log.LogInfo($"{ship.unitName} jump run-up called off by a new order");
        }

        private void CallOff(string why)
        {
            StopInputs();
            LeaveGroup();
            phase = Phase.Idle;
            if (orderAnnounce) Announce($"{ship.unitName}: jump called off, {why}");
            else Plugin.Log.LogInfo($"{ship.unitName} jump called off: {why}");
            // sail instead: an AI jump goes back to the AI's own route, an ordered one sails to the ordered point
            if (ship.unitAI is ShipAI ai0)
            {
                if (aiJump) ResumeRoute(ai0, resume ?? ordered);
                else aiSetDestination?.Invoke(ai0, new object[] { ordered });
            }
        }

        private void StopInputs()
        {
            var inputs = ship.GetInputs();
            if (inputs != null) { inputs.throttle = 0f; inputs.steering = 0f; }
        }

        private void RunUp()
        {
            var inputs = ship.GetInputs();
            Vector3 here = rb.worldCenterOfMass, to = ordered.ToLocalPosition() - here;
            to.y = 0f;
            Vector3 fwd = transform.forward; fwd.y = 0f;
            float angle = Vector3.SignedAngle(fwd, to, Vector3.up);
            if (inputs != null)
            {
                inputs.throttle = 1f;
                // the ship AI's own gain and sign: positive steering swings the bow to the left
                inputs.steering = Mathf.Clamp(-angle * 0.1f, -1f, 1f);
            }
            float speed = Vector3.Dot(rb.linearVelocity, transform.forward), now = Time.fixedTime;
            if (now - runSpeedAt >= 3f)
            {
                bool flat = runSpeedRef >= 0f && speed - runSpeedRef < 0.15f;   // no longer gaining speed
                runSpeedRef = speed; runSpeedAt = now;
                runReady = Mathf.Abs(angle) < 5f && flat;
            }
            float ran = now - phaseStart, limit = Plugin.RunUpSeconds.Value, abs = Mathf.Abs(angle);
            if (abs >= 5f) runReady = false;
            if (quickRun && abs < 10f) runReady = true;
            if (ran > limit && abs < 15f) runReady = true;                   // long enough: go if roughly pointing there

            if (launchAt > 0f)
            {
                // the group has gone: launch on this ship's turn, still steering down the line until then
                if (now >= launchAt) { launchAt = -1f; Launch(); }
                return;
            }
            if (groupLeader != null)
            {
                // a member waits for its leader's signal; on its own after the leader stops leading
                if (ran > limit + 90f) CallOff("could not join the group's launch");
                return;
            }
            if (groupMembers != null)
            {
                groupMembers.RemoveAll(m => m == null || m.phase != Phase.RunUp || m.groupLeader != this);
                bool all = groupMembers.TrueForAll(m => m.runReady);
                if (runReady && (all || ran > limit))
                {
                    var go = new List<ShardJumper>(groupMembers);
                    LeaveGroup();
                    // the leader goes first, then each ship 0.5 to 4 s after the one before it
                    Launch();
                    float at = now;
                    foreach (var m in go)
                    {
                        if (!(m.runReady || ran > limit)) { m.CallOff("not ready for the group's launch"); continue; }
                        at += Random.Range(0.5f, 4f);
                        m.launchAt = at;
                    }
                    Plugin.Log.LogInfo($"{ship.unitName} led a group jump of {go.Count + 1}");
                    return;
                }
            }
            else if (runReady) { Launch(); return; }
            if (ran > limit + 60f) CallOff("could not turn toward the target");
        }

        private void Launch()
        {
            StopInputs();
            if (!TryPlan(ship, ordered, out landPoint, out float apexY, out string why)) { CallOff(why); return; }
            floatHeight = Mathf.Clamp(HeightAboveWater(rb.worldCenterOfMass), 0f, 15f);
            aimPoint = landPoint + Vector3.up * floatHeight;
            float y0 = rb.worldCenterOfMass.ToGlobalPosition().y;
            var start = ship.GlobalPosition();
            float d = new Vector3(aimPoint.x - start.x, 0f, aimPoint.z - start.z).magnitude;
            float T = ArrivalTime(d, y0, aimPoint.y, apexY, out gEff);
            arriveTime = Time.fixedTime + T;
            SetWaterDrag(false);
            SetPhase(Phase.Boost);
            Plugin.Log.LogInfo($"{ship.unitName} jump: {Mathf.RoundToInt(d)} m, apex {apexY:0} m, flight {T:0} s, booster lift {(G - gEff) / G:0.00} g, launch speed {rb.linearVelocity.magnitude:0.0} m/s, mass {rb.mass:0} kg");
        }

        private void SetPhase(Phase p)
        {
            phase = p;
            phaseStart = Time.fixedTime;
            Plugin.Log.LogInfo($"{ship.unitName} jump phase {p} at {ship.GlobalPosition()} speed {rb.linearVelocity.magnitude:0.0}");
        }

        // Water drag on the hull is huge for vertical motion; it is switched off for the launch and back on for the splash.
        private void SetWaterDrag(bool on)
        {
            foreach (var part in ship.parts)
            {
                if (part == null || !part.JobFields.IsCreated) continue;
                ref ShipPartFields f = ref part.JobFields.Ref();
                if (!on)
                {
                    if (!savedDrag.ContainsKey(part)) savedDrag[part] = f.directionalDrag;
                    f.directionalDrag = Vector3.zero;
                }
                else if (savedDrag.TryGetValue(part, out var d)) f.directionalDrag = d;
            }
            if (on) savedDrag.Clear();
        }

        private void FixedUpdate()
        {
            thrustAccel = Vector3.zero;
            if (!Busy || rb == null) return;
            if (ship.disabled) { Finish(false); return; }

            if (phase == Phase.RunUp) { RunUp(); return; }
            Vector3 p = rb.worldCenterOfMass, v = rb.linearVelocity, g = Physics.gravity;
            Vector3 aim = aimPoint.ToLocalPosition();
            float now = Time.fixedTime;
            Vector3 a = Vector3.zero;
            bool attitude = true, level = false;

            switch (phase)
            {
                case Phase.Boost:
                case Phase.Coast:
                {
                    float tgo = Mathf.Max(arriveTime - now, 2f);
                    Vector3 gE = Vector3.down * gEff, sustain = Vector3.up * (G - gEff);
                    Vector3 vReq = (aim - p - 0.5f * gE * tgo * tgo) / tgo;   // velocity that reaches the aim point on time
                    Vector3 dv = vReq - v;
                    if (phase == Phase.Boost)
                    {
                        // climb first: the vertical need (with the sustain) takes the thrust it wants, the run forward gets
                        // what is left, so the hull lifts clear of the water before it pushes along it
                        float ay = Mathf.Clamp(dv.y / 0.4f + sustain.y, -MaxAccel, MaxAccel);
                        Vector3 flat = new Vector3(dv.x, 0f, dv.z) / 0.4f;
                        a = Vector3.ClampMagnitude(flat, Mathf.Sqrt(Mathf.Max(0f, MaxAccel * MaxAccel - ay * ay))) + Vector3.up * ay;
                        if (dv.magnitude < 1f && HeightAboveWater(p) > 15f) SetPhase(Phase.Coast);
                        else if (now - phaseStart > 90f) SetPhase(Phase.Coast);
                    }
                    else
                    {
                        a = Vector3.ClampMagnitude(dv / 2f, 0.3f * G) + sustain;
                        // light the suicide burn when braking to the target now takes the planned braking
                        Vector3 toAim = aim - p;
                        float dist = Mathf.Max(toAim.magnitude, 1f), vIn = Vector3.Dot(v, toAim) / dist;
                        if (v.y <= 0f && vIn > 0f && vIn * vIn / (2f * dist) >= BrakeAccel) SetPhase(Phase.Retro);
                    }
                    break;
                }
                case Phase.Retro:
                {
                    // suicide burn: brake along the line to the target so the hull meets the water at TouchSpeed
                    Vector3 toAim = aim - p;
                    float dist = toAim.magnitude;
                    // constant braking that leaves TouchSpeed at the target, and a pull back onto the line
                    Vector3 u = toAim / Mathf.Max(dist, 1f);
                    float vIn = Vector3.Dot(v, u);
                    Vector3 vOff = v - vIn * u;
                    float brake = Mathf.Max(vIn * vIn - TouchSpeed * TouchSpeed, 0f) / (2f * Mathf.Max(dist, 1f));
                    a = Vector3.ClampMagnitude(-brake * u - vOff / 0.5f - g, MaxAccel);
                    level = HeightAboveWater(p) < floatHeight + 400f;
                    if (InWater(p) || now - phaseStart > 90f)
                    {
                        a = Vector3.zero;
                        SetWaterDrag(true);
                        SetPhase(Phase.Settle);
                    }
                    break;
                }
                case Phase.Settle:
                    attitude = false;
                    if (now - phaseStart > 5f) Finish(true);
                    break;
            }

            if (a != Vector3.zero) rb.AddForce(a, ForceMode.Acceleration);
            thrustAccel = a;
            if (attitude) HoldAttitude(p, v, aim, level);
        }

        private static float HeightAboveWater(Vector3 localPos) => WaterManager.GetHeightAboveWater(localPos, 1000f);

        // the hull has touched the water: its centre of mass is near its afloat height, or a hull part is wet
        private bool InWater(Vector3 p)
        {
            if (HeightAboveWater(p) < floatHeight + 2f) return true;
            foreach (var part in ship.parts)
                if (part != null && part.JobFields.IsCreated && part.JobFields.Ref().submergedAmount > 0.05f) return true;
            return false;
        }

        // Points the hull at the target and along its flight path (within 20 degrees), level for the landing.
        private void HoldAttitude(Vector3 p, Vector3 v, Vector3 aim, bool level)
        {
            Vector3 fwd = new Vector3(aim.x - p.x, 0f, aim.z - p.z);
            if (fwd.sqrMagnitude < 2500f) fwd = new Vector3(transform.forward.x, 0f, transform.forward.z);
            fwd.Normalize();
            float pitch = 0f;
            if (!level)
            {
                float vh = new Vector3(v.x, 0f, v.z).magnitude;
                pitch = Mathf.Clamp(Mathf.Atan2(v.y, Mathf.Max(vh, 1f)) * Mathf.Rad2Deg, -20f, 20f);
            }
            Vector3 right = Vector3.Cross(Vector3.up, fwd);
            Quaternion want = Quaternion.AngleAxis(-pitch, right) * Quaternion.LookRotation(fwd, Vector3.up);
            (want * Quaternion.Inverse(rb.rotation)).ToAngleAxis(out float ang, out Vector3 axis);
            if (ang > 180f) ang -= 360f;
            Vector3 err = !(float.IsNaN(axis.x) || float.IsInfinity(axis.x)) ? axis * (ang * Mathf.Deg2Rad) : Vector3.zero;
            Vector3 alpha = err * 1.5f - rb.angularVelocity * 2.5f;
            rb.AddTorque(Vector3.ClampMagnitude(alpha, 1.5f), ForceMode.Acceleration);
        }

        internal static readonly MethodInfo aiSetDestination = AccessTools.Method(typeof(ShipAI), "SetDestination");
        private static readonly FieldInfo aiCommanded = AccessTools.Field(typeof(ShipAI), "commandedDestination");

        private static readonly FieldInfo aiDestination = AccessTools.Field(typeof(ShipAI), "destination");
        private static readonly FieldInfo aiPathfinder = AccessTools.Field(typeof(ShipAI), "pathfinder");
        private static readonly FieldInfo aiKeel = AccessTools.Field(typeof(ShipAI), "keel");

        // Points the ship AI at a destination again with a fresh sea-lane route (works for unit-group followers too,
        // whose own SetDestination does not plan a route).
        internal static void ResumeRoute(ShipAI ai, GlobalPosition dest)
        {
            try
            {
                if (aiPathfinder?.GetValue(ai) is PathfindingAgent pf && NetworkSceneSingleton<LevelInfo>.i != null)
                {
                    dest = pf.GetWaterPosition(ai.transform.GlobalPosition(), dest);
                    pf.Pathfind(NetworkSceneSingleton<LevelInfo>.i.seaLanes, dest, aiKeel?.GetValue(ai) as Transform ?? ai.transform);
                    aiDestination?.SetValue(ai, dest);
                }
                if (ai.state == ShipAI.ShipAIState.holding) ai.state = ShipAI.ShipAIState.navigating;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"could not resume the route: {e.Message}"); }
        }

        private void Finish(bool landed)
        {
            SetWaterDrag(true);
            phase = Phase.Idle;
            cooldownUntil = Time.timeSinceLevelLoad + Plugin.CooldownSeconds.Value;
            Plugin.Log.LogInfo($"{ship.unitName} jump {(landed ? "landed" : "ended")} at {ship.GlobalPosition()}");
            if (!landed || ship.disabled) return;
            if (!(ship.unitAI is ShipAI ai)) return;
            if (aiJump)
            {
                // an AI jump carries on to wherever the AI was going
                if (resume.HasValue) ResumeRoute(ai, resume.Value);
                return;
            }
            // an ordered jump holds at the splashdown point, as after any ordered move
            aiSetDestination?.Invoke(ai, new object[] { ship.GlobalPosition() });
            aiCommanded?.SetValue(ai, true);
            ai.ArriveAtCommandedDestination();
        }
    }
}
