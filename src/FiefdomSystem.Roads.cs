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
    /// How near the trader a caravan guard must be, once the caravan has set out, to join its road squad (a guard further off, still in town
    /// or out of a bed, catches up by escorting and joins when near).
    /// </summary>
    const float RoadJoinRange = 400f;

    static string RoadTagOf(Caravan c) => $"{RoadTag}{c.Town}:{c.Number}";

    /// <summary>
    /// The town key and caravan number in a road squad's tag, or null for another tag.
    /// </summary>
    static (string Town, int Number)? ParseRoadTag(string tag)
    {
        if (!tag.StartsWith(RoadTag, StringComparison.Ordinal)) return null;
        int cut = tag.LastIndexOf(':');
        if (cut <= RoadTag.Length || !int.TryParse(tag.AsSpan(cut + 1), out int number)) return null;
        return (tag[RoadTag.Length..cut], number);
    }

    /// <summary>
    /// The town key in a road squad's tag, or null for another tag.
    /// </summary>
    static string? TownOfRoadTag(string tag) => ParseRoadTag(tag)?.Town;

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

        // Caravans setting out: make or find their road squad and bring in the trader and the guards near them.
        for (int i = 0; i < _caravans.Count; i++)
        {
            var c = _caravans[i];
            if (!OnRoad(c) || FindTown(world, c.Town) is not { } town) continue;
            var lc = world.LastingIds.Find(new LastingId(c.Leader));
            if (lc.IsNone || !table.TryResolveNext(lc, out int lslot) || table.Cold(lslot) is not { } lcold) continue;
            var leaderPos = table.Next[lslot].Position;
            var road = TaggedSquad(world, RoadTagOf(c)) ?? MakeRoadSquad(world, town, c, leaderPos);
            if (road is null) continue;
            if (lcold.SquadId != road.Id && Standing(table, lslot, lcold) && MoveTo(world, lc, road, 0))
                Log($"{town.Name}: Caravan {c.Number} set out as squad {road.Id}, led by {lcold.Name}");
            foreach (ulong m in c.Members)
            {
                var mc = world.LastingIds.Find(new LastingId(m));
                if (mc.IsNone || !table.TryResolveNext(mc, out int mslot) || table.Cold(mslot) is not { } mcold) continue;
                if (mcold.SquadId == road.Id || !Standing(table, mslot, mcold) || _bedHealing.ContainsKey(m)) continue;
                var mpos = table.Next[mslot].Position;
                if (Vector2.Distance(new Vector2(mpos.X, mpos.Z), new Vector2(leaderPos.X, leaderPos.Z)) > RoadJoinRange) continue;
                if (MoveTo(world, mc, road)) Log($"{town.Name}: {mcold.Name} walks with Caravan {c.Number}");
            }
            foreach (ulong a in c.Animals)
            {
                var ac = world.LastingIds.Find(new LastingId(a));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || table.Cold(aslot) is not { } acold) continue;
                if (acold.SquadId == road.Id || !Standing(table, aslot, acold)) continue;
                var apos = table.Next[aslot].Position;
                if (Vector2.Distance(new Vector2(apos.X, apos.Z), new Vector2(leaderPos.X, leaderPos.Z)) > RoadJoinRange) continue;
                if (MoveTo(world, ac, road)) Log($"{town.Name}: {acold.Name} walks with Caravan {c.Number}");
            }
        }

        // Every road squad with anyone in it, its caravan on the road, at home or deleted.
        _roadSquads.Clear();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Members.Count > 0 && squad.Faction == world.Player.Faction
                && squad.ModTags.TryGetValue(ModId, out string? tag) && tag.StartsWith(RoadTag, StringComparison.Ordinal))
                _roadSquads.Add(squad);
        foreach (var road in _roadSquads)
        {
            if (ParseRoadTag(road.ModTags[ModId]) is not { } at || FindTown(world, at.Town) is not { } town) continue;
            var caravan = FindCaravan(at.Town, at.Number);
            KeepRoadLeader(world, town, at.Town, at.Number, caravan, road);
            if (caravan is null || !OnRoad(caravan)) SendRoadHome(world, town, at.Town, at.Number, road);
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
    Squad? MakeRoadSquad(World world, PlayerTown town, Caravan c, Vector3 at)
    {
        if (_ai is null || _player is null) return null;
        var squad = SquadManagement.NewSquad(world, _data.Db, at, "Fiefdom");
        squad.Name = $"{town.Name} Caravan {c.Number}";
        squad.ModTags[ModId] = RoadTagOf(c);
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
        _ai.Inputs(world, ai);
        _player.Inputs(world, [new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick }, new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick }]);
        GiveTownSquadOptions(world, squad, "caravan");
        Log($"{town.Name}: road squad {squad.Id} made for Caravan {c.Number}");
        return squad;
    }

    /// <summary>
    /// The road squad's leader: its trader while in it and standing, else the first of the caravan's own guards in it standing (the interim
    /// leader). Nobody else in the squad (someone taken off the line mid-run, or an animal) ever leads. The news says once when a guard takes over, also when
    /// the game itself moved them to the front (it does when a leader dies, not when one is knocked out).
    /// </summary>
    void KeepRoadLeader(World world, PlayerTown town, string key, int number, Caravan? caravan, Squad road)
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
        TownOf(key).Tell(world.GameHours, traderIn && traderDown
            ? $"{wc.Name} leads Caravan {number} while its trader is down"
            : $"{wc.Name} leads Caravan {number} home");
        Log($"{town.Name}: {wc.Name} leads Caravan {number} (interim)");
    }

    /// <summary>
    /// A road squad whose caravan is home (or gone): each member inside the town goes back to Fiefdom's own squad of the home (or guardhouse)
    /// they live in, taking an even share of the road purse (animals take none and go back to the town's animal squad); one whose home is gone
    /// moves into a home with a free bed (any home for a robot); with none, they stay in the road squad and the news says so once. Members
    /// still outside walk home: caravan people and caravan animals by their own lines' steps, anyone else (taken off the line mid-run) from here.
    /// </summary>
    void SendRoadHome(World world, PlayerTown town, string key, int number, Squad road)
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
            if (!InTown(pos, town))
            {
                if (!_traders.ContainsKey(id) && !_caravanGuards.ContainsKey(id) && !(animal && IsCaravanAnimal(townAnimal!)))
                    OrderStrandedCaravanMemberHome(world, town, id, m, slot, cold, pos);
                continue;
            }
            if (animal)
            {
                if (AnimalSquad(world, town, TownOf(key)) is { } herd && MoveTo(world, m, herd))
                {
                    Log($"{town.Name}: {townAnimal!.Name} home from Caravan {number}");
                    _dirty = true;
                }
                continue;
            }
            if (!_residents.TryGetValue(id, out var r)) continue;
            var home = OwnSquadOfHome(world, r.Home);
            if (home is null)
            {
                var homes = Homes(world, town);
                var free = IsRobot(cold) ? homes.OrderBy(h => h.Members).FirstOrDefault() : homes.FirstOrDefault(h => h.Free > 0);
                if (free is not null && HomeSquad(world, town, free) is { } made)
                {
                    home = made;
                    _residents[id] = r with { Home = free.Site.Id };
                    TownOf(r.Town).Tell(world.GameHours, $"{r.Name}'s home is gone; they now live in the {free.Site.Name}");
                }
            }
            if (home is null)
            {
                if (_roadHomeless.Add(id))
                {
                    TownOf(r.Town).Tell(world.GameHours, $"{r.Name} came back with Caravan {number} but has no home to go to: build a bed in a building residents live in");
                    _dirty = true;
                }
                continue;
            }
            long share = people > 0 ? road.Money / people : 0;
            if (!MoveTo(world, m, home)) continue;
            people--;
            road.Money -= share;
            home.Money += share;
            _roadHomeless.Remove(id);
            Log($"{town.Name}: {r.Name} home from Caravan {number}{(share > 0 ? $", bringing {share} cats" : "")}");
            _dirty = true;
        }
    }

    /// <summary>
    /// Fiefdom's own squad of a home or guardhouse: tagged for it and not a squad another mod lends the town (lent squads carry the same tag).
    /// </summary>
    Squad? OwnSquadOfHome(World world, string site)
    {
        string home = HomeTag + site, guards = GuardTag + site;
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Faction == world.Player.Faction && !_lent.ContainsKey(squad.Id)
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
