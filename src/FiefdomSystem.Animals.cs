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
public sealed record SetAnimalCap(int Town, int Cap) : SettlerCommand;

/// <summary>Assigns a settled town animal to a role (or clears its role back to Free).</summary>
public sealed record SetAnimalRole(int Town, CharacterId Animal, AnimalRole Role, string Site = "", int JobType = 0) : SettlerCommand;

/// <summary>Returns a player-settled town animal back to a controllable player squad.</summary>
public sealed record ReclaimAnimal(CharacterId Animal) : SettlerCommand;

/// <summary>Dismisses a settled town animal from the town and player faction.</summary>
public sealed record EvictAnimal(CharacterId Animal) : SettlerCommand;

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
        public string? BoxId;
        public string? FeederId;
        public bool HasFood;
        public long StartedTick;
        public long LastWalkTick;
    }

    readonly Dictionary<ulong, HandlerRound> _handlerRounds = [];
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

    /// <summary>Returns the town's autonomous animal squad, creating it on demand.</summary>
    Squad? AnimalSquad(World world, PlayerTown town, TownState state)
    {
        string tag = AnimalTag + state.Key;
        foreach (var sq in world.Squads.All)
            if (!sq.Dead && sq.Faction == world.Player.Faction && sq.ModTags.GetValueOrDefault(ModId) == tag)
                return sq;
        if (_ai is null || _player is null) return null;

        var center = Centre(town);
        var created = SquadManagement.NewSquad(world, _data.Db, new Vector3(center.X, 0f, center.Y), "Fiefdom");
        created.Name = $"{town.Name} animals";
        created.ModTags[ModId] = tag;
        _ai.Inputs(world, [new SetSquadAutonomy(created.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }]);
        _player.Inputs(world, [new SetSquadUncounted(created.Id, true, ModId) { Tick = world.Tick }]);
        GiveTownSquadOptions(world, created, "animal");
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
                ApplyReclaimAnimal(world, reclaim.Animal);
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

            case ClearPost clear when ResidentLasting(world, clear.Character) is var hid and not 0 && _handlers.ContainsKey(hid):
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
    void SettleAnimal(World world, PlayerTown town, TownState state, CharacterId character)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { IsPlayer: true, DiedTick: < 0, IsImprisoned: false } cold || !SquadRegistry.IsAnimal(cold)) return;
        if (world.Squads.Find(cold.SquadId) is not { Independent: false, Dead: false } fromSquad || fromSquad.Faction != world.Player.Faction) return;

        ulong id = world.LastingIds.GetOrGive(character).Value;
        if (_animals.ContainsKey(id)) return;

        var at = table.Next[slot].Position;
        if (Vector2.Distance(new Vector2(at.X, at.Z), Centre(town)) > town.Radius) return;

        int controllable = 0;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (!table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true, DiedTick: < 0 } other) continue;
            if (world.Squads.Find(other.SquadId) is { Independent: false, Dead: false } s && s.Faction == world.Player.Faction) controllable++;
        }
        if (controllable <= 1)
        {
            world.Post("You cannot settle your last controllable squad member.");
            return;
        }
        if (state.AnimalCap <= 0)
        {
            world.Post($"{town.Name}'s Animal cap is 0: raise it on the Settlers tab to settle animals.");
            return;
        }
        if (AnimalsOf(state.Key) >= state.AnimalCap)
        {
            world.Post($"{town.Name} is at its animal cap ({state.AnimalCap}).");
            return;
        }

        if (AnimalSquad(world, town, state) is not { } squad) return;
        if (_production is not null)
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                _production.Inputs(world, [new RemoveJob(character, i) { Tick = world.Tick }]);
        TaskStart.End(world, slot, TaskEnd.Stopped);
        cold.Orders |= CharacterOrders.Jobs;
        world.Player.Selection.Remove(character);

        if (!MoveTo(world, character, squad))
        {
            world.Post($"{cold.Name} could not move into {town.Name}'s animals.");
            return;
        }

        _animals[id] = new TownAnimal { Town = state.Key, Name = cold.Name, Role = AnimalRole.Free, FromPlayer = true };
        state.Tell(world.GameHours, $"{cold.Name} settled in {town.Name}");
        Log($"{town.Name}: animal {cold.Name} settled from player squad (robot={IsRoboticAnimal(cold)}, backpack={HasBackpack(cold)})");
        _dirty = true;
    }

    void ApplyReclaimAnimal(World world, CharacterId animal)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(animal, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { IsPlayer: true, DiedTick: < 0, IsImprisoned: false, LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_animals.TryGetValue(id, out var rec) || !rec.FromPlayer) return;

        var limits = Meitou.Data.Gameplay.GameConstants.FromDatabase(_data.Db);
        if (SquadManagement.CappedHeads(world) >= limits.MaxFactionSize)
        {
            world.Post("Your faction is at its maximum size.");
            return;
        }
        int maxSquad = limits.MaxSquadSize;
        var active = world.Squads.Find(world.Player.Squad);
        var target = active is { Independent: false, Dead: false } && active.Faction == world.Player.Faction && active.Members.Count < maxSquad
            ? active
            : SquadManagement.LedSquads(world).FirstOrDefault(s => s.Members.Count < maxSquad);
        if (target is null) { world.Post("All of your squads are full."); return; }

        ClearAnimalJobs(world, slot, cold);
        if (!MoveTo(world, animal, target)) return;

        _animals.Remove(id);
        _packManifests.Remove(id);
        _animalTrainedTick.Remove(id);
        TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} rejoined your squad");
        Log($"{rec.Town}: animal {cold.Name} reclaimed into player squad {target.Name}");
        _dirty = true;
    }

    void ApplyEvictAnimal(World world, CharacterId animal)
    {
        var table = world.Characters;
        if (_player is null || !table.TryResolveNext(animal, out int slot) || table.Cold(slot) is not { IsPlayer: true, LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_animals.TryGetValue(id, out var rec)) return;

        ClearAnimalJobs(world, slot, cold);
        _player.Inputs(world, [new DismissCommand(animal) { Tick = world.Tick }]);
        if (cold.IsPlayer) return;

        _animals.Remove(id);
        _packManifests.Remove(id);
        _animalTrainedTick.Remove(id);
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
        var playerSquad = world.Squads.All.FirstOrDefault(s => !s.Dead && !s.Independent && s.Faction == world.Player.Faction);
        if (playerSquad is null) return;
        var table = world.Characters;
        CharacterId picked = CharacterId.None;
        int pickedSlot = -1;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false, Medical: { Dead: false, Incapacitated: false } } c) continue;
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
        if (_population is null || !_population.JoinPlayerSquad(world, picked, playerSquad.Id)) return;
        Log($"{town.Name}: recruited test animal {table.Cold(pickedSlot)?.Name ?? "animal"} ({picked}) into {playerSquad.Name} (testing)");
        _dirty = true;
    }

    void AssignHandler(World world, int townNum, CharacterId character)
    {
        if (world.Buildings.FindTown(townNum) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (_handlers.Count(h => h.Value == key) >= HandlerPlaces(state)) return;

        ulong id = character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, character);
        if (id == 0 || _residents[id].Town != key || IsGuard(id)) return;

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
            HandInJobUniform(world, cold, key, HandlerTitleKey);
            if (cold.Running is { Row: (TaskType)BeastHandlerRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type == (TaskType)BeastHandlerRow) cold.Jobs.RemoveAt(i);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a beast handler");
        _dirty = true;
    }

    void PayHandlers(World world)
    {
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        foreach (var (id, key) in _handlers.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _handlers.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive
                || world.Characters.Cold(slot) is not { IsPlayer: true, Medical.Dead: false } cold)
            {
                _handlers.Remove(id);
                _handlerRounds.Remove(id);
                continue;
            }
            if (!ShouldFiefdomPay(world, id)) continue;
            var pay = PayOf(id);
            var bill = _lastBill.GetValueOrDefault(key);
            if (world.Player.Money >= wage)
            {
                world.Player.Money -= wage;
                if (world.Squads.Find(cold.SquadId) is { } sq) sq.Money += wage;
                pay.Unpaid = 0;
                _lastBill[key] = (bill.Paid + wage, bill.Unpaid);
            }
            else
            {
                pay.Unpaid++;
                _lastBill[key] = (bill.Paid, bill.Unpaid + 1);
                if (pay.Unpaid >= 3 && CanLeaveOrEvict(world, id))
                {
                    StopHandler(world, id);
                    _pay.Remove(id);
                    Evict(world, c);
                }
            }
        }
    }

    /// <summary>
    /// Counts player-packed trade goods in a pack animal's worn backpack matching <paramref name="allowed"/> (excluding weapons/armour, worth at
    /// least <see cref="TraderMinUnitValue"/>, keeping up to 2 food items for the animal's road rations).
    /// </summary>
    int CountPackAnimalTradeGoods(Inventory inv, Goods allowed)
    {
        Goods bagAllowed = allowed & ~(Goods.Weapons | Goods.Armour);
        if (bagAllowed == Goods.None || inv.Backpack?.Contents is not { } bag) return 0;
        int keepFood = 2;
        int units = 0;
        foreach (var item in bag.Items)
        {
            if (PriceOf(item) < TraderMinUnitValue) continue;
            if ((KindOf(item) & bagAllowed) == 0) continue;
            int qty = item.Quantity;
            if (KindOf(item) == Goods.Food && keepFood > 0)
            {
                int save = Math.Min(keepFood, qty);
                keepFood -= save;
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
    int CountInTownPackAnimalCargo(World world, PlayerTown town, TownState state)
    {
        int total = 0;
        var table = world.Characters;
        Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (!InTown(table.Next[aslot].Position, town)) continue;
            if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } inv } acold) continue;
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
                int keepFood = 2;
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
    (ulong Id, int RemainingCap, Vector3 Pos, string Name)? FindPackAnimalToLoad(World world, PlayerTown town, string townKey, HashSet<ulong> done)
    {
        var table = world.Characters;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != townKey || rec.Role != AnimalRole.Pack || done.Contains(aid)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            if (!InTown(apos, town)) continue;
            if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } inv } acold) continue;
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
        if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } ainv } acold) return 0;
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
    long EstimatePackAnimalCargoValueAtShop(World world, Meitou.Simulation.Trading.Market market, Meitou.Simulation.Trading.Trader terms, TownState state, Vector3 traderPos, int playerFaction)
    {
        const float NearbySq = 650f * 650f;
        long total = 0;
        var table = world.Characters;
        Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            if (Vector2.DistanceSquared(new(apos.X, apos.Z), new(traderPos.X, traderPos.Z)) > NearbySq) continue;
            if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } inv }) continue;

            var manifestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (_packManifests.TryGetValue(aid, out var pm))
                foreach (string r in pm) manifestCounts[r] = manifestCounts.GetValueOrDefault(r) + 1;

            void ScoreBox(Inventory box, bool mainOnly, bool checkExtra)
            {
                int keepFood = 2;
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
                    if (rem > 0 && checkExtra && bagAllowed != Goods.None && PriceOf(item) >= TraderMinUnitValue && (KindOf(item) & bagAllowed) != 0)
                    {
                        int extra = rem;
                        if (KindOf(item) == Goods.Food && keepFood > 0)
                        {
                            int save = Math.Min(keepFood, extra);
                            keepFood -= save;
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
    (ulong Id, Vector3 Pos, string Name)? FindNearbyPackAnimalWithCargo(World world, string townKey, Vector3 fromPos, Goods traderGoods, HashSet<ulong> done, float maxRange = 650f)
    {
        float nearbySq = maxRange * maxRange;
        var table = world.Characters;
        (ulong Id, Vector3 Pos, string Name)? best = null;
        float bestD2 = float.MaxValue;

        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != townKey || rec.Role != AnimalRole.Pack || done.Contains(aid)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            var apos = table.Next[aslot].Position;
            float d2 = Vector2.DistanceSquared(new(apos.X, apos.Z), new(fromPos.X, fromPos.Z));
            if (d2 > nearbySq) continue;
            if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } inv } acold) continue;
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
            if (!hasCargo && CountPackAnimalTradeGoods(inv, traderGoods) > 0)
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
        if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } ainv } acold) return 0;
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
            int keepFood = 2;
            for (int i = extraBag.Items.Count - 1; i >= 0 && movedTotal < maxUnits; i--)
            {
                var item = extraBag.Items[i];
                if (PriceOf(item) < TraderMinUnitValue) continue;
                if ((KindOf(item) & bagAllowed) == 0) continue;
                int avail = item.Quantity;
                if (KindOf(item) == Goods.Food && keepFood > 0)
                {
                    int save = Math.Min(keepFood, avail);
                    keepFood -= save;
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

    void SellFromInventory(Inventory target, bool mainOnly, Dictionary<string, int> wanted, float bonusFactor, ref long proceeds, ref int soldUnits, Meitou.Simulation.Trading.Market? market = null, Meitou.Simulation.Trading.Trader? shopTerms = null)
    {
        for (int i = target.Items.Count - 1; i >= 0; i--)
        {
            var item = target.Items[i];
            if (mainOnly && item.Section != "main") continue;
            if (!wanted.TryGetValue(item.Record, out int need) || need <= 0) continue;
            int sell = Math.Min(need, item.Quantity);
            float shopMult = ShopPriceMultiplier(market, shopTerms, item);
            proceeds += (long)Math.Round(PriceOf(item) * sell * bonusFactor * shopMult);
            soldUnits += sell;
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
            if (table.Cold(aslot) is not { IsPlayer: true, Inventory: { } ainv } || ainv.Backpack?.Contents is not { } bagInv) continue;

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

    /// <summary>Periodic animal role driver: keeps Guard, Pack, CaravanGuard, and ModJob town animals on their assignments.</summary>
    void StepAnimals(World world)
    {
        if (world.Tick % 60 != 0) return;
        if (_animals.Count == 0 && _handlers.Count == 0) return;
        RepairMisplacedPackAnimalCargo(world);

        var table = world.Characters;
        foreach (var (id, rec) in _animals.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { IsPlayer: true, Medical.Dead: false } cold)
            {
                _animals.Remove(id);
                _packManifests.Remove(id);
                _animalTrainedTick.Remove(id);
                _dirty = true;
                continue;
            }
            if (rec.Name != cold.Name) rec.Name = cold.Name;

            if (rec.Role == AnimalRole.Guard)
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
            }
            else if (rec.Role is AnimalRole.Pack or AnimalRole.CaravanGuard)
            {
                CharacterId trader = FindActiveTraderInTown(world, rec.Town);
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
                if (rec.ModJobSite.Length == 0 || world.Buildings.Find(rec.ModJobSite) is not { Complete: true })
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
            if (r.Town != townKey || !IsGuard(rid)) continue;
            var rc = world.LastingIds.Find(new LastingId(rid));
            if (!rc.IsNone && world.Characters.TryResolveNext(rc, out int rs) && world.Characters.Next[rs].Alive
                && world.Characters.Cold(rs) is { Medical: { Dead: false, Incapacitated: false } })
                return rc;
        }
        return CharacterId.None;
    }

    CharacterId FindActiveTraderInTown(World world, string townKey)
    {
        CharacterId returningFallback = CharacterId.None;
        foreach (var (tid, trip) in _traderTrips)
        {
            if (trip.Town != townKey) continue;
            var tc = world.LastingIds.Find(new LastingId(tid));
            if (tc.IsNone || !world.Characters.TryResolveNext(tc, out int ts) || !world.Characters.Next[ts].Alive
                || world.Characters.Cold(ts) is not { Medical.Dead: false } tcold) continue;
            // If a caravan guard is carrying this trader home, follow the rescuer instead of the carried trader.
            CharacterId followId = tc;
            if (!tcold.CarriedBy.IsNone && world.Characters.TryResolveNext(tcold.CarriedBy, out int cs)
                && world.Characters.Next[cs].Alive
                && world.Characters.Cold(cs) is { IsPlayer: true, Medical.Dead: false, LastingId.IsNone: false } carrierCold
                && _caravanGuards.ContainsKey(carrierCold.LastingId.Value))
            {
                followId = tcold.CarriedBy;
            }
            if (trip.Stage != TraderStage.Returning) return followId;
            if (returningFallback.IsNone) returningFallback = followId;
        }
        return returningFallback;
    }

    void StepHandlers(World world)
    {
        if (_handlers.Count == 0) return;
        var table = world.Characters;
        foreach (var (id, key) in _handlers.ToList())
        {
            if (!_residents.ContainsKey(id)) { _handlers.Remove(id); _handlerRounds.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { IsPlayer: true, Medical.Dead: false } cold)
            {
                _handlers.Remove(id);
                _handlerRounds.Remove(id);
                continue;
            }
            if (_pay.GetValueOrDefault(id)?.Unpaid > 0) continue;
            if (cold.InCombat || cold.Medical.Incapacitated) continue;
            if (FindTown(world, key) is not { } town) continue;

            cold.Orders |= CharacterOrders.Jobs;
            if (!cold.Jobs.Any(j => j.Type == (TaskType)BeastHandlerRow))
                cold.Jobs.Add(new PermaJob((TaskType)BeastHandlerRow, ""));

            if (!_handlerRounds.TryGetValue(id, out var round))
            {
                round = PlanHandlerRound(world, town, key);
                if (round is not null) _handlerRounds[id] = round;
                else continue;
            }

            if (world.Tick - round.StartedTick > 3600)
            {
                _handlerRounds.Remove(id);
                continue;
            }

            DriveHandlerRound(world, town, id, slot, cold, round);
        }
    }

    HandlerRound? PlanHandlerRound(World world, PlayerTown town, string townKey)
    {
        var table = world.Characters;

        // 1. Feed hungry organic town animals inside town from town stock.
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != townKey) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (!InTown(table.Next[aslot].Position, town)) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Hunger: < Hungry } } acold || IsRoboticAnimal(acold)) continue;
            var foodBox = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(i => i.ItemFunction == FeedSystem.FoodFunction));
            if (foodBox.Site is null) break;
            return new HandlerRound { Task = HandlerTask.FeedAnimal, Target = ac, BoxId = foodBox.Site.Id, StartedTick = world.Tick };
        }

        // 2. Top up an Animal Feeder marked town stock from another town-stock box holding food.
        var feeders = TownStock(world, town.Number)
            .Where(b => b.Site.Name.Contains("Animal Feeder", StringComparison.OrdinalIgnoreCase)
                && b.Stock.Items.Where(i => i.ItemFunction == FeedSystem.FoodFunction).Sum(i => i.Quantity) < 4)
            .ToList();
        if (feeders.Count > 0)
        {
            var targetFeeder = feeders[0];
            var foodSrc = TownStock(world, town.Number)
                .FirstOrDefault(b => b.Site.Id != targetFeeder.Site.Id && b.Stock.Items.Any(i => i.ItemFunction == FeedSystem.FoodFunction));
            if (foodSrc.Site is not null)
                return new HandlerRound { Task = HandlerTask.FillFeeder, BoxId = foodSrc.Site.Id, FeederId = targetFeeder.Site.Id, StartedTick = world.Tick };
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
                if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, Stats: { } stats } acold) continue;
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
                _ => stats.ToArray()[(int)stat],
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
                        _handlerRounds.Remove(id);
                        return;
                    }
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(boxSite.Position.X, boxSite.Position.Z));
                    if (dist <= 28f)
                    {
                        var meal = stock.Items.FirstOrDefault(i => i.ItemFunction == FeedSystem.FoodFunction);
                        if (meal is null || ItemMoves.Move(stock, meal, 1, inv, null) <= 0)
                        {
                            _handlerRounds.Remove(id);
                            return;
                        }
                        world.Machines.Touch();
                        round.HasFood = true;
                        round.LastWalkTick = 0;
                    }
                    else if (world.Tick - round.LastWalkTick > 180)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, boxSite.Position);
                        round.LastWalkTick = world.Tick;
                    }
                    return;
                }

                if (round.Task == HandlerTask.FillFeeder)
                {
                    if (round.FeederId is null || world.Buildings.Find(round.FeederId) is not { Complete: true } fSite
                        || world.Machines.Find(round.FeederId)?.Storage is not { } fStock)
                    {
                        EndHandlerRound(world, id, slot, cold);
                        return;
                    }
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(fSite.Position.X, fSite.Position.Z));
                    if (dist <= 28f)
                    {
                        if (FindCarriedFood(inv) is { } found)
                            ItemMoves.Move(found.Container, found.Item, 1, fStock, null);
                        world.Machines.Touch();
                        EndHandlerRound(world, id, slot, cold);
                    }
                    else if (world.Tick - round.LastWalkTick > 180)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, fSite.Position);
                        round.LastWalkTick = world.Tick;
                    }
                    return;
                }
                else
                {
                    if (!table.TryResolveNext(round.Target, out int ts) || !table.Next[ts].Alive
                        || table.Cold(ts) is not { Medical: { Dead: false } med } tCold
                        || !InTown(table.Next[ts].Position, town))
                    {
                        EndHandlerRound(world, id, slot, cold);
                        return;
                    }
                    var tPos = table.Next[ts].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(tPos.X, tPos.Z));
                    if (dist <= 28f)
                    {
                        if (FindCarriedFood(inv) is { } found)
                        {
                            inv.RemoveOne(found.Item);
                            med.Hunger = MathF.Min(Meitou.Simulation.Bodies.MedicalState.MaxHunger, med.Hunger + 0.75f);
                            Log($"{town.Name}: beast handler {cold.Name} fed {tCold.Name}");
                        }
                        EndHandlerRound(world, id, slot, cold);
                    }
                    else if (world.Tick - round.LastWalkTick > 180)
                    {
                        WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, tPos);
                        round.LastWalkTick = world.Tick;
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
                if (td <= 32f)
                {
                    if (NextTrainableStat(stats, cap) is { } stat)
                    {
                        float after = stats.Gain(stat, 0.5f, cap);
                        _animalTrainedTick[aCold.LastingId.Value] = world.Tick;
                        world.Bark(table.IdOf(slot), "Good beast!");
                        Log($"{town.Name}: beast handler {cold.Name} trained {aCold.Name} ({stat} -> {after:0.0})");
                    }
                    EndHandlerRound(world, id, slot, cold);
                }
                else if (world.Tick - round.LastWalkTick > 180)
                {
                    WalkForJob(world, slot, cold, (TaskType)BeastHandlerRow, aPos);
                    round.LastWalkTick = world.Tick;
                }
                return;
        }
    }

    static (Inventory Container, ItemInstance Item)? FindCarriedFood(Inventory inv)
    {
        var main = inv.Items.FirstOrDefault(i => i.ItemFunction == FeedSystem.FoodFunction);
        if (main is not null) return (inv, main);
        if (inv.Backpack?.Contents is { } bag)
        {
            var inner = bag.Items.FirstOrDefault(i => i.ItemFunction == FeedSystem.FoodFunction);
            if (inner is not null) return (bag, inner);
        }
        return null;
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
