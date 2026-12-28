using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// What role a settled town animal currently holds.
/// </summary>
public enum AnimalRole : byte
{
    Free = 0,
    Guard = 1,
    Pack = 2,
    CaravanGuard = 3,
    ModJob = 4,
}

/// <summary>
/// One settled town animal (saved in format 22).
/// </summary>
public sealed class TownAnimal
{
    public required string Town { get; init; }
    public required string Name { get; set; }
    public AnimalRole Role { get; set; }
    public bool FromPlayer { get; init; }
    public string ModJobSite { get; set; } = "";
    public int ModJobType { get; set; }

    public void Write(BinaryWriter w)
    {
        w.Write(Town);
        w.Write(Name);
        w.Write((byte)Role);
        w.Write(FromPlayer);
        w.Write(ModJobSite);
        w.Write(ModJobType);
    }

    public static TownAnimal Read(BinaryReader r) => new()
    {
        Town = r.ReadString(),
        Name = r.ReadString(),
        Role = (AnimalRole)r.ReadByte(),
        FromPlayer = r.ReadBoolean(),
        ModJobSite = r.ReadString(),
        ModJobType = r.ReadInt32(),
    };

    public void Hash(ref StateHasher h)
    {
        h.Add(Rng.StableHash(Town));
        h.Add(Rng.StableHash(Name));
        h.Add((int)Role);
        h.Add(FromPlayer ? 1 : 0);
        h.Add(Rng.StableHash(ModJobSite));
        h.Add(ModJobType);
    }
}

/// <summary>Sets a town's separate animal cap (0: no animals).</summary>
public sealed record SetAnimalCap(int Town, int Cap) : SettlerCommand, IPausedCommand;

/// <summary>Assigns a settled town animal to a role (or clears its role back to Free).</summary>
public sealed record SetAnimalRole(int Town, CharacterId Animal, AnimalRole Role, string Site = "", int JobType = 0) : SettlerCommand, IPausedCommand;

/// <summary>Returns a player-settled town animal back to a controllable player squad.</summary>
public sealed record ReclaimAnimal(CharacterId Animal) : SettlerCommand, IPausedCommand;

/// <summary>Dismisses a settled town animal from the town and player faction.</summary>
public sealed record EvictAnimal(CharacterId Animal) : SettlerCommand, IPausedCommand;

/// <summary>For testing: spawns a live Pack Bull in the player's squad right inside the town so town animals can be tested headlessly.</summary>
public sealed record SpawnTestAnimal(int Town, string CharacterRecord = "41790-gamedata.base") : SettlerCommand;

public sealed partial class FiefdomSystem
{
    #region Town animals and beast handlers

    /// <summary>Claimed job row for town Beast handlers (feeding, animal feeders, healing/repairing, and beast training). Permanent: never renumber.</summary>
    public const int BeastHandlerRow = 7319;

    /// <summary>Squad mod-tag prefix for a town's autonomous animal squad.</summary>
    const string AnimalTag = "animals:";

    /// <summary>Work tab line key prefixes for beast handlers and town animal roles.</summary>
    public const string HandlerLine = "handlers|";
    public const string GuardAnimalLine = "guard-animals|";
    public const string PackAnimalLine = "pack-animals|";
    public const string CaravanAnimalLine = "caravan-animals|";
    public const string AnimalOfferLine = "animal-offer|";

    /// <summary>Title and uniform key for Beast handlers.</summary>
    public const string HandlerTitleKey = "handler";

    /// <summary>Town animals by lasting id (saved in format 22).</summary>
    readonly SortedDictionary<ulong, TownAnimal> _animals = [];

    /// <summary>Beast handlers (resident lasting id -> town key; saved in format 22).</summary>
    readonly SortedDictionary<ulong, string> _handlers = [];

    enum HandlerTask : byte { None = 0, FeedAnimal = 1, FillFeeder = 2, TrainAnimal = 3 }

    sealed class HandlerRound
    {
        public HandlerTask Task;
        public CharacterId Target;
        public List<CharacterId>? FeedQueue;
        public readonly Dictionary<string, int> CarriedFeed = new(StringComparer.Ordinal);
        public string? BoxId;
        public string? FeederId;
        public int PlannedUnits = 1;
        public bool HasFood;
        public long StartedTick;
        public long LastWalkTick;
        public long WalkLimit;
    }

    readonly Dictionary<ulong, HandlerRound> _handlerRounds = [];
    readonly Dictionary<(ulong Id, string BoxId), long> _animalBoxSkip = [];
    readonly Dictionary<ulong, long> _animalTrainedTick = [];
    readonly Dictionary<ulong, List<string>> _packManifests = [];
    bool _packCargoRepairPending = true;

    static readonly StatsEnumerated[] BeastTrainStats =
    [
        StatsEnumerated.MeleeAttack,
        StatsEnumerated.MeleeDefence,
        StatsEnumerated.Toughness,
        StatsEnumerated.Athletics,
        StatsEnumerated.Strength,
    ];

    /// <summary>Number of settled town animals in <paramref name="townKey"/>.</summary>
    int AnimalsOf(string townKey) => _animals.Count(a => a.Value.Town == townKey);

    /// <summary>How many Beast handler places a town offers (1 per 4 animals, at least 1 when AnimalCap > 0 or town has animals).</summary>
    int HandlerPlaces(TownState state)
    {
        int count = AnimalsOf(state.Key);
        if (count == 0 && state.AnimalCap <= 0) return 0;
        return Math.Max(1, (count + 3) / 4);
    }

    int EffectiveHandlerPlaces(TownState state)
    {
        int all = HandlerPlaces(state);
        return PlacesLimit(state.Key, HandlerLine + state.Key) is { } lim ? Math.Min(all, lim) : all;
    }

    /// <summary>Whether an animal is wearing a backpack in its backpack_attach section.</summary>
    static bool HasBackpack(CharacterCold cold) =>
        cold.Inventory is { } inv && inv.Items.Any(i => i.Section == "backpack_attach");

    /// <summary>Whether a character is a robotic race (organic = false, needs no food).</summary>
    static bool IsRoboticAnimal(CharacterCold cold) => cold.Race is { IsRobot: true };

    /// <summary>Extra food reserve for organic town animals in <paramref name="townKey"/>, scaled by each animal's racial hunger rate.</summary>
    int AnimalFoodReserve(World world, string townKey)
    {
        int perHead = FiefdomSettings.Current.FoodKeptPerResident;
        if (perHead <= 0 || _animals.Count == 0) return 0;
        var table = world.Characters;
        int total = 0;
        foreach (var (id, a) in _animals)
        {
            if (a.Town != townKey) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (IsRoboticAnimal(cold)) continue;
            float rate = MathF.Max(1f, cold.Race?.HungerRate ?? 1f);
            total += (int)MathF.Ceiling(perHead * rate);
        }
        return total;
    }

