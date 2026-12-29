using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Guards patch people up. Every second the mod sends a guard who carries a first aid kit to each person of the player's faction in the town who
/// needs first aid (the game's own test), residents, guards and the player's own people alike: the game's own first aid order, the one the player
/// gives, so it gets a guard out of bed and the game does the walking and bandaging. Nearest free guard first, one patient each. A guard carrying
/// no kit fetches one from a town-stock box (the mod's own job, as the food runners fetch meals); merchants leave two kits per guard in town stock.
/// </summary>
public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The task row of the guard's kit fetch (claimed with <c>AddJobType</c>), which its walk also runs as.
    /// </summary>
    public const int KitRow = 7313;

    /// <summary>
    /// Ticks after which a guard sent to a patient who is not treating them is free again (the order failed or the treatment ended).
    /// </summary>
    const int TreatStartTicks = 90;

    /// <summary>
    /// Ticks a guard sent to a patient may spend still on the way (its move or treat order waiting or walking) before the orders are cleared
    /// and the guard is free again.
    /// </summary>
    const int TreatWalkTicks = 1800;

    /// <summary>
    /// Ticks a patient whose treatment did not start waits before a guard is sent again.
    /// </summary>
    const int TreatRetryTicks = 900;

    /// <summary>
    /// The town-stock box each guard is fetching a kit from, by lasting id. Not saved: after a load the job plans afresh.
    /// </summary>
    readonly Dictionary<ulong, string> _kitTrips = [];

    /// <summary>
    /// The guards whose kit walk is under way.
    /// </summary>
    readonly HashSet<ulong> _kitWalking = [];

    /// <summary>
    /// Kit trips in <see cref="_kitTrips"/> that are fetching a robot repair kit rather than a first aid kit.
    /// </summary>
    readonly HashSet<ulong> _kitTripIsRobot = [];

    /// <summary>
    /// Kit trips in <see cref="_kitTrips"/> that are fetching crossbow bolts (allowed ammo record ids).
    /// </summary>
    readonly Dictionary<ulong, HashSet<string>> _kitTripAmmo = [];

    /// <summary>
    /// Runtime grace window keeping a fetched kit on a civilian helper so clutter-unloading does not immediately return it to storage.
    /// </summary>
    readonly Dictionary<ulong, long> _kitFetchedHoldUntil = [];

    /// <summary>
    /// Returns the valid ammo record ids for any equipped crossbow worn by <paramref name="inv"/>, or null when none is equipped.
    /// </summary>
    HashSet<string>? EquippedCrossbowAmmo(Inventory inv)
    {
        HashSet<string>? ammo = null;
        foreach (var worn in inv.Items)
        {
            if (worn.Section == Carried || worn.Section == "backpack_attach" || worn.Type != Meitou.Data.Fcs.FcsRecordType.Crossbow) continue;
            if (_data.Db.Find(worn.Record) is not { } rec) continue;
            foreach (var r in rec.GetReferences("ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) (ammo ??= new(StringComparer.Ordinal)).Add(r.TargetStringId);
            foreach (var r in rec.GetReferences("meitou ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) (ammo ??= new(StringComparer.Ordinal)).Add(r.TargetStringId);
        }
        return ammo;
    }

    static float CountBoltCharges(Inventory inv, HashSet<string> ammoRecords)
    {
        float charges = 0f;
        foreach (var (_, item) in CarriedItems(inv))
            if (item.Quantity > 0 && item.Charges > 0f && ammoRecords.Contains(item.Record))
                charges += item.Charges * item.Quantity;
        return charges;
    }

    bool IsTurretGunner(World world, ulong id, CharacterCold cold)
    {
        if (_holders.TryGetValue(id, out var h)
            && h.Offer == 0 && h.CustomKind is null && h.Site.Length > 0
            && world.Machines.Find(h.Site) is { Data.Function: Meitou.Data.World.ObjectRanges.TurretFunction }
            && world.Buildings.Find(h.Site) is { Complete: true, Destroyed: false })
            return true;
        if (HasCustomDuty(id, CustomDutyKind.ManTurret)) return true;
        for (int i = 0; i < cold.Jobs.Count; i++)
            if (cold.Jobs[i].Type == TaskType.ManATurretPlayerJob) return true;
        return false;
    }

    bool NeedsCrossbowBoltsOnDuty(World world, ulong id, CharacterCold cold, Inventory inv, out HashSet<string>? ammoRecords)
    {
        ammoRecords = null;
        if (!CarriesKitOnDuty(id) && !IsTurretGunner(world, id, cold)) return false;
        ammoRecords = EquippedCrossbowAmmo(inv);
        return ammoRecords is { Count: > 0 };
    }

    /// <summary>
    /// Each guard sent to a patient: the patient's lasting id and the tick the guard was sent. Not saved.
    /// </summary>
    readonly Dictionary<ulong, (ulong Patient, long Sent)> _treating = [];

    /// <summary>
    /// Patients no guard is sent to before this tick, by lasting id (their last treatment did not start). Not saved.
    /// </summary>
    readonly Dictionary<ulong, long> _treatRetry = [];

    /// <summary>
    /// Per-(medic, patient) cooldown ticks after a treatment order failed to start or never reached the patient, so one unreachable medic cannot
    /// repeatedly monopolize the same patient instead of letting another free medic step in. Not saved.
    /// </summary>
    readonly Dictionary<(ulong Medic, ulong Patient), long> _treatPairSkip = [];

    /// <summary>
    /// Ticks an unreachable (medic, patient) pair waits before retrying (2 minutes at 30 ticks/s).
    /// </summary>
    const int TreatPairSkipTicks = 3600;

    /// <summary>
    /// Horizontal distance within which an active hostile or fighting ally blocks guards from starting or continuing non-emergency bandaging orders.
    /// </summary>
    const float MedicCombatAbortRange = 420f;
    const float MedicCivilianDangerRange = 300f;

    /// <summary>
    /// Whether an item is a first aid kit (the game's item function 1).
    /// </summary>
    static bool IsFirstAidKit(ItemInstance item) => TownReserve.IsFirstAidKit(item);

    /// <summary>
    /// Whether an inventory carries at least one first aid kit (in the main pack or worn backpack).
    /// </summary>
    static bool HasFirstAidKit(Inventory inv) =>
        inv.Items.Any(IsFirstAidKit) || (inv.Backpack?.Contents?.Items.Any(IsFirstAidKit) ?? false);

    /// <summary>
    /// Whether an item is a robot repair kit (the game's item function 12) with remaining charges.
    /// </summary>
    static bool IsRobotRepairKit(ItemInstance item) => item.ItemFunction == ItemInfo.RobotKitFunction && item.Charges > 0;

    /// <summary>
    /// Whether an inventory carries at least one robot repair kit (in the main pack or worn backpack).
    /// </summary>
    static bool HasRobotRepairKit(Inventory inv) =>
        inv.Items.Any(IsRobotRepairKit) || (inv.Backpack?.Contents?.Items.Any(IsRobotRepairKit) ?? false);

    /// <summary>
    /// Whether <paramref name="c"/> needs robotic repair (a robot character or damaged prosthetic limb above <see cref="MedicalState.AidNeedFloor"/>).
    /// </summary>
    static bool NeedsRobotRepair(World world, CharacterCold c)
    {
        if (c is not { Race: { } race, Medical: { Dead: false } med }) return false;
        float capacity = MathF.Max(MedicalState.BloodCapacity(race, c.Stats?.Strength ?? 50, med.HasStatsObject, med.ScaleK, med.ScaleZ), 1);
        float extraLoss = world.SystemOf<BodySystem>()?.Constants.ExtraBloodLossFromBodyparts ?? 1;
        return med.FirstAidNeed(race, true, capacity, extraLoss) > MedicalState.AidNeedFloor;
    }

    /// <summary>
    /// Whether a resident carries their own first aid kit on duty (town guards, caravan crew, and road patrols).
    /// </summary>
    bool CarriesKitOnDuty(ulong id) => IsGuard(id) || _caravanGuards.ContainsKey(id) || _traders.ContainsKey(id)
        || _patrolLeaders.ContainsKey(id) || _roadGuards.ContainsKey(id)
        || _handlers.ContainsKey(id) || HasCustomDuty(id, CustomDutyKind.BeastHandler)
        || IsGuardClassCustomHolder(id) || HasCustomDuty(id, CustomDutyKind.FirstAid)
        || HasCustomDuty(id, CustomDutyKind.Bodyguard);

    bool CharacterIsRobotById(World world, ulong id)
    {
        if (id == 0) return false;
        var c = world.LastingIds.Find(new LastingId(id));
        return !c.IsNone && world.Characters.TryResolveNext(c, out int s) && world.Characters.Cold(s) is { } cold && IsRobot(cold);
    }

    bool TownHasRobots(World world, string key, out bool hasRobotAnimal)
    {
        hasRobotAnimal = false;
        bool any = false;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town == key && CharacterIsRobotById(world, aid))
            {
                hasRobotAnimal = true;
                any = true;
                break;
            }
        }
        if (any) return true;
        foreach (var (rid, res) in _residents)
        {
            if (res.Town == key && CharacterIsRobotById(world, rid))
                return true;
        }
        return false;
    }

    bool CaravanHasAnyRobot(World world, ulong memberId, string townKey)
    {
        var caravan = _traders.ContainsKey(memberId) ? CaravanLedBy(memberId) : CaravanOfGuard(memberId);
        if (caravan is not null)
        {
            if (caravan.Leader != 0 && CharacterIsRobotById(world, caravan.Leader)) return true;
            foreach (ulong g in caravan.Members) if (CharacterIsRobotById(world, g)) return true;
            foreach (ulong a in caravan.Animals) if (CharacterIsRobotById(world, a)) return true;
            return false;
        }
        foreach (var (aid, rec) in _animals)
            if (rec.Town == townKey && rec.Role is AnimalRole.Pack or AnimalRole.CaravanGuard && CharacterIsRobotById(world, aid))
                return true;
        return CharacterIsRobotById(world, memberId);
    }

    bool PatrolHasAnyRobot(World world, ulong memberId)
    {
        var patrol = _patrolLeaders.ContainsKey(memberId) ? PatrolLedBy(memberId) : PatrolOfGuard(memberId);
        if (patrol is not null)
        {
            if (patrol.Leader != 0 && CharacterIsRobotById(world, patrol.Leader)) return true;
            foreach (ulong g in patrol.Members) if (CharacterIsRobotById(world, g)) return true;
            return false;
        }
        return CharacterIsRobotById(world, memberId);
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> should carry a robot repair kit on duty (dedicated Robotics medics, Beast handlers in towns with
    /// robotic animals, town guards in towns with robotic residents or robotic animals, and caravan or road-patrol crews that include any robot
    /// person or robotic caravan animal).
    /// </summary>
    bool CarriesRobotKitOnDuty(World world, ulong id, string townKey)
    {
        if (HasCustomDuty(id, CustomDutyKind.Robotics)) return true;
        bool hasAnyRobot = TownHasRobots(world, townKey, out bool hasRobotAnimal);
        if ((_handlers.ContainsKey(id) || HasCustomDuty(id, CustomDutyKind.BeastHandler)) && hasRobotAnimal) return true;
        if (!hasAnyRobot) return false;
        if (IsGuardOrCustomGuard(id)) return true;
        if (_traders.ContainsKey(id) || _caravanGuards.ContainsKey(id)) return CaravanHasAnyRobot(world, id, townKey);
        if (_patrolLeaders.ContainsKey(id) || _roadGuards.ContainsKey(id)) return PatrolHasAnyRobot(world, id);
        return false;
    }

    /// <summary>
    /// Robot repair kits a town keeps back in town stock so merchants and caravan traders never export kits needed for robotic residents and
    /// robotic working animals.
    /// </summary>
    int RobotKitReserve(World world, string key)
    {
        if (!TownHasRobots(world, key, out _)) return 0;
        int carriers = 0;
        foreach (var (id, r) in _residents)
        {
            if (r.Town == key && CarriesRobotKitOnDuty(world, id, key))
                carriers++;
        }
        return Math.Max(2, carriers);
    }

    /// <summary>
    /// The first aid kits a town keeps in stock for its guards, caravan crew, road patrols, and residents: two for each town guard, plus one for
    /// each caravan guard, trader, patrol leader, or road guard, or at least two when a town has residents and no guards yet.
    /// </summary>
    int KitReserve(string key)
    {
        int guards = 0, road = 0, residents = 0;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != key) continue;
            residents++;
            if (IsGuardOrCustomGuard(id)) guards++;
            else if (_caravanGuards.ContainsKey(id) || _traders.ContainsKey(id) || _patrolLeaders.ContainsKey(id) || _roadGuards.ContainsKey(id)) road++;
        }
        int need = 2 * guards + road;
        return need > 0 ? need : (residents > 0 ? 2 : 0);
    }

    /// <summary>
    /// The serial part of the guards' first aid: the kit job and kit fetches, town medics, and caravan road first aid.
    /// </summary>
    void StepMedics(World world)
    {
        if (_residents.Count == 0) return;
        var live = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) live[state.Key] = town;
        StepKits(world, live);
        foreach (var (key, town) in live) SendMedics(world, key, town);
        StepCaravanFirstAid(world);
    }

    /// <summary>
    /// The news line a town whose guards have no first aid kits in town stock or in any town shop gets.
    /// </summary>
    const string NoKitsLine = "Guards are out of first aid kits: put kits in Town stock or open a Medicine shop";

    /// <summary>
    /// Gives every guard the kit job and takes it off residents who are not guards; plans a kit fetch for an awake guard in town who carries no
    /// kit when a town-stock box holds one; if town stock is empty, lets the guard buy one from an active town shop out of their guard squad's
    /// purse; if neither has kits, posts a town news warning once.
    /// </summary>
    void StepKits(World world, Dictionary<string, PlayerTown> live)
    {
        var table = world.Characters;
        foreach (var (id, resident) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold)) continue;

            bool needsAidKit = CarriesKitOnDuty(id);
            bool needsRobotKit = CarriesRobotKitOnDuty(world, id, resident.Town);
            HashSet<string>? ammoRecs = null;
            bool needsBolts = cold.Inventory is { } bInv && NeedsCrossbowBoltsOnDuty(world, id, cold, bInv, out ammoRecs);
            if (!needsAidKit && !needsRobotKit && !needsBolts && !_kitTrips.ContainsKey(id))
            {
                DropKitJob(world, c, slot, cold);
                continue;
            }

            if (!cold.Jobs.Any(j => j.Type == (TaskType)KitRow))
            {
                cold.Jobs.Add(new PermaJob((TaskType)KitRow, ""));
                cold.Orders |= CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
            if (cold.Inventory is not { } inv || !live.TryGetValue(resident.Town, out var town)) continue;

            if (!_kitTrips.TryGetValue(id, out var boxId))
            {
                if (!needsAidKit && !needsRobotKit && !needsBolts) continue;
                if (cold.Medical is not { Incapacitated: false } || cold.InCombat
                    || table.Next[slot].Task == (byte)CharacterTask.Sleep || _pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) continue;
                if (!InTown(world, table.Next[slot].Position, town)) continue;

                bool missingAid = needsAidKit && !HasFirstAidKit(inv);
                bool missingRobot = needsRobotKit && !HasRobotRepairKit(inv);
                bool missingBolts = needsBolts && ammoRecs is not null && CountBoltCharges(inv, ammoRecs) < 20f;
                if (!missingAid && !missingRobot && !missingBolts) continue;

                if (missingAid)
                {
                    var box = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(IsFirstAidKit));
                    if (box.Site is not null)
                    {
                        _kitTripIsRobot.Remove(id);
                        _kitTripAmmo.Remove(id);
                        _kitTrips[id] = box.Site.Id;
                        Log($"{cold.Name}: carries no first aid kit; fetching one from town stock {box.Site.Id}");
                        DecisionSystem.Request(world, slot);
                        continue;
                    }
                    if (TryBuyGuardKit(world, town, resident.Town, cold, inv, wantRobotKit: false)) continue;

                    var state = TownOf(resident.Town);
                    if (!state.News.Exists(n => n.EndsWith(NoKitsLine, StringComparison.Ordinal)))
                    {
                        state.Tell(world.GameHours, NoKitsLine);
                        Log($"{town.Name}: guards are out of first aid kits (none in town stock or town shops)");
                        _dirty = true;
                    }
                }

                if (missingRobot)
                {
                    var rbox = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(IsRobotRepairKit));
                    if (rbox.Site is not null)
                    {
                        _kitTripIsRobot.Add(id);
                        _kitTripAmmo.Remove(id);
                        _kitTrips[id] = rbox.Site.Id;
                        Log($"{cold.Name}: carries no robot repair kit; fetching one from town stock {rbox.Site.Id}");
                        DecisionSystem.Request(world, slot);
                        continue;
                    }
                    if (TryBuyGuardKit(world, town, resident.Town, cold, inv, wantRobotKit: true)) continue;
                }

                if (missingBolts && ammoRecs is not null)
                {
                    var bbox = TownStock(world, town.Number).FirstOrDefault(b =>
                        b.Stock.Items.Any(i => ammoRecs.Contains(i.Record) && i.Charges > 0f && HasRoomForItem(inv, i)));
                    if (bbox.Site is not null)
                    {
                        _kitTripIsRobot.Remove(id);
                        _kitTripAmmo[id] = ammoRecs;
                        _kitTrips[id] = bbox.Site.Id;
                        Log($"{cold.Name}: low on crossbow bolts; fetching quivers from town stock {bbox.Site.Id}");
                        DecisionSystem.Request(world, slot);
                        continue;
                    }
                    TryBuyGuardBolts(world, town, resident.Town, cold, inv, ammoRecs);
                }
                continue;
            }

            if (!_kitWalking.Contains(id) || cold.Running is not { Row: (TaskType)KitRow }) continue;
            if (world.Buildings.Find(boxId) is not { } site || world.Machines.Find(boxId)?.Storage is not { } stock)
            {
                EndKitTrip(world, slot, id);
                continue;
            }
            var here = table.Next[slot].Position;
            if (Vector2.Distance(new(here.X, here.Z), new(site.Position.X, site.Position.Z)) > Reach) continue;
            bool pickedUp = false;
            if (_kitTripAmmo.TryGetValue(id, out var wantAmmo))
            {
                int taken = 0;
                foreach (var quiver in stock.Items.Where(i => wantAmmo.Contains(i.Record) && i.Charges > 0f).OrderByDescending(i => i.Charges).ToList())
                {
                    if (taken >= 2) break;
                    if (!HasRoomForItem(inv, quiver)) continue;
                    int moved = MoveIntoCarrier(stock, quiver, Math.Min(2 - taken, quiver.Quantity), inv);
                    if (moved > 0) taken += moved;
                }
                if (taken > 0)
                {
                    world.Machines.Touch();
                    pickedUp = true;
                    Log($"{cold.Name}: took {taken} quiver(s) of bolts from town stock {boxId}");
                }
            }
            else
            {
                bool fetchRobot = _kitTripIsRobot.Contains(id);
                if (stock.Items.FirstOrDefault(fetchRobot ? IsRobotRepairKit : IsFirstAidKit) is { } kit)
                {
                    var one = kit.Quantity == 1 ? kit : kit.WithQuantity(1);
                    if (inv.HasRoomIn(Carried, one))
                    {
                        if (one == kit) stock.Remove(kit);
                        else kit.Quantity -= 1;
                        inv.AddTo(Carried, one);
                        world.Machines.Touch();
                        pickedUp = true;
                        Log($"{cold.Name}: took a {one.Name} from town stock {boxId}");
                    }
                    else Log($"{cold.Name}: no room for a {(fetchRobot ? "robot repair kit" : "first aid kit")}");
                }
            }
            if (pickedUp) _kitFetchedHoldUntil[id] = world.Tick + 900;
            EndKitTrip(world, slot, id);
        }

        foreach (var id in _kitTrips.Keys.Where(k => !_residents.ContainsKey(k)).ToList())
        {
            _kitTrips.Remove(id);
            _kitWalking.Remove(id);
            _kitTripIsRobot.Remove(id);
            _kitTripAmmo.Remove(id);
        }
        foreach (var (id, until) in _kitFetchedHoldUntil.ToList())
            if (until <= world.Tick || !_residents.ContainsKey(id)) _kitFetchedHoldUntil.Remove(id);
    }

    /// <summary>
    /// Lets a guard whose town stock has no first aid kits buy one from an active town merchant shop using the guard squad's purse.
    /// </summary>
    bool TryBuyGuardKit(World world, PlayerTown town, string townKey, CharacterCold cold, Inventory inv, bool wantRobotKit = false)
    {
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } guardSquad) return false;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        foreach (var (counter, merchantSquad, stock) in ActiveMerchantShops(world, town))
        {
            var kit = stock.Items.FirstOrDefault(wantRobotKit ? IsRobotRepairKit : IsFirstAidKit);
            if (kit is null) continue;
            long price = PriceOf(kit);
            if (guardSquad.Money < price) continue;
            var one = kit.Quantity == 1 ? kit : kit.WithQuantity(1);
            if (!inv.HasRoomIn(Carried, one)) return false;

            if (one == kit) stock.Remove(kit);
            else kit.Quantity -= 1;
            inv.AddTo(Carried, one);
            guardSquad.Money -= price;
            long cut = price * cutPercent / 100;
            AddTownMoney(world, town, cut);
            merchantSquad.Money += price - cut;
            RecordPlayerCut(townKey, cut);
            ReportSale(world, townKey, town.Name, counter.Id, cold, one.Name, price);
            Log($"{cold.Name}: bought a {one.Name} from town merchant squad {merchantSquad.Id} for {price} cats (guard purse {guardSquad.Money})");
            return true;
        }
        return false;
    }

    bool TryBuyGuardBolts(World world, PlayerTown town, string townKey, CharacterCold cold, Inventory inv, HashSet<string> ammoRecords)
    {
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } guardSquad) return false;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        int bought = 0;
        foreach (var (counter, merchantSquad, stock) in ActiveMerchantShops(world, town))
        {
            foreach (var quiver in stock.Items.Where(i => ammoRecords.Contains(i.Record) && i.Charges > 0f).OrderByDescending(i => i.Charges).ToList())
            {
                if (bought >= 2) break;
                long price = PriceOf(quiver);
                if (guardSquad.Money < price) continue;
                if (!HasRoomForItem(inv, quiver)) continue;
                int moved = MoveIntoCarrier(stock, quiver, 1, inv);
                if (moved <= 0) continue;
                guardSquad.Money -= price;
                long cut = price * cutPercent / 100;
                AddTownMoney(world, town, cut);
                merchantSquad.Money += price - cut;
                RecordPlayerCut(townKey, cut);
                ReportSale(world, townKey, town.Name, counter.Id, cold, quiver.Name, price);
                Log($"{cold.Name}: bought {quiver.Name} from town merchant squad {merchantSquad.Id} for {price} cats (guard purse {guardSquad.Money})");
                bought++;
            }
            if (bought >= 2) break;
        }
        return bought > 0;
    }

    /// <summary>
    /// Sends the town's free guards with a kit to its people who need first aid: patients in lasting-id order, each the nearest free guard. A guard
    /// is free when awake, not fighting, carrying a first aid kit, has a working arm, inside the town, holding no order of the player's, not
    /// fetching a kit and paid. Combat guards never start or hold bandaging orders during an active fight near them or their patient, because
    /// first-aid orders outrank AI combat goals.
    /// </summary>
    void SendMedics(World world, string key, PlayerTown town)
    {
        var table = world.Characters;
        var state = TownOf(key);
        bool townFighting = TownInActiveFight(world, town, state);

        // Collect active threat/combat positions near this town once so both abort checks and dispatch checks stay symmetric and O(medics * nearby threats).
        List<Vector3>? combatSpots = null;
        var centre = Centre(town);
        float scanR = town.Radius + 500f;
        float scanR2 = scanR * scanR;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false, CarriedBy.IsNone: true, Medical: { Dead: false, Incapacitated: false } } tc)
                continue;
            var tp = table.Next[s].Position;
            if (Vector2.DistanceSquared(new(tp.X, tp.Z), centre) > scanR2) continue;
            bool isThreat = tc.Faction == town.Owner
                ? tc.InCombat
                : (tc.SlaveState != 1 || tc.SlaveOwner != town.Owner)
                    && !HasReleaseAmnesty(tc, town.Owner)
                    && (IsLiveEnemy(town.Owner, tc.Faction) || MarkedOnSight(state, tc) || _foughtTown.ContainsKey(table.IdOf(s)));
            if (isThreat) (combatSpots ??= []).Add(tp);
        }

        static bool ThreatNear(List<Vector3>? spots, Vector3 at, float range)
        {
            if (spots is null || spots.Count == 0) return false;
            float r2 = range * range;
            for (int i = 0; i < spots.Count; i++)
            {
                float dx = spots[i].X - at.X, dz = spots[i].Z - at.Z;
                if (dx * dx + dz * dz <= r2) return true;
            }
            return false;
        }

        // Guards sent before in THIS town: free again once their treatment ended, never started, or active combat breaks out nearby.
        HashSet<ulong>? abortedThisTick = null;
        foreach (var (guard, job) in _treating.ToList())
        {
            if (!_residents.TryGetValue(guard, out var gRes) || gRes.Town != key) continue;
            var g = world.LastingIds.Find(new LastingId(guard));
            var p = world.LastingIds.Find(new LastingId(job.Patient));
            int gs = -1;
            bool alive = !g.IsNone && table.TryResolveNext(g, out gs);
            bool treating = alive && table.Next[gs].Task == (byte)CharacterTask.Treat;
            bool onWay = alive && OnTreatWay(world, gs);
            int ps = -1;
            bool pAlive = !p.IsNone && table.TryResolveNext(p, out ps) && table.Next[ps].Alive;
            bool needs = pAlive && table.Cold(ps) is { } pc
                && !(pc.IsImprisoned && Condemned(pc)) && (FirstAidSystem.NeedsFirstAid(world, pc) || NeedsRobotRepair(world, pc));

            if (alive && table.Cold(gs) is { } gCold)
            {
                bool isFighter = IsGuardOrCustomGuard(guard) || state.CiviliansJoinFights
                    || _musterActive.ContainsKey(g) || HasRow(gCold, MusterRow);
                float dangerRange = isFighter ? MedicCombatAbortRange : MedicCivilianDangerRange;
                bool danger = (isFighter && townFighting)
                    || ThreatNear(combatSpots, table.Next[gs].Position, dangerRange)
                    || (pAlive && ThreatNear(combatSpots, table.Next[ps].Position, dangerRange));
                if (danger)
                {
                    if (treating) TaskStart.End(world, gs, TaskEnd.Stopped);
                    if (treating || onWay)
                        EnqueueOrderForChar(world, g, new StopCommand([g]) { Tick = world.Tick + 1 });
                    _treating.Remove(guard);
                    (abortedThisTick ??= []).Add(guard);
                    DecisionSystem.Request(world, gs);
                    continue;
                }
            }

            long age = world.Tick - job.Sent;
            if (treating && needs) continue;
            if (!treating && needs && (age < TreatStartTicks || onWay && age < TreatWalkTicks)) continue;
            if (needs)
            {
                _treatPairSkip[(guard, job.Patient)] = world.Tick + TreatPairSkipTicks;
                _treatRetry[job.Patient] = world.Tick + 90;
            }

            // Orders still waiting (a sleeper that never got up, a walk that got nowhere) would hold the guard for good: clear them.
            if (onWay) EnqueueOrderForChar(world, g, new StopCommand([g]) { Tick = world.Tick + 1 });
            _treating.Remove(guard);
        }
        foreach (var (patient, until) in _treatRetry.ToList())
            if (until <= world.Tick) _treatRetry.Remove(patient);
        foreach (var (pair, until) in _treatPairSkip.ToList())
            if (until <= world.Tick) _treatPairSkip.Remove(pair);

        var freeGuards = new List<(ulong Id, CharacterId C, Vector3 At)>();
        var freeResidents = new List<(ulong Id, CharacterId C, Vector3 At)>();
        var freeRobotGuards = new List<(ulong Id, CharacterId C, Vector3 At)>();
        var freeRobotResidents = new List<(ulong Id, CharacterId C, Vector3 At)>();
        var kitFetchers = new List<(ulong Id, int Slot, Vector3 At, CharacterCold Cold)>();
        var robotKitFetchers = new List<(ulong Id, int Slot, Vector3 At, CharacterCold Cold)>();
        bool residentFetchingKit = false;
        bool residentFetchingRobotKit = false;
        foreach (var (id, resident) in _residents)
        {
            if (resident.Town != key) continue;
            bool guard = IsGuardOrCustomGuard(id);
            if (!guard && _kitTrips.ContainsKey(id))
            {
                if (_kitTripIsRobot.Contains(id)) residentFetchingRobotKit = true;
                else residentFetchingKit = true;
            }
            if (_treating.ContainsKey(id) || (abortedThisTick is not null && abortedThisTick.Contains(id))
                || _kitTrips.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id)
                || _executions.ContainsKey(id) || IsInPrisonerConvoy(id)) continue;
            if (guard && _pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
            if (cold.InCombat || cold.Inventory is not { } inv || HoldsOtherOrder(world, slot, id)) continue;
            if (!cold.Medical.ArmWorks(left: true) && !cold.Medical.ArmWorks(left: false)) continue;
            bool isFighter = guard || state.CiviliansJoinFights || _musterActive.ContainsKey(c) || HasRow(cold, MusterRow);
            if (townFighting && isFighter) continue;
            var at = table.Next[slot].Position;
            if (!InTown(world, at, town)) continue;
            if (ThreatNear(combatSpots, at, isFighter ? MedicCombatAbortRange : MedicCivilianDangerRange)) continue;
            bool hasAid = HasFirstAidKit(inv);
            bool hasRepair = HasRobotRepairKit(inv);
            if (hasAid)
            {
                if (guard) freeGuards.Add((id, c, at));
                else freeResidents.Add((id, c, at));
            }
            if (hasRepair)
            {
                if (guard) freeRobotGuards.Add((id, c, at));
                else freeRobotResidents.Add((id, c, at));
            }
            if (!guard && table.Next[slot].Task != (byte)CharacterTask.Sleep)
            {
                if (!hasAid) kitFetchers.Add((id, slot, at, cold));
                if (!hasRepair) robotKitFetchers.Add((id, slot, at, cold));
            }
        }

        var busy = new HashSet<ulong>(_treating.Values.Select(v => v.Patient));
        var patients = new List<(ulong Id, CharacterId C, Vector3 At, string Name, bool Robot)>();
        var captivePatients = new List<(ulong Id, CharacterId C, Vector3 At, string Name, bool Robot)>();
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { } pc || pc.InCombat) continue;
            if (pc.Faction == town.Owner)
            {
                if (pc.LastingId.IsNone) continue;
                ulong pid = pc.LastingId.Value;
                var pp = table.Next[s].Position;
                if (busy.Contains(pid) || _treatRetry.ContainsKey(pid) || !InTown(world, pp, town)) continue;
                if (ThreatNear(combatSpots, pp, MedicCivilianDangerRange)) continue;
                if (FirstAidSystem.NeedsFirstAid(world, pc))
                    patients.Add((pid, table.IdOf(s), pp, pc.Name, false));
                else if (NeedsRobotRepair(world, pc))
                    patients.Add((pid, table.IdOf(s), pp, pc.Name, true));
            }
            else if (pc.Medical is { Dead: false })
            {
                // Patch up living prisoners held in our town's cages and enslaved town workers so they do not bleed to death.
                bool inTownCage = pc.IsImprisoned && pc.InWhat is { } cageId
                    && CageBuildingOf(world, cageId) is { Complete: true, Destroyed: false } cageSite
                    && cageSite.Owner == town.Owner && TownOf(world, cageSite) == town.Number;
                bool townSlave = !inTownCage && pc.SlaveState == 1 && pc.SlaveOwner == town.Owner
                    && !pc.LastingId.IsNone && _slaves.TryGetValue(pc.LastingId.Value, out var sr) && sr.Town == key
                    && InTown(world, table.Next[s].Position, town);
                if (!inTownCage && !townSlave) continue;
                if (Condemned(pc)) continue;   // nobody bandages someone about to be executed
                if (ThreatNear(combatSpots, table.Next[s].Position, MedicCivilianDangerRange)) continue;
                bool needAid = FirstAidSystem.NeedsFirstAid(world, pc);
                bool needRobot = !needAid && NeedsRobotRepair(world, pc);
                if (!needAid && !needRobot) continue;
                ulong pid = world.LastingIds.GetOrGive(table.IdOf(s)).Value;
                if (busy.Contains(pid) || _treatRetry.ContainsKey(pid)) continue;
                captivePatients.Add((pid, table.IdOf(s), table.Next[s].Position, pc.Name, needRobot));
            }
        }
        if (patients.Count == 0 && captivePatients.Count == 0) return;
        patients.Sort((a, b) => a.Id.CompareTo(b.Id));
        captivePatients.Sort((a, b) => a.Id.CompareTo(b.Id));
        patients.AddRange(captivePatients);

        bool untreated = false;
        bool untreatedRobot = false;
        foreach (var patient in patients)
        {
            bool isAnimalPatient = patient.C.IsNone == false && table.TryResolveNext(patient.C, out int pps)
                && table.Cold(pps) is { LastingId.IsNone: false } ppc && _animals.ContainsKey(ppc.LastingId.Value);
            var basePool = patient.Robot
                ? (freeRobotGuards.Count > 0 ? freeRobotGuards : freeRobotResidents)
                : (freeGuards.Count > 0 ? freeGuards : freeResidents);
            var fallbackPool = patient.Robot ? freeRobotResidents : freeResidents;
            bool CanTakePatient(ulong medicId)
            {
                if (_treatPairSkip.TryGetValue((medicId, patient.Id), out long sk) && sk > world.Tick) return false;
                var mc = world.LastingIds.Find(new LastingId(medicId));
                bool mIsFighter = IsGuardOrCustomGuard(medicId) || state.CiviliansJoinFights
                    || (!mc.IsNone && (_musterActive.ContainsKey(mc)
                        || (table.TryResolveNext(mc, out int msl) && table.Cold(msl) is { } mcd && HasRow(mcd, MusterRow))));
                float range = mIsFighter ? MedicCombatAbortRange : MedicCivilianDangerRange;
                return !ThreatNear(combatSpots, patient.At, range);
            }

            var pool = basePool.Where(m => CanTakePatient(m.Id)).ToList();
            if (pool.Count == 0 && !ReferenceEquals(basePool, fallbackPool))
                pool = fallbackPool.Where(m => CanTakePatient(m.Id)).ToList();
            if (isAnimalPatient)
            {
                var handlerPool = fallbackPool
                    .Where(m => (_handlers.ContainsKey(m.Id) || HasCustomDuty(m.Id, CustomDutyKind.BeastHandler))
                        && CanTakePatient(m.Id)).ToList();
                if (handlerPool.Count > 0) pool = handlerPool;
            }
            if (pool.Count == 0)
            {
                if (patient.Robot) untreatedRobot = true;
                else untreated = true;
                continue;
            }
            int best = 0;
            for (int i = 1; i < pool.Count; i++)
                if (Vector3.DistanceSquared(pool[i].At, patient.At) < Vector3.DistanceSquared(pool[best].At, patient.At)) best = i;
            var medic = pool[best];
            var check = SendToPatient(world, medic.C, patient.C, patient.At, patient.Robot);
            Log($"{_residents[medic.Id].Name}: sent to {(patient.Robot ? "repair" : "bandage")} {patient.Name}: {check.Verdict}{(check.Why is { } why ? $" ({why})" : "")}");
            if (check.Verdict == OrderVerdict.Run)
            {
                // A medic carrying both kit types cannot treat two patients in the same tick.
                freeGuards.RemoveAll(m => m.Id == medic.Id);
                freeResidents.RemoveAll(m => m.Id == medic.Id);
                freeRobotGuards.RemoveAll(m => m.Id == medic.Id);
                freeRobotResidents.RemoveAll(m => m.Id == medic.Id);
                _treating[medic.Id] = (patient.Id, world.Tick);
                continue;
            }

            // Refused: skip this (medic, patient) pair so another reachable medic can try; delay patient briefly if none remain.
            _treatPairSkip[(medic.Id, patient.Id)] = world.Tick + TreatPairSkipTicks;
            bool anotherFree = pool.Count > 1;
            if (!anotherFree) _treatRetry[patient.Id] = world.Tick + TreatRetryTicks;
            if (check.Verdict == OrderVerdict.Blocked) EnqueueOrderForChar(world, medic.C, new StopCommand([medic.C]) { Tick = world.Tick + 1 });
        }

        // If someone still needs first aid and no guard or resident carries a kit, send one awake resident to grab a kit from town stock.
        if (untreated && !residentFetchingKit && kitFetchers.Count > 0)
        {
            var box = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(IsFirstAidKit));
            if (box.Site is not null && box.Stock.Items.FirstOrDefault(IsFirstAidKit) is { } sample)
            {
                var one = sample.Quantity == 1 ? sample : sample.WithQuantity(1);
                kitFetchers.Sort((a, b) => a.Id.CompareTo(b.Id));
                int best = -1;
                float bestDist = float.MaxValue;
                for (int i = 0; i < kitFetchers.Count; i++)
                {
                    if (kitFetchers[i].Cold.Inventory is not { } inv || !inv.HasRoomIn(Carried, one)) continue;
                    float d = Vector3.DistanceSquared(kitFetchers[i].At, box.Site.Position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = i;
                    }
                }
                if (best >= 0)
                {
                    var chosen = kitFetchers[best];
                    if (!chosen.Cold.Jobs.Any(j => j.Type == (TaskType)KitRow))
                    {
                        chosen.Cold.Jobs.Add(new PermaJob((TaskType)KitRow, ""));
                        chosen.Cold.Orders |= CharacterOrders.Jobs;
                    }
                    _kitTripIsRobot.Remove(chosen.Id);
                    _kitTrips[chosen.Id] = box.Site.Id;
                    Log($"{chosen.Cold.Name}: fetching a first aid kit from town stock {box.Site.Id} to bandage a townsperson");
                    DecisionSystem.Request(world, chosen.Slot);
                }
            }
        }

        // Likewise, if a robotic resident or robotic town animal needs repair and nobody carries a robot repair kit, send one awake resident to grab one.
        if (untreatedRobot && !residentFetchingRobotKit && robotKitFetchers.Count > 0)
        {
            var rbox = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(IsRobotRepairKit));
            if (rbox.Site is not null && rbox.Stock.Items.FirstOrDefault(IsRobotRepairKit) is { } rsample)
            {
                var one = rsample.Quantity == 1 ? rsample : rsample.WithQuantity(1);
                robotKitFetchers.Sort((a, b) => a.Id.CompareTo(b.Id));
                int best = -1;
                float bestDist = float.MaxValue;
                for (int i = 0; i < robotKitFetchers.Count; i++)
                {
                    if (_kitTrips.ContainsKey(robotKitFetchers[i].Id)) continue;
                    if (robotKitFetchers[i].Cold.Inventory is not { } inv || !inv.HasRoomIn(Carried, one)) continue;
                    float d = Vector3.DistanceSquared(robotKitFetchers[i].At, rbox.Site.Position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = i;
                    }
                }
                if (best >= 0)
                {
                    var chosen = robotKitFetchers[best];
                    if (!chosen.Cold.Jobs.Any(j => j.Type == (TaskType)KitRow))
                    {
                        chosen.Cold.Jobs.Add(new PermaJob((TaskType)KitRow, ""));
                        chosen.Cold.Orders |= CharacterOrders.Jobs;
                    }
                    _kitTripIsRobot.Add(chosen.Id);
                    _kitTrips[chosen.Id] = rbox.Site.Id;
                    Log($"{chosen.Cold.Name}: fetching a robot repair kit from town stock {rbox.Site.Id} to repair a robotic town member or animal");
                    DecisionSystem.Request(world, chosen.Slot);
                }
            }
        }
    }

    /// <summary>
    /// Gives a guard the game's first aid order on a patient. A sleeping guard is first given the game's move order to the patient, which gets a
    /// sleeper up (a first aid order alone waits in a sleeper's queue), with the first aid order queued after it.
    /// </summary>
    static OrderCheck SendToPatient(World world, CharacterId guard, CharacterId patient, Vector3 at, bool robot = false)
    {
        if (!world.Characters.TryResolveNext(guard, out int slot)) return OrderCheck.Gone;
        var row = robot ? TaskType.FirstAidRobot : TaskType.FirstAidOrder;
        if (world.Characters.Next[slot].Task != (byte)CharacterTask.Sleep) return world.GiveOrder(guard, row, target: patient);

        var move = world.GiveOrder(guard, TaskType.MoveCusOrdered, point: at);
        if (move.Verdict != OrderVerdict.Run) return move;
        return world.GiveOrder(guard, row, target: patient, queued: true);
    }

    /// <summary>
    /// Whether the guard still holds the orders it was sent with (a move or a first aid / robot repair order at the front of its queue).
    /// </summary>
    static bool OnTreatWay(World world, int slot) =>
        PlayerOrders.Holds(world, slot)
            && world.Characters.Cold(slot)!.OrderQueue.Front is { } front
            && (front.IsMove || front.Row is TaskType.FirstAidOrder or TaskType.FirstAidRobot);

    /// <summary>
    /// Whether a point lies inside a town: its radius, unless another mod's town area answers for it (<see cref="TownDist2"/>).
    /// </summary>
    bool InTown(World world, Vector3 at, PlayerTown town) => TownDist2(world, at, town) <= town.Radius * town.Radius;

    /// <summary>
    /// Ends a guard's kit trip and its walk, and asks the decision step for what comes next.
    /// </summary>
    void EndKitTrip(World world, int slot, ulong id)
    {
        _kitTrips.Remove(id);
        _kitWalking.Remove(id);
        _kitTripIsRobot.Remove(id);
        _kitTripAmmo.Remove(id);
        if (world.Characters.Cold(slot) is { Running.Row: (TaskType)KitRow }) TaskStart.End(world, slot, TaskEnd.Done);
        DecisionSystem.Request(world, slot);
    }

    /// <summary>
    /// Takes the kit job off a resident who is no longer a guard.
    /// </summary>
    void DropKitJob(World world, CharacterId c, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: (TaskType)KitRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type == (TaskType)KitRow) SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
    }

    /// <summary>
    /// Lets caravan guards and town traders bandage themselves and nearby injured caravan mates (traders, caravan guards, and pack animals of the
    /// same town within 450 units) day or night, so wounded caravan crews heal instead of bleeding out on the road.
    /// </summary>
    void StepCaravanFirstAid(World world)
    {
        if (_traders.Count == 0 && _caravanGuards.Count == 0 && _patrolLeaders.Count == 0 && _roadGuards.Count == 0) return;

        var table = world.Characters;
        var medics = new List<(ulong Id, string Town, CharacterId C, Vector3 At, string Name, bool HasAid, bool HasRepair)>();
        var patients = new List<(ulong Id, string Town, CharacterId C, Vector3 At, string Name, bool Robot)>();
        var busyPatients = new HashSet<ulong>(_treating.Values.Select(v => v.Patient));

        void Inspect(ulong id, string townKey)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold)) return;
            var at = table.Next[slot].Position;
            if (!cold.InCombat && !busyPatients.Contains(id) && !_treatRetry.ContainsKey(id))
            {
                if (FirstAidSystem.NeedsFirstAid(world, cold))
                    patients.Add((id, townKey, c, at, cold.Name, false));
                else if (NeedsRobotRepair(world, cold))
                    patients.Add((id, townKey, c, at, cold.Name, true));
            }
            if (!_treating.ContainsKey(id) && !_kitTrips.ContainsKey(id)
                && cold.Medical is { Incapacitated: false } && !cold.InCombat && !cold.IsImprisoned
                && cold.CarriedBy.IsNone && table.Next[slot].Task != (byte)CharacterTask.Treat
                && !HoldsOtherOrder(world, slot, id)
                && cold.Inventory is { } inv)
            {
                bool hasAid = HasFirstAidKit(inv);
                bool hasRepair = HasRobotRepairKit(inv);
                if (hasAid || hasRepair)
                    medics.Add((id, townKey, c, at, cold.Name, hasAid, hasRepair));
            }
        }

        foreach (var (id, key) in _caravanGuards) Inspect(id, key);
        foreach (var (id, key) in _traders) Inspect(id, key);
        foreach (var (id, key) in _roadGuards) Inspect(id, key);
        foreach (var (id, key) in _patrolLeaders) Inspect(id, key);
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Role is not (AnimalRole.Pack or AnimalRole.CaravanGuard)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive
                || table.Cold(aslot) is not { Medical.Dead: false, InCombat: false } acold || !IsHumanMember(world, acold)) continue;
            if (!busyPatients.Contains(aid) && !_treatRetry.ContainsKey(aid))
            {
                if (FirstAidSystem.NeedsFirstAid(world, acold))
                    patients.Add((aid, rec.Town, ac, table.Next[aslot].Position, acold.Name, false));
                else if (NeedsRobotRepair(world, acold))
                    patients.Add((aid, rec.Town, ac, table.Next[aslot].Position, acold.Name, true));
            }
        }

        if (patients.Count == 0 || medics.Count == 0) return;
        patients.Sort((a, b) => a.Id.CompareTo(b.Id));

        const float MaxRangeSq = 450f * 450f;
        foreach (var patient in patients)
        {
            int best = -1;
            float bestD2 = float.MaxValue;
            for (int i = 0; i < medics.Count; i++)
            {
                if (medics[i].Town != patient.Town) continue;
                if (patient.Robot ? !medics[i].HasRepair : !medics[i].HasAid) continue;
                float d2 = Vector3.DistanceSquared(medics[i].At, patient.At);
                if (d2 > MaxRangeSq) continue;
                if (d2 < bestD2 || (d2 == bestD2 && medics[i].Id < medics[best].Id))
                {
                    best = i;
                    bestD2 = d2;
                }
            }
            if (best < 0) continue;

            var medic = medics[best];
            var check = SendToPatient(world, medic.C, patient.C, patient.At, patient.Robot);
            if (check.Verdict == OrderVerdict.Run)
            {
                Log($"{medic.Name}: road {(patient.Robot ? "robot repair" : "first aid")} for {patient.Name}: Run");
                medics.RemoveAt(best);
                _treating[medic.Id] = (patient.Id, world.Tick);
            }
            else
            {
                _treatRetry[patient.Id] = world.Tick + TreatRetryTicks;
                if (check.Verdict == OrderVerdict.Blocked) EnqueueOrderForChar(world, medic.C, new StopCommand([medic.C]) { Tick = world.Tick + 1 });
            }
        }
    }

    /// <summary>
    /// Townspeople (organic residents/guards and robotic characters alike) currently sent to a town bed or Skeleton Repair Bed to heal, mapped to
    /// their claimed bed fixture id so no second healer or off-shift guard is sent to the same bed while they are walking to it.
    /// Runtime-only; cleared on load (a one-time post-load scan re-registers injured sleepers and robots in repair beds).
    /// </summary>
    readonly Dictionary<ulong, string> _bedHealing = [];
    readonly Dictionary<string, bool> _bedHealFightCache = new(StringComparer.Ordinal);
    bool _bedHealingReloadPending = true;

    /// <summary>
    /// One-time post-load scan: re-adopts injured sleepers (and any robot in a repair bed, since robots never sleep normally) into
    /// <see cref="_bedHealing"/> before any shift or bed-enforcement step can wake them.
    /// </summary>
    void AdoptReloadedBedHealers(World world, bool clearPending)
    {
        if (!_bedHealingReloadPending) return;
        if (clearPending) _bedHealingReloadPending = false;
        if (_residents.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, _) in _residents)
        {
            if (_bedHealing.ContainsKey(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, InSomething: HeldState.Bed } cold || !IsHumanMember(world, cold)) continue;
            if (table.Next[slot].Task != (byte)CharacterTask.Sleep) continue;
            if (IsRobot(cold) || StillNeedsBedHeal(cold))
                _bedHealing[id] = cold.InWhat ?? "";
        }
    }

    /// <summary>
    /// Every five seconds: sends injured in-town Fiefdom residents, guards, merchants, and caravan guards to a free town bed to heal
    /// (regular beds in Resident/Guard buildings for organic characters once bandaged; powered Skeleton Repair Beds in Resident/Guard buildings or
    /// outdoors in town for <c>IsRobot</c> characters), and wakes them once fully healed without disturbing healthy residents' normal night sleep.
    /// </summary>
    void StepTownBedHealing(World world)
    {
        if (world.Tick % 150 != 0 || _residents.Count == 0) return;

        var table = world.Characters;
        AdoptReloadedBedHealers(world, clearPending: true);

        // 1. Check active bed-healers: drop interrupted ones first, and wake sleepers once fully healed.
        foreach (ulong id in _bedHealing.Keys.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                _bedHealing.Remove(id);
                continue;
            }
            byte task = table.Next[slot].Task;
            bool inOrHeadingToBed = cold.InSomething == HeldState.Bed || task == (byte)CharacterTask.Sleep;
            if (!inOrHeadingToBed)
            {
                // Interrupted or no longer sleeping/walking to bed: release tracking without touching their current orders.
                if (!PlayerOrders.Holds(world, slot)) _bedHealing.Remove(id);
                continue;
            }
            if (!StillNeedsBedHeal(cold))
            {
                WakeFromHealingBed(world, c, slot, cold);
                _bedHealing.Remove(id);
            }
        }

        // 2. Send injured in-town townspeople to an appropriate free town bed (regular bed for organics, powered repair bed for IsRobot).
        var claimedBeds = new HashSet<string>(_bedHealing.Values, StringComparer.Ordinal);
        _bedHealFightCache.Clear();
        foreach (var (id, r) in _residents)
        {
            if (_bedHealing.ContainsKey(id)) continue;
            if (FindTown(world, r.Town) is not { } town) continue;
            if (_mustered.ContainsKey(r.Town)) continue;
            if (!_bedHealFightCache.TryGetValue(r.Town, out bool townFighting))
                _bedHealFightCache[r.Town] = townFighting = !IsCityProperty(town) && TownInActiveFight(world, town, TownOf(r.Town));
            if (townFighting) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true, Carrying.IsNone: true } cold || cold.Faction != town.Owner) continue;
            if (!InTown(world, table.Next[slot].Position, town)) continue;
            if (_treating.ContainsKey(id) || _kitTrips.ContainsKey(id) || _hunts.ContainsKey(c) || _traderTrips.ContainsKey(id)
                || _captiveJobs.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _executions.ContainsKey(id) || IsInPrisonerConvoy(id)) continue;
            if (_caravanGuards.ContainsKey(id) && _traderTrips.Values.Any(t => t.Town == r.Town && t.Stage == TraderStage.Loading)) continue;
            if (table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed || HoldsOtherOrder(world, slot, id)) continue;

            bool robot = IsRobot(cold);
            if (!WantsBedHeal(world, cold, robot)) continue;

            var bed = FindFreeHealingBed(world, town, r, id, robot, claimedBeds);
            if (bed is null) continue;

            var res = world.GiveOrder(c, TaskType.UseBed, site: bed.Id);
            if (res.Verdict == OrderVerdict.Run)
            {
                claimedBeds.Add(bed.Id);
                _bedHealing[id] = bed.Id;
                Log($"{town.Name}: {r.Name} heading to {(robot ? "repair bed" : "bed")} {bed.Id} to heal");
            }
        }
    }

    static void WakeFromHealingBed(World world, CharacterId c, int slot, CharacterCold cold)
    {
        cold.OrderQueue.Clear();
        if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, c);
        if (world.Characters.Next[slot].Task == (byte)CharacterTask.Sleep)
            TaskStart.End(world, slot, TaskEnd.Done);
    }

    /// <summary>
    /// Whether <paramref name="cold"/> is injured enough to seek a bed to heal: organic characters must be bandaged first and have at least one
    /// intact non-robotic part at or below 90% effective health; robotic (<c>IsRobot</c>) characters need a powered Skeleton Repair Bed when any
    /// intact robotic part has wear above 2 or effective health at or below 90%.
    /// </summary>
    static bool WantsBedHeal(World world, CharacterCold cold, bool robot)
    {
        if (cold.Race is not { } race || cold.Medical is not { Dead: false } med) return false;
        if (!robot)
        {
            if (FirstAidSystem.OrganicAidNeed(world, cold) > 0) return false;
            foreach (var p in med.Parts)
            {
                if (p.IsRobotic(race) || p.Limb is LimbState.Stump or LimbState.Crushed || p.MaxHp <= 0.5f) continue;
                float eff = p.Flesh - p.Stun;
                if (eff < p.MaxHp - 0.5f && 100f / p.MaxHp * eff <= 90f) return true;
            }
            return false;
        }
        foreach (var p in med.Parts)
        {
            if (!p.IsRobotic(race) || p.Limb is LimbState.Stump or LimbState.Crushed || p.MaxHp <= 0.5f) continue;
            if (p.Wear > 2f) return true;
            float eff = p.Flesh - p.Stun;
            if (eff < p.MaxHp - 0.5f && 100f / p.MaxHp * eff <= 90f) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> still has remaining injury or wear to heal in bed (hysteresis: once in bed, heal all the way within 0.5 HP
    /// and 0.5 wear of full before getting up).
    /// </summary>
    static bool StillNeedsBedHeal(CharacterCold cold)
    {
        if (cold.Race is not { } race || cold.Medical is not { Dead: false } med) return false;
        bool robot = IsRobot(cold);
        foreach (var p in med.Parts)
        {
            if (p.Limb is LimbState.Stump or LimbState.Crushed || p.MaxHp <= 0.5f) continue;
            if (robot)
            {
                if (!p.IsRobotic(race)) continue;
                if (p.Wear > 0.5f || (p.MaxHp - (p.Flesh - p.Stun)) > 0.5f) return true;
            }
            else
            {
                if (p.IsRobotic(race)) continue;
                if ((p.MaxHp - (p.Flesh - p.Stun)) > 0.5f) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether a single intact body part's injuries are severe enough to keep a healing guard in bed during a raid muster or town fight:
    /// any collapsed limb (<paramref name="isDown"/>), any vital part below 50% of its unworn maximum, or any leg below 40% of its unworn maximum.
    /// Light scratches (such as 80-90% health while topping off in bed) return false so combat-fit guards wake up to defend the town.
    /// </summary>
    internal static bool TooHurtToMusterPart(bool isVital, bool isLeg, bool isDown, float flesh, float stun, float maxHp, float wear)
    {
        float fullMax = maxHp + wear;
        if (!(fullMax > 0.5f)) return false;
        if (isDown) return true;
        float frac = (flesh - stun) / fullMax;
        if (isVital && frac < 0.50f) return true;
        if (isLeg && frac < 0.40f) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> is too badly wounded to be woken from medical bed healing for a raid muster or active town fight.
    /// Keeps unconscious, crawling, leg-crippled, severely blood-depleted, or heavily damaged guards safely in bed, while letting lightly
    /// wounded guards (e.g. 80-90% health) wake up and fight. Missing/crushed permanent arm stumps are ignored so one-armed veterans still
    /// muster, while missing/crushed leg stumps always keep the guard in bed (even before the first medical tick after load).
    /// </summary>
    internal static bool TooHurtToMuster(CharacterCold cold)
    {
        if (cold.Race is not { } race || cold.Medical is not { Dead: false, Incapacitated: false } med) return true;
        if (med.Crawling || med.LegsMessedUp) return true;
        if (!IsRobot(cold) && race.MinBlood > 0f && med.Blood < MathF.Min(20f, race.MinBlood * 0.40f)) return true;
        var parts = med.Parts;
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Limb is LimbState.Stump or LimbState.Crushed)
            {
                if (p.IsLeg) return true;
                continue;
            }
            if (TooHurtToMusterPart(p.IsVital, p.IsLeg, p.IsDown, p.Flesh, p.Stun, p.MaxHp, p.Wear))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds a free, eligible bed in <paramref name="town"/> for <paramref name="r"/>:
    /// <list type="bullet">
    /// <item>For <c>IsRobot</c> characters: a free, powered Skeleton Repair Bed (<see cref="TownBuildings.SkeletonBedFunction"/>) inside a Resident
    /// or Guard building, or outdoors in town (never in a Guest inn or unmarked private player house).</item>
    /// <item>For organic characters: a free regular bed inside their home first, else any Resident or Guard building in town (never a Skeleton
    /// Repair Bed, Guest inn, or unmarked private player house).</item>
    /// </list>
    /// </summary>
    Fixture? FindFreeHealingBed(World world, PlayerTown town, Resident r, ulong residentId, bool robot, HashSet<string> claimedBeds)
    {
        if (!robot && FindFreeAssignedBed(world, residentId, claimedBeds) is { } assigned
            && world.Buildings.Find(assigned.Building) is { } assignedSite
            && TownOf(world, assignedSite) == town.Number)
            return assigned;

        Fixture? fallback = null;
        string? fallbackId = null;
        Fixture? preferred = null;
        string? preferredId = null;

        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined || IsBedForbidden(site.Id)) continue;
            if (!robot && !IsBedAllowedFor(site.Id, residentId)) continue;
            if (world.Fixtures.Find(site.Id + "@bed0") is not { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed) continue;
            if (claimedBeds.Contains(bed.Id)) continue;

            bool isRepairBed = bed.Bed.Function == TownBuildings.SkeletonBedFunction;
            if (isRepairBed != robot) continue;

            if (isRepairBed && world.Machines.Find(bed.Building) is not { Data.IsConsumer: false } and not { HasPower: true })
                continue;

            bool isPreferred = false;
            if (string.IsNullOrEmpty(site.Parent))
            {
                // Outdoor beds: allow Skeleton Repair Beds placed outdoors in town; regular beds must be in Resident/Guard buildings.
                if (!robot) continue;
            }
            else
            {
                string? canonParent = ResolveCanonicalParentKey(world, site);
                if (string.IsNullOrEmpty(canonParent)) continue;
                var rule = _rules.GetValueOrDefault(canonParent);
                if ((rule & (BuildingRule.Residents | BuildingRule.Guards)) == 0) continue;
                if (canonParent == r.Home) isPreferred = true;
            }

            if (isPreferred)
            {
                if (preferred is null || string.CompareOrdinal(bed.Id, preferredId) < 0)
                {
                    preferred = bed;
                    preferredId = bed.Id;
                }
            }
            else if (fallback is null || string.CompareOrdinal(bed.Id, fallbackId) < 0)
            {
                fallback = bed;
                fallbackId = bed.Id;
            }
        }

        return preferred ?? fallback;
    }

    /// <summary>
    /// Starts a guard's walk to the town-stock box of its kit trip.
    /// </summary>
    void StartKitTrip(World world, int slot, int k)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold || !_kitTrips.TryGetValue(cold.LastingId.Value, out var box)
            || world.Buildings.Find(box) is not { } site) return;
        var result = TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)KitRow, TaskSource.Job)
        {
            Job = k, Point = site.Position, Mode = (byte)SpeedMode.Walk,
        });
        _kitWalking.Add(cold.LastingId.Value);
        Log($"{cold.Name}: kit walk to {site.Name}: {result}");
    }

    /// <summary>
    /// The guard's kit job for the decision step: it runs while the guard has a kit trip; otherwise the guard keeps its duty.
    /// </summary>
    sealed class KitJob(FiefdomSystem owner) : IJobSource
    {
        /// <summary>
        /// Whether the guard's kit job <paramref name="k"/> can run now (a pure read).
        /// </summary>
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var cold = world.Characters.Cold(slot);
            if (cold is null || cold.LastingId.IsNone) return DecisionCheck.No("no guard");
            if (cold.Running is { Row: (TaskType)KitRow, Source: TaskSource.Job } run && run.Job == k
                && world.Characters.Next[slot].Task == (byte)CharacterTask.GoTo) return DecisionCheck.Runs;
            return owner._kitTrips.ContainsKey(cold.LastingId.Value) ? DecisionCheck.Run : DecisionCheck.No("carries a kit, or town stock has none");
        }

        /// <summary>
        /// Starts the guard's walk to the box.
        /// </summary>
        public void Start(World world, int slot, int k) => owner.StartKitTrip(world, slot, k);
    }
}
