using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Weather;

namespace Fiefdom;

/// <summary>
/// A Fiefdom command about settlers, a town's settings or its residents.
/// </summary>
public abstract record SettlerCommand : SimCommand;

/// <summary>
/// Opens a town to settlers or closes it.
/// </summary>
public sealed record SetOpen(int Town, bool Open) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets a town's population cap.
/// </summary>
public sealed record SetCap(int Town, int Cap) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets how fast settlers come to a town.
/// </summary>
public sealed record SetPace(int Town, ArrivalPace Pace) : SettlerCommand, IPausedCommand;

/// <summary>
/// Lets settlers the town's weather would hurt come, or keeps them away.
/// </summary>
public sealed record SetAllowHarmed(int Town, bool Allow) : SettlerCommand, IPausedCommand;

/// <summary>
/// Keeps a race out of a town, or lets it in again.
/// </summary>
public sealed record SetRaceBlocked(int Town, string Race, bool Blocked) : SettlerCommand, IPausedCommand;

/// <summary>
/// Makes one of the player's characters a town's steward; <see cref="CharacterId.None"/> leaves the town without one.
/// </summary>
public sealed record AppointSteward(int Town, CharacterId Character) : SettlerCommand, IPausedCommand;

/// <summary>
/// The player's answer to a group waiting at a town.
/// </summary>
public sealed record AnswerGroup(int Serial, bool Accept) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sends a resident away from their town.
/// </summary>
public sealed record EvictResident(CharacterId Character) : SettlerCommand, IPausedCommand
{
    /// <summary>Optional lasting id fallback when evicting an unloaded/missing resident from the Residents tab.</summary>
    public ulong LastingId { get; init; }
}

/// <summary>
/// Settles one of the player's squad members into a Fiefdom town as a townsperson (marked so the player may take them back later).
/// </summary>
public sealed record SettleMember(int Town, CharacterId Character) : SettlerCommand, IPausedCommand;

/// <summary>
/// Takes back into the player's squad a resident who originally came from the player's squad.
/// </summary>
public sealed record ReclaimResident(CharacterId Character) : SettlerCommand, IPausedCommand;

/// <summary>
/// Testing: the town's next group is due now (an Open town with a free bed still decides who comes).
/// </summary>
public sealed record BringSettlers(int Town) : SettlerCommand;

/// <summary>
/// Testing: plans <paramref name="Count"/> beds of record <paramref name="Bed"/> inside each Home of the town (built as any site is), since the
/// test channel's build command places only outdoors.
/// </summary>
public sealed record PlanBeds(int Town, string Bed, int Count) : SettlerCommand;

/// <summary>
/// For testing: plans two of the game's Bed in every guardhouse of the town, at its middle and 35 toward its front, for the selection to build.
/// </summary>
public sealed record PlanGuardBeds(int Town) : SettlerCommand;

/// <summary>
/// For testing: plans one piece of furniture of record <paramref name="Record"/> in every guardhouse of the town, <paramref name="Offset"/> from
/// its middle (an armory chest, say), for the selection to build.
/// </summary>
public sealed record PlanGuardFurniture(int Town, string Record, Vector3 Offset) : SettlerCommand;

/// <summary>
/// For testing: the town's next visitors are due now (they come once the town is open to the public), drawn from groups of at least
/// <paramref name="MinSize"/> people when it is above 0.
/// </summary>
public sealed record BringVisitors(int Town, int MinSize = 0) : SettlerCommand;

/// <summary>
/// For testing: the town's next trader caravan is due now and comes from close by (it comes once the town is open to the public and has a
/// staffed merchant shop).
/// </summary>
public sealed record BringCaravan(int Town) : SettlerCommand;

/// <summary>
/// For testing: sends <paramref name="Character"/> to the first free bed of the town's inns, so the inn is full when visitors come.
/// </summary>
public sealed record TakeInnBed(int Town, CharacterId Character) : SettlerCommand;

/// <summary>
/// For bug reports: logs what every resident and guard is doing (squad role, goal, task), once. Changes nothing in the game.
/// </summary>
public sealed record LogMinds(int Town) : SettlerCommand;

/// <summary>
/// One home of a town as the settlers see it: its building, its beds and the squad living in it.
/// </summary>
sealed class Home
{
    public required BuildSite Site { get; init; }
    public required int Beds { get; init; }
    public Squad? Squad { get; set; }
    public int Members { get; set; }
    public int BedUsers { get; set; }
    public int Free => Math.Max(0, Beds - BedUsers);
}

public sealed partial class FiefdomSystem
{
    #region Settings

    /// <summary>
    /// How often, in ticks, the settlers are stepped (a second of game time).
    /// </summary>
    const int SettlerEvery = 30;

    /// <summary>
    /// The AI package residents run when Fiefdom's own data is not loaded: the game's town civilians' (they stay home, sit about, go shopping and
    /// sleep at night). Read from the merged data, so a mod that changes it changes the residents too.
    /// </summary>
    public const string CivilianPackage = "3107-gamedata.base";

    /// <summary>
    /// Fiefdom's own residents' package (in Fiefdom.mod): the civilians' day with wandering the town by day and sitting about in its public
    /// buildings in the evening.
    /// </summary>
    public const string TownLifePackage = "2-Fiefdom.mod";

    /// <summary>
    /// The package residents run: Fiefdom's own when its data is loaded, else the civilians'.
    /// </summary>
    string ResidentPackage => _data.Db.Find(TownLifePackage) is not null ? TownLifePackage : CivilianPackage;

    /// <summary>
    /// A home squad's tag starts with this, then the home building's id.
    /// </summary>
    const string HomeTag = "home:";

    /// <summary>
    /// No settlers come while the pull is below this.
    /// </summary>
    const int NoArrivalsBelow = 20;

    /// <summary>
    /// A group that has not reached the town after this many game hours gives up.
    /// </summary>
    const double TravelHours = 72;

    /// <summary>
    /// A group waits this many game hours at the town for the player's answer.
    /// </summary>
    const double WaitHours = 24;

    /// <summary>
    /// The pull score counts residents killed within this many game hours.
    /// </summary>
    const double KillingMemory = 72;

    /// <summary>
    /// The most walks in a row that bring a group's leader no nearer the town before the group gives up (or counts as arrived when it is inside
    /// the town anyway).
    /// </summary>
    const int MaxWalks = 30;

    /// <summary>
    /// A walk that brings the leader at least this much nearer counts as progress.
    /// </summary>
    const float Progress = 100;

    /// <summary>
    /// Groups are made this far beyond the town's edge, out of the loaded ground as a rule, so they come in by the roads as the game's own
    /// wanderers do (one made on loaded ground can stand on a height with no way down).
    /// </summary>
    const float SpawnNear = 7000, SpawnFar = 10000;

    /// <summary>
    /// Where a group brought by a testing row is made instead: just beyond the town's edge, so a test does not wait for a walk of kilometres.
    /// </summary>
    const float HurryNear = 1200, HurryFar = 2000;

    /// <summary>
    /// The towns whose next group or visitors a testing row asked for now (by key, not saved): that group is made close by.
    /// </summary>
    readonly HashSet<string> _hurry = new(StringComparer.Ordinal);

    /// <summary>
    /// The towns whose next visitors a testing row asked to come as a group of at least this many (by key, not saved; used once).
    /// </summary>
    readonly Dictionary<string, int> _hurryMinSize = new(StringComparer.Ordinal);

    /// <summary>
    /// The mod's random purpose (set when the mod starts).
    /// </summary>
    public static RngPurpose RollPurpose { get; set; }

    /// <summary>
    /// Each group's platoon id in this world, by serial (found again by tag after a load).
    /// </summary>
    readonly Dictionary<int, int> _platoons = [];

    /// <summary>
    /// Each group's platoon state last written to the log (for the log only: not saved or hashed).
    /// </summary>
    readonly Dictionary<int, PlatoonState> _seenStates = [];

    /// <summary>
    /// The leaders the mod ordered to walk into a town (a move order, which holds them until it ends; not saved: after a load the order is
    /// given again).
    /// </summary>
    readonly HashSet<CharacterId> _walking = [];

    /// <summary>
    /// Each group leader's nearest distance to the town so far, for the walks' progress (not saved: after a load the count starts again).
    /// </summary>
    readonly Dictionary<int, float> _lastDistance = [];

    /// <summary>
    /// Whether the groups' platoons must be found again by their tags (after a load).
    /// </summary>
    bool _reattach = true;

    /// <summary>
    /// The game day the residents were last checked (not saved: checked again after a load).
    /// </summary>
    int _checkedDay = -1;

    /// <summary>
    /// Consecutive missed periodic settler arrival rolls per town key (not saved; gives a soft pity ramp so dry spells never drag on).
    /// </summary>
    readonly Dictionary<string, int> _settlerMisses = new(StringComparer.Ordinal);

    const double SettlerRollHours = 4.0;
    const double EmptyTownRollHours = 1.5;
    /// <summary>
    /// Whether the missing resident package has been logged.
    /// </summary>
    static bool s_packageLogged;

    #endregion

    #region Commands

    /// <summary>
    /// Applies a settler command after checking it against the world.
    /// </summary>
    void Apply(World world, SettlerCommand command)
    {
        double now = world.GameHours;
        switch (command)
        {
            case AnswerGroup answer:
                Answer(world, answer);
                break;
            case EvictResident evict:
                if (ResidentLasting(world, evict.Character, evict.LastingId) is var eid and not 0)
                    EvictById(world, eid, source: evict);
                break;
            case ReclaimResident reclaim:
                Reclaim(world, reclaim.Character, reclaim);
                break;
            case SetSells sells:
                Apply(world, sells);
                break;
            case SetBuySurplus surplus:
                Apply(world, surplus);
                break;
            default:
                if (ApplyGuard(world, command) || ApplyRunners(world, command) || ApplyJailors(world, command) || ApplySteward(world, command) || ApplyPolicies(world, command) || ApplyTraders(world, command) || ApplyCaravans(world, command) || ApplyPatrols(world, command) || HandleAnimalCommand(world, command) || ApplyPost(world, command) || ApplyLine(world, command) || ApplyOtherCommand(world, command)) break;
                if (TownCommandTarget(world, command) is not { } target) return;
                ApplyToTown(world, target.Town, target.State, command, now);
                break;
        }
        _dirty = true;
    }

    /// <summary>
    /// The Fiefdom town a town command names, with its state; null when it is not one of the player's Fiefdom towns.
    /// </summary>
    (PlayerTown Town, TownState State)? TownCommandTarget(World world, SettlerCommand command)
    {
        int number = command switch
        {
            SetOpen c => c.Town,
            SetCap c => c.Town,
            SetPace c => c.Town,
            SetAllowHarmed c => c.Town,
            SetRaceBlocked c => c.Town,
            SetAttackOnSight a => a.Town,
            SetFactionAttack a => a.Town,
            AppointSteward c => c.Town,
            AppointCaptain c => c.Town,
            SetUniform c => c.Town,
            SetJobUniform c => c.Town,
            StockTownUniform c => c.Town,
            SettleMember c => c.Town,
            BringSettlers c => c.Town,
            PlanBeds c => c.Town,
            PlanGuardBeds c => c.Town,
            PlanGuardFurniture c => c.Town,
            BringVisitors c => c.Town,
            BringCaravan c => c.Town,
            TakeInnBed c => c.Town,
            LogMinds c => c.Town,
            TakePosts c => c.Town,
            PlanFurniture c => c.Town,
            FillTownStock c => c.Town,
            FillTownShops c => c.Town,
            RestockTownShops c => c.Town,
            _ => TownStores.NoTown,
        };
        if (FindTownByNumber(world, number) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return null;
        if (IsCityProperty(town) && command is not (
            SetOpen or SetCap or SetPace or SetAllowHarmed or SetRaceBlocked or AppointSteward or BringSettlers
            or SettleMember or SetJobUniform or LogMinds or TakePosts or FillTownStock or FillTownShops or RestockTownShops or PlanBeds or PlanFurniture or BringVisitors))
            return null;
        return (town, TownOf(key));
    }

    /// <summary>
    /// Applies a command to one town's settings.
    /// </summary>
    void ApplyToTown(World world, PlayerTown town, TownState state, SettlerCommand command, double now)
    {
        switch (command)
        {
            case SetOpen open when open.Open != state.Open:
                state.Open = open.Open;
                state.NextArrival = double.NaN;
                state.Tell(now, open.Open ? "opened to settlers" : "closed to settlers");
                break;
            case SetCap cap:
                state.Cap = Math.Clamp(cap.Cap, 1, 200);
                break;
            case SetPace pace:
                state.Pace = pace.Pace;
                state.NextArrival = double.NaN;
                break;
            case SetAllowHarmed harmed:
                state.AllowHarmed = harmed.Allow;
                break;
            case SetRaceBlocked race when SettlerData.Races.ContainsKey(race.Race):
                state.SetBlockedMask(race.Race, race.Blocked ? SexMask.Both : SexMask.None);
                break;
            case AppointSteward appoint:
                Appoint(world, town, state, appoint.Character, now);
                break;
            case AppointCaptain appoint:
                AppointGuardCaptain(world, town, state, appoint.Character, now);
                break;
            case SetUniform uniform:
                ApplySetUniform(world, town, state, uniform.From, now, command: uniform);
                break;
            case SetJobUniform jobUniform:
                ApplySetJobUniform(world, town, state, jobUniform.JobKey, jobUniform.From, jobUniform.Clear, now, command: jobUniform);
                break;
            case StockTownUniform stockUniform:
                ApplyStockUniform(world, town, state, stockUniform.Where);
                break;
            case SettleMember settle:
                Settle(world, town, state, settle.Character, settle);
                break;
            case BringSettlers:
                ReplaceTravelling(world, state, visiting: false);
                state.NextArrival = now;
                _hurry.Add(state.Key);
                Log($"{town.Name}: next group due now, made close by (testing)");
                break;
            case TakePosts:
                TakeOpenPosts(world, town, state);
                break;
            case LogMinds:
                LogTownspeople(world);
                break;
            case BringVisitors bring:
                if (!IsCityProperty(town)) ReplaceTravelling(world, state, visiting: true);
                state.NextVisit = world.GameHours;
                _hurry.Add(state.Key);
                if (bring.MinSize > 0) _hurryMinSize[state.Key] = bring.MinSize;
                else _hurryMinSize.Remove(state.Key);
                Log($"{town.Name}: visitors due now (testing){(town.Public ? "" : "; the town is not open to the public")}");
                break;
            case BringCaravan:
                foreach (var group in _groups.Values.Where(g => g.Town == state.Key && g.Trading && g.Stage == GroupStage.Travelling).ToList())
                    Release(world, group, state, "was sent on its way for a test");
                state.NextCaravan = world.GameHours;
                _hurry.Add(state.Key + CaravanHurry);
                Log($"{town.Name}: a caravan is due now (testing){(town.Public ? "" : "; the town is not open to the public")}");
                break;
            case TakeInnBed take:
                if (OpenInns(world, town) is [var (inn, free), ..])
                {
                    world.GiveOrder(take.Character, TaskType.UseBed, site: free[0].Id);
                    Log($"{town.Name}: sent {(world.Characters.TryResolveNext(take.Character, out int bedSlot) ? world.Characters.Cold(bedSlot)?.Name : "?")} to bed {free[0].Id} at {inn.Name} (testing)");
                }
                else Log($"{town.Name}: no inn with a free bed (testing)");
                break;
            case PlanGuardBeds when _construction is not null:
                var beds = new List<Meitou.Simulation.Construction.PlannedBuilding>();
                foreach (var house in Guardhouses(world, town))
                    foreach (var offset in new[] { Vector3.Zero, new Vector3(0, 0, -35) })
                        beds.Add(Plans.Make("3460-otto.mod", house.Site.Position + offset, Quaternion.Identity, 0, house.Site.Id));
                SendConstructionForTown(world, town, new Meitou.Simulation.Construction.PlaceBuildings(beds) { Tick = world.Tick });
                Log($"{town.Name}: planned {beds.Count} beds in its guardhouses (testing)");
                break;
            case PlanGuardFurniture plan when _construction is not null && _data.Db.Find(plan.Record) is not null:
                var pieces = new List<Meitou.Simulation.Construction.PlannedBuilding>();
                foreach (var house in Guardhouses(world, town))
                    pieces.Add(Plans.Make(plan.Record, house.Site.Position + plan.Offset, Quaternion.Identity, 0, house.Site.Id));
                SendConstructionForTown(world, town, new Meitou.Simulation.Construction.PlaceBuildings(pieces) { Tick = world.Tick });
                Log($"{town.Name}: planned {pieces.Count} {plan.Record} in its guardhouses (testing)");
                break;
            case SetAttackOnSight attack:
                Apply(world, town, state, attack);
                break;
            case SetFactionAttack attack:
                Apply(world, town, state, attack);
                break;
            case PlanFurniture plan:
                PlanInHomes(world, town, plan);
                break;
            case FillTownStock fill:
                FillStock(world, town, fill);
                break;
            case FillTownShops fill:
                FillShops(world, town, fill);
                break;
            case RestockTownShops restock:
                RestockShops(world, town, restock);
                break;
            case PlanBeds plan when _construction is not null && _data.Db.Find(plan.Bed) is not null:
                var plans = new List<Meitou.Simulation.Construction.PlannedBuilding>();
                // Two beds a row either side of the middle, rows 60 apart: wider rows put the outer beds outside a small shack's walls, where
                // the builder takes the order and does nothing.
                // Homes only: guardhouses have their own row ("plan two beds in each guardhouse").
                foreach (var site in Homes(world, town).Select(h => h.Site))
                    for (int i = 0; i < Math.Clamp(plan.Count, 1, 8); i++)
                    {
                        var at = site.Position + new Vector3(-20 + 40 * (i % 2), 0, -30 + 60 * (i / 2));
                        plans.Add(Plans.Make(plan.Bed, at, Quaternion.Identity, 0, site.Id));
                    }
                SendConstructionForTown(world, town, new Meitou.Simulation.Construction.PlaceBuildings(plans) { Tick = world.Tick });
                Log($"{town.Name}: planned {plans.Count} beds in its homes (testing)");
                break;
        }
    }

    /// <summary>
    /// Makes one of the town's own people its steward (leaving any other job they held), or leaves the town without one. Guards, characters in
    /// the player's squads, lent people and the people of other towns are refused.
    /// </summary>
    void Appoint(World world, PlayerTown town, TownState state, CharacterId character, double now)
    {
        if (character.IsNone)
        {
            if (state.Steward != 0) StopSteward(world, state.Steward);
            return;
        }

        var table = world.Characters;
        if (!table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { DiedTick: < 0 } cold || cold.Faction != town.Owner)
        {
            Log($"{town.Name}: steward refused: {character} is not a living character of the town's faction");
            return;
        }
        if (SquadRegistry.IsAnimal(cold)) return;
        ulong id = world.LastingIds.GetOrGive(character).Value;
        Log($"{town.Name}: appointing {cold.Name} ({id}) steward: resident of {(_residents.TryGetValue(id, out var lr) ? lr.Town : "nowhere")}, guard {IsGuard(id)}, lent {IsLentSquad(cold.SquadId)}");
        if (!_residents.TryGetValue(id, out var r) || r.Town != state.Key || IsLentSquad(cold.SquadId))
        {
            state.Tell(now, $"{cold.Name} cannot be steward: the steward must be one of the town's own people");
            return;
        }
        if (state.Steward == id || !PersonAllowed(world, id)) return;
        if (RefusesJobForLowWage(world, state.Key, id, isGuard: false, isMerchant: false, automatic: false, out string? stewardWhy))
        {
            if (stewardWhy is not null) PostFactionMessage(world, town.Owner, stewardWhy);
            return;
        }
        if (!EnsureOffGuardDuty(world, town, id)) return;

        if (state.Steward != 0) StopSteward(world, state.Steward);
        ClearOtherRoles(world, id);
        state.Steward = id;
        _stewardDuty.Remove(id);
        int personality = PersonalityOf(world, slot, cold);
        state.Tell(now, $"{cold.Name} is now steward ({Steward.NameOf(personality)})");
    }

    /// <summary>
    /// The player's answer to a waiting group: accept (it moves in now, or once it is back in the world) or turn it away.
    /// </summary>
    void Answer(World world, AnswerGroup answer)
    {
        if (!_groups.TryGetValue(answer.Serial, out var group) || group.Stage != GroupStage.Waiting || group.Visiting) return;

        var state = TownOf(group.Town);
        if (!answer.Accept)
        {
            Release(world, group, state, "turned away by you");
            return;
        }
        group.Accepted = true;
        if (FindTown(world, group.Town) is { } town && PlatoonOf(world, group) is { State: PlatoonState.Loaded } p && world.Squads.Find(p.SquadId) is { } squad)
            Decide(world, town, state, group, p, squad);
    }

    /// <summary>
    /// Whether a character belongs to a robotic race (the game data's <c>is robot</c> flag, so modded robot races count the same as Skeletons).
    /// </summary>
    static bool IsRobot(CharacterCold cold) => cold.Race?.IsRobot == true;

    /// <summary>
    /// Whether a race id is a robotic race in the merged game data.
    /// </summary>
    static bool IsRobotRace(string raceId) => SettlerData.Races.TryGetValue(raceId, out var r) && r.IsRobot;

    /// <summary>
    /// Sends a resident away: they leave the player's faction as a dismissed character does.
    /// </summary>
    void Evict(World world, CharacterId character, FiefdomTownEventKind eventKind = FiefdomTownEventKind.ResidentEvicted, string reason = "",
        SimCommand? source = null)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(character, out int slot) || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) return;
        if (cold.LastingId.IsNone || !_residents.TryGetValue(cold.LastingId.Value, out var resident)) return;
        int ownerFaction = TownOwnerIndex(world, resident.Town);
        if (cold.Faction != ownerFaction) return;
        if (!CanLeaveOrEvict(world, cold.LastingId.Value))
        {
            PostFactionMessage(world, ownerFaction, $"{cold.Name} is on loan from another mod and cannot be evicted.");
            return;
        }

