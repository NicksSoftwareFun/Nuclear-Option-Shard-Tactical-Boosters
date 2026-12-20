using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ShardJump
{
    // Exhaust at every nozzle cut into the hull, using the Mercator's JATO_F fire, smoke and trail (bottles left out).
    // Launch: stern main and the aft pair. Landing burn: bow main and the bow-facet pair. Sustain: the four midship
    // ports, lit the whole time the hull is in the air. The host knows the phase; other players infer it from the
    // hull's motion, so no extra network traffic is needed.
    public class ShardJumpFx : MonoBehaviour
    {
        private const float MainScale = 6f, SmallScale = 2.5f;
        private const float LandingModeHeight = 75f;     // m above the water: both mains on, small nozzles trim in pulses

        private class Pod
        {
            public GameObject root;
            public readonly List<ParticleSystem> systems = new List<ParticleSystem>();
            public readonly List<TrailEmitter> trails = new List<TrailEmitter>();
            public NozzleTable.Group group;
            public bool on;
            public float nextPulse, pulseUntil;
        }

        private class Bank
        {
            public readonly List<Pod> pods = new List<Pod>();
            public readonly List<AudioSource> audio = new List<AudioSource>();
            public bool on;
        }

        private ShardJumper jumper;
        private Ship ship;
        private readonly Bank launch = new Bank(), cruise = new Bank(), landing = new Bank(), sustain = new Bank();
        private Vector3 lastVel, accel;
        private float boostHold, retroHold, floatHeight = 5f;

        // Spray where the main exhaust meets the water: the game's own rotor-wash water spray (from an aircraft's
        // Downwash), kept going while the exhaust reaches the water, plus the game's large splash in bursts.
        private class Spray
        {
            public NozzleTable.Nozzle nozzle;
            public GameObject root;
            public ParticleSystem[] systems = new ParticleSystem[0];
            public bool playing;
            public float nextSplash;
        }
        private const float SprayReach = 120f, SplashReach = 45f, SprayScale = 3f;
        private Spray launchSpray, landingSpray;
        private static GameObject sprayTemplate;
        private static bool spraySearched;

        private static GameObject FindSprayTemplate()
        {
            if (spraySearched) return sprayTemplate;
            spraySearched = true;
            var f = AccessTools.Field(typeof(Downwash), "waterSprayTransform");
            foreach (var d in Resources.FindObjectsOfTypeAll<Downwash>())
            {
                if (d == null || f == null) continue;
                if (f.GetValue(d) is Transform t && t != null && t.GetComponentsInChildren<ParticleSystem>(true).Length > 0)
                {
                    sprayTemplate = t.gameObject;
                    break;
                }
            }
            Plugin.Log.LogInfo(sprayTemplate != null ? $"exhaust water spray from {sprayTemplate.name}" : "no rotor-wash spray found, exhaust on water uses splashes only");
            return sprayTemplate;
        }

        private Spray MakeSpray(NozzleTable.Group g)
        {
            var sp = new Spray();
            foreach (var n in NozzleTable.All) if (n.group == g) { sp.nozzle = n; break; }
            var tpl = FindSprayTemplate();
            if (tpl != null)
            {
                sp.root = Instantiate(tpl, Datum.origin);
                sp.root.name = "ShardJump_Spray";
                sp.root.transform.rotation = Quaternion.identity;
                sp.root.transform.localScale = Vector3.one * SprayScale;
                sp.root.SetActive(true);
                sp.systems = sp.root.GetComponentsInChildren<ParticleSystem>(true);
                foreach (var ps in sp.systems)
                {
                    var main = ps.main;
                    main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
            }
            return sp;
        }

        // the exhaust line from the nozzle down to the water, if it reaches
        private bool ExhaustOnWater(Spray sp, float reach, out Vector3 point)
        {
            point = default;
            Vector3 exit = ship.transform.TransformPoint(sp.nozzle.exit), dir = ship.transform.TransformDirection(sp.nozzle.exhaust);
            if (dir.y > -0.2f) return false;
            float h = WaterManager.GetHeightAboveWater(exit, 1000f);
            if (h < -2f) return false;
            float along = Mathf.Max(h, 0f) / -dir.y;
            if (along > reach) return false;
            point = exit + dir * along;
            point.y = exit.y - h;
            return true;
        }

        private void UpdateSpray(Spray sp, bool firing)
        {
            if (sp == null) return;
            Vector3 at = default;
            bool on = firing && ExhaustOnWater(sp, SprayReach, out at);
            if (on && sp.root != null) sp.root.transform.position = at;
            if (sp.root != null && on != sp.playing)
                foreach (var ps in sp.systems)
                    if (ps != null) { if (on) ps.Play(false); else ps.Stop(false, ParticleSystemStopBehavior.StopEmitting); }
            sp.playing = on;
            // big splashes where the exhaust hits close below
            if (firing && Time.time >= sp.nextSplash && ExhaustOnWater(sp, SplashReach, out Vector3 hit))
            {
                sp.nextSplash = Time.time + 0.3f;
                var pem = SceneSingleton<ParticleEffectManager>.i;
                if (pem != null && GameAssets.i != null && GameAssets.i.splash_large != null)
                {
                    Vector2 r = Random.insideUnitCircle * 6f;
                    pem.GetPrefabEffect(GameAssets.i.splash_large).Play(hit + new Vector3(r.x, 0f, r.y), Quaternion.LookRotation(Vector3.up));
                }
            }
        }

        private void OnDestroy()
        {
            if (launchSpray?.root != null) Destroy(launchSpray.root);
            if (landingSpray?.root != null) Destroy(landingSpray.root);
        }

        private static MountedJATO template;
        private static bool searched;
        private static AudioClip crackle;
        private static readonly FieldInfo fSystems = AccessTools.Field(typeof(MountedJATO), "particleSystems");
        private static readonly FieldInfo fAudio = AccessTools.Field(typeof(MountedJATO), "audioSource");
        private static readonly FieldInfo fThrust = AccessTools.Field(typeof(MountedJATO), "thrustTransform");
        private static readonly FieldInfo fTrailLife = AccessTools.Field(typeof(TrailEmitter), "emitLifetime");
        private static readonly FieldInfo fTrailDelay = AccessTools.Field(typeof(TrailEmitter), "emitDelay");

        private static MountedJATO FindTemplate()
        {
            if (searched) return template;
            searched = true;
            foreach (var m in Resources.FindObjectsOfTypeAll<MountedJATO>())
            {
                if (m == null) continue;
                if (template == null || m.name == "JATO_F") template = m;
            }
            Plugin.Log.LogInfo(template != null ? $"booster effects from {template.name}" : "no JATO found, boosters will have no effects");
            return template;
        }

        internal void Init(ShardJumper j)
        {
            jumper = j;
            ship = j.ship;
            ShardHull.Apply(ship);
            launchSpray = MakeSpray(NozzleTable.Group.LaunchMain);
            landingSpray = MakeSpray(NozzleTable.Group.LandingMain);
            var tpl = FindTemplate();
            if (tpl == null) return;
            foreach (var n in NozzleTable.All)
            {
                bool main = n.group == NozzleTable.Group.LaunchMain || n.group == NozzleTable.Group.LandingMain;
                // the small aft pair fires for the launch and stays lit through the cruise
                var bank = n.group == NozzleTable.Group.Sustain ? sustain
                    : n.group == NozzleTable.Group.Launch ? cruise
                    : n.group == NozzleTable.Group.Landing || n.group == NozzleTable.Group.LandingMain ? landing : launch;
                bank.pods.Add(MakePod(tpl, n, main ? MainScale : SmallScale, main));
            }
            // one roar per bank: at the stern main, the bow main, and amidships
            var src = fAudio.GetValue(tpl) as AudioSource;
            if (src != null)
            {
                AddAudio(launch, src, Centre(NozzleTable.Group.LaunchMain), 1.0f);
                AddAudio(landing, src, Centre(NozzleTable.Group.LandingMain), 1.0f);
                AddAudio(sustain, src, Centre(NozzleTable.Group.Sustain), 0.6f);
            }
        }

        private static Vector3 Centre(NozzleTable.Group g)
        {
            Vector3 sum = Vector3.zero; int n = 0;
            foreach (var z in NozzleTable.All) if (z.group == g) { sum += z.exit; n++; }
            return n > 0 ? sum / n : Vector3.zero;
        }

        private Pod MakePod(MountedJATO tpl, NozzleTable.Nozzle nz, float scale, bool withTrail)
        {
            var pod = new Pod { root = new GameObject("ShardJumpNozzle"), group = nz.group, nextPulse = Time.time + Random.Range(0f, 1f) };
            var t = pod.root.transform;
            t.SetParent(ship.transform, false);
            t.localPosition = nz.exit;
            Transform tr = tpl.transform;
            var thrustT = fThrust.GetValue(tpl) as Transform;
            Vector3 tplThrust = thrustT != null ? Quaternion.Inverse(tr.rotation) * thrustT.forward : Vector3.forward;
            // the thrust pushes the hull opposite to the exhaust
            t.localRotation = Quaternion.FromToRotation(tplThrust, -nz.exhaust);
            t.localScale = Vector3.one * scale;

            // one bottle's fire, moved so it comes out of the nozzle; the smoke keeps its place relative to that fire
            var systems = fSystems.GetValue(tpl) as ParticleSystem[];
            ParticleSystem fire = null;
            if (systems != null)
                foreach (var ps in systems)
                    if (ps != null && ps.transform.parent != null && ps.transform.parent.GetComponent<MeshRenderer>() != null) { fire = ps; break; }
            Vector3 origin = fire != null ? tr.InverseTransformPoint(fire.transform.position) : Vector3.zero;
            Transform bottle = fire != null ? fire.transform.parent : null;

            void Copy(Transform srcT, bool isFire)
            {
                var c = Instantiate(srcT.gameObject, t, false);
                c.transform.localPosition = tr.InverseTransformPoint(srcT.position) - origin;
                c.transform.localRotation = Quaternion.Inverse(tr.rotation) * srcT.rotation;
                c.transform.localScale = srcT.lossyScale;
                // looks only: no colliders (they would join the hull's rigidbody), and no bottle: the hull is the nozzle
                foreach (var col in c.GetComponentsInChildren<Collider>(true)) Destroy(col);
                foreach (var mr in c.GetComponentsInChildren<MeshRenderer>(true)) mr.enabled = false;
                foreach (var ps in c.GetComponentsInChildren<ParticleSystem>(true))
                {
                    var main = ps.main;
                    main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                    main.playOnAwake = false;
                    var coll = ps.collision; coll.enabled = false;   // exhaust must not push on the hull it comes out of
                    Steady(ps);
                    if (isFire)
                    {
                        // a long, fat plume: bigger flames that live longer
                        main.startSizeMultiplier *= Plugin.FireSize.Value;
                        main.startLifetimeMultiplier *= Mathf.Sqrt(Plugin.FireSize.Value);
                        // The flame is a few long streaks. Simulated in world space on a hull that speeds up and
                        // tilts, each streak's length and place jump around and the gaps between them show as
                        // flicker. Attached to the nozzle and three times as dense, it reads as one steady plume.
                        main.simulationSpace = ParticleSystemSimulationSpace.Local;
                        var fem = ps.emission;
                        fem.rateOverTimeMultiplier *= 3f;
                        fem.rateOverDistance = new ParticleSystem.MinMaxCurve(0f);
                    }
                    Describe(ps, isFire);
                    RoomFor(ps);
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    if (!pod.systems.Contains(ps)) pod.systems.Add(ps);
                }
                foreach (var te in c.GetComponentsInChildren<TrailEmitter>(true))
                {
                    if (!withTrail) { Destroy(te); continue; }
                    te.rb = ship.rb;
                    te.enabled = false;
                    pod.trails.Add(te);
                }
            }
            if (bottle != null) Copy(bottle, true);
            if (systems != null)
                foreach (var ps in systems)
                    if (ps != null && (bottle == null || !ps.transform.IsChildOf(bottle)) && ps.transform.parent?.GetComponent<MeshRenderer>() == null)
                        Copy(ps.transform, false);   // smoke
            if (withTrail)
                foreach (var te in tpl.GetComponentsInChildren<TrailEmitter>(true)) Copy(te.transform, false);
            return pod;
        }

        // The JATO's effect is shaped over its 6 s burn (rates and sizes on curves, bursts); replayed in a loop that
        // shape pulses. Hold every curve at its peak and loop, so the flame burns steadily for as long as it is on.
        private static void Steady(ParticleSystem ps)
        {
            var main = ps.main;
            float dur = Mathf.Max(main.duration, 0.1f);
            main.loop = true;
            main.startDelay = 0f;
            main.startSize = Peak(main.startSize);
            main.startSpeed = Peak(main.startSpeed);
            main.startLifetime = Peak(main.startLifetime);
            var em = ps.emission;
            float rate = PeakValue(em.rateOverTime);
            if (em.burstCount > 0)
            {
                var bursts = new ParticleSystem.Burst[em.burstCount];
                em.GetBursts(bursts);
                float perSecond = 0f;
                foreach (var b in bursts)
                    perSecond += PeakValue(b.count) * Mathf.Max(b.cycleCount, 1) * b.probability / dur;
                em.SetBursts(new ParticleSystem.Burst[0]);
                rate += perSecond;
            }
            // a JATO is fired from a fast aircraft, so part of its flame is emitted per metre travelled; a Shard lifting
            // off moves slowly, so that part dries up and the flame blinks. Emit it per second as at 100 m/s as well.
            float perMetre = PeakValue(em.rateOverDistance);
            if (perMetre > 0f) rate += perMetre * 100f;
            em.rateOverTime = new ParticleSystem.MinMaxCurve(rate);
        }

        // enough particle room for the steady rate at the longest lifetime, so emission never stalls on the cap
        private static void RoomFor(ParticleSystem ps)
        {
            var main = ps.main;
            var em = ps.emission;
            float live = PeakValue(em.rateOverTime) * PeakValue(main.startLifetime) * main.startLifetimeMultiplier
                         + PeakValue(em.rateOverDistance) * 200f * PeakValue(main.startLifetime);
            int need = Mathf.CeilToInt(live * 1.5f) + 50;
            if (main.maxParticles < need)
            {
                if (!logged.Contains(ps.name)) { logged.Add(ps.name); Plugin.Log.LogInfo($"booster effect {ps.name}: particle cap {main.maxParticles} raised to {need}"); }
                main.maxParticles = need;
            }
        }
        private static readonly HashSet<string> logged = new HashSet<string>();

        private static void Describe(ParticleSystem ps, bool fire)
        {
            if (!logged.Add("d:" + ps.name)) return;
            var m = ps.main; var r = ps.GetComponent<ParticleSystemRenderer>();
            Plugin.Log.LogInfo($"booster effect {ps.name} ({(fire ? "fire" : "smoke/trail")}): render {r?.renderMode}, space {m.simulationSpace}, " +
                $"rate {PeakValue(ps.emission.rateOverTime) * ps.emission.rateOverTimeMultiplier:0.#}/s, life {PeakValue(m.startLifetime) * m.startLifetimeMultiplier:0.##} s, max {m.maxParticles}");
        }

        private static ParticleSystem.MinMaxCurve Peak(ParticleSystem.MinMaxCurve c)
            => c.mode == ParticleSystemCurveMode.Curve || c.mode == ParticleSystemCurveMode.TwoCurves
                ? new ParticleSystem.MinMaxCurve(PeakValue(c)) : c;

        private static float PeakValue(ParticleSystem.MinMaxCurve c)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant: return c.constant;
                case ParticleSystemCurveMode.TwoConstants: return c.constantMax;
                default:
                {
                    float best = 0f;
                    for (int i = 0; i <= 20; i++) best = Mathf.Max(best, c.Evaluate(i / 20f, 1f));
                    return best;
                }
            }
        }

        // the JATO roar played much lower, with a crackle on top
        private void AddAudio(Bank bank, AudioSource src0, Vector3 localPos, float volume)
        {
            var go = new GameObject("ShardJumpRoar");
            go.transform.SetParent(ship.transform, false);
            go.transform.localPosition = localPos;
            AudioSource Make(AudioClip clip, float pitch, float vol)
            {
                var a = go.AddComponent<AudioSource>();
                a.clip = clip;
                a.outputAudioMixerGroup = src0.outputAudioMixerGroup;
                a.volume = src0.volume * vol;
                a.pitch = pitch;
                a.loop = true;
                a.spatialBlend = src0.spatialBlend;
                a.rolloffMode = src0.rolloffMode;
                a.minDistance = src0.minDistance * 4f;
                a.maxDistance = src0.maxDistance * 4f;
                a.dopplerLevel = src0.dopplerLevel;
                a.spread = src0.spread;
                a.priority = src0.priority;
                a.playOnAwake = false;
                a.enabled = false;
                return a;
            }
            bank.audio.Add(Make(src0.clip, src0.pitch * Plugin.RoarPitch.Value, volume));
            bank.audio.Add(Make(Crackle(), 1f, volume * Plugin.CrackleVolume.Value));
        }

        // Rocket crackle made once at load: sparse sharp pops of varied size over a low rumble, as a seamless loop.
        private static AudioClip Crackle()
        {
            if (crackle != null) return crackle;
            const int rate = 44100, len = rate * 4;
            var s = new float[len];
            var rng = new System.Random(1957);
            float lp = 0f, lp2 = 0f;
            for (int i = 0; i < len; i++)
            {
                float white = (float)(rng.NextDouble() * 2 - 1);
                lp += (white - lp) * 0.02f;      // ~140 Hz rumble
                lp2 += (lp - lp2) * 0.05f;
                s[i] = lp2 * 2.2f;
            }
            // pops: a few hundred per second, most small, some loud, each a fast-decaying noise burst
            int pops = 4 * 260;
            for (int k = 0; k < pops; k++)
            {
                int at = rng.Next(len);
                double r = rng.NextDouble();
                float amp = (float)(0.15 + 0.85 * r * r * r);
                int dur = (int)(rate * (0.002 + 0.010 * rng.NextDouble()));
                float tone = 0.15f + 0.5f * (float)rng.NextDouble();   // low-pass on the burst: darker pops
                float f = 0f;
                for (int i = 0; i < dur; i++)
                {
                    float env = Mathf.Exp(-5f * i / dur);
                    f += ((float)(rng.NextDouble() * 2 - 1) - f) * tone;
                    s[(at + i) % len] += f * amp * env * 1.4f;
                }
            }
            float peak = 0f;
            foreach (var v in s) peak = Mathf.Max(peak, Mathf.Abs(v));
            for (int i = 0; i < len; i++) s[i] = s[i] / peak * 0.9f;
            crackle = AudioClip.Create("ShardJumpCrackle", len, 1, rate, false);
            typeof(AudioClip).GetMethod("SetData", new[] { typeof(float[]), typeof(int) }).Invoke(crackle, new object[] { s, 0 });   // the Span overload needs a reference net472 lacks
            return crackle;
        }

        private void FixedUpdate()
        {
            var rb = ship != null ? ship.rb : null;
            if (rb == null) return;
            Vector3 v = rb.linearVelocity;
            float dt = Time.fixedDeltaTime;
            accel = Vector3.Lerp(accel, (v - lastVel) / dt, dt / 0.3f);
            lastVel = v;
        }

        private void Update()
        {
            if (ship == null) return;
            bool up, down, flying;
            if (ship.LocalSim)
            {
                var ph = jumper.phase;
                up = ph == ShardJumper.Phase.Boost;
                down = ph == ShardJumper.Phase.Retro;
                flying = up || down || ph == ShardJumper.Phase.Coast;
            }
            else
            {
                // thrust shows as acceleration beyond gravity while clear of the water
                Vector3 specific = accel - Physics.gravity;
                Vector3 v = ship.rb.linearVelocity;
                float h = WaterManager.GetHeightAboveWater(ship.rb.worldCenterOfMass, 1000f);
                bool clear = !ship.disabled && h > floatHeight + 3f;
                bool thrusting = clear && specific.magnitude > 0.35f * 9.81f;
                float tn = Time.time;
                if (thrusting && Vector3.Dot(specific, v) >= 0f && v.y > 0f) boostHold = tn + 0.4f;
                if (thrusting && Vector3.Dot(specific, v) < 0f) retroHold = tn + 0.4f;
                up = tn < boostHold;
                down = tn < retroHold && !up;
                flying = clear;
            }
            float hc = WaterManager.GetHeightAboveWater(ship.rb.worldCenterOfMass, 1000f);
            if (!flying && ship.rb.linearVelocity.magnitude < 2f) floatHeight = Mathf.Lerp(floatHeight, Mathf.Clamp(hc, 0f, 15f), 0.05f);
            float hull = hc - floatHeight;                 // how far the hull is above where it floats
            bool low = down && hull < LandingModeHeight;   // the last stretch before the water: settle onto it
            float now = Time.time;

            foreach (var b in AllBanks)
                foreach (var pod in b.pods)
                {
                    bool main = pod.group == NozzleTable.Group.LaunchMain || pod.group == NozzleTable.Group.LandingMain;
                    bool steady, pulsing = false;
                    float gapLo = 0.6f, gapHi = 2.5f, lenLo = 0.1f, lenHi = 0.3f;
                    switch (pod.group)
                    {
                        case NozzleTable.Group.LaunchMain: steady = up || low; break;
                        case NozzleTable.Group.LandingMain: steady = down; break;
                        case NozzleTable.Group.Launch: steady = flying && !down; break;
                        case NozzleTable.Group.Landing: steady = down; break;
                        default: steady = flying; break;                       // sustainers
                    }
                    if (low && !main)
                    {
                        // trimming roll and pitch on the way down: short bursts, quicker the nearer the water
                        steady = false; pulsing = true;
                        float k = Mathf.Clamp01(hull / LandingModeHeight);
                        gapLo = Mathf.Lerp(0.08f, 0.5f, k); gapHi = Mathf.Lerp(0.25f, 1.2f, k);
                        lenLo = 0.06f; lenHi = Mathf.Lerp(0.12f, 0.25f, k);
                    }
                    else if ((up || down) && !steady) pulsing = true;          // attitude corrections from the idle nozzles
                    if (pulsing && now >= pod.nextPulse)
                    {
                        pod.pulseUntil = now + Random.Range(lenLo, lenHi);
                        pod.nextPulse = pod.pulseUntil + Random.Range(gapLo, gapHi);
                    }
                    else if (!pulsing && now >= pod.nextPulse) pod.nextPulse = now + Random.Range(0f, 0.5f);
                    SetPod(pod, steady || (pulsing && now < pod.pulseUntil));
                }
            SetAudio(launch, up || low);
            SetAudio(landing, down);
            SetAudio(sustain, flying);
            UpdateSpray(launchSpray, up);
            UpdateSpray(landingSpray, down);
        }

        private Bank[] AllBanks => banks ?? (banks = new[] { launch, cruise, landing, sustain });
        private Bank[] banks;

        private static void SetPod(Pod p, bool on)
        {
            if (p.on == on) return;
            p.on = on;
            foreach (var ps in p.systems)
            {
                if (ps == null) continue;
                if (on) ps.Play(false); else ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
            foreach (var te in p.trails)
            {
                if (te == null) continue;
                if (on)
                {
                    fTrailLife?.SetValue(te, 120f);
                    fTrailDelay?.SetValue(te, 0f);
                }
                te.enabled = on;
            }
        }

        private static void SetAudio(Bank b, bool on)
        {
            if (b.on == on) return;
            b.on = on;
            foreach (var a in b.audio)
            {
                if (a == null) continue;
                a.enabled = on;
                if (on) { a.time = Random.Range(0f, a.clip != null ? a.clip.length * 0.9f : 0f); a.Play(); } else a.Stop();
            }
        }
    }
}
