using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// What other mods read of the towns (<see cref="FiefdomApi.GetTowns"/> and the rest), the actions they send (<see cref="PayCharacter"/>,
/// <see cref="OweFromWage"/>, <see cref="PostTownNews"/>, <see cref="ResidentShops"/>), and the role-change report.
/// </summary>
public sealed partial class FiefdomSystem
{
    #region Questions

    /// <summary>
    /// Every live Fiefdom town, in key order.
    /// </summary>
    internal IReadOnlyList<FiefdomTownInfo> TownInfos(World world)
    {
        var list = new List<FiefdomTownInfo>();
        foreach (var (town, state) in LiveTowns(world).OrderBy(t => t.State.Key, StringComparer.Ordinal))
        {
            var markedRaces = new SortedSet<string>(state.AttackOnSight, StringComparer.Ordinal);
            markedRaces.UnionWith(state.AttackRaceSexes.Keys);
            list.Add(new FiefdomTownInfo(state.Key, town.Number, town.Name, Centre(town), town.Radius, state.Steward, state.Captain, state.Law,
                state.EnslavePrisoners, state.Open, [.. markedRaces], [.. state.AttackFactions]));
        }
        return list;
    }

    /// <summary>
    /// Whether <paramref name="at"/> lies inside the town <paramref name="townKey"/>.
    /// </summary>
    internal bool IsInTownApi(World world, string townKey, Vector3 at) =>
        !string.IsNullOrEmpty(townKey) && FindTown(world, townKey) is { } town && IsFiefdom(world, town) && InTown(world, at, town);

    /// <summary>
    /// The building ids of the town's stock boxes.
    /// </summary>
    internal IReadOnlyList<string> TownStockSites(World world, string townKey)
    {
        if (string.IsNullOrEmpty(townKey) || FindTown(world, townKey) is not { } town || !IsFiefdom(world, town)) return [];
        var list = new List<string>();
        foreach (var (site, _) in TownStock(world, town.Number)) list.Add(site.Id);
        return list;
    }

