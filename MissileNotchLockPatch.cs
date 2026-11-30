using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;

namespace SeaPowerFighterAI
{
    // Notch vs. mid-course radar guidance.
    //
    // The vanilla game only drops a launcher-guided missile's connection when the guiding radar is off, the target
    // is invalid, or the radar is not aimed at it; it never considers the target being lost in the Doppler notch.
    // So a notching target kept receiving updates. Here, while the launching aircraft's own radar cannot see the
    // target because it is notched (NotchModel), we force Missile.ConnectionLost every frame. The missile then
    // dead-reckons from the last track it had (the game's own _lostGuidanceTime extrapolation: last known position +
    // last known velocity * time since loss), i.e. it coasts on a straight line, until the radar sees the target
    // again (the notch is broken), at which point vanilla guidance resumes by itself.
    //
    // Semi-active (Fox 1) missiles are covered too: they see the target only by the guiding radar's reflected
    // energy, so when that radar loses the target in the notch the missile is blind. With ConnectionLost set the game
    // gives a semi-active missile no target and no echo; after 3 s blind in its terminal stage it marks the target lost
    // (Missile.CheckSelfDestruct) and only recovers if it sees the target again before its self-destruct delay.
    //
    // Limits:
    //  - Active missiles only before pitbull (the seeker's own notch is handled by NotchContextSeeker).
    //  - Only an airborne guiding radar can be notched (NotchModel.IsNotched), so ship- and ground-guided semi-active
    //    missiles are unchanged; a pulse (non-Doppler) aircraft radar is classed as having no notch.
    //  - Only the shooter's own radar is evaluated; a third-party datalink source (AWACS) is not modelled.
    //  - Vanilla still sets ConnectionLostForever after 10 s for missiles that cannot finish on their own seeker
    //    (semi-active), which is the realistic outcome for those.
    [HarmonyPatch(typeof(Missile), "OnUpdateEveryFrame")]
    public static class MissileNotchLockPatch
    {
        public static readonly bool Enabled = true;

        // When we first forced the loss (mission seconds), per missile; also the dead-reckoning clock origin.
        private static readonly Dictionary<Missile, double> LostSince = new Dictionary<Missile, double>();
        private static double _nextPrune;
        private const double PruneIntervalSec = 30.0;

        // True while the notch is holding this missile's mid-course link down.
        public static bool IsForcedLost(Missile m) => m != null && LostSince.ContainsKey(m);

        // Seconds this missile has been blinded by the notch in the current episode, or -1 when it is not.
        public static double BlindSeconds(Missile m)
        {
            return m != null && LostSince.TryGetValue(m, out double since) ? GameTime.missionElapsedTime - since : -1.0;
        }

        // Postfix on Missile.OnUpdateEveryFrame: for a launcher-guided missile whose seeker is not yet active, forces
        // ConnectionLost while the guiding radar has the target notched, and logs when guidance is restored.
        private static void Postfix(Missile __instance)
        {
            try
            {
                Missile m = __instance;
                if (!Enabled || m == null || !m.isLaunched())
                {
                    return;
                }

                double now = GameTime.missionElapsedTime;
                if (now >= _nextPrune)
                {
                    _nextPrune = now + PruneIntervalSec;
                    Prune();
                }

                SensorSystemRadar radar = m._guidingRadarSystem;
                ObjectBase target = m.CurrentIntendedTargetObject;
                // Semi-active missiles home on the guiding radar's reflected energy for the whole flight, so they qualify
                // with the seeker on and with no mid-course link (the AIM-7M has MidCourseCorrection=0).
                bool semiActive = m._seeker != null && m._seeker._guidanceType == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming;
                bool eligible = !m.IsDestroyed
                    && !m.ConnectionLostForever.Value
                    && !m.GroupWingman.Value
                    && m._seeker != null
                    && (semiActive || (!m._seeker.isActive() && m._ap._midCourseCorrection.AllowsLauncherGuidance))
                    && radar != null && radar._baseObject != null && target is Aircraft;

                bool notched = false;
                if (eligible)
                {
                    NotchModel.RadarClass cls = NotchModel.Classify(radar._systemName);
                    notched = NotchModel.IsNotched(radar._baseObject, radar._systemName, cls, radar.SensorPosition, target);
                }

                if (notched)
                {
                    if (!LostSince.TryGetValue(m, out double since))
                    {
                        since = now;
                        LostSince[m] = since;
                        ModLog.Event("NOTCH-LOCK: " + m.getUIDAndName() + " loses mid-course track on " + target.getUIDAndName()
                            + " (guide " + radar._baseObject.getUIDAndName() + " [" + radar._systemName + "] notched); coasting on last track.");
                    }

                    // The vanilla update just cleared the flag and refreshed the loss clock; put both back.
                    m.ConnectionLost.Value = true;
                    m._lostGuidanceTime = since;
                }
                else if (LostSince.Remove(m))
                {
                    // Leaving the forced loss because the missile became ineligible is not a recovery.
                    bool dead = m.IsDestroyed || m.ConnectionLostForever.Value || radar == null;
                    ModLog.Event("NOTCH-LOCK: " + m.getUIDAndName() + (dead ? " link lost for good (guidance ended)." : " guidance restored."));
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("MissileNotchLockPatch", ex);
            }
        }

        // Drops destroyed (or Unity-null) missiles from LostSince.
        private static void Prune()
        {
            List<Missile> dead = null;
            foreach (Missile m in LostSince.Keys)
            {
                if (m == null || m.IsDestroyed)
                {
                    (dead ?? (dead = new List<Missile>())).Add(m);
                }
            }

            if (dead != null)
            {
                foreach (Missile m in dead)
                {
                    LostSince.Remove(m);
                }
            }
        }
    }