    /// <summary>
    /// Returns a non-lent autonomous town animal squad with room under the game's per-squad size limit, creating chunk 1
    /// (<c>animals:&lt;town&gt;</c>) or an overflow chunk (<c>animals:&lt;town&gt;#2</c>, ...) when existing chunks are full.
    /// </summary>
    Squad? AnimalSquad(World world, PlayerTown town, TownState state)
    {
        if (_ai is null || _player is null) return null;
        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        var existing = new List<Squad>();
        bool hasChunk1 = false;
        int maxChunk = 1;
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || sq.Faction != town.Owner || IsLentSquad(sq.Id)) continue;
            if (!sq.ModTags.TryGetValue(ModId, out string? t)) continue;
            if (ParseChunkedTag(t, AnimalTag, out int chunk) != state.Key) continue;
            existing.Add(sq);
            if (chunk == 1) hasChunk1 = true;
            if (chunk > maxChunk) maxChunk = chunk;
        }
        existing.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Members.Count < maxSquad)
            {
                EnsureTownSquadPlayerFlags(world, existing[i], ownPurse: false, optionsKind: "animal");
                return existing[i];
            }
        }

        string tag = !hasChunk1 ? AnimalTag + state.Key : $"{AnimalTag}{state.Key}#{maxChunk + 1}";
        var center = Centre(town);
        var created = MpBridge.NewSquad(world, town.Owner, _data.Db, new Vector3(center.X, 0f, center.Y), "Fiefdom");
        if (created is null) return null;
        created.Name = $"{town.Name} animals";
        created.ModTags[ModId] = tag;
        SendAiForSquad(world, created, new SetSquadAutonomy(created.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick });
        EnsureTownSquadPlayerFlags(world, created, ownPurse: false, optionsKind: "animal");
        return created;
    }

    bool HandleAnimalCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetAnimalCap cap:
                if (world.Buildings.FindTown(cap.Town) is { } capTown && IsFiefdom(world, capTown) && KeyOf(capTown) is { } capKey)
                {
                    var st = TownOf(capKey);
                    st.AnimalCap = Math.Clamp(cap.Cap, 0, 50);
                    _dirty = true;
                }
                return true;

            case SetAnimalRole role:
                ApplySetAnimalRole(world, role);
                return true;

            case ReclaimAnimal reclaim:
                ApplyReclaimAnimal(world, reclaim.Animal, reclaim);
                return true;

            case EvictAnimal evict:
                ApplyEvictAnimal(world, evict.Animal);
                return true;

            case SpawnTestAnimal spawn:
                ApplySpawnTestAnimal(world, spawn);
                return true;

            case AddWorker add when add.Line.StartsWith(HandlerLine, StringComparison.Ordinal):
                AssignHandler(world, add.Town, add.Character);
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(HandlerLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is { } ht && KeyOf(ht) is { } hKey)
                {
                    ulong last = _handlers.Where(h => h.Value == hKey).Select(h => h.Key).DefaultIfEmpty(0UL).Last();
                    if (last != 0) StopHandler(world, last);
                }
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var hid and not 0 && _handlers.ContainsKey(hid):
                StopHandler(world, hid);
                return true;

            case AddWorker add when TryParseAnimalLine(add.Line, out var aRole, out string offerSite, out int offerJob):
                AssignAnimalToLine(world, add.Town, add.Character, aRole, offerSite, offerJob);
                return true;

            case RemoveWorker remove when TryParseAnimalLine(remove.Line, out var rRole, out string rSite, out int rJob):
                if (world.Buildings.FindTown(remove.Town) is { } at && KeyOf(at) is { } aKey)
                {
                    ulong last = _animals.Where(a => a.Value.Town == aKey && a.Value.Role == rRole
                            && (rRole != AnimalRole.ModJob || (a.Value.ModJobSite == rSite && a.Value.ModJobType == rJob)))
                        .Select(a => a.Key).DefaultIfEmpty(0UL).Last();
                    if (last != 0) ClearAnimalRole(world, last);
                }
                return true;
        }
        return false;
    }

    static bool TryParseAnimalLine(string line, out AnimalRole role, out string site, out int jobType)
    {
        site = "";
        jobType = 0;
        if (line.StartsWith(GuardAnimalLine, StringComparison.Ordinal)) { role = AnimalRole.Guard; return true; }
        if (line.StartsWith(PackAnimalLine, StringComparison.Ordinal)) { role = AnimalRole.Pack; return true; }
        if (line.StartsWith(CaravanAnimalLine, StringComparison.Ordinal)) { role = AnimalRole.CaravanGuard; return true; }
        if (line.StartsWith(AnimalOfferLine, StringComparison.Ordinal))
        {
            // Format: animal-offer|<siteId>|<jobType>
            string rest = line[AnimalOfferLine.Length..];
            int sep = rest.LastIndexOf('|');
            if (sep > 0 && int.TryParse(rest[(sep + 1)..], out jobType))
            {
                site = rest[..sep];
                role = AnimalRole.ModJob;
                return true;
            }
        }
        role = AnimalRole.Free;
        return false;
    }

    /// <summary>Settles one of the player's own animals standing in <paramref name="town"/> into the town's animal squad.</summary>
    void SettleAnimal(World world, PlayerTown town, TownState state, CharacterId character, SimCommand? source = null)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false } cold || cold.Faction != town.Owner || !SquadRegistry.IsAnimal(cold)) return;
        if (world.Squads.Find(cold.SquadId) is not { Independent: false, Dead: false } fromSquad || fromSquad.Faction != town.Owner) return;

        ulong id = world.LastingIds.GetOrGive(character).Value;
        if (_animals.ContainsKey(id)) return;

        var at = table.Next[slot].Position;
        if (Vector2.Distance(new Vector2(at.X, at.Z), Centre(town)) > town.Radius) return;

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
        if (state.AnimalCap <= 0)
        {
            PostFactionMessage(world, town.Owner, $"{town.Name}'s Animal cap is 0: raise it on the Settlers tab to settle animals.");
            return;
        }
        if (AnimalsOf(state.Key) >= state.AnimalCap)
        {
            PostFactionMessage(world, town.Owner, $"{town.Name} is at its animal cap ({state.AnimalCap}).");
            return;
        }

        if (AnimalSquad(world, town, state) is not { } squad) return;
        if (_production is not null)
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                SendProductionForChar(world, character, new RemoveJob(character, i) { Tick = world.Tick });
        TaskStart.End(world, slot, TaskEnd.Stopped);
        cold.Orders |= CharacterOrders.Jobs;
        MpBridge.RemoveFromSelections(world, town.Owner, character);

        if (!MoveTo(world, character, squad))
        {
            PostFactionMessage(world, town.Owner, $"{cold.Name} could not move into {town.Name}'s animals.");
            return;
        }

        _animals[id] = new TownAnimal { Town = state.Key, Name = cold.Name, Role = AnimalRole.Free, FromPlayer = true };
        string actor = source is not null ? ActorPrefix(world, source) : "";
        state.Tell(world.GameHours, $"{actor}{cold.Name} settled in {town.Name}");
        Log($"{town.Name}: animal {cold.Name} settled from player squad (robot={IsRoboticAnimal(cold)}, backpack={HasBackpack(cold)})");
        _dirty = true;
    }

    void ApplyReclaimAnimal(World world, CharacterId animal, SimCommand? source = null)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(animal, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false, LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_animals.TryGetValue(id, out var rec) || !rec.FromPlayer) return;

        int ownerIndex = TownOwnerIndex(world, rec.Town);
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
        if (target is null) { PostFactionMessage(world, ownerIndex, "All of your controllable squads are full."); return; }

        ClearAnimalJobs(world, slot, cold);
        if (!MoveTo(world, animal, target)) return;

        _animals.Remove(id);
        _packManifests.Remove(id);
        _animalTrainedTick.Remove(id);
        _animalTetherWalk.Remove(id);
        string actor = source is not null ? ActorPrefix(world, source) : "";
        TownOf(rec.Town).Tell(world.GameHours, $"{actor}{cold.Name} rejoined {target.Name}");
        Log($"{rec.Town}: animal {cold.Name} reclaimed into player squad {target.Name}");
        _dirty = true;
    }

    void ApplyEvictAnimal(World world, CharacterId animal)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(animal, out int slot) || table.Cold(slot) is not { LastingId.IsNone: false } cold || !IsHumanMember(world, cold)) return;
        ulong id = cold.LastingId.Value;
        if (!_animals.TryGetValue(id, out var rec)) return;
        int ownerFaction = TownOwnerIndex(world, rec.Town);
        if (cold.Faction != ownerFaction) return;

        ClearAnimalJobs(world, slot, cold);
        DismissMember(world, animal, ownerFaction);
        if (cold.Faction == ownerFaction) return;

        _animals.Remove(id);
        _packManifests.Remove(id);
        _animalTrainedTick.Remove(id);
        _animalTetherWalk.Remove(id);
        TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} left the town");
        Log($"{rec.Town}: animal {cold.Name} evicted");
        _dirty = true;
    }

    void AssignAnimalToLine(World world, int townNum, CharacterId animal, AnimalRole role, string site, int jobType)
    {
        if (world.Buildings.FindTown(townNum) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        ulong id = 0;
        if (animal.IsNone)
        {
            id = _animals.Where(a => a.Value.Town == key && a.Value.Role == AnimalRole.Free).Select(a => a.Key).FirstOrDefault();
        }
        else if (world.Characters.TryResolveNext(animal, out int s) && world.Characters.Cold(s) is { LastingId.IsNone: false } c)
        {
            id = c.LastingId.Value;
        }
        if (id == 0 || !_animals.TryGetValue(id, out var rec) || rec.Town != key) return;
        ApplySetAnimalRole(world, new SetAnimalRole(townNum, world.LastingIds.Find(new LastingId(id)), role, site, jobType) { Tick = world.Tick });
    }

    void ApplySetAnimalRole(World world, SetAnimalRole cmd)
    {
        if (cmd.Animal.IsNone || !world.Characters.TryResolveNext(cmd.Animal, out int slot)
            || world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_animals.TryGetValue(id, out var rec)) return;

        ClearAnimalJobs(world, slot, cold);
        _animalTetherWalk.Remove(id);
        rec.Role = cmd.Role;
        rec.ModJobSite = cmd.Role == AnimalRole.ModJob ? cmd.Site : "";
        rec.ModJobType = cmd.Role == AnimalRole.ModJob ? cmd.JobType : 0;
        if (cmd.Role == AnimalRole.ModJob && cmd.JobType != 0 && cmd.Site.Length > 0)
        {
            cold.Orders |= CharacterOrders.Jobs;
            cold.Jobs.Add(new PermaJob((TaskType)cmd.JobType, cmd.Site));
            DecisionSystem.Request(cold);
        }
        Log($"{rec.Town}: animal {rec.Name} role set to {rec.Role}");
        _dirty = true;
    }

    void ClearAnimalRole(World world, ulong id)
    {
        if (!_animals.TryGetValue(id, out var rec)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            ClearAnimalJobs(world, slot, cold);
        _animalTetherWalk.Remove(id);
        rec.Role = AnimalRole.Free;
        rec.ModJobSite = "";
        rec.ModJobType = 0;
        Log($"{rec.Town}: animal {rec.Name} returned to free roaming");
        _dirty = true;
    }

    static void ClearAnimalJobs(World world, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        cold.Jobs.Clear();
    }

    /// <summary>For testing: moves a live animal into the player's first controllable squad inside <paramref name="cmd"/>'s town.</summary>
    void ApplySpawnTestAnimal(World world, SpawnTestAnimal cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town)) return;
        var playerSquad = world.Squads.All.FirstOrDefault(s => !s.Dead && !s.Independent && s.Faction == town.Owner);
        if (playerSquad is null) return;
        var table = world.Characters;
        CharacterId picked = CharacterId.None;
        int pickedSlot = -1;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false, Medical: { Dead: false, Incapacitated: false } } c || IsHumanMember(world, c)) continue;
            if (!SquadRegistry.IsAnimal(c)) continue;
            picked = table.IdOf(s);
            pickedSlot = s;
            break;
        }
        if (picked.IsNone || pickedSlot < 0)
        {
            if (_population is not null)
            {
                string? tmplId = null;
                int faction = -1;
                foreach (var rec in _data.Db.OfType(Meitou.Data.Fcs.FcsRecordType.SquadTemplate))
                {
                    var st = Meitou.Data.Gameplay.SquadTemplate.From(rec);
                    if (st.Animals.Count > 0 && st.Leader is null && st.Squad.Count == 0)
                    {
                        int f = _data.SpawnFactionOf(st);
                        if (f >= 0) { tmplId = st.Id; faction = f; break; }
                    }
                }
                if (tmplId is not null)
                {
                    var centre = Centre(town);
                    int pid = Spawns.Platoon(_population, world, faction, tmplId, NearestSite(centre), centre, 20f, 80f, 0);
                    Log($"{town.Name}: spawned animal platoon {pid} ({tmplId}) near town for testing; run again once loaded");
                    return;
                }
            }
            Log($"{town.Name}: no live animal found in world for testing");
            return;
        }
        var pos = playerSquad.Members.Count > 0 && table.TryResolveNext(playerSquad.Members[0], out int ms)
            ? table.Next[ms].Position + new Vector3(12f, 0f, 0f)
            : new Vector3(Centre(town).X + 20f, 0f, Centre(town).Y + 20f);
        table.Next[pickedSlot].Position = pos;
        if (_population is null || !MpBridge.JoinPlayerSquad(world, _population, _data, picked, playerSquad)) return;
        Log($"{town.Name}: recruited test animal {table.Cold(pickedSlot)?.Name ?? "animal"} ({picked}) into {playerSquad.Name} (testing)");
        _dirty = true;
    }

    void AssignHandler(World world, int townNum, CharacterId character)
    {
        if (world.Buildings.FindTown(townNum) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (_handlers.Count(h => h.Value == key) >= EffectiveHandlerPlaces(state)) return;

        string hLine = HandlerLine + key;
        ulong id = character.IsNone ? FirstEligibleIdle(world, key, hLine) : ResidentLasting(world, character);
        if (id == 0 || _residents[id].Town != key || _handlers.ContainsKey(id) || (character.IsNone && IsGuard(id))
            || !EligibleForLine(world, key, hLine, id)) return;
        if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? bhWhy))
        {
            if (bhWhy is not null) PostFactionMessage(world, town.Owner, bhWhy);
            return;
        }
        if (!EnsureOffGuardDuty(world, town, id)) return;

        ClearOtherRoles(world, id);
        _handlers[id] = key;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            cold.Orders |= CharacterOrders.Jobs;
            if (!cold.Jobs.Any(j => j.Type == (TaskType)BeastHandlerRow))
                cold.Jobs.Add(new PermaJob((TaskType)BeastHandlerRow, ""));
        }
        state.Tell(world.GameHours, $"{_residents[id].Name} is now a beast handler");
        Log($"{town.Name}: {_residents[id].Name} is a beast handler");
        _dirty = true;
    }

    void StopHandler(World world, ulong id)
    {
        if (!_handlers.Remove(id, out string? key)) return;
        _handlerRounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            CancelButcherRound(world, id, slot, cold, dropRow: true);
            HandInJobUniform(world, cold, key, HandlerTitleKey);
            DropRow(world, slot, cold, BeastHandlerRow);
        }
        else
        {
            CancelButcherRound(world, id);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a beast handler");
        _dirty = true;
    }

    void PayHandlers(World world)
    {
        IReadOnlySet<LastingId>? kept = null;
        foreach (var (id, key) in _handlers.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _handlers.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                if (kept.Contains(new LastingId(id))) continue;
                _handlers.Remove(id);
                _handlerRounds.Remove(id);
                continue;
            }
            if (!world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive
                || world.Characters.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                _handlers.Remove(id);
                _handlerRounds.Remove(id);
                continue;
            }
            if (!ShouldFiefdomPay(world, id)) continue;
            int wage = WorkerShiftWageOf(key) * 2;
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{r.Name} was paid and tends beasts again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
                StopHandler(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid))
            {
                TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
            }
        }
    }

    /// <summary>
    /// Counts player-packed trade goods in a pack animal's worn backpack matching <paramref name="allowed"/> (excluding weapons/armour, worth at
    /// least <see cref="TraderMinUnitValue"/>, keeping up to 2 food items for the animal's road rations).
    /// </summary>
    static bool IsPackSupplyItem(ItemInstance item) =>
        IsFirstAidKit(item) || (item.ItemFunction == ItemInfo.SplintKitFunction && item.Charges > 0f) || IsRobotRepairKit(item);

    int CountPackAnimalTradeGoods(Inventory inv, Goods allowed, bool isRobot = false)
    {
        Goods bagAllowed = allowed & ~(Goods.Weapons | Goods.Armour);
        if (bagAllowed == Goods.None || inv.Backpack?.Contents is not { } bag) return 0;
        int keepFoodItems = isRobot ? 0 : 2;
        float keepFoodNutr = isRobot ? 0f : 150f;
        int units = 0;
        foreach (var item in bag.Items)
        {
            if (PriceOf(item) < TraderMinUnitValue) continue;
            if ((KindOf(item) & bagAllowed) == 0) continue;
            if (IsPackSupplyItem(item)) continue;
            int qty = item.Quantity;
            if (KindOf(item) == Goods.Food && (keepFoodItems > 0 || keepFoodNutr > 0f))
            {
                float per = MathF.Max(item.Charges, 1f);
                int byNutr = keepFoodNutr > 0f ? (int)MathF.Ceiling(keepFoodNutr / per) : 0;
                int save = Math.Min(qty, Math.Max(keepFoodItems, byNutr));
                keepFoodItems = Math.Max(0, keepFoodItems - save);
                keepFoodNutr = MathF.Max(0f, keepFoodNutr - save * per);
                qty -= save;
            }
            units += qty;
        }
        return units;
    }

    /// <summary>
    /// Counts player-packed and existing manifest trade goods currently carried by alive, in-town Pack animals of <paramref name="town"/>,
    /// without double-counting manifest items that also match <see cref="TownState.TraderGoods"/>.
    /// </summary>
    int CountInTownPackAnimalCargo(World world, PlayerTown town, TownState state, ulong trader)
    {
        int total = 0;
        var table = world.Characters;
        Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack || !PackOfTrader(aid, trader)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (!InTown(table.Next[aslot].Position, town)) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } inv } acold || acold.Faction != town.Owner) continue;
            if (!HasBackpack(acold)) continue;
            PrunePackManifest(aid, inv);

            var manifestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (_packManifests.TryGetValue(aid, out var pm))
            {
                total += pm.Count;
                foreach (string r in pm) manifestCounts[r] = manifestCounts.GetValueOrDefault(r) + 1;
            }
            if (bagAllowed != Goods.None && inv.Backpack?.Contents is { } bag)
            {
                int keepFood = IsRoboticAnimal(acold) ? 0 : 2;
                foreach (var item in bag.Items)
                {
                    int qty = item.Quantity;
                    if (manifestCounts.TryGetValue(item.Record, out int used) && used > 0)
                    {
                        int sub = Math.Min(used, qty);
                        manifestCounts[item.Record] = used - sub;
                        qty -= sub;
                    }
                    if (qty <= 0) continue;
                    if (PriceOf(item) < TraderMinUnitValue || (KindOf(item) & bagAllowed) == 0) continue;
                    if (KindOf(item) == Goods.Food && keepFood > 0)
                    {
                        int save = Math.Min(keepFood, qty);
                        keepFood -= save;
                        qty -= save;
                    }
                    total += qty;
                }
            }
        }
        return total;
    }

    /// <summary>Prunes stale manifest entries for <paramref name="animalId"/> if items were removed from the animal between trips.</summary>
    void PrunePackManifest(ulong animalId, Inventory inv)
    {
        if (!_packManifests.TryGetValue(animalId, out var manifest) || manifest.Count == 0) return;
        var present = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var it in inv.Items)
            if (it.Section == "main" && it.Quantity > 0) present[it.Record] = present.GetValueOrDefault(it.Record) + it.Quantity;
        if (inv.Backpack?.Contents is { } pbag)
            foreach (var it in pbag.Items)
                if (it.Quantity > 0) present[it.Record] = present.GetValueOrDefault(it.Record) + it.Quantity;
        var kept = new List<string>(manifest.Count);
        foreach (string r in manifest)
        {
            if (present.TryGetValue(r, out int rem) && rem > 0)
            {
                kept.Add(r);
                present[r] = rem - 1;
            }
        }
        manifest.Clear();
        manifest.AddRange(kept);
    }

    /// <summary>
    /// Finds the next eligible in-town Pack animal (conscious, not fighting, not imprisoned, not carried, wearing a backpack, below 40 manifest
    /// units, and not in <paramref name="done"/>) that the trader should physically load from town stock.
    /// </summary>
    (ulong Id, int RemainingCap, Vector3 Pos, string Name)? FindPackAnimalToLoad(World world, PlayerTown town, string townKey, HashSet<ulong> done, ulong trader)
    {
        var table = world.Characters;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != townKey || rec.Role != AnimalRole.Pack || done.Contains(aid) || !PackOfTrader(aid, trader)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            if (!InTown(apos, town)) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } inv } acold || acold.Faction != town.Owner) continue;
            if (!acold.CarriedBy.IsNone || !HasBackpack(acold)) continue;

            PrunePackManifest(aid, inv);
            int current = _packManifests.TryGetValue(aid, out var pm) ? pm.Count : 0;
            if (current >= 40)
            {
                done.Add(aid);
                continue;
            }
            return (aid, 40 - current, apos, rec.Name);
        }
        return null;
    }

    /// <summary>
    /// Physically transfers the items in <see cref="TraderTrip.AnimalLoadBatch"/> from <paramref name="traderInv"/> into pack animal
    /// <paramref name="animalId"/>'s backpack once the trader has walked up to the animal, updating manifests accordingly.
    /// Returns the number of units moved into the animal.
    /// </summary>
    int DepositBatchIntoPackAnimal(World world, ulong animalId, Inventory traderInv, TraderTrip trip)
    {
        var table = world.Characters;
        var ac = world.LastingIds.Find(new LastingId(animalId));
        if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) return 0;
        if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } ainv } acold || !IsHumanMember(world, acold)) return 0;
        if (!acold.CarriedBy.IsNone || !HasBackpack(acold)) return 0;

        if (ainv.Backpack?.Contents is not { } bagInv) return 0;
        var manifest = _packManifests.TryGetValue(animalId, out var m) ? m : _packManifests[animalId] = [];
        int capLeft = Math.Max(0, 40 - manifest.Count);
        if (capLeft <= 0) return 0;

        var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string r in trip.AnimalLoadBatch) wanted[r] = wanted.GetValueOrDefault(r) + 1;

        int movedTotal = 0;

        void DepositFrom(Inventory src, bool mainOnly)
        {
            for (int i = src.Items.Count - 1; i >= 0 && movedTotal < capLeft; i--)
            {
                var item = src.Items[i];
                if (mainOnly && item.Section != "main") continue;
                if (!wanted.TryGetValue(item.Record, out int need) || need <= 0) continue;
                int want = Math.Min(need, capLeft - movedTotal);
                int moved = ItemMoves.Move(src, item, want, bagInv, "backpack_content");
                if (moved <= 0) continue;
                movedTotal += moved;
                wanted[item.Record] = need - moved;
                for (int k = 0; k < moved; k++)
                {
                    manifest.Add(item.Record);
                    int idx = trip.Manifest.IndexOf(item.Record);
                    if (idx >= 0) trip.Manifest.RemoveAt(idx);
                }
            }
        }

        DepositFrom(traderInv, mainOnly: true);
        if (traderInv.Backpack?.Contents is { } tbag) DepositFrom(tbag, mainOnly: false);

        if (movedTotal > 0)
            Log($"{trip.Town}: trader physically loaded {movedTotal} goods onto pack animal {_animals.GetValueOrDefault(animalId)?.Name ?? animalId.ToString()} (pack total {manifest.Count})");
        return movedTotal;
    }

    /// <summary>
    /// Estimates the sell value of nearby (within 650u) Pack animals' manifest and player-packed backpack goods at a destination shop.
    /// </summary>
    long EstimatePackAnimalCargoValueAtShop(World world, Meitou.Simulation.Trading.Market market, Meitou.Simulation.Trading.Trader terms, TownState state, Vector3 traderPos, int playerFaction, ulong trader)
    {
        const float NearbySq = 650f * 650f;
        long total = 0;
        var table = world.Characters;
        Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack || !PackOfTrader(aid, trader)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            if (Vector2.DistanceSquared(new(apos.X, apos.Z), new(traderPos.X, traderPos.Z)) > NearbySq) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } inv } acold || !IsHumanMember(world, acold)) continue;

            var manifestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (_packManifests.TryGetValue(aid, out var pm))
                foreach (string r in pm) manifestCounts[r] = manifestCounts.GetValueOrDefault(r) + 1;

            bool robotPack = IsRoboticAnimal(acold);
            void ScoreBox(Inventory box, bool mainOnly, bool checkExtra)
            {
                int keepFoodItems = robotPack ? 0 : 2;
                float keepFoodNutr = robotPack ? 0f : 150f;
                foreach (var item in box.Items)
                {
                    if (mainOnly && item.Section != "main") continue;
                    int qty = 0;
                    if (manifestCounts.TryGetValue(item.Record, out int need) && need > 0)
                    {
                        int mQty = Math.Min(need, item.Quantity);
                        manifestCounts[item.Record] = need - mQty;
                        qty += mQty;
                    }
                    int rem = item.Quantity - qty;
                    if (rem > 0 && checkExtra && bagAllowed != Goods.None && !IsPackSupplyItem(item) && PriceOf(item) >= TraderMinUnitValue && (KindOf(item) & bagAllowed) != 0)
                    {
                        int extra = rem;
                        if (KindOf(item) == Goods.Food && (keepFoodItems > 0 || keepFoodNutr > 0f))
                        {
                            float per = MathF.Max(item.Charges, 1f);
                            int byNutr = keepFoodNutr > 0f ? (int)MathF.Ceiling(keepFoodNutr / per) : 0;
                            int save = Math.Min(extra, Math.Max(keepFoodItems, byNutr));
                            keepFoodItems = Math.Max(0, keepFoodItems - save);
                            keepFoodNutr = MathF.Max(0f, keepFoodNutr - save * per);
                            extra -= save;
                        }
                        qty += extra;
                    }
                    if (qty <= 0) continue;
                    long marketStack = market.StackPrice(item, sell: true, terms, playerFaction);
                    long scaled = (long)Math.Round(PriceOf(item) * qty * ShopPriceMultiplier(market, terms, item));
                    total += Math.Max(marketStack, scaled);
                }
            }

            if (inv.Backpack?.Contents is { } bag) ScoreBox(bag, mainOnly: false, checkExtra: true);
            ScoreBox(inv, mainOnly: true, checkExtra: false);
        }
        return total;
    }

    /// <summary>
    /// Finds the nearest conscious, non-fighting, nearby (within <paramref name="maxRange"/>) Pack animal of <paramref name="townKey"/> that still
    /// carries sellable manifest or player-packed backpack goods, excluding any animals already skipped in <paramref name="done"/>.
    /// </summary>
    (ulong Id, Vector3 Pos, string Name)? FindNearbyPackAnimalWithCargo(World world, string townKey, ulong trader, Vector3 fromPos, Goods traderGoods, HashSet<ulong> done, float maxRange = 650f)
    {
        float nearbySq = maxRange * maxRange;
        var table = world.Characters;
        (ulong Id, Vector3 Pos, string Name)? best = null;
        float bestD2 = float.MaxValue;

        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != townKey || rec.Role != AnimalRole.Pack || done.Contains(aid) || !PackOfTrader(aid, trader)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            float d2 = Vector2.DistanceSquared(new(apos.X, apos.Z), new(fromPos.X, fromPos.Z));
            if (d2 > nearbySq) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } inv } acold || !IsHumanMember(world, acold)) continue;
            if (!acold.CarriedBy.IsNone) continue;

            bool hasCargo = false;
            if (_packManifests.TryGetValue(aid, out var pm) && pm.Count > 0)
            {
                var recs = new HashSet<string>(pm, StringComparer.Ordinal);
                foreach (var it in inv.Items)
                    if (it.Section == "main" && recs.Contains(it.Record) && it.Quantity > 0) { hasCargo = true; break; }
                if (!hasCargo && inv.Backpack?.Contents is { } abag)
                    foreach (var it in abag.Items)
                        if (recs.Contains(it.Record) && it.Quantity > 0) { hasCargo = true; break; }
                if (!hasCargo) pm.Clear();
            }
            if (!hasCargo && CountPackAnimalTradeGoods(inv, traderGoods, IsRoboticAnimal(acold)) > 0)
                hasCargo = true;
            if (!hasCargo) continue;

            if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && aid < best.Value.Id))
            {
                best = (aid, apos, rec.Name);
                bestD2 = d2;
            }
        }
        return best;
    }

    /// <summary>
    /// Transfers sellable manifest and player-packed backpack goods from pack animal <paramref name="animalId"/> into the trader's own inventory
    /// (up to <paramref name="maxUnits"/> units) so the trader relays them to the shopkeeper rather than the animal selling directly.
    /// Returns the number of units moved into the trader's inventory.
    /// </summary>
    int PullCargoFromPackAnimal(World world, ulong animalId, Inventory traderInv, TraderTrip trip, Goods traderGoods, int maxUnits)
    {
        var table = world.Characters;
        var ac = world.LastingIds.Find(new LastingId(animalId));
        if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) return 0;
        if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } ainv } acold || !IsHumanMember(world, acold)) return 0;
        if (!acold.CarriedBy.IsNone) return 0;

        int movedTotal = 0;

        // 1. Move town-stock manifest items first (backpack then main).
        if (_packManifests.TryGetValue(animalId, out var manifest) && manifest.Count > 0)
        {
            var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string r in manifest) wanted[r] = wanted.GetValueOrDefault(r) + 1;

            void PullManifestFrom(Inventory src, bool mainOnly)
            {
                for (int i = src.Items.Count - 1; i >= 0 && movedTotal < maxUnits; i--)
                {
                    var item = src.Items[i];
                    if (mainOnly && item.Section != "main") continue;
                    if (!wanted.TryGetValue(item.Record, out int need) || need <= 0) continue;
                    int want = Math.Min(need, maxUnits - movedTotal);
                    int moved = ItemMoves.Move(src, item, want, traderInv, null);
                    if (moved <= 0) continue;
                    movedTotal += moved;
                    trip.CargoUnits += moved;
                    wanted[item.Record] = need - moved;
                    for (int k = 0; k < moved; k++) trip.Manifest.Add(item.Record);
                }
            }

            if (ainv.Backpack?.Contents is { } bag) PullManifestFrom(bag, mainOnly: false);
            PullManifestFrom(ainv, mainOnly: true);

            // Rebuild remaining manifest entries from leftover wanted counts.
            manifest.Clear();
            foreach (var (rec, rem) in wanted)
                for (int k = 0; k < rem; k++) manifest.Add(rec);
        }

        // 2. Move extra player-packed trade goods from the animal's backpack (excluding weapons/armour, keeping 2 food for road rations).
        Goods bagAllowed = traderGoods & ~(Goods.Weapons | Goods.Armour);
        if (movedTotal < maxUnits && bagAllowed != Goods.None && ainv.Backpack?.Contents is { } extraBag)
        {
            int keepFoodItems = IsRoboticAnimal(acold) ? 0 : 2;
            float keepFoodNutr = IsRoboticAnimal(acold) ? 0f : 150f;
            for (int i = extraBag.Items.Count - 1; i >= 0 && movedTotal < maxUnits; i--)
            {
                var item = extraBag.Items[i];
                if (IsPackSupplyItem(item)) continue;
                if (PriceOf(item) < TraderMinUnitValue) continue;
                if ((KindOf(item) & bagAllowed) == 0) continue;
                int avail = item.Quantity;
                if (KindOf(item) == Goods.Food && (keepFoodItems > 0 || keepFoodNutr > 0f))
                {
                    float per = MathF.Max(item.Charges, 1f);
                    int byNutr = keepFoodNutr > 0f ? (int)MathF.Ceiling(keepFoodNutr / per) : 0;
                    int save = Math.Min(avail, Math.Max(keepFoodItems, byNutr));
                    keepFoodItems = Math.Max(0, keepFoodItems - save);
                    keepFoodNutr = MathF.Max(0f, keepFoodNutr - save * per);
                    avail -= save;
                }
                if (avail <= 0) continue;
                int want = Math.Min(avail, maxUnits - movedTotal);
                int moved = ItemMoves.Move(extraBag, item, want, traderInv, null);
                if (moved <= 0) continue;
                movedTotal += moved;
                trip.CargoUnits += moved;
                for (int k = 0; k < moved; k++) trip.Manifest.Add(item.Record);
            }
        }

        return movedTotal;
    }

    void SellFromInventory(World world, string townKey, string destinationId, Inventory target, bool mainOnly, Dictionary<string, int> wanted,
        float bonusFactor, ref long proceeds, ref int soldUnits, Meitou.Simulation.Trading.Market? market = null,
        Meitou.Simulation.Trading.Trader? shopTerms = null,
        List<(string Record, string Name, byte GradeBucket, int Qty, long Cats)>? soldItems = null)
    {
        for (int i = target.Items.Count - 1; i >= 0; i--)
        {
            var item = target.Items[i];
            if (mainOnly && item.Section != "main") continue;
            if (!wanted.TryGetValue(item.Record, out int need) || need <= 0) continue;
            int sell = Math.Min(need, item.Quantity);
            float shopMult = ShopPriceMultiplier(market, shopTerms, item);
            long baseEarned = (long)Math.Round(PriceOf(item) * sell * bonusFactor * shopMult);
            long earned = AskCaravanSale(world, townKey, destinationId, item.Record, sell, baseEarned);
            proceeds += earned;
            soldUnits += sell;
            soldItems?.Add((item.Record, item.Name, GearGradeBucket(item), sell, earned));
            wanted[item.Record] = need - sell;
            if (sell >= item.Quantity) target.Items.RemoveAt(i);
            else item.Quantity -= sell;
        }
    }

    /// <summary>
    /// One-time post-load repair: recovers any items placed into a Pack animal's backpack with the wrong section (e.g. <c>main</c> from 0.5.3) or
    /// into the animal's hidden <c>main</c> grid (from 0.5.2) and places them properly into <c>backpack_content</c> so they are visible and sellable.
    /// </summary>
    void RepairMisplacedPackAnimalCargo(World world)
    {
        if (!_packCargoRepairPending) return;
        _packCargoRepairPending = false;
        var table = world.Characters;
        foreach (var (aid, rec) in _animals)
        {
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (table.Cold(aslot) is not { Inventory: { } ainv } acold || !IsHumanMember(world, acold) || ainv.Backpack?.Contents is not { } bagInv) continue;

            int recovered = 0;
            // 1. Items inside Backpack.Contents with a non-backpack_content section (invisible in the backpack grid UI).
            var wrongSection = bagInv.Items.Where(i => i.Section != "backpack_content" && i.Quantity > 0).ToList();
            foreach (var it in wrongSection)
            {
                bagInv.Remove(it);
                int qty = it.Quantity;
                if (bagInv.AddTo("backpack_content", it))
                {
                    recovered += qty;
                }
                else
                {
                    // Partial fit or full: restore any leftover units so nothing is lost.
                    recovered += qty - it.Quantity;
                    if (it.Quantity > 0) bagInv.Items.Add(it);
                }
            }
            // 2. Non-death items sitting in the animal's hidden main grid.
            var mainItems = ainv.Items.Where(i => i.Section == "main" && !i.Death && i.Quantity > 0).ToList();
            foreach (var it in mainItems)
                recovered += ItemMoves.Move(ainv, it, it.Quantity, bagInv, "backpack_content");

            if (recovered > 0)
                Log($"{rec.Town}: recovered {recovered} misplaced cargo unit(s) into pack animal {rec.Name}'s backpack");
        }
    }

    /// <summary>
    /// Re-attaches any live player animal sitting in a Fiefdom town's autonomous animal or caravan squad whose tracking record
    /// in <see cref="_animals"/> was previously lost (for example, when an older build dropped unloaded town animals).
    /// </summary>
    void RecoverOrphanedTownAnimals(World world)
    {
        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction)) continue;
            if (!squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            string? townKey = ParseAnimalTown(tag) ?? TownOfRoadTag(tag);
            if (townKey is null || !_towns.ContainsKey(townKey)) continue;

            foreach (var member in squad.Members)
            {
                if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { DiedTick: < 0, Medical.Dead: false } cold || !IsHumanMember(world, cold)) continue;
                if (!SquadRegistry.IsAnimal(cold)) continue;

                ulong lid = world.LastingIds.GetOrGive(member).Value;
                if (_animals.ContainsKey(lid)) continue;

                _animals[lid] = new TownAnimal { Town = townKey, Name = cold.Name, Role = AnimalRole.Free, FromPlayer = true };
                Log($"{townKey}: recovered orphaned town animal {cold.Name} from squad {squad.Name}");
                _dirty = true;
            }
        }
    }

    readonly Dictionary<ulong, (long Tick, int Retries, Vector3 Target)> _animalTetherWalk = [];

    bool HoldsExternalAnimalOrder(World world, int slot, ulong id, CharacterCold cold)
    {
        if (!PlayerOrders.Holds(world, slot)) return false;
        if (!_animalTetherWalk.TryGetValue(id, out var tw)) return true;
        return cold.OrderQueue.Front is not { IsMove: true } front
            || Vector2.DistanceSquared(new(front.Point.X, front.Point.Z), new(tw.Target.X, tw.Target.Z)) > 25f;
    }

    Vector3 FindAnimalHomeAnchorSpot(World world, PlayerTown town)
    {
        var centre = Centre(town);
        float maxAnchorDist = MathF.Max(100f, town.Radius * 0.72f - 20f);
        foreach (var (site, _) in TownStock(world, town.Number))
            if (IsAnimalFeeder(site, site.Name) && Vector2.Distance(new(site.Position.X, site.Position.Z), centre) <= maxAnchorDist)
                return site.Position;
        foreach (var home in Homes(world, town))
            if (Vector2.Distance(new(home.Site.Position.X, home.Site.Position.Z), centre) <= maxAnchorDist)
                return home.Site.Position;
        foreach (var barracks in Guardhouses(world, town))
            if (Vector2.Distance(new(barracks.Site.Position.X, barracks.Site.Position.Z), centre) <= maxAnchorDist)
                return barracks.Site.Position;
        return town.Position;
    }

    void OrderAnimalTetherWalk(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, Vector3 apos, Vector3 goal, bool breakCombat, bool pastPerimeter = true)
    {
        byte curTask = world.Characters.Next[slot].Task;
        if (!cold.InCombat && curTask == (byte)CharacterTask.GoTo && cold.WalkEnd == WalkEnd.None && cold.OrderQueue.Front is { IsMove: true })
            return;
        if (!cold.InCombat && curTask is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown)
            return;
        if (!cold.InCombat && !pastPerimeter && curTask != (byte)CharacterTask.Idle
            && cold.Running is { Row: TaskType.AquireFoodAtHomebase or TaskType.GrabOneFood })
            return;
        bool hasRec = _animalTetherWalk.TryGetValue(id, out var rec);
        if (hasRec && world.Tick >= rec.Tick && world.Tick - rec.Tick < 150) return;
        int retries = hasRec && cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished ? rec.Retries + 1 : 0;
        var step = (retries > 0 && retries % 2 == 1) ? UnstuckStep(apos, goal, id, retries) : goal;
        if (breakCombat && cold.InCombat)
            TaskStart.End(world, slot, TaskEnd.Stopped);
        world.GiveOrder(c, TaskType.MoveCusOrdered, point: step);
        var recordedTarget = cold.OrderQueue.Front is { IsMove: true } front ? front.Point : step;
        _animalTetherWalk[id] = (world.Tick, retries, recordedTarget);
    }

    /// <summary>Periodic animal role driver: keeps Guard, Pack, CaravanGuard, and ModJob town animals on their assignments.</summary>
    void StepAnimals(World world)
    {
        if (world.Tick % 60 != 0) return;
        if (world.Tick % 300 == 0) RecoverOrphanedTownAnimals(world);
        if (_animals.Count == 0 && _handlers.Count == 0 && _customJobHolders.Count == 0) return;
        if (_animals.Count > 0) RepairMisplacedPackAnimalCargo(world);

        var table = world.Characters;
        IReadOnlySet<LastingId>? kept = null;
        foreach (var (id, rec) in _animals.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                if (kept.Contains(new LastingId(id))) continue;
                _animals.Remove(id);
                _packManifests.Remove(id);
                _animalTrainedTick.Remove(id);
                _animalTetherWalk.Remove(id);
                _dirty = true;
                continue;
            }
            if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                _animals.Remove(id);
                _packManifests.Remove(id);
                _animalTrainedTick.Remove(id);
                _animalTetherWalk.Remove(id);
                _dirty = true;
                continue;
            }
            if (rec.Name != cold.Name) rec.Name = cold.Name;
            if (_activeConvoyAnimals.Count > 0 && _activeConvoyAnimals.Contains(id))
            {
                _animalTetherWalk.Remove(id);
                continue;
            }

            if (rec.Role == AnimalRole.Free)
            {
                if (cold.Medical is { Incapacitated: false, Crawling: false }
                    && !cold.IsImprisoned && cold.CarriedBy.IsNone && !HoldsExternalAnimalOrder(world, slot, id, cold)
                    && FindTown(world, rec.Town) is { } freeTown)
                {
                    var apos = table.Next[slot].Position;
                    var centre = Centre(freeTown);
                    float dist = Vector2.Distance(new Vector2(apos.X, apos.Z), centre);
                    float hardLeash = freeTown.Radius + 45f;
                    float combatRecall = freeTown.Radius + 90f;
                    float driftRadius = MathF.Max(120f, freeTown.Radius * 0.72f);
                    if (dist > combatRecall)
                        OrderAnimalTetherWalk(world, freeTown, id, c, slot, cold, apos, FindAnimalHomeAnchorSpot(world, freeTown), breakCombat: true, pastPerimeter: true);
                    else if (dist > hardLeash && !cold.InCombat)
                        OrderAnimalTetherWalk(world, freeTown, id, c, slot, cold, apos, FindAnimalHomeAnchorSpot(world, freeTown), breakCombat: false, pastPerimeter: true);
                    else if (dist > driftRadius && !cold.InCombat && table.Next[slot].Task is (byte)CharacterTask.Idle or (byte)CharacterTask.Wander)
                        OrderAnimalTetherWalk(world, freeTown, id, c, slot, cold, apos, FindAnimalHomeAnchorSpot(world, freeTown), breakCombat: false, pastPerimeter: false);
                    else if (dist <= driftRadius)
                        _animalTetherWalk.Remove(id);
                }
                else
                {
                    _animalTetherWalk.Remove(id);
                }
            }
            else if (rec.Role == AnimalRole.Guard)
            {
                CharacterId anchor = FindTownGuardAnchor(world, rec.Town);
                if (!anchor.IsNone && !cold.Jobs.Any(j => j.Type == TaskType.Bodyguard && j.Character == anchor))
                {
                    cold.Jobs.Clear();
                    cold.Orders |= CharacterOrders.Jobs;
                    cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, anchor));
                    cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, anchor));
                    DecisionSystem.Request(cold);
                }
                if (cold.Medical is { Incapacitated: false, Crawling: false }
                    && !cold.IsImprisoned && cold.CarriedBy.IsNone && !HoldsExternalAnimalOrder(world, slot, id, cold)
                    && FindTown(world, rec.Town) is { } guardTown)
                {
                    var apos = table.Next[slot].Position;
                    var centre = Centre(guardTown);
                    float dist = Vector2.Distance(new Vector2(apos.X, apos.Z), centre);
                    float leash;
                    Vector3 recallSpot;
                    if (!anchor.IsNone && table.TryResolveNext(anchor, out int aslot) && table.Next[aslot].Alive)
                    {
                        var anchorPos = table.Next[aslot].Position;
                        float anchorDist = Vector2.Distance(new Vector2(anchorPos.X, anchorPos.Z), centre);
                        leash = MathF.Min(guardTown.Radius + 320f, Math.Max(guardTown.Radius + 120f, anchorDist + 140f));
                        recallSpot = anchorDist <= guardTown.Radius + 45f ? anchorPos : FindAnimalHomeAnchorSpot(world, guardTown);
                    }
                    else
                    {
                        leash = guardTown.Radius + 45f;
                        recallSpot = FindAnimalHomeAnchorSpot(world, guardTown);
                    }
                    if (dist > leash)
                        OrderAnimalTetherWalk(world, guardTown, id, c, slot, cold, apos, recallSpot, breakCombat: true);
                    else
                        _animalTetherWalk.Remove(id);
                }
                else
                {
                    _animalTetherWalk.Remove(id);
                }
            }
            else if (rec.Role is AnimalRole.Pack or AnimalRole.CaravanGuard)
            {
                _animalTetherWalk.Remove(id);
                CharacterId trader = CaravanFollowTarget(world, id);
                var wantTask = rec.Role == AnimalRole.CaravanGuard ? TaskType.Bodyguard : TaskType.StayCloseToTarget;
                if (!trader.IsNone)
                {
                    if (!cold.Jobs.Any(j => j.Type == wantTask && j.Character == trader))
                    {
                        cold.Jobs.Clear();
                        cold.Orders |= CharacterOrders.Jobs;
                        if (rec.Role == AnimalRole.CaravanGuard)
                            cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, trader));
                        cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, trader));
                        DecisionSystem.Request(cold);
                    }
                    // If the follow target is a caravan guard carrying the trader home and this animal stalled idle/wandering behind them, nudge it along.
                    if (table.TryResolveNext(trader, out int tslot)
                        && table.Cold(tslot) is { Carrying.IsNone: false, LastingId.IsNone: false } tcold
                        && _caravanGuards.ContainsKey(tcold.LastingId.Value)
                        && !cold.InCombat && cold.Medical is not { Incapacitated: true }
                        && !cold.IsImprisoned && cold.CarriedBy.IsNone && !PlayerOrders.Holds(world, slot))
                    {
                        var apos = table.Next[slot].Position;
                        var tpos = table.Next[tslot].Position;
                        float distToCarrier = Vector2.Distance(new Vector2(apos.X, apos.Z), new Vector2(tpos.X, tpos.Z));
                        byte curTask = table.Next[slot].Task;
                        if (distToCarrier > 180f && curTask is (byte)CharacterTask.Idle or (byte)CharacterTask.Wander)
                        {
                            var walkRec = _caravanReturnWalk.GetValueOrDefault(id);
                            if (world.Tick - walkRec.Tick >= 150)
                            {
                                int retries = cold.WalkEnd == WalkEnd.Failed ? walkRec.Retries + 1 : 0;
                                var step = (retries > 0 && retries % 2 == 1) ? UnstuckStep(apos, tpos, id, retries) : tpos;
                                world.GiveOrder(c, TaskType.MoveCusOrdered, point: step);
                                _caravanReturnWalk[id] = (world.Tick, retries);
                            }
                        }
                        else if (distToCarrier <= 140f)
                        {
                            _caravanReturnWalk.Remove(id);
                        }
                    }
                    else
                    {
                        _caravanReturnWalk.Remove(id);
                    }
                }
                else
                {
                    if (cold.Jobs.Count > 0)
                        ClearAnimalJobs(world, slot, cold);
                    var apos = table.Next[slot].Position;
                    if (FindTown(world, rec.Town) is { } animalTown && !InTown(apos, animalTown))
                        OrderStrandedCaravanMemberHome(world, animalTown, id, c, slot, cold, apos);
                    else
                        _caravanReturnWalk.Remove(id);
                }
            }
            else if (rec.Role == AnimalRole.ModJob)
            {
                _animalTetherWalk.Remove(id);
                if (rec.ModJobSite.Length == 0 || world.Buildings.Find(rec.ModJobSite) is not { Complete: true, Destroyed: false })
                {
                    ClearAnimalRole(world, id);
                }
                else if (!cold.Jobs.Any(j => j.Type == (TaskType)rec.ModJobType && j.Site == rec.ModJobSite))
                {
                    cold.Orders |= CharacterOrders.Jobs;
                    cold.Jobs.Add(new PermaJob((TaskType)rec.ModJobType, rec.ModJobSite));
                    DecisionSystem.Request(cold);
                }
            }
        }

        StepHandlers(world);
    }

    CharacterId FindTownGuardAnchor(World world, string townKey)
    {
        var state = TownOf(townKey);
        if (state.Captain != 0)
        {
            var cc = world.LastingIds.Find(new LastingId(state.Captain));
            if (!cc.IsNone && world.Characters.TryResolveNext(cc, out int cs) && world.Characters.Next[cs].Alive
                && world.Characters.Cold(cs) is { Medical: { Dead: false, Incapacitated: false } })
                return cc;
        }
        foreach (var (rid, r) in _residents)
        {
            if (r.Town != townKey || !IsGuardOrCustomGuard(rid)) continue;
            var rc = world.LastingIds.Find(new LastingId(rid));
            if (!rc.IsNone && world.Characters.TryResolveNext(rc, out int rs) && world.Characters.Next[rs].Alive
                && world.Characters.Cold(rs) is { Medical: { Dead: false, Incapacitated: false } })
                return rc;
        }
        return CharacterId.None;
    }

    readonly List<(ulong Id, string Key, bool IsCustom)> _handlerStepScratch = [];

    void StepHandlers(World world)
    {
        if (_animalBoxSkip.Count > 0)
            foreach (var (k, until) in _animalBoxSkip.ToList())
                if (until <= world.Tick) _animalBoxSkip.Remove(k);
        if (_handlers.Count == 0 && _customJobHolders.Count == 0) return;
        _handlerStepScratch.Clear();
        foreach (var (hid, hkey) in _handlers) _handlerStepScratch.Add((hid, hkey, false));
        foreach (var (cid, _) in _customJobHolders)
            if (HasCustomDuty(cid, CustomDutyKind.BeastHandler) && _residents.TryGetValue(cid, out var cr))
                _handlerStepScratch.Add((cid, cr.Town, true));
        if (_handlerStepScratch.Count == 0) return;

        var table = world.Characters;
        IReadOnlySet<LastingId>? kept = null;
        foreach (var (id, key, isCustom) in _handlerStepScratch)
        {
            if (!_residents.ContainsKey(id)) { if (!isCustom) _handlers.Remove(id); _handlerRounds.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                _handlerRounds.Remove(id);
                if (kept.Contains(new LastingId(id))) continue;
                if (!isCustom) _handlers.Remove(id);
                continue;
            }
            if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                if (!isCustom) _handlers.Remove(id);
                _handlerRounds.Remove(id);
                continue;
            }
            if (_pay.GetValueOrDefault(id)?.Unpaid > 0 || IsResidentAwayCaptured(world, id, key) || (isCustom && !CustomDutyActive(world, id, CustomDutyKind.BeastHandler)))
            {
                // Unpaid, captured, or off shift: stop now, mid-round too, rather than stand frozen in the job.
                if (_handlerRounds.ContainsKey(id)) EndHandlerRound(world, id, slot, cold);
                if (isCustom) DropRow(world, slot, cold, BeastHandlerRow);
                continue;
            }
            if (FindTown(world, key) is not { } town) continue;

            SyncDutyRow(world, slot, cold, BeastHandlerRow, active: true);

            if (!_handlerRounds.TryGetValue(id, out var round))
            {
                // Built-in handlers finish an active butcher round before starting a new animal care round; custom jobs follow their ordered duty priority.
                if (!CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.BeastHandler : null)) continue;
                round = PlanHandlerRound(world, town, key, id, table.Next[slot].Position, cold.Inventory);
                if (round is not null)
                {
                    if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.BeastHandler);
                    _handlerRounds[id] = round;
                    WakeForDuty(world, c, slot, cold, id);
                }
                else continue;
            }
            else if (!CanContinueAssignedDuty(world, key, id, c, slot, cold))
            {
                continue;
            }
            else if (cold.OrderQueue.Front is { Row: TaskType.UseBed })
            {
                WakeForDuty(world, c, slot, cold, id);
            }

            if (world.Tick - round.StartedTick > 3600)
            {
                EndHandlerRound(world, id, slot, cold);
                continue;
            }

            DriveHandlerRound(world, town, id, slot, cold, round);
        }
    }

    static bool IsValidAnimalFeed(ItemInstance item) =>
        !item.LockedOn && !item.Death && item.Contents is null && item.Charges >= 5f
        && item.ItemFunction is FeedSystem.FoodFunction or FeedSystem.RawFoodFunction;

    static bool IsUsableCarriedAnimalFeed(ItemInstance item) =>
        !item.LockedOn && !item.Death && item.Contents is null && item.Charges > 0.5f
        && item.ItemFunction is FeedSystem.FoodFunction or FeedSystem.RawFoodFunction;

    static bool HasAnimalFeedAnywhere(Inventory inv)
    {
        foreach (var (_, it) in CarriedItems(inv))
            if (IsValidAnimalFeed(it)) return true;
        return false;
    }

    static float AnimalReachFor(CharacterCold? targetCold, bool stopped)
    {
        float fp = targetCold is null ? 0f : MathF.Max(targetCold.FootprintRadius, targetCold.Race?.PathfindFootprintRadius ?? 0f);
        return (stopped ? 50f : 36f) + MathF.Max(0f, fp);
    }

    static bool IsAnimalFeeder(BuildSite site, string baseName) =>
        baseName.Contains("Animal Feeder", StringComparison.OrdinalIgnoreCase)
        || site.Name.Contains("Animal Feeder", StringComparison.OrdinalIgnoreCase);

    (BuildSite Site, Inventory Stock)? PickAnimalFeedBox(World world, PlayerTown town, ulong handlerId, Vector3 from, Inventory handlerInv, string? excludeId = null, Machine? feederMachine = null)
    {
        var needs = MachineNeeds(world, town.Number);
        var stocks = TownStock(world, town.Number);
        Dictionary<string, int>? totals = null;
        if (needs.Count > 0)
        {
            totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, st) in stocks)
                foreach (var it in st.Items)
                    if (IsValidAnimalFeed(it))
                        totals[it.Record] = totals.GetValueOrDefault(it.Record) + it.Quantity;
        }
        var from2 = new Vector2(from.X, from.Z);
        BuildSite? bestSite = null;
        Inventory? bestStock = null;
        bool bestRaw = false;
        bool bestSpare = false;
        long bestVal = long.MaxValue;
        float bestD2 = float.MaxValue;

        foreach (var (site, stock) in stocks)
        {
            if (excludeId is not null && site.Id == excludeId) continue;
            if (_animalBoxSkip.TryGetValue((handlerId, site.Id), out long skipUntil) && skipUntil > world.Tick) continue;
            bool hasAny = false, hasRaw = false, hasSpare = false;
            long minVal = long.MaxValue;
            foreach (var it in stock.Items)
            {
                if (!IsValidAnimalFeed(it) || !HasRoomForItem(handlerInv, it)) continue;
                if (feederMachine is not null && !feederMachine.Data.Accepts(it.Record, it.Type)) continue;
                hasAny = true;
                bool raw = it.ItemFunction == FeedSystem.RawFoodFunction;
                bool spare = needs.Count == 0 || !needs.TryGetValue(it.Record, out int need)
                    || (totals is not null && totals.GetValueOrDefault(it.Record) > need);
                if (raw) hasRaw = true;
                if (spare) hasSpare = true;
                long itVal = PriceOf(it);
                if (itVal < minVal) minVal = itVal;
            }
            if (!hasAny) continue;
            float d2 = Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z));
            bool better = bestSite is null
                || (hasSpare && !bestSpare)
                || (hasSpare == bestSpare && (hasRaw && !bestRaw))
                || (hasSpare == bestSpare && hasRaw == bestRaw && (d2 < bestD2 - 1f
                    || (MathF.Abs(d2 - bestD2) <= 1f && (minVal < bestVal
                        || (minVal == bestVal && StringComparer.Ordinal.Compare(site.Id, bestSite.Id) < 0)))));
            if (better)
            {
                bestSite = site;
                bestStock = stock;
                bestRaw = hasRaw;
                bestSpare = hasSpare;
                bestVal = minVal;
                bestD2 = d2;
            }
        }
        return bestSite is not null && bestStock is not null ? (bestSite, bestStock) : null;
    }

    static int RoundCarriedAnimalFeed(Dictionary<string, int> carried, Inventory inv)
    {
        if (carried.Count == 0) return 0;
        Dictionary<string, int>? byRec = null;
        foreach (var (_, item) in CarriedItems(inv))
        {
            if (IsUsableCarriedAnimalFeed(item) && item.Quantity > 0 && carried.ContainsKey(item.Record))
            {
                byRec ??= new Dictionary<string, int>(StringComparer.Ordinal);
                byRec[item.Record] = byRec.GetValueOrDefault(item.Record) + item.Quantity;
            }
        }
        if (byRec is null) return 0;
        int total = 0;
        foreach (var (rec, qty) in byRec)
            total += Math.Min(qty, carried.GetValueOrDefault(rec));
        return total;
    }

    HandlerRound? PlanHandlerRound(World world, PlayerTown town, string townKey, ulong handlerId, Vector3 handlerPos, Inventory? handlerInv)
    {
        var table = world.Characters;

        // 1. Feed hungry organic town animals inside town from town stock (skip digesting and backpack-fed animals; hungriest first, batched).
        if (handlerInv is not null)
        {
            var hungry = new List<(CharacterId Id, float Hunger)>();
            foreach (var (aid, rec) in _animals)
            {
                if (rec.Town != townKey) continue;
                var ac = world.LastingIds.Find(new LastingId(aid));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
                if (!InTown(table.Next[aslot].Position, town)) continue;
                if (table.Cold(aslot) is not { Medical: { Dead: false, Hunger: < Hungry, Fed: <= 0 } } acold || IsRoboticAnimal(acold)) continue;
                if (acold.Inventory is { } ainv && HasAnimalFeedAnywhere(ainv)) continue;
                if (_handlerRounds.Values.Any(r => r.Task == HandlerTask.FeedAnimal && (r.Target == ac || (r.FeedQueue is { } q && q.Contains(ac))))) continue;
                hungry.Add((ac, acold.Medical.Hunger));
            }
            if (hungry.Count > 0)
            {
                hungry.Sort(static (a, b) =>
                {
                    int cmp = a.Hunger.CompareTo(b.Hunger);
                    return cmp != 0 ? cmp : a.Id.Slot.CompareTo(b.Id.Slot);
                });
                int batchCap = handlerInv.Backpack?.Contents is not null ? 6 : 4;
                var batch = hungry.Take(batchCap).ToList();
                var picked = PickAnimalFeedBox(world, town, handlerId, handlerPos, handlerInv);
                if (picked is not null)
                {
                    var queue = batch.Count > 1 ? batch.Skip(1).Select(x => x.Id).ToList() : null;
                    return new HandlerRound
                    {
                        Task = HandlerTask.FeedAnimal,
                        Target = batch[0].Id,
                        FeedQueue = queue,
                        BoxId = picked.Value.Site.Id,
                        PlannedUnits = batch.Count,
                        HasFood = false,
                        StartedTick = world.Tick,
                    };
                }
            }

            // 2. Top up an Animal Feeder marked town stock to 8 units (refill when < 4), counting both FoodFunction and valid RawFoodFunction.
            foreach (var (site, fStock) in TownStock(world, town.Number))
            {
                if (!IsAnimalFeeder(site, BaseNameOf(site.Record))) continue;
                if (_animalBoxSkip.TryGetValue((handlerId, site.Id), out long skipUntil) && skipUntil > world.Tick) continue;
                if (world.Machines.Find(site.Id) is not { Closed: false } fMachine) continue;
                int current = 0;
                foreach (var it in fStock.Items)
                    if (IsValidAnimalFeed(it)) current += it.Quantity;
                if (current >= 4) continue;
                int want = 8 - current;
                var src = PickAnimalFeedBox(world, town, handlerId, handlerPos, handlerInv, excludeId: site.Id, feederMachine: fMachine);
                if (src is not null)
                {
                    return new HandlerRound
                    {
                        Task = HandlerTask.FillFeeder,
                        BoxId = src.Value.Site.Id,
                        FeederId = site.Id,
                        PlannedUnits = want,
                        StartedTick = world.Tick,
                    };
                }
            }
        }

        // 3. Basic beast training up to BeastTrainingCap (organic and robotic animals alike).
        int cap = FiefdomSettings.Current.BeastTrainingCap;
        if (cap > 0)
        {
            foreach (var (aid, rec) in _animals)
            {
                if (rec.Town != townKey) continue;
                if (_animalTrainedTick.TryGetValue(aid, out long last) && world.Tick - last < 450) continue;
                var ac = world.LastingIds.Find(new LastingId(aid));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
                if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, Stats: { } stats }) continue;
                if (!InTown(table.Next[aslot].Position, town)) continue;
                if (NextTrainableStat(stats, cap) is not null)
                    return new HandlerRound { Task = HandlerTask.TrainAnimal, Target = ac, StartedTick = world.Tick };
            }
        }
        return null;
    }

    static StatsEnumerated? NextTrainableStat(CharacterStats stats, int cap)
    {
        StatsEnumerated? best = null;
        float lowest = cap;
        foreach (var stat in BeastTrainStats)
        {
            float v = stat switch
            {
                StatsEnumerated.Strength => stats.Strength,
                StatsEnumerated.Toughness => stats.Toughness,
                StatsEnumerated.Athletics => stats.Athletics,
                _ => stats[stat],
            };
            if (v < lowest) { lowest = v; best = stat; }
        }
        return best;
    }

    void DriveHandlerRound(World world, PlayerTown town, ulong id, int slot, CharacterCold cold, HandlerRound round)
    {
        var table = world.Characters;
        var pos = table.Next[slot].Position;
        if (cold.Inventory is not { } inv) { _handlerRounds.Remove(id); return; }

        switch (round.Task)
        {
            case HandlerTask.FeedAnimal:
            case HandlerTask.FillFeeder:
                if (!round.HasFood)
                {
                    if (round.BoxId is null || world.Buildings.Find(round.BoxId) is not { Complete: true } boxSite
                        || world.Machines.Find(round.BoxId)?.Storage is not { } stock)
                    {
                        EndHandlerRound(world, id, slot, cold);
                        return;
                    }
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(boxSite.Position.X, boxSite.Position.Z));
                    float boxReach = table.Next[slot].Task != (byte)CharacterTask.GoTo ? 50f : PorterBoxReach;
                    if (dist <= boxReach)
                    {
                        Machine? feederMach = round.Task == HandlerTask.FillFeeder && round.FeederId is not null
                            ? world.Machines.Find(round.FeederId) : null;
                        int want = Math.Max(1, round.PlannedUnits) - RoundCarriedAnimalFeed(round.CarriedFeed, inv);
                        int took = 0;
                        var candidates = stock.Items
                            .Where(i => IsValidAnimalFeed(i) && (feederMach is null || feederMach.Data.Accepts(i.Record, i.Type)))
                            .OrderByDescending(i => i.ItemFunction == FeedSystem.RawFoodFunction)
                            .ThenBy(i => PriceOf(i))
                            .ToList();
                        foreach (var meal in candidates)
                        {
                            if (took >= want) break;
                            if (!HasRoomForItem(inv, meal)) continue;
                            int moved = MoveIntoCarrier(stock, meal, want - took, inv);
                            if (moved > 0)
                            {
                                round.CarriedFeed[meal.Record] = round.CarriedFeed.GetValueOrDefault(meal.Record) + moved;
                                took += moved;
                            }
                        }
                        if (took > 0)
                        {
                            world.Machines.Touch();
                            round.HasFood = true;
                            round.LastWalkTick = 0;
                            round.WalkLimit = 0;
                        }
                        else
                        {
                            _animalBoxSkip[(id, round.BoxId)] = world.Tick + TidySkipTicks;
                            EndHandlerRound(world, id, slot, cold);
                        }
                    }
                    else if (round.WalkLimit > 0 && world.Tick > round.WalkLimit)
                    {
                        _animalBoxSkip[(id, round.BoxId)] = world.Tick + TidySkipTicks;
                        EndHandlerRound(world, id, slot, cold);
                    }
                    else if (round.LastWalkTick == 0 || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, boxSite.Position, SpeedMode.Free);
                        round.LastWalkTick = world.Tick;
                        if (round.WalkLimit == 0)
                            round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * dist);
                    }
                    return;
                }

                if (round.Task == HandlerTask.FillFeeder)
                {
                    if (round.FeederId is null || world.Buildings.Find(round.FeederId) is not { Complete: true } fSite
                        || world.Machines.Find(round.FeederId) is not { Closed: false, Storage: { } fStock } fMachine)
                    {
                        EndHandlerRound(world, id, slot, cold);
                        return;
                    }
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(fSite.Position.X, fSite.Position.Z));
                    float feederReach = table.Next[slot].Task != (byte)CharacterTask.GoTo ? 50f : PorterBoxReach;
                    if (dist <= feederReach)
                    {
                        int movedTotal = 0;
                        foreach (var (container, item) in CarriedItems(inv).ToList())
                        {
                            int tracked = round.CarriedFeed.GetValueOrDefault(item.Record);
                            if (tracked <= 0 || !IsValidAnimalFeed(item)) continue;
                            if (!fMachine.Data.Accepts(item.Record, item.Type)) continue;
                            int put = ItemMoves.Move(container, item, Math.Min(item.Quantity, tracked), fStock, Carried);
                            if (put > 0)
                            {
                                int left = tracked - put;
                                if (left <= 0) round.CarriedFeed.Remove(item.Record);
                                else round.CarriedFeed[item.Record] = left;
                                movedTotal += put;
                            }
                        }
                        if (movedTotal > 0) world.Machines.Touch();
                        EndHandlerRound(world, id, slot, cold);
                    }
                    else if (round.WalkLimit > 0 && world.Tick > round.WalkLimit)
                    {
                        _animalBoxSkip[(id, round.FeederId)] = world.Tick + TidySkipTicks;
                        EndHandlerRound(world, id, slot, cold);
                    }
                    else if (round.LastWalkTick == 0 || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, fSite.Position, SpeedMode.Free);
                        round.LastWalkTick = world.Tick;
                        if (round.WalkLimit == 0)
                            round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * dist);
                    }
                    return;
                }
                else
                {
                    if (!table.TryResolveNext(round.Target, out int ts) || !table.Next[ts].Alive
                        || table.Cold(ts) is not { Medical: { Dead: false } med } tCold
                        || !InTown(table.Next[ts].Position, town))
                    {
                        AdvanceHandlerFeedQueue(world, id, slot, cold, round);
                        return;
                    }
                    var tPos = table.Next[ts].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(tPos.X, tPos.Z));
                    float reach = AnimalReachFor(tCold, table.Next[slot].Task != (byte)CharacterTask.GoTo);
                    if (dist <= reach)
                    {
                        if (FindTrackedAnimalFeed(round.CarriedFeed, inv) is { } found && med.Hunger < MedicalState.MaxHunger)
                        {
                            // Scale hunger strictly by real runtime Charges (100 charges = 1.0f), never deleting a 125-charge Ration Pack for +0.75.
                            float needCharges = MathF.Max(1f, (MedicalState.MaxHunger - med.Hunger) * 100f);
                            float used = MathF.Min(found.Item.Charges, needCharges);
                            med.Hunger = MathF.Min(MedicalState.MaxHunger, med.Hunger + used * 0.01f);
                            found.Item.Charges -= used;
                            if (found.Item.Charges <= 0.5f)
                            {
                                if (found.Item.Quantity > 1)
                                {
                                    found.Item.Quantity -= 1;
                                    found.Item.Charges = found.Item.MaxCharges;
                                }
                                else
                                {
                                    found.Container.Remove(found.Item);
                                }
                                int left = round.CarriedFeed.GetValueOrDefault(found.Item.Record) - 1;
                                if (left <= 0) round.CarriedFeed.Remove(found.Item.Record);
                                else round.CarriedFeed[found.Item.Record] = left;
                            }
                            Log($"{town.Name}: beast handler {cold.Name} fed {tCold.Name} ({used:0} nutrition)");
                        }
                        AdvanceHandlerFeedQueue(world, id, slot, cold, round);
                    }
                    else if (round.WalkLimit > 0 && world.Tick > round.WalkLimit)
                    {
                        AdvanceHandlerFeedQueue(world, id, slot, cold, round);
                    }
                    else if (round.LastWalkTick == 0 || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, tPos, SpeedMode.Free);
                        round.LastWalkTick = world.Tick;
                        if (round.WalkLimit == 0)
                            round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * dist);
                    }
                    return;
                }

            case HandlerTask.TrainAnimal:
                int cap = FiefdomSettings.Current.BeastTrainingCap;
                if (cap <= 0 || !table.TryResolveNext(round.Target, out int ats) || !table.Next[ats].Alive
                    || table.Cold(ats) is not { Medical: { Dead: false, Incapacitated: false }, Stats: { } stats, LastingId.IsNone: false } aCold)
                {
                    EndHandlerRound(world, id, slot, cold);
                    return;
                }
                var aPos = table.Next[ats].Position;
                float td = Vector2.Distance(new(pos.X, pos.Z), new(aPos.X, aPos.Z));
                float trainReach = AnimalReachFor(aCold, table.Next[slot].Task != (byte)CharacterTask.GoTo);
                if (td <= trainReach)
                {
                    if (NextTrainableStat(stats, cap) is { } stat)
                    {
                        float after = stats.Gain(stat, 0.5f, cap);
                        _animalTrainedTick[aCold.LastingId.Value] = world.Tick;
                        world.Bark(table.IdOf(slot), FiefdomText.T("Good beast!"));
                        Log($"{town.Name}: beast handler {cold.Name} trained {aCold.Name} ({stat} -> {after:0.0})");
                    }
                    EndHandlerRound(world, id, slot, cold);
                }
                else if (round.WalkLimit > 0 && world.Tick > round.WalkLimit)
                {
                    EndHandlerRound(world, id, slot, cold);
                }
                else if (round.LastWalkTick == 0 || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, aPos, SpeedMode.Free);
                    round.LastWalkTick = world.Tick;
                    if (round.WalkLimit == 0)
                        round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * td);
                }
                return;
        }
    }

    static (Inventory Container, ItemInstance Item)? FindTrackedAnimalFeed(Dictionary<string, int> carried, Inventory inv)
    {
        foreach (var entry in CarriedItems(inv))
        {
            if (IsUsableCarriedAnimalFeed(entry.Item) && carried.GetValueOrDefault(entry.Item.Record) > 0)
                return entry;
        }
        return null;
    }

    void AdvanceHandlerFeedQueue(World world, ulong id, int slot, CharacterCold cold, HandlerRound round)
    {
        var table = world.Characters;
        var inv = cold.Inventory;
        while (round.FeedQueue is { Count: > 0 } && inv is not null && RoundCarriedAnimalFeed(round.CarriedFeed, inv) > 0)
        {
            var next = round.FeedQueue[0];
            round.FeedQueue.RemoveAt(0);
            if (!table.TryResolveNext(next, out int ns) || !table.Next[ns].Alive
                || table.Cold(ns) is not { Medical: { Dead: false, Hunger: < Hungry, Fed: <= 0 } } nc
                || IsRoboticAnimal(nc) || (nc.Inventory is { } ni && HasAnimalFeedAnywhere(ni))) continue;
            round.Target = next;
            round.LastWalkTick = 0;
            round.WalkLimit = 0;
            return;
        }
        EndHandlerRound(world, id, slot, cold);
    }

    void EndHandlerRound(World world, ulong id, int slot, CharacterCold cold)
    {
        _handlerRounds.Remove(id);
        if (cold.Running is { Row: (TaskType)BeastHandlerRow }) TaskStart.End(world, slot, TaskEnd.Done);
    }

    /// <summary>Job source for Beast handlers (<see cref="BeastHandlerRow"/>).</summary>
    sealed class HandlerJob(FiefdomSystem fiefdom) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { LastingId.IsNone: false, Medical.Incapacitated: false } cold) return DecisionCheck.No("not a handler");
            ulong id = cold.LastingId.Value;
            if (cold.Running is { Row: (TaskType)BeastHandlerRow } run)
                return run.Job == jobIndex && fiefdom._handlerRounds.ContainsKey(id) ? DecisionCheck.Runs : DecisionCheck.No("round over");
            return fiefdom._handlerRounds.ContainsKey(id) ? DecisionCheck.Run : DecisionCheck.No("nothing to tend");
        }

        public void Start(World world, int slot, int jobIndex)
        {
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)BeastHandlerRow, TaskSource.Job) { Job = jobIndex });
        }
    }

    #endregion
}
