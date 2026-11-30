using System.Runtime.CompilerServices;
using SeaPower;
using UnityEngine;

namespace SeaPowerFighterAI
{
    // Formation behaviour around a missile defence (called from MissileDefense; no Harmony patches of its own).
    //
    // An aircraft that has to defend leaves its formation so it can manoeuvre on its own, while the rest of the flight
    // carries on as a team:
    //   LEAVE   - the defender is marked "acts independently" (the game's own formation flag, as the player's detach). If
    //             it was leading, the lead first passes to the nearest free wingman, who inherits the route
    //             (UnitFormation.SwapLeader), so the formation keeps flying its mission instead of following the defender.
    //   SUPPORT - each other member, by what it can do:
    //               has a missile for the shooter, which our side is tracking -> attacks the attacker (engage task kept
    //                 alive by HotPursuit, the same mechanism as the wingman turn-in);
    //               can fight back but the shooter is not tracked -> the post-defence search toward the threat;
    //               cannot fight back (e.g. bombers with no air-to-air missile) -> stays in formation on the mission.
    //   REJOIN  - once the defender is safe (not defending, no hot hostile closing) and has nothing else to do (no
    //             resumed attack, search or pursuit, and the leader is not defending), it returns to its station
    //             (UnitFormation.ReturnToFormation). A former leader rejoins as a wingman. Given up after RejoinWindowSec,
    //             or if the player orders it about during the defence, the formation changes, or the player already put
    //             it back.
    //   RTB     - instead of rejoining, an aircraft left with nothing to attack with (e.g. it jettisoned its bombs while
    //             defending) is ordered home once it is safe.
    // An aircraft the player had already detached is left alone. Applies to AI and player formations of every side.
    public static class DefenseFormation
    {
        // ---- Tunables ----
        private const double RejoinWindowSec = 600.0;   // give up rejoining (stay independent) after this long
        private const int BuddyPriority = 30;           // engage-task priority of a buddy attack (same as the turn-in)
        private const float NmToUnity = 27.559496f;

        private const double RejoinCheckSec = 1.0;      // how often a waiting aircraft re-checks (runs from a per-tick hook)

        private class Rejoin
        {
            public UnitFormation Formation;
            public double Expires;
            public double NextCheck;
        }

        private static readonly ConditionalWeakTable<Aircraft, Rejoin> Pending = new ConditionalWeakTable<Aircraft, Rejoin>();

        // Called when ac's missile defence starts: takes it out of its formation (passing the lead on if needed) and
        // remembers to bring it back. Does nothing outside a formation or for a unit the player already detached.
        public static void Leave(Aircraft ac)
        {
            UnitFormation f = ac.Formation;
            Station st = f?.GetStationForUnit(ac);
            if (f == null || st == null || f.Stations.Count < 2 || st.UnitActsIndependently.Value)
            {
                return;
            }

            string lead = "";
            if (f.LeaderStation == st)
            {
                Aircraft heir = PickHeir(f, ac);
                if (heir == null)
                {
                    // Nobody free to lead (all others defending or detached): there is no formation left to follow us.
                    return;
                }

                f.SwapLeader(heir);
                lead = $"; lead passed to {heir.getUIDAndName()}";
            }

            f.MakeUnitActIndependently(ac);
            if (f.GetStationForUnit(ac)?.UnitActsIndependently.Value != true)
            {
                return;
            }

            Pending.Remove(ac);
            Pending.Add(ac, new Rejoin { Formation = f, Expires = GameTime.missionElapsedTime + RejoinWindowSec });
            ModLog.Event($"FORMATION {ac.getUIDAndName()} leaves its formation to defend{lead}.");
        }

        // Called when the defence ends with the aircraft alive. A player order given during the defence takes over
        // from the automatic rejoin.
        public static void OnDefenseEnd(Aircraft ac, bool playerOrderPending)
        {
            if (playerOrderPending && Pending.TryGetValue(ac, out _))
            {
                Pending.Remove(ac);
                ModLog.Event($"FORMATION {ac.getUIDAndName()} stays detached: following the player's order.");
            }
        }

