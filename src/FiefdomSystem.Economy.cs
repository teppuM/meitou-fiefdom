using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Which per-town economic rate a <see cref="SetTownEconomy"/> command updates.
/// </summary>
public enum TownEconomyField : byte
{
    WorkerWage = 0,
    GuardWage = 1,
    InnPrice = 2,
}

/// <summary>
/// Sets or resets one per-town economic rate override (worker wage per shift, guard wage per day, or inn bed price per night).
/// Pass <see langword="null"/> for <paramref name="Value"/> to reset back to the global mod setting.
/// </summary>
public sealed record SetTownEconomy(int Town, TownEconomyField Field, int? Value) : SimCommand, IPausedCommand;

/// <summary>
/// Sentiment tier for a town's economic rate compared against its baseline or town fair ceiling, used for UI color coding and tooltips.
/// </summary>
public enum EconomyTone : byte
{
    Fair = 0,
    Positive = 1,
    Warning = 2,
    Bad = 3,
}

/// <summary>
/// Read-only snapshot of a town's per-town economy overrides, effective rates, fair inn ceiling, and plain-English status labels.
/// </summary>
public sealed record TownEconomyView(
    int? WorkerWageOverride,
    int EffectiveWorkerWage,
    int GlobalWorkerWage,
    string WorkerWageStatus,
    EconomyTone WorkerWageTone,
    int? GuardWageOverride,
    int EffectiveGuardWage,
    int GlobalGuardWage,
    int EffectivePatrolWage,
    string GuardWageStatus,
    EconomyTone GuardWageTone,
    int? InnPriceOverride,
    int EffectiveInnPrice,
    int GlobalInnPrice,
    int FairInnCeiling,
    string InnPriceStatus,
    EconomyTone InnPriceTone)
{
    public static readonly TownEconomyView Empty = new(
        null, 30, 30, "Fair (going rate)", EconomyTone.Fair,
        null, 100, 100, 100, "Fair (going rate)", EconomyTone.Fair,
        null, 100, 100, 100, "Fair (ceiling ~100c)", EconomyTone.Fair);
}

public sealed partial class FiefdomSystem
{
    #region Per-town economy bounds & effective rates

    public const int MinWorkerWage = 0, MaxWorkerWage = 200, WorkerWageStep = 5;
    public const int MinGuardWage = 0, MaxGuardWage = 400, GuardWageStep = 10;
    public const int MinInnPrice = 0, MaxInnPrice = 500, InnPriceStep = 10;

    static readonly StatsEnumerated[] GenerousTradeSkills =
    [
        StatsEnumerated.Labouring,
        StatsEnumerated.Farming,
        StatsEnumerated.Cooking,
        StatsEnumerated.Science,
        StatsEnumerated.Engineering,
        StatsEnumerated.Robotics,
        StatsEnumerated.SmithingWeapon,
        StatsEnumerated.SmithingArmour,
        StatsEnumerated.Medic,
    ];

    static readonly StatsEnumerated[] GenerousCombatCoreStats =
    [
        StatsEnumerated.MeleeAttack,
        StatsEnumerated.MeleeDefence,
        StatsEnumerated.Toughness,
        StatsEnumerated.Strength,
        StatsEnumerated.Dexterity,
    ];

    static readonly StatsEnumerated[] GenerousWeaponSkills =
    [
        StatsEnumerated.Katanas,
        StatsEnumerated.Sabres,
        StatsEnumerated.Hackers,
        StatsEnumerated.HeavyWeapons,
        StatsEnumerated.Blunt,
        StatsEnumerated.Polearms,
        StatsEnumerated.Crossbows,
        StatsEnumerated.Turrets,
    ];

    /// <summary>Effective worker shift wage in cats for <paramref name="state"/> (per-town override or global setting).</summary>
    internal static int WorkerShiftWageOf(TownState state) =>
        Math.Clamp(state.WorkerWageOverride ?? FiefdomSettings.Current.WagePerShift, MinWorkerWage, MaxWorkerWage);

