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
public sealed record SetUniform(int Town, CharacterId From) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets or clears the uniform for a town job key (<see cref="FiefdomSystem.GuardUniformKey"/>, <see cref="FiefdomSystem.SlaveUniformKey"/>, or
/// any work line's title key). When <paramref name="Clear"/> is false and <paramref name="From"/> is <see cref="CharacterId.None"/>, copies the
/// outfit of the first currently selected player character.
/// </summary>
public sealed record SetJobUniform(int Town, string JobKey, CharacterId From, bool Clear = false) : SettlerCommand, IPausedCommand;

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
        var records = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, record) in UniformOf(state))
            if (seen.Add(record)) records.Add(record);
        if (where == StockUniformWhere.TownStock)
            foreach (var entries in state.JobUniforms.Values)
                foreach (var (_, record) in UniformEntries(entries))
                    if (seen.Add(record)) records.Add(record);
        if (records.Count == 0)
        {
            Log($"{town.Name}: no uniform to stock (testing)");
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
            foreach (string record in records)
            {
                bool put = _data.Items.Create(record, 1) is { } item && stock.HasRoomIn(Carried, item) && stock.AddTo(Carried, item);
                Log($"{town.Name}: {(put ? "put" : "no room for")} {_data.Db.Find(record)?.Name ?? record} in {name} (testing)");
            }
        if (targets.Count == 0) Log($"{town.Name}: nowhere to put the uniform: {where} (testing)");
        world.Machines.Touch();
    }

    /// <summary>Uniform key for town guards (maps to <see cref="TownState.Uniform"/>).</summary>
    public const string GuardUniformKey = "guard";

    /// <summary>Uniform key for wall gate guards (stored in <see cref="TownState.JobUniforms"/>; falls back to <see cref="TownState.Uniform"/> when unset).</summary>
    public const string GateGuardUniformKey = "guard:gate";

    /// <summary>Uniform key for enslaved town workers (armour and clothing only; never weapons).</summary>
    public const string SlaveUniformKey = "slave";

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
    static IEnumerable<(string Slot, string Record)> UniformOf(TownState state) => UniformEntries(state.Uniform);

    /// <summary>
    /// Parses a list of "slot|record" uniform entries.
    /// </summary>
    static IEnumerable<(string Slot, string Record)> UniformEntries(IReadOnlyList<string>? entries)
    {
        if (entries is null) yield break;
        foreach (string entry in entries)
        {
            int bar = entry.IndexOf('|');
            if (bar > 0) yield return (entry[..bar], entry[(bar + 1)..]);
        }
    }

    /// <summary>
    /// Formats a list of "slot|record" uniform entries as comma-separated item names, or empty string when none.
    /// </summary>
    string UniformNames(IReadOnlyList<string>? entries) =>
        entries is not { Count: > 0 } ? "" : string.Join(", ", UniformEntries(entries).Select(e => _data.Db.Find(e.Record)?.Name ?? e.Record));

    /// <summary>
    /// Sets or clears a uniform for any town job key (<see cref="GuardUniformKey"/>, <see cref="SlaveUniformKey"/>, or a work line's title key).
    /// </summary>
    void ApplySetJobUniform(World world, PlayerTown town, TownState state, string jobKey, CharacterId from, bool clear, double now, SimCommand? command = null)
    {
        if (string.IsNullOrEmpty(jobKey)) return;
        if (IsCityProperty(town) && jobKey is GuardUniformKey or GateGuardUniformKey or SlaveUniformKey
            or JailorTitleKey or HandlerTitleKey or PatrolLeaderTitleKey or RoadGuardTitleKey)
            return;
        if (jobKey == GuardUniformKey)
        {
            if (clear)
            {
                ApplySetUniform(world, town, state, CharacterId.None, now, command: command);
                return;
            }
            var src = !from.IsNone ? from : MpBridge.FirstSelectedForSeat(world, command);
            if (src.IsNone)
            {
                PostFactionMessage(world, town.Owner, "Click or select a character wearing the outfit you want to use as a uniform.");
                return;
            }
            ApplySetUniform(world, town, state, src, now, requireInTown: false, command: command);
            return;
        }

        if (clear)
        {
            if (!state.JobUniforms.Remove(jobKey, out var clearedEntries)) return;
            if (jobKey == GateGuardUniformKey && clearedEntries.Count > 0)
            {
                var gTable = world.Characters;
                foreach (var (gid, gInfo) in _gateGuards)
                {
                    if (gInfo.Town != state.Key) continue;
                    var gc = world.LastingIds.Find(new LastingId(gid));
                    if (!gc.IsNone && gTable.TryResolveNext(gc, out int gSlot) && gTable.Cold(gSlot) is { } gCold && _residents.TryGetValue(gid, out var gRes))
                        HandInUniform(world, town, state, gCold, FindSiteOrShell(world, gRes.Home), clearedEntries);
                }
            }
            state.Tell(now, $"cleared the {UniformLabel(jobKey)} uniform");
            Log($"{town.Name}: cleared {jobKey} uniform");
            _dirty = true;
            return;
        }

        var source = !from.IsNone ? from : MpBridge.FirstSelectedForSeat(world, command);
        if (source.IsNone)
        {
            PostFactionMessage(world, town.Owner, "Click or select a character wearing the outfit you want to use as a uniform.");
            return;
        }
        var table = world.Characters;
        if (!table.TryResolveNext(source, out int slot) || table.Cold(slot) is not { Inventory: { } inv } cold) return;
        if (SquadRegistry.IsAnimal(cold))
        {
            PostFactionMessage(world, town.Owner, "Animals cannot be used as a uniform template.");
            return;
        }
        if (cold.Medical is { Dead: true })
        {
            PostFactionMessage(world, town.Owner, "Select a living character wearing the outfit you want to copy.");
            return;
        }

        bool isSlave = jobKey == SlaveUniformKey;
        var entries = new List<string>();
        foreach (var item in inv.Items)
            if (item.ItemFunction == 6 && !item.LockedOn && !Meitou.Simulation.Locks.LockSystem.IsShackles(item) && item.Section is { } section && section != Carried && section != "backpack_attach")
                entries.Add($"{section}|{item.Record}");
        if (!isSlave && ReadyWeapon(inv) is { } weapon) entries.Add($"{WeaponSlot}|{weapon.Record}");
        if (entries.Count == 0)
        {
            PostFactionMessage(world, town.Owner, isSlave, $"{cold.Name} wears no clothing or armour for the slave uniform (slaves are not issued weapons).", $"{cold.Name} wears no armour or weapon to make a uniform of.");
            return;
        }
        entries.Sort(StringComparer.Ordinal);
        state.JobUniforms[jobKey] = entries;
        state.Tell(now, $"the {UniformLabel(jobKey)} uniform is now what {cold.Name} wears: {UniformNames(entries)}");
        Log($"{town.Name}: {jobKey} uniform set from {cold.Name}: {string.Join(", ", entries)}");
        _dirty = true;
    }

    /// <summary>
    /// Short readable label for a job uniform key in town news.
    /// </summary>
    string UniformLabel(string jobKey) => jobKey switch
    {
        GuardUniformKey => "town guard",
        GateGuardUniformKey => "gate guard",
        SlaveUniformKey => "slave",
        CounterTitleKey => "merchant",
        RunnerTitleKey => "porter",
        JailorTitleKey => "jailor",
        TraderTitleKey => "caravan trader",
        CaravanGuardTitleKey => "caravan guard",
        HandlerTitleKey => "beast handler",
        PatrolLeaderTitleKey => "road patrol leader",
        RoadGuardTitleKey => "road patrol guard",
        StewardTitleKey => "steward",
        _ when jobKey.StartsWith(CustomJobLine, StringComparison.Ordinal)
            && _customJobs.TryGetValue(jobKey[CustomJobLine.Length..], out var cjDef) => cjDef.Name,
        _ when jobKey.StartsWith("record:", StringComparison.Ordinal) =>
            _data.Db.Find(jobKey["record:".Length..].Split(':')[0])?.Name is { Length: > 0 } name ? name.ToLowerInvariant() : "job",
        _ when jobKey.StartsWith("custom:", StringComparison.Ordinal) =>
            FiefdomApi.FindJobKind(jobKey["custom:".Length..])?.DisplayName.ToLowerInvariant() ?? "job",
        _ => "job",
    };

    /// <summary>
    /// Effective guard uniform entries for guard <paramref name="id"/>: gate-specific uniform when they are a gate guard and one is set, else
    /// the town's main guard uniform.
    /// </summary>
    IReadOnlyList<string> AllGuardUniformEntries(TownState state)
    {
        if (!state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateEntries) || gateEntries.Count == 0)
            return state.Uniform;
        if (state.Uniform.Count == 0) return gateEntries;
        var combined = new List<string>(state.Uniform.Count + gateEntries.Count);
        combined.AddRange(state.Uniform);
        foreach (string e in gateEntries)
            if (!combined.Contains(e)) combined.Add(e);
        return combined;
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
    /// Sets or clears a town's uniform from what a player-faction character wears.
    /// </summary>
    void ApplySetUniform(World world, PlayerTown town, TownState state, CharacterId from, double now, bool requireInTown = true, SimCommand? command = null)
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
        if (!table.TryResolveNext(from, out int slot) || table.Cold(slot) is not { Inventory: { } inv } cold) return;
        if (SquadRegistry.IsAnimal(cold))
        {
            PostFactionMessage(world, town.Owner, "Animals cannot be used as a uniform template.");
            return;
        }
        if (cold.Medical is { Dead: true })
        {
            PostFactionMessage(world, town.Owner, "Select a living character wearing the outfit you want to copy.");
            return;
        }
        if (requireInTown && !InTown(world, table.Next[slot].Position, town)) return;

        var entries = new List<string>();
        foreach (var item in inv.Items)
            if (item.ItemFunction == 6 && !item.LockedOn && !Meitou.Simulation.Locks.LockSystem.IsShackles(item) && item.Section is { } section && section != Carried && section != "backpack_attach")
                entries.Add($"{section}|{item.Record}");
        if (ReadyWeapon(inv) is { } weapon) entries.Add($"{WeaponSlot}|{weapon.Record}");
        if (entries.Count == 0)
        {
            PostFactionMessage(world, town.Owner, $"{cold.Name} wears no armour or weapon to make a uniform of.");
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
    string UniformNames(TownState state) => UniformNames(state.Uniform);

    /// <summary>
    /// The storage boxes standing inside a guardhouse (its armory), with their ids, in id order.
    /// </summary>
    List<(string Id, Inventory Stock)> ArmoriesOf(World world, BuildSite house)
    {
        var found = new List<(string Id, Inventory Stock)>();
        foreach (var (m, site) in GetWorldIndex(world).HumanStorageMachines)
        {
            if (site.Parent == house.Id && site.Owner == house.Owner && m.Storage is { } stock)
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
            var townUniform = UniformOf(state).ToList();
            var gateUniform = state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateEntries) && gateEntries.Count > 0
                ? UniformEntries(gateEntries).ToList() : [];
            bool useGateUniform = gateUniform.Count > 0;
            if (townUniform.Count == 0 && !useGateUniform) continue;
            var lacking = new SortedDictionary<string, int>(StringComparer.Ordinal);
            bool touched = false;
            var townArmories = Guardhouses(world, town).SelectMany(h => ArmoriesOf(world, h.Site)).ToList();
            var townArmoryIds = new HashSet<string>(townArmories.Select(a => a.Id), StringComparer.Ordinal);
            var generalStock = TownStock(world, town.Number)
                .Where(b => !townArmoryIds.Contains(b.Site.Id))
                .Select(b => (b.Site.Id, b.Stock))
                .ToList();
            foreach (var squad in AllGuardSquads(world, town))
            {
                string homeId = squad.ModTags.TryGetValue(ModId, out string? tag) && tag.StartsWith(GuardTag, StringComparison.Ordinal)
                    ? tag[GuardTag.Length..] : "";
                var homeSite = FindSiteOrShell(world, homeId);
                bool isBarracks = homeSite is not null && (_rules.GetValueOrDefault(homeId) & BuildingRule.Guards) != 0;
                var guardSources = new List<(string Id, Inventory Stock)>();
                var seenSrc = new HashSet<string>(StringComparer.Ordinal);
                if (isBarracks)
                {
                    foreach (var a in ArmoriesOf(world, homeSite!))
                        if (seenSrc.Add(a.Id)) guardSources.Add(a);
                }
                foreach (var a in townArmories)
                    if (seenSrc.Add(a.Id)) guardSources.Add(a);
                foreach (var b in generalStock)
                    if (seenSrc.Add(b.Id)) guardSources.Add(b);
                string whereName = homeSite?.Name ?? town.Name;
                foreach (var member in squad.Members)
                {
                    if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { LastingId.IsNone: false, Medical.Dead: false, Inventory: { } inv } cold || cold.Faction != town.Owner) continue;
                    ulong id = cold.LastingId.Value;
                    // If this guard-class custom job holder has their own custom job uniform configured, let StepJobUniforms dress them instead.
                    if (_customJobHolders.TryGetValue(id, out var cjId) && state.JobUniforms.TryGetValue(CustomJobLine + cjId, out var cjU) && cjU.Count > 0)
                        continue;
                    var memberUniform = useGateUniform && IsGateGuard(id) ? gateUniform : townUniform;
                    if (memberUniform.Count == 0) continue;
                    foreach (var (slotName, record) in memberUniform)
                    {
                        if (UniformPieceOn(inv, slotName, record) is not null) continue;
                        if (!CanWear(cold, id, slotName, record)) continue;

                        var pos = table.Next[slot].Position;
                        bool near = InTown(world, pos, town);
                        // Awake and free: never changed while fighting, down, asleep, in a bed, held, or captured/unassigned from guards.
                        bool free = !cold.InCombat && cold.Medical is { Incapacitated: false } && cold.InSomething == HeldState.None
                            && table.Next[slot].Task != (byte)CharacterTask.Sleep
                            && (IsGuard(id) || IsGuardClassCustomHolder(id))
                            && !IsResidentAwayCaptured(world, id, state.Key);
                        if (near && free && TryIssue(world, town, state, cold, inv, slotName, record, guardSources, townArmoryIds, whereName, id))
                        {
                            touched = true;
                            continue;
                        }
                        if (!guardSources.Any(a => a.Stock.Items.Any(i => i.Record == record)))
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
    /// Stashes any conflicting worn gear (including both back and hip ready weapons when equipping <see cref="WeaponSlot"/>) into non-armory town
    /// stock first, or the character's pack when permitted, before calling <see cref="InventoryCommands.TryEquip"/>. Rolls every moved piece back
    /// to its exact original slot and grid coordinates if equipping fails.
    /// </summary>
    bool TryEquipReplacingSlot(World world, PlayerTown town, CharacterCold cold, Inventory inv, string slotName, ItemInstance piece,
        Inventory source, HashSet<string> armoryIds, bool keepOldInPack, out string movedSummary)
    {
        movedSummary = "";
        var conflicts = slotName == WeaponSlot
            ? inv.Items.Where(i => i.Section is "back" or "hip" && i.ItemFunction == 5).ToList()
            : inv.Items.Where(i => i.Section == slotName).ToList();
        if (conflicts.Any(i => i.LockedOn || (cold.SlaveState == 1 && Meitou.Simulation.Locks.LockSystem.IsShackles(i)))) return false;

        var moved = new List<(ItemInstance Item, Inventory? Box, string Section, int X, int Y, string Where)>(conflicts.Count);
        foreach (var old in conflicts)
        {
            string oldSection = old.Section ?? "";
            int oldX = old.X, oldY = old.Y;
            Inventory? destBox = null;
            string? where = null;
            if (FindTidyBox(world, town.Number, old) is { } boxId && !armoryIds.Contains(boxId)
                && world.Machines.Find(boxId)?.Storage is { } box
                && box.FindCell(Carried, old.Width, old.Height, out int bx, out int by))
            {
                inv.Remove(old);
                old.Section = Carried;
                old.X = bx;
                old.Y = by;
                box.Items.Add(old);
                destBox = box;
                where = $"town stock {boxId}";
            }
            else if (keepOldInPack && inv.FindCell(Carried, old.Width, old.Height, out int px, out int py))
            {
                inv.Remove(old);
                old.Section = Carried;
                old.X = px;
                old.Y = py;
                inv.Items.Add(old);
                where = "their pack";
            }
            if (where is null)
            {
                // Restore everything previously stashed before aborting.
                for (int r = moved.Count - 1; r >= 0; r--)
                {
                    var m = moved[r];
                    if (m.Box is not null) m.Box.Remove(m.Item);
                    else inv.Remove(m.Item);
                    m.Item.Section = m.Section;
                    m.Item.X = m.X;
                    m.Item.Y = m.Y;
                    inv.Items.Add(m.Item);
                }
                return false;
            }
            moved.Add((old, destBox, oldSection, oldX, oldY, where));
        }

        string srcSection = piece.Section ?? Carried;
        int srcX = piece.X, srcY = piece.Y;
        var one = piece.Quantity == 1 ? piece : piece.WithQuantity(1);
        if (one == piece) source.Remove(piece);
        else piece.Quantity -= 1;
        if (!InventoryCommands.TryEquip(inv, one, cold))
        {
            if (one == piece)
            {
                piece.Section = srcSection;
                piece.X = srcX;
                piece.Y = srcY;
                source.Items.Add(piece);
            }
            else
            {
                piece.Quantity += 1;
            }
            for (int r = moved.Count - 1; r >= 0; r--)
            {
                var m = moved[r];
                if (m.Box is not null) m.Box.Remove(m.Item);
                else inv.Remove(m.Item);
                m.Item.Section = m.Section;
                m.Item.X = m.X;
                m.Item.Y = m.Y;
                inv.Items.Add(m.Item);
            }
            return false;
        }
        if (moved.Count > 0)
        {
            if (moved.Any(m => m.Box is not null)) world.Machines.Touch();
            movedSummary = "; " + string.Join(", ", moved.Select(m => $"own {m.Item.Name} to {m.Where}"));
        }
        return true;
    }

    /// <summary>
    /// Puts one uniform piece on a guard: from an armory or town stock fallback, else bought at a town shop. Conflicting pieces go to non-armory
    /// town stock first (or pack), never into the armory. True when the guard now wears the piece.
    /// </summary>
    bool TryIssue(World world, PlayerTown town, TownState state, CharacterCold cold, Inventory inv, string slotName, string record,
        List<(string Id, Inventory Stock)> sources, HashSet<string> armoryIds, string houseName, ulong id)
    {
        ItemInstance? piece = null;
        Inventory? source = null;
        string from = "";
        foreach (var (srcId, stock) in sources)
        {
            if (stock.Items.FirstOrDefault(i => i.Record == record) is { } found)
            {
                piece = found;
                source = stock;
                from = armoryIds.Contains(srcId) ? $"the {houseName} armory" : $"town stock {srcId}";
                break;
            }
        }
        (Squad Merchant, long Price, string Counter)? sale = null;
        if (piece is null)
        {
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } guardSquad) return false;
            foreach (var (counter, merchantSquad, stock) in ActiveMerchantShops(world, town))
            {
                if (stock.Items.FirstOrDefault(i => i.Record == record) is not { } found) continue;
                long price = PriceOf(found);
                if (guardSquad.Money < price) continue;
                piece = found;
                source = stock;
                sale = (merchantSquad, price, counter.Id);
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

        string pieceName = piece.Name;
        if (!TryEquipReplacingSlot(world, town, cold, inv, slotName, piece, source, armoryIds, keepOldInPack: true, out string movedSummary))
            return false;

        if (sale is { } bought && world.Squads.Find(cold.SquadId) is { } payer)
        {
            payer.Money -= bought.Price;
            int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
            long cut = bought.Price * cutPercent / 100;
            AddTownMoney(world, town, cut);
            bought.Merchant.Money += bought.Price - cut;
            ReportSale(world, state.Key, town.Name, bought.Counter, cold, pieceName, bought.Price);
            RecordPlayerCut(state.Key, cut);
        }
        RefreshCharacterEquipment(cold);
        Log($"{cold.Name}: put on the uniform's {pieceName} from {from}{movedSummary}");
        return true;
    }

    /// <summary>
    /// <see cref="HandInUniform"/> for a guard of guardhouse <paramref name="houseId"/> in the town keyed <paramref name="townKey"/>.
    /// </summary>
    void HandInGuardUniform(World world, CharacterCold cold, string houseId, string townKey)
    {
        if (cold.Medical is { Dead: true }) return;
        if (!cold.LastingId.IsNone && IsResidentAwayCaptured(world, cold.LastingId.Value, townKey)) return;
        var state = TownOf(townKey);
        var entries = AllGuardUniformEntries(state);
        if (entries.Count == 0) return;
        foreach (var (town, s) in LiveTowns(world))
            if (s.Key == townKey)
            {
                HandInUniform(world, town, state, cold, FindSiteOrShell(world, houseId), entries);
                return;
            }
    }

    /// <summary>
    /// A guard leaving the guards hands in the uniform pieces they wear: each goes into their guardhouse's armory, else town stock; one with room
    /// in neither stays on them.
    /// </summary>
    void HandInUniform(World world, PlayerTown town, TownState state, CharacterCold cold, BuildSite? house, IReadOnlyList<string>? entriesOverride = null)
    {
        if (cold.Medical is { Dead: true }) return;
        var entries = entriesOverride ?? state.Uniform;
        if (entries.Count == 0 || cold.Inventory is not { } inv) return;
        var armories = house is null ? [] : ArmoriesOf(world, house);
        bool handedIn = false;
        foreach (var (slotName, record) in UniformEntries(entries))
        {
            if (UniformPieceOn(inv, slotName, record) is not { } piece) continue;
            Inventory? to = armories.FirstOrDefault(a => a.Stock.HasRoomIn(Carried, piece)).Stock;
            if (to is null && FindTidyBox(world, town.Number, piece) is { } boxId) to = world.Machines.Find(boxId)?.Storage;
            if (to is null || ItemMoves.Move(inv, piece, 1, to, Carried) == 0) continue;
            handedIn = true;
            Log($"{cold.Name}: handed in the uniform's {piece.Name}");
            world.Machines.Touch();
        }
        if (handedIn) RefreshCharacterEquipment(cold);
    }

    /// <summary>
    /// A porter's armory round, when one is needed: a uniform piece that guards of a guardhouse lack, that none of its armory boxes holds and that
    /// no porter is already bringing, taken from a town-stock box that is not an armory, and only when the porter has room for it. Returns the box to fetch from, the armory box to bring it
    /// to, and the record; null when no armory needs anything town stock has.
    /// </summary>
    (string From, string To, string Record, int Count)? ArmoryNeed(World world, PlayerTown town, TownState state, Inventory porter)
    {
        var townUniform = UniformOf(state).ToList();
        var gateUniform = state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateEntries) && gateEntries.Count > 0
            ? UniformEntries(gateEntries).ToList() : [];
        bool useGateUniform = gateUniform.Count > 0;
        if (townUniform.Count == 0 && !useGateUniform) return null;
        var table = world.Characters;
        var allPieces = new List<(string Slot, string Record)>(townUniform);
        if (useGateUniform)
        {
            foreach (var p in gateUniform)
                if (!allPieces.Contains(p)) allPieces.Add(p);
        }
        var allArmories = new HashSet<string>(StringComparer.Ordinal);
        var houses = Guardhouses(world, town).ToList();
        var perHouse = houses.Select(h => (House: h, Armories: ArmoriesOf(world, h.Site))).ToList();
        foreach (var (_, armories) in perHouse) foreach (var a in armories) allArmories.Add(a.Id);

        foreach (var (house, armories) in perHouse)
        {
            if (armories.Count == 0 || house.Squads.Count == 0) continue;
            foreach (var (slotName, record) in allPieces)
            {
                int missing = 0;
                foreach (var squad in house.Squads)
                foreach (var member in squad.Members)
                {
                    if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { Medical.Dead: false, LastingId.IsNone: false, Inventory: { } inv } c) continue;
                    ulong mid = c.LastingId.Value;
                    var memberUniform = useGateUniform && IsGateGuard(mid) ? gateUniform : townUniform;
                    if (!memberUniform.Contains((slotName, record))) continue;
                    if (UniformPieceOn(inv, slotName, record) is not null || _unfit.Contains((mid, record))) continue;
                    missing++;
                }
                if (missing == 0) continue;
                int held = armories.Sum(a => a.Stock.Items.Where(i => i.Record == record).Sum(i => i.Quantity));
                int coming = _rounds.Values
                    .Where(r => r.SupplyRecord == record && r.TidyBox is { } to && armories.Any(a => a.Id == to))
                    .Sum(r => Math.Max(1, r.PlannedUnits));
                int deficit = missing - held - coming;
                if (deficit <= 0) continue;
                var source = TownStock(world, town.Number).FirstOrDefault(b => !allArmories.Contains(b.Site.Id) && b.Stock.Items.Any(i => i.Record == record));
                if (source.Site is null) continue;
                var sample = source.Stock.Items.First(i => i.Record == record);
                if (!HasRoomForItem(porter, sample)) continue;
                var target = armories.FirstOrDefault(a => a.Stock.HasRoomIn(Carried, sample));
                if (target.Id is null) continue;
                int available = source.Stock.Items.Where(i => i.Record == record).Sum(i => i.Quantity);
                int count = Math.Min(deficit, available);
                return (source.Site.Id, target.Id, record, Math.Max(1, count));
            }
        }
        return null;
    }

    /// <summary>
    /// Returns the non-guard job uniform key for resident <paramref name="id"/>, or null when they hold no non-guard job.
    /// </summary>
    string? JobUniformKeyOf(World world, ulong id)
    {
        if (_customJobHolders.TryGetValue(id, out var cjId)) return CustomJobLine + cjId;
        if (RoleKey(RoleOf(id)) is { } roleKey) return roleKey;
        if (_holders.TryGetValue(id, out var h)) return HolderTitleKey(world, h);
        return null;
    }

    /// <summary>
    /// Every ten seconds, for each town with per-job or slave uniforms configured: issues missing uniform pieces to active non-guard job holders
    /// (from non-armory town stock, else bought from a town shop) and to enslaved town workers (from non-armory town stock only, armour/clothing only).
    /// </summary>
    void StepJobUniforms(World world)
    {
        if (world.Tick % 300 != 0) return;
        var table = world.Characters;
        foreach (var (town, state) in LiveTowns(world))
        {
            if (state.JobUniforms.Count == 0) continue;
            var allArmories = new HashSet<string>(Guardhouses(world, town).SelectMany(h => ArmoriesOf(world, h.Site)).Select(a => a.Id), StringComparer.Ordinal);
            var townBoxes = TownStock(world, town.Number)
                .Where(b => !allArmories.Contains(b.Site.Id))
                .Select(b => (b.Site.Id, b.Stock))
                .ToList();
            bool touched = false;

            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || IsGuard(id)) continue;
                if (JobUniformKeyOf(world, id) is not { } jobKey) continue;
                if (!state.JobUniforms.TryGetValue(jobKey, out var entries) || entries.Count == 0) continue;

                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical.Dead: false, Inventory: { } inv } cold || cold.Faction != town.Owner) continue;
                if (cold.InCombat || cold.Medical.Incapacitated || cold.InSomething != HeldState.None
                    || table.Next[slot].Task == (byte)CharacterTask.Sleep
                    || IsResidentAwayCaptured(world, id, state.Key)) continue;
                if (!InTown(world, table.Next[slot].Position, town)) continue;

                foreach (var (slotName, record) in UniformEntries(entries))
                {
                    if (slotName == WeaponSlot && inv.Items.Any(x => x.Section == WeaponSlot && x.TagOf(ModId) == IncinerateBackTag))
                        continue;
                    if (UniformPieceOn(inv, slotName, record) is not null) continue;
                    if (!CanWear(cold, id, slotName, record)) continue;
                    if (TryIssueJobPiece(world, town, state, cold, inv, slotName, record, townBoxes, allArmories, allowBuy: true, keepOldInPack: true, id))
                        touched = true;
                }
            }

            if (state.JobUniforms.TryGetValue(SlaveUniformKey, out var slaveEntries) && slaveEntries.Count > 0)
            {
                foreach (var (slaveId, rec) in _slaves)
                {
                    if (rec.Town != state.Key) continue;
                    var c = world.LastingIds.Find(new LastingId(slaveId));
                    if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { Medical.Dead: false, Inventory: { } inv } cold || cold.Faction == town.Owner) continue;
                    if (cold.SlaveState != 1 || cold.SlaveOwner != town.Owner) continue;
                    if (cold.InCombat || cold.Medical.Incapacitated || table.Next[slot].Task == (byte)CharacterTask.Sleep) continue;
                    if (!InTown(world, table.Next[slot].Position, town)) continue;

                    foreach (var (slotName, record) in UniformEntries(slaveEntries))
                    {
                        if (slotName == WeaponSlot) continue;
                        if (UniformPieceOn(inv, slotName, record) is not null) continue;
                        if (!CanWear(cold, slaveId, slotName, record)) continue;
                        if (TryIssueJobPiece(world, town, state, cold, inv, slotName, record, townBoxes, allArmories, allowBuy: false, keepOldInPack: false, slaveId))
                            touched = true;
                    }
                }
            }

            if (touched) world.Machines.Touch();
        }
    }

    /// <summary>
    /// Immediately dresses a newly enslaved character in any available slave uniform pieces from non-armory town stock.
    /// </summary>
    void DressSlaveInUniform(World world, int townNumber, TownState state, ulong slaveId, CharacterCold cold)
    {
        if (!state.JobUniforms.TryGetValue(SlaveUniformKey, out var slaveEntries) || slaveEntries.Count == 0) return;
        if (cold.Inventory is not { } inv) return;
        if (FindTownByNumber(world, townNumber) is not { } town) return;

        var allArmories = new HashSet<string>(Guardhouses(world, town).SelectMany(h => ArmoriesOf(world, h.Site)).Select(a => a.Id), StringComparer.Ordinal);
        var townBoxes = TownStock(world, townNumber)
            .Where(b => !allArmories.Contains(b.Site.Id))
            .Select(b => (b.Site.Id, b.Stock))
            .ToList();
        bool touched = false;
        foreach (var (slotName, record) in UniformEntries(slaveEntries))
        {
            if (slotName == WeaponSlot) continue;
            if (UniformPieceOn(inv, slotName, record) is not null) continue;
            if (!CanWear(cold, slaveId, slotName, record)) continue;
            if (TryIssueJobPiece(world, town, state, cold, inv, slotName, record, townBoxes, allArmories, allowBuy: false, keepOldInPack: false, slaveId, refresh: false))
                touched = true;
        }
        if (touched) world.Machines.Touch();
    }

    /// <summary>
    /// Issues one uniform piece for a non-guard worker or enslaved worker from non-armory town stock (or optionally bought at a town shop).
    /// Never unequips locked items (such as slave shackles).
    /// </summary>
    bool TryIssueJobPiece(World world, PlayerTown town, TownState state, CharacterCold cold, Inventory inv, string slotName, string record,
        List<(string Id, Inventory Stock)> townBoxes, HashSet<string> allArmories, bool allowBuy, bool keepOldInPack, ulong id, bool refresh = true)
    {
        ItemInstance? piece = null;
        Inventory? source = null;
        string from = "";
        foreach (var (boxId, stock) in townBoxes)
        {
            if (stock.Items.FirstOrDefault(i => i.Record == record) is { } found)
            {
                piece = found;
                source = stock;
                from = $"town stock {boxId}";
                break;
            }
        }
        (Squad Merchant, long Price, string Counter)? sale = null;
        if (piece is null && allowBuy && world.Squads.Find(cold.SquadId) is { OwnPurse: true } workerSquad)
        {
            foreach (var (counter, merchantSquad, stock) in ActiveMerchantShops(world, town))
            {
                if (stock.Items.FirstOrDefault(i => i.Record == record) is not { } found) continue;
                long price = PriceOf(found);
                if (workerSquad.Money < price) continue;
                piece = found;
                source = stock;
                sale = (merchantSquad, price, counter.Id);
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

        string pieceName = piece.Name;
        if (!TryEquipReplacingSlot(world, town, cold, inv, slotName, piece, source, allArmories, keepOldInPack, out string movedSummary))
            return false;

        if (sale is { } bought && world.Squads.Find(cold.SquadId) is { } payer)
        {
            payer.Money -= bought.Price;
            int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
            long cut = bought.Price * cutPercent / 100;
            AddTownMoney(world, town, cut);
            bought.Merchant.Money += bought.Price - cut;
            ReportSale(world, state.Key, town.Name, bought.Counter, cold, pieceName, bought.Price);
            RecordPlayerCut(state.Key, cut);
        }
        if (refresh) RefreshCharacterEquipment(cold);
        Log($"{cold.Name}: put on the job uniform's {pieceName} from {from}{movedSummary}");
        return true;
    }

    /// <summary>
    /// Hands in any non-guard job uniform currently worn by resident <paramref name="id"/> back into non-armory town stock.
    /// </summary>
    void HandInCurrentJobUniform(World world, ulong id, string? overrideKey = null)
    {
        if (!_residents.TryGetValue(id, out var resident)) return;
        string? jobKey = overrideKey ?? JobUniformKeyOf(world, id);
        if (string.IsNullOrEmpty(jobKey)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        HandInJobUniform(world, cold, resident.Town, jobKey);
    }

    /// <summary>
    /// Hands in worn uniform pieces for a non-guard job back into non-armory town stock when a resident leaves that job.
    /// </summary>
    void HandInJobUniform(World world, CharacterCold cold, string townKey, string? jobKey)
    {
        if (cold.Medical is { Dead: true }) return;
        if (!cold.LastingId.IsNone && IsResidentAwayCaptured(world, cold.LastingId.Value, townKey)) return;
        if (string.IsNullOrEmpty(jobKey) || cold.Inventory is not { } inv) return;
        var state = TownOf(townKey);
        if (!state.JobUniforms.TryGetValue(jobKey, out var entries) || entries.Count == 0) return;
        var town = FindTown(world, townKey);
        if (town is null) return;
        var allArmories = new HashSet<string>(Guardhouses(world, town).SelectMany(h => ArmoriesOf(world, h.Site)).Select(a => a.Id), StringComparer.Ordinal);
        bool handedIn = false;
        foreach (var (slotName, record) in UniformEntries(entries))
        {
            if (UniformPieceOn(inv, slotName, record) is not { LockedOn: false } piece) continue;
            if (FindTidyBox(world, town.Number, piece) is not { } boxId || allArmories.Contains(boxId)) continue;
            if (world.Machines.Find(boxId)?.Storage is not { } to || !to.HasRoomIn(Carried, piece)) continue;
            if (ItemMoves.Move(inv, piece, 1, to, Carried) == 0) continue;
            handedIn = true;
            Log($"{cold.Name}: handed in the job uniform's {piece.Name}");
            world.Machines.Touch();
        }
        if (handedIn) RefreshCharacterEquipment(cold);
    }
}