        // Per-tick check (no missile threat): returns a detached defender to its station when it is free to go.
        public static void TryRejoin(Aircraft ac, double now)
        {
            if (!Pending.TryGetValue(ac, out Rejoin r) || now < r.NextCheck)
            {
                return;
            }

            r.NextCheck = now + RejoinCheckSec;
            string giveUp = null;
            UnitFormation f = ac.Formation;
            Station st = f?.GetStationForUnit(ac);
            ObjectBase leader = f?.LeaderStation?.UnitObject;
            if (ac.IsDestroyed) giveUp = "destroyed";
            else if (now > r.Expires) giveUp = $"not free to rejoin within {RejoinWindowSec / 60.0:0} min, stays independent";
            else if (f == null || f != r.Formation || st == null) giveUp = "formation changed";
            else if (!st.UnitActsIndependently.Value) giveUp = "already back in formation";
            else if (leader == null || leader == ac || leader.IsDestroyed) giveUp = "no leader to rejoin";

            if (giveUp != null)
            {
                Pending.Remove(ac);
                if (!ac.IsDestroyed)
                {
                    ModLog.Event($"FORMATION {ac.getUIDAndName()} rejoin cancelled: {giveUp}.");
                }

                return;
            }

            // Not safe yet: still defending, or a hostile fighter is closing on us.
            if (MissileDefense.IsActive(ac) || HotThreatNear(ac))
            {
                return;
            }

            // Nothing left to attack with (e.g. bombs jettisoned in the defence): no use to the formation, go home. Checked
            // before the "busy" tests, because a resumed attack on the old target would otherwise keep it waiting forever.
            if (!HasAttackWeapons(ac))
            {
                Pending.Remove(ac);
                ReturnToBase(ac);
                return;
            }

            // Still busy with its own fight, or the formation itself is defending: try again later.
            if (MissileDefense.HasPendingReengage(ac) || PostDefenseSearch.IsActive(ac)
                || HotPursuit.Records.ContainsKey(ac) || WingmanExtend.IsExtending(ac) || ac._currentEngageTasks.Count > 0
                || (ac._ai != null && ac._ai._objectToDestroy != null) || (leader is Aircraft la && MissileDefense.IsActive(la)))
            {
                return;
            }

            Pending.Remove(ac);
            f.ReturnToFormation(ac);
            ModLog.Event($"FORMATION {ac.getUIDAndName()} rejoins the formation of {leader.getUIDAndName()}.");
        }

        // True if the aircraft still carries anything to attack with: strike stores, air-to-air, anti-ship or ASW
        // weapons. A gun alone does not count (it does not let a strike or interceptor do its job). Recomputed here
        // rather than read from the cached flags, which the game only refreshes after an engage task.
        private static bool HasAttackWeapons(Aircraft ac)
        {
            ObjectBase.LoadoutCapabilities cap = ac.GetLoadoutCapabilities();
            ac._currentLoadoutCapabilities = cap;
            return cap.CanStrike || cap.HasAAM || cap._hasAShM || cap._hasASuWTorpedoes || cap._hasASWTorpedoes || cap._hasASWMissiles;
        }

        // A hostile aircraft close, fast and pointed at us (the post-shot crank's definition of a hot threat).
        private static bool HotThreatNear(Aircraft ac)
        {
            foreach (ObjectBase c in PostShotCrankPatch.HostileAirContacts(ac))
            {
                if (PostShotCrankPatch.IsHotThreat(ac, c))
                {
                    return true;
                }
            }

            return false;
        }

        // Orders the aircraft home (the game's own RTB order, as its CAP rotation uses), unless it is already going.
        // The game's RTB state cancels the order at once ("base is null") when the aircraft has neither a home base nor
        // a mission recovery point, which is common for aircraft that start the mission airborne; so first let the game
        // look for a friendly carrier/airfield in fuel range (ObjectBase.SearchForHomeBase, which it otherwise only runs
        // when a base is lost), and say so in the log when there is still nowhere to go.
        private static void ReturnToBase(Aircraft ac)
        {
            if (ac.CurrentOrder.Value?.OrderType == Order.Type.ReturnToBase)
            {
                ModLog.Event($"FORMATION {ac.getUIDAndName()} has no weapons left and is already returning to base.");
                return;
            }

            // Never in BingoFuel: there the game's search destroys the aircraft when it finds no base.
            if (!ac.VirtualRecovery.HasDestination && ac.StateMachine?.CurrentStateName != "BingoFuel")
            {
                ac.SearchForHomeBase();
            }

            if (!ac.VirtualRecovery.HasDestination)
            {
                ModLog.Event($"FORMATION {ac.getUIDAndName()} has no weapons left but no base to return to (no home base, no mission recovery point, no friendly carrier/airfield in fuel range): stays on its own.");
                return;
            }

            ac.setOrder(Order.Type.ReturnToBase, ac._homeBase, displayOrderText: true);
            ModLog.Event($"FORMATION {ac.getUIDAndName()} has no weapons left after the defence: returns to {(ac._homeBase != null ? ac._homeBase.getUIDAndName() : "recovery point " + ac.VirtualRecovery.PointId)} instead of rejoining.");
        }