    /// <summary>
    /// The prisoners in the town's cages.
    /// </summary>
    internal IReadOnlyList<FiefdomPrisonerInfo> PrisonerInfos(World world, string townKey)
    {
        if (string.IsNullOrEmpty(townKey) || FindTown(world, townKey) is not { } town || !IsFiefdom(world, town)) return [];
        var list = new List<FiefdomPrisonerInfo>();
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold || cold.Faction == town.Owner) continue;
            if (cold.Medical is { Dead: true } || Meitou.Simulation.Factions.SquadRegistry.IsAnimal(cold)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || site.Owner != town.Owner || TownOf(world, site) != town.Number || !CageAllowed(world, cageId))
                continue;
            ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
            if (lid != 0 && _slaves.ContainsKey(lid)) continue;
            if (cold.SlaveState != 0 && cold.SlaveOwner == town.Owner) continue;
            var sentence = lid != 0 && _sentences.TryGetValue(lid, out var mark) ? mark.Sentence : Sentence.None;
            list.Add(new FiefdomPrisonerInfo(table.IdOf(s), lid, cold.Name, cageId, sentence));
        }
        return list;
    }

    #endregion

    #region Actions

    /// <summary>
    /// Handles the actions other mods send; returns true when handled.
    /// </summary>
    bool ApplyActionCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case PayCharacter pay:
                ApplyPayCharacter(world, pay);
                return true;

            case OweFromWage owe:
                if (owe.Character == 0 || owe.Amount == 0) return true;
                long owed = Math.Max(0, _fineOwed.GetValueOrDefault(owe.Character) + owe.Amount);
                if (owed > 0) _fineOwed[owe.Character] = owed;
                else _fineOwed.Remove(owe.Character);
                _dirty = true;
                return true;

            case PostTownNews news:
                if (string.IsNullOrWhiteSpace(news.Text) || string.IsNullOrEmpty(news.TownKey) || !_towns.ContainsKey(news.TownKey)) return true;
                TownOf(news.TownKey).Tell(world.GameHours, news.Text.Trim());
                _dirty = true;
                return true;

            case ResidentShops shop:
                if (_residents.TryGetValue(shop.Character, out var r) && FindTown(world, r.Town) is { } town && IsFiefdom(world, town))
                    ResidentBuysAtTownShop(world, town, TownOf(r.Town), shop.Character, shop.MaxPrice, shop.Kinds, shop.Site ?? "", shop.UseUp, shop.Items);
                return true;

            case ResidentLeaves leaves:
                ApplyResidentLeaves(world, leaves);
                return true;

            case ResidentErrand errand:
                ApplyErrand(world, errand);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Moves money between characters' squad purses and the player's money, as much as the payer has.
    /// </summary>
    void ApplyPayCharacter(World world, PayCharacter pay)
    {
        if (pay.Amount <= 0 || pay.From == pay.To) return;
        var from = pay.From == 0 ? null : PurseOf(world, pay.From);
        if (pay.From != 0 && from is null) return;
        var to = pay.To == 0 ? null : PurseOf(world, pay.To);
        if (pay.To != 0 && to is null) return;
        if (from is not null && to is not null && from.Id == to.Id) return;

        string townKey = _residents.TryGetValue(pay.From, out var pr) ? pr.Town : _residents.TryGetValue(pay.To, out var tr) ? tr.Town : "";
        int ownerFaction = townKey.Length > 0 ? TownOwnerIndex(world, townKey) : SeatOf(world, pay).FactionIndex;

        long have = from is null ? MpBridge.GetMoney(world, ownerFaction) : from.Money;
        long paid = Math.Min(pay.Amount, Math.Max(0, have));
        if (paid <= 0) return;
        if (from is null) MpBridge.AddMoney(world, ownerFaction, -paid);
        else from.Money -= paid;
        if (to is null) MpBridge.AddMoney(world, ownerFaction, paid);
        else to.Money += paid;

        if (!string.IsNullOrWhiteSpace(pay.Reason))
        {
            if (townKey.Length > 0 && _towns.ContainsKey(townKey)) TownOf(townKey).Tell(world.GameHours, pay.Reason.Trim());
        }
        _dirty = true;
    }

    /// <summary>
    /// The squad purse of the character with <paramref name="lid"/>, when their squad keeps one of its own.
    /// </summary>
    static Meitou.Simulation.Factions.Squad? PurseOf(World world, ulong lid)
    {
        var cid = world.LastingIds.Find(new LastingId(lid));
        if (cid.IsNone || !world.Characters.TryResolveNext(cid, out int slot) || world.Characters.Cold(slot) is not { } cold) return null;
        return world.Squads.Find(cold.SquadId) is { OwnPurse: true } squad ? squad : null;
    }

    /// <summary>
    /// A resident buys one thing at a stocked merchant's counter of their town, costing at most <paramref name="maxPrice"/> and half their
    /// squad's purse, of the <paramref name="kinds"/> (none: any) and <paramref name="items"/> (null or empty: any), at the counter or building
    /// <paramref name="where"/> (empty: any); used up on the spot with <paramref name="useUp"/>, else carried. True when they bought something.
    /// </summary>
    bool ResidentBuysAtTownShop(World world, PlayerTown town, TownState state, ulong lid, long maxPrice, Goods kinds = Goods.None, string where = "",
        bool useUp = false, IReadOnlyList<string>? items = null)
    {
        if (maxPrice <= 0) return false;
        var table = world.Characters;
        var cid = world.LastingIds.Find(new LastingId(lid));
        if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive) return false;
        if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, Inventory: { } inv } cold || cold.Faction != town.Owner)
            return false;
        if (!InTown(world, table.Next[slot].Position, town)) return false;
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true, Money: > 0 } buyerSquad) return false;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        long limit = Math.Min(maxPrice, buyerSquad.Money / 2);

        foreach (var (siteId, _) in _shops)
        {
            if (world.Buildings.Find(siteId) is not { Complete: true, Destroyed: false } site || TownOf(world, site) != town.Number) continue;
            if (where.Length > 0 && site.Id != where && ResolveCanonicalParentKey(world, site) != where) continue;
            var merchantSquad = ShopSquadOf(world, siteId);
            if (merchantSquad?.Shop?.Stock is not { Items.Count: > 0 } stock || merchantSquad.Id == buyerSquad.Id) continue;

            ItemInstance? pick = null;
            foreach (var it in stock.Items)
            {
                long p = PriceOf(it);
                if (p <= 0 || p > limit) continue;
                if (kinds != Goods.None && (KindOf(it) & kinds) == 0) continue;
                if (items is { Count: > 0 } && !items.Contains(it.Record)) continue;
                var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                if (useUp || inv.HasRoomIn(Carried, sample)) { pick = it; break; }
            }
            if (pick is null) continue;

            long price = PriceOf(pick);
            var one = pick.Quantity == 1 ? pick : pick.WithQuantity(1);
            if (one == pick) stock.Remove(pick);
            else pick.Quantity -= 1;
            if (!useUp) inv.AddTo(Carried, one);
            buyerSquad.Money -= price;
            long cut = price * cutPercent / 100;
            AddTownMoney(world, town, cut);
            merchantSquad.Money += price - cut;
            RecordPlayerCut(state.Key, cut);
            EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, actorLastingId: MerchantOf(world, siteId) ?? 0,
                targetLastingId: lid, detail: one.Name, amount: price);
            Log($"{town.Name}: {cold.Name} bought {one.Name} for {price}c{(useUp ? " and used it up" : "")}");
            _dirty = true;
            return true;
        }
        return false;
    }

    #endregion

    #region Role change report

    /// <summary>
    /// Each town's steward and captain as last reported, so a change by any path is reported once (not saved: filled without reporting on
    /// load).
    /// </summary>
    readonly Dictionary<string, (ulong Steward, ulong Captain)> _reportedRoles = new(StringComparer.Ordinal);

    /// <summary>
    /// Fills <see cref="_reportedRoles"/> from the towns as they stand, reporting nothing (on load).
    /// </summary>
    void SeedReportedRoles()
    {
        _reportedRoles.Clear();
        foreach (var (key, state) in _towns) _reportedRoles[key] = (state.Steward, state.Captain);
    }

    /// <summary>
    /// Reports any town's steward or captain changing during this tick (run at the end of every tick's slow step, so a change is reported in
    /// the tick it happened and a save never falls between the two). Costs nothing while no mod listens to town events.
    /// </summary>
    void ReportAllRoleChanges(World world)
    {
        if (!FiefdomApi.HasTownEventListeners)
        {
            if (_reportedRoles.Count > 0) _reportedRoles.Clear();
            return;
        }
        if (_reportedRoles.Count == 0)
        {
            SeedReportedRoles();
            return;
        }
        foreach (var (key, state) in _towns)
        {
            if (_reportedRoles.TryGetValue(key, out var was) && was == (state.Steward, state.Captain)) continue;
            if (FindTown(world, key) is { } town) ReportRoleChanges(world, town, state);
            else _reportedRoles[key] = (state.Steward, state.Captain);
        }
    }

    /// <summary>
    /// Reports one town's steward or captain changing since it was last reported.
    /// </summary>
    void ReportRoleChanges(World world, PlayerTown town, TownState state)
    {
        var now = (state.Steward, state.Captain);
        if (!_reportedRoles.TryGetValue(state.Key, out var was))
        {
            _reportedRoles[state.Key] = now;
            return;
        }
        if (was == now) return;
        _reportedRoles[state.Key] = now;
        if (was.Steward != now.Steward)
            EmitTownEvent(world, FiefdomTownEventKind.RoleChanged, state.Key, town.Name, actorLastingId: now.Steward, targetLastingId: was.Steward, detail: "steward");
        if (was.Captain != now.Captain)
            EmitTownEvent(world, FiefdomTownEventKind.RoleChanged, state.Key, town.Name, actorLastingId: now.Captain, targetLastingId: was.Captain, detail: "captain");
    }

    #endregion
}