    /// <summary>Effective worker shift wage in cats for town <paramref name="townKey"/>.</summary>
    internal int WorkerShiftWageOf(string townKey) =>
        _towns.TryGetValue(townKey, out var st) ? WorkerShiftWageOf(st) : Math.Clamp(FiefdomSettings.Current.WagePerShift, MinWorkerWage, MaxWorkerWage);

    /// <summary>Effective daily guard wage in cats for <paramref name="state"/> (per-town override or global setting).</summary>
    internal static int GuardDailyWageOf(TownState state) =>
        Math.Clamp(state.GuardWageOverride ?? FiefdomSettings.Current.GuardWagePerDay, MinGuardWage, MaxGuardWage);

    /// <summary>Effective daily guard wage in cats for town <paramref name="townKey"/>.</summary>
    internal int GuardDailyWageOf(string townKey) =>
        _towns.TryGetValue(townKey, out var st) ? GuardDailyWageOf(st) : Math.Clamp(FiefdomSettings.Current.GuardWagePerDay, MinGuardWage, MaxGuardWage);

    /// <summary>
    /// Effective daily road patrol wage in cats for <paramref name="state"/>: uses the global road patrol wage when no per-town guard override is
    /// set, and scales proportionally with the town's guard wage ratio when an override is active (so configured road patrol hazard pay scales
    /// cleanly instead of dropping below town guard pay).
    /// </summary>
    internal static int PatrolDailyWageOf(TownState state)
    {
        int basePatrol = Math.Clamp(FiefdomSettings.Current.PatrolWagePerDay, MinGuardWage, MaxGuardWage);
        if (state.GuardWageOverride is not { } guardOverride)
            return basePatrol;
        int baseGuard = Math.Clamp(FiefdomSettings.Current.GuardWagePerDay, MinGuardWage, MaxGuardWage);
        if (baseGuard <= 0)
            return Math.Clamp(guardOverride, MinGuardWage, MaxGuardWage);
        int scaled = (int)Math.Round(basePatrol * ((double)Math.Clamp(guardOverride, MinGuardWage, MaxGuardWage) / baseGuard));
        return Math.Clamp(scaled, MinGuardWage, MaxGuardWage);
    }

    /// <summary>Effective daily road patrol wage in cats for town <paramref name="townKey"/>.</summary>
    internal int PatrolDailyWageOf(string townKey) =>
        _towns.TryGetValue(townKey, out var st) ? PatrolDailyWageOf(st) : Math.Clamp(FiefdomSettings.Current.PatrolWagePerDay, MinGuardWage, MaxGuardWage);

    /// <summary>Effective overnight inn bed price in cats for <paramref name="state"/> (per-town override or global setting).</summary>
    internal static int InnNightPriceOf(TownState state) =>
        Math.Clamp(state.InnPriceOverride ?? FiefdomSettings.Current.InnNightPrice, MinInnPrice, MaxInnPrice);

    /// <summary>
    /// Ratio of <paramref name="state"/>'s worker wage to the global going rate. Returns 1.0 when the global going rate is 0 and no override is set
    /// so players who globally turn wages off are never penalized.
    /// </summary>
    internal static double WorkerWageRatio(TownState state)
    {
        int global = Math.Clamp(FiefdomSettings.Current.WagePerShift, MinWorkerWage, MaxWorkerWage);
        int eff = WorkerShiftWageOf(state);
        if (global <= 0) return eff > 0 ? 1.5 : 1.0;
        return (double)eff / global;
    }

    /// <summary>
    /// Ratio of <paramref name="state"/>'s guard wage to the global going rate. Returns 1.0 when the global going rate is 0 and no override is set.
    /// </summary>
    internal static double GuardWageRatio(TownState state)
    {
        int global = Math.Clamp(FiefdomSettings.Current.GuardWagePerDay, MinGuardWage, MaxGuardWage);
        int eff = GuardDailyWageOf(state);
        if (global <= 0) return eff > 0 ? 1.5 : 1.0;
        return (double)eff / global;
    }

    /// <summary>Whether free residents refuse paid worker posts because this town explicitly set worker wages to 0 while the world going rate is above 0.</summary>
    internal static bool WorkerWageIsZeroRefusal(TownState state) =>
        FiefdomSettings.Current.WagePerShift > 0 && WorkerShiftWageOf(state) <= 0;

