using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ShardJump
{
    // When the AI uses the jump, on the host only. It never changes how the ship AI sails or fights; it only decides,
    // now and then, that a jump from here would serve the AI's own plan better:
    //  - Escape: more than 6 missiles are aimed at the Shard. Jump ahead (within 30 degrees of the bow), preferring
    //    water with terrain between it and the missiles, launching as soon as the bow is on the line.
    //  - Break away: badly damaged with enemy ships near. Jump toward the nearest friendly ship or objective.
    //  - Route: the AI's sea-lane route is much longer than a jump: at least 25% and 2 minutes saved. The launch and
    //    landing points lie on that route, so the Shard is already heading the right way. When attacking, the landing
    //    point stays outside the standoff range from the target.
    // Nearby AI Shards of the same side that are free join a jump and land in the same formation.
    public class ShardJumpAI : MonoBehaviour
    {
        private const float WaterSpeed = 15f;            // m/s, a Shard at full throttle
        private const float RunUpCost = 40f;             // s, turn and run-up before a route jump
        private const float FlightOverhead = 35f;        // s, climb and landing burn on top of distance / cruise speed
        private const float GroupRadius = 3000f;
        private const int SalvoSize = 6;
        private const float BreakAwayHealth = 0.4f, BreakAwayEnemyRange = 10000f;
        private const float EnemyNearLanding = 2000f;

        private Ship ship;
        private ShardJumper jumper;
        private float nextQuick, nextRoute;

        private static readonly FieldInfo fPathfinder = AccessTools.Field(typeof(ShipAI), "pathfinder");
        private static readonly FieldInfo fWaypoints = AccessTools.Field(typeof(PathfindingAgent), "waypoints");
        private static readonly FieldInfo fCommanded = AccessTools.Field(typeof(ShipAI), "commandedDestination");
        private static readonly FieldInfo fDestination = AccessTools.Field(typeof(ShipAI), "destination");
        private static readonly FieldInfo fTarget = AccessTools.Field(typeof(ShipAI), "currentTarget");
        private static readonly FieldInfo fStandoff = AccessTools.Field(typeof(ShipAI), "standoffDistance");

        private void Start()
        {
            ship = GetComponent<Ship>();
            jumper = GetComponent<ShardJumper>();
            nextQuick = Time.time + Random.Range(1f, 3f);
            Health();   // note each part's full hit points while the hull is whole
            nextRoute = Time.time + Random.Range(5f, 15f);
        }

        private void Update()
        {
            if (!Plugin.AIJumps.Value || ship == null || jumper == null || !ship.LocalSim || ship.disabled) return;
            if (jumper.Busy || !jumper.OffCooldown || !(ship.unitAI is ShipAI ai)) return;
            float now = Time.time;
            if (now >= nextQuick)
            {
                nextQuick = now + 1f;
                if (TryEscapeSalvo() || TryBreakAway()) { nextRoute = now + 10f; return; }
            }
            if (now >= nextRoute)
            {
                nextRoute = now + 10f;
                TryRouteJump(ai);
            }
        }

        // ---------- shared checks ----------

        private bool Afloat => WaterManager.GetHeightAboveWater(ship.rb.worldCenterOfMass, 1000f) < 15f;

        private bool IsEnemy(Unit u) => u != null && !u.disabled && u.NetworkHQ != null && ship.NetworkHQ != null && u.NetworkHQ != ship.NetworkHQ;

        private bool EnemyShipNear(GlobalPosition at, float range)
        {
            foreach (var u in UnitRegistry.allUnits)
                if (u is Ship && IsEnemy(u) && FastMath.InRange(u.GlobalPosition(), at, range)) return true;
            return false;
        }

        // share of the hull's hit points left, against what each part had when the Shard appeared
        private readonly Dictionary<UnitPart, float> fullHp = new Dictionary<UnitPart, float>();

        private float Health()
        {
            float sum = 0f, full = 0f;
            foreach (var p in ship.parts)
            {
                if (p == null) continue;
                if (!fullHp.TryGetValue(p, out float f)) fullHp[p] = f = Mathf.Max(p.hitPoints, 1f);
                sum += Mathf.Clamp(p.hitPoints, 0f, f); full += f;
            }
            return full > 0f ? sum / full : 1f;
        }

        // ---------- escape a missile salvo ----------

        private readonly List<Missile> incoming = new List<Missile>();

        private bool TryEscapeSalvo()
        {
            incoming.Clear();
            var me = ship.persistentID;
            foreach (var u in UnitRegistry.allUnits)
                if (u is Missile m && !m.disabled && m.targetID == me) incoming.Add(m);
            if (incoming.Count <= SalvoSize) return false;

            Vector3 fwd = transform.forward; fwd.y = 0f; fwd.Normalize();
            var here = ship.GlobalPosition();
            var spots = new List<(float score, GlobalPosition at)>();
            for (int b = -30; b <= 30; b += 10)
            {
                Vector3 dir = Quaternion.AngleAxis(b, Vector3.up) * fwd;
                for (float d = 6000f; d <= Mathf.Min(20000f, Plugin.MaxRangeKm.Value * 1000f); d += 2000f)
                {
                    var p = here + dir * d;
                    if (!ShardJumper.WaterSurfaceAt(p.x, p.z, out float surf)) continue;
                    p = new GlobalPosition(p.x, surf, p.z);
                    if (EnemyShipNear(p, EnemyNearLanding)) continue;
                    float score = d / 2000f - Mathf.Abs(b) / 15f;
                    foreach (var m in incoming)                       // terrain between the missile and the landing point
                        if (TerrainBetween(m.GlobalPosition(), p)) score += 3f;
                    spots.Add((score, p));
                }
            }
            spots.Sort((a, b) => b.score.CompareTo(a.score));
            bool started = false;
            for (int i = 0; i < spots.Count && i < 4 && !started; i++)
                started = jumper.TryStart(spots[i].at, announceFailure: false, ai: true, quick: true);
            if (!started) return false;
            Plugin.Log.LogInfo($"{ship.unitName}: {incoming.Count} missiles inbound, jumping clear");
            return true;
        }

        private static bool TerrainBetween(GlobalPosition a, GlobalPosition b)
        {
            Vector3 la = a.ToLocalPosition(), lb = b.ToLocalPosition() + Vector3.up * 20f;
            return Physics.Linecast(la, lb, 1 << PhysicsLayers.Statics | 1 << PhysicsLayers.Default, QueryTriggerInteraction.Ignore);
        }

        // ---------- break away when badly damaged ----------

        private bool TryBreakAway()
        {
            if (Health() >= BreakAwayHealth || !Afloat) return false;
            var here = ship.GlobalPosition();
            if (!EnemyShipNear(here, BreakAwayEnemyRange)) return false;
            // the nearest friendly ship farther than the shortest jump, else the nearest objective
            GlobalPosition? goal = null; float bestD = float.MaxValue;
            float minD = Plugin.MinRangeKm.Value * 1000f + 1000f;
            foreach (var u in UnitRegistry.allUnits)
            {
                if (!(u is Ship) || u == ship || u.disabled || u.NetworkHQ != ship.NetworkHQ) continue;
                float d = FastMath.Distance(here, u.GlobalPosition());
                if (d > minD && d < bestD) { bestD = d; goal = u.GlobalPosition(); }
            }
            if (goal == null && MissionPosition.TryGetClosestObjectivePosition(ship, out var obj)) goal = obj.Position;
            if (goal == null) return false;
            Vector3 flat = goal.Value - here; flat.y = 0f;
            float dist = Mathf.Min(flat.magnitude - 1000f, Plugin.MaxRangeKm.Value * 1000f);
            if (dist < Plugin.MinRangeKm.Value * 1000f) return false;
            if (!FindWaterNear(here + flat.normalized * dist, out var land) || EnemyShipNear(land, EnemyNearLanding)) return false;
            if (!jumper.TryStart(land, announceFailure: false, ai: true)) return false;
            Plugin.Log.LogInfo($"{ship.unitName}: badly damaged, jumping away toward friendly water");
            RecruitGroup(land);
            return true;
        }

        private static bool FindWaterNear(GlobalPosition p, out GlobalPosition water)
        {
            for (float r = 0f; r <= 3000f; r += 500f)
                for (int a = 0; a < (r == 0f ? 1 : 8); a++)
                {
                    var q = p + Quaternion.AngleAxis(a * 45f, Vector3.up) * Vector3.forward * r;
                    if (ShardJumper.WaterSurfaceAt(q.x, q.z, out float surf)) { water = new GlobalPosition(q.x, surf, q.z); return true; }
                }
            water = p;
            return false;
        }

        // ---------- route jumps ----------

        private readonly List<GlobalPosition> route = new List<GlobalPosition>();
        private readonly List<float> along = new List<float>();

        private void TryRouteJump(ShipAI ai)
        {
            if (ship.holdPosition || (fCommanded?.GetValue(ai) is bool c && c)) return;   // player orders work as before
            if (ai.state != ShipAI.ShipAIState.navigating && ai.state != ShipAI.ShipAIState.attacking) return;
            if (!Afloat) return;
            if (!(fPathfinder?.GetValue(ai) is PathfindingAgent pf) || !(fWaypoints?.GetValue(pf) is List<GlobalPosition> wps) || wps.Count == 0) return;
            if (!(fDestination?.GetValue(ai) is GlobalPosition dest)) return;

            // when attacking, stop at the standoff range from the target, and do not jump when already close
            float keepOff = 0f;
            Unit target = ai.state == ShipAI.ShipAIState.attacking ? fTarget?.GetValue(ai) as Unit : null;
            if (target != null)
            {
                keepOff = fStandoff?.GetValue(ai) is float so ? so : 6000f;
                if (FastMath.InRange(ship.GlobalPosition(), dest, keepOff + 3000f)) return;
            }

            // the route as a polyline sampled every 1 km
            route.Clear(); along.Clear();
            var prev = ship.GlobalPosition();
            route.Add(prev); along.Add(0f);
            float total = 0f, step = 1000f, carry = 0f;
            foreach (var w in wps)
            {
                Vector3 seg = w - prev; seg.y = 0f;
                float len = seg.magnitude;
                for (float s = step - carry; s < len; s += step)
                {
                    route.Add(prev + seg * (s / len)); along.Add(total + s);
                }
                total += len;
                carry = (carry + len) % step;
                prev = w;
            }
            route.Add(prev); along.Add(total);
            float sailTime = total / WaterSpeed;
            if (sailTime < 240f) return;

            float minD = Plugin.MinRangeKm.Value * 1000f, maxD = Plugin.MaxRangeKm.Value * 1000f, cruise = Mathf.Max(Plugin.CruiseSpeed.Value, 20f);
            float bestTime = sailTime; int bestL = -1, bestD = -1;
            var dropAt = new List<(float time, int d)>();
            for (int l = 0; l < route.Count; l++)
            {
                for (int d = route.Count - 1; d > l; d--)
                {
                    Vector3 flat = route[d] - route[l]; flat.y = 0f;
                    float straight = flat.magnitude;
                    if (straight < minD || straight > maxD) continue;
                    if (target != null && FastMath.InRange(route[d], dest, keepOff)) continue;
                    float t = along[l] / WaterSpeed + RunUpCost + straight / cruise + FlightOverhead + (total - along[d]) / WaterSpeed;
                    if (t < bestTime) { bestTime = t; bestL = l; bestD = d; }
                    if (along[l] < 1500f) dropAt.Add((t, d));
                }
            }
            if (bestL < 0) return;
            float saved = sailTime - bestTime;
            if (saved < 120f || saved < 0.25f * sailTime) return;
            if (along[bestL] > 1500f) return;      // the best launch point is farther along: keep sailing to it

            // launch from here: try the quickest landing points until one passes the full flight check
            dropAt.Sort((a, b) => a.time.CompareTo(b.time));
            int tries = 0;
            foreach (var (t, d) in dropAt)
            {
                if (sailTime - t < 120f || sailTime - t < 0.25f * sailTime || ++tries > 4) break;
                var p = route[d];
                if (!ShardJumper.WaterSurfaceAt(p.x, p.z, out float surf)) continue;
                var land = new GlobalPosition(p.x, surf, p.z);
                if (EnemyShipNear(land, EnemyNearLanding)) continue;
                if (!jumper.TryStart(land, announceFailure: false, ai: true)) continue;
                Plugin.Log.LogInfo($"{ship.unitName}: route jump saves {saved:0} s of {sailTime:0} s sailing");
                RecruitGroup(land);
                return;
            }
        }

        // ---------- group jumps ----------

        // Free AI Shards of the same side within 3 km jump with this one, each landing at the leader's landing point
        // plus its own offset from the leader, turned onto the jump heading.
        private void RecruitGroup(GlobalPosition land)
        {
            var here = ship.GlobalPosition();
            Vector3 fwd = transform.forward; fwd.y = 0f;
            Vector3 jumpDir = land - here; jumpDir.y = 0f;
            if (fwd.sqrMagnitude < 0.01f || jumpDir.sqrMagnitude < 1f) return;
            Quaternion turn = Quaternion.FromToRotation(fwd.normalized, jumpDir.normalized);
            var members = new List<ShardJumper>();
            foreach (var u in UnitRegistry.allUnits)
            {
                if (!(u is Ship other) || other == ship || other.disabled || other.NetworkHQ != ship.NetworkHQ) continue;
                if (!FastMath.InRange(here, other.GlobalPosition(), GroupRadius)) continue;
                var j = other.GetComponent<ShardJumper>();
                if (j == null || j.Busy || !j.OffCooldown || !other.LocalSim || other.holdPosition) continue;
                if (other.unitAI is ShipAI oai && fCommanded?.GetValue(oai) is bool oc && oc && !SameUnitGroup(other)) continue;
                if (WaterManager.GetHeightAboveWater(other.rb.worldCenterOfMass, 1000f) > 15f) continue;
                Vector3 offset = other.GlobalPosition() - here; offset.y = 0f;
                var spot = land + turn * offset;
                if (!ShardJumper.WaterSurfaceAt(spot.x, spot.z, out float surf)) continue;
                if (j.TryStart(new GlobalPosition(spot.x, surf, spot.z), announceFailure: false, ai: true)) members.Add(j);
            }
            if (members.Count == 0) return;
            jumper.LeadGroup(members);
            Plugin.Log.LogInfo($"{ship.unitName} leads {members.Count} Shards into a group jump");
        }

        private bool SameUnitGroup(Ship other)
            => ship.TryGetUnitGroup(out var a) && other.TryGetUnitGroup(out var b) && a == b;
    }
}
