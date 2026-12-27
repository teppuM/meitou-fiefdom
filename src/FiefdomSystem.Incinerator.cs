using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Categories of unwanted items an Item Furnace worker or custom Incinerate duty may burn.
/// </summary>
[Flags]
public enum IncinerateCategory : byte
{
    None = 0,
    Weapons = 1,
    Armour = 2,
    Robotics = 4,
    Clutter = 8,
    All = Weapons | Armour | Robotics | Clutter,
}

/// <summary>
/// Sets which item categories and maximum gear quality grade (0..5) a town's Item Furnace workers may incinerate.
/// </summary>
public sealed record SetIncinerateFilter(int Town, IncinerateCategory Categories, byte MaxGrade) : SimCommand, IPausedCommand;

/// <summary>
/// Designates or removes a storage container as a disposal box (excluded from normal Town Stock so workers do not stash or cook from it).
/// </summary>
public sealed record ToggleDisposalBox(int Town, string BoxSiteId) : SimCommand, IPausedCommand;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Fiefdom's claimed job row for the Item Furnace incinerator post and <see cref="CustomDutyKind.Incinerate"/> custom job duty. Permanent:
    /// never renumber.
    /// </summary>
    public const int IncinerateRow = 7331;
    internal const string IncinerateBackTag = "incinerate_back";
    const float IncinerateChainRadius = 250f;
    const int MaxIncinerateGroundStops = 10;

    /// <summary>
    /// Lightweight 2D occupancy tracker mirroring <see cref="Inventory.FindCell"/> for an Item Furnace grid so workers scoop multi-item batches
    /// from disposal boxes and loose ground loot without over-filling the furnace.
    /// </summary>
    internal sealed class FurnaceGridTracker
    {
        readonly int _w;
        readonly int _h;
        readonly bool[] _occ;

        public FurnaceGridTracker(Inventory furnaceGrid)
        {
            _w = Math.Max(0, furnaceGrid.Width);
            _h = Math.Max(0, furnaceGrid.Height);
            _occ = new bool[_w * _h];
            foreach (var it in furnaceGrid.Items)
            {
                if (it.Section != Carried) continue;
                Mark(it.X, it.Y, it.Width, it.Height);
            }
        }

        internal FurnaceGridTracker(int width, int height, IEnumerable<(int X, int Y, int W, int H)> occupied)
        {
            _w = Math.Max(0, width);
            _h = Math.Max(0, height);
            _occ = new bool[_w * _h];
            foreach (var (x, y, w, h) in occupied) Mark(x, y, w, h);
        }

        void Mark(int x, int y, int w, int h)
        {
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            int x1 = Math.Min(_w, x + Math.Max(0, w)), y1 = Math.Min(_h, y + Math.Max(0, h));
            for (int yy = y0; yy < y1; yy++)
                for (int xx = x0; xx < x1; xx++)
                    _occ[yy * _w + xx] = true;
        }

        bool FindFree(int w, int h, out int fx, out int fy)
        {
            if (w <= 0 || h <= 0 || w > _w || h > _h)
            {
                fx = fy = 0;
                return false;
            }
            for (int y = 0; y + h <= _h; y++)
            {
                for (int x = 0; x + w <= _w; x++)
                {
                    bool free = true;
                    for (int yy = y; yy < y + h && free; yy++)
                        for (int xx = x; xx < x + w; xx++)
                            if (_occ[yy * _w + xx]) { free = false; break; }
                    if (!free) continue;
                    fx = x;
                    fy = y;
                    return true;
                }
            }
            fx = fy = 0;
            return false;
        }

        public bool CanReserve(int w, int h) => FindFree(w, h, out _, out _);

        public bool TryReserve(int w, int h)
        {
            if (!FindFree(w, h, out int x, out int y)) return false;
            Mark(x, y, w, h);
            return true;
        }

        public bool CanReserve(ItemInstance item, bool forceUpright = false)
        {
            var (w, h) = forceUpright ? UprightItemSize(item) : (item.Width, item.Height);
            return CanReserve(w, h);
        }

        public bool TryReserve(ItemInstance item, bool forceUpright = false)
        {
            var (w, h) = forceUpright ? UprightItemSize(item) : (item.Width, item.Height);
            return TryReserve(w, h);
        }

        public int CountFitSlots(int w, int h, int maxSlots)
        {
            if (maxSlots <= 0 || w <= 0 || h <= 0 || w > _w || h > _h) return 0;
            if (maxSlots == 1) return CanReserve(w, h) ? 1 : 0;
            var scratch = (bool[])_occ.Clone();
            int count = 0;
            while (count < maxSlots)
            {
                bool placed = false;
                for (int y = 0; y + h <= _h && !placed; y++)
                {
                    for (int x = 0; x + w <= _w; x++)
                    {
                        bool free = true;
                        for (int yy = y; yy < y + h && free; yy++)
                            for (int xx = x; xx < x + w; xx++)
                                if (scratch[yy * _w + xx]) { free = false; break; }
                        if (!free) continue;
                        for (int yy = y; yy < y + h; yy++)
                            for (int xx = x; xx < x + w; xx++)
                                scratch[yy * _w + xx] = true;
                        count++;
                        placed = true;
                        break;
                    }
                }
                if (!placed) break;
            }
            return count;
        }

        public int CountFitSlots(ItemInstance item, int maxSlots, bool forceUpright = false)
        {
            var (w, h) = forceUpright ? UprightItemSize(item) : (item.Width, item.Height);
            return CountFitSlots(w, h, maxSlots);
        }

        public int ReserveSlots(int w, int h, int slots)
        {
            int reserved = 0;
            for (int i = 0; i < slots; i++)
            {
                if (!TryReserve(w, h)) break;
                reserved++;
            }
            return reserved;
        }

        public int ReserveSlots(ItemInstance item, int slots, bool forceUpright = false)
        {
            var (w, h) = forceUpright ? UprightItemSize(item) : (item.Width, item.Height);
            return ReserveSlots(w, h, slots);
        }
    }

    FurnaceGridTracker BuildRemainingFurnaceTracker(Inventory furnaceGrid, Inventory workerInv, IncinerateRound round, TownState state, HashSet<string> uniforms)
    {
        var tracker = new FurnaceGridTracker(furnaceGrid);
        if (round.CargoCounts.Count == 0) return tracker;
        foreach (var (rec, qty) in round.CargoCounts)
        {
            int left = qty;
            void ReserveFrom(Inventory src, string? sectionFilter, bool taggedBack)
            {
                for (int i = src.Items.Count - 1; i >= 0 && left > 0; i--)
                {
                    var it = src.Items[i];
                    if (sectionFilter is not null && it.Section != sectionFilter) continue;
                    if (taggedBack && it.TagOf(ModId) != IncinerateBackTag) continue;
                    if (it.Record != rec) continue;
                    if (!MayIncinerateItem(it, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                    int take = Math.Min(left, it.Quantity);
                    int stackLimit = Math.Max(1, furnaceGrid.LimitOf(it));
                    int slots = Math.Max(1, (take + stackLimit - 1) / stackLimit);
                    tracker.ReserveSlots(it, slots, forceUpright: taggedBack);
                    left -= take;
                }
            }
            ReserveFrom(workerInv, Carried, taggedBack: false);
            if (workerInv.Backpack?.Contents is { } bag && left > 0) ReserveFrom(bag, null, taggedBack: false);
            if (round.CarriedInBack && left > 0) ReserveFrom(workerInv, "back", taggedBack: true);
        }
        return tracker;
    }

    /// <summary>
    /// Saved set of disposal container building ids (persisted and hashed in format 46). Disposal boxes are excluded from normal Town Stock,
    /// tidy targets, and merchant/caravan surplus scans.
    /// </summary>
    readonly SortedSet<string> _disposalBoxes = new(StringComparer.Ordinal);

    /// <summary>
    /// Active incinerator trip: empty furnace output to Town Stock, fetch from a disposal box or safe ground item, or carry cargo to burn.
    /// </summary>
    sealed class IncinerateRound
    {
        public string FurnaceId = "";
        public string PreferredFurnace = "";
        public string? TargetBoxId;
        public int TargetGroundId = -1;
        public int GroundStops;
        public string? StashBoxId;
        public bool EmptyingOutput;
        public bool CarryingToFurnace;
        public bool IgnitingOnly;
        public readonly SortedDictionary<string, int> CargoCounts = new(StringComparer.Ordinal);
        public bool CarriedInBack;
        public bool ReturningToDisposal;
        public bool Walking;
        public long WalkStarted;
        public long WalkLimit;
        public long LastActiveTick;
    }

    readonly Dictionary<ulong, IncinerateRound> _incinerateRounds = [];
    readonly Dictionary<int, long> _incinerateGroundSkip = [];
    readonly Dictionary<(ulong Id, string SiteId), long> _incinerateSiteSkip = [];
    readonly List<(ulong Id, string Key, bool IsCustom, string PostFurnace)> _incinerateStepScratch = [];
    readonly HashSet<ulong> _incinerateActiveScratch = [];
    HashSet<string>? _cachedAmmoRecords;
    HashSet<string>? _cachedResearchRecords;
    GameDatabase? _cachedSafetyDb;

    void ClearIncineratorRuntime()
    {
        _incinerateRounds.Clear();
        _incinerateGroundSkip.Clear();
        _incinerateSiteSkip.Clear();
        _incinerateStepScratch.Clear();
        _incinerateActiveScratch.Clear();
    }

    bool TrySwitchToAlternateDisposalBox(World world, PlayerTown town, ulong id, int slot, CharacterCold cold, IncinerateRound round)
    {
        foreach (string candId in _disposalBoxes)
        {
            if (candId == round.TargetBoxId) continue;
            if (_incinerateSiteSkip.TryGetValue((id, candId), out long until) && world.Tick < until) continue;
            if (world.Buildings.Find(candId) is not { Complete: true, Destroyed: false } dsite
                || dsite.Owner != town.Owner || TownOf(world, dsite) != town.Number || IsArmory(dsite)
                || world.Machines.Find(candId) is not { Data.IsStorage: true, Closed: false, Storage: { } })
                continue;
            round.TargetBoxId = candId;
            round.WalkStarted = 0;
            round.Walking = false;
            if (cold.Running is { Row: (TaskType)IncinerateRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
            return true;
        }
        return false;
    }

    void DropTaggedIncinerateBackItem(World world, int slot, CharacterCold cold)
    {
        if (cold.Inventory is not { } inv) return;
        bool changed = false;
        for (int i = inv.Items.Count - 1; i >= 0; i--)
        {
            var it = inv.Items[i];
            if (it.Section != "back" || it.TagOf(ModId) != IncinerateBackTag) continue;
            it.SetTag(ModId, "");
            inv.Remove(it);
            world.GroundItems.Drop(it, world.Characters.Next[slot].Position, 0f);
            changed = true;
        }
        if (changed) RefreshCharacterEquipment(cold);
    }

    void CancelIncinerateRound(World world, ulong id, int slot = -1, CharacterCold? cold = null, bool dropRow = false)
    {
        bool hadRound = _incinerateRounds.Remove(id, out var round);
        if (hadRound && round is { CarriedInBack: true })
        {
            int s = slot;
            CharacterCold? cc = cold;
            if (cc is null || s < 0)
            {
                var cid = world.LastingIds.Find(new LastingId(id));
                if (!cid.IsNone && world.Characters.TryResolveNext(cid, out int rs))
                {
                    s = rs;
                    cc = world.Characters.Cold(rs);
                }
            }
            if (s >= 0 && cc is not null)
                DropTaggedIncinerateBackItem(world, s, cc);
        }
        if (dropRow && cold is not null && slot >= 0)
            DropRow(world, slot, cold, IncinerateRow);
    }

    static (int Width, int Height) UprightItemSize(ItemInstance item) =>
        item.Rotated ? (item.Height, item.Width) : (item.Width, item.Height);

    static bool FurnaceGridFitsUpright(Inventory fGrid, ItemInstance item)
    {
        var (uw, uh) = UprightItemSize(item);
        return uw > 0 && uh > 0 && fGrid.FindCell(Carried, uw, uh, out _, out _);
    }

    static bool CanSlingLongWeaponOnBack(CharacterCold cold, Inventory inv, ItemInstance item)
    {
        if (item.Type is not (FcsRecordType.Weapon or FcsRecordType.Crossbow)) return false;
        if (item.Contents is not null || item.LockedOn) return false;
        if (InventoryCommands.SectionClosed(cold, "back")) return false;
        if (!item.WearableBy(cold.Race?.StringId, false)) return false;
        var (uw, uh) = UprightItemSize(item);
        if (uw is <= 0 or > 10 || uh is <= 0 or > 2) return false;
        return !inv.Items.Any(x => x.Section == "back");
    }

    static bool CanIncineratorCarryItem(CharacterCold cold, Inventory inv, ItemInstance item, out bool needsBackSling)
    {
        if (HasRoomForItem(inv, item))
        {
            needsBackSling = false;
            return true;
        }
        if (CanSlingLongWeaponOnBack(cold, inv, item))
        {
            needsBackSling = true;
            return true;
        }
        needsBackSling = false;
        return false;
    }

    bool TrySlingOneFromContainerToBack(CharacterCold cold, Inventory src, ItemInstance item, Inventory dst)
    {
        if (!CanSlingLongWeaponOnBack(cold, dst, item) || item.Quantity <= 0) return false;
        ItemInstance unit;
        if (item.Quantity == 1)
        {
            unit = item;
            src.Remove(item);
        }
        else
        {
            unit = item.WithQuantity(1);
            item.Quantity -= 1;
        }
        unit.SetTag(ModId, IncinerateBackTag);
        (unit.Section, unit.X, unit.Y) = ("back", 0, 0);
        dst.Items.Add(unit);
        RefreshCharacterEquipment(cold);
        return true;
    }

    bool TrySlingGroundItemToBack(CharacterCold cold, ItemInstance item, Inventory dst, out bool consumedAll)
    {
        consumedAll = false;
        if (!CanSlingLongWeaponOnBack(cold, dst, item) || item.Quantity <= 0) return false;
        ItemInstance unit;
        if (item.Quantity == 1)
        {
            unit = item;
            consumedAll = true;
        }
        else
        {
            unit = item.WithQuantity(1);
            item.Quantity -= 1;
        }
        unit.SetTag(ModId, IncinerateBackTag);
        (unit.Section, unit.X, unit.Y) = ("back", 0, 0);
        dst.Items.Add(unit);
        RefreshCharacterEquipment(cold);
        return true;
    }

    readonly record struct TownIncineratorGroundFilter(
        bool Active,
        IncinerateCategory Categories,
        byte MaxGrade,
        int MaxFurnaceW,
        int MaxFurnaceH,
        int MaxMainW,
        int MaxMainH,
        int MaxBagW,
        int MaxBagH,
        List<string?>? BackCapableRaces,
        HashSet<string>? ProtectedUniforms,
        HashSet<string>? ProtectedAmmo,
        HashSet<string>? ProtectedResearch)
    {
        public bool ShouldLeaveForIncinerator(ItemInstance item)
        {
            if (!Active) return false;
            var (uw, uh) = UprightItemSize(item);
            bool fitsMainOrBag = (item.Width <= MaxMainW && item.Height <= MaxMainH)
                || (item.Contents is null && item.Width <= MaxBagW && item.Height <= MaxBagH);
            bool fitsBack = BackCapableRaces is { Count: > 0 }
                && item.Type is (FcsRecordType.Weapon or FcsRecordType.Crossbow)
                && item.Contents is null
                && !item.LockedOn
                && uw is > 0 and <= 10
                && uh is > 0 and <= 2
                && BackCapableRaces.Any(r => item.WearableBy(r, false));
            if (!fitsMainOrBag && !fitsBack) return false;

            bool fitsFurnace = (fitsMainOrBag && item.Width <= MaxFurnaceW && item.Height <= MaxFurnaceH)
                || (uw <= MaxFurnaceW && uh <= MaxFurnaceH);
            if (!fitsFurnace) return false;

            return MayIncinerateItem(item, Categories, MaxGrade, ProtectedUniforms, ProtectedAmmo, ProtectedResearch);
        }
    }

    TownIncineratorGroundFilter BuildTownIncineratorGroundFilter(World world, PlayerTown town, string key)
    {
        var state = TownOf(key);
        if (state.IncinerateCategories == IncinerateCategory.None) return default;

        EnsureSafetyRecordSets();
        var uniforms = TownProtectedUniformRecords(state);
        int maxFurnaceW = 0, maxFurnaceH = 0;
        foreach (var (m, _) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsFurnace || m.Storage is not { } fg) continue;
            if (!m.Burning && fg.Items.Count > 0 && !CanSafelyIgniteFurnaceGrid(fg, state, uniforms)) continue;
            if (fg.Width > maxFurnaceW) maxFurnaceW = fg.Width;
            if (fg.Height > maxFurnaceH) maxFurnaceH = fg.Height;
        }
        if (maxFurnaceW <= 0 || maxFurnaceH <= 0) return default;

        var table = world.Characters;
        int maxMainW = 0, maxMainH = 0, maxBagW = 0, maxBagH = 0;
        List<string?>? backRaces = null;
        bool anyWorker = false;

        void InspectCandidate(ulong wid, bool isCustom, string postSite, Shift shift)
        {
            if (!_residents.TryGetValue(wid, out var wr) || wr.Town != key) return;
            if (PayOf(wid).Unpaid != 0 || IsResidentAwayCaptured(world, wid, key) || IsOnAwayTownGroup(world, wid, key)) return;
            var wc = world.LastingIds.Find(new LastingId(wid));
            if (wc.IsNone || !table.TryResolveNext(wc, out int wslot) || !table.Next[wslot].Alive) return;
            if (table.Cold(wslot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, IsImprisoned: false, Inventory: { } winv } wcold)
                return;
            if (!wcold.CarriedBy.IsNone || !IsHumanMember(world, wcold)) return;
            if (_musterActive.ContainsKey(wc) || HasRow(wcold, MusterRow)) return;
            if (isCustom)
            {
                if (!CustomDutyActive(world, wid, CustomDutyKind.Incinerate)) return;
            }
            else
            {
                if (!OnShiftFor(world, wid, shift, world.GameHours, healthyAndFed: true)) return;
                if (!wcold.Jobs.Any(j => j.Type == (TaskType)IncinerateRow && j.Site == postSite)) return;
            }

            anyWorker = true;
            if (winv.Width > maxMainW) maxMainW = winv.Width;
            if (winv.Height > maxMainH) maxMainH = winv.Height;
            if (winv.Backpack?.Contents is { } wbag)
            {
                if (wbag.Width > maxBagW) maxBagW = wbag.Width;
                if (wbag.Height > maxBagH) maxBagH = wbag.Height;
            }
            if (!InventoryCommands.SectionClosed(wcold, "back")
                && winv.Items.All(x => x.Section != "back" || x.TagOf(ModId) == IncinerateBackTag))
            {
                backRaces ??= [];
                string? rid = wcold.Race?.StringId;
                if (!backRaces.Contains(rid)) backRaces.Add(rid);
            }
        }

        foreach (var (id, h) in _holders)
        {
            if (h.Town != key || h.Offer != 0 || h.CustomKind is not null || h.Site.Length == 0) continue;
            if (world.Buildings.Find(h.Site) is not { Complete: true, Destroyed: false } fs || !FurnaceRecords.Contains(fs.Record)) continue;
            InspectCandidate(id, isCustom: false, h.Site, h.Shift);
        }
        foreach (var (cid, _) in _customJobHolders)
        {
            if (!HasCustomDuty(cid, CustomDutyKind.Incinerate)) continue;
            InspectCandidate(cid, isCustom: true, "", default);
        }
        if (!anyWorker) return default;

        return new TownIncineratorGroundFilter(
            Active: true,
            Categories: state.IncinerateCategories,
            MaxGrade: state.IncinerateMaxGrade,
            MaxFurnaceW: maxFurnaceW,
            MaxFurnaceH: maxFurnaceH,
            MaxMainW: maxMainW,
            MaxMainH: maxMainH,
            MaxBagW: maxBagW,
            MaxBagH: maxBagH,
            BackCapableRaces: backRaces,
            ProtectedUniforms: uniforms,
            ProtectedAmmo: _cachedAmmoRecords,
            ProtectedResearch: _cachedResearchRecords);
    }

    /// <summary>
    /// Maps an item's <see cref="ItemInstance.GearLevel"/> onto quality buckets 0..5 for gear, or 255 for non-gear items.
    /// Buckets: 0 (&lt;16 Rusted/Basic), 1 (16..35 Shoddy), 2 (36..50 Standard), 3 (51..65 High), 4 (66..80 Specialist/Catun), 5 (&gt;=81 Masterwork/Edge).
    /// </summary>
    internal static byte GearGradeBucket(ItemInstance item)
    {
        if (item.Type is not (FcsRecordType.Weapon or FcsRecordType.Armour or FcsRecordType.Crossbow or FcsRecordType.LimbReplacement))
            return 255;
        int lvl = item.GearLevel;
        return lvl < 16 ? (byte)0
            : lvl <= 35 ? (byte)1
            : lvl <= 50 ? (byte)2
            : lvl <= 65 ? (byte)3
            : lvl <= 80 ? (byte)4
            : (byte)5;
    }

    internal static string GradeBucketLabel(byte bucket) => bucket switch
    {
        0 => "Rusted / Basic",
        1 => "Shoddy",
        2 => "Standard",
        3 => "High",
        4 => "Specialist / Catun",
        5 => "Masterwork / Edge",
        _ => "",
    };

    internal static (HashSet<string> Ammo, HashSet<string> Research) BuildSafetyRecordSets(GameDatabase db)
    {
        var ammo = new HashSet<string>(StringComparer.Ordinal);
        var research = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rec in db.OfType(FcsRecordType.Crossbow))
        {
            foreach (var r in rec.GetReferences("ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) ammo.Add(r.TargetStringId);
            foreach (var r in rec.GetReferences("meitou ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) ammo.Add(r.TargetStringId);
        }
        foreach (var rec in db.OfType(FcsRecordType.Research))
        {
            foreach (var r in rec.GetReferences("cost"))
                if (r.Values.Value0 >= 0 && !string.IsNullOrEmpty(r.TargetStringId)) research.Add(r.TargetStringId);
        }
        return (ammo, research);
    }

    void EnsureSafetyRecordSets()
    {
        if (ReferenceEquals(_cachedSafetyDb, _data.Db) && _cachedAmmoRecords is not null && _cachedResearchRecords is not null)
            return;
        (_cachedAmmoRecords, _cachedResearchRecords) = BuildSafetyRecordSets(_data.Db);
        _cachedSafetyDb = _data.Db;
    }

    HashSet<string> TownProtectedUniformRecords(TownState state)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        static void AddEntries(HashSet<string> target, List<string> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                string e = entries[i];
                int bar = e.IndexOf('|');
                if (bar >= 0 && bar + 1 < e.Length) target.Add(e[(bar + 1)..]);
            }
        }
        AddEntries(set, state.Uniform);
        foreach (var list in state.JobUniforms.Values) AddEntries(set, list);
        return set;
    }

    /// <summary>
    /// Stock Kenshi's <c>item function</c> value for severed organic limbs (which vanilla <c>OperateStorage</c> hauls into Item Furnaces).
    /// </summary>
    internal const int SeveredLimbFunction = 17;

    /// <summary>
    /// Strict safety gate determining whether <paramref name="item"/> (from a disposal container or loose ground) may be burned in an Item Furnace.
    /// Always protects food, medical/splint/repair kits, crossbow ammo, blueprints/maps/research items, active uniforms, locked items, nested bags,
    /// and any gear above <paramref name="maxGrade"/>.
    /// </summary>
    internal static bool MayIncinerateItem(
        ItemInstance item,
        IncinerateCategory categories,
        byte maxGrade,
        IReadOnlySet<string>? protectedUniformRecords = null,
        IReadOnlySet<string>? protectedAmmoRecords = null,
        IReadOnlySet<string>? protectedResearchRecords = null)
    {
        if (categories == IncinerateCategory.None) return false;
        if (item.LockedOn || item.Quantity <= 0 || item.Contents is not null) return false;
        if (item.Type is FcsRecordType.Blueprint or FcsRecordType.MapItem or FcsRecordType.ZoneMap or FcsRecordType.Research or FcsRecordType.Container) return false;
        if (item.IsFood || item.ItemFunction is FeedSystem.FoodFunction or FeedSystem.RawFoodFunction) return false;
        if (item.ItemFunction is ItemInfo.FirstAidKitFunction or ItemInfo.RobotKitFunction or ItemInfo.SplintKitFunction or PlayerSystem.MoneyFunction or 11) return false;
        if (protectedUniformRecords is not null && protectedUniformRecords.Contains(item.Record)) return false;
        if (protectedAmmoRecords is not null && protectedAmmoRecords.Contains(item.Record)) return false;
        if (protectedResearchRecords is not null && protectedResearchRecords.Contains(item.Record)) return false;
        if (item.ItemFunction == SeveredLimbFunction)
            return (categories & (IncinerateCategory.Robotics | IncinerateCategory.Clutter)) != 0;

        return item.Type switch
        {
            FcsRecordType.Weapon or FcsRecordType.Crossbow => (categories & IncinerateCategory.Weapons) != 0 && GearGradeBucket(item) <= maxGrade,
            FcsRecordType.Armour => (categories & IncinerateCategory.Armour) != 0 && GearGradeBucket(item) <= maxGrade,
            FcsRecordType.LimbReplacement => (categories & IncinerateCategory.Robotics) != 0 && GearGradeBucket(item) <= maxGrade,
            _ => (categories & IncinerateCategory.Clutter) != 0,
        };
    }

    bool CanSafelyIgniteFurnaceGrid(Inventory grid, TownState state, HashSet<string> uniforms) =>
        CanSafelyIgniteFurnaceGridItems(grid, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords);

    internal static bool CanSafelyIgniteFurnaceGridItems(
        Inventory grid,
        IncinerateCategory categories,
        byte maxGrade,
        IReadOnlySet<string>? protectedUniformRecords = null,
        IReadOnlySet<string>? protectedAmmoRecords = null,
        IReadOnlySet<string>? protectedResearchRecords = null)
    {
        if (grid.Items.Count == 0) return false;
        for (int i = 0; i < grid.Items.Count; i++)
        {
            var it = grid.Items[i];
            if (it.ItemFunction == SeveredLimbFunction && !it.LockedOn && it.Contents is null && it.Quantity > 0)
                continue;
            if (!MayIncinerateItem(it, categories, maxGrade, protectedUniformRecords, protectedAmmoRecords, protectedResearchRecords))
                return false;
        }
        return true;
    }

    bool ApplyIncineratorCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetIncinerateFilter f:
            {
                if (FindTownByNumber(world, f.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                var state = TownOf(key);
                var cleanCats = f.Categories & IncinerateCategory.All;
                byte cleanGrade = (byte)Math.Clamp((int)f.MaxGrade, 0, 5);
                if (state.IncinerateCategories == cleanCats && state.IncinerateMaxGrade == cleanGrade) return true;
                state.IncinerateCategories = cleanCats;
                state.IncinerateMaxGrade = cleanGrade;
                state.Tell(world.GameHours, cleanCats == IncinerateCategory.None
                    ? "Item furnace incineration disabled"
                    : $"Item furnace burns {cleanCats} up to {GradeBucketLabel(cleanGrade)}");
                Log($"{town.Name}: incinerate filter set to {cleanCats}, max grade {cleanGrade}");
                _dirty = true;
                return true;
            }
            case ToggleDisposalBox d:
            {
                if (FindTownByNumber(world, d.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (string.IsNullOrEmpty(d.BoxSiteId) || world.Buildings.Find(d.BoxSiteId) is not { Complete: true, Destroyed: false } site
                    || site.Owner != town.Owner || TownOf(world, site) != town.Number || !StorageRecords.Contains(site.Record) || IsArmory(site))
                    return true;
                bool added = _disposalBoxes.Add(site.Id);
                if (added) _neverSellBoxes.Remove(site.Id);
                else _disposalBoxes.Remove(site.Id);
                TownOf(key).Tell(world.GameHours, added
                    ? $"{EngineHooks.SiteDisplayName(site)} marked as disposal box"
                    : $"{EngineHooks.SiteDisplayName(site)} is no longer a disposal box");
                Log($"{town.Name}: disposal box {site.Id} {(added ? "added" : "removed")}");
                ResetStoreCache();
                _dirty = true;
                return true;
            }
        }
        return false;
    }

    bool IsDisposalBox(string siteId) => _disposalBoxes.Count > 0 && _disposalBoxes.Contains(siteId);

    void StepIncinerators(World world)
    {
        if (_incinerateGroundSkip.Count > 0)
            foreach (var (k, until) in _incinerateGroundSkip.ToList())
                if (until <= world.Tick) _incinerateGroundSkip.Remove(k);
        if (_incinerateSiteSkip.Count > 0)
            foreach (var (k, until) in _incinerateSiteSkip.ToList())
                if (until <= world.Tick) _incinerateSiteSkip.Remove(k);

        _incinerateStepScratch.Clear();
        _incinerateActiveScratch.Clear();
        var live = new Dictionary<string, (PlayerTown Town, TownState State)>(StringComparer.Ordinal);
        foreach (var pair in LiveTowns(world)) live[pair.State.Key] = pair;

        foreach (var (id, h) in _holders)
        {
            if (h.Offer != 0 || h.CustomKind is not null || h.Site.Length == 0) continue;
            if (world.Buildings.Find(h.Site) is not { Complete: true, Destroyed: false } fs || !FurnaceRecords.Contains(fs.Record)) continue;
            if (_incinerateActiveScratch.Add(id)) _incinerateStepScratch.Add((id, h.Town, false, h.Site));
        }
        foreach (var (cid, _) in _customJobHolders)
        {
            if (HasCustomDuty(cid, CustomDutyKind.Incinerate) && _residents.TryGetValue(cid, out var cr) && _incinerateActiveScratch.Add(cid))
                _incinerateStepScratch.Add((cid, cr.Town, true, ""));
        }

        if (_incinerateRounds.Count > 0)
        {
            foreach (ulong rid in _incinerateRounds.Keys.ToList())
                if (!_incinerateActiveScratch.Contains(rid))
                    CancelIncinerateRound(world, rid);
        }
        if (_incinerateStepScratch.Count == 0) return;

        EnsureSafetyRecordSets();
        var table = world.Characters;
        var claimedGround = new HashSet<int>();
        foreach (var r in _incinerateRounds.Values)
            if (r.TargetGroundId >= 0) claimedGround.Add(r.TargetGroundId);
        foreach (var pr in _rounds.Values)
            if (pr.GroundId > 0) claimedGround.Add(pr.GroundId);

        foreach (var (id, key, isCustom, postFurnace) in _incinerateStepScratch)
        {
            if (!_residents.ContainsKey(id)) { CancelIncinerateRound(world, id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                CancelIncinerateRound(world, id);
                continue;
            }
            bool active = live.TryGetValue(key, out var townPair)
                && PayOf(id).Unpaid == 0
                && !IsResidentAwayCaptured(world, id, key)
                && !_musterActive.ContainsKey(c)
                && !HasRow(cold, MusterRow)
                && (isCustom ? CustomDutyActive(world, id, CustomDutyKind.Incinerate)
                    : _holders.TryGetValue(id, out var hh) && OnShiftFor(world, id, hh.Shift, world.GameHours, healthyAndFed: true));
            if (isCustom)
            {
                if (!active)
                {
                    CancelIncinerateRound(world, id, slot, cold, dropRow: true);
                    DropTaggedIncinerateBackItem(world, slot, cold);
                    continue;
                }
                SyncDutyRow(world, slot, cold, IncinerateRow, active: true);
            }
            else
            {
                bool hasPostJob = cold.Jobs.Any(j => j.Type == (TaskType)IncinerateRow && j.Site == postFurnace);
                if (!active || !hasPostJob)
                {
                    CancelIncinerateRound(world, id, slot, cold);
                    DropTaggedIncinerateBackItem(world, slot, cold);
                    if (cold.Running is { Row: (TaskType)IncinerateRow })
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                    continue;
                }
            }
            var (town, state) = townPair;
            if (cold.Inventory is not { } inv) continue;

            if (!_incinerateRounds.TryGetValue(id, out var round))
            {
                var taggedBack = inv.Items.FirstOrDefault(x => x.Section == "back" && x.TagOf(ModId) == IncinerateBackTag);
                if (taggedBack is not null)
                {
                    var resumeUniforms = TownProtectedUniformRecords(state);
                    if (CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.Incinerate : null)
                        && state.IncinerateCategories != IncinerateCategory.None
                        && MayIncinerateItem(taggedBack, state.IncinerateCategories, state.IncinerateMaxGrade,
                            resumeUniforms, _cachedAmmoRecords, _cachedResearchRecords)
                        && PickTownFurnace(world, town, state, resumeUniforms, id, postFurnace, requireIdleAndRoom: true, taggedBack, forceUpright: true) is { } resumeFurnace)
                    {
                        if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.Incinerate);
                        var resumed = new IncinerateRound
                        {
                            FurnaceId = resumeFurnace,
                            PreferredFurnace = postFurnace,
                            CarryingToFurnace = true,
                            CarriedInBack = true,
                            LastActiveTick = world.Tick,
                        };
                        resumed.CargoCounts[taggedBack.Record] = taggedBack.Quantity;
                        _incinerateRounds[id] = resumed;
                        if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                    }
                    else
                    {
                        DropTaggedIncinerateBackItem(world, slot, cold);
                    }
                    continue;
                }
                if (!CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.Incinerate : null))
                    continue;
                round = PlanIncinerateRound(world, town, state, id, postFurnace, table.Next[slot].Position, cold, inv, claimedGround);
                if (round is null) continue;
                if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.Incinerate);
                _incinerateRounds[id] = round;
                if (round.TargetGroundId >= 0) claimedGround.Add(round.TargetGroundId);
                if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                continue;
            }

            if (!CanContinueAssignedDuty(world, key, id, c, slot, cold))
            {
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    CancelIncinerateRound(world, id);
                continue;
            }
            if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
            bool runningInc = cold.Running is { Row: (TaskType)IncinerateRow };
            bool justArrived = !runningInc && round.Walking && table.Next[slot].Task == (byte)CharacterTask.Idle
                && cold.Running is null && !Orders.Holding(cold) && world.Tick - round.LastActiveTick <= SettlerEvery + 15;
            if (runningInc || justArrived) round.LastActiveTick = world.Tick;
            else
            {
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    CancelIncinerateRound(world, id);
                continue;
            }
            if (!round.Walking) continue;
            DriveIncinerateRound(world, town, state, id, slot, cold, inv, round, claimedGround);
        }
    }

    static bool FurnaceCanBurn(Machine m, ItemInstance? sample, bool forceUpright = false) =>
        !m.Burning
        && m.Output is { Full: false } output
        && output.Count < output.Recipe.Capacity
        && m.Storage is { } grid
        && (sample is null || (forceUpright ? FurnaceGridFitsUpright(grid, sample) : grid.HasRoomIn(Carried, sample)));

    bool FurnaceReadyToLoadAndBurn(Machine m, TownState state, HashSet<string> uniforms, ItemInstance? sample, bool forceUpright = false) =>
        FurnaceCanBurn(m, sample, forceUpright)
        && m.Storage is { } grid
        && (grid.Items.Count == 0 || CanSafelyIgniteFurnaceGrid(grid, state, uniforms));

    bool IsSafeGroundIncinerateItem(World world, PlayerTown town, TownState state, GroundItem g) =>
        g.Slot is null
        && g.Camp is null
        && (g.OwnedBy < 0 || g.OwnedBy == town.Owner)
        && InTownOrNearGate(world, g.Position, town)
        && OutsideSpotSafe(world, town, state.Key, g.Position);

    string? PickTownFurnace(World world, PlayerTown town, TownState state, HashSet<string> uniforms, ulong workerId, string preferredSite, bool requireIdleAndRoom,
        ItemInstance? sample = null, bool forceUpright = false)
    {
        if (preferredSite.Length > 0)
        {
            if (world.Buildings.Find(preferredSite) is { Complete: true, Destroyed: false } ps
                && world.Machines.Find(preferredSite) is { Data.IsFurnace: true } pm
                && (!_incinerateSiteSkip.TryGetValue((workerId, preferredSite), out long su) || su <= world.Tick)
                && (!requireIdleAndRoom || FurnaceReadyToLoadAndBurn(pm, state, uniforms, sample, forceUpright)))
                return preferredSite;
            return null;
        }
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsFurnace) continue;
            if (_incinerateSiteSkip.TryGetValue((workerId, site.Id), out long su) && su > world.Tick) continue;
            if (requireIdleAndRoom && !FurnaceReadyToLoadAndBurn(m, state, uniforms, sample, forceUpright)) continue;
            return site.Id;
        }
        return null;
    }

    IncinerateRound? PlanIncinerateRound(World world, PlayerTown town, TownState state, ulong workerId, string preferredFurnace,
        Vector3 from, CharacterCold cold, Inventory inv, HashSet<int> claimedGround)
    {
        // Step A: empty finished Raw Iron output from an assigned or town furnace into Town Stock so furnaces never stall full.
        // While actively burning, wait until the batch finishes (or reaches 10+ ore / full capacity) instead of running back and forth for 1 ore.
        string? outFurnace = preferredFurnace.Length > 0 ? preferredFurnace : null;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsFurnace || m.Output is not { Count: > 0 } output) continue;
            if (m.Burning && !output.Full && output.Count < 10) continue;
            if (outFurnace is not null && site.Id != outFurnace) continue;
            if (_incinerateSiteSkip.TryGetValue((workerId, site.Id), out long su) && su > world.Tick) continue;
            if (_data.Items.Create(output.Recipe.Item, 1) is not { } sample) continue;
            if (!HasRoomForItem(inv, sample)) continue;
            if (FindTidyBox(world, town.Number, sample) is not { } stashBox) continue;
            return new IncinerateRound
            {
                FurnaceId = site.Id,
                StashBoxId = stashBox,
                EmptyingOutput = true,
                LastActiveTick = world.Tick,
            };
        }

        var uniforms = TownProtectedUniformRecords(state);
        if (state.IncinerateCategories != IncinerateCategory.None)
        {
            // Step B: check designated disposal containers first.
            if (_disposalBoxes.Count > 0)
            {
                foreach (string boxId in _disposalBoxes)
                {
                    if (world.Buildings.Find(boxId) is not { Complete: true, Destroyed: false } bsite
                        || bsite.Owner != town.Owner || TownOf(world, bsite) != town.Number || IsArmory(bsite))
                        continue;
                    if (world.Machines.Find(boxId) is not { Data.IsStorage: true, Closed: false, Storage: { } bstock }) continue;
                    if (_incinerateSiteSkip.TryGetValue((workerId, boxId), out long bsu) && bsu > world.Tick) continue;
                    foreach (var it in bstock.Items)
                    {
                        if (!MayIncinerateItem(it, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                        if (!CanIncineratorCarryItem(cold, inv, it, out bool backSling)) continue;
                        if (PickTownFurnace(world, town, state, uniforms, workerId, preferredFurnace, requireIdleAndRoom: true, it, forceUpright: backSling) is not { } fId) continue;
                        return new IncinerateRound
                        {
                            FurnaceId = fId,
                            PreferredFurnace = preferredFurnace,
                            TargetBoxId = boxId,
                            LastActiveTick = world.Tick,
                        };
                    }
                }
            }

            // Step C: fall back to safe loose ground items within town or near gates (player outposts only; never sweep host NPC city streets).
            if (!IsCityProperty(town))
            {
                var from2 = new Vector2(from.X, from.Z);
                int bestGround = -1;
                string? bestFurnace = null;
                float bestD2 = float.MaxValue;
                foreach (var g in world.GroundItems.All)
                {
                    if (claimedGround.Contains(g.Id)) continue;
                    if (_incinerateGroundSkip.TryGetValue(g.Id, out long gsu) && gsu > world.Tick) continue;
                    if (!IsSafeGroundIncinerateItem(world, town, state, g)) continue;
                    if (!MayIncinerateItem(g.Item, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                    if (!CanIncineratorCarryItem(cold, inv, g.Item, out bool gBackSling)) continue;
                    if (PickTownFurnace(world, town, state, uniforms, workerId, preferredFurnace, requireIdleAndRoom: true, g.Item, forceUpright: gBackSling) is not { } fId) continue;
                    float d2 = Vector2.DistanceSquared(from2, new(g.Position.X, g.Position.Z));
                    if (bestGround < 0 || d2 < bestD2 || (d2 == bestD2 && g.Id < bestGround))
                    {
                        bestGround = g.Id;
                        bestFurnace = fId;
                        bestD2 = d2;
                    }
                }
                if (bestGround >= 0 && bestFurnace is not null)
                {
                    return new IncinerateRound
                    {
                        FurnaceId = bestFurnace,
                        PreferredFurnace = preferredFurnace,
                        TargetGroundId = bestGround,
                        LastActiveTick = world.Tick,
                    };
                }
            }
        }

        // Step D: ignite any idle assigned/town furnace whose grid already holds safe burnable items (such as severed limbs hauled in by porters).
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsFurnace || m.Burning || m.Storage is not { Items.Count: > 0 } fGrid) continue;
            if (outFurnace is not null && site.Id != outFurnace) continue;
            if (_incinerateSiteSkip.TryGetValue((workerId, site.Id), out long isu) && isu > world.Tick) continue;
            if (m.Output is not { Full: false } fOut || fOut.Count >= fOut.Recipe.Capacity) continue;
            if (!CanSafelyIgniteFurnaceGrid(fGrid, state, uniforms)) continue;
            return new IncinerateRound
            {
                FurnaceId = site.Id,
                CarryingToFurnace = true,
                IgnitingOnly = true,
                LastActiveTick = world.Tick,
            };
        }
        return null;
    }

    int TryTakeGroundItemForIncinerator(World world, CharacterCold cold, Inventory inv, IncinerateRound round, int groundId,
        Inventory furnaceGrid, FurnaceGridTracker furnaceTracker)
    {
        var peek = world.GroundItems.Find(groundId);
        if (peek is null) return 0;
        if (!CanIncineratorCarryItem(cold, inv, peek.Item, out bool needsBack)) return 0;
        if (needsBack && round.CarriedInBack) return 0;
        int stackLimit = Math.Max(1, furnaceGrid.LimitOf(peek.Item));
        int needSlots = Math.Max(1, (peek.Item.Quantity + stackLimit - 1) / stackLimit);
        int fitSlots = furnaceTracker.CountFitSlots(peek.Item, needSlots, forceUpright: needsBack);
        if (fitSlots <= 0) return 0;

        var taken = world.GroundItems.Take(groundId);
        if (taken is null) return 0;
        var item = taken.Item;
        int maxUnits = fitSlots >= needSlots ? item.Quantity : fitSlots * stackLimit;
        ItemInstance? holdBack = null;
        if (maxUnits < item.Quantity)
        {
            holdBack = item.WithQuantity(item.Quantity - maxUnits);
            item.Quantity = maxUnits;
        }
        int before = item.Quantity;
        bool usedBack = false;
        bool all = inv.AddTo(Carried, item);
        if (!all && item.Quantity > 0 && item.Contents is null && inv.Backpack?.Contents is { } bag)
            all = bag.AddTo("backpack_content", item);
        if (!all && item.Quantity == before && !round.CarriedInBack && furnaceTracker.CanReserve(item, forceUpright: true)
            && TrySlingGroundItemToBack(cold, item, inv, out bool consumedAll))
        {
            all = consumedAll;
            round.CarriedInBack = true;
            usedBack = true;
        }
        int got = all ? before : before - item.Quantity;
        if (got > 0)
        {
            round.CargoCounts[item.Record] = round.CargoCounts.GetValueOrDefault(item.Record) + got;
            int usedSlots = Math.Max(1, (got + stackLimit - 1) / stackLimit);
            furnaceTracker.ReserveSlots(item, usedSlots, forceUpright: usedBack);
        }
        int remainUnits = (all ? 0 : item.Quantity) + (holdBack?.Quantity ?? 0);
        if (remainUnits > 0)
        {
            var putBack = !all && item.Quantity > 0 ? item : holdBack!;
            putBack.Quantity = remainUnits;
            var r = taken.Rotation;
            float yaw = 2f * MathF.Atan2(r.Y, r.W);
            world.GroundItems.Place(putBack, taken.Position, yaw, null, taken.OwnedBy);
        }
        return got;
    }

    static void SwitchIncineratorToDelivery(World world, int slot, IncinerateRound round)
    {
        round.TargetBoxId = null;
        round.TargetGroundId = -1;
        round.CarryingToFurnace = true;
        round.Walking = false;
        round.WalkStarted = 0;
        TaskStart.End(world, slot, TaskEnd.Stopped);
        DecisionSystem.Request(world, slot);
    }

    void RedirectOrReturnIncineratorCargo(World world, PlayerTown town, TownState state, ulong id, int slot, IncinerateRound round, HashSet<string> uniforms)
    {
        if (round.FurnaceId.Length > 0)
            _incinerateSiteSkip[(id, round.FurnaceId)] = world.Tick + TidySkipTicks;
        if (round.CargoCounts.Count == 0)
        {
            CancelIncinerateRound(world, id);
            return;
        }
        if (PickTownFurnace(world, town, state, uniforms, id, "", requireIdleAndRoom: true) is { } altFurnace)
        {
            round.FurnaceId = altFurnace;
            SwitchIncineratorToDelivery(world, slot, round);
            return;
        }
        foreach (string dispId in _disposalBoxes)
        {
            if (world.Buildings.Find(dispId) is { Complete: true, Destroyed: false } ds
                && ds.Owner == town.Owner && TownOf(world, ds) == town.Number && !IsArmory(ds)
                && world.Machines.Find(dispId) is { Data.IsStorage: true, Closed: false })
            {
                round.TargetBoxId = dispId;
                round.TargetGroundId = -1;
                round.CarryingToFurnace = false;
                round.ReturningToDisposal = true;
                round.Walking = false;
                round.WalkStarted = 0;
                TaskStart.End(world, slot, TaskEnd.Stopped);
                DecisionSystem.Request(world, slot);
                return;
            }
        }
        CancelIncinerateRound(world, id);
    }

    void DriveIncinerateRound(World world, PlayerTown town, TownState state, ulong id, int slot, CharacterCold cold, Inventory inv, IncinerateRound round,
        HashSet<int> claimedGround)
    {
        var at = world.Characters.Next[slot].Position;
        Vector2 at2 = new(at.X, at.Z);

        // Emptying finished furnace output into Town Stock.
        if (round.EmptyingOutput)
        {
            if (!round.CarryingToFurnace && round.CargoCounts.Count == 0)
            {
                if (world.Buildings.Find(round.FurnaceId) is not { Complete: true, Destroyed: false } fsite
                    || world.Machines.Find(round.FurnaceId) is not { Data.IsFurnace: true, Output: { Count: > 0 } output })
                {
                    CancelIncinerateRound(world, id);
                    return;
                }
                if (!AtSiteStandSpot(world, slot, fsite))
                {
                    if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        _incinerateSiteSkip[(id, round.FurnaceId)] = world.Tick + TidySkipTicks;
                        CancelIncinerateRound(world, id);
                    }
                    else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        round.Walking = false;
                        DecisionSystem.Request(world, slot);
                    }
                    return;
                }
                if (_data.Items.Create(output.Recipe.Item, output.Count) is { } made)
                {
                    int before = made.Quantity;
                    bool all = inv.AddTo(Carried, made);
                    if (!all && made.Quantity > 0 && inv.Backpack?.Contents is { } bag)
                        all = bag.AddTo("backpack_content", made);
                    int took = all ? before : before - made.Quantity;
                    if (took > 0)
                    {
                        output.Count -= took;
                        round.CargoCounts[output.Recipe.Item] = took;
                        world.Machines.Touch();
                        round.Walking = false;
                        round.WalkStarted = 0;
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                        DecisionSystem.Request(world, slot);
                        return;
                    }
                }
                CancelIncinerateRound(world, id);
                return;
            }
            if (round.StashBoxId is null || world.Buildings.Find(round.StashBoxId) is not { Complete: true, Destroyed: false } ssite
                || world.Machines.Find(round.StashBoxId) is not { Closed: false, Storage: { } stock })
            {
                CancelIncinerateRound(world, id);
                return;
            }
            if (!AtSiteStandSpot(world, slot, ssite))
            {
                if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                {
                    _incinerateSiteSkip[(id, round.StashBoxId)] = world.Tick + TidySkipTicks;
                    CancelIncinerateRound(world, id);
                }
                else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    round.Walking = false;
                    DecisionSystem.Request(world, slot);
                }
                return;
            }
            int stored = 0;
            foreach (var (rec, qty) in round.CargoCounts.ToList())
            {
                int left = qty;
                for (int i = inv.Items.Count - 1; i >= 0 && left > 0; i--)
                {
                    var it = inv.Items[i];
                    if (it.Section != Carried || it.Record != rec) continue;
                    int mv = ItemMoves.Move(inv, it, Math.Min(left, it.Quantity), stock, Carried);
                    left -= mv; stored += mv;
                }
                if (inv.Backpack?.Contents is { } bag && left > 0)
                {
                    for (int i = bag.Items.Count - 1; i >= 0 && left > 0; i--)
                    {
                        var it = bag.Items[i];
                        if (it.Record != rec) continue;
                        int mv = ItemMoves.Move(bag, it, Math.Min(left, it.Quantity), stock, Carried);
                        left -= mv; stored += mv;
                    }
                }
            }
            if (stored > 0) world.Machines.Touch();
            CancelIncinerateRound(world, id);
            return;
        }

        // Return-to-disposal fallback if target furnace filled up mid-walk and no other furnace had room (keeps disposal items out of Town Stock).
        if (round.ReturningToDisposal)
        {
            if (round.TargetBoxId is not { } retBoxId || !IsDisposalBox(retBoxId)
                || world.Buildings.Find(retBoxId) is not { Complete: true, Destroyed: false } rsite
                || rsite.Owner != town.Owner || TownOf(world, rsite) != town.Number || IsArmory(rsite)
                || world.Machines.Find(retBoxId) is not { Data.IsStorage: true, Closed: false, Storage: { } rstock })
            {
                if (TrySwitchToAlternateDisposalBox(world, town, id, slot, cold, round)) return;
                CancelIncinerateRound(world, id);
                return;
            }
            if (!AtSiteStandSpot(world, slot, rsite))
            {
                if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                {
                    _incinerateSiteSkip[(id, retBoxId)] = world.Tick + TidySkipTicks;
                    if (TrySwitchToAlternateDisposalBox(world, town, id, slot, cold, round)) return;
                    CancelIncinerateRound(world, id);
                }
                else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    round.Walking = false;
                    DecisionSystem.Request(world, slot);
                }
                return;
            }
            int putBack = 0;
            bool anyLeft = false;
            foreach (var (rec, qty) in round.CargoCounts.ToList())
            {
                int left = qty;
                for (int i = inv.Items.Count - 1; i >= 0 && left > 0; i--)
                {
                    var it = inv.Items[i];
                    if (it.Section != Carried || it.Record != rec) continue;
                    int mv = ItemMoves.Move(inv, it, Math.Min(left, it.Quantity), rstock, Carried);
                    left -= mv; putBack += mv;
                }
                if (inv.Backpack?.Contents is { } rbag && left > 0)
                {
                    for (int i = rbag.Items.Count - 1; i >= 0 && left > 0; i--)
                    {
                        var it = rbag.Items[i];
                        if (it.Record != rec) continue;
                        int mv = ItemMoves.Move(rbag, it, Math.Min(left, it.Quantity), rstock, Carried);
                        left -= mv; putBack += mv;
                    }
                }
                if (round.CarriedInBack && left > 0)
                {
                    bool backChanged = false;
                    for (int i = inv.Items.Count - 1; i >= 0 && left > 0; i--)
                    {
                        var it = inv.Items[i];
                        if (it.Section != "back" || it.Record != rec || it.TagOf(ModId) != IncinerateBackTag) continue;
                        if (!FurnaceGridFitsUpright(rstock, it)) continue;
                        it.SetTag(ModId, "");
                        int mv = ItemMoves.Move(inv, it, Math.Min(left, it.Quantity), rstock, Carried);
                        if (mv > 0) { left -= mv; putBack += mv; backChanged = true; }
                        else it.SetTag(ModId, IncinerateBackTag);
                    }
                    if (backChanged) RefreshCharacterEquipment(cold);
                    if (!inv.Items.Any(x => x.Section == "back" && x.TagOf(ModId) == IncinerateBackTag))
                        round.CarriedInBack = false;
                }
                if (left <= 0) round.CargoCounts.Remove(rec);
                else { round.CargoCounts[rec] = left; anyLeft = true; }
            }
            if (putBack > 0) world.Machines.Touch();
            if (anyLeft)
            {
                _incinerateSiteSkip[(id, retBoxId)] = world.Tick + TidySkipTicks;
                if (TrySwitchToAlternateDisposalBox(world, town, id, slot, cold, round)) return;
            }
            CancelIncinerateRound(world, id);
            return;
        }

        // Loading phase: fetch from disposal box or loose ground item.
        if (!round.CarryingToFurnace)
        {
            var uniforms = TownProtectedUniformRecords(state);
            if (round.TargetBoxId is { } boxId)
            {
                if (!IsDisposalBox(boxId)
                    || world.Buildings.Find(boxId) is not { Complete: true, Destroyed: false } bsite
                    || bsite.Owner != town.Owner || TownOf(world, bsite) != town.Number || IsArmory(bsite)
                    || world.Machines.Find(boxId) is not { Data.IsStorage: true, Closed: false, Storage: { } bstock })
                {
                    CancelIncinerateRound(world, id);
                    return;
                }
                if (!AtSiteStandSpot(world, slot, bsite))
                {
                    if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        _incinerateSiteSkip[(id, boxId)] = world.Tick + TidySkipTicks;
                        CancelIncinerateRound(world, id);
                    }
                    else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        round.Walking = false;
                        DecisionSystem.Request(world, slot);
                    }
                    return;
                }
                var targetFurnace = world.Machines.Find(round.FurnaceId) is { Data.IsFurnace: true } tfm ? tfm : null;
                if (targetFurnace is null || !FurnaceReadyToLoadAndBurn(targetFurnace, state, uniforms, null) || targetFurnace.Storage is not { } fGrid)
                {
                    if (PickTownFurnace(world, town, state, uniforms, id, round.PreferredFurnace, requireIdleAndRoom: true) is { } altFid
                        && world.Machines.Find(altFid) is { Data.IsFurnace: true, Storage: { } altGrid } altFm)
                    {
                        round.FurnaceId = altFid;
                        targetFurnace = altFm;
                        fGrid = altGrid;
                    }
                    else
                    {
                        CancelIncinerateRound(world, id);
                        return;
                    }
                }
                // Scoop as many matching stacks as fit in both the worker (pockets, worn backpack, and optional back sling) and the target furnace grid.
                var furnaceTracker = BuildRemainingFurnaceTracker(fGrid, inv, round, state, uniforms);
                int took = 0;
                bool sawEligible = false;
                for (int i = bstock.Items.Count - 1; i >= 0; i--)
                {
                    var it = bstock.Items[i];
                    if (!MayIncinerateItem(it, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                    sawEligible = true;
                    bool fitsCarrierMainOrBag = HasRoomForItem(inv, it);
                    bool needsBack = !fitsCarrierMainOrBag;
                    if (needsBack && (round.CarriedInBack || !CanSlingLongWeaponOnBack(cold, inv, it))) continue;
                    int stackLimit = Math.Max(1, fGrid.LimitOf(it));
                    int needSlots = Math.Max(1, (it.Quantity + stackLimit - 1) / stackLimit);
                    int fitSlots = furnaceTracker.CountFitSlots(it, needSlots, forceUpright: needsBack);
                    if (fitSlots <= 0) continue;
                    int maxUnits = fitSlots >= needSlots ? it.Quantity : fitSlots * stackLimit;
                    int mv = fitsCarrierMainOrBag ? MoveIntoCarrier(bstock, it, maxUnits, inv) : 0;
                    bool usedBack = false;
                    if (mv == 0 && !round.CarriedInBack && furnaceTracker.CanReserve(it, forceUpright: true)
                        && TrySlingOneFromContainerToBack(cold, bstock, it, inv))
                    {
                        mv = 1;
                        round.CarriedInBack = true;
                        usedBack = true;
                    }
                    if (mv > 0)
                    {
                        round.CargoCounts[it.Record] = round.CargoCounts.GetValueOrDefault(it.Record) + mv;
                        int usedSlots = Math.Max(1, (mv + stackLimit - 1) / stackLimit);
                        furnaceTracker.ReserveSlots(it, usedSlots, forceUpright: usedBack);
                        took += mv;
                    }
                }
                if (took <= 0)
                {
                    if (sawEligible) _incinerateSiteSkip[(id, boxId)] = world.Tick + TidySkipTicks;
                    CancelIncinerateRound(world, id);
                    return;
                }
                world.Machines.Touch();
                SwitchIncineratorToDelivery(world, slot, round);
                return;
            }
            if (round.TargetGroundId >= 0)
            {
                void DeliverOrFallback()
                {
                    if (world.Buildings.Find(round.FurnaceId) is { Complete: true, Destroyed: false }
                        && world.Machines.Find(round.FurnaceId) is { Data.IsFurnace: true } fm0
                        && FurnaceReadyToLoadAndBurn(fm0, state, uniforms, null))
                        SwitchIncineratorToDelivery(world, slot, round);
                    else
                        RedirectOrReturnIncineratorCargo(world, town, state, id, slot, round, uniforms);
                }
                var g = world.GroundItems.Find(round.TargetGroundId);
                if (g is null || !IsSafeGroundIncinerateItem(world, town, state, g)
                    || !MayIncinerateItem(g.Item, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords))
                {
                    if (round.CargoCounts.Count > 0) DeliverOrFallback();
                    else CancelIncinerateRound(world, id);
                    return;
                }
                if (Vector2.Distance(at2, new(g.Position.X, g.Position.Z)) > PorterReach)
                {
                    if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        _incinerateGroundSkip[round.TargetGroundId] = world.Tick + TidySkipTicks;
                        if (round.CargoCounts.Count > 0) DeliverOrFallback();
                        else CancelIncinerateRound(world, id);
                    }
                    else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        round.Walking = false;
                        DecisionSystem.Request(world, slot);
                    }
                    return;
                }
                var targetFurnace = world.Machines.Find(round.FurnaceId) is { Data.IsFurnace: true } gfm ? gfm : null;
                if (targetFurnace is null || !FurnaceReadyToLoadAndBurn(targetFurnace, state, uniforms, null) || targetFurnace.Storage is not { } gfGrid)
                {
                    if (PickTownFurnace(world, town, state, uniforms, id, round.PreferredFurnace, requireIdleAndRoom: true) is { } altFid
                        && world.Machines.Find(altFid) is { Data.IsFurnace: true, Storage: { } altGrid } altFm)
                    {
                        round.FurnaceId = altFid;
                        targetFurnace = altFm;
                        gfGrid = altGrid;
                    }
                    else
                    {
                        if (round.CargoCounts.Count > 0) RedirectOrReturnIncineratorCargo(world, town, state, id, slot, round, uniforms);
                        else CancelIncinerateRound(world, id);
                        return;
                    }
                }
                var pilePos = g.Position;
                var furnaceTracker = BuildRemainingFurnaceTracker(gfGrid, inv, round, state, uniforms);
                int primaryGot = TryTakeGroundItemForIncinerator(world, cold, inv, round, round.TargetGroundId, gfGrid, furnaceTracker);
                if (primaryGot <= 0 && round.CargoCounts.Count == 0)
                {
                    _incinerateGroundSkip[round.TargetGroundId] = world.Tick + TidySkipTicks;
                    CancelIncinerateRound(world, id);
                    return;
                }

                // Scoop additional nearby burnable ground items in the same pile (within PileScoopRadius) so one stop clears the pile.
                float pileR2 = PileScoopRadius * PileScoopRadius;
                var pileExtras = new List<(int Id, float D2)>();
                foreach (var other in world.GroundItems.All)
                {
                    if (other.Id == round.TargetGroundId || claimedGround.Contains(other.Id)) continue;
                    if (_incinerateGroundSkip.TryGetValue(other.Id, out long skipUntil) && skipUntil > world.Tick) continue;
                    float d2 = Vector2.DistanceSquared(new(other.Position.X, other.Position.Z), new(pilePos.X, pilePos.Z));
                    if (d2 > pileR2) continue;
                    if (!IsSafeGroundIncinerateItem(world, town, state, other)) continue;
                    if (!MayIncinerateItem(other.Item, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                    pileExtras.Add((other.Id, d2));
                }
                if (pileExtras.Count > 0)
                {
                    pileExtras.Sort(static (a, b) =>
                    {
                        int dc = a.D2.CompareTo(b.D2);
                        return dc != 0 ? dc : a.Id.CompareTo(b.Id);
                    });
                    for (int ei = 0; ei < pileExtras.Count; ei++)
                    {
                        int extraId = pileExtras[ei].Id;
                        if (TryTakeGroundItemForIncinerator(world, cold, inv, round, extraId, gfGrid, furnaceTracker) > 0)
                            claimedGround.Add(extraId);
                    }
                }

                if (round.CargoCounts.Count == 0)
                {
                    CancelIncinerateRound(world, id);
                    return;
                }

                // If both the worker and the furnace still have room, chain to the nearest safe burnable ground item nearby before walking back.
                if (round.GroundStops + 1 < MaxIncinerateGroundStops)
                {
                    float chainR2 = IncinerateChainRadius * IncinerateChainRadius;
                    int nextGround = -1;
                    float bestD2 = float.MaxValue;
                    foreach (var cand in world.GroundItems.All)
                    {
                        if (cand.Id == round.TargetGroundId || claimedGround.Contains(cand.Id)) continue;
                        if (_incinerateGroundSkip.TryGetValue(cand.Id, out long csu) && csu > world.Tick) continue;
                        float d2 = Vector2.DistanceSquared(at2, new(cand.Position.X, cand.Position.Z));
                        if (d2 > chainR2) continue;
                        if (!IsSafeGroundIncinerateItem(world, town, state, cand)) continue;
                        if (!MayIncinerateItem(cand.Item, state.IncinerateCategories, state.IncinerateMaxGrade, uniforms, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                        if (!CanIncineratorCarryItem(cold, inv, cand.Item, out bool cBack)) continue;
                        if (cBack && round.CarriedInBack) continue;
                        if (!furnaceTracker.CanReserve(cand.Item, forceUpright: cBack)) continue;
                        if (nextGround < 0 || d2 < bestD2 || (d2 == bestD2 && cand.Id < nextGround))
                        {
                            nextGround = cand.Id;
                            bestD2 = d2;
                        }
                    }
                    if (nextGround >= 0)
                    {
                        round.TargetGroundId = nextGround;
                        round.GroundStops++;
                        claimedGround.Add(nextGround);
                        round.Walking = false;
                        round.WalkStarted = 0;
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                        DecisionSystem.Request(world, slot);
                        return;
                    }
                }

                SwitchIncineratorToDelivery(world, slot, round);
                return;
            }
            CancelIncinerateRound(world, id);
            return;
        }

        // Delivery phase: walk to the Item Furnace, load its storage grid, and ignite it.
        var uniformsDeliver = TownProtectedUniformRecords(state);
        if (world.Buildings.Find(round.FurnaceId) is not { Complete: true, Destroyed: false } furnaceSite
            || world.Machines.Find(round.FurnaceId) is not { Data.IsFurnace: true, Storage: { } grid } furnace)
        {
            RedirectOrReturnIncineratorCargo(world, town, state, id, slot, round, uniformsDeliver);
            return;
        }
        if (!AtSiteStandSpot(world, slot, furnaceSite))
        {
            if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
            {
                RedirectOrReturnIncineratorCargo(world, town, state, id, slot, round, uniformsDeliver);
            }
            else if (world.Characters.Next[slot].Task != (byte)CharacterTask.GoTo)
            {
                round.Walking = false;
                DecisionSystem.Request(world, slot);
            }
            return;
        }
        int loaded = 0;
        bool furnaceLoadable = !furnace.Burning && !furnace.Closed
            && furnace.Output is { Full: false } fOutReady && fOutReady.Count < fOutReady.Recipe.Capacity
            && (grid.Items.Count == 0 || CanSafelyIgniteFurnaceGrid(grid, state, uniformsDeliver));
        if (furnaceLoadable)
        {
            foreach (var (rec, qty) in round.CargoCounts.ToList())
            {
                int left = qty;
                void LoadFrom(Inventory src, string? sectionFilter)
                {
                    for (int i = src.Items.Count - 1; i >= 0 && left > 0; i--)
                    {
                        var it = src.Items[i];
                        if (sectionFilter is not null && it.Section != sectionFilter) continue;
                        if (it.Record != rec) continue;
                        if (!MayIncinerateItem(it, state.IncinerateCategories, state.IncinerateMaxGrade, uniformsDeliver, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                        int mv = ItemMoves.Move(src, it, Math.Min(left, it.Quantity), grid, Carried);
                        left -= mv;
                        loaded += mv;
                    }
                }
                LoadFrom(inv, sectionFilter: Carried);
                if (inv.Backpack?.Contents is { } bag && left > 0) LoadFrom(bag, sectionFilter: null);
                if (round.CarriedInBack && left > 0)
                {
                    bool backChanged = false;
                    for (int i = inv.Items.Count - 1; i >= 0 && left > 0; i--)
                    {
                        var it = inv.Items[i];
                        if (it.Section != "back" || it.Record != rec || it.TagOf(ModId) != IncinerateBackTag) continue;
                        if (!MayIncinerateItem(it, state.IncinerateCategories, state.IncinerateMaxGrade, uniformsDeliver, _cachedAmmoRecords, _cachedResearchRecords)) continue;
                        if (!FurnaceGridFitsUpright(grid, it)) continue;
                        it.SetTag(ModId, "");
                        int mv = ItemMoves.Move(inv, it, Math.Min(left, it.Quantity), grid, Carried);
                        if (mv > 0) { left -= mv; loaded += mv; backChanged = true; }
                        else it.SetTag(ModId, IncinerateBackTag);
                    }
                    if (backChanged) RefreshCharacterEquipment(cold);
                    if (!inv.Items.Any(x => x.Section == "back" && x.TagOf(ModId) == IncinerateBackTag))
                        round.CarriedInBack = false;
                }
                if (left <= 0) round.CargoCounts.Remove(rec);
                else round.CargoCounts[rec] = left;
            }
        }
        if ((loaded > 0 || round.IgnitingOnly) && !furnace.Burning && grid.Items.Count > 0
            && furnace.Output is { Full: false } fOut && fOut.Count < fOut.Recipe.Capacity
            && CanSafelyIgniteFurnaceGrid(grid, state, uniformsDeliver))
        {
            furnace.Burning = true;
            furnace.BurnLevel = 1f;
            fOut.Progress = 0f;
            furnace.Status = 2;
            world.Machines.Touch();
            Log(loaded > 0
                ? $"{cold.Name}: loaded {loaded} item unit(s) into {furnaceSite.Name} and ignited it"
                : $"{cold.Name}: lit loaded {furnaceSite.Name} ({grid.Items.Count} stack(s)) and ignited it");
        }
        else if (loaded > 0)
        {
            world.Machines.Touch();
        }
        // If leftover items remain (or furnace started burning / filled mid-walk), redirect to another idle furnace or return to a disposal box.
        if (round.CargoCounts.Count > 0)
        {
            RedirectOrReturnIncineratorCargo(world, town, state, id, slot, round, uniformsDeliver);
            return;
        }
        CancelIncinerateRound(world, id);
    }

    void StartIncinerate(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || !_incinerateRounds.TryGetValue(cold.LastingId.Value, out var round))
            return;

        var from = table.Next[slot].Position;
        Vector3 point;
        if (round.EmptyingOutput && !round.CarryingToFurnace && round.CargoCounts.Count == 0
            && world.Buildings.Find(round.FurnaceId) is { } ef)
            point = FindSiteStandSpot(world, ef, from);
        else if (round.EmptyingOutput && round.StashBoxId is { } sb && world.Buildings.Find(sb) is { } sbs)
            point = FindSiteStandSpot(world, sbs, from);
        else if (!round.CarryingToFurnace && round.TargetBoxId is { } tb && world.Buildings.Find(tb) is { } tbs)
            point = FindSiteStandSpot(world, tbs, from);
        else if (!round.CarryingToFurnace && round.TargetGroundId >= 0 && world.GroundItems.Find(round.TargetGroundId) is { } g)
            point = g.Position;
        else if (round.CarryingToFurnace && world.Buildings.Find(round.FurnaceId) is { } df)
            point = FindSiteStandSpot(world, df, from);
        else return;

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)IncinerateRow, TaskSource.Job)
        {
            Job = k,
            Point = point,
            Mode = (byte)SpeedMode.Free,
        });
        round.Walking = true;
        if (round.WalkStarted == 0)
        {
            round.WalkStarted = world.Tick;
            round.WalkLimit = TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * Vector2.Distance(new(from.X, from.Z), new(point.X, point.Z)));
        }
    }

    sealed class IncinerateJobSource(FiefdomSystem owner) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false, Medical: { Incapacitated: false, Crawling: false }, IsImprisoned: false, InCombat: false, Fleeing: false } cold)
                return DecisionCheck.No("unavailable");
            if (!cold.Carrying.IsNone || !cold.CarriedBy.IsNone || Orders.Holding(cold))
                return DecisionCheck.No("busy");
            if (cold.Running is { Row: (TaskType)IncinerateRow, Source: TaskSource.Job } run && run.Job == k
                && table.Next[slot].Task == (byte)CharacterTask.GoTo
                && owner._incinerateRounds.TryGetValue(cold.LastingId.Value, out var activeRound) && activeRound.Walking)
                return DecisionCheck.Runs;
            return owner._incinerateRounds.ContainsKey(cold.LastingId.Value)
                ? DecisionCheck.Run
                : DecisionCheck.No("nothing to incinerate");
        }

        public void Start(World world, int slot, int k) => owner.StartIncinerate(world, slot, k);

        public void Stop(World world, int slot, int k)
        {
            if (world.Characters.Cold(slot) is { Running.Row: (TaskType)IncinerateRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }
}