    /// <summary>Whether free residents refuse guard duty because this town explicitly set guard wages to 0 while the world going rate is above 0.</summary>
    internal static bool GuardWageIsZeroRefusal(TownState state) =>
        FiefdomSettings.Current.GuardWagePerDay > 0 && GuardDailyWageOf(state) <= 0;

    #endregion

    #region Economy command handler

    void ApplySetTownEconomy(World world, SetTownEconomy cmd, SimCommand? source = null)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (IsCityProperty(town) && cmd.Field == TownEconomyField.GuardWage) return;
        var state = TownOf(key);
        string actor = source is not null ? ActorPrefix(world, source) : "";

        switch (cmd.Field)
        {
            case TownEconomyField.WorkerWage:
            {
                int? next = cmd.Value is { } v ? Math.Clamp(v, MinWorkerWage, MaxWorkerWage) : null;
                if (state.WorkerWageOverride == next) return;
                state.WorkerWageOverride = next;
                string label = next is { } nv ? $"{nv} cats/shift" : $"default ({FiefdomSettings.Current.WagePerShift} cats/shift)";
                state.Tell(world.GameHours, $"{actor}worker wage set to {label}");
                Log($"{town.Name}: worker wage set to {label}");
                break;
            }
            case TownEconomyField.GuardWage:
            {
                int? next = cmd.Value is { } v ? Math.Clamp(v, MinGuardWage, MaxGuardWage) : null;
                if (state.GuardWageOverride == next) return;
                state.GuardWageOverride = next;
                string label = next is { } nv ? $"{nv} cats/day" : $"default ({FiefdomSettings.Current.GuardWagePerDay} cats/day)";
                state.Tell(world.GameHours, $"{actor}guard wage set to {label}");
                Log($"{town.Name}: guard wage set to {label}");
                break;
            }
            case TownEconomyField.InnPrice:
            {
                int? next = cmd.Value is { } v ? Math.Clamp(v, MinInnPrice, MaxInnPrice) : null;
                if (state.InnPriceOverride == next) return;
                state.InnPriceOverride = next;
                string label = next is { } nv ? (nv == 0 ? "free" : $"{nv} cats/night") : $"default ({FiefdomSettings.Current.InnNightPrice} cats/night)";
                state.Tell(world.GameHours, $"{actor}inn bed price set to {label}");
                Log($"{town.Name}: inn bed price set to {label}");
                break;
            }
            default:
                return;
        }
        _dirty = true;
    }

    #endregion

    #region Inn fair ceiling & visitor draw / pull modifiers

    /// <summary>
    /// Shop-only commercial draw of <paramref name="town"/> (excluding the inn's own draw), used to determine what nightly inn room price
    /// travelers consider fair for this town.
    /// </summary>
    double ShopCommercialDrawOf(World world, PlayerTown town, out int stockedShops)
    {
        double draw = 0;
        stockedShops = 0;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            stockedShops++;
            draw += ShopTierOf(SellsAt(site.Id)).DrawWeight;
        }
        if (stockedShops == 0 && PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0))
            draw += 0.25;
        return draw;
    }

    /// <summary>
    /// The nightly bed price travelers consider fair for <paramref name="town"/> based on the world going rate and the town's stocked commercial
    /// draw (a lonely outpost supports around 1x the going rate; a bustling hub with stocked specialty shops supports up to ~2x).
    /// </summary>
    int FairInnPriceOf(World world, PlayerTown town)
    {
        int global = FiefdomSettings.Current.InnNightPrice;
        int baseRate = global > 0 ? Math.Clamp(global, 20, MaxInnPrice) : 100;
        double shopDraw = ShopCommercialDrawOf(world, town, out _);
        double mult = 0.90 + Math.Min(shopDraw, 5.0) * 0.22; // 0.90 (0 shops) -> 1.12 (1 mixed) -> 2.00 (4+ specialty shops)
        int raw = (int)Math.Round(baseRate * mult / 10.0) * 10;
        return Math.Clamp(Math.Max(baseRate, raw), 20, MaxInnPrice);
    }

    /// <summary>
    /// Visitor draw contribution of an open guest inn in <paramref name="town"/> given its configured nightly price versus its fair ceiling.
    /// </summary>
    double InnVisitorDrawDelta(World world, PlayerTown town, TownState state)
    {
        int price = InnNightPriceOf(state);
        if (price <= 0) return 0.85;
        int fair = FairInnPriceOf(world, town);
        double ratio = (double)price / fair;
        if (ratio <= 0.70) return 0.70;
        if (ratio <= 1.10) return 0.50;
        if (ratio <= 1.55) return 0.15;
        return -0.35;
    }

    /// <summary>
    /// Settler pull contribution and label for an open guest inn in <paramref name="town"/> given its nightly price.
    /// </summary>
    (int Delta, string Label) InnPullEffect(World world, PlayerTown town, TownState state)
    {
        int price = InnNightPriceOf(state);
        if (price <= 0) return (8, "+8 free guest inn");
        int fair = FairInnPriceOf(world, town);
        double ratio = (double)price / fair;
        if (ratio <= 0.70) return (7, "+7 affordable guest inn");
        if (ratio <= 1.10) return (5, "+5 open guest inn");
        if (ratio <= 1.55) return (2, "+2 pricey guest inn");
        return (-2, "-2 overpriced guest inn");
    }

    /// <summary>Short inn descriptor for <see cref="VisitorDrawSummary"/>.</summary>
    string InnDrawTag(World world, PlayerTown town, TownState state)
    {
        int price = InnNightPriceOf(state);
        if (price <= 0) return "free inn";
        int fair = FairInnPriceOf(world, town);
        double ratio = (double)price / fair;
        if (ratio <= 0.70) return "cheap inn";
        if (ratio <= 1.10) return "open inn";
        if (ratio <= 1.55) return "steep inn";
        return "overpriced inn";
    }

    /// <summary>
    /// Whether visiting group <paramref name="group"/> is willing to pay <paramref name="price"/> cats per bed at <paramref name="town"/>.
    /// Always true at or below the town's fair ceiling; above it, frugal travelers balk first while wealthier groups tolerate higher rates.
    /// </summary>
    bool VisitorsAcceptInnPrice(World world, PlayerTown town, SettlerGroup group, long squadMoney, int sleepersCount, int price) =>
        GuestAcceptsInnPrice(world, town, (ulong)(uint)group.Serial, squadMoney, sleepersCount, price);

    /// <summary>
    /// Whether an inn guest (outpost visitor group or City Property local traveler) is willing to pay <paramref name="price"/> cats per bed at
    /// <paramref name="town"/>. Always true at or below the town's fair ceiling; above it, frugal travelers balk first while wealthier guests
    /// tolerate higher rates.
    /// </summary>
    bool GuestAcceptsInnPrice(World world, PlayerTown town, ulong rollSeed, long squadMoney, int sleepersCount, int price)
    {
        if (price <= 0) return true;
        int fair = FairInnPriceOf(world, town);
        if (price <= fair) return true;

        ulong roll = Rng.Hash(world.Seed, rollSeed, RollPurpose, 0x1AA9u);
        double willingness = 0.85 + 0.60 * Rng.Float(roll); // 0.85 (frugal) .. 1.45 (generous)
        if (sleepersCount > 0 && squadMoney >= (long)sleepersCount * 1500L) willingness += 0.20;
        long maxPerBed = (long)Math.Round(fair * willingness);
        return price <= maxPerBed;
    }

    #endregion

    #region Wage pull, patience, refusals, turnover, and skilled settler arrivals

    /// <summary>Settler pull delta and reason for a town's worker wage override (0 / empty when fair).</summary>
    static (int Delta, string? Reason) WorkerWagePullEffect(TownState state)
    {
        if (WorkerWageIsZeroRefusal(state)) return (-15, "-15 unpaid work posts");
        double ratio = WorkerWageRatio(state);
        if (ratio < 0.50) return (-12, "-12 rock-bottom worker wages");
        if (ratio < 0.85) return (-6, "-6 low worker wages");
        if (ratio <= 1.15) return (0, null);
        if (ratio < 1.50) return (6, "+6 good worker wages");
        if (ratio < 2.00) return (10, "+10 generous worker wages");
        return (15, "+15 top worker wages");
    }

    /// <summary>Settler pull delta and reason for a town's guard wage override (0 / empty when fair).</summary>
    static (int Delta, string? Reason) GuardWagePullEffect(TownState state)
    {
        if (GuardWageIsZeroRefusal(state)) return (-10, "-10 unpaid guards");
        double ratio = GuardWageRatio(state);
        if (ratio < 0.50) return (-8, "-8 rock-bottom guard wages");
        if (ratio < 0.85) return (-4, "-4 low guard wages");
        if (ratio <= 1.15) return (0, null);
        if (ratio < 1.50) return (4, "+4 good guard wages");
        if (ratio < 2.00) return (7, "+7 generous guard wages");
        return (10, "+10 top guard wages");
    }

    /// <summary>Base unpaid days before a resident leaves town, adjusted by whether their town's wage is generous or stingy (default 3).</summary>
    internal static int WageAdjustedLeaveDays(double ratio)
    {
        if (ratio >= 1.75) return 5;
        if (ratio >= 1.25) return 4;
        if (ratio >= 0.85) return 3;
        if (ratio >= 0.50) return 2;
        return 1;
    }

    /// <summary>Whether <paramref name="lid"/> holds a guard or road-patrol role (judged against guard wages rather than worker wages).</summary>
    bool IsGuardWageRole(ulong lid) =>
        IsGuard(lid) || IsGuardClassCustomHolder(lid) || _patrolLeaders.ContainsKey(lid) || _roadGuards.ContainsKey(lid);

    /// <summary>
    /// Base unpaid leave-day patience for resident <paramref name="lid"/> in <paramref name="townKey"/> before external mod hooks run.
    /// </summary>
    internal int TownBaseUnpaidLeaveDays(ulong lid, string townKey)
    {
        if (string.IsNullOrEmpty(townKey) && _residents.TryGetValue(lid, out var res)) townKey = res.Town;
        if (!_towns.TryGetValue(townKey, out var state)) return 3;
        double ratio = IsGuardWageRole(lid) ? GuardWageRatio(state) : WorkerWageRatio(state);
        return WageAdjustedLeaveDays(ratio);
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> refuses taking a paid role because of zero or severely stingy town wages.
    /// Manual assignments refuse only at 0 cats (when global baseline &gt; 0); automatic staffing (Put idle to work / steward) also meets deterministic
    /// daily refusals when wages drop sharply below the going rate. Merchants and former player squad members never refuse.
    /// </summary>
    bool RefusesJobForLowWage(World world, string townKey, ulong id, bool isGuard, bool isMerchant, bool automatic, out string? refusalReason, string? customKind = null)
    {
        refusalReason = null;
        if (isMerchant || !_towns.TryGetValue(townKey, out var state)) return false;
        if (!ShouldFiefdomPay(world, id)) return false;
        if (customKind is not null && FiefdomApi.FindJobKind(customKind)?.WagePerShift is not null) return false;
        if (_residents.TryGetValue(id, out var res) && res.FromPlayer) return false;

        if (isGuard ? GuardWageIsZeroRefusal(state) : WorkerWageIsZeroRefusal(state))
        {
            refusalReason = isGuard
                ? "Free residents refuse guard duty at 0 cats; raise guard wages above 0."
                : "Free residents refuse paid work at 0 cats; raise worker wages above 0.";
            return true;
        }

        if (!automatic) return false;

        double ratio = isGuard ? GuardWageRatio(state) : WorkerWageRatio(state);
        int refusePercent = isGuard
            ? (ratio < 0.45 ? 85 : ratio < 0.65 ? 60 : 0)
            : (ratio < 0.35 ? 75 : ratio < 0.50 ? 50 : 0);
        if (refusePercent <= 0) return false;

        int day = TownState.DayOf(world.GameHours);
        ulong roll = Rng.Hash(world.Seed, id, RollPurpose, 0x6A0Bu + (ulong)day * 31u + (isGuard ? 7u : 0u));
        if (Rng.Int(roll, 100) < refusePercent)
        {
            refusalReason = isGuard ? "guard pay is too low" : "worker pay is too low";
            return true;
        }
        return false;
    }

    /// <summary>
    /// Daily morale turnover at day change for underpaid free workers and guards. Free residents forced onto 0-cat paid jobs quit immediately;
    /// severely underpaid workers and guards have a deterministic daily chance to quit their post or leave town for better pay.
    /// </summary>
    void CheckLowWageTurnover(World world)
    {
        int day = TownState.DayOf(world.GameHours);
        var table = world.Characters;

        foreach (var (id, r) in _residents.ToList())
        {
            if (r.FromPlayer || !_towns.TryGetValue(r.Town, out var state)) continue;
            if (IsResidentAwayCaptured(world, id, r.Town)) continue;
            var role = RoleOf(id);
            if (role == TownRole.None) continue;
            if (role == TownRole.Post && _holders.TryGetValue(id, out var ph)
                && (IsMerchant(world, ph) || (ph.CustomKind is not null && FiefdomApi.FindJobKind(ph.CustomKind)?.WagePerShift is not null))) continue;
            if (!ShouldFiefdomPay(world, id)) continue;

            bool guardRole = IsGuardWageRole(id);
            bool zeroRefusal = guardRole ? GuardWageIsZeroRefusal(state) : WorkerWageIsZeroRefusal(state);
            double ratio = guardRole ? GuardWageRatio(state) : WorkerWageRatio(state);

            int quitPct = 0, leavePct = 0;
            if (zeroRefusal)
            {
                quitPct = 100;
            }
            else if (guardRole)
            {
                if (ratio < 0.60) { quitPct = 25; leavePct = 10; }
                else if (ratio < 0.80) { quitPct = 12; }
            }
            else
            {
                if (ratio < 0.50) { quitPct = 20; leavePct = 6; }
                else if (ratio < 0.70) { quitPct = 8; }
            }
            if (quitPct <= 0 && leavePct <= 0) continue;

            ulong roll = Rng.Hash(world.Seed, id, RollPurpose, 0x710Fu + (ulong)day * 53u);
            int bucket = Rng.Int(roll, 100);

            if (leavePct > 0 && bucket < leavePct && CanLeaveOrEvict(world, id))
            {
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                string townName = FindTown(world, r.Town)?.Name ?? r.Town;
                string leaveReason = guardRole ? "low guard pay" : "low wages";
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid, reason: leaveReason);
                if (!_residents.ContainsKey(id))
                {
                    state.Leavings.Add(world.GameHours);
                    Log($"{townName}: {r.Name} left town due to low {(guardRole ? "guard" : "worker")} wages (ratio {ratio:0.00})");
                    _dirty = true;
                }
                continue;
            }

            if (bucket < leavePct + quitPct)
            {
                var townObj = FindTown(world, r.Town);
                string townName = townObj?.Name ?? r.Town;
                if (guardRole && IsGuard(id))
                {
                    if (townObj is not null && Release(world, townObj, id, tell: false))
                    {
                        state.Tell(world.GameHours, zeroRefusal, $"{r.Name} quit the guards (refuses to serve for 0 cats)", $"{r.Name} resigned from guard duty over low pay");
                        Log($"{townName}: {r.Name} quit {role} due to low guard wages (ratio {ratio:0.00})");
                        _dirty = true;
                    }
                    else if (CanLeaveOrEvict(world, id))
                    {
                        var c = world.LastingIds.Find(new LastingId(id));
                        if (!c.IsNone)
                        {
                            Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid,
                                reason: zeroRefusal ? "refuses guard duty for 0 cats" : "low guard pay");
                            if (!_residents.ContainsKey(id))
                            {
                                state.Leavings.Add(world.GameHours);
                                Log($"{townName}: {r.Name} left town after failing to step down from guards on low pay (ratio {ratio:0.00})");
                                _dirty = true;
                            }
                        }
                    }
                }
                else
                {
                    ClearOtherRoles(world, id);
                    _pay.Remove(id);
                    state.Tell(world.GameHours, zeroRefusal, $"{r.Name} quit their post (refuses to work for 0 cats)", $"{r.Name} quit their post over low wages");
                    Log($"{townName}: {r.Name} quit {role} due to low {(guardRole ? "guard" : "worker")} wages (ratio {ratio:0.00})");
                    _dirty = true;
                }
            }
        }
    }

    /// <summary>
    /// Effective combat stat cap for a newly arriving settler in <paramref name="state"/>: respects <see cref="FiefdomSettings.SettlerCombatStatCap"/>
    /// (0 stays uncapped), and raises the cap modestly (up to +12 at 2.5x guard wages) when the town pays generous guard wages.
    /// </summary>
    internal static int EffectiveSettlerCombatCap(TownState? state)
    {
        int baseCap = FiefdomSettings.Current.SettlerCombatStatCap;
        if (baseCap <= 0 || state is null) return baseCap;
        double gRatio = GuardWageRatio(state);
        if (gRatio <= 1.15) return baseCap;
        double bonus = Math.Clamp((gRatio - 1.15) / 1.35, 0.0, 1.0);
        return Math.Min(100, baseCap + (int)Math.Round(bonus * 12.0));
    }

    /// <summary>
    /// Boosts a newly arriving wandering settler's trade skills (when worker wages are generous) and combat readiness (when guard wages are generous).
    /// Deterministic per world seed and character lasting ID; never lowers any existing stat.
    /// </summary>
    static void ApplyGenerousWageSkills(World world, TownState state, CharacterId id, CharacterCold cold)
    {
        if (cold.Stats is not { } stats) return;
        ulong lid = world.LastingIds.GetOrGive(id).Value;
        int boostedTrade = 0, boostedCombat = 0;

        double wRatio = WorkerWageRatio(state);
        if (wRatio > 1.15)
        {
            double wBonus = Math.Clamp((wRatio - 1.15) / 1.35, 0.0, 1.0);
            int targetBase = 12 + (int)Math.Round(wBonus * 26.0); // ~18 at 1.5x, ~28 at 2.0x, ~38 at 2.5x+
            int picks = wBonus >= 0.55 ? 3 : 2;
            int n = GenerousTradeSkills.Length;
            int start = Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, 0x57B1u), n);
            int step = 1 + Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, 0x57B2u), n - 1);
            for (int i = 0; i < picks; i++)
            {
                var skill = GenerousTradeSkills[(start + i * step) % n];
                int spread = Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, 0x57B3u + (ulong)i), 7) - 3; // -3..+3
                float target = Math.Clamp(targetBase + spread, 8, 45);
                if (stats.Stored(skill) < target)
                {
                    stats[skill] = target;
                    boostedTrade++;
                }
            }
        }

        double gRatio = GuardWageRatio(state);
        if (gRatio > 1.15)
        {
            double gBonus = Math.Clamp((gRatio - 1.15) / 1.35, 0.0, 1.0);
            int effCap = EffectiveSettlerCombatCap(state);
            int ceiling = effCap > 0 ? effCap : 32;
            int floor = Math.Min(5, ceiling);
            int targetBase = Math.Min(ceiling, 10 + (int)Math.Round(gBonus * 20.0));
            for (int i = 0; i < GenerousCombatCoreStats.Length; i++)
            {
                var stat = GenerousCombatCoreStats[i];
                int spread = Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, 0x57C1u + (ulong)i), 5) - 2; // -2..+2
                float target = Math.Clamp(targetBase + spread, floor, ceiling);
                if (stats.Stored(stat) < target)
                {
                    stats[stat] = target;
                    boostedCombat++;
                }
            }
            var weapon = GenerousWeaponSkills[Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, 0x57C9u), GenerousWeaponSkills.Length)];
            float wTarget = Math.Clamp(targetBase, floor, ceiling);
            if (stats.Stored(weapon) < wTarget)
            {
                stats[weapon] = wTarget;
                boostedCombat++;
            }
        }

        if (boostedTrade > 0 || boostedCombat > 0)
            Log($"settler {cold.Name}: attracted by generous town wages (trade skills boosted={boostedTrade}, combat stats boosted={boostedCombat})");
    }

    #endregion

    #region Economy view builder

    TownEconomyView BuildTownEconomyView(World world, PlayerTown town, TownState state)
    {
        int gWorker = Math.Clamp(FiefdomSettings.Current.WagePerShift, MinWorkerWage, MaxWorkerWage);
        int eWorker = WorkerShiftWageOf(state);
        double wRatio = WorkerWageRatio(state);
        var (wPull, _) = WorkerWagePullEffect(state);
        int wPatience = WageAdjustedLeaveDays(wRatio);
        (string wStatus, EconomyTone wTone) = WorkerWageIsZeroRefusal(state)
            ? ("Unpaid (-15 pull, free workers refuse paid jobs)", EconomyTone.Bad)
            : wRatio < 0.50
                ? (FiefdomText.Sub($"Rock-bottom ({wPull} pull, quitting risk, {wPatience}d patience)"), EconomyTone.Bad)
            : wRatio < 0.70
                ? (FiefdomText.Sub($"Stingy ({wPull} pull, quitting risk, {wPatience}d patience)"), EconomyTone.Warning)
            : wRatio < 0.85
                ? (FiefdomText.Sub($"Low ({wPull} pull, {wPatience}d patience)"), EconomyTone.Warning)
            : wRatio <= 1.15
                ? (FiefdomText.Sub($"Fair (going rate {gWorker}c/shift, {wPatience}d patience)"), EconomyTone.Fair)
                : (FiefdomText.Sub($"Generous (+{wPull} pull, skilled workers, {wPatience}d patience)"), EconomyTone.Positive);

        int gGuard = Math.Clamp(FiefdomSettings.Current.GuardWagePerDay, MinGuardWage, MaxGuardWage);
        int eGuard = GuardDailyWageOf(state);
        int ePatrol = PatrolDailyWageOf(state);
        double gRatio = GuardWageRatio(state);
        var (gPull, _) = GuardWagePullEffect(state);
        int gPatience = WageAdjustedLeaveDays(gRatio);
        (string gStatus, EconomyTone gTone) = GuardWageIsZeroRefusal(state)
            ? ("Unpaid (-10 pull, free guards refuse duty)", EconomyTone.Bad)
            : gRatio < 0.50
                ? (FiefdomText.Sub($"Rock-bottom ({gPull} pull, resign risk, {gPatience}d patience)"), EconomyTone.Bad)
            : gRatio < 0.80
                ? (FiefdomText.Sub($"Stingy ({gPull} pull, resign risk, {gPatience}d patience)"), EconomyTone.Warning)
            : gRatio < 0.85
                ? (FiefdomText.Sub($"Low ({gPull} pull, {gPatience}d patience)"), EconomyTone.Warning)
            : gRatio <= 1.15
                ? (FiefdomText.Sub($"Fair (going rate {gGuard}c/day, {gPatience}d patience)"), EconomyTone.Fair)
                : (FiefdomText.Sub($"Generous (+{gPull} pull, tougher recruits, {gPatience}d patience)"), EconomyTone.Positive);

        int gInn = Math.Clamp(FiefdomSettings.Current.InnNightPrice, MinInnPrice, MaxInnPrice);
        int eInn = InnNightPriceOf(state);
        int fairInn = FairInnPriceOf(world, town);
        double innRatio = fairInn > 0 ? (double)eInn / fairInn : 0.0;
        (string innStatus, EconomyTone innTone) = eInn <= 0
            ? (FiefdomText.Sub($"Free (max draw, +8 inn pull; ceiling ~{fairInn}c)"), EconomyTone.Positive)
            : innRatio <= 0.70
                ? (FiefdomText.Sub($"Cheap (+draw, +7 inn pull; ceiling ~{fairInn}c)"), EconomyTone.Positive)
            : innRatio <= 1.10
                ? (FiefdomText.Sub($"Fair (town ceiling ~{fairInn}c)"), EconomyTone.Fair)
            : innRatio <= 1.55
                ? (FiefdomText.Sub($"Steep (frugal guests balk; ceiling ~{fairInn}c)"), EconomyTone.Warning)
                : (FiefdomText.Sub($"Gouging (most guests balk, -draw; ceiling ~{fairInn}c)"), EconomyTone.Bad);

        return new TownEconomyView(
            state.WorkerWageOverride, eWorker, gWorker, wStatus, wTone,
            state.GuardWageOverride, eGuard, gGuard, ePatrol, gStatus, gTone,
            state.InnPriceOverride, eInn, gInn, fairInn, innStatus, innTone);
    }

    #endregion
}
