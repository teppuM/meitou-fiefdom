using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Turns a non-player settlement where the player owns one or more purchased buildings into a scoped Fiefdom City Property, or stops managing it.
/// <paramref name="TownNumber"/> is the settlement's negative town panel number (<c>-(site.Index + 1)</c> when activating, or the active property's
/// negative number when stopping).
/// </summary>
public sealed record SetCityProperty(int TownNumber, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Persisted registration of a scoped City Property inside a non-player level settlement (saved in format 44).
/// Keyed by stable <see cref="SiteId"/> (never transient <see cref="TownSite.Index"/>) and owning faction so saves stay valid across mod-order
/// shifts and Free Clans multiplayer.
/// </summary>
sealed class CityPropertyEntry
{
    public required string Key { get; init; }
    public required string SiteId { get; init; }
    public required int OwnerFaction { get; init; }
    public bool Active { get; set; }
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// All registered City Properties in this save, keyed by stable town key (<c>"city:&lt;serial&gt;"</c>).
    /// </summary>
    readonly SortedDictionary<string, CityPropertyEntry> _cityProperties = new(StringComparer.Ordinal);

    /// <summary>
    /// Monotonic revision bumped whenever <see cref="_cityProperties"/> changes so runtime caches rebuild immediately.
    /// </summary>
    long _cityPropertyRev;

    /// <summary>
    /// Per-tick/revision runtime index of active City Properties, their virtual <see cref="PlayerTown"/> proxies, synthesized shells for intact
    /// bought level buildings that have no <see cref="BuildSite"/> in <c>world.Buildings</c>, and indoor furniture host mappings.
    /// </summary>
    sealed class CityPropertyRuntime
    {
        public readonly Dictionary<int, PlayerTown> ByNumber = [];
        public readonly Dictionary<int, int> SiteIndexByNumber = [];
        public readonly Dictionary<string, PlayerTown> ByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, BuildSite> ShellsByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> SiteToTown = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> FurnitureCanonicalHost = new(StringComparer.Ordinal);
        public readonly List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> OwnedHosts = [];
        public readonly List<(PlayerTown Town, CityPropertyEntry Entry)> ActiveList = [];
    }

    (World? World, long Tick, long BuildingRev, long PropRev) _cityRuntimeKey = (null, -1, -1, -1);
    CityPropertyRuntime _cityRuntime = new();

    /// <summary>
    /// Whether <paramref name="town"/> is a scoped City Property inside a non-player settlement rather than a player-built outpost.
    /// </summary>
    internal static bool IsCityProperty(PlayerTown town) => town.Number < 0;

    /// <summary>
    /// Whether <paramref name="number"/> is a negative City Property town number (never <see cref="TownStores.NoTown"/>).
    /// </summary>
    internal static bool IsCityPropertyNumber(int number) => number < 0 && number != TownStores.NoTown;

    /// <summary>
    /// Stable persisted identifier for a level <see cref="TownSite"/>.
    /// </summary>
    internal static string SiteStableId(TownSite site) =>
        !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;

    /// <summary>
    /// Allocates a collision-free negative runtime town number for a City Property at <paramref name="siteIndex"/> owned by
    /// <paramref name="ownerFaction"/>. Primary clan gets <c>-(siteIndex + 1)</c> (matching MeitouClient's Town Panel); additional clans in Free
    /// Clans multiplayer sharing the same city receive deterministic negative offsets.
    /// </summary>
    internal static int ComputeCityPropertyNumber(int siteIndex, int ownerFaction, IReadOnlySet<int> usedNumbers)
    {
        int baseNum = -(siteIndex + 1);
        if (!usedNumbers.Contains(baseNum) && baseNum != TownStores.NoTown) return baseNum;
        int secondary = baseNum - (Math.Max(0, ownerFaction) + 1) * 10000;
        while (usedNumbers.Contains(secondary) || secondary == TownStores.NoTown)
            secondary -= 10000;
        return secondary;
    }

    /// <summary>
    /// Whether <paramref name="living"/> is permitted on a bought building inside a scoped City Property (residents, guest inns, or nobody; no guard barracks).
    /// </summary>
    internal static bool IsAllowedCityLiving(Living living) => living is Living.Residents or Living.Guests or Living.Nobody;

    /// <summary>
    /// Whether <paramref name="kind"/> is permitted on a custom job inside a scoped City Property (indoor work, logistics, medicine, rest only).
    /// </summary>
    internal static bool IsAllowedCityCustomDuty(CustomDutyKind kind) => kind is
        CustomDutyKind.FirstAid
        or CustomDutyKind.Robotics
        or CustomDutyKind.Rescue
        or CustomDutyKind.Engineer
        or CustomDutyKind.DeliverMeals
        or CustomDutyKind.OperateMachine
        or CustomDutyKind.StandPost
        or CustomDutyKind.HaulStorage
        or CustomDutyKind.ModOffer
        or CustomDutyKind.HaulAllStorage
        or CustomDutyKind.FillWorkstations
        or CustomDutyKind.TownResearch
        or CustomDutyKind.Incinerate
        or CustomDutyKind.Rest;

    void ClearCityPropertyRuntime()
    {
        _cityRuntimeKey = (null, -1, -1, -1);
        _cityRuntime = new CityPropertyRuntime();
    }

    void ClearCityPropertyState()
    {
        _cityProperties.Clear();
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    /// <summary>
    /// Rebuilds the per-tick/revision runtime index of active City Properties, their owned buildings, and indoor furniture bindings.
    /// Zero-cost early return when no City Properties exist in this save.
    /// </summary>
    CityPropertyRuntime EnsureCityPropertyRuntime(World world)
    {
        if (world.Characters.Phase == TablePhase.Parallel)
            return _cityRuntime;

        if (_cityProperties.Count == 0)
        {
            if (_cityRuntime.ActiveList.Count > 0) ClearCityPropertyRuntime();
            return _cityRuntime;
        }

        var key = (world, world.Tick, world.Buildings.Revision, _cityPropertyRev);
        if (_cityRuntimeKey == key) return _cityRuntime;

        var rt = new CityPropertyRuntime();
        var usedNumbers = new HashSet<int>();

        // Index level sites by stable id once per rebuild.
        var sitesById = new Dictionary<string, TownSite>(StringComparer.Ordinal);
        foreach (var site in _data.Sites)
        {
            string sid = SiteStableId(site);
            if (!string.IsNullOrEmpty(sid)) sitesById.TryAdd(sid, site);
        }

        foreach (var entry in _cityProperties.Values)
        {
            if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
            if (!sitesById.TryGetValue(entry.SiteId, out var townSite)) continue;
            if (!world.Fixtures.OwnsPropertyIn(townSite.Index, entry.OwnerFaction)) continue;

            int num = ComputeCityPropertyNumber(townSite.Index, entry.OwnerFaction, usedNumbers);
            usedNumbers.Add(num);

            float maxOwnedDist = 0f;
            foreach (var b in townSite.Buildings)
            {
                if (!world.Fixtures.OwnsBuilding(b.Key, entry.OwnerFaction)) continue;
                float dx = b.Position.X - townSite.Position.X;
                float dz = b.Position.Z - townSite.Position.Z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                if (d > maxOwnedDist) maxOwnedDist = d;
            }

            var proxy = new PlayerTown
            {
                Number = num,
                Name = townSite.Town.ShownName(),
                Position = townSite.Position,
                Override = MathF.Max(MathF.Max(townSite.Town.Radius, 400f), maxOwnedDist + 160f),
                Owner = entry.OwnerFaction,
                Public = townSite.Town.IsPublic,
            };
            proxy.ModTags[ModId] = OnPrefix + entry.Key;

            rt.ByNumber[num] = proxy;
            rt.SiteIndexByNumber[num] = townSite.Index;
            rt.ByKey[entry.Key] = proxy;
            rt.ActiveList.Add((proxy, entry));

            foreach (var b in townSite.Buildings)
            {
                if (!world.Fixtures.OwnsBuilding(b.Key, entry.OwnerFaction)) continue;
                rt.SiteToTown[b.Key] = num;
                rt.OwnedHosts.Add((b.Key, b.InstanceId, b.Position, entry.OwnerFaction, num));

                if (world.Buildings.Find(b.Key) is null)
                {
                    bool pub = world.Fixtures.PublicOf(b.Key) ?? false;
                    var shell = new BuildSite
                    {
                        Id = b.Key,
                        Record = b.BuildingId,
                        Name = b.Name,
                        Position = b.Position,
                        Owner = entry.OwnerFaction,
                        Complete = true,
                        Destroyed = false,
                        Public = pub,
                        Materials = [],
                        CustomName = EngineHooks.FixtureCustomName(world.Fixtures, b.Key),
                        LevelTown = townSite.Town,
                    };
                    rt.ShellsByKey[b.Key] = shell;
                }
            }
        }

        // Bind player-owned indoor furniture placed inside bought city buildings (handling both canonical b.Key and bare b.InstanceId parents).
        if (rt.OwnedHosts.Count > 0)
        {
            foreach (var site in world.Buildings.All)
            {
                if (site.Town > 0 || string.IsNullOrEmpty(site.Parent) || !IsHumanFaction(world, site.Owner)) continue;
                if (TryMatchCityHost(rt.OwnedHosts, site, out int hostTown, out string hostKey))
                {
                    rt.SiteToTown[site.Id] = hostTown;
                    rt.FurnitureCanonicalHost[site.Id] = hostKey;
                }
            }
        }

        _cityRuntime = rt;
        _cityRuntimeKey = key;
        return rt;
    }

    static bool TryMatchCityHost(
        List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> hosts,
        BuildSite furniture,
        out int townNumber,
        out string canonicalHostKey)
    {
        string parent = furniture.Parent!;
        const float maxDistSq = 250f * 250f;
        for (int i = 0; i < hosts.Count; i++)
        {
            var h = hosts[i];
            if (h.OwnerFaction != furniture.Owner) continue;
            if (string.Equals(parent, h.HostKey, StringComparison.Ordinal))
            {
                townNumber = h.TownNumber;
                canonicalHostKey = h.HostKey;
                return true;
            }
            if (!string.IsNullOrEmpty(h.InstanceId) && string.Equals(parent, h.InstanceId, StringComparison.Ordinal))
            {
                float dx = furniture.Position.X - h.Pos.X;
                float dz = furniture.Position.Z - h.Pos.Z;
                if (dx * dx + dz * dz <= maxDistSq)
                {
                    townNumber = h.TownNumber;
                    canonicalHostKey = h.HostKey;
                    return true;
                }
            }
        }
        townNumber = 0;
        canonicalHostKey = "";
        return false;
    }

    /// <summary>
    /// Resolves any managed town number: positive player outpost via <c>world.Buildings.FindTown</c>, or negative active City Property proxy.
    /// </summary>
    PlayerTown? FindTownByNumber(World world, int number)
    {
        if (number > 0) return world.Buildings.FindTown(number);
        if (number < 0 && number != TownStores.NoTown && _cityProperties.Count > 0)
            return EnsureCityPropertyRuntime(world).ByNumber.GetValueOrDefault(number);
        return null;
    }

    /// <summary>
    /// Resolves a building <see cref="BuildSite"/> from <c>world.Buildings</c>, falling back to a synthesized shell for an intact bought city house.
    /// </summary>
    BuildSite? FindSiteOrShell(World world, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (world.Buildings.Find(id) is { } real) return real;
        if (_cityProperties.Count > 0 && EnsureCityPropertyRuntime(world).ShellsByKey.TryGetValue(id, out var shell))
            return shell;
        return null;
    }

    /// <summary>
    /// Resolves the canonical parent building key for <paramref name="site"/> (turning a bare level instance id on indoor city furniture into its
    /// zone-qualified <c>b.Key</c>).
    /// </summary>
    string? ResolveCanonicalParentKey(World world, BuildSite site)
    {
        if (string.IsNullOrEmpty(site.Parent)) return null;
        var rt = _cityProperties.Count > 0 ? EnsureCityPropertyRuntime(world) : _cityRuntime;
        if (rt.FurnitureCanonicalHost.TryGetValue(site.Id, out string? canon)) return canon;
        return site.Parent;
    }

    /// <summary>
    /// Resolves the parent building (<see cref="BuildSite"/> or bought city shell) of <paramref name="site"/>.
    /// </summary>
    BuildSite? FindParentSiteOrShell(World world, BuildSite site)
    {
        string? parentKey = ResolveCanonicalParentKey(world, site);
        return string.IsNullOrEmpty(parentKey) ? null : FindSiteOrShell(world, parentKey);
    }

    /// <summary>
    /// The level <see cref="TownSite.Index"/> for a City Property town number, or <c>-1</c> for player outposts.
    /// </summary>
    int CitySiteIndexOf(World world, int townNumber) =>
        townNumber < 0 && _cityProperties.Count > 0
            ? EnsureCityPropertyRuntime(world).SiteIndexByNumber.GetValueOrDefault(townNumber, -1)
            : -1;

    /// <summary>
    /// Multiplayer authorization gate for <see cref="SetCityProperty"/>: requires faction Owner/Leader standing and ownership of at least one
    /// building in that city (when enabling) or ownership of the active City Property (when disabling).
    /// </summary>
    bool CanToggleCityProperty(World world, SetCityProperty cmd, MpBridge.SeatInfo seat)
    {
        if (!seat.FactionExists || !seat.Leads) return false;
        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return false;
            return world.Fixtures.OwnsPropertyIn(siteIndex, seat.FactionIndex);
        }
        return FindTownByNumber(world, cmd.TownNumber) is { } town && IsCityProperty(town) && town.Owner == seat.FactionIndex;
    }

    void ApplySetCityProperty(World world, SetCityProperty cmd)
    {
        int ownerFaction = MpBridge.CommandSeat(cmd) > 0 ? SeatOf(world, cmd).FactionIndex : world.Player.Faction;
        if (!IsHumanFaction(world, ownerFaction)) return;

        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return;
            if (!world.Fixtures.OwnsPropertyIn(siteIndex, ownerFaction)) return;

            var townSite = _data.Sites[siteIndex];
            string sid = SiteStableId(townSite);
            CityPropertyEntry? existing = null;
            foreach (var e in _cityProperties.Values)
            {
                if (e.OwnerFaction == ownerFaction && string.Equals(e.SiteId, sid, StringComparison.Ordinal))
                {
                    existing = e;
                    break;
                }
            }

            if (existing is not null)
            {
                if (existing.Active) return;
                existing.Active = true;
            }
            else
            {
                string key = $"city:{++_serial}";
                existing = new CityPropertyEntry
                {
                    Key = key,
                    SiteId = sid,
                    OwnerFaction = ownerFaction,
                    Active = true,
                };
                _cityProperties[key] = existing;
            }

            _cityPropertyRev++;
            InvalidateWorldIndex();
            var state = TownOf(existing.Key);
            state.Open = false;
            state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}managed city property opened in {townSite.Town.ShownName()}");
            Log($"{townSite.Town.ShownName()}: city property {existing.Key} turned on (faction {ownerFaction})");
            _dirty = true;
            return;
        }

        // Turn off an active City Property cleanly (preserving saved rules, marks, and settings if re-enabled later).
        var activeTown = FindTownByNumber(world, cmd.TownNumber);
        if (activeTown is null || !IsCityProperty(activeTown) || activeTown.Owner != ownerFaction) return;
        string? keyOff = KeyOf(activeTown);
        if (keyOff is null || !_cityProperties.TryGetValue(keyOff, out var entryOff) || !entryOff.Active) return;

        CancelCityPropertyShopper(world, keyOff);
        WakeCityInnGuestsIn(world, townKey: keyOff);
        ReturnLentForTown(world, keyOff, "city property turned off");
        var table = world.Characters;
        foreach (var (rid, res) in _residents)
        {
            if (res.Town != keyOff) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold
                && (cold.Orders & Meitou.Simulation.Player.CharacterOrders.Passive) != 0)
            {
                cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
                Meitou.Simulation.Ai.DecisionSystem.Request(cold);
            }
        }
        foreach (var id in _residents.Where(p => p.Value.Town == keyOff).Select(p => p.Key).ToList())
            ClearOtherRoles(world, id);
        entryOff.Active = false;
        _cityPropertyRev++;
        InvalidateWorldIndex();
        Log($"{activeTown.Name}: city property {keyOff} turned off");
        _dirty = true;
    }

    void WriteCityProperties(BinaryWriter w)
    {
        w.Write(_cityProperties.Count);
        foreach (var entry in _cityProperties.Values)
        {
            w.Write(entry.Key);
            w.Write(entry.SiteId);
            w.Write(entry.OwnerFaction);
            w.Write(entry.Active);
        }
    }

    void ReadCityProperties(BinaryReader r)
    {
        _cityProperties.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string key = r.ReadString();
            string siteId = r.ReadString();
            int owner = r.ReadInt32();
            bool active = r.ReadBoolean();
            _cityProperties[key] = new CityPropertyEntry
            {
                Key = key,
                SiteId = siteId,
                OwnerFaction = owner,
                Active = active,
            };
        }
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    void HashCityProperties(ref StateHasher h)
    {
        h.Add(_cityProperties.Count + 4400);
        foreach (var entry in _cityProperties.Values)
        {
            h.Add(Rng.StableHash(entry.Key));
            h.Add(Rng.StableHash(entry.SiteId));
            h.Add(entry.OwnerFaction);
            h.Add(entry.Active ? 1 : 0);
        }
    }
}
