using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace SeaPowerFighterAI
{
    // Pulse-Doppler "notch" (beaming) model.
    //
    // Physics being modelled: an airborne pulse-Doppler radar looking DOWN at a target sees the ground return
    // (main-beam clutter) at a Doppler equal to the radar's own velocity along the line of sight. The filter that
    // rejects that clutter also rejects any target whose ground-referenced radial speed is near zero - i.e. a target
    // that flies ~perpendicular to the line of sight ("beaming" / "notching"). The notch is therefore a function of
    // the TARGET's velocity along the LOS, not of closure rate:
    //        notched  <=>  | v_target . los_unit |  <  half-width   (and the radar is looking down at the target)
    // A radar needs the target to stay in the notch for a short dwell (track memory) before it actually drops it.
    //
    // Where it is applied (symmetric for player and AI, all sides):
    //   1. RadarCalculator.createRadarEcho (long overload)  - airborne search radars and active missile seekers.
    //      A notched target yields no echo, so the contact is not painted / the seeker loses it.
    //   2. RadarCalculator.GetFCRDetectionRange (radar overload) - fire-control radar lock; returns 0 when notched
    //      so a notching target breaks lock, and a missile fired at it is not guided.
    // The radar/seeker identity is not passed to (1), so thin context patches set a thread-static "current emitter".
    //
    // Not modelled yet (see roadmap): semi-active CW illuminator notch, defensive AI that deliberately beams,
    // crew-skill scaling. Ground/ship radars are untouched (no look-down geometry).
    public static class NotchModel
    {
        // ---- Tunables ----
        public const bool Enabled = true;
        public const float LookDownMarginFt = 300f;    // target must be at least this far below the emitter to be in clutter
        public const float MinNotchRangeNm = 2f;       // inside this the geometry is meaningless / radar is not clutter limited
        public const float KtPerUnitSpeed = 1f / 0.0076554087f; // unity units/s -> kt
        public const float UnityToFt = 220.47266f;
        public const float NmToUnity = 27.559496f;
        private const double StateTtlSec = 30.0;       // forget idle emitter/target pairs
        private const double LogEverySec = 15.0;       // per-pair throttle for NOTCH log lines

        public class RadarClass
        {
            public string Name;
            public float HalfWidthKt;   // notch half-width (target ground-referenced radial speed, kt)
            public float DwellSec;      // time in the notch before the radar actually loses the target
        }

        // Generation presets. Half-widths are deliberately round numbers: tune from observed behaviour.
        public static readonly RadarClass None = new RadarClass { Name = "None", HalfWidthKt = 0f, DwellSec = 0f };
        public static readonly RadarClass PdEarly = new RadarClass { Name = "PD-early", HalfWidthKt = 75f, DwellSec = 4f };
        public static readonly RadarClass Pd = new RadarClass { Name = "PD", HalfWidthKt = 55f, DwellSec = 3f };
        public static readonly RadarClass Aesa = new RadarClass { Name = "PD-AESA", HalfWidthKt = 40f, DwellSec = 2f };
        public static readonly RadarClass Seeker = new RadarClass { Name = "Seeker-PD", HalfWidthKt = 45f, DwellSec = 1.5f };
        // Low-PRF radars whose look-down mode rejects clutter by MTI / envelope detection rather than full pulse-Doppler
        // filtering: they still lose a target with near-zero radial speed in look-down, over a wider and cruder notch.
        public static readonly RadarClass Mti = new RadarClass { Name = "MTI", HalfWidthKt = 90f, DwellSec = 5f };

        // Every airborne radar in the stock Sea Power 0.9.0 sensors.ini, classified from open sources. The game's own
        // data has no pulse-Doppler/pulse flag (SignalProcessing is sonar only; LookDownMultiplier is only a range factor).
        //   AWG-10/10A/10B: first operational pulse-Doppler look-down/shoot-down fighter radar (Smithsonian NASM
        //     catalogue: "first multi-mode radar set that included pulse-doppler look-down capability"); AWG-11/12 are
        //     its UK Phantom derivatives. AWG-9 (F-14) and APG-63 (F-15) are first-generation US PD sets.
        //   Blue Fox (Sea Harrier FRS.1): pulse radar; its PD successor was Blue Vixen (Flight International).
        //   Sapfir-23ML / Saphir-25 (MiG-23ML/MLD, MiG-25PD) and Cyrano IV family (Mirage F1): sources disagree between
        //     coherent PD and MTI/envelope-detection look-down (Wikipedia RP-23 Sapfir; DCS/BMS forums citing Mladenov),
        //     so they get the wider MTI notch. Cyrano I/II, RP-15/RP-22, Smerch-A3, JL-7, Aida-2 and the APQ-109/120/
        //     153 (F-4D/F-4E/F-5E) are pulse radars with no Doppler notch.
        private static readonly Dictionary<string, RadarClass> Known = new Dictionary<string, RadarClass>(StringComparer.OrdinalIgnoreCase)
        {
            ["AN/AWG-9"] = PdEarly, ["AN/AWG-9_Phoenix"] = PdEarly, ["AN/APG-63"] = PdEarly,
            ["AN/AWG-10A"] = PdEarly, ["AN/AWG-10B"] = PdEarly, ["AN/AWG-11"] = PdEarly, ["AN/AWG-12"] = PdEarly,
            ["AN/APG-65"] = Pd, ["N019K"] = Pd, ["AN/ALQ-153"] = Pd,
            ["Saphir-23MLA-2"] = Mti, ["Saphir-25"] = Mti,
            ["Cyrano_IV-2"] = Mti, ["Cyrano_IV-M"] = Mti,
            ["Blue_Fox"] = None, ["Cyrano_I"] = None, ["Cyrano_II"] = None, ["Aida-2"] = None,
            ["RP-15M"] = None, ["RP-22M"] = None, ["Smerch-A3"] = None, ["JL-7"] = None,
            ["AN/APQ-109"] = None, ["AN/APQ-120"] = None, ["AN/APQ-153"] = None,
            ["AN/APQ-113"] = None, ["AN/APQ-144"] = None, ["AN/APQ-161"] = None,
            ["Fan_Tail"] = None, ["MD-9"] = None, ["Red_Steer"] = None,
            ["Weather_Radar"] = None, ["Nav_Radar"] = None,
        };

        // Fallback for radars not in Known (e.g. from other mods). First match wins. Anything airborne that matches
        // nothing is treated as PD and logged once.
        private static readonly (Regex pattern, RadarClass cls)[] Table =
        {
            (new Regex(@"APG-?(77|79|80|81|82|83)|N036|RBE2.?AA|ES-?05|Captor.?E|KLJ-?7A", RegexOptions.IgnoreCase), Aesa),
            (new Regex(@"APG-?63(?!\()|APG-?63$|AWG-?(9|10|11|12)", RegexOptions.IgnoreCase), PdEarly),
            (new Regex(@"Weather_?Radar|Nav_?Radar|Blue_?Fox", RegexOptions.IgnoreCase), None),
            (new Regex(@"Sapfir|Saphir|Cyrano_?IV", RegexOptions.IgnoreCase), Mti),
            (new Regex(@"APG-?(63|65|66|68|70|71|73)|APY-?(1|2|3)|N0(01|10|11|19|25|35)|Zhuk|RDI|RDY|RDM|Blue_?Vixen|Foxhunter|Captor|Rubin", RegexOptions.IgnoreCase), Pd),
            (new Regex(@"^RP-?(15|22)|APQ-?\d|APS-?\d|JL-?7|Type_?773|Type\d|Cyrano|Smerch", RegexOptions.IgnoreCase), None),
        };

        private static readonly Dictionary<string, RadarClass> Cache = new Dictionary<string, RadarClass>();
        private static readonly HashSet<string> LoggedUnknown = new HashSet<string>();

        // Returns the notch class for a radar system name: exact Known entry, else first Table regex match, else PD
        // (logged once). An empty name is treated as PD. Results are cached per name.
        public static RadarClass Classify(string radarName)
        {
            if (string.IsNullOrEmpty(radarName))
            {
                return Pd;
            }

            if (Cache.TryGetValue(radarName, out RadarClass c))
            {
                return c;
            }

            if (Known.TryGetValue(radarName, out c))
            {
                Cache[radarName] = c;
                return c;
            }

            c = null;
            foreach ((Regex pattern, RadarClass cls) in Table)
            {
                if (pattern.IsMatch(radarName))
                {
                    c = cls;
                    break;
                }
            }

            if (c == null)
            {
                c = Pd;
                if (LoggedUnknown.Add(radarName))
                {
                    ModLog.Info("NOTCH: radar '" + radarName + "' not in table -> defaulting to " + c.Name);
                }
            }

            Cache[radarName] = c;
            return c;
        }

        // Chaff bloom: for a few seconds after a notching aircraft dumps chaff, its notch is wider (the cloud smears the
        // Doppler picture around it), which gives it room to manoeuvre vertically without being picked up.
        public const float ChaffBloomScale = 1.5f;     // notch half-width multiplier while the bloom lasts
        public const double ChaffBloomSeconds = 8.0;   // how long the bloom lasts
        private static readonly Dictionary<ObjectBase, double> ChaffUntil = new Dictionary<ObjectBase, double>();

        // Starts (or restarts) the chaff bloom window for this target, ChaffBloomSeconds from now.
        public static void StartChaffBloom(ObjectBase target)
        {
            ChaffUntil[target] = GameTime.missionElapsedTime + ChaffBloomSeconds;
        }

        // Notch half-width multiplier for this target: ChaffBloomScale while its bloom lasts, else 1.
        public static float ChaffBloomFactor(ObjectBase target)
        {
            return ChaffUntil.TryGetValue(target, out double until) && GameTime.missionElapsedTime < until ? ChaffBloomScale : 1f;
        }

        // Emitter currently running a detection pass (set by the context patches below).
        [ThreadStatic] public static ObjectBase CtxSource;
        [ThreadStatic] public static string CtxName;
        [ThreadStatic] public static RadarClass CtxClass;

        // First time (mission seconds) the pair was continuously inside the notch, plus bookkeeping.
        private class Pair
        {
            public double Since;
            public double LastSeen;
            public double LastLog;
            public bool Dropped;
        }

        private static readonly Dictionary<long, Pair> Pairs = new Dictionary<long, Pair>();
        private static double _nextPrune;

        // True when the source has already dropped this target because it is notching (the radar-level notch, as logged by NOTCH:).
        public static bool IsPairDropped(ObjectBase source, ObjectBase target)
        {
            if (source == null || target == null)
            {
                return false;
            }

            long key = ((long)source.GetInstanceID() << 32) ^ (uint)target.GetInstanceID();
            return Pairs.TryGetValue(key, out Pair p) && p.Dropped;
        }

        // True when 'target' is currently lost to 'source' because it is notching.
        public static bool IsNotched(ObjectBase source, string radarName, RadarClass cls, Vector3 sourcePos, ObjectBase target)
        {
            if (!Enabled || cls == null || cls.HalfWidthKt <= 0f || source == null || target == null)
            {
                return false;
            }

            // Only airborne emitters (aircraft radars, missile seekers) have look-down clutter geometry.
            if (!(source is Aircraft) && !(source is WeaponBase))
            {
                return false;
            }

            // Fixed-wing targets only: rotors fill the notch with blade returns, missiles are handled elsewhere.
            if (!(target is Aircraft))
            {
                return false;
            }

            Vector3 los = target.transform.position - sourcePos;
            float rangeNm = los.magnitude / NmToUnity;
            if (rangeNm < MinNotchRangeNm)
            {
                return false;
            }

            float lookDownFt = (sourcePos.y - target.transform.position.y) * UnityToFt;
            long key = ((long)source.GetInstanceID() << 32) ^ (uint)target.GetInstanceID();
            double now = GameTime.missionElapsedTime;
            Pair p;

            bool geometric = lookDownFt > LookDownMarginFt
                && Mathf.Abs(Vector3.Dot(target.UnityVelocityVector, los.normalized)) * KtPerUnitSpeed < cls.HalfWidthKt * ChaffBloomFactor(target);

            if (!geometric)
            {
                if (Pairs.TryGetValue(key, out p))
                {
                    if (p.Dropped)
                    {
                        ModLog.Event("NOTCH-END: " + source.getUIDAndName() + " [" + radarName + "] re-acquires " + target.getUIDAndName());
                    }

                    Pairs.Remove(key);
                }

                return false;
            }

            if (!Pairs.TryGetValue(key, out p))
            {
                p = new Pair { Since = now };
                Pairs[key] = p;
            }

            p.LastSeen = now;
            bool dropped = now - p.Since >= cls.DwellSec;
            if (dropped && now - p.LastLog >= LogEverySec)
            {
                p.LastLog = now;
                p.Dropped = true;
                float radial = Vector3.Dot(target.UnityVelocityVector, los.normalized) * KtPerUnitSpeed;
                ModLog.Event("NOTCH: " + source.getUIDAndName() + " [" + radarName + "/" + cls.Name + "] loses "
                    + target.getUIDAndName() + " radial=" + radial.ToString("F0") + "kt (notch +/-" + cls.HalfWidthKt.ToString("F0")
                    + "kt) range=" + rangeNm.ToString("F1") + "nm lookdown=" + lookDownFt.ToString("F0") + "ft");
            }

            if (now >= _nextPrune)
            {
                _nextPrune = now + StateTtlSec;
                List<long> stale = null;
                foreach (KeyValuePair<long, Pair> kv in Pairs)
                {
                    if (now - kv.Value.LastSeen > StateTtlSec)
                    {
                        (stale ?? (stale = new List<long>())).Add(kv.Key);
                    }
                }

                if (stale != null)
                {
                    foreach (long k in stale)
                    {
                        Pairs.Remove(k);
                    }
                }
            }

            return dropped;
        }
    }

    // Context: airborne search radar sweep.
    [HarmonyPatch(typeof(SearchRadar), "createRadarEchoes")]
    public static class NotchContextSearchRadar
    {
        // Prefix on SearchRadar.createRadarEchoes: records this radar's host object, name and notch class as the
        // current emitter for NotchEchoPatch.
        private static void Prefix(SearchRadar __instance)
        {
            try
            {
                NotchModel.CtxSource = __instance._homeObject;
                NotchModel.CtxName = __instance._rp?._systemName;
                NotchModel.CtxClass = NotchModel.Classify(NotchModel.CtxName);
            }
            catch (Exception)
            {
                NotchModel.CtxSource = null;
            }
        }

        // Clears the emitter context after the sweep (runs even if the original throws), so unrelated
        // createRadarEcho calls are not notch-filtered.
        private static void Finalizer()
        {
            NotchModel.CtxSource = null;
        }
    }

    // Context: active radar missile seeker.
    [HarmonyPatch(typeof(ActiveRadarSeeker), "searchForTarget")]
    public static class NotchContextSeeker
    {
        private static readonly FieldInfo AmmoField = AccessTools.Field(typeof(SeekerBase), "_ammoObject");

        // Prefix on ActiveRadarSeeker.searchForTarget: sets the missile carrying the seeker as the current emitter,
        // with the Seeker notch class.
        private static void Prefix(ActiveRadarSeeker __instance)
        {
            try
            {
                var ammo = AmmoField?.GetValue(__instance) as ObjectBase;
                NotchModel.CtxSource = ammo;
                NotchModel.CtxName = ammo != null ? ammo.name : "seeker";
                NotchModel.CtxClass = NotchModel.Seeker;
            }
            catch (Exception)
            {
                NotchModel.CtxSource = null;
            }
        }

        // Clears the emitter context after the seeker search (runs even if the original throws).
        private static void Finalizer()
        {
            NotchModel.CtxSource = null;
        }
    }

    // Echo creation (long overload shared by search radars and seekers).
    [HarmonyPatch]
    public static class NotchEchoPatch
    {
        // Picks the long RadarCalculator.createRadarEcho overload (more than 10 parameters); null if not found.
        private static MethodBase TargetMethod()
        {
            foreach (MethodInfo m in typeof(RadarCalculator).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "createRadarEcho" && m.GetParameters().Length > 10)
                {
                    return m;
                }
            }

            return null;
        }

        // Postfix on createRadarEcho: turns a successful echo into "no echo" (__result = false) when the current emitter
        // has the contact in its notch past the dwell time. Does nothing outside a context patch.
        private static void Postfix(Vector3 sourcePosition, ObjectBase potentialContact, bool ignoreAspect, ref bool __result)
        {
            // ignoreAspect calls are max-range queries, not detections, so they are left alone.
            if (!__result || ignoreAspect || NotchModel.CtxSource == null)
            {
                return;
            }

            try
            {
                if (NotchModel.IsNotched(NotchModel.CtxSource, NotchModel.CtxName, NotchModel.CtxClass, sourcePosition, potentialContact))
                {
                    __result = false;
                }
            }
            catch (Exception e)
            {
                ModLog.Warn("NOTCH echo patch: " + e.Message);
            }
        }
    }

    // Fire-control radar lock range: a notching target cannot be held, so the effective range collapses to zero.
    [HarmonyPatch]
    public static class NotchFcrPatch
    {
        // Picks the RadarCalculator.GetFCRDetectionRange overload that takes a SensorSystemRadar; null if not found.
        private static MethodBase TargetMethod()
        {
            foreach (MethodInfo m in typeof(RadarCalculator).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "GetFCRDetectionRange")
                {
                    continue;
                }

                foreach (ParameterInfo pi in m.GetParameters())
                {
                    if (pi.ParameterType == typeof(SensorSystemRadar))
                    {
                        return m;
                    }
                }
            }

            return null;
        }

        // Postfix on GetFCRDetectionRange: sets the returned detection range to 0 when the radar's host has the target
        // notched, so fire-control lock fails.
        private static void Postfix(Vector3 sourcePosition, SensorSystemRadar radarSystem, ObjectBase targetObject, ref float __result)
        {
            if (__result <= 0f)
            {
                return;
            }

            try
            {
                string name = radarSystem?._radar?._rp?._systemName;
                if (NotchModel.IsNotched(radarSystem?._baseObject, name, NotchModel.Classify(name), sourcePosition, targetObject))
                {
                    __result = 0f;
                }
            }
            catch (Exception e)
            {
                ModLog.Warn("NOTCH fcr patch: " + e.Message);
            }
        }
    }
}