    // Self-destruct timing for a notch-blinded missile. Vanilla (TerminalApproach.CheckSelfDestruct) marks the target
    // lost after only 3 s without a target in the terminal stage and self-destructs SelfDestructDelay + 2 s later (about
    // 9 s for an AIM-7M), so brief lock breaks during ordinary manoeuvring would waste missiles and trigger re-shots.
    // While the notch blinds the missile it keeps flying for BlindGraceSec and resumes if the radar re-acquires; once
    // blind that long it self-destructs at once. Loss for any other reason (e.g. overshoot) keeps the vanilla rule.
    [HarmonyPatch]
    public static class MissileNotchSelfDestructPatch
    {
        // ---- Tunables ----
        internal const double BlindGraceSec = 10.0;  // notch-blind time before a missile gives up and self-destructs

        // The state class is internal to the game assembly, so the target is looked up by name.
        private static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(AccessTools.Inner(typeof(Missile), "TerminalApproach"), "CheckSelfDestruct");
        }

        // Prefix on Missile.TerminalApproach.CheckSelfDestruct (____missile is the state's missile). Skips the vanilla
        // check during the grace period; after it, marks the target lost with the vanilla timer already expired so the
        // original self-destructs this tick.
        private static bool Prefix(Missile ____missile)
        {
            try
            {
                Missile m = ____missile;
                if (m == null || m._targetLost)
                {
                    return true;
                }

                // Same missile types as the vanilla blind rule; an active-radar (Fox 3) missile has no such rule and
                // must not gain one.
                AmmunitionParameters.GuidanceType g = m._ap._guidanceType;
                bool launcherDependent = g == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming
                    || (g == AmmunitionParameters.GuidanceType.None && m._ap._midCourseCorrection.AllowsLauncherGuidance);
                if (!launcherDependent)
                {
                    return true;
                }

                double blind = MissileNotchLockPatch.BlindSeconds(m);
                if (blind < 0.0)
                {
                    return true;
                }

                if (blind < BlindGraceSec)
                {
                    return false;
                }

                m._targetLost = true;
                m._targetLostTime = GameTime.missionElapsedTime - (m._ap._selfDestructDelay + 2.5f);
                ModLog.Event($"NOTCH-LOCK: {m.getUIDAndName()} blind for {blind:F0}s, target not re-acquired: self-destruct.");
                return true;
            }
            catch (Exception ex)
            {
                ModLog.Error("MissileNotchSelfDestructPatch", ex);
                return true;
            }
        }
    }

    // Second vanilla 3 s rule: WeaponBase.SeekerTargetLongLost turns a missile with no target for over 3 s into a
    // "defeated shot", which makes the shooter end the guiding alignment (it stops supporting the missile, which then
    // loses its link for good) and frees it to fire again. Inside the notch grace period the missile is not defeated
    // yet, so the shooter keeps guiding and holds fire; after it the vanilla rule applies again.
    [HarmonyPatch(typeof(WeaponBase), "SeekerTargetLongLost")]
    public static class MissileNotchDefeatedShotPatch
    {
        // Prefix on WeaponBase.SeekerTargetLongLost: reports "not long lost" (and skips the original, so its loss clock
        // does not start) while a notch-blinded missile is inside the grace period.
        private static bool Prefix(WeaponBase __instance, ref bool __result)
        {
            double blind = MissileNotchLockPatch.BlindSeconds(__instance as Missile);
            if (blind < 0.0 || blind >= MissileNotchSelfDestructPatch.BlindGraceSec)
            {
                return true;
            }

            __result = false;
            return false;
        }
    }

    // A forced link loss must not silence the RWR: the guiding radar is still emitting, so the target keeps getting
    // the warning as long as that radar is on and the missile is still intended for it.
    [HarmonyPatch(typeof(Missile), nameof(Missile.IsGivingRWRWarning))]
    public static class MissileNotchLockRwrPatch
    {
        // Postfix on Missile.IsGivingRWRWarning: turns a false result back to true for a notch-forced link loss while the
        // guiding radar is on and the missile is still intended for `target`.
        private static void Postfix(Missile __instance, ObjectBase target, ref bool __result)
        {
            if (__result || !MissileNotchLockPatch.IsForcedLost(__instance))
            {
                return;
            }

            SensorSystemRadar radar = __instance._guidingRadarSystem;
            if (radar != null && radar.IsOn.Value && __instance.CurrentIntendedTargetObject == target)
            {
                __result = true;
            }
        }
    }
}
