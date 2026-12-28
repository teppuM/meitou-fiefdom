using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Caravans on the road

    /// <summary>
    /// The tag of a caravan's road squad: <c>caravan:&lt;town key&gt;:&lt;number&gt;</c>. The game saves the squad; Fiefdom finds it again by
    /// this tag, so nothing more is saved for it.
    /// </summary>
    const string RoadTag = "caravan:";

    /// <summary>
    /// The tag of a Road patrol's road squad: <c>patrol:&lt;town key&gt;:&lt;number&gt;</c>.
    /// </summary>
    const string PatrolRoadTag = "patrol:";

    /// <summary>
    /// The tag of an active prisoner/slave transfer convoy's homeless road squad: <c>convoy:&lt;town key&gt;:&lt;serial&gt;</c>.
    /// Keeps escorts off their home-building squad while on the road so home-town package goals (<c>ShooStrangersOutOfMyBuildingIfPrivate</c>,
    /// <c>PatrolTown</c>, <c>Putting down</c>) never pull escorts back home mid-march.
    /// </summary>
    internal const string ConvoyRoadTag = "convoy:";

    static string ConvoyRoadTagOf(PrisonerConvoy convoy) => $"{ConvoyRoadTag}{convoy.OriginTown}:{convoy.Serial}";

    static (string Town, int Serial)? ParseConvoyRoadTag(string tag)
    {
        if (!tag.StartsWith(ConvoyRoadTag, StringComparison.Ordinal)) return null;
        int cut = tag.LastIndexOf(':');
        if (cut <= ConvoyRoadTag.Length || !int.TryParse(tag.AsSpan(cut + 1), out int serial)) return null;
        return (tag[ConvoyRoadTag.Length..cut], serial);
    }

    /// <summary>
    /// How near the trader a caravan guard must be, once the caravan has set out, to join its road squad (a guard further off, still in town
    /// or out of a bed, catches up by escorting and joins when near).
    /// </summary>
    const float RoadJoinRange = 400f;

    static string RoadTagOf(TownGroup g) => $"{(g is Patrol ? PatrolRoadTag : RoadTag)}{g.Town}:{g.Number}";

    /// <summary>
    /// Whether a road squad's tag is a Road patrol's, the town key and the group's number, or null for another tag.
    /// </summary>
    static (bool Patrol, string Town, int Number)? ParseRoadTag(string tag)
    {
        string prefix = tag.StartsWith(RoadTag, StringComparison.Ordinal) ? RoadTag
            : tag.StartsWith(PatrolRoadTag, StringComparison.Ordinal) ? PatrolRoadTag : "";
        if (prefix.Length == 0) return null;
        int cut = tag.LastIndexOf(':');
        if (cut <= prefix.Length || !int.TryParse(tag.AsSpan(cut + 1), out int number)) return null;
        return (prefix == PatrolRoadTag, tag[prefix.Length..cut], number);
    }

    /// <summary>
    /// The town group a road squad's tag names, or null when it is gone.
    /// </summary>
    TownGroup? GroupOfRoadTag((bool Patrol, string Town, int Number) at) =>
        at.Patrol ? FindPatrol(at.Town, at.Number) : FindCaravan(at.Town, at.Number);

    /// <summary>
    /// Whether a group is out: a caravan on a run past loading, a Road patrol on duty.
    /// </summary>
    bool GroupOnRoad(TownGroup g) => g is Patrol p ? OnDuty(p) : OnRoad((Caravan)g);

    /// <summary>
    /// The town key in a road squad's tag (a caravan's, a Road patrol's, or a prisoner convoy's), or null for another tag.
    /// </summary>
    static string? TownOfRoadTag(string tag) => ParseRoadTag(tag)?.Town ?? ParseConvoyRoadTag(tag)?.Town;

    /// <summary>
    /// True while <paramref name="squadId"/> is a live caravan, Road patrol, or prisoner convoy road squad.
    /// </summary>
    internal bool InRoadSquad(World world, int squadId) =>
        squadId > 0
        && world.Squads.Find(squadId) is { Dead: false } sq
        && sq.ModTags.TryGetValue(ModId, out string? tag)
        && TownOfRoadTag(tag) is not null;

    /// <summary>
    /// Whether a caravan is on a run past loading.
    /// </summary>
    bool OnRoad(Caravan c) => c.Leader != 0 && _traderTrips.TryGetValue(c.Leader, out var trip) && trip.Stage != TraderStage.Loading;

    /// <summary>
    /// Residents who came home in a road squad and had no home squad to go back to, so the news says it once. Saved (format 24), since it
    /// decides whether a news line is posted.
    /// </summary>
    readonly SortedSet<ulong> _roadHomeless = [];

    /// <summary>
    /// The road squads found in this step, reused each second.
    /// </summary>
    readonly List<Squad> _roadSquads = [];

    /// <summary>
    /// Once a second, whether or not the town still has traders: a caravan on a run travels as one squad of the game, its trader leading, so
    /// the guards walk in the faction's formation; while its trader is down, the first of its guards standing leads; a road squad whose caravan
    /// is home, or gone, sends everyone inside the town back to the squad of the home they live in and walks the rest home.
    /// </summary>
    void StepRoadSquads(World world)
    {
        if (_ai is null || _player is null) return;
        var table = world.Characters;

        // Groups setting out: make or find their road squad and bring in the leader and the members near them.
        for (int i = 0; i < _caravans.Count + _patrols.Count; i++)
        {
            TownGroup c = i < _caravans.Count ? _caravans[i] : _patrols[i - _caravans.Count];
            if (!GroupOnRoad(c) || FindTown(world, c.Town) is not { } town) continue;
            var lc = world.LastingIds.Find(new LastingId(c.Leader));
            if (lc.IsNone || !table.TryResolveNext(lc, out int lslot) || table.Cold(lslot) is not { } lcold) continue;
            var leaderPos = table.Next[lslot].Position;
            var road = TaggedSquad(world, RoadTagOf(c)) ?? MakeRoadSquad(world, town, c, leaderPos);
            if (road is null) continue;
            if (lcold.SquadId != road.Id && Standing(table, lslot, lcold) && MoveTo(world, lc, road, 0))
                Log($"{town.Name}: {c.Label} set out as squad {road.Id}, led by {lcold.Name}");
            foreach (ulong m in c.Members)
            {
                if (IsInPrisonerConvoy(m)) continue;
                var mc = world.LastingIds.Find(new LastingId(m));
                if (mc.IsNone || _musterActive.ContainsKey(mc) || !table.TryResolveNext(mc, out int mslot) || table.Cold(mslot) is not { } mcold) continue;
                if (mcold.SquadId == road.Id || !Standing(table, mslot, mcold) || _bedHealing.ContainsKey(m)) continue;
                // A guard kept home (unpaid, or off to eat) does not go out with the patrol or caravan.
                if (!RoadGuardFit(m, mcold)) continue;
                var mpos = table.Next[mslot].Position;
                if (Vector2.Distance(new Vector2(mpos.X, mpos.Z), new Vector2(leaderPos.X, leaderPos.Z)) > RoadJoinRange) continue;
                if (MoveTo(world, mc, road)) Log($"{town.Name}: {mcold.Name} walks with {c.Label}");
            }
            if (c is not Caravan cv) continue;
            foreach (ulong a in cv.Animals)
            {
                if (_activeConvoyAnimals.Contains(a)) continue;
                var ac = world.LastingIds.Find(new LastingId(a));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || table.Cold(aslot) is not { } acold) continue;
                if (acold.SquadId == road.Id || !Standing(table, aslot, acold)) continue;
                var apos = table.Next[aslot].Position;
                if (Vector2.Distance(new Vector2(apos.X, apos.Z), new Vector2(leaderPos.X, leaderPos.Z)) > RoadJoinRange) continue;
                if (MoveTo(world, ac, road)) Log($"{town.Name}: {acold.Name} walks with {c.Label}");
            }
        }

        // Every road squad with anyone in it, its caravan/patrol/convoy on the road, at home or deleted.
        _roadSquads.Clear();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Members.Count > 0 && IsHumanFaction(world, squad.Faction)
                && squad.ModTags.TryGetValue(ModId, out string? tag)
                && (ParseRoadTag(tag) is not null || ParseConvoyRoadTag(tag) is not null))
                _roadSquads.Add(squad);
        foreach (var road in _roadSquads)
        {
            string rtag = road.ModTags[ModId];
            if (ParseConvoyRoadTag(rtag) is { } cat)
            {
                if (FindTown(world, cat.Town) is { } ctown && !_prisonerConvoys.ContainsKey(cat.Serial))
                    SendRoadHome(world, ctown, cat.Town, $"Prisoner convoy {cat.Serial}", road);
                continue;
            }
            if (ParseRoadTag(rtag) is not { } at || FindTown(world, at.Town) is not { } town) continue;
            var group = GroupOfRoadTag(at);
            string label = group?.Label ?? (at.Patrol ? $"Road patrol {at.Number}" : $"Caravan {at.Number}");
            KeepRoadLeader(world, town, at.Town, group, road);
            if (group is null || !GroupOnRoad(group)) SendRoadHome(world, town, at.Town, label, road);
        }
    }

    Squad? MakeConvoyRoadSquad(World world, PlayerTown town, PrisonerConvoy convoy, Vector3 at)
    {
        if (_ai is null || _player is null) return null;
        string wantTag = ConvoyRoadTagOf(convoy);
        foreach (var existing in world.Squads.All)
        {
            if (existing.Dead || existing.Faction != town.Owner || existing.Members.Count != 0 || _lent.ContainsKey(existing.Id)) continue;
            if (!existing.ModTags.TryGetValue(ModId, out string? t) || ParseConvoyRoadTag(t) is not { } old) continue;
            if (old.Town != convoy.OriginTown || _prisonerConvoys.ContainsKey(old.Serial)) continue;
            existing.Name = $"{town.Name} prisoner convoy {convoy.Serial}";
            existing.ModTags[ModId] = wantTag;
            GiveTownSquadOptions(world, existing, "guard");
            Log($"{town.Name}: reused road squad {existing.Id} for prisoner convoy #{convoy.Serial}");
            return existing;
        }
        var squad = MpBridge.NewSquad(world, town.Owner, _data.Db, at, "Fiefdom");
        if (squad is null) return null;
        squad.Name = $"{town.Name} prisoner convoy {convoy.Serial}";
        squad.ModTags[ModId] = wantTag;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        _player.Inputs(world, [new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick }, new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick }]);
        GiveTownSquadOptions(world, squad, "guard");
        Log($"{town.Name}: road squad {squad.Id} made for prisoner convoy #{convoy.Serial}");
        return squad;
    }

    void SyncConvoyRoadSquad(World world, PrisonerConvoy convoy, PlayerTown originTown,
        List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)> standingEscorts)
    {
        if (_ai is null || _player is null || standingEscorts.Count == 0) return;
        int leadIdx = -1;
        for (int i = 0; i < standingEscorts.Count; i++)
            if (!IsLentSquad(standingEscorts[i].Cold.SquadId)) { leadIdx = i; break; }
        if (leadIdx < 0 && convoy.CarrierAnimalId == 0) return;

        var anchorPos = leadIdx >= 0 ? standingEscorts[leadIdx].Pos : standingEscorts[0].Pos;
        var road = TaggedSquad(world, ConvoyRoadTagOf(convoy)) ?? MakeConvoyRoadSquad(world, originTown, convoy, anchorPos);
        if (road is null) return;

        for (int i = 0; i < standingEscorts.Count; i++)
        {
            var esc = standingEscorts[i];
            if (IsLentSquad(esc.Cold.SquadId)) continue;
            bool isLead = i == leadIdx;
            bool needMove = isLead ? (esc.Cold.SquadId != road.Id || road.Leader != esc.Cid) : esc.Cold.SquadId != road.Id;
            if (!needMove) continue;
            if (esc.Cold.Running is { Source: TaskSource.Goal, Row: TaskType.ShooStrangersOutOfMyBuildingIfPrivate or TaskType.PatrolTown or TaskType.GoHomeAndGoToBed } && !esc.Cold.InCombat)
                TaskStart.End(world, esc.Slot, TaskEnd.Stopped);
            MoveTo(world, esc.Cid, road, isLead ? 0 : -1);
        }

        if (convoy.CarrierAnimalId != 0)
        {
            var table = world.Characters;
            var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
            if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Cold(aslot) is { } acold
                && Standing(table, aslot, acold) && acold.SquadId != road.Id)
            {
                MoveTo(world, ac, road);
            }
        }
    }

    /// <summary>
    /// Alive, awake, free and not caged: able to walk with the caravan or lead it.
    /// </summary>
    static bool Standing(CharacterTable table, int slot, CharacterCold cold) =>
        table.Next[slot].Alive && cold.Medical is not { Incapacitated: true } and not { Dead: true } && cold.CarriedBy.IsNone && !cold.IsImprisoned
        && cold.SlaveState == 0;

    /// <summary>
    /// The caravan's own road squad: the player's, not led by the player, outside the faction's count, with a purse of its own (what its people
    /// buy on the road comes from it, never from the player), on the residents' package with no home, so nobody is pulled back to a house.
    /// </summary>
    Squad? MakeRoadSquad(World world, PlayerTown town, TownGroup c, Vector3 at)
    {
        if (_ai is null || _player is null) return null;
        var squad = MpBridge.NewSquad(world, town.Owner, _data.Db, at, "Fiefdom");
        if (squad is null) return null;
        squad.Name = $"{town.Name} {c.Label}";
        squad.ModTags[ModId] = RoadTagOf(c);
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        _player.Inputs(world, [new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick }, new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick }]);
        GiveTownSquadOptions(world, squad, c is Patrol ? "patrol" : "caravan");
        Log($"{town.Name}: road squad {squad.Id} made for {c.Label}");
        return squad;
    }

    /// <summary>
    /// The road squad's leader: the group's leader while in it and standing, else the first of the group's own members in it standing (the
    /// interim leader). Nobody else in the squad (someone taken off the line mid-run, or an animal) ever leads. The news says once when a member
    /// takes over, also when the game itself moved them to the front (it does when a leader dies, not when one is knocked out).
    /// </summary>
    void KeepRoadLeader(World world, PlayerTown town, string key, TownGroup? caravan, Squad road)
    {
        var table = world.Characters;
        CharacterId want = CharacterId.None;
        bool traderIn = false, traderDown = false;
        foreach (var m in road.Members)
        {
            if (!table.TryResolveNext(m, out int s) || table.Cold(s) is not { LastingId.IsNone: false } mc) continue;
            ulong id = mc.LastingId.Value;
            bool standing = Standing(table, s, mc);
            if (caravan is not null && id == caravan.Leader)
            {
                traderIn = true;
                traderDown = !standing && table.Next[s].Alive && mc.Medical is not { Dead: true };
                if (standing) { want = m; break; }
                continue;
            }
            if (want.IsNone && standing && caravan is not null && caravan.Members.Contains(id)) want = m;
        }
        if (want.IsNone || caravan is null) return;
        if (want != road.Leader && !MoveTo(world, want, road, 0)) return;
        if (!table.TryResolveNext(want, out int ws) || table.Cold(ws) is not { LastingId.IsNone: false } wc) return;
        ulong wid = wc.LastingId.Value;
        if (wid == caravan.RoadLead) return;
        caravan.RoadLead = wid;
        _dirty = true;
        if (wid == caravan.Leader) return;
        TownOf(key).Tell(world.GameHours, traderIn && traderDown, $"{wc.Name} leads {caravan.Label} while its {caravan.LeaderWord} is down", $"{wc.Name} leads {caravan.Label} home");
        Log($"{town.Name}: {wc.Name} leads {caravan.Label} (interim)");
    }

    /// <summary>
    /// A road squad whose caravan is home (or gone): each member inside the town goes back to Fiefdom's own squad of the home (or guardhouse)
    /// they live in, taking an even share of the road purse (animals take none and go back to the town's animal squad); one whose home is gone
    /// moves into a home with a free bed (any home for a robot); with none, they stay in the road squad and the news says so once. Members
    /// still outside walk home: caravan people and caravan animals by their own lines' steps, anyone else (taken off the line mid-run) from here.
    /// </summary>
    void SendRoadHome(World world, PlayerTown town, string key, string label, Squad road)
    {
        var table = world.Characters;
        int people = 0;
        foreach (var m in road.Members)
            if (table.TryResolveNext(m, out int ps) && table.Cold(ps) is { LastingId.IsNone: false } pc && _residents.ContainsKey(pc.LastingId.Value)) people++;
        foreach (var m in road.Members.ToArray())
        {
            if (!table.TryResolveNext(m, out int slot) || table.Cold(slot) is not { LastingId.IsNone: false } cold || !table.Next[slot].Alive) continue;
            if (cold.Medical is { Dead: true }) continue;
            ulong id = cold.LastingId.Value;
            var pos = table.Next[slot].Position;
            bool animal = _animals.TryGetValue(id, out var townAnimal);
            if (!InTown(world, pos, town))
            {
                if (!_traders.ContainsKey(id) && !_caravanGuards.ContainsKey(id) && !(animal && IsCaravanAnimal(townAnimal!))
                    && !_patrolLeaders.ContainsKey(id) && !_roadGuards.ContainsKey(id) && !IsInPrisonerConvoy(id)
                    && !(animal && _activeConvoyAnimals.Contains(id)))
                    OrderStrandedCaravanMemberHome(world, town, id, m, slot, cold, pos);
                continue;
            }
            if (animal)
            {
                if (AnimalSquad(world, town, TownOf(key)) is { } herd && MoveTo(world, m, herd))
                {
                    Log($"{town.Name}: {townAnimal!.Name} home from {label}");
                    _dirty = true;
                }
                continue;
            }
            if (!_residents.TryGetValue(id, out var r)) continue;
            bool isRobot = IsRobot(cold);
            bool isGuard = IsGuardOrCustomGuard(id);
            Squad? home = isRobot
                ? (isGuard ? RobotGuardSquad(world, town, key) : RobotHomeSquad(world, town, key))
                : (isGuard
                    ? (world.Buildings.Find(r.Home) is { Complete: true, Destroyed: false, Ruined: false } gsite
                        && (_rules.GetValueOrDefault(r.Home) & (BuildingRule.Guards | BuildingRule.Residents)) != 0
                        ? (GuardSquad(world, town, gsite) ?? OwnSquadOfHome(world, r.Home))
                        : null)
                    : OwnResidentSquadOfHome(world, town, r.Home));
            if (home is null && !isRobot)
            {
                if (isGuard)
                {
                    if (PickGuardHome(world, town, "", robot: false) is { } nextGuardHome && GuardSquad(world, town, nextGuardHome) is { } madeGuard)
                    {
                        home = madeGuard;
                        _residents[id] = r with { Home = nextGuardHome.Id };
                        TownOf(r.Town).Tell(world.GameHours, $"{r.Name}'s home is gone; they now live in the {nextGuardHome.Name}");
                    }
                }
                else
                {
                    var homes = Homes(world, town);
                    var free = homes.FirstOrDefault(h => h.Free > 0);
                    if (free is not null && HomeSquad(world, town, free) is { } made)
                    {
                        home = made;
                        _residents[id] = r with { Home = free.Site.Id };
                        TownOf(r.Town).Tell(world.GameHours, $"{r.Name}'s home is gone; they now live in the {free.Site.Name}");
                    }
                }
            }
            if (home is null)
            {
                if (_roadHomeless.Add(id))
                {
                    if (isRobot) TownOf(r.Town).Tell(world.GameHours, $"{r.Name} came back with {label} but could not join a town robot squad");
                    else TownOf(r.Town).Tell(world.GameHours, $"{r.Name} came back with {label} but has no home to go to: build a bed in a building residents live in");
                    _dirty = true;
                }
                continue;
            }
            long share = people > 0 ? road.Money / people : 0;
            if (!MoveTo(world, m, home)) continue;
            if (isRobot && r.Home.Length > 0) _residents[id] = r with { Home = "" };
            people--;
            road.Money -= share;
            home.Money += share;
            _roadHomeless.Remove(id);
            Log($"{town.Name}: {r.Name} home from {label}{(share > 0 ? $", bringing {share} cats" : "")}");
            _dirty = true;
        }
    }

    /// <summary>
    /// Fiefdom's own resident squad (<c>home:&lt;site&gt;</c>, never <c>guards:&lt;site&gt;</c>) for a standing <c>Lives here: Residents</c> home.
    /// </summary>
    Squad? OwnResidentSquadOfHome(World world, PlayerTown town, string site)
    {
        if (site.Length == 0) return null;
        var homes = Homes(world, town);
        if (homes.Find(h => h.Site.Id == site) is not { } ownHome) return null;
        string homeTag = HomeTag + site;
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Faction == town.Owner && !_lent.ContainsKey(squad.Id)
                && squad.ModTags.TryGetValue(ModId, out string? t) && t == homeTag) return squad;
        if (ownHome.Squad is { } sq && _lent.ContainsKey(sq.Id)) ownHome.Squad = null;
        return HomeSquad(world, town, ownHome);
    }

    /// <summary>
    /// Fiefdom's own squad of a home or guardhouse: tagged for it and not a squad another mod lends the town (lent squads carry the same tag).
    /// </summary>
    Squad? OwnSquadOfHome(World world, string site)
    {
        string home = HomeTag + site, guards = GuardTag + site;
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && IsHumanFaction(world, squad.Faction) && !_lent.ContainsKey(squad.Id)
                && squad.ModTags.TryGetValue(ModId, out string? t) && (t == home || t == guards)) return squad;
        return null;
    }

    void WriteRoads(BinaryWriter w)
    {
        w.Write(_roadHomeless.Count);
        foreach (ulong id in _roadHomeless) w.Write(id);
    }

    void ReadRoads(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _roadHomeless.Add(r.ReadUInt64());
    }

    void HashRoads(ref StateHasher hasher)
    {
        foreach (ulong id in _roadHomeless) hasher.Add(id + 1993);
    }

    #endregion
}