        ulong lid = cold.LastingId.Value;
        bool wasGuard = IsGuard(lid);
        cold.Orders &= ~CharacterOrders.Passive;
        DismissMember(world, character, ownerFaction, source is not null ? MpBridge.CommandSeat(source) : -1);
        if (cold.Faction == ownerFaction) return;

        if (wasGuard) HandInGuardUniform(world, cold, resident.Home, resident.Town);
        PurgeDepartedResident(world, lid, resident.Town, character);
        string actor = source is not null ? ActorPrefix(world, source) : "";
        TownOf(resident.Town).Tell(world.GameHours, reason.Length > 0, $"{cold.Name} left the town: {reason}", $"{actor}{cold.Name} was evicted");
        EmitTownEvent(world, eventKind, resident.Town, FindTown(world, resident.Town)?.Name ?? resident.Town, actorLastingId: lid,
            detail: reason.Length > 0 ? reason : cold.Name);
        _dirty = true;
    }

    /// <summary>
    /// Evicts a resident by lasting id, supporting residents who were hauled off-screen/unloaded: if currently loaded, delegates to
    /// <see cref="Evict"/>; otherwise strips all town roles, beds, and residency immediately and queues dismissal for when they reload.
    /// </summary>
    void EvictById(World world, ulong id, FiefdomTownEventKind eventKind = FiefdomTownEventKind.ResidentEvicted, string reason = "",
        SimCommand? source = null)
    {
        if (id == 0 || !_residents.TryGetValue(id, out var resident)) return;
        int ownerFaction = TownOwnerIndex(world, resident.Town);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } lcold && lcold.Faction == ownerFaction)
        {
            Evict(world, c, eventKind, reason, source);
            return;
        }
        if (!CanLeaveOrEvict(world, id))
        {
            PostFactionMessage(world, ownerFaction, $"{resident.Name} is on loan from another mod and cannot be evicted.");
            return;
        }

        PurgeDepartedResident(world, id, resident.Town, c);
        _pendingDismiss.Add(id);
        string actor = source is not null ? ActorPrefix(world, source) : "";
        TownOf(resident.Town).Tell(world.GameHours, reason.Length > 0, $"{resident.Name} left the town: {reason}", $"{actor}{resident.Name} was evicted");
        EmitTownEvent(world, eventKind, resident.Town, FindTown(world, resident.Town)?.Name ?? resident.Town, actorLastingId: id,
            detail: reason.Length > 0 ? reason : resident.Name);
        _dirty = true;
    }

    /// <summary>
    /// Removes a departed, evicted, died, hired, reclaimed, or returned resident from all town roles, active runtime errands, bed ownership,
    /// and residency tables, then refreshes the lock-free bed filter.
    /// </summary>
    void PurgeDepartedResident(World world, ulong id, string townKey, CharacterId charId = default, bool keepFactionCaptain = false)
    {
        CancelNpcMealWalk(world, id);
        ClearOtherRoles(world, id);
        ClearGuardTracking(world, id);
        _residents.Remove(id);
        ClearResidentLeftovers(id, townKey, charId, keepFactionCaptain);
    }

    /// <summary>
    /// Removes a departed resident's pay, hunger, runtime chore tracking, steward/captain, status, and bed-ownership records.
    /// </summary>
    void ClearResidentLeftovers(ulong id, string townKey, CharacterId charId = default, bool keepFactionCaptain = false)
    {
        _pay.Remove(id);
        _starvingSince.Remove(id);
        _lastResidentStatus.Remove(id);
        _patrolStep.Remove(id);
        _treating.Remove(id);
        _kitTrips.Remove(id);
        _kitWalking.Remove(id);
        _kitTripIsRobot.Remove(id);
        _kitTripAmmo.Remove(id);
        _kitFetchedHoldUntil.Remove(id);
        _bedHealing.Remove(id);
        _bedRedirected.Remove(id);
        _captiveJobs.Remove(id);
        _corpseJobs.Remove(id);
        _executions.Remove(id);
        _errands.Remove(id);
        _idleSince.Remove(id);
        _cosmeticWalking.Remove(id);
        _trips.Remove(id);
        _carrying.Remove(id);
        _shareOwed.Remove(id);
        _fineOwed.Remove(id);
        _caravanReturnWalk.Remove(id);
        _stewardDuty.Remove(id);
        if (!charId.IsNone) _hunts.Remove(charId);
        if (_hireTalkBySeat.Count > 0)
        {
            foreach (int sId in _hireTalkBySeat.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
                _hireTalkBySeat.Remove(sId);
        }
        if (_towns.TryGetValue(townKey, out var state))
        {
            if (state.Steward == id) state.Steward = 0;
            if (!keepFactionCaptain && state.Captain == id) state.Captain = 0;
        }
        foreach (string bedId in _bedOwners.Keys.ToList())
        {
            if (_bedOwners[bedId].Remove(id) && _bedOwners[bedId].Count == 0)
                _bedOwners.Remove(bedId);
        }
        RebuildBedFilter();
    }

    /// <summary>
    /// Moves one of the player's controllable squad members standing in <paramref name="town"/> into a residents' home squad, marking them so the
    /// player can take them back later. Never settles the player's last controllable squad member, an animal, or anyone caged.
    /// </summary>
    void Settle(World world, PlayerTown town, TownState state, CharacterId character, SimCommand? source = null)
    {
        var table = world.Characters;
        if (_player is null || _ai is null || !table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false } cold || cold.Faction != town.Owner) return;
        if (SquadRegistry.IsAnimal(cold))
        {
            SettleAnimal(world, town, state, character, source);
            return;
        }
        if (world.Squads.Find(cold.SquadId) is not { Independent: false, Dead: false } fromSquad || fromSquad.Faction != town.Owner) return;

        if (!cold.LastingId.IsNone && _residents.ContainsKey(cold.LastingId.Value)) return;
        if (!PersonAllowed(world, cold)) return;

        var at = table.Next[slot].Position;
        if (TownDist(world, at, town) > town.Radius) return;

        ulong id = world.LastingIds.GetOrGive(character).Value;
        if (_residents.ContainsKey(id)) return;

        int controllable = 0;
        for (int i = 0; i < table.HighWater; i++)
        {
            if (!table.Next[i].Alive || table.Cold(i) is not { DiedTick: < 0 } other || other.Faction != town.Owner) continue;
            if (world.Squads.Find(other.SquadId) is { Independent: false, Dead: false } s && s.Faction == town.Owner) controllable++;
        }
        if (controllable <= 1)
        {
            PostFactionMessage(world, town.Owner, "You cannot settle your last controllable squad member.");
            return;
        }
        if (ResidentsOf(state.Key) >= state.Cap)
        {
            PostFactionMessage(world, town.Owner, $"{town.Name} is at its population cap.");
            return;
        }

        bool robot = IsRobot(cold);
        Squad? homeSquad;
        string homeId;
        string homeName;
        if (robot)
        {
            homeSquad = RobotHomeSquad(world, town, state.Key);
            homeId = "";
            homeName = town.Name;
            if (homeSquad is null)
            {
                PostFactionMessage(world, town.Owner, $"{cold.Name} could not settle in {town.Name}.");
                return;
            }
        }
        else
        {
            var homes = Homes(world, town);
            var home = homes.FirstOrDefault(h => h.Free > 0);
            if (home is null || HomeSquad(world, town, home) is not { } hs)
            {
                PostFactionMessage(world, town.Owner, $"No free bed in {town.Name}: build a bed in a residents' home first.");
                return;
            }
            homeSquad = hs;
            homeId = home.Site.Id;
            homeName = home.Site.Name;
        }

        if (_production is not null)
        {
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                SendProductionForChar(world, character, new RemoveJob(character, i) { Tick = world.Tick });
        }
        cold.OrderQueue.Clear();
        if (cold.Medical is not { Incapacitated: true })
        {
            if (cold.InSomething == Meitou.Simulation.Locks.HeldState.Bed) world.Fixtures.GetOutOfBed(world, character);
            TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        cold.Orders |= CharacterOrders.Jobs;
        MpBridge.RemoveFromSelections(world, town.Owner, character);

        if (!MoveTo(world, character, homeSquad, preferredSeat: source is not null ? MpBridge.CommandSeat(source) : -1))
        {
            PostFactionMessage(world, town.Owner, $"{cold.Name} could not move into the {homeName}.");
            return;
        }

        _residents[id] = new Resident(state.Key, homeId, world.GameHours, cold.Name, FromPlayer: true);
        RebuildBedFilter();
        _dirty = true;
        string actor = source is not null ? ActorPrefix(world, source) : "";
        state.Tell(world.GameHours, $"{actor}{cold.Name} settled in {town.Name}");
        EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, state.Key, town.Name, actorLastingId: id, detail: cold.Name);
        Log($"{town.Name}: {cold.Name} settled from player squad into {(homeId.Length > 0 ? $"the {homeName} ({homeId})" : "robot residents")}");
    }

    /// <summary>
    /// Takes a resident who originally came from the player's squad back into a controllable player squad. Ordinary townspeople cannot be reclaimed.
    /// </summary>
    void Reclaim(World world, CharacterId character, SimCommand? source = null)
    {
        var table = world.Characters;
        if (_player is null || _ai is null || !table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false } cold) return;
        if (cold.LastingId.IsNone || !_residents.TryGetValue(cold.LastingId.Value, out var resident) || !resident.FromPlayer) return;

        int ownerIndex = TownOwnerIndex(world, resident.Town);
        if (!IsHumanFaction(world, ownerIndex) || cold.Faction != ownerIndex) return;
        var seat = SeatOf(world, source);

        if (MpBridge.CappedHeads(world, ownerIndex) >= MpBridge.MaxFactionSize(world, ownerIndex, _data))
        {
            PostFactionMessage(world, ownerIndex, "Your faction is at its maximum size.");
            return;
        }

        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        bool MayUseSquad(Squad s) => !s.Dead && !s.Independent && s.Faction == ownerIndex && s.Members.Count < maxSquad
            && seat.MayControl(s.Id);
        var active = world.Squads.Find(seat.Squad);
        var target = active is not null && MayUseSquad(active)
            ? active
            : MpBridge.LedSquads(world, ownerIndex).FirstOrDefault(MayUseSquad);
        if (target is null)
        {
            PostFactionMessage(world, ownerIndex, "All of your controllable squads are full.");
            return;
        }

        ulong id = cold.LastingId.Value;
        bool wasGuard = IsGuard(id);
        string homeSite = resident.Home;
        cold.Orders &= ~CharacterOrders.Passive;
        if (!MoveTo(world, character, target, preferredSeat: seat.Id))
        {
            PostFactionMessage(world, ownerIndex, $"{resident.Name} could not rejoin {target.Name}.");
            return;
        }

        if (wasGuard) HandInGuardUniform(world, cold, homeSite, resident.Town);
        PurgeDepartedResident(world, id, resident.Town, character, keepFactionCaptain: true);
        _dirty = true;
        string actor = source is not null ? ActorPrefix(world, source) : "";
        TownOf(resident.Town).Tell(world.GameHours, $"{actor}{resident.Name} rejoined {target.Name}");
        Log($"{resident.Town}: {resident.Name} reclaimed into player squad {target.Name} ({target.Id})");
    }

    #endregion

    #region The settler step

    /// <summary>
    /// One step of the settlers: find the groups again after a load, move each group on, bring new groups to open towns, and once a game day
    /// check the residents.
    /// </summary>
    void StepSettlers(World world)
    {
        if (_population is null) return;
        if (_reattach) Reattach(world);
        if (_bedHealingReloadPending) AdoptReloadedBedHealers(world, clearPending: true);
        if (_cityInnReloadPending) AdoptReloadedCityInnGuests(world, clearPending: true);
        ClearStrayRestOrders(world);

        foreach (var group in _groups.Values.ToList()) StepGroup(world, group);
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town))
            {
                Arrivals(world, town, state);
                StepCityPropertyShoppers(world, town, state);
                StepCityPropertyInnGuests(world, town, state);
                continue;
            }
            Arrivals(world, town, state);
            Visits(world, town, state);
            CaravanVisits(world, town, state);
        }
        StepCaravanTrade(world);
        EnsureBodyguardTargetLastingIds(world);
        PayOutsideIncome(world);
        StepPosts(world);
        StepMerchants(world);
        StepIncinerators(world);
        StepRunners(world);
        StepButchers(world);
        StepMedics(world);
        StepTownBedHealing(world);
        StepGuardPatrols(world);
        StepGuardArmory(world);
        StepJobUniforms(world);
        StepLife(world);
        StepErrands(world);
        StepLocalResidentLife(world);
        StepWorkerUnload(world);
        StepIdleLife(world);
        StepResidentCaptivity(world);
        if (world.Tick % (SettlerEvery * 30) == 0)
        {
            CheckHunger(world);
            KeepPackages(world);
        }

        int day = TownState.DayOf(world.GameHours);
        if (day != _checkedDay)
        {
            _checkedDay = day;
            CheckResidents(world);
            CheckGuards(world);
        }
    }

    /// <summary>
    /// Clears stray player <see cref="TaskType.Rest"/> orders from autonomous Fiefdom townspeople, town animals, and lent autonomous squads
    /// (for example after a multiplayer faction disconnect where the engine's away-rest order hits every living faction member, including
    /// non-controllable <see cref="Squad.Independent"/> squads that players cannot select to cancel, or on reload from <see cref="CharacterCold.SavedOrders"/>
    /// and <see cref="CharacterCold.SecondList"/>).
    /// </summary>
    void ClearStrayRestOrders(World world)
    {
        if (_residents.Count == 0 && _animals.Count == 0 && _lent.Count == 0) return;

        int cleared = 0;
        var table = world.Characters;
        foreach (ulong id in _residents.Keys)
            if (ClearStrayRestOrderFor(world, table, id)) cleared++;
        foreach (ulong id in _animals.Keys)
            if (ClearStrayRestOrderFor(world, table, id)) cleared++;
        foreach (int squadId in _lent.Keys)
        {
            if (world.Squads.Find(squadId) is not { Independent: true } squad) continue;
            foreach (var member in squad.Members)
                if (ClearStrayRestOrderForChar(world, table, member)) cleared++;
        }

        if (cleared > 0)
            Log($"cleared stray Rest order on {cleared} autonomous town character(s)");
    }

    static bool ClearStrayRestOrderFor(World world, CharacterTable table, ulong lastingId)
    {
        var c = world.LastingIds.Find(new LastingId(lastingId));
        return !c.IsNone && ClearStrayRestOrderForChar(world, table, c);
    }

    static bool ClearStrayRestOrderForChar(World world, CharacterTable table, CharacterId c)
    {
        if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) return false;
        if (table.Cold(slot) is not { } cold || cold.Medical is { Dead: true }) return false;

        bool hasQueueRest = cold.OrderQueue.Front is { Row: TaskType.Rest };
        bool hasSecondRest = HasSecondListRest(cold);
        bool hasSavedRest = HasSavedOrderRest(cold);
        bool runningRestOrder = table.Next[slot].Task == (byte)CharacterTask.Rest
            && cold.Running is { Row: TaskType.Rest, Source: TaskSource.Order };
        if (!hasQueueRest && !hasSecondRest && !hasSavedRest && !runningRestOrder) return false;

        if (world.Squads.Find(cold.SquadId) is not { Independent: true }) return false;

        bool stuckResting = runningRestOrder
            || ((hasQueueRest || hasSecondRest || hasSavedRest)
                && table.Next[slot].Task == (byte)CharacterTask.Rest
                && cold.InSomething != HeldState.Bed
                && cold.Ai?.SitClip is null
                && cold.Ai?.Behaviour != AiBehaviour.Sleep);
        if (stuckResting)
            TaskStart.End(world, slot, TaskEnd.Stopped);
        if (cold.OrderQueue.Front is { Row: TaskType.Rest })
            cold.OrderQueue.Clear();
        if (hasSecondRest)
            cold.SecondList.RemoveAll(static e => e.Row == TaskType.Rest);
        if (hasSavedRest)
            StripSavedRestOrders(cold);
        DecisionSystem.Request(cold);
        return true;
    }

    static bool HasSecondListRest(CharacterCold cold)
    {
        var list = cold.SecondList;
        for (int i = 0; i < list.Count; i++)
            if (list[i].Row == TaskType.Rest) return true;
        return false;
    }

    static bool HasSavedOrderRest(CharacterCold cold)
    {
        if (cold.SavedOrders is not { Count: > 0 } saved) return false;
        for (int i = 0; i < saved.Count; i++)
            if (saved[i].Row == TaskType.Rest) return true;
        return false;
    }

    static void StripSavedRestOrders(CharacterCold cold)
    {
        if (cold.SavedOrders is not { Count: > 0 } saved) return;
        List<Meitou.Simulation.Saving.SavedOrder>? kept = null;
        for (int i = 0; i < saved.Count; i++)
        {
            if (saved[i].Row == TaskType.Rest) continue;
            kept ??= new List<Meitou.Simulation.Saving.SavedOrder>(saved.Count - 1);
            kept.Add(saved[i]);
        }
        cold.SavedOrders = kept;
    }

    /// <summary>
    /// Finds every group's platoon by its tag, drops groups whose platoon is gone, and holds and sends the rest again (holds are not saved).
    /// </summary>
    void Reattach(World world)
    {
        _reattach = false;
        _platoons.Clear();
        foreach (var group in _groups.Values.ToList())
        {
            var p = world.Platoons.FindByTag(ModId, group.Tag);
            if (p is null && world.Platoons.FindByTag(group.Tag) is { } legacy)
            {
                // Migrate a platoon saved by an older Fiefdom build off the shared ModTag onto ModTags[ModId].
                legacy.ModTags[ModId] = group.Tag;
                legacy.ModTag = "";
                p = legacy;
            }
            if (p is null)
            {
                _groups.Remove(group.Serial);
                Log($"group {group.Serial} not found after the load; dropped");
                continue;
            }
            _platoons[group.Serial] = p.Id;
            if (group.Visiting && group.Shopped && !group.Trading && !double.IsNaN(group.ArrivedAt))
                _visitorShopDoneAt.TryAdd(group.Serial, group.ArrivedAt);
            PopulationSystem.HoldPlatoon(world, p.Id, true);
            if (FindTown(world, group.Town) is { } town)
                PopulationSystem.SendPlatoon(world, p.Id, group.Visiting ? Centre(town) : ArrivalPoint(world, town));
        }
    }

    /// <summary>
    /// Where a settler applicant group walks to apply: for an outpost its centre; for a City Property the first owned Residents home with free
    /// beds (or first owned building), so solo applicants walk right up to the player's property instead of the far side of an NPC city.
    /// </summary>
    Vector2 ArrivalPoint(World world, PlayerTown town)
    {
        if (!IsCityProperty(town)) return Centre(town);
        var homes = Homes(world, town);
        var freeHome = homes.FirstOrDefault(h => h.Free > 0) ?? homes.FirstOrDefault();
        if (freeHome is not null)
            return new Vector2(freeHome.Site.Position.X, freeHome.Site.Position.Z);
        var rt = EnsureCityPropertyRuntime(world);
        for (int i = 0; i < rt.OwnedHosts.Count; i++)
        {
            if (rt.OwnedHosts[i].TownNumber == town.Number)
                return new Vector2(rt.OwnedHosts[i].Pos.X, rt.OwnedHosts[i].Pos.Z);
        }
        return Centre(town);
    }

    /// <summary>
    /// The group's platoon in this world, or null when it is gone.
    /// </summary>
    Platoon? PlatoonOf(World world, SettlerGroup group) =>
        _platoons.TryGetValue(group.Serial, out int id) && world.Platoons.Find(id) is { } p
        && p.ModTags.TryGetValue(ModId, out string? tag) && tag == group.Tag ? p : null;

    /// <summary>
    /// A town's centre on the ground.
    /// </summary>
    static Vector2 Centre(PlayerTown town) => new(town.Position.X, town.Position.Z);

    /// <summary>
    /// Moves one group on: on its way, walks its leader in once it is in the world; at the town, the steward judges it, or it waits for the
    /// player's answer.
    /// </summary>
    void StepGroup(World world, SettlerGroup group)
    {
        if (group.Visiting)
        {
            StepVisit(world, group);
            return;
        }
        double now = world.GameHours;
        var state = TownOf(group.Town);
        if (FindTown(world, group.Town) is not { } town || !state.Open && !group.Accepted && group.Stage == GroupStage.Travelling)
        {
            Release(world, group, state, "turned back: the town is closed");
            return;
        }
        if (PlatoonOf(world, group) is not { Dead: false } p)
        {
            _groups.Remove(group.Serial);
            _platoons.Remove(group.Serial);
            state.NextArrival = double.NaN;
            state.Tell(now, "a group on its way never arrived");
            return;
        }

        var squad = p.State == PlatoonState.Loaded ? world.Squads.Find(p.SquadId) : null;
        if (p.State == PlatoonState.Loaded && squad is null && world.Tick % (SettlerEvery * 30) == 0)
            Log($"group {group.Serial}: platoon {p.Id} loaded but its squad {p.SquadId} is not found");
        if (!_seenStates.TryGetValue(group.Serial, out var seen) || seen != p.State)
        {
            _seenStates[group.Serial] = p.State;
            Log($"group {group.Serial}: platoon {p.Id} {p.State} at {p.Position.X:0} {p.Position.Y:0}, held {p.Held}, goal {p.ModGoal}");
        }
        if (group.Stage == GroupStage.Travelling)
        {
            if (now - group.Since > TravelHours)
            {
                Release(world, group, state, "gave up on the way");
                return;
            }
            if (squad is null || !Arrived(world, town, group, squad,
                    to: IsCityProperty(town) ? ArrivalPoint(world, town) : null,
                    reach: IsCityProperty(town) ? 220f : -1)) return;

            group.Stage = GroupStage.Waiting;
            group.ArrivedAt = now;
            if (StewardHere(world, town, state) is null && !group.Accepted && HasAllowedApplicant(world, state, p, squad))
                PostFactionMessage(world, town.Owner, IsCityProperty(town),
                    $"A worker at {town.Name} asks to stay. Answer them in the Town window.",
                    $"Settlers at {town.Name} ask to stay. Answer them in the Town window.");
        }

        if (squad is null)
        {
            if (!group.Accepted && now - group.ArrivedAt > WaitHours) Release(world, group, state, "waited a day for an answer and moved on");
            return;
        }
        Decide(world, town, state, group, p, squad);
        if (_groups.ContainsKey(group.Serial) && !group.Accepted && now - group.ArrivedAt > WaitHours)
            Release(world, group, state, "waited a day for an answer and moved on");
    }

    /// <summary>
    /// Whether the group's leader has reached the town (or, given <paramref name="to"/>, come within <paramref name="reach"/> of that point);
    /// walks it there when it is not walking already.
    /// </summary>
    bool Arrived(World world, PlayerTown town, SettlerGroup group, Squad squad, Vector2? to = null, float reach = -1)
    {
        if (LeaderSlot(world, squad) is not { } slot)
        {
            if (world.Tick % (SettlerEvery * 30) == 0) Log($"group {group.Serial}: no leader awake among {squad.Members.Count}");
            return false;
        }

        var centre = to ?? Centre(town);
        var at = world.Characters.Next[slot].Position;
        var area = to is null ? AskTownArea(world, at, town) : null;
        float d = Vector2.Distance(new Vector2(at.X, at.Z), centre);
        if (area != false && (area == true || d <= (reach > 0 ? reach : Math.Min(800, town.Radius)))) return true;
        if (OnOurWalk(world, slot)) return false;
        if (!_lastDistance.TryGetValue(group.Serial, out float last) || d < last - Progress)
        {
            _lastDistance[group.Serial] = d;
            group.Walks = 0;
        }
        if (group.Walks >= MaxWalks)
        {
            if (area != false && (area == true || d <= town.Radius)) return true;
            Release(world, group, TownOf(group.Town), "could not find a way to the town");
            return false;
        }

        var table = world.Characters;
        var cold = table.Cold(slot)!;
        if (!FreeToWalk(cold))
        {
            if (world.Tick % (SettlerEvery * 30) == 0)
                Log($"group {group.Serial}: leader {cold.Name} on {(CharacterTask)table.Next[slot].Task}, not free to walk (fight {cold.InCombat}, fleeing {cold.Fleeing}, carried {!cold.CarriedBy.IsNone})");
            return false;
        }

        var id = table.IdOf(slot);
        float walkY = to is null && area == false ? town.Position.Y : at.Y;
        var result = world.GiveOrder(id, TaskType.MoveCusOrdered, point: new Vector3(centre.X, walkY, centre.Y));
        _walking.Add(id);
        group.Walks++;
        Log($"group {group.Serial}: walk {group.Walks} from {at.X:0} {at.Y:0} {at.Z:0}, {d:0} from {town.Name}: {result}");
        return false;
    }

    /// <summary>
    /// Whether a leader may be ordered to walk: not fighting, fleeing, caged, carried, carrying someone or down. An order would pull it out of
    /// a fight, so the mod waits for the fight to end.
    /// </summary>
    static bool FreeToWalk(CharacterCold cold) =>
        !cold.InCombat && !cold.Fleeing && !cold.IsImprisoned && cold.CarriedBy.IsNone && cold.Carrying.IsNone
            && cold.Medical is not { Incapacitated: true };

    /// <summary>
    /// The slot of a squad's leader, or of its first member standing, when one is alive and awake.
    /// </summary>
    static int? LeaderSlot(World world, Squad squad)
    {
        var table = world.Characters;
        foreach (var id in squad.Members.Prepend(squad.Leader))
        {
            if (id.IsNone || !table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is { Medical.Incapacitated: false, DiedTick: < 0 }) return slot;
        }
        return null;
    }

    /// <summary>
    /// Whether the character still walks on the move order the mod gave it.
    /// </summary>
    bool OnOurWalk(World world, int slot) =>
        _walking.Contains(world.Characters.IdOf(slot)) && PlayerOrders.Holds(world, slot)
            && world.Characters.Cold(slot)!.OrderQueue.Front is { IsMove: true };

    /// <summary>
    /// Stops the character's walk when it is the mod's: the game's stop, which drops its orders, the next tick.
    /// </summary>
    void StopWalk(World world, int slot)
    {
        bool ours = OnOurWalk(world, slot);
        var id = world.Characters.IdOf(slot);
        _walking.Remove(id);
        if (ours) EnqueueOrderForChar(world, id, new StopCommand([id]) { Tick = world.Tick + 1 });
    }

    /// <summary>
    /// Whether a character is female in the game's appearance data (always false for single-sex races).
    /// </summary>
    static bool CharacterIsFemale(CharacterCold cold) => cold.Appearance?.Female == true;

    /// <summary>
    /// Whether <paramref name="cold"/> is kept out by the town's settler race-and-sex rules.
    /// </summary>
    static bool IsSettlerBlocked(TownState state, CharacterCold cold) =>
        state.HasAnyBlockedRace && cold.Race is { StringId: { } race }
        && SettlerData.MatchesRaceMask(race, CharacterIsFemale(cold), state.BlockedMaskOf(race));

    /// <summary>
    /// Splits applying members into those allowed by the town's settler rules and those kept out by race or sex.
    /// </summary>
    static (List<CharacterId> Allowed, List<CharacterId> Blocked) PartitionByRace(World world, TownState state, List<CharacterId> members)
    {
        if (!state.HasAnyBlockedRace) return (members, []);
        var allowed = new List<CharacterId>(members.Count);
        var blocked = new List<CharacterId>();
        var table = world.Characters;
        foreach (var id in members)
        {
            bool isBlocked = table.TryResolveNext(id, out int slot) && table.Cold(slot) is { } cold && IsSettlerBlocked(state, cold);
            if (isBlocked) blocked.Add(id);
            else allowed.Add(id);
        }
        return (allowed, blocked);
    }

    /// <summary>
    /// Whether the squad has at least one applying member allowed by the town's settler race-and-sex rules.
    /// </summary>
    bool HasAllowedApplicant(World world, TownState state, Platoon p, Squad squad)
    {
        var members = Applying(world, p, squad);
        if (members.Count == 0) return false;
        if (!state.HasAnyBlockedRace) return true;
        var (allowed, _) = PartitionByRace(world, state, members);
        return allowed.Count > 0;
    }

    /// <summary>
    /// Whether the town's steward (when present) has a personality that can bend or miss race rules.
    /// </summary>
    bool HasRuleBendingSteward(World world, PlayerTown town, TownState state)
    {
        if (StewardHere(world, town, state) is not { } steward) return false;
        if (world.Characters.Cold(steward) is not { } cold) return false;
        return Steward.IsRuleBender(PersonalityOf(world, steward, cold));
    }

    /// <summary>
    /// Decides on a group at the town: the player's acceptance, else the steward's verdict; with neither it keeps waiting.
    /// Supports partial admission of mixed-race squads (taking only allowed members and letting blocked members walk on) and quiet fast-retry
    /// when a mixed template rolls zero allowed members.
    /// </summary>
    void Decide(World world, PlayerTown town, TownState state, SettlerGroup group, Platoon p, Squad squad)
    {
        var members = Applying(world, p, squad);
        if (members.Count == 0)
        {
            Release(world, group, state, "had no one left to settle");
            return;
        }

        var (allowed, blocked) = PartitionByRace(world, state, members);
        if (group.Accepted)
        {
            var toAdmit = allowed.Count > 0 && blocked.Count > 0 ? allowed : members;
            var check = Assess(world, town, state, p, squad, toAdmit);
            if (check.HardRefusal is { } hard) Release(world, group, state, FiefdomText.Sub($"could not move in: {hard}"));
            else
            {
                string note = blocked.Count > 0 && allowed.Count > 0
                    ? FiefdomText.Sub($"taken in by you ({blocked.Count} kept out by your rules moved on)")
                    : "taken in by you";
                Admit(world, town, state, group, p, squad, toAdmit, note, 0, null, totalGroupSize: members.Count);
            }
            return;
        }

        if (StewardHere(world, town, state) is not { } steward)
        {
            // No steward: if a mixed template happened to roll zero allowed members, release quietly and retry soon instead of making the player wait.
            if (state.HasAnyBlockedRace && allowed.Count == 0)
                ReleaseQuiet(world, group, state, "had no one matching your settler rules; retrying soon", retryHours: 2);
            return;
        }
        if (!StewardMet(world, steward, group, squad)) return;

        var applicants = Assess(world, town, state, p, squad, members);
        var cold = world.Characters.Cold(steward)!;
        ulong stewardLid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
        ulong judgeRoll = Rng.Hash(world.Seed, (ulong)group.Serial, RollPurpose, 0x57E7);
        int personality = PersonalityOf(world, steward, cold);
        var verdict = Steward.Judge(personality, applicants, judgeRoll);
        if (FiefdomApi.DecisionHooks.Length > 0)
            verdict = DecideSettlerVerdict(world, state.Key, stewardLid, applicants, verdict);

        if (LeaderSlot(world, squad) is { } met)
        {
            var sp = world.Characters.Next[steward].Position;
            var lp = world.Characters.Next[met].Position;
            Log($"group {group.Serial}: judged by steward {cold.Name} from {Vector2.Distance(new Vector2(sp.X, sp.Z), new Vector2(lp.X, lp.Z)):0} away, {world.GameHours - group.ArrivedAt:0.00} h after it arrived");
        }

        if (verdict.Admit)
        {
            world.Bark(world.Characters.IdOf(steward), FiefdomText.T(verdict.Says));
            if (verdict.Bribe > 0)
                ReportOrHideCrime(world, town, state, stewardLid, cold.Name, world.Characters.Next[steward].Position, CrimeKind.Bribery, verdict.Bribe);
            string? violation = Steward.FormatRuleViolation(verdict, cold.Name, applicants.RuleBroken);
            Admit(world, town, state, group, p, squad, members, FiefdomText.Sub($"{verdict.Reason}, said {cold.Name}"), verdict.Bribe, steward,
                totalGroupSize: members.Count, ruleViolation: violation);
            return;
        }

        // Steward enforced the race rule on a mixed squad: re-judge just the allowed members so they can settle while blocked members move on.
        if (allowed.Count > 0 && blocked.Count > 0 && applicants.BlockedRaces.Count > 0)
        {
            var allowedApplicants = Assess(world, town, state, p, squad, allowed);
            ulong partialRoll = Rng.Hash(world.Seed, (ulong)group.Serial, RollPurpose, 0x57E8);
            var partialVerdict = Steward.Judge(personality, allowedApplicants, partialRoll);
            if (FiefdomApi.DecisionHooks.Length > 0)
                partialVerdict = DecideSettlerVerdict(world, state.Key, stewardLid, allowedApplicants, partialVerdict);
            world.Bark(world.Characters.IdOf(steward), FiefdomText.T(partialVerdict.Says));
            if (partialVerdict.Bribe > 0)
                ReportOrHideCrime(world, town, state, stewardLid, cold.Name, world.Characters.Next[steward].Position, CrimeKind.Bribery, partialVerdict.Bribe);
            if (partialVerdict.Admit)
            {
                string? violation = Steward.FormatRuleViolation(partialVerdict, cold.Name, allowedApplicants.RuleBroken);
                Admit(world, town, state, group, p, squad, allowed,
                    FiefdomText.Sub($"{partialVerdict.Reason}, said {cold.Name} ({blocked.Count} kept out by your rules turned away)"),
                    partialVerdict.Bribe, steward, totalGroupSize: members.Count, ruleViolation: violation);
            }
            else
            {
                Release(world, group, state, FiefdomText.Sub($"turned away by {cold.Name}: {partialVerdict.Reason}"));
                PostFactionMessage(world, town.Owner, $"{cold.Name} turned settlers away from {town.Name}: {partialVerdict.Reason}.");
            }
            return;
        }

        world.Bark(world.Characters.IdOf(steward), FiefdomText.T(verdict.Says));
        if (state.HasAnyBlockedRace && allowed.Count == 0 && applicants.BlockedRaces.Count > 0)
        {
            Release(world, group, state, FiefdomText.Sub($"turned away by {cold.Name}: {verdict.Reason}"));
            state.NextArrival = world.GameHours + 2;
            PostFactionMessage(world, town.Owner, $"{cold.Name} turned settlers away from {town.Name}: {verdict.Reason}.");
            return;
        }

        Release(world, group, state, FiefdomText.Sub($"turned away by {cold.Name}: {verdict.Reason}"));
        PostFactionMessage(world, town.Owner, $"{cold.Name} turned settlers away from {town.Name}: {verdict.Reason}.");
    }

    /// <summary>
    /// The group's members who would move in: alive, of the group's own faction (not its slaves or prisoners), not caged, not refused by another
    /// mod's resident filter.
    /// </summary>
    List<CharacterId> Applying(World world, Platoon p, Squad squad)
    {
        var table = world.Characters;
        var list = new List<CharacterId>();
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is { DiedTick: < 0, IsImprisoned: false } cold && cold.Faction == p.Faction && PersonAllowed(world, cold)) list.Add(id);
        }
        return list;
    }

    /// <summary>
    /// The group as the steward or the player judges it, against the town's beds, cap, rules and residents.
    /// </summary>
    Applicants Assess(World world, PlayerTown town, TownState state, Platoon p, Squad squad, List<CharacterId> members)
    {
        var table = world.Characters;
        var homes = Homes(world, town);
        int free = homes.Sum(h => h.Free);
        int room = state.Cap - ResidentsOf(state.Key);
        var harms = RegionOf(town)?.Harms ?? new HashSet<WeatherAffecting>();
        var blocked = new SortedSet<string>(StringComparer.Ordinal);
        var harmed = new SortedSet<string>(StringComparer.Ordinal);
        bool armed = false;
        int bedsNeeded = 0;
        foreach (var id in members)
        {
            table.TryResolveNext(id, out int slot);
            var cold = table.Cold(slot)!;
            if (!IsRobot(cold)) bedsNeeded++;
            if (cold.Race is { } race)
            {
                var blockedMask = state.BlockedMaskOf(race.StringId);
                if (SettlerData.MatchesRaceMask(race.StringId, CharacterIsFemale(cold), blockedMask))
                    blocked.Add(SettlerData.RaceSexLabel(race.StringId, blockedMask));
                if (!state.AllowHarmed)
                    foreach (var kind in harms)
                        if (!race.ImmuneTo(kind) && WeatherSystem.Protection(cold, kind) < 1) harmed.Add(SettlerData.NameOf(kind));
            }
            if (cold.Fighter is { Unarmed: false }) armed = true;
        }

        long purse = squad.Money;
        return new Applicants(members.Count, free, room, [.. blocked], [.. harmed], purse / members.Count, armed, BringsTrade(world, state, members),
            purse, bedsNeeded, homes.Count > 0 || bedsNeeded == 0);
    }

    /// <summary>
    /// Whether one of the group is better at a trade than every resident of the town (true while it has none).
    /// </summary>
    bool BringsTrade(World world, TownState state, List<CharacterId> members)
    {
        var table = world.Characters;
        var best = new float[Steward.Trades.Length];
        bool any = false;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) continue;
            if (!table.TryResolveNext(c, out int slot) || table.Cold(slot)?.Stats is not { } stats) continue;
            any = true;
            for (int i = 0; i < best.Length; i++) best[i] = Math.Max(best[i], stats[Steward.Trades[i]]);
        }
        if (!any) return true;

        foreach (var id in members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot)?.Stats is not { } stats) continue;
            for (int i = 0; i < best.Length; i++)
                if (stats[Steward.Trades[i]] > best[i]) return true;
        }
        return false;
    }

    /// <summary>
    /// Moves the group's members into the town's homes (a squad per home, made when the home has none), shares the group's money among them,
    /// lets the rest of the group go, and writes the news.
    /// </summary>
    void Admit(World world, PlayerTown town, TownState state, SettlerGroup group, Platoon p, Squad squad, List<CharacterId> members, string reason,
        long bribe, int? steward, int totalGroupSize = 0, string? ruleViolation = null)
    {
        double now = world.GameHours;
        var table = world.Characters;
        if (LeaderSlot(world, squad) is { } leader) StopWalk(world, leader);

        long purse = Math.Max(0, squad.Money - bribe);
        if (bribe > 0 && steward is { } s && world.Squads.Find(table.Cold(s)!.SquadId) is { OwnPurse: true } stewardSquad) stewardSquad.Money += bribe;

        var homes = Homes(world, town);
        var names = new List<string>();
        var races = new SortedSet<string>(StringComparer.Ordinal);
        var usedNames = CollectUsedCharacterNames(world, members);
        int shareDivisor = Math.Max(members.Count, totalGroupSize);
        long share = shareDivisor > 0 ? purse / shareDivisor : 0;
        foreach (var id in members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;
            bool robot = IsRobot(cold);
            Home? home = null;
            Squad? homeSquad;
            if (robot)
            {
                homeSquad = RobotHomeSquad(world, town, state.Key);
            }
            else
            {
                home = homes.FirstOrDefault(h => h.Free > 0);
                homeSquad = home is null ? null : HomeSquad(world, town, home);
            }
            if (homeSquad is null) break;
            int originFaction = cold.Faction >= 0 ? cold.Faction : p.Faction;
            StopWalk(world, slot);
            if (!MpBridge.JoinPlayerSquad(world, _population!, _data, id, homeSquad))
            {
                Log($"{town.Name}: {cold.Name} could not join home squad {homeSquad.Id} ({homeSquad.Members.Count}/{MpBridge.MaxSquadSize(world, _data)}, uncounted={homeSquad.Uncounted}, heads={MpBridge.CappedHeads(world, homeSquad.Faction)}/{MpBridge.MaxFactionSize(world, homeSquad.Faction, _data)})");
                continue;
            }
            GiveOwnName(world, id, cold, originFaction, usedNames);
            if (!string.IsNullOrWhiteSpace(cold.Name)) usedNames.Add(cold.Name);
            CapSettlerCombatStats(world, id, cold, state);
            ApplyGenerousWageSkills(world, state, id, cold);

            if (home is not null)
            {
                home.Members++;
                home.BedUsers++;
            }
            homeSquad.Money += share;
            purse -= share;
            names.Add(cold.Name);
            if (cold.Race is { } race) races.Add(SettlerData.RaceName(race.StringId));
            ulong admittedLid = world.LastingIds.GetOrGive(id).Value;
            _residents[admittedLid] = new Resident(state.Key, robot ? "" : home!.Site.Id, now, cold.Name);
            EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, state.Key, town.Name, actorLastingId: admittedLid, detail: cold.Name);
        }
        squad.Money = purse;

        if (names.Count > 0)
        {
            RebuildBedFilter();
            _dirty = true;
        }
        Let(world, p);
        _groups.Remove(group.Serial);
        _platoons.Remove(group.Serial);
        state.NextArrival = double.NaN;
        string who = names.Count == 1 ? names[0] : FiefdomText.Sub($"{names.Count} settlers");
        if (names.Count == 0)
        {
            state.Tell(now, "a group was accepted but no one could move in");
        }
        else if (ruleViolation is not null)
        {
            state.Tell(now, $"{ruleViolation} {who} ({string.Join(", ", races)}) moved in.");
            PostFactionMessage(world, town.Owner, $"{ruleViolation} {who} ({string.Join(", ", races)}) moved into {town.Name}.");
        }
        else
        {
            state.Tell(now, $"{who} ({string.Join(", ", races)}) moved in: {reason}");
            if (steward is not null)
                PostFactionMessage(world, town.Owner, $"{who} ({string.Join(", ", races)}) moved into {town.Name}: {reason}. The Town window's news has the details.");
        }
        Log($"{town.Name}: {names.Count} moved in ({string.Join(", ", names)}): {FiefdomText.Plain(reason)}");
    }

    Func<string?, string?, bool, ulong, HashSet<string>, bool, string?>? _dynamicNameGenerator;
    Func<bool>? _dynamicNamesEnabled;
    object? _dynamicNamesSystem;
    static readonly string[] s_slaveNameModifiers = ["slave"];
    bool _dnChecked;

    /// <summary>
    /// Connects Fiefdom's optional bridge to Dynamic Names (<c>dynamic-names</c>) from <see cref="World.Systems"/> so it works regardless of
    /// mod load order (whether Dynamic Names loads before or after Fiefdom). Newly admitted settlers and newly enslaved unnamed captives receive
    /// a culture- and faction-aware name with duplicate avoidance when Dynamic Names is enabled.
    /// </summary>
    void ConnectDynamicNamesFromWorld(World world)
    {
        _dnChecked = true;
        try
        {
            object? dnSystem = null;
            foreach (var sys in world.Systems)
            {
                if (string.Equals(sys.GetType().FullName, "DynamicNames.DynamicNamesSystem", StringComparison.Ordinal))
                {
                    dnSystem = sys;
                    break;
                }
            }
            if (dnSystem is null)
            {
                ClearDynamicNamesBridge();
                return;
            }
            if (ReferenceEquals(dnSystem, _dynamicNamesSystem) && _dynamicNameGenerator is not null)
                return;

            var asm = dnSystem.GetType().Assembly;
            object? registry = null;
            object? dnSettings = null;
            HashSet<string>? dnUsedNames = null;
            foreach (var f in dnSystem.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
            {
                if (registry is null && string.Equals(f.FieldType.FullName, "DynamicNames.NameRegistry", StringComparison.Ordinal))
                    registry = f.GetValue(dnSystem);
                else if (dnSettings is null && string.Equals(f.FieldType.FullName, "DynamicNames.DynamicNamesSettings", StringComparison.Ordinal))
                    dnSettings = f.GetValue(dnSystem);
                else if (dnUsedNames is null && f.FieldType == typeof(HashSet<string>) && string.Equals(f.Name, "_usedNames", StringComparison.Ordinal))
                    dnUsedNames = f.GetValue(dnSystem) as HashSet<string>;
            }
            if (registry is null)
            {
                Log("Dynamic Names system found, but NameRegistry field was not found");
                ClearDynamicNamesBridge();
                return;
            }
            var enabledProp = dnSettings?.GetType().GetProperty("Enabled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var autoSlaveProp = dnSettings?.GetType().GetProperty("AutoSlaveModifier", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            var regType = registry.GetType();
            var countProp = regType.GetProperty("CultureCount", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var resolveMethod = regType.GetMethod("ResolveSpawn", [typeof(string), typeof(string), typeof(IReadOnlyList<string>)]);
            var prepareMethod = regType.GetMethod("PrepareCulture", [typeof(string), typeof(IReadOnlyList<string>)]);
            var genderType = asm.GetType("DynamicNames.NameGender");
            var rngType = asm.GetType("DynamicNames.SplitMix64");
            var genType = asm.GetType("DynamicNames.NameGenerator");
            if (countProp is null || resolveMethod is null || prepareMethod is null || genderType is null || rngType is null || genType is null)
            {
                Log($"Dynamic Names bridge incomplete (part 1): count={countProp is not null}, resolve={resolveMethod is not null}, prepare={prepareMethod is not null}, gender={genderType is not null}, rng={rngType is not null}, gen={genType is not null}");
                ClearDynamicNamesBridge();
                return;
            }

            var routeType = resolveMethod.ReturnType;
            var cultureIdProp = routeType.GetProperty("CultureId");
            var modifiersProp = routeType.GetProperty("Modifiers");
            var rngCtor = rngType.GetConstructor([typeof(ulong)]);
            var genMethod = genType.GetMethod("Generate", [regType, prepareMethod.ReturnType, genderType, rngType.MakeByRefType(), typeof(HashSet<string>)]);
            if (cultureIdProp is null || modifiersProp is null || rngCtor is null || genMethod is null)
            {
                Log($"Dynamic Names bridge incomplete (part 2): cid={cultureIdProp is not null}, mods={modifiersProp is not null}, ctor={rngCtor is not null}, gen={genMethod is not null}");
                ClearDynamicNamesBridge();
                return;
            }

            object femaleVal = Enum.Parse(genderType, "Female");
            object maleVal = Enum.Parse(genderType, "Male");

            _dynamicNamesEnabled = () =>
            {
                try
                {
                    return (dnSettings is null || enabledProp?.GetValue(dnSettings) is not false)
                        && countProp.GetValue(registry) is int c && c > 0;
                }
                catch { return false; }
            };

            _dynamicNameGenerator = (raceName, factionName, female, seed, usedNames, asSlave) =>
            {
                try
                {
                    if (dnSettings is not null && enabledProp?.GetValue(dnSettings) is false) return null;
                    if (countProp.GetValue(registry) is not int c || c <= 0) return null;
                    IReadOnlyList<string>? extraMods = asSlave && (dnSettings is null || autoSlaveProp?.GetValue(dnSettings) is not false)
                        ? s_slaveNameModifiers
                        : null;
                    var route = resolveMethod.Invoke(registry, [raceName, factionName, extraMods]);
                    if (route is null) return null;
                    if (cultureIdProp.GetValue(route) is not string cultureId || modifiersProp.GetValue(route) is not IReadOnlyList<string> mods)
                        return null;
                    var culture = prepareMethod.Invoke(registry, [cultureId, mods]);
                    if (culture is null) return null;

                    object gender = female ? femaleVal : maleVal;
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        ulong s = seed ^ ((ulong)attempt * 0x9E3779B97F4A7C15UL);
                        var args = new object?[] { registry, culture, gender, rngCtor.Invoke([s]), usedNames };
                        var generated = genMethod.Invoke(null, args);
                        if (generated is null) return null;
                        var gt = generated.GetType();
                        bool hasTitle = gt.GetProperty("HasTitle")?.GetValue(generated) is true;
                        string? picked = (hasTitle ? gt.GetProperty("BaseName") : gt.GetProperty("Display"))?.GetValue(generated) as string;
                        if (!string.IsNullOrWhiteSpace(picked) && !usedNames.Contains(picked))
                        {
                            dnUsedNames?.Add(picked);
                            return picked;
                        }
                    }
                    return null;
                }
                catch
                {
                    return null;
                }
            };
            _dynamicNamesSystem = dnSystem;
            Log("connected optional naming bridge to Dynamic Names");
        }
        catch (Exception ex)
        {
            Log($"could not connect to Dynamic Names ({ex.Message}); using built-in settler names");
            ClearDynamicNamesBridge();
        }
    }

    void ClearDynamicNamesBridge()
    {
        _dynamicNameGenerator = null;
        _dynamicNamesEnabled = null;
        _dynamicNamesSystem = null;
    }

    /// <summary>
    /// Collects all currently used living character names (excluding the incoming <paramref name="incoming"/> group so already-named settlers
    /// only collide against existing people and earlier members of their own group).
    /// </summary>
    HashSet<string> CollectUsedCharacterNames(World world, List<CharacterId> incoming)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incomingSlots = new HashSet<int>();
        var table = world.Characters;
        foreach (var cid in incoming)
            if (table.TryResolveNext(cid, out int s)) incomingSlots.Add(s);

        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (incomingSlots.Contains(slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is { Name.Length: > 0 } cold) used.Add(cold.Name);
        }
        foreach (var r in _residents.Values)
            if (!string.IsNullOrWhiteSpace(r.Name)) used.Add(r.Name);
        foreach (var s in _slaves.Values)
            if (!string.IsNullOrWhiteSpace(s.Name)) used.Add(s.Name);
        return used;
    }

    /// <summary>
    /// A settler the game made without a name of their own (named after their record, as "Shek Fighter"), or a non-unique settler whose name
    /// collides with someone already living in the world or admitted right beside them, takes a personal name avoiding <paramref name="usedNames"/>.
    /// Uses Dynamic Names when installed, else the game's own name lists, rolled deterministically from the world seed and lasting id.
    /// </summary>
    void GiveOwnName(World world, CharacterId id, CharacterCold cold, int originFaction, HashSet<string> usedNames)
    {
        if (!_dnChecked) ConnectDynamicNamesFromWorld(world);
        var record = _data.Db.Find(cold.RecordId);
        if (record is not null && record.GetBool("unique")) return;

        bool unnamed = record is not null && !record.GetBool("named") && cold.Name == record.Name;
        bool duplicate = !string.IsNullOrWhiteSpace(cold.Name) && usedNames.Contains(cold.Name);
        if (!unnamed && !duplicate) return;

        ulong lid = world.LastingIds.GetOrGive(id).Value;
        ulong baseRoll = Rng.Hash(world.Seed, lid, RollPurpose, 0x4A3E);
        bool female = cold.Appearance?.Female ?? false;

        string? raceName = cold.Race?.Name;
        string? factionName = (uint)originFaction < (uint)_data.Factions.Count ? _data.Factions[originFaction].Name : null;
        if (FiefdomApi.TryGenerateSettlerName(raceName, factionName, female, baseRoll, usedNames) is { Length: > 0 } apiName)
        {
            cold.Name = apiName;
            return;
        }
        if (_dynamicNameGenerator is { } dynGen)
        {
            if (dynGen(raceName, factionName, female, baseRoll, usedNames, false) is { Length: > 0 } dynName)
            {
                cold.Name = dynName;
                return;
            }
        }

        if (_population!.Data.Appearances is not { } source) return;
        string? fallback = null;
        for (int attempt = 0; attempt < 32; attempt++)
        {
            ulong roll = attempt == 0 ? baseRoll : Rng.Hash(world.Seed, lid, RollPurpose, 0x4A3Eu + (ulong)attempt * 0x9E3779B97F4A7C15UL);
            if (source.RandomName(female, roll) is not { Length: > 0 } name) continue;
            fallback ??= name;
            if (!usedNames.Contains(name))
            {
                cold.Name = name;
                return;
            }
        }
        if (fallback is not null && unnamed) cold.Name = fallback;
    }

    /// <summary>
    /// When Dynamic Names (or an external name generator) is installed and enabled, assigns a unique, culture- and faction-aware personal name to
    /// an unnamed non-unique humanoid captive upon enslavement (applying Dynamic Names' slave modifier when its AutoSlaveModifier setting is on).
    /// Leaves already-named characters, uniques, animals, and worlds without Dynamic Names enabled untouched.
    /// </summary>
    string? GiveSlaveDynamicName(World world, CharacterId id, CharacterCold cold)
    {
        if (!_dnChecked) ConnectDynamicNamesFromWorld(world);
        bool dnReady = _dynamicNameGenerator is not null && (_dynamicNamesEnabled?.Invoke() ?? true);
        if (!dnReady && !FiefdomApi.HasNameGenerators) return null;
        if (SquadRegistry.IsAnimal(cold)) return null;
        if (cold.Race?.StringId is { } raceId && SettlerData.AnimalRaces.Contains(raceId)) return null;

        var record = _data.Db.Find(cold.RecordId);
        if (record is not null && record.GetBool("unique")) return null;

        bool unnamed = string.IsNullOrWhiteSpace(cold.Name)
            || (record is not null && !record.GetBool("named") && string.Equals(cold.Name, record.Name, StringComparison.Ordinal));
        if (!unnamed) return null;

        var usedNames = CollectUsedCharacterNames(world, [id]);
        ulong lid = world.LastingIds.GetOrGive(id).Value;
        ulong baseRoll = Rng.Hash(world.Seed, lid, RollPurpose, 0x51A7u);
        bool female = cold.Appearance?.Female ?? false;
        string? raceName = cold.Race?.Name;
        string? factionName = (uint)cold.Faction < (uint)_data.Factions.Count ? _data.Factions[cold.Faction].Name : null;

        string? generated = FiefdomApi.TryGenerateSettlerName(raceName, factionName, female, baseRoll, usedNames);
        if (string.IsNullOrEmpty(generated) && dnReady && _dynamicNameGenerator is { } dynGen)
            generated = dynGen(raceName, factionName, female, baseRoll, usedNames, true);
        if (string.IsNullOrWhiteSpace(generated)) return null;

        string previous = cold.Name;
        cold.Name = generated;
        return previous;
    }

    static readonly Meitou.Data.Gameplay.Bodies.StatsEnumerated[] SettlerCombatStats =
    [
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Strength,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Dexterity,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Toughness,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Perception,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.MeleeAttack,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.MeleeDefence,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Dodge,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.MartialArts,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Katanas,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Sabres,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Hackers,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.HeavyWeapons,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Blunt,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Polearms,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Crossbows,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.FriendlyFire,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Turrets,
    ];

    /// <summary>
    /// Trims a newly arriving wandering settler's combat stats down to <see cref="FiefdomSettings.SettlerCombatStatCap"/> (with a small deterministic
    /// spread of 0 to 4 points below the cap) when the cap is enabled. Leaves stats at or below the cap and all civilian work skills untouched.
    /// </summary>
    static void CapSettlerCombatStats(World world, CharacterId id, CharacterCold cold, TownState? state = null)
    {
        int cap = EffectiveSettlerCombatCap(state);
        if (cap <= 0 || cold.Stats is not { } stats) return;

        ulong lid = world.LastingIds.GetOrGive(id).Value;
        int maxSpread = Math.Min(4, Math.Max(0, cap - 1));
        int trimmed = 0;
        foreach (var stat in SettlerCombatStats)
        {
            if (stats.Stored(stat) <= cap) continue;
            ulong roll = Rng.Hash(world.Seed, lid, RollPurpose, 0x57A7u + (ulong)stat);
            int spread = maxSpread > 0 ? Rng.Int(roll, maxSpread + 1) : 0;
            stats[stat] = cap - spread;
            trimmed++;
        }
        if (trimmed > 0)
            Log($"settler {cold.Name}: trimmed {trimmed} combat stat(s) to cap {cap}");
    }

    /// <summary>
    /// For the testing rows: lets go a group of the town still on its way (it goes back to wandering), so the row's new group, made close by,
    /// is not held up behind one kilometres out.
    /// </summary>
    void ReplaceTravelling(World world, TownState state, bool visiting)
    {
        foreach (var group in _groups.Values.Where(g => g.Town == state.Key && g.Visiting == visiting && !g.Trading && g.Stage == GroupStage.Travelling).ToList())
            Release(world, group, state, "was sent on its way for a test");
    }

    /// <summary>
    /// Lets the group go on its way: its platoon is the population's again, as any wandering group.
    /// </summary>
    void Release(World world, SettlerGroup group, TownState state, string reason)
    {
        if (PlatoonOf(world, group) is { } p)
        {
            if (p.State == PlatoonState.Loaded && world.Squads.Find(p.SquadId) is { } squad)
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            Let(world, p);
        }
        _groups.Remove(group.Serial);
        _platoons.Remove(group.Serial);
        if (!group.Visiting) state.NextArrival = double.NaN;
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        state.Tell(world.GameHours, group.Visiting, $"visitors ({name}) {reason}", $"a group ({name}) {reason}");
        Log($"group {group.Serial} ({name}) {FiefdomText.Plain(reason)}");
    }

    /// <summary>
    /// Lets a group go quietly (log only, no town news spam) and schedules a fast retry in <paramref name="retryHours"/> game hours.
    /// </summary>
    void ReleaseQuiet(World world, SettlerGroup group, TownState state, string reason, double retryHours)
    {
        if (PlatoonOf(world, group) is { } p)
        {
            if (p.State == PlatoonState.Loaded && world.Squads.Find(p.SquadId) is { } squad)
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            Let(world, p);
        }
        _groups.Remove(group.Serial);
        _platoons.Remove(group.Serial);
        if (!group.Visiting) state.NextArrival = world.GameHours + retryHours;
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        Log($"group {group.Serial} ({name}) {FiefdomText.Plain(reason)}");
    }

    /// <summary>
    /// Gives a platoon back to the population: no hold, no tag, no longer the mod's spawn (kept or despawned as any wandering group).
    /// </summary>
    static void Let(World world, Platoon p)
    {
        PopulationSystem.HoldPlatoon(world, p.Id, false);
        p.ModSpawned = false;
        p.ModTags.Remove(ModId);
        if (p.ModTag.StartsWith(ModId + ":group:", StringComparison.Ordinal)) p.ModTag = "";
    }

    #endregion

    #region Arrivals

    /// <summary>
    /// Brings a group to an open town via periodic chance rolls driven by town pull, pace, and resident count (instead of a rigid multi-day
    /// countdown): brand-new towns with 0 residents check every 1.5 game hours with a high chance so the first settlers arrive quickly, towns
    /// with 1 to 2 residents get a starter boost, and larger towns roll every 4 game hours with a soft pity ramp so dry spells never drag on.
    /// </summary>
    void Arrivals(World world, PlayerTown town, TownState state)
    {
        double now = world.GameHours;
        if (!state.Open || _groups.Values.Any(g => g.Town == state.Key && !g.Visiting)) return;

        var homes = Homes(world, town);
        int free = homes.Count > 0 ? homes.Sum(h => h.Free) : 0;
        int residents = ResidentsOf(state.Key);
        int room = state.Cap - residents;
        if (room <= 0) return;
        if (Candidates(world, town, state, free, room).Count == 0)
        {
            state.NextArrival = double.NaN;
            _settlerMisses.Remove(state.Key);
            return;
        }

        var (pull, _) = Pull(world, town, state);
        if (pull < NoArrivalsBelow)
        {
            state.NextArrival = double.NaN;
            _settlerMisses.Remove(state.Key);
            return;
        }

        bool isCity = IsCityProperty(town);
        double rollStep = residents == 0 ? EmptyTownRollHours : SettlerRollHours;
        if (double.IsNaN(state.NextArrival) || state.NextArrival > now + rollStep)
        {
            // Schedule the next periodic check (and clamp legacy multi-day timers from older saves down to one check interval).
            state.NextArrival = now + rollStep;
            return;
        }
        if (now < state.NextArrival) return;

        bool hurry = _hurry.Contains(state.Key);
        if (!hurry)
        {
            double waitFactor = FiefdomApi.DecisionHooks.Length > 0 ? DecideSettlerWait(world, state.Key) / 100.0 : 1.0;
            double expected = ExpectedSettlerHours(pull, state.Pace, residents, isCity) * waitFactor;
            int misses = _settlerMisses.GetValueOrDefault(state.Key);
            double baseChance = Math.Clamp(rollStep / Math.Max(expected, rollStep), 0.05, 0.90);
            double chance = residents == 0
                ? (misses >= 1 ? 1.0 : Math.Max(baseChance, isCity ? 0.45 : 0.60))
                : Math.Min(1.0, baseChance + misses * (isCity ? 0.08 : 0.12));

            ulong roll = Rng.Hash(world.Seed, ((ulong)(uint)town.Number << 32) | (ulong)(uint)(_serial + 1), RollPurpose,
                0x5E71UL ^ (ulong)(long)Math.Floor(now / rollStep) ^ ((ulong)(uint)misses << 48));
            if (Rng.Float(roll) >= chance)
            {
                _settlerMisses[state.Key] = misses + 1;
                state.NextArrival = now + rollStep;
                return;
            }
        }

        if (Bring(world, town, state, free, room))
        {
            _settlerMisses[state.Key] = 0;
            state.NextArrival = double.NaN;
        }
        else
        {
            state.NextArrival = now + rollStep;
        }
    }

    /// <summary>
    /// Average game hours between settler groups at a given pull, pace, and current resident count. Uses a gentle pull curve so low-pull starter
    /// towns are not punished with multi-week waits, plus a strong starter boost for towns with 0 to 2 residents. City Properties pace solo
    /// applicants gentler so they draw occasional lone walk-ins rather than steady waves.
    /// </summary>
    internal static double ExpectedSettlerHours(int pull, ArrivalPace pace, int residents, bool isCity = false)
    {
        double baseHours = Math.Max(6, FiefdomSettings.Current.SettlerHours);
        double pullFactor = 0.5 + 0.5 * Math.Clamp(pull, NoArrivalsBelow, 100) / 100.0;
        double paceMult = pace switch { ArrivalPace.Slow => 2.0, ArrivalPace.Fast => 0.5, _ => 1.0 };
        double popFactor = isCity
            ? (residents == 0 ? 0.25 : residents < 3 ? 0.65 : 1.6)
            : (residents == 0 ? 0.12 : residents < 3 ? 0.45 : 1.0);
        return baseHours / pullFactor * paceMult * popFactor;
    }


    /// <summary>
    /// The region a town stands in.
    /// </summary>
    SettlerRegion? RegionOf(PlayerTown town) =>
        _data.BiomeGroupAt(Centre(town)) is { } id && SettlerData.Regions.TryGetValue(id, out var region) ? region : null;

    /// <summary>
    /// The region name at world position <paramref name="pos"/>, or empty when outside known biome groups.
    /// </summary>
    string RegionNameAt(Vector3 pos) =>
        _data.BiomeGroupAt(new Vector2(pos.X, pos.Z)) is { } id && SettlerData.Regions.TryGetValue(id, out var region) ? region.Name : "";

    /// <summary>
    /// Cached region adjacency graph built once per world from the biome map (8-connected bordering BIOME_GROUP ids, sorted ordinally).
    /// </summary>
    Dictionary<string, List<string>>? _regionNeighbors;

    /// <summary>
    /// Cached worldwide BFS hop-distance tiers per origin region id: 0 = local, 1 = directly bordering, 2 = two hops, 3 = rest of the world.
    /// </summary>
    readonly Dictionary<string, List<SettlerTemplate>[]> _tieredTemplates = new(StringComparer.Ordinal);

    /// <summary>
    /// Relative draw shares for the four distance tiers: local (70), bordering (20), nearby two hops (7), and rest of the world (3).
    /// </summary>
    static readonly int[] DistanceTierShares = [70, 20, 7, 3];

    /// <summary>
    /// Returns the deterministic bordering BIOME_GROUP ids for <paramref name="regionId"/> (8-connected cells on the biome map).
    /// </summary>
    IReadOnlyList<string> DirectNeighborRegionIds(string regionId)
    {
        if (_regionNeighbors is null)
        {
            var map = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            int cells = WeatherAreas.Cells;
            float size = WeatherAreas.CellSize;
            var grid = new string?[cells, cells];
            for (int cz = 0; cz < cells; cz++)
            {
                float z = (cz - cells / 2 + 0.5f) * size;
                for (int cx = 0; cx < cells; cx++)
                {
                    float x = (cx - cells / 2 + 0.5f) * size;
                    grid[cx, cz] = _data.BiomeGroupAt(new Vector2(x, z));
                }
            }
            for (int cz = 0; cz < cells; cz++)
            {
                for (int cx = 0; cx < cells; cx++)
                {
                    if (grid[cx, cz] is not { } a) continue;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nz = cz + dz;
                        if ((uint)nz >= (uint)cells) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            int nx = cx + dx;
                            if ((uint)nx >= (uint)cells) continue;
                            if (grid[nx, nz] is { } b && b != a)
                            {
                                if (!map.TryGetValue(a, out var set)) map[a] = set = new SortedSet<string>(StringComparer.Ordinal);
                                set.Add(b);
                            }
                        }
                    }
                }
            }
            _regionNeighbors = new Dictionary<string, List<string>>(map.Count, StringComparer.Ordinal);
            foreach (var (k, v) in map) _regionNeighbors[k] = [.. v];
        }
        return _regionNeighbors.TryGetValue(regionId, out var list) ? list : [];
    }

    /// <summary>
    /// Deduplicated settler templates from a set of neighboring region ids (keeping the highest weight per template id, ordered deterministically).
    /// </summary>
    static List<SettlerTemplate> TemplatesFromRegions(IEnumerable<string> regionIds)
    {
        var byId = new SortedDictionary<string, SettlerTemplate>(StringComparer.Ordinal);
        foreach (string rid in regionIds)
        {
            if (!SettlerData.Regions.TryGetValue(rid, out var r)) continue;
            foreach (var t in r.Templates)
            {
                if (!byId.TryGetValue(t.TemplateId, out var existing) || t.Weight > existing.Weight)
                    byId[t.TemplateId] = t;
            }
        }
        return [.. byId.Values];
    }

    /// <summary>
    /// Region ids in ring <paramref name="ring"/> around <paramref name="regionId"/> (1: directly bordering regions; 2: regions bordering ring 1,
    /// excluding <paramref name="regionId"/> and ring 1).
    /// </summary>
    List<string> NeighborRingIds(string regionId, int ring)
    {
        var ring1 = DirectNeighborRegionIds(regionId);
        if (ring == 1) return [.. ring1];
        if (ring != 2 || ring1.Count == 0) return [];
        var seen = new HashSet<string>(ring1, StringComparer.Ordinal) { regionId };
        var ring2 = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string n1 in ring1)
            foreach (string n2 in DirectNeighborRegionIds(n1))
                if (!seen.Contains(n2)) ring2.Add(n2);
        return [.. ring2];
    }

    /// <summary>
    /// Worldwide settler templates partitioned into four distance tiers around <paramref name="originId"/> (0 = local, 1 = bordering,
    /// 2 = two hops, 3 = rest of the world). Each template id appears once, in its closest tier with its highest weight in that tier.
    /// </summary>
    List<SettlerTemplate>[] WorldwideTieredTemplates(string originId)
    {
        if (_tieredTemplates.TryGetValue(originId, out var cached)) return cached;

        var ring1 = NeighborRingIds(originId, 1);
        var ring2 = NeighborRingIds(originId, 2);
        var near = new HashSet<string>(StringComparer.Ordinal) { originId };
        near.UnionWith(ring1);
        near.UnionWith(ring2);

        var ring3 = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string rid in SettlerData.Regions.Keys)
            if (!near.Contains(rid)) ring3.Add(rid);

        IEnumerable<string>[] tierRegions = [[originId], ring1, ring2, ring3];
        var seenTemplates = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<SettlerTemplate>[4];
        for (int tier = 0; tier < 4; tier++)
        {
            var byId = new SortedDictionary<string, SettlerTemplate>(StringComparer.Ordinal);
            foreach (string rid in tierRegions[tier])
            {
                if (!SettlerData.Regions.TryGetValue(rid, out var r)) continue;
                foreach (var t in r.Templates)
                {
                    if (seenTemplates.Contains(t.TemplateId)) continue;
                    if (!byId.TryGetValue(t.TemplateId, out var existing) || t.Weight > existing.Weight)
                        byId[t.TemplateId] = t;
                }
            }
            result[tier] = [.. byId.Values];
            foreach (string tid in byId.Keys) seenTemplates.Add(tid);
        }

        _tieredTemplates[originId] = result;
        return result;
    }

    /// <summary>
    /// Qualifying settler or visitor templates partitioned into the four distance tiers around <paramref name="town"/>.
    /// </summary>
    List<(SettlerTemplate Template, int Faction)>[] TieredCandidates(World world, PlayerTown town, TownState state, int beds, int room, bool visiting)
    {
        var tiers = new List<(SettlerTemplate, int)>[4];
        for (int i = 0; i < 4; i++) tiers[i] = [];
        if (RegionOf(town) is not { } region || _aggro is null || _population is null) return tiers;

        var templates = WorldwideTieredTemplates(region.Id);
        for (int i = 0; i < 4; i++)
            FilterTemplates(town, state, region.Harms, templates[i], beds, room, visiting, tiers[i], dropped: null);
        return tiers;
    }

    /// <summary>
    /// The groups that may come now (worldwide across distance tiers for settlers and visitors; local region only for trader caravans): their
    /// world states pass, their faction is not hostile to the player now, not all their races are kept out, the town's weather would not hurt them
    /// (unless the player allows it), and the free beds hold the most they can number.
    /// </summary>
    List<(SettlerTemplate Template, int Faction)> Candidates(World world, PlayerTown town, TownState state, int beds, int room, bool visiting = false,
        bool trading = false)
    {
        var list = new List<(SettlerTemplate, int)>();
        if (RegionOf(town) is not { } region || _aggro is null || _population is null) return list;

        if (trading)
        {
            // A caravan left out is logged with why (caravans are asked for rarely, so the line costs nothing worth counting).
            var dropped = new List<string>();
            FilterTemplates(town, state, region.Harms, CaravansFor(town, region), beds, room, visiting, list, dropped);
            if (dropped.Count > 0) Log($"{town.Name}: caravans left out: {string.Join("; ", dropped)}");
            return list;
        }

        var tiers = TieredCandidates(world, town, state, beds, room, visiting);
        for (int i = 0; i < 4; i++) list.AddRange(tiers[i]);
        return list;
    }

    void FilterTemplates(PlayerTown town, TownState state, IReadOnlySet<WeatherAffecting> townHarms, IEnumerable<SettlerTemplate> source,
        int beds, int room, bool visiting, List<(SettlerTemplate Template, int Faction)> output, List<string>? dropped)
    {
        int player = town.Owner;
        bool soloOnly = !visiting && IsCityProperty(town);
        foreach (var t in source)
        {
            if (_data.Db.Find(t.TemplateId) is not { } record || !SquadFactory.IsTemplate(record))
            {
                dropped?.Add($"{t.Name}: not a squad template");
                continue;
            }
            var template = SquadTemplate.From(record);
            if (!template.WorldState.All(w => IWorldStates.Passes(_population!.States, _data.Db, w.Id, w.V0)))
            {
                dropped?.Add($"{t.Name}: world state");
                continue;
            }
            int faction = _data.SpawnFactionOf(template);
            if (faction < 0 || faction == player || _aggro!.Relations.IsHostile(faction, player) || _aggro.Relations.AtWar(faction, player))
            {
                dropped?.Add($"{t.Name}: faction {(faction < 0 ? "none" : _data.Factions[faction].Name)} hostile or none");
                continue;
            }
            // Bandit factions (the game's own faction type, the one it treats as lawless) send nobody, whatever their relation says: Skin Bandits,
            // Skeleton Bandits and Reavers start at 0 and are hostile by what they do. The hungry wanderers of the wastes are the exception.
            var data = _data.Factions[faction];
            if (data.FundamentalType == Meitou.Data.Gameplay.FundamentalType.Bandit && !DesperateIds.Contains(data.Id))
            {
                dropped?.Add($"{t.Name}: bandit faction");
                continue;
            }
            // A faction that dislikes the player either way (a starving bandit mob is not hostile by the game's line, but robs and fights, and
            // the guards go for it): visitors keep their own faction in town, so they are left out; settlers come as Drifters, people who have
            // left their old band to settle, or are left out when the game has no Drifters at peace with the player.
            if (_aggro.Relations.Get(faction, player) < 0 || _aggro.Relations.Get(player, faction) < 0)
            {
                if (visiting || DriftersFaction(player) is not { } drifters)
                {
                    dropped?.Add($"{t.Name}: {data.Name} unfriendly");
                    continue;
                }
                faction = drifters;
            }
            if (!visiting && t.Races.Count > 0 && t.Races.All(r => state.BlockedMaskOf(r) == SexMask.Both))
            {
                dropped?.Add($"{t.Name}: races kept out");
                continue;
            }
            if (!state.AllowHarmed && townHarms.Count > 0 && t.VulnerableTo.Overlaps(townHarms))
            {
                dropped?.Add($"{t.Name}: weather");
                continue;
            }
            int needed = soloOnly ? 1 : t.MaxSize;
            if (needed > room) continue;
            bool allRobots = t.Races.Count > 0 && t.Races.All(IsRobotRace);
            if (!visiting && !allRobots && needed > beds) continue;
            output.Add((t, faction));
        }
    }

    /// <summary>
    /// The game's Drifters faction, which settlers from a faction unfriendly to the player come as.
    /// </summary>
    const string DriftersId = "51707-rebirth.mod";

    /// <summary>
    /// The bandit factions whose people may still come to settle (as Drifters): Starving Bandits and Vagrants, hungry people more than raiders.
    /// </summary>
    static readonly HashSet<string> DesperateIds = new(StringComparer.Ordinal) { "1305-gamedata.base", "96156-rebirth.mod" };

    /// <summary>
    /// The Drifters' faction index, when the game has it and it is at peace with the player both ways; null otherwise.
    /// </summary>
    int? DriftersFaction(int player)
    {
        if (_aggro is null) return null;
        for (int i = 0; i < _data.Factions.Count; i++)
        {
            if (_data.Factions[i].Id != DriftersId) continue;
            bool peace = _aggro.Relations.Get(i, player) >= 0 && _aggro.Relations.Get(player, i) >= 0;
            return peace ? i : null;
        }
        return null;
    }

    /// <summary>
    /// Picks a group using distance-prioritized worldwide tiers (or local caravans when trading) and makes it out of sight beyond the town,
    /// walking toward it. False when none may come or no place was found.
    /// </summary>
    bool Bring(World world, PlayerTown town, TownState state, int beds, int room = int.MaxValue, bool visiting = false, bool trading = false)
    {
        List<(SettlerTemplate Template, int Faction)> pool;
        int chosenTier = 0;
        bool stewardTestDraw = false;
        int serial;

        if (trading)
        {
            pool = Candidates(world, town, state, beds, room, visiting, trading: true);
            if (pool.Count == 0)
            {
                Log($"{town.Name}: no caravan in {RegionOf(town)?.Name ?? "this region"} may come now");
                return false;
            }
            serial = ++_serial;
        }
        else
        {
            var tiers = TieredCandidates(world, town, state, beds, room, visiting);
            if (visiting && _hurryMinSize.Remove(state.Key, out int minSize))
                for (int i = 0; i < 4; i++) tiers[i].RemoveAll(c => c.Template.MinSize < minSize);

            int tierShareTotal = 0;
            for (int i = 0; i < 4; i++)
                if (tiers[i].Count > 0) tierShareTotal += DistanceTierShares[i];
            if (tierShareTotal == 0)
            {
                Log($"{town.Name}: no group anywhere in the world may come now");
                return false;
            }

            serial = ++_serial;
            ulong tierRoll = Rng.Hash(world.Seed, (ulong)serial, RollPurpose, 0x5E7A);
            int tierPick = Rng.Int(tierRoll, tierShareTotal);
            for (int i = 0; i < 4; i++)
            {
                if (tiers[i].Count == 0) continue;
                if ((tierPick -= DistanceTierShares[i]) < 0)
                {
                    chosenTier = i;
                    break;
                }
            }
            pool = tiers[chosenTier];

            if (!visiting && state.HasAnyBlockedRace)
            {
                stewardTestDraw = HasRuleBendingSteward(world, town, state) && Rng.Int(tierRoll >> 16, 4) == 0;
                if (!stewardTestDraw && !Spawns.SupportsAllowedRaces)
                {
                    var pure = pool.Where(c => c.Template.Races.Count > 0 && !c.Template.Races.Any(r => state.BlockedMaskOf(r) == SexMask.Both)).ToList();
                    if (pure.Count > 0) pool = pure;
                }
            }
        }

        ulong roll = Rng.Hash(world.Seed, (ulong)serial, RollPurpose, 0x5E77);
        float total = pool.Sum(c => (float)c.Template.Weight), pick = Rng.Float(roll) * total;
        var chosen = pool[^1];
        foreach (var c in pool)
        {
            if ((pick -= c.Template.Weight) < 0)
            {
                chosen = c;
                break;
            }
        }

        HashSet<string>? allowedRaces = null;
        bool? forcedFemale = null;
        if (!visiting && !trading && state.HasAnyBlockedRace && !stewardTestDraw && Spawns.SupportsAllowedRaces)
        {
            allowedRaces = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raceId in SettlerData.Races.Keys)
            {
                if (SettlerData.AnimalRaces.Contains(raceId)) continue;
                if (state.BlockedMaskOf(raceId) != SexMask.Both) allowedRaces.Add(raceId);
            }
            // Derive the spawn gender override from the races this chosen template can actually spawn (narrowed by allowedRaces),
            // so untouched races from other regions (such as Cannibals) never defeat men-only or women-only spawn filtering.
            bool anyMale = false, anyFemale = false;
            IEnumerable<string> poolRaces = chosen.Template.Races.Count > 0 ? chosen.Template.Races : allowedRaces;
            foreach (var raceId in poolRaces)
            {
                if (!allowedRaces.Contains(raceId) || !SettlerData.HasTwoSexes(raceId)) continue;
                var mask = state.BlockedMaskOf(raceId);
                if ((mask & SexMask.Male) == 0) anyMale = true;
                if ((mask & SexMask.Female) == 0) anyFemale = true;
            }
            if (allowedRaces.Count == 0) allowedRaces = null;
            if (anyMale && !anyFemale) forcedFemale = false;
            else if (anyFemale && !anyMale) forcedFemale = true;
        }

        bool soloCityApplicant = IsCityProperty(town) && !visiting && !trading;
        var centre = Centre(town);
        var destination = soloCityApplicant ? ArrivalPoint(world, town) : centre;
        long money = soloCityApplicant
            ? 120 + Rng.Int(Rng.Hash(world.Seed, (ulong)serial, RollPurpose, 0x3011), 280)
            : (100 + Rng.Int(Rng.Hash(world.Seed, (ulong)serial, RollPurpose, 0x3011), 300)) * (long)chosen.Template.MinSize;
        bool hurry = _hurry.Remove(trading ? state.Key + CaravanHurry : state.Key);
        float near = soloCityApplicant ? (hurry ? MathF.Min(HurryNear, 140f) : 150f) : (hurry ? HurryNear : SpawnNear);
        float far = soloCityApplicant ? (hurry ? MathF.Min(HurryFar, 350f) : 450f) : (hurry ? HurryFar : SpawnFar);
        int id = Spawns.Platoon(_population!, world, chosen.Faction, chosen.Template.TemplateId, NearestSite(centre), centre, town.Radius + near,
            town.Radius + far, money, allowedRaces, forcedFemale, maxMembers: soloCityApplicant ? 1 : 0);
        if (id < 0 || world.Platoons.Find(id) is not { } p)
        {
            Log($"{town.Name}: no place found for {chosen.Template.Name}");
            return false;
        }

        var group = new SettlerGroup
        {
            Serial = serial, Town = state.Key, Template = chosen.Template.TemplateId, Since = world.GameHours, Visiting = visiting, Trading = trading,
        };
        p.ModTags[ModId] = group.Tag;
        PopulationSystem.HoldPlatoon(world, id, true);
        PopulationSystem.SendPlatoon(world, id, destination);
        _groups[serial] = group;
        _platoons[serial] = id;
        string fromTier = chosenTier switch { 1 => ", from bordering region", 2 => ", from nearby region", 3 => ", from afar", _ => "" };
        string raceFiltered = allowedRaces is not null
            ? forcedFemale switch { true => ", race/women-filtered", false => ", race/men-filtered", _ => ", race-filtered" }
            : "";
        string kindTag = trading ? ", trading" : visiting ? ", visiting" : soloCityApplicant ? ", solo applicant" : "";
        Log($"{town.Name}: {chosen.Template.Name} on its way (group {serial}, platoon {id}){kindTag}{fromTier}{raceFiltered}");
        return true;
    }

    /// <summary>
    /// The placed town site nearest a point, for a spawned group's home.
    /// </summary>
    int NearestSite(Vector2 at)
    {
        int best = 0;
        float bestD = float.MaxValue;
        foreach (var site in _data.Sites)
        {
            float d = Vector2.DistanceSquared(at, new Vector2(site.Position.X, site.Position.Z));
            if (d < bestD) (best, bestD) = (site.Index, d);
        }
        return best;
    }

    #endregion

    #region Homes, residents, the steward and the pull

    /// <summary>
    /// The town's homes: its complete Home buildings, each with its complete beds and the squad living there.
    /// </summary>
    List<Home> Homes(World world, PlayerTown town)
    {
        var widx = GetWorldIndex(world);
        var homes = new List<Home>();
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Residents) == 0 || FindSiteOrShell(world, id) is not { Complete: true, Destroyed: false, Ruined: false } site) continue;
            if (site.Owner != town.Owner || TownOf(world, site) != town.Number) continue;
            int bedCount = 0;
            foreach (var child in widx.ChildrenOf(id))
                if (!IsBedForbidden(child.Id) && world.Fixtures.Find(child.Id + "@bed0") is { Kind: FixtureKind.Bed })
                    bedCount++;
            homes.Add(new Home { Site = site, Beds = bedCount });
        }

        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Faction != town.Owner || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseHomeSite(tag) is not { } siteId || homes.Find(h => h.Site.Id == siteId) is not { } home) continue;
            if (home.Squad is null
                || (!IsLentSquad(squad.Id)
                    && (IsLentSquad(home.Squad.Id) || (home.Squad.Members.Count >= maxSquad && squad.Members.Count < maxSquad))))
            {
                home.Squad = squad;
            }
            GiveTownSquadOptions(world, squad, IsLentSquad(squad.Id) ? "lent resident" : "resident");
        }
        // Count living organic residents assigned to each home (including merchants temporarily living in their own shop squad) so organic beds stay reserved.
        // Robots never mark a building as their home or count against its beds.
        foreach (var (id, r) in _residents)
        {
            if (r.Home.Length == 0 || homes.Find(h => h.Site.Id == r.Home) is not { } home) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive
                && table.Cold(slot) is { } cold && !IsRobot(cold))
            {
                home.Members++;
                home.BedUsers++;
            }
        }
        return homes;
    }

    /// <summary>
    /// A non-lent resident squad living in <paramref name="home"/> with room under the game's per-squad size limit, creating chunk 1
    /// (<c>home:&lt;site&gt;</c>) or an overflow chunk (<c>home:&lt;site&gt;#2</c>, ...) when existing chunks are full: independent of the
    /// player, outside the faction's size count, with its own purse, on the residents' package, at home there.
    /// </summary>
    Squad? HomeSquad(World world, PlayerTown town, Home home)
    {
        if (_ai is null || _player is null) return null;
        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        var existing = new List<Squad>();
        bool hasChunk1 = false;
        int maxChunk = 1;
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || sq.Faction != town.Owner || IsLentSquad(sq.Id)) continue;
            if (!sq.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseChunkedTag(tag, HomeTag, out int chunk) != home.Site.Id) continue;
            existing.Add(sq);
            if (chunk == 1) hasChunk1 = true;
            if (chunk > maxChunk) maxChunk = chunk;
        }
        existing.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Members.Count < maxSquad)
            {
                EnsureTownSquadPlayerFlags(world, existing[i], ownPurse: true, optionsKind: "resident");
                home.Squad = existing[i];
                return existing[i];
            }
        }

        string newTag = !hasChunk1 ? HomeTag + home.Site.Id : $"{HomeTag}{home.Site.Id}#{maxChunk + 1}";
        var squad = MpBridge.NewSquad(world, town.Owner, _data.Db, home.Site.Position, "Fiefdom");
        if (squad is null) return null;
        squad.Name = $"{town.Name} residents";
        squad.ModTags[ModId] = newTag;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
        else if (!s_packageLogged)
        {
            s_packageLogged = true;
            Log($"the residents' package {ResidentPackage} is not in the game data; residents get none");
        }
        ai.Add(new SetSquadHome(squad.Id, home.Site.Id) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: "resident");
        home.Squad = squad;
        return squad;
    }

    /// <summary>
    /// Every 30 seconds (and on save load): keeps every Fiefdom town squad independent, on its expected AI package, with its home building,
    /// uncounted flag, own purse, and squad options intact, healing squads from older saves or dedicated Free Clans servers where seat-0
    /// commands were previously dropped.
    /// </summary>
    void KeepPackages(World world)
    {
        if (_ai is null) return;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction)) continue;
            if (!squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            string? homeSite = ParseHomeSite(tag);
            string? guardSite = ParseGuardSite(tag);
            bool isShop = tag.StartsWith(ShopTag, StringComparison.Ordinal);
            bool isAnimal = ParseAnimalTown(tag) is not null;
            bool isRobotHome = ParseRobotSquadTown(tag, out bool robotIsGuard) is not null && !robotIsGuard;
            bool isRobotGuard = ParseRobotSquadTown(tag, out bool robotGuardFlag) is not null && robotGuardFlag;
            bool isRelocate = ParseRelocateSquadTown(tag) is not null;
            bool isConvoyRoad = ParseConvoyRoadTag(tag) is not null;
            bool isCaravanRoad = tag.StartsWith(RoadTag, StringComparison.Ordinal);
            bool isPatrolRoad = tag.StartsWith(PatrolRoadTag, StringComparison.Ordinal);
            string? want = homeSite is not null || isShop
                || isRobotHome || isRelocate || isConvoyRoad ? ResidentPackage
                : guardSite is not null || isRobotGuard ? PatrolPackage
                : null;
            var commands = new List<SimCommand>();
            // Guard squads made by earlier versions (or multiplayer clan squads made before 0.9.8) were led by the player;
            // guards and residents are not the player's to command.
            if (want is not null && !squad.Independent)
            {
                commands.Add(new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick });
                if (homeSite is not null)
                    commands.Add(new SetSquadHome(squad.Id, homeSite) { Tick = world.Tick });
                else if (guardSite is not null)
                    commands.Add(new SetSquadHome(squad.Id, guardSite) { Tick = world.Tick });
                Log($"{squad.Name}: no longer led by the player");
            }
            if (guardSite is not null || isRobotGuard || isConvoyRoad)
            {
                KeepGuardsJobsOn(world, squad);
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: IsLentSquad(squad.Id) ? "lent guard" : "guard");
            }
            else if (homeSite is not null || isRobotHome || isRelocate)
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: IsLentSquad(squad.Id) ? "lent resident" : "resident");
            else if (isShop)
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: "merchant");
            else if (isAnimal)
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: false, optionsKind: "animal");
            else if (isCaravanRoad)
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: "caravan");
            else if (isPatrolRoad)
                EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: "patrol");
            if (want is not null && _data.Db.Find(want) is not null && (squad.Ai?.Current is not { } current || current.Id != want))
            {
                commands.Add(new ChangeAi(squad.Id, want) { Tick = world.Tick });
                Log($"{squad.Name}: package {squad.Ai?.Current?.Id ?? "none"} changed to {want}");
            }
            if (commands.Count > 0) SendAiForSquad(world, squad, commands);
        }
    }

    /// <summary>
    /// Keeps the jobs switch on for a guard squad's members. Version 0.1.1 turned it off to keep guards out of the faction-wide idle jobs (Sit when
    /// idle), but with it off a player-faction character's AI chooses no goal at all (tested headless: guards stood "Aimless" all day, and with
    /// it on the same guard patrolled at once), so it is turned back on for the guards that version touched. Guards cannot be selected, so the
    /// switch is never the player's choice for them.
    /// </summary>
    static void KeepGuardsJobsOn(World world, Squad squad)
    {
        var table = world.Characters;
        foreach (var id in squad.Members)
            if (table.TryResolveNext(id, out int slot) && table.Cold(slot) is { } cold && (cold.Orders & CharacterOrders.Jobs) == 0)
                cold.Orders |= CharacterOrders.Jobs;
    }

    /// <summary>
    /// The F10 row "log what townspeople are doing": for each of the mod's squads, its package, autonomy and leader, then each member's
    /// squad role, goal (and duty), task and whether the chooser weighs 36 Patrolling town for it now. A read of the world only.
    /// </summary>
    void LogTownspeople(World world)
    {
        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            string leader = table.TryResolveNext(squad.Leader, out int ls) ? table.Cold(ls)?.Name ?? "?" : "none";
            Log($"minds: {squad.Name} ({tag}): package {squad.Ai?.Current?.Id ?? "none"}, autonomous {squad.Autonomous}, independent {squad.Independent}, options {squad.OwnOptions?.ToString() ?? "faction"}, leader {leader}");
            foreach (var id in squad.Members)
            {
                if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;
                var role = AiSystem.RoleOf(squad, id, cold);
                string goal = cold.Ai?.Goal?.Task.Type.ToString() ?? "none";
                string duty = cold.Ai?.Duty?.Task.Type.ToString() ?? "none";
                bool patrol = AiSystem.WeighsGoal(world, slot, TaskType.PatrolTown);
                bool passive = (cold.Orders & CharacterOrders.Passive) != 0;
                string shown = PreviewJobTitleAt(cold.LastingId.Value, cold.Name, Meitou.Localisation.ShownPlace.Panel);
                string dlg = PreviewJobTitleAt(cold.LastingId.Value, cold.Name, Meitou.Localisation.ShownPlace.Dialogue);
                string run = cold.Running is { } rt ? $"{rt.Row}({rt.Source},j={rt.Job},imp={rt.Implicit})" : "none";
                Log($"minds:   {cold.Name}: role {role}, goal {goal}, duty {duty}, task {(CharacterTask)table.Next[slot].Task}, running {run}, jobs [{string.Join(", ", cold.Jobs.Select(j => string.IsNullOrEmpty(j.Site) ? j.Type.ToString() : $"{j.Type}@{j.Site}"))}], weighs patrol {patrol}, passive {passive}, shown \"{shown}\", dlg \"{dlg}\"");
                if (cold.Inventory is { } worn)
                {
                    string bag = worn.Backpack?.Contents is { } bc && bc.Items.Count > 0
                        ? $"; bag: {string.Join(", ", bc.Items.Select(i => $"{i.Name} x{i.Quantity}"))}"
                        : "";
                    Log($"minds:     {cold.Name} wears: {string.Join(", ", worn.Items.Where(i => i.Section is { } sec && sec != Carried).Select(i => $"{i.Section} {i.Name}"))}; pack: {string.Join(", ", worn.Items.Where(i => i.Section == Carried).Select(i => $"{i.Name} x{i.Quantity}"))}{bag}");
                }
            }
        }
        foreach (var (townItem, _) in LiveTowns(world))
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townItem.Number).CompleteMachines)
        {
            string mark = m.Storage is not null ? (IsTownStock(world, site) ? "TownStock" : "Keep") : "Machine";
            var parts = new List<string>();
            if (m.Storage is { } st)
                parts.Add($"storage=[{string.Join(", ", st.Items.Select(i => $"{i.Name} x{i.Quantity}"))}]");
            if (m.Inputs.Length > 0)
                parts.Add($"in=[{string.Join(", ", m.Inputs.Select(i => $"{i.Item}:{i.Count}+{i.Level:0.##}"))}]");
            if (m.Farm is { } f)
                parts.Add($"farm(growth={f.Growth:0.##},harv={f.Harvested}/{f.Plants.Length},death={f.Death:0.##})");
            if (m.Craft is { } cr)
                parts.Add($"craft(q={cr.Queue.Count},done=[{string.Join(", ", cr.Done.Select(i => i.Name))}])");
            if (m.Output is { } o)
                parts.Add($"out={o.Recipe.Item}:{o.Count}/{o.Recipe.Capacity}");
            if (parts.Count > 0)
                Log($"machines: {site.Name} ({site.Id}) [{mark}]: {string.Join("; ", parts)}");
        }
    }

    /// <summary>
    /// How many residents a town has.
    /// </summary>
    int ResidentsOf(string key) => _residents.Values.Count(r => r.Town == key);

    /// <summary>
    /// The steward's slot when they are alive, awake, paid, still the player's and within the town; else null.
    /// </summary>
    int? StewardHere(World world, PlayerTown town, TownState state)
    {
        if (state.Steward == 0 || _pay.GetValueOrDefault(state.Steward)?.Unpaid > 0) return null;

        var table = world.Characters;
        var id = world.LastingIds.Find(new LastingId(state.Steward));
        if (id.IsNone || !table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) return null;
        if (table.Cold(slot) is not { DiedTick: < 0, Medical.Incapacitated: false } scold || scold.Faction != town.Owner) return null;

        var at = table.Next[slot].Position;
        return TownDist(world, at, town) <= town.Radius ? slot : null;
    }

    /// <summary>
    /// A character's personality tag (rolled from its record and faction the first time it is asked, as dialogue does).
    /// </summary>
    int PersonalityOf(World world, int slot, CharacterCold cold) =>
        Personality.Of(world, _data.Db, world.Characters.IdOf(slot), cold,
            cold.Faction >= 0 && cold.Faction < _data.Factions.Count ? _data.Factions[cold.Faction].Id : null);

    /// <summary>
    /// The name of the character with a lasting id, or "someone" when they are not in the world.
    /// </summary>
    static string NameOfLasting(World world, ulong id)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        return c.IsNone ? "someone" : world.Characters.NameOf(c) is { Length: > 0 } name ? name : "someone";
    }

    /// <summary>
    /// How strongly the town draws settlers, 0 to 100, with the reasons: defenders protecting the town (your squad members in town plus
    /// town guards, gate guards, turret gunners, custom-job guards, lent guards, guard captain, and in-town road patrols), shops, inns, and
    /// wages raise it; no defenders and recent resident killings or unhappy departures lower it.
    /// </summary>
    (int Score, List<string> Reasons) Pull(World world, PlayerTown town, TownState state)
    {
        var reasons = new List<string> { "50 to start" };
        int score = 50;
        int residents = ResidentsOf(state.Key);
        bool isCity = IsCityProperty(town);
        if (isCity)
        {
            var (hostDelta, hostReason) = HostCityPullContribution(world, town);
            score += hostDelta;
            reasons.Add(hostReason);
        }
        else
        {
            int defenders = Defenders(world, town, state);
            var (secDelta, secReason) = SecurityPullContribution(defenders, residents);
            score += secDelta;
            reasons.Add(secReason);
        }

        // Shops are active stocked merchant shops and unstaffed player shop counters standing complete in town and holding goods.
        bool goods = false, food = false;
        int merchantCount = 0;
        foreach (var (_, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            merchantCount++;
            goods = true;
            food |= stock.Items.Any(i => i.IsFood);
        }
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Data.Function != ShopCounterFunction || site.Parent is null || m.Storage is not { } stock || stock.Items.Count == 0) continue;
            goods = true;
            food |= stock.Items.Any(i => i.IsFood);
        }
        if (goods)
        {
            score += 10;
            reasons.Add("+10 goods for sale");
        }
        if (food)
        {
            score += 10;
            reasons.Add("+10 food for sale");
        }
        if (merchantCount > 0)
        {
            int bonus = Math.Min(15, merchantCount * 5);
            score += bonus;
            reasons.Add(FiefdomText.Plural("+{1} active merchant (1 shop)", "+{1} active merchants ({2} shops)", merchantCount, bonus, merchantCount));
        }
        if (HasOpenInn(world, town))
        {
            var (innDelta, innReason) = InnPullEffect(world, town, state);
            score += innDelta;
            reasons.Add(innReason);
        }
        var (wPull, wReason) = WorkerWagePullEffect(state);
        if (wPull != 0 && wReason is not null)
        {
            score += wPull;
            reasons.Add(wReason);
        }
        if (!isCity)
        {
            var (gPull, gReason) = GuardWagePullEffect(state);
            if (gPull != 0 && gReason is not null)
            {
                score += gPull;
                reasons.Add(gReason);
            }
        }

        int killed = state.Killings.Count(at => world.GameHours - at <= KillingMemory);
        if (killed > 0)
        {
            int loss = Math.Min(45, killed * 15);
            score -= loss;
            reasons.Add(FiefdomText.Plural("-{1} {2} resident killed in the last three days", "-{1} {2} residents killed in the last three days", killed, loss, killed));
        }
        int left = state.Leavings.Count(at => world.GameHours - at <= LeavingMemory);
        if (left > 0)
        {
            int loss = Math.Min(30, left * 10);
            score -= loss;
            reasons.Add(FiefdomText.Plural("-{1} {2} resident left unhappy in the last three days", "-{1} {2} residents left unhappy in the last three days", left, loss, left));
        }

        if (FiefdomApi.DecisionHooks.Length > 0 && state.Key is { Length: > 0 } pullKey)
        {
            foreach (var part in DecideTownPullParts(world, pullKey))
            {
                score += part.Amount;
                reasons.Add(FiefdomText.T($"{(part.Amount > 0 ? "+" : "-")}{Math.Abs(part.Amount)} {part.Label}"));
            }
            int before = Math.Clamp(score, 0, 100);
            int after = Math.Min(100, DecideTownPull(world, pullKey, before));
            if (after != before) reasons.Add(FiefdomText.T($"{(after > before ? "+" : "-")}{Math.Abs(after - before)} from other mods"));
            return (after, reasons);
        }

        return (Math.Clamp(score, 0, 100), reasons);
    }

    internal bool HostCityIsHostile(World world, PlayerTown town)
    {
        int siteIndex = CitySiteIndexOf(world, town.Number);
        if (siteIndex < 0 || siteIndex >= _data.Sites.Count) return false;
        int hostFaction = _data.FactionOfSite(siteIndex);
        if (hostFaction < 0 || hostFaction == town.Owner) return false;
        if (IsLiveEnemy(hostFaction, town.Owner)) return true;
        return _aggro is not null && (_aggro.Relations.IsHostile(hostFaction, town.Owner) || _aggro.Relations.AtWar(hostFaction, town.Owner));
    }

    internal (int Delta, string Reason) HostCityPullContribution(World world, PlayerTown town) =>
        HostCityIsHostile(world, town)
            ? (-30, FiefdomText.T($"-30 host city ({town.Name}) is hostile"))
            : (15, FiefdomText.T($"+15 protected by {town.Name}"));

    /// <summary>
    /// Security pull delta and breakdown reason from <paramref name="defenders"/> protecting <paramref name="residents"/>.
    /// </summary>
    internal static (int Delta, string Reason) SecurityPullContribution(int defenders, int residents)
    {
        if (defenders <= 0)
            return (-20, "-20 no defenders in town to guard it");
        if (residents <= 0 || defenders * 5 >= residents)
            return (15, FiefdomText.Plural("+15 guarded (1 defender in town)", "+15 guarded ({1} defenders in town)", defenders, defenders));
        return (5, FiefdomText.Plural("+5 thinly guarded (1 defender for {2} residents)", "+5 thinly guarded ({1} defenders for {2} residents)", defenders, defenders, residents));
    }

    /// <summary>
    /// Extra distance beyond <see cref="PlayerTown.Radius"/> within which assigned town guards, gate guards, turret gunners, and lent
    /// guard squads still count as defending the town (wall gates and perimeter turrets frequently stand at or just past the town ring).
    /// </summary>
    internal const float DefenderPerimeterMargin = 250f;

    /// <summary>
    /// Pure classification rule used by <see cref="Defenders"/> so every defender category and exclusion stays testable.
    /// </summary>
    internal static bool CountsAsTownDefender(
        bool playerLed, bool lentGuard, bool inTown, bool inPerimeter,
        bool isTownResident, bool stoppedUnpaid, bool unavailableAway, bool inRoadSquad,
        bool isGuardOrCustomGuard, bool isTurretGunner, bool isCaptain, bool isRoadPatrol)
    {
        if (!inPerimeter) return false;
        if (playerLed) return inTown;
        if (stoppedUnpaid || unavailableAway) return false;
        if (lentGuard) return true;
        if (!isTownResident) return false;
        if (isGuardOrCustomGuard || isTurretGunner || isCaptain) return !inRoadSquad || (inTown && isRoadPatrol);
        return inTown && isRoadPatrol;
    }

    /// <summary>
    /// Living, non-incapacitated defenders protecting <paramref name="town"/>: player-led squad members in town plus Fiefdom's own
    /// patrol guards, gate guards, turret gunners, guard-class custom job holders, guard captain, lent guard squads, and road patrol
    /// members currently in town. Excludes unpaid-stopped, imprisoned, carried, outsider-enslaved, relocating, and away/convoy characters.
    /// </summary>
    internal int Defenders(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        float r2 = town.Radius * town.Radius;
        float perimeterR = town.Radius + DefenderPerimeterMargin;
        float perimeterR2 = perimeterR * perimeterR;
        int n = 0;
        for (int i = 0; i < table.HighWater; i++)
        {
            if (!table.Next[i].Alive
                || table.Cold(i) is not { DiedTick: < 0, Medical.Incapacitated: false, IsImprisoned: false, CarriedBy.IsNone: true } cold
                || cold.Faction != town.Owner) continue;
            var at = table.Next[i].Position;
            float d2 = TownDist2(world, at, town);
            if (d2 > perimeterR2) continue;

            bool inTown = d2 <= r2;
            bool playerLed = world.Squads.Find(cold.SquadId) is { Independent: false };
            bool lentGuard = !playerLed && !SquadRegistry.IsAnimal(cold) && cold.SlaveState != 1
                && _lent.TryGetValue(cold.SquadId, out var lent) && lent.TownKey == state.Key && lent.Role == LendRole.Guards;

            bool isTownResident = false, stoppedUnpaid = false, unavailableAway = false, inRoadSquad = false;
            bool isGuardOrCustom = false, isTurret = false, isCaptain = false, isRoadPatrol = false;
            if (!playerLed && !cold.LastingId.IsNone)
            {
                ulong lid = cold.LastingId.Value;
                if (lentGuard)
                {
                    stoppedUnpaid = _pay.TryGetValue(lid, out var lpay) && StoppedUnpaid(lid, lpay.Unpaid);
                    unavailableAway = !stoppedUnpaid && (IsResidentAwayCaptured(world, lid, state.Key) || _relocations.ContainsKey(lid) || IsInPrisonerConvoy(lid));
                }
                else if (_residents.TryGetValue(lid, out var res) && res.Town == state.Key)
                {
                    isTownResident = true;
                    stoppedUnpaid = _pay.TryGetValue(lid, out var pay) && StoppedUnpaid(lid, pay.Unpaid);
                    if (!stoppedUnpaid)
                    {
                        unavailableAway = IsResidentAwayCaptured(world, lid, state.Key) || _relocations.ContainsKey(lid) || IsInPrisonerConvoy(lid);
                        if (!unavailableAway)
                        {
                            isRoadPatrol = _patrolLeaders.ContainsKey(lid) || _roadGuards.ContainsKey(lid);
                            isGuardOrCustom = IsGuardOrCustomGuard(lid);
                            isTurret = !isGuardOrCustom && IsTurretGunner(world, lid, cold);
                            isCaptain = !isGuardOrCustom && !isTurret && state.Captain == lid;
                            if (isGuardOrCustom || isTurret || isCaptain)
                                inRoadSquad = InRoadSquad(world, cold.SquadId);
                        }
                    }
                }
            }

            if (CountsAsTownDefender(playerLed, lentGuard, inTown, inPerimeter: true,
                    isTownResident, stoppedUnpaid, unavailableAway, inRoadSquad,
                    isGuardOrCustom, isTurret, isCaptain, isRoadPatrol))
                n++;
        }
        return n;
    }

    /// <summary>
    /// Once a game day: drops residents gone for good or no longer the player's, forgets old killings and stewards gone for good.
    /// </summary>
    void CheckResidents(World world)
    {
        double now = world.GameHours;
        var kept = world.LastingIds.KeptIds();
        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            int ownerFaction = TownOwnerIndex(world, r.Town);
            if (c.IsNone)
            {
                if (kept.Contains(new LastingId(id))) continue;
                PurgeDepartedResident(world, id, r.Town);
                TownOf(r.Town).Tell(now, $"{r.Name} is gone");
            }
            else if (table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } leftCold
                && ownerFaction >= 0 && leftCold.Faction != ownerFaction && leftCold.SlaveState == 0)
            {
                leftCold.Orders &= ~CharacterOrders.Passive;
                PurgeDepartedResident(world, id, r.Town, c);
                TownOf(r.Town).Tell(now, $"{r.Name} is no longer one of the town's");
            }
        }
        foreach (var state in _towns.Values)
        {
            state.Killings.RemoveAll(at => now - at > KillingMemory);
            state.Leavings.RemoveAll(at => now - at > LeavingMemory);
            if (state.Steward != 0 && world.LastingIds.Find(new LastingId(state.Steward)).IsNone && !kept.Contains(new LastingId(state.Steward)))
                state.Steward = 0;
        }
        _dirty = true;
    }

    /// <summary>
    /// A death: a resident leaves the town's records (a killing by another faction lowers the pull for three days), and a steward leaves the
    /// post.
    /// </summary>
    public void Died(World world, in CharacterDeath death)
    {
        if (death.Victim.IsNone || !world.Characters.TryResolveNext(death.Victim, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        if (cold.LastingId.IsNone) return;

        ulong id = cold.LastingId.Value;
        double now = world.GameHours;
        if (_residents.TryGetValue(id, out var r))
        {
            bool wasSteward = _towns.TryGetValue(r.Town, out var rState) && rState.Steward == id;
            var diedCaravan = CaravanLedBy(id);
            var diedPatrol = PatrolLedBy(id);
            string killer = !death.Killer.IsNone && world.Characters.TryResolveNext(death.Killer, out int ks) && world.Characters.Cold(ks) is { } kc
                ? $"{kc.Name} of faction {death.KillerFaction}" : death.KillerFaction >= 0 ? $"faction {death.KillerFaction}" : "no one";
            Log($"{r.Name} died: {death.Cause}, killed by {killer}");
            NotifyLentMemberDied(world, cold.SquadId, id, r.Town);
            PurgeDepartedResident(world, id, r.Town, death.Victim);
            if (diedCaravan is not null && !diedCaravan.Empty)
            {
                diedCaravan.WaitsForLeader = true;
                if (!_caravans.Contains(diedCaravan)) { _caravans.Add(diedCaravan); SortCaravans(); }
            }
            if (diedPatrol is not null && !diedPatrol.Empty)
            {
                diedPatrol.WaitsForLeader = true;
                if (!_patrols.Contains(diedPatrol)) { _patrols.Add(diedPatrol); SortPatrols(); }
            }
            var state = TownOf(r.Town);
            state.Tell(now, wasSteward ? $"steward {r.Name} died" : $"{r.Name} died");
            if (death.KillerFaction >= 0 && death.KillerFaction != TownOwnerIndex(world, r.Town)) state.Killings.Add(now);
            _dirty = true;
        }
        foreach (var state in _towns.Values)
        {
            if (state.Steward != id) continue;
            state.Steward = 0;
            state.Tell(now, $"steward {cold.Name} died");
            _dirty = true;
        }
    }

    #endregion
}