        // Mutual support for ac's formation when ac is shot at or shot down (reason says which; it is only logged).
        // shooter may be null; threatPoint is where the missile was. See the class comment for what each member does.
        public static void SupportMates(Aircraft ac, Vector3 threatPoint, ObjectBase shooter, string reason)
        {
            if (ac?.Formation?.Stations == null)
            {
                return;
            }

            bool shooterTracked = shooter is Aircraft && !shooter.IsDestroyed && IsTrackedHostile(ac, shooter);
            foreach (Station st in ac.Formation.Stations)
            {
                if (!(st?.UnitObject is Aircraft mate) || mate == ac || mate.IsDestroyed || !mate.HasControl || !mate._isInFlight
                    || MissileDefense.IsActive(mate) || PostDefenseSearch.IsActive(mate) || HotPursuit.Records.ContainsKey(mate))
                {
                    continue;
                }

                if (mate.IsPlayerObject && mate._playerCommandOverride)
                {
                    continue;   // the player is flying this one
                }

                string ammo = shooter is Aircraft ? BestMissileFor(mate, shooter) : null;
                if (shooterTracked && ammo != null && mate._weaponStatus != ObjectBase.WeaponStatus.Hold
                    && mate.RangeOnMap.Value >= HotPursuit.MinFuelRangeNm * NmToUnity)
                {
                    AttackAttacker(mate, shooter, ammo, $"{reason}: {ac.getUIDAndName()}");
                }
                else if (ammo != null || (!(shooter is Aircraft) && HasAirToAirMissile(mate)))
                {
                    PostDefenseSearch.Start(mate, threatPoint - mate.transform.position, shooter, $"{reason}: {ac.getUIDAndName()}");
                }
                // else: no way to fight back (e.g. a bomber): stay in formation and carry on with the mission.
            }
        }

        // Orders mate to attack shooter with ammo, registered with HotPursuit so the order survives the AI's own
        // re-tasking until the shooter is dead (same as the wingman turn-in).
        private static void AttackAttacker(Aircraft mate, ObjectBase shooter, string ammo, string reason)
        {
            double now = GameTime.missionElapsedTime;
            HotPursuit.Records[mate] = new HotPursuit.Record
            {
                Target = shooter,
                AmmoId = ammo,
                Priority = BuddyPriority,
                NextCheck = now + HotPursuit.PollIntervalSec,
                LastRetask = now
            };
            HotPursuit.Inserting = true;
            try
            {
                mate.InsertEngageTask(ammo, shooter, shooter.transform.position, 1, BuddyPriority);
            }
            finally
            {
                HotPursuit.Inserting = false;
            }

            ModLog.Event($"BUDDY {mate.getUIDAndName()} attacks the attacker {shooter.getUIDAndName()} with {ammo} ({reason}).");
        }

        // The nearest wingman able to take the lead: alive, flying, controllable, following the formation, not defending.
        private static Aircraft PickHeir(UnitFormation f, Aircraft leaving)
        {
            Aircraft best = null;
            float bestDist = float.MaxValue;
            foreach (Station st in f.Stations)
            {
                if (!(st?.UnitObject is Aircraft a) || a == leaving || a.IsDestroyed || !a._isInFlight || !a.HasControl
                    || st.UnitActsIndependently.Value || MissileDefense.IsActive(a))
                {
                    continue;
                }

                float d = (a.transform.position - leaving.transform.position).sqrMagnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = a;
                }
            }

            return best;
        }

        // Loaded missile with the longest launch range that the AI would use against target, or null.
        private static string BestMissileFor(Aircraft ac, ObjectBase target)
        {
            if (ac._ai == null)
            {
                return null;
            }

            string best = null;
            float bestRange = 0f;
            foreach (Ammunition a in ac._ai.AmmunitionForTarget(target, Ammunition.Type.Missile))
            {
                if (a?._ap != null && a._ap._launchRangesInUnity.y > bestRange && ac.getAmmunitionAmountByName(a._ap._ammunitionFileName) > 0)
                {
                    bestRange = a._ap._launchRangesInUnity.y;
                    best = a._ap._ammunitionFileName;
                }
            }

            return best;
        }

        // True if ac carries any loaded missile that can engage air targets (AAW as primary or secondary target type).
        internal static bool HasAirToAirMissile(Aircraft ac)
        {
            return HasAirToAirMissile(ac, ac._obp._launcherAmmunitionGroups) || HasAirToAirMissile(ac, ac._obp._hardpointAmmunitionGroups);
        }

        private static bool HasAirToAirMissile(Aircraft ac, System.Collections.Generic.Dictionary<string, AmmunitionGroup> groups)
        {
            foreach (var group in groups)
            {
                foreach (Ammunition a in group.Value.getAmmunitionList())
                {
                    AmmunitionParameters ap = a?._ap;
                    if (ap != null && ap._type == Ammunition.Type.Missile
                        && (ap._targetType == Ammunition.Target.AAW || ap._secondaryTargetType == Ammunition.Target.AAW)
                        && ac.getAmmunitionAmountByName(ap._ammunitionFileName) > 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // True if ac's side holds a live sensor track on target and sees it as hostile.
        private static bool IsTrackedHostile(Aircraft ac, ObjectBase target)
        {
            var plot = ac._taskforce?.PlottingTable?.LocalVehicles;
            return plot != null && plot.TryGetValue(target, out Vehicle v) && v != null && v.HasLiveTrack
                && v.CurrentRelationship() == RelationsState.Hostile;
        }
    }
}
