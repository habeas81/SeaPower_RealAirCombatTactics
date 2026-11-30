using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace SeaPowerFighterAI
{
    // Combat jettison: an aircraft that is threatened in an air-to-air fight sheds its non-A2A stores so it can
    // fight clean. Vanilla only drops tanks when a missile is already inbound, and not for player aircraft.
    //   - External fuel tanks are always dropped (AI and player aircraft).
    //   - Free-fall bombs / cluster stores are dropped too (flag below). Guided A2G/anti-ship missiles are NOT
    //     jettisoned (releasing them "at our own position" would be dangerous and wasteful).
    // Threat = an inbound missile, or a hostile air contact that is close, fast and pointed at us
    // (same test the post-shot crank uses, so the two features agree on what "threatened" means).
    [HarmonyPatch(typeof(AI), nameof(AI.OnUpdate))]
    public static class JettisonPatch
    {
        // ---- Tunables ----
        private const double CheckIntervalSec = 2.0;  // threat evaluation period per aircraft
        private const bool DropTanks = true;           // drop external fuel tanks when threatened
        private const bool DropBombs = true;           // also drop free-fall bombs / cluster stores
        private const bool IncludePlayerAircraft = true; // vanilla never auto-drops for the player (unless a debug flag)

        // Next time (mission seconds) each aircraft may be evaluated.
        private class State
        {
            public double NextCheck;
            public bool BombsDropped;
            public int BombTries;
            public double NextBombTry;
            public bool KeptLogged;   // "bombs kept" already logged for this aircraft
        }

        // Guided bombs need a ground point to "attack"; retry a few times (spaced) until the stores are gone.
        private const int MaxBombTries = 4;
        private const int MaxPartialSalvos = 10; // salvo count cap when BombsPerJettison is set
        private const double BombRetrySec = 6.0;

        private static readonly ConditionalWeakTable<Aircraft, State> States = new ConditionalWeakTable<Aircraft, State>();

        // Postfix on AI.OnUpdate: every CheckIntervalSec, if the airborne aircraft is threatened, drops its fuel tanks and
        // (only with a missile inbound and ROE allowing) its bombs, retrying bomb release up to the try cap.
        private static void Postfix(AI __instance, ObjectBase ____baseObject)
        {
            try
            {
                Aircraft ac = ____baseObject as Aircraft;
                if (ac == null || !ac.HasControl || !ac._isInFlight || ac.IsLanding || ac.IsDestroyed)
                {
                    return;
                }

                if (!IncludePlayerAircraft && ac.IsPlayerObject)
                {
                    return;
                }

                State st = States.GetOrCreateValue(ac);
                double now = GameTime.missionElapsedTime;
                if (now < st.NextCheck)
                {
                    return;
                }

                st.NextCheck = now + CheckIntervalSec;

                bool haveTanks = DropTanks && !ac._fuelTanksDropped && ac._obp._fueltankAmmunitionGroups.Count > 0;
                bool roeAllows = BombRoeAllows(ac);
                bool haveBombs = DropBombs && !st.BombsDropped && roeAllows;
                bool reportKept = DropBombs && !st.BombsDropped && !roeAllows && !st.KeptLogged;
                if (!haveTanks && !haveBombs && !reportKept)
                {
                    return;
                }

                // Say once per aircraft why bombs stay aboard under missile attack, so a test can tell a committed
                // strike from a jettison that failed.
                if (reportKept && PostShotCrankPatch.MissileInbound(ac) && CountBombs(ac) > 0)
                {
                    st.KeptLogged = true;
                    ModLog.Event($"t={now:0} JETTISON bombs kept: {ac.getUIDAndName()} missile inbound but weapons {ac._weaponStatus} keeps the strike committed (Jettison BombsOn{ac._weaponStatus} = false).");
                }

                string reason = ThreatReason(ac);
                if (reason == null)
                {
                    return;
                }

                if (haveTanks)
                {
                    ac.DropFueltanks(combatDrop: true);
                    ModLog.Event($"t={now:0} JETTISON tanks: {ac.getUIDAndName()} ({reason}).");
                }

                // Ordnance is only worth throwing away when actually defending against a missile; a merely
                // "hot" fighter is not enough (the aircraft may have no defensive reaction at all).
                if (haveBombs && PostShotCrankPatch.MissileInbound(ac) && now >= st.NextBombTry)
                {
                    st.BombTries++;
                    st.NextBombTry = now + BombRetrySec;
                    int left = DropBombStores(ac, reason, now, st.BombTries);
                    if (left == 0 || st.BombTries >= (ModLog.BombsPerJettison > 0 ? MaxPartialSalvos : MaxBombTries))
                    {
                        st.BombsDropped = true;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("JettisonPatch.Postfix", ex);
            }
        }

        // Bombs are only shed when the aircraft's weapon status (ROE) is enabled for it in the config, so a strike
        // that must go in can be protected by setting the group to the status that is switched off (default: Free).
        // MissileDefense uses the same rule to decide whether a bomb run may be broken off to defend.
        internal static bool BombRoeAllows(Aircraft ac)
        {
            switch (ac._weaponStatus)
            {
                case ObjectBase.WeaponStatus.Free: return ModLog.JettisonBombsOnFree;
                case ObjectBase.WeaponStatus.Tight: return ModLog.JettisonBombsOnTight;
                default: return ModLog.JettisonBombsOnHold;
            }
        }

        // Why we consider ourselves threatened, or null when we are not.
        private static string ThreatReason(Aircraft ac)
        {
            if (PostShotCrankPatch.MissileInbound(ac))
            {
                return "missile inbound";
            }

            foreach (ObjectBase c in PostShotCrankPatch.HostileAirContacts(ac))
            {
                if (PostShotCrankPatch.IsHotThreat(ac, c))
                {
                    return "hot hostile " + c.getUIDAndName();
                }
            }

            return null;
        }

        // Queue a jettison engage task (no target, priority -1 = same mechanism vanilla uses for tanks) for each
        // bomb type still on the aircraft. Bombs (including laser/GPS-guided ones such as GBU-12) are carried in the
        // launcher groups, free-fall ones in the hardpoint groups, so both are scanned. Fuel tanks are also typed
        // Bomb (subtype Fueltank) but are handled by DropFueltanks, so they are skipped here.
        // Guided bombs skip the engage task and are released directly (see below).
        // Returns how many bombs were still aboard when called (0 = nothing left to drop).
        private static int DropBombStores(Aircraft ac, string reason, double now, int attempt)
        {
            var files = new HashSet<string>();
            var guided = new HashSet<string>();
            CollectBombs(ac._obp._hardpointAmmunitionGroups, files, guided);
            CollectBombs(ac._obp._launcherAmmunitionGroups, files, guided);

            // Laser/GPS bombs require a target; a null-target task is never executed. Aim at a sea-level point
            // ahead of the aircraft so the release is accepted.
            Vector3 fwd = ac.transform.forward;
            fwd.y = 0f;
            // 2 Unity units (~134 m) ahead.
            Vector3 ground = ac.transform.position + fwd.normalized * 2f;
            ground.y = 0f;

            int total = 0;
            foreach (string file in files)
            {
                int count = ac.getAmmunitionAmountByName(file);
                if (count > 0)
                {
                    total += count;
                    // Partial salvo: release only a few (an even number keeps the load symmetric).
                    int want = ModLog.BombsPerJettison > 0 ? Math.Min(count, ModLog.BombsPerJettison) : count;
                    // First try the game's own jettison task; if the bombs are still aboard (laser/GPS bombs are
                    // never "usable" without a target/pod, so the task never executes) release them directly.
                    // Guided bombs go straight to direct release: in 0.9.3 a no-target task on a laser bomb makes
                    // WeaponSystem.PrepareLaserDesignator dereference the null target every frame (NullReferenceException).
                    if (attempt <= 1 && !guided.Contains(file))
                    {
                        ac.InsertEngageTask(file, null, ground, want, -1);
                        ModLog.Event($"t={now:0} JETTISON bombs: {ac.getUIDAndName()} {file} x{want}/{count} ({reason}) try {attempt} (engage task).");
                    }
                    else
                    {
                        int dropped = DirectRelease(ac, file, ground, want);
                        ModLog.Event($"t={now:0} JETTISON bombs: {ac.getUIDAndName()} {file} x{want}/{count} ({reason}) try {attempt} (direct release, {dropped} released).");
                    }
                }
            }

            return total;
        }

        // Release a store straight from its launcher containers, bypassing the engage-task machinery.
        private static int DirectRelease(Aircraft ac, string file, Vector3 ground, int limit)
        {
            int released = 0;
            foreach (WeaponSystemLauncher ls in ac._obp._launcherWeapons)
            {
                if (ls == null || ls._containers == null)
                {
                    continue;
                }

                foreach (WeaponContainer container in ls._containers)
                {
                    while (released < limit && container != null && container._weapons.Exists(w => w._ap._ammunitionFileName == file))
                    {
                        int before = container._weapons.Count;
                        container.launch(null, ground, Vector3.zero, 0f, file);
                        if (container._weapons.Count >= before)
                        {
                            break;
                        }

                        released++;
                    }
                }
            }

            // Free-fall / hardpoint stores (the usual case for GBU-12s): release each weapon ourselves, mirroring
            // WeaponSystemHardpoint.launch, and cancel the stuck engage task that would otherwise keep
            // "Engaging with ..." on screen forever (a laser bomb with no target is never "usable").
            // Stores are released outermost-first, alternating left and right, so a partial salvo stays symmetric.
            var candidates = new List<KeyValuePair<float, KeyValuePair<WeaponSystemHardpoint, WeaponBase>>>();
            foreach (WeaponSystemHardpoint hp in ac._obp._hardpointWeapons)
            {
                if (hp == null || hp._weapons == null)
                {
                    continue;
                }

                foreach (WeaponBase w in hp._weapons)
                {
                    if (w != null && w._ap._ammunitionFileName == file && !w.isLaunched())
                    {
                        float x = ac.transform.InverseTransformPoint(w.transform.position).x;
                        candidates.Add(new KeyValuePair<float, KeyValuePair<WeaponSystemHardpoint, WeaponBase>>(x, new KeyValuePair<WeaponSystemHardpoint, WeaponBase>(hp, w)));
                    }
                }
            }

            candidates.Sort((a, b) => Math.Abs(b.Key).CompareTo(Math.Abs(a.Key)));
            var order = new List<KeyValuePair<WeaponSystemHardpoint, WeaponBase>>();
            var pending = new List<KeyValuePair<float, KeyValuePair<WeaponSystemHardpoint, WeaponBase>>>(candidates);
            bool wantLeft = true;
            while (pending.Count > 0)
            {
                int i = pending.FindIndex(c => (c.Key < 0f) == wantLeft);
                if (i < 0)
                {
                    i = 0; // no store left on that side
                }

                order.Add(pending[i].Value);
                wantLeft = (pending[i].Key < 0f) ? false : true;
                pending.RemoveAt(i);
            }

            var touched = new HashSet<WeaponSystemHardpoint>();
            foreach (var pair in order)
            {
                if (released >= limit)
                {
                    break;
                }

                WeaponSystemHardpoint hp = pair.Key;
                WeaponBase w = pair.Value;
                int idx = hp._weapons.IndexOf(w);
                if (idx < 0)
                {
                    continue;
                }

                w._moveOfLaunchPlatform = ac.getVelocityInUnity() * ac.getRootGameObject().transform.forward;
                w.Container_Launch(null, ground, Vector3.zero, hp);
                hp._weapons.RemoveAt(idx);
                hp._vwp._weaponSystem.decreaseLoadedAmmoCount(file);
                released++;
                touched.Add(hp);
            }

            foreach (WeaponSystemHardpoint hp in touched)
            {
                if (hp._weapons.Count == 0)
                {
                    hp._isEmpty = true;
                }

                if (hp._executingEngageTask)
                {
                    hp.ReturnEngageTask();
                }
            }

            // The game recomputes what the aircraft can still do only when an engage task ends; this release bypasses
            // that, so without a refresh it would still believe it can strike (no Winchester, no RTB after the defence).
            if (released > 0)
            {
                ac._currentLoadoutCapabilities = ac.GetLoadoutCapabilities();
            }

            return released;
        }

        // Number of bombs (same store types as DropBombStores) still aboard.
        private static int CountBombs(Aircraft ac)
        {
            var files = new HashSet<string>();
            var guided = new HashSet<string>();
            CollectBombs(ac._obp._hardpointAmmunitionGroups, files, guided);
            CollectBombs(ac._obp._launcherAmmunitionGroups, files, guided);
            int total = 0;
            foreach (string file in files)
            {
                total += ac.getAmmunitionAmountByName(file);
            }

            return total;
        }

        // Adds to 'files' the ammo file name of each bomb/cluster type in the groups (fuel tanks and sonobuoys excluded),
        // and also to 'guided' when that store needs guidance (laser/GPS bombs).
        private static void CollectBombs(Dictionary<string, AmmunitionGroup> groups, HashSet<string> files, HashSet<string> guided)
        {
            foreach (var group in groups)
            {
                foreach (Ammunition ammo in group.Value.getAmmunitionList())
                {
                    AmmunitionParameters ap = ammo._ap;
                    if ((ap._type == Ammunition.Type.Bomb || ap._type == Ammunition.Type.Cluster)
                        && ap._subType != Ammunition.Type.Fueltank && ap._subType != Ammunition.Type.Sonobuoy)
                    {
                        files.Add(ap._ammunitionFileName);
                        if (ap._requiresGuidance)
                        {
                            guided.Add(ap._ammunitionFileName);
                        }
                    }
                }
            }
        }
    }
}
