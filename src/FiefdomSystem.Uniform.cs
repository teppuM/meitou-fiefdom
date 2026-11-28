using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Makes the outfit <paramref name="From"/> wears the guard uniform of <paramref name="Town"/> (each armour piece they wear and their weapon), or
/// clears the uniform when <see cref="CharacterId.None"/>.
/// </summary>
public sealed record SetUniform(int Town, CharacterId From) : SettlerCommand;

/// <summary>
/// Where the testing rows put a town's uniform pieces.
/// </summary>
public enum StockUniformWhere : byte { TownStock, Armories, Shops }

/// <summary>
/// For testing: puts one of each of <paramref name="Town"/>'s uniform pieces in its first town-stock box (not an armory), in each guardhouse's
/// first armory box, or in each active town shop.
/// </summary>
public sealed record StockTownUniform(int Town, StockUniformWhere Where) : SettlerCommand;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// For testing: <see cref="StockTownUniform"/>.
    /// </summary>
    void ApplyStockUniform(World world, PlayerTown town, TownState state, StockUniformWhere where)
    {
        if (state.Uniform.Count == 0)
        {
            Log($"{town.Name}: no guard uniform to stock (testing)");
            return;
        }
        var targets = new List<(string Name, Inventory Stock)>();
        if (where == StockUniformWhere.Shops)
            foreach (var (site, _, stock) in ActiveMerchantShops(world, town)) targets.Add(($"the shop at {site.Id}", stock));
        else if (where == StockUniformWhere.Armories)
        {
            foreach (var house in Guardhouses(world, town))
                if (ArmoriesOf(world, house.Site) is { Count: > 0 } a) targets.Add(($"armory {a[0].Id}", a[0].Stock));
        }
        else
        {
            var armories = new HashSet<string>(Guardhouses(world, town).SelectMany(h => ArmoriesOf(world, h.Site)).Select(a => a.Id), StringComparer.Ordinal);
            foreach (var (site, stock) in TownStock(world, town.Number))
                if (!armories.Contains(site.Id))
                {
                    targets.Add(($"town stock {site.Id}", stock));
                    break;
                }
        }
        foreach (var (name, stock) in targets)
            foreach (var (_, record) in UniformOf(state))
            {
                bool put = _data.Items.Create(record, 1) is { } item && stock.HasRoomIn(Carried, item) && stock.AddTo(Carried, item);
                Log($"{town.Name}: {(put ? "put" : "no room for")} {_data.Db.Find(record)?.Name ?? record} in {name} (testing)");
            }
        if (targets.Count == 0) Log($"{town.Name}: nowhere to put the uniform: {where} (testing)");
        world.Machines.Touch();
    }

    /// <summary>
    /// The uniform entry's slot for the weapon (armour entries use the item's own equipment section).
    /// </summary>
    const string WeaponSlot = "weapon";

    /// <summary>
    /// The news line a town gets when its guards lack uniform pieces that neither the armory, town stock nor a town shop holds.
    /// </summary>
    const string NoUniformLine = "Guards are short of uniform pieces";

    /// <summary>
    /// How near their guardhouse a guard must stand to change at its armory.
    /// </summary>
    const float ArmoryReach = 150;

    /// <summary>
    /// Guards already told (in the log) that a uniform piece does not fit their race, by lasting id and record (not saved).
    /// </summary>
    readonly HashSet<(ulong, string)> _unfit = [];

    /// <summary>
    /// One made-up item of each uniform record, kept to judge whether a guard can wear the piece before any is to hand (a hat on a Shek). Not saved.
    /// </summary>
    readonly Dictionary<string, ItemInstance?> _uniformSample = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a guard can wear uniform piece <paramref name="record"/> in <paramref name="slotName"/> (the weapon always fits); one who cannot is
    /// noted in <see cref="_unfit"/> with a log line, keeps their own, and is not counted as lacking it.
    /// </summary>
    bool CanWear(CharacterCold cold, ulong id, string slotName, string record)
    {
        if (slotName == WeaponSlot) return true;
        if (_unfit.Contains((id, record))) return false;
        if (!_uniformSample.TryGetValue(record, out var sample)) _uniformSample[record] = sample = _data.Items.Create(record, 1);
        if (sample is null || sample.WearableBy(cold.Race?.StringId, false) && !InventoryCommands.SectionClosed(cold, slotName)) return true;
        _unfit.Add((id, record));
        Log($"{cold.Name}: cannot wear the uniform's {sample.Name}; keeps their own");
        return false;
    }

    /// <summary>
    /// What each town's news last said its guards lack (not saved): the line is posted again only when that changes.
    /// </summary>
    readonly Dictionary<string, string> _shortTold = new(StringComparer.Ordinal);

    /// <summary>
    /// Each uniform entry as (slot, record): the slot is an equipment section, or <see cref="WeaponSlot"/>.
    /// </summary>
    static IEnumerable<(string Slot, string Record)> UniformOf(TownState state)
    {
        foreach (string entry in state.Uniform)
        {
            int bar = entry.IndexOf('|');
            if (bar > 0) yield return (entry[..bar], entry[(bar + 1)..]);
        }
    }

    /// <summary>
    /// The weapon a character carries ready (on the back or hip), or null.
    /// </summary>
    static ItemInstance? ReadyWeapon(Inventory inv) => inv.Items.Find(i => i.Section is "back" or "hip" && i.ItemFunction == 5);

    /// <summary>
    /// What a character wears or carries in a uniform slot.
    /// </summary>
    static ItemInstance? InSlot(Inventory inv, string slot) => slot == WeaponSlot ? ReadyWeapon(inv) : inv.Items.Find(i => i.Section == slot);

    /// <summary>
    /// The uniform piece <paramref name="record"/> a character wears in a uniform slot, or null: for the weapon, either ready weapon (back or hip)
    /// counts, so a guard carrying the uniform weapon beside another is not issued a second.
    /// </summary>
    static ItemInstance? UniformPieceOn(Inventory inv, string slot, string record) => slot == WeaponSlot
        ? inv.Items.Find(i => i.Section is "back" or "hip" && i.ItemFunction == 5 && i.Record == record)
        : inv.Items.Find(i => i.Section == slot && i.Record == record);

    /// <summary>
    /// Sets or clears a town's uniform from what a player-faction character standing in the town wears.
    /// </summary>
    void ApplySetUniform(World world, PlayerTown town, TownState state, CharacterId from, double now)
    {
        if (from.IsNone)
        {
            if (state.Uniform.Count == 0) return;
            state.Uniform.Clear();
            state.Tell(now, "the guards no longer wear a uniform");
            Log($"{town.Name}: guard uniform cleared");
            _dirty = true;
            return;
        }
        var table = world.Characters;
        if (!table.TryResolveNext(from, out int slot) || table.Cold(slot) is not { IsPlayer: true, Inventory: { } inv } cold) return;
        if (!InTown(table.Next[slot].Position, town)) return;

        var entries = new List<string>();
        foreach (var item in inv.Items)
            if (item.ItemFunction == 6 && item.Section is { } section && section != Carried && section != "backpack_attach")
                entries.Add($"{section}|{item.Record}");
        if (ReadyWeapon(inv) is { } weapon) entries.Add($"{WeaponSlot}|{weapon.Record}");
        if (entries.Count == 0)
        {
            world.Post($"{cold.Name} wears no armour or weapon to make a uniform of.");
            return;
        }
        entries.Sort(StringComparer.Ordinal);
        state.Uniform.Clear();
        state.Uniform.AddRange(entries);
        state.Tell(now, $"the guard uniform is now what {cold.Name} wears: {UniformNames(state)}");
        Log($"{town.Name}: guard uniform set from {cold.Name}: {string.Join(", ", entries)}");
        _dirty = true;
    }

    /// <summary>
    /// The uniform's pieces by name, in slot order.
    /// </summary>
    string UniformNames(TownState state) => string.Join(", ", UniformOf(state).Select(e => _data.Db.Find(e.Record)?.Name ?? e.Record));

    /// <summary>
    /// The storage boxes standing inside a guardhouse (its armory), with their ids, in id order.
    /// </summary>
    List<(string Id, Inventory Stock)> ArmoriesOf(World world, BuildSite house)
    {
        var found = new List<(string Id, Inventory Stock)>();
        foreach (var m in world.Machines.All)
        {
            if (!m.Data.IsStorage || m.Storage is not { } stock) continue;
            if (world.Buildings.Find(m.Site) is { Complete: true } site && site.Parent == house.Id && site.Owner == world.Player.Faction)
                found.Add((site.Id, stock));
        }
        found.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return found;
    }

    /// <summary>
    /// Every ten seconds, for each town with a uniform: a guard standing near their guardhouse who is missing a uniform piece takes it from the
    /// guardhouse's armory (the storage boxes inside it), else buys it at a town shop that stocks it with the guard squad's purse. What the
    /// guard wore in that slot goes into their own pack, or into town stock when the pack is full, never into the armory, so the armory holds
    /// only uniform pieces and guards never pass clothes between them. Pieces a guard's race cannot wear are skipped. Without a uniform the
    /// guards keep their own clothes. Pieces nobody has are reported on the town's news whenever that list changes; porters restock armories from town stock.
    /// </summary>
    void StepGuardArmory(World world)
    {
        if (world.Tick % 300 != 0) return;
        var table = world.Characters;
        foreach (var (town, state) in LiveTowns(world))
        {
            if (state.Uniform.Count == 0) continue;
            var uniform = UniformOf(state).ToList();
            var lacking = new SortedDictionary<string, int>(StringComparer.Ordinal);
            bool touched = false;
            foreach (var house in Guardhouses(world, town))
            {
                if (house.Squads.Count == 0) continue;
                var armories = ArmoriesOf(world, house.Site);
                var housePos = new Vector2(house.Site.Position.X, house.Site.Position.Z);
                foreach (var squad in house.Squads)
                foreach (var member in squad.Members)
                {
                    if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { IsPlayer: true, LastingId.IsNone: false, Medical.Dead: false, Inventory: { } inv } cold) continue;
                    ulong id = cold.LastingId.Value;
                    foreach (var (slotName, record) in uniform)
                    {
                        if (UniformPieceOn(inv, slotName, record) is not null) continue;
                        if (!CanWear(cold, id, slotName, record)) continue;

                        var pos = table.Next[slot].Position;
                        bool near = Vector2.Distance(new(pos.X, pos.Z), housePos) <= ArmoryReach;
                        // Awake and free: never changed while fighting, down, asleep, in a bed or held.
                        bool free = !cold.InCombat && cold.Medical is { Incapacitated: false } && cold.InSomething == HeldState.None
                            && table.Next[slot].Task != (byte)CharacterTask.Sleep;
                        if (near && free && TryIssue(world, town, state, cold, inv, slotName, record, armories, house.Site.Name, id))
                        {
                            touched = true;
                            continue;
                        }
                        if (!armories.Any(a => a.Stock.Items.Any(i => i.Record == record)))
                            lacking[record] = lacking.GetValueOrDefault(record) + 1;
                    }
                }
            }
            if (touched) world.Machines.Touch();

            // Pieces no armory holds: porters fetch them from town stock; with none there and none in a town shop either, the news says so once.
            var unobtainable = lacking.Keys.Where(r => !TownStock(world, town.Number).Any(b => b.Stock.Items.Any(i => i.Record == r))
                && !ActiveMerchantShops(world, town).Any(s => s.Stock.Items.Any(i => i.Record == r))).ToList();
            string names = string.Join(", ", unobtainable.Select(r => $"{_data.Db.Find(r)?.Name ?? r} ({lacking[r]})"));
            if (unobtainable.Count == 0) _shortTold.Remove(state.Key);
            else if (_shortTold.GetValueOrDefault(state.Key) != names)
            {
                _shortTold[state.Key] = names;
                state.Tell(world.GameHours, $"{NoUniformLine}: {names}. Put them in town stock or a guardhouse armory, or sell them in a town shop");
                Log($"{town.Name}: guards lack uniform pieces nobody has: {names}");
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Puts one uniform piece on a guard: from the armory, else bought at a town shop. The piece the guard wore in that slot goes to their pack or
    /// town stock first; with room for it in neither, nothing changes. True when the guard now wears the piece.
    /// </summary>
    bool TryIssue(World world, PlayerTown town, TownState state, CharacterCold cold, Inventory inv, string slotName, string record,
        List<(string Id, Inventory Stock)> armories, string houseName, ulong id)
    {
        ItemInstance? piece = null;
        Inventory? source = null;
        string from = "";
        foreach (var (armoryId, stock) in armories)
        {
            if (stock.Items.FirstOrDefault(i => i.Record == record) is { } found)
            {
                piece = found;
                source = stock;
                from = $"the {houseName} armory";
                break;
            }
        }
        (Squad Merchant, long Price)? sale = null;
        if (piece is null)
        {
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } guardSquad) return false;
            foreach (var (_, merchantSquad, stock) in ActiveMerchantShops(world, town))
            {
                if (stock.Items.FirstOrDefault(i => i.Record == record) is not { } found) continue;
                long price = PriceOf(found);
                if (guardSquad.Money < price) continue;
                piece = found;
                source = stock;
                sale = (merchantSquad, price);
                from = $"a town shop for {price} cats";
                break;
            }
        }
        if (piece is null || source is null) return false;
        if (slotName != WeaponSlot && (!piece.WearableBy(cold.Race?.StringId, false) || InventoryCommands.SectionClosed(cold, slotName)))
        {
            if (_unfit.Add((id, record))) Log($"{cold.Name}: cannot wear the uniform's {piece.Name}; keeps their own");
            return false;
        }

        var one = piece.Quantity == 1 ? piece : piece.WithQuantity(1);
        var old = InSlot(inv, slotName);
        string? putOld = null;
        Inventory? oldBox = null;
        // Where the guard wore their own piece, so a failed equip puts it back exactly there (adding it to a pack or box moves it).
        string oldSection = old?.Section ?? "";
        int oldX = old?.X ?? 0, oldY = old?.Y ?? 0;
        if (old is not null)
        {
            // The guard's own piece is theirs: into their pack, else into town stock; never the armory.
            inv.Remove(old);
            if (inv.HasRoomIn(Carried, old) && inv.AddTo(Carried, old)) putOld = "their pack";
            else if (FindTidyBox(world, town.Number, old) is { } boxId && !armories.Any(a => a.Id == boxId)
                && world.Machines.Find(boxId)?.Storage is { } box && box.AddTo(Carried, old))
            {
                putOld = $"town stock {boxId}";
                oldBox = box;
            }
            if (putOld is null)
            {
                inv.Items.Add(old);
                return false;
            }
        }
        if (one == piece) source.Remove(piece);
        else piece.Quantity -= 1;
        if (!InventoryCommands.TryEquip(inv, one, cold))
        {
            // Roll back: the piece returns where it came from and the old one goes back on.
            if (one == piece) source.AddTo(Carried, one);
            else piece.Quantity += 1;
            if (old is not null)
            {
                if (oldBox is not null) oldBox.Remove(old);
                else inv.Remove(old);
                old.Section = oldSection;
                old.X = oldX;
                old.Y = oldY;
                inv.Items.Add(old);
            }
            return false;
        }
        if (sale is { } bought && world.Squads.Find(cold.SquadId) is { } payer)
        {
            payer.Money -= bought.Price;
            int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
            long cut = bought.Price * cutPercent / 100;
            world.Player.Money += cut;
            bought.Merchant.Money += bought.Price - cut;
            RecordPlayerCut(state.Key, cut);
        }
        Log($"{cold.Name}: put on the uniform's {one.Name} from {from}{(old is not null ? $"; own {old.Name} to {putOld}" : "")}");
        return true;
    }

    /// <summary>
    /// <see cref="HandInUniform"/> for a guard of guardhouse <paramref name="houseId"/> in the town keyed <paramref name="townKey"/>.
    /// </summary>
    void HandInGuardUniform(World world, CharacterCold cold, string houseId, string townKey)
    {
        var state = TownOf(townKey);
        if (state.Uniform.Count == 0) return;
        foreach (var (town, s) in LiveTowns(world))
            if (s.Key == townKey)
            {
                HandInUniform(world, town, state, cold, world.Buildings.Find(houseId));
                return;
            }
    }

    /// <summary>
    /// A guard leaving the guards hands in the uniform pieces they wear: each goes into their guardhouse's armory, else town stock; one with room
    /// in neither stays on them.
    /// </summary>
    void HandInUniform(World world, PlayerTown town, TownState state, CharacterCold cold, BuildSite? house)
    {
        if (state.Uniform.Count == 0 || cold.Inventory is not { } inv) return;
        var armories = house is null ? [] : ArmoriesOf(world, house);
        foreach (var (slotName, record) in UniformOf(state))
        {
            if (UniformPieceOn(inv, slotName, record) is not { } piece) continue;
            Inventory? to = armories.FirstOrDefault(a => a.Stock.HasRoomIn(Carried, piece)).Stock;
            if (to is null && FindTidyBox(world, town.Number, piece) is { } boxId) to = world.Machines.Find(boxId)?.Storage;
            if (to is null) continue;
            inv.Remove(piece);
            if (!to.AddTo(Carried, piece))
            {
                inv.Items.Add(piece);
                continue;
            }
            Log($"{cold.Name}: handed in the uniform's {piece.Name}");
            world.Machines.Touch();
        }
    }

    /// <summary>
    /// A porter's armory round, when one is needed: a uniform piece that guards of a guardhouse lack, that none of its armory boxes holds and that
    /// no porter is already bringing, taken from a town-stock box that is not an armory, and only when the porter has room for it. Returns the box to fetch from, the armory box to bring it
    /// to, and the record; null when no armory needs anything town stock has.
    /// </summary>
    (string From, string To, string Record)? ArmoryNeed(World world, PlayerTown town, TownState state, Inventory porter)
    {
        if (state.Uniform.Count == 0) return null;
        var table = world.Characters;
        var uniform = UniformOf(state).ToList();
        var allArmories = new HashSet<string>(StringComparer.Ordinal);
        var houses = Guardhouses(world, town).ToList();
        var perHouse = houses.Select(h => (House: h, Armories: ArmoriesOf(world, h.Site))).ToList();
        foreach (var (_, armories) in perHouse) foreach (var a in armories) allArmories.Add(a.Id);

        foreach (var (house, armories) in perHouse)
        {
            if (armories.Count == 0 || house.Squads.Count == 0) continue;
            foreach (var (slotName, record) in uniform)
            {
                int missing = 0;
                foreach (var squad in house.Squads)
                foreach (var member in squad.Members)
                {
                    if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { Medical.Dead: false, LastingId.IsNone: false, Inventory: { } inv } c
                        || UniformPieceOn(inv, slotName, record) is not null || _unfit.Contains((c.LastingId.Value, record))) continue;
                    missing++;
                }
                if (missing == 0) continue;
                int held = armories.Sum(a => a.Stock.Items.Where(i => i.Record == record).Sum(i => i.Quantity));
                int coming = _rounds.Values.Count(r => r.SupplyRecord == record && r.TidyBox is { } to && armories.Any(a => a.Id == to));
                if (held + coming >= missing) continue;
                var source = TownStock(world, town.Number).FirstOrDefault(b => !allArmories.Contains(b.Site.Id) && b.Stock.Items.Any(i => i.Record == record));
                if (source.Site is null) continue;
                var sample = source.Stock.Items.First(i => i.Record == record);
                if (!porter.HasRoomIn(Carried, sample)) continue;
                var target = armories.FirstOrDefault(a => a.Stock.HasRoomIn(Carried, sample));
                if (target.Id is null) continue;
                return (source.Site.Id, target.Id, record);
            }
        }
        return null;
    }
}
