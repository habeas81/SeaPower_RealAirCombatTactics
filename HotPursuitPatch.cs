using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace SeaPowerFighterAI
{
    // "Stay hot": when the player manually orders an air-to-air attack, the engage task ends as soon as the
    // missile leaves the rail and the aircraft immediately reverts to its last waypoint. This keeps the order alive
    // until the target is destroyed (or the player gives a new order) by re-issuing the engage task, so the
    // fighter keeps pursuing (with the mod's lead pursuit) and can shoot again if the first missile is defeated.
    // Re-fire timing is still governed by the shoot-look-shoot doctrine, so this never causes a double-launch.
    // It also hands speed control back to the mod on a fresh attack order, so the jet goes to military power/AB.
    public static class HotPursuit
    {
        // ---- Tunables ----
        public const double PollIntervalSec = 2.0;      // how often tasks are checked per aircraft
        public const double RetaskCooldownSec = 4.0;    // min time between re-issued tasks
        public const float MaxRetaskRangeNm = 120f;     // stop chasing beyond this range (nm)
        public const float MinFuelRangeNm = 80f;        // stop chasing below this remaining fuel range (nm)
        public const bool ReleasePlayerSpeedOnAttack = true; // fresh attack order => mod may manage speed again
        private const float NmToUnity = 27.559496f;

        public class Record
        {
            public ObjectBase Target;
            public string AmmoId;
            public int Priority;
            public double NextCheck;
            public double LastRetask;
        }

        public static readonly Dictionary<Aircraft, Record> Records = new Dictionary<Aircraft, Record>();

        // Set while we insert a task ourselves so the registration hook ignores it.
        public static bool Inserting;

        // Drops the aircraft's hot-pursuit record (if any) and logs the reason given in why.
        public static void Cancel(Aircraft ac, string why)
        {
            if (Records.Remove(ac))
            {
                ModLog.Event($"t={GameTime.missionElapsedTime:0} HOT-PURSUIT ended: {ac.getUIDAndName()} ({why}).");
            }
        }

        // True when the call originates from player UI input (not mission setup or automation).
        public static bool FromPlayerUi()
        {
            // Skip this helper, the Postfix and the patched game method, so the walk starts at the method's caller.
            foreach (StackFrame f in new StackTrace(3, false).GetFrames() ?? new StackFrame[0])
            {
                string n = f.GetMethod()?.DeclaringType?.Name ?? "";
                // "DisplayClass139" is a compiler-generated closure class in the game UI; the name may change between game builds.
                if (n.Contains("UnitSelectedState") || n.Contains("GetContextMenuItems") || n.Contains("DisplayClass139") || n.Contains("MouseAction"))
                {
                    return true;
                }
            }

            return false;
        }

        // Does the aircraft still have work on this target (queued engage task or active alignment)?
        public static bool HasWorkOn(Aircraft ac, ObjectBase target)
        {
            foreach (EngageTask t in ac._currentEngageTasks)
            {
                if (t != null && t._targetObject == target)
                {
                    return true;
                }
            }

            foreach (AlignUnitToTarget a in ac._alignmentTasks)
            {
                if (a != null && a._targetObject == target)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // One missile task per target: a second queued task (auto scan + re-engage/hot pursuit) would fire a second missile.
    [HarmonyPatch(typeof(ObjectBase), nameof(ObjectBase.AddEngageTask))]
    public static class DuplicateEngageTaskGuardPatch
    {
        private const int PlayerOrderPriority = 60;

        // Hooks ObjectBase.AddEngageTask. Returns false (task not added) when an aircraft below player-order priority
        // already has a missile task on the same air target; returns true otherwise, including on any error.
        private static bool Prefix(ObjectBase __instance, EngageTask engageTask)
        {
            try
            {
                Aircraft ac = __instance as Aircraft;
                if (ac == null || engageTask == null || engageTask._priority >= PlayerOrderPriority || engageTask._targetObject == null
                    || !engageTask._targetObject.isAirTarget() || engageTask._targetObject.isWeapon())
                {
                    return true;
                }

                Ammunition ammo = ac.getAmmunitionByName(engageTask._ammoId);
                if (ammo?._ap == null || ammo._ap._type != Ammunition.Type.Missile)
                {
                    return true;
                }

                foreach (EngageTask t in ac._currentEngageTasks)
                {
                    if (t != null && t._targetObject == engageTask._targetObject && t._ammoId != null)
                    {
                        Ammunition other = ac.getAmmunitionByName(t._ammoId);
                        if (other?._ap != null && other._ap._type == Ammunition.Type.Missile)
                        {
                            ModLog.Event($"t={GameTime.missionElapsedTime:0} DUPLICATE TASK blocked: {ac.getUIDAndName()} already has a missile task on {engageTask._targetObject.getUIDAndName()}.");
                            return false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("DuplicateEngageTaskGuardPatch.Prefix", ex);
            }

            return true;
        }
    }

    // Register a manual (non-auto) air-to-air missile attack order.
    [HarmonyPatch(typeof(ObjectBase), nameof(ObjectBase.AddEngageTask))]
    public static class HotPursuitRegisterPatch
    {
        // Runs after ObjectBase.AddEngageTask; arms a hot-pursuit record when an aircraft gets a non-auto missile task
        // on an air target (tasks we insert ourselves are ignored via HotPursuit.Inserting).
        private static void Postfix(ObjectBase __instance, EngageTask engageTask)
        {
            try
            {
                Aircraft ac = __instance as Aircraft;
                if (ac == null || HotPursuit.Inserting || engageTask == null || engageTask._isAutoAttack || engageTask._priority < 0
                    || engageTask._targetObject == null || !engageTask._targetObject.isAirTarget() || engageTask._targetObject.isWeapon())
                {
                    return;
                }

                Ammunition ammo = ac.getAmmunitionByName(engageTask._ammoId);
                if (ammo == null || ammo._ap._type != Ammunition.Type.Missile)
                {
                    return;
                }

                HotPursuit.Records[ac] = new HotPursuit.Record
                {
                    Target = engageTask._targetObject,
                    AmmoId = engageTask._ammoId,
                    Priority = engageTask._priority,
                    NextCheck = GameTime.missionElapsedTime + HotPursuit.PollIntervalSec,
                    LastRetask = GameTime.missionElapsedTime
                };

                // A fresh attack order is a new command: let the mod manage speed again (player can override afterwards).
                if (HotPursuit.ReleasePlayerSpeedOnAttack && ac._speedSetByPlayer)
                {
                    ac._speedSetByPlayer = false;
                }

                ModLog.Event($"t={GameTime.missionElapsedTime:0} HOT-PURSUIT armed: {ac.getUIDAndName()} -> {engageTask._targetObject.getUIDAndName()} with {engageTask._ammoId}.");
            }
            catch (Exception ex)
            {
                ModLog.Error("HotPursuitRegisterPatch.Postfix", ex);
            }
        }
    }

    // New player orders cancel the hot pursuit: any real order, or a waypoint edit made from the UI.
    [HarmonyPatch]
    public static class HotPursuitCancelPatch
    {
        private static readonly string[] Names = { "setOrder", "setWaypointTask", "SetWaypointTask", "RemoveWaypoints" };

        // Returns every overload declared on ObjectBase whose name is in Names, so all of them get the Postfix.
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in Names)
            {
                foreach (MethodInfo m in typeof(ObjectBase).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == name)
                    {
                        yield return m;
                    }
                }
            }
        }

        // Runs after any of the TargetMethods; cancels the aircraft's hot pursuit on a non-None setOrder,
        // or on a waypoint change that came from the player UI.
        private static void Postfix(ObjectBase __instance, MethodBase __originalMethod, object[] __args)
        {
            try
            {
                Aircraft ac = __instance as Aircraft;
                if (ac == null || !HotPursuit.Records.ContainsKey(ac))
                {
                    return;
                }

                if (__originalMethod.Name == "setOrder")
                {
                    // Order.Type.None is just "clear" (the attack click itself ends with one).
                    if (__args != null && __args.Length > 0 && __args[0] != null && __args[0].ToString() != "None")
                    {
                        HotPursuit.Cancel(ac, "new order " + __args[0]);
                    }
                }
                else if (HotPursuit.FromPlayerUi())
                {
                    HotPursuit.Cancel(ac, "player " + __originalMethod.Name);
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("HotPursuitCancelPatch.Postfix", ex);
            }
        }
    }

    // Cease fire (X) must really end our own attack logic: hot pursuit, the player-order record, a wingman extend and
    // a pending post-defence re-engage would otherwise put the attack straight back.
    [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.CeaseFire))]
    public static class CeaseFireCancelPatch
    {
        // Runs after Aircraft.CeaseFire and clears every piece of mod attack state for that aircraft.
        private static void Postfix(Aircraft __instance)
        {
            try
            {
                HotPursuit.Cancel(__instance, "cease fire");
                ExplicitOrder.Clear(__instance);
                WingmanExtend.OnCeaseFire(__instance);
                MissileDefense.OnCeaseFire(__instance);
            }
            catch (Exception ex)
            {
                ModLog.Error("CeaseFireCancelPatch.Postfix", ex);
            }
        }
    }

    // Poll: when the engage task has finished but the target lives, re-issue it.
    [HarmonyPatch(typeof(AI), nameof(AI.OnUpdate))]
    public static class HotPursuitPollPatch
    {
        // Runs after AI.OnUpdate (____baseObject is the AI's private _baseObject). Every PollIntervalSec it cancels a
        // stale pursuit or, if the aircraft has no task left on a live target, re-inserts a missile engage task.
        private static void Postfix(ObjectBase ____baseObject)
        {
            try
            {
                Aircraft ac = ____baseObject as Aircraft;
                if (ac == null || HotPursuit.Records.Count == 0 || !HotPursuit.Records.TryGetValue(ac, out HotPursuit.Record r))
                {
                    return;
                }

                double now = GameTime.missionElapsedTime;
                if (now < r.NextCheck)
                {
                    return;
                }

                r.NextCheck = now + HotPursuit.PollIntervalSec;

                if (ac.IsDestroyed || !ac.HasControl)
                {
                    HotPursuit.Records.Remove(ac);
                    return;
                }

                // Weapons Hold means no shooting: never keep chasing on a stale attack order.
                if (ac._weaponStatus == ObjectBase.WeaponStatus.Hold)
                {
                    HotPursuit.Cancel(ac, "weapons hold");
                    return;
                }

                if (r.Target == null || r.Target.IsDestroyed || r.Target._externalDestructionNotified)
                {
                    HotPursuit.Cancel(ac, "target destroyed");
                    return;
                }

                // Returning home / landing / bingo: don't fight the fuel logic.
                // RangeOnMap is remaining fuel range in Unity units (27.559496 per nm).
                if (ac.IsLanding || ac.RangeOnMap.Value < HotPursuit.MinFuelRangeNm * 27.559496f)
                {
                    HotPursuit.Cancel(ac, "fuel/landing");
                    return;
                }

                float rangeNm = (r.Target.transform.position - ac.transform.position).magnitude / 27.559496f;
                if (rangeNm > HotPursuit.MaxRetaskRangeNm)
                {
                    HotPursuit.Cancel(ac, "target out of range");
                    return;
                }

                if (HotPursuit.HasWorkOn(ac, r.Target) || now - r.LastRetask < HotPursuit.RetaskCooldownSec)
                {
                    return;
                }

                // Shoot-look-shoot: a missile (ours or a squadron-mate's) is still flying at this target, so wait for its outcome.
                if (MissileDoctrinePatch.HasViableFriendlyMissile(r.Target, ac))
                {
                    return;
                }

                // Same weapon if we still have one; otherwise any loaded missile that fits the target.
                string ammo = ac.getAmmunitionAmountByName(r.AmmoId) > 0 ? r.AmmoId : null;
                if (ammo == null && ac._ai != null)
                {
                    foreach (Ammunition a in ac._ai.AmmunitionForTarget(r.Target, Ammunition.Type.Missile))
                    {
                        if (a?._ap != null)
                        {
                            ammo = a._ap._ammunitionFileName;
                            break;
                        }
                    }
                }

                if (ammo == null)
                {
                    HotPursuit.Cancel(ac, "no weapons left");
                    return;
                }

                r.LastRetask = now;
                r.AmmoId = ammo;
                HotPursuit.Inserting = true;
                try
                {
                    ac.InsertEngageTask(ammo, r.Target, r.Target.transform.position, 1, r.Priority);
                }
                finally
                {
                    HotPursuit.Inserting = false;
                }

                ModLog.Event($"t={now:0} HOT-PURSUIT re-tasked: {ac.getUIDAndName()} -> {r.Target.getUIDAndName()} with {ammo} ({rangeNm:0.0} nm).");
            }
            catch (Exception ex)
            {
                ModLog.Error("HotPursuitPollPatch.Postfix", ex);
            }
        }
    }
}
