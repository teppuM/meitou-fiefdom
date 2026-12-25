using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Fiefdom's claimed job row for the <see cref="CustomDutyKind.Butcher"/> custom job duty (looting downed or dead wild/hostile animals and
    /// stashing their loot into matching town-stock containers). Permanent: never renumber.
    /// </summary>
    public const int ButcherRow = 7329;

    /// <summary>
    /// One butcher's active trip: either walking to loot a downed/dead animal, or walking to stash the looted animal items into town stock.
    /// Loot counts stay strictly on the runtime round (never written to <see cref="_carrying"/>) so reloads and combined Butcher/Porter jobs
    /// never leak or clobber shared cargo records.
    /// </summary>
    sealed class ButcherRound
    {
        public CharacterId Target;
        public string? StashBox;
        public List<string> LootRecords = [];
        public Dictionary<string, int> LootCounts = new(StringComparer.Ordinal);
        public bool Walking;
        public long WalkStarted;
        public long WalkLimit;
        public long LastActiveTick;
    }

    readonly Dictionary<ulong, ButcherRound> _butcherRounds = [];
    readonly Dictionary<CharacterId, long> _butcherSkip = [];
    readonly Dictionary<(ulong Id, string BoxId), long> _butcherBoxSkip = [];
    readonly List<(ulong Id, string Key, bool IsBuiltIn)> _butcherStepScratch = [];
    readonly HashSet<ulong> _butcherActiveScratch = [];

    void ClearButcherRuntime()
    {
        _butcherRounds.Clear();
        _butcherSkip.Clear();
        _butcherBoxSkip.Clear();
    }

    /// <summary>
    /// Ends a butcher's active round cleanly and optionally drops <see cref="ButcherRow"/> from their job list.
    /// </summary>
    void CancelButcherRound(World world, ulong id, int slot = -1, CharacterCold? cold = null, bool dropRow = false)
    {
        _butcherRounds.Remove(id);
        if (dropRow && cold is not null && slot >= 0)
            DropRow(world, slot, cold, ButcherRow);
    }

    /// <summary>
    /// Whether <paramref name="animal"/> is an eligible downed or dead animal for a town butcher to loot: never player/town animals, never allied
    /// faction animals, never living neutral caravan pack animals (downed animals must be wild/fauna or hostile; dead animals must be wild/fauna,
    /// hostile, or carry no merchant backpack), lying within town or safely near a gate, and holding at least one movable loose item that fits in
    /// <paramref name="butcherInv"/>.
    /// </summary>
    bool IsButcherableAnimal(World world, PlayerTown town, TownState state, CharacterId cid, CharacterCold animal, Vector3 pos, Inventory butcherInv)
    {
        if (IsHumanMember(world, animal) || animal.IsImprisoned || !animal.CarriedBy.IsNone) return false;
        if (!SquadRegistry.IsAnimal(animal)) return false;
        if (animal.Medical is not { } med || !(med.Dead || med.Incapacitated)) return false;
        if (animal.Inventory is not { } ainv || ainv.Items.Count == 0) return false;
        if (!InTownOrNearGate(world, pos, town) || !OutsideSpotSafe(world, town, state.Key, pos)) return false;

        var rels = _aggro?.Relations;
        if (rels is not null && rels.Contains(animal.Faction) && rels.IsAlly(town.Owner, animal.Faction))
            return false;

        bool notReal = rels is not null && rels.Contains(animal.Faction) && rels.Factions[animal.Faction].NotReal;
        bool hostile = CageableHostile(cid, animal, state, town.Owner);
        if (!med.Dead)
        {
            if (!notReal && !hostile) return false;
        }
        else
        {
            if (!notReal && !hostile && ainv.Backpack is not null) return false;
        }

        for (int i = 0; i < ainv.Items.Count; i++)
        {
            var item = ainv.Items[i];
            if (item.Section != Carried || item.LockedOn || item.Contents is not null || item.Quantity <= 0) continue;
            if (HasRoomForItem(butcherInv, item)) return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the nearest unclaimed, eligible downed or dead animal in <paramref name="town"/> (or safely near its gates) that a butcher at
    /// <paramref name="from"/> with inventory <paramref name="inv"/> can loot.
    /// </summary>
    CharacterId FindButcherTarget(World world, PlayerTown town, TownState state, Vector3 from, Inventory inv, HashSet<CharacterId> claimed)
    {
        var table = world.Characters;
        CharacterId best = CharacterId.None;
        float bestDist2 = float.MaxValue;
        var from2 = new Vector2(from.X, from.Z);

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { } animal) continue;
            var cid = table.IdOf(s);
            if (claimed.Contains(cid)) continue;
            if (_butcherSkip.TryGetValue(cid, out long skipUntil) && skipUntil > world.Tick) continue;
            var pos = table.Next[s].Position;
            if (!IsButcherableAnimal(world, town, state, cid, animal, pos, inv)) continue;

            float d2 = Vector2.DistanceSquared(from2, new(pos.X, pos.Z));
            if (best.IsNone || d2 < bestDist2 || (d2 == bestDist2 && cid.Slot < best.Slot))
            {
                best = cid;
                bestDist2 = d2;
            }
        }
        return best;
    }

    /// <summary>
    /// Like <see cref="FindTidyBox"/>, skipping any container on unreachable cooldown for butcher <paramref name="butcherId"/>.
    /// </summary>
    string? FindButcherStashBox(World world, int town, ulong butcherId, ItemInstance item)
    {
        string? bestSpec = null, bestGen = null;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsArmory(site) || IsDisposalBox(site.Id)) continue;
            if (_butcherBoxSkip.TryGetValue((butcherId, site.Id), out long skipUntil) && skipUntil > world.Tick) continue;

            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != FcsRecordType.Item;
            if (specialized)
            {
                if (!m.Data.Accepts(item.Record, item.Type)) continue;
                if (bestSpec is not null && StringComparer.Ordinal.Compare(site.Id, bestSpec) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestSpec = site.Id;
            }
            else
            {
                if (!m.Data.TakesByHand(item.Record, item.Type)) continue;
                if (bestSpec is not null) continue;
                if (bestGen is not null && StringComparer.Ordinal.Compare(site.Id, bestGen) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestGen = site.Id;
            }
        }
        return bestSpec ?? bestGen;
    }

    /// <summary>
    /// Finds the next town-stock storage container for any still-carried loot item from <paramref name="round"/>.
    /// </summary>
    string? NextButcherStashBox(World world, int town, ulong butcherId, Inventory inv, ButcherRound round)
    {
        for (int i = 0; i < round.LootRecords.Count; i++)
        {
            string rec = round.LootRecords[i];
            if (!round.LootCounts.TryGetValue(rec, out int left) || left <= 0) continue;
            var sample = CarriedItems(inv).FirstOrDefault(p => p.Item.Record == rec).Item;
            if (sample is null) continue;
            if (FindButcherStashBox(world, town, butcherId, sample) is { } boxId)
                return boxId;
        }
        return null;
    }

    /// <summary>
    /// Runs every second in <see cref="StepSettlers"/>: manages <see cref="CustomDutyKind.Butcher"/> custom job holders, sending them to loot
    /// downed or dead wild/hostile animals in town or safely near a gate and then stash the looted items into matching town-stock storage.
    /// </summary>
    void StepButchers(World world)
    {
        if (_customJobHolders.Count == 0 && _handlers.Count == 0 && _butcherRounds.Count == 0) return;

        if (_butcherSkip.Count > 0)
            foreach (var (cid, until) in _butcherSkip.ToList())
                if (until <= world.Tick || !world.Characters.IsAlive(cid)) _butcherSkip.Remove(cid);
        if (_butcherBoxSkip.Count > 0)
            foreach (var (k, until) in _butcherBoxSkip.ToList())
                if (until <= world.Tick) _butcherBoxSkip.Remove(k);

        var table = world.Characters;
        var live = new Dictionary<string, (PlayerTown Town, TownState State)>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world))
            if (!IsCityProperty(town)) live[state.Key] = (town, state);

        _butcherStepScratch.Clear();
        _butcherActiveScratch.Clear();
        foreach (var (hid, hkey) in _handlers)
        {
            if (!_butcherActiveScratch.Add(hid)) continue;
            _butcherStepScratch.Add((hid, hkey, true));
        }
        foreach (var (cid, _) in _customJobHolders)
            if (HasCustomDuty(cid, CustomDutyKind.Butcher) && _residents.TryGetValue(cid, out var cr) && _butcherActiveScratch.Add(cid))
                _butcherStepScratch.Add((cid, cr.Town, false));

        // Prune any orphaned rounds (e.g. resident died, left, or lost the Butcher/Handler duty) so their targets never stay claimed.
        if (_butcherRounds.Count > 0)
        {
            foreach (ulong rid in _butcherRounds.Keys.ToList())
                if (!_butcherActiveScratch.Contains(rid))
                    CancelButcherRound(world, rid);
        }
        if (_butcherStepScratch.Count == 0) return;

        var claimed = new HashSet<CharacterId>();
        foreach (var r in _butcherRounds.Values)
            if (!r.Target.IsNone) claimed.Add(r.Target);

        foreach (var (id, key, isBuiltIn) in _butcherStepScratch)
        {
            if (!_residents.ContainsKey(id))
            {
                CancelButcherRound(world, id);
                continue;
            }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                CancelButcherRound(world, id);
                continue;
            }
            bool charMustered = _musterActive.ContainsKey(c) || HasRow(cold, MusterRow);
            bool active = isBuiltIn
                ? PayOf(id).Unpaid == 0 && !IsResidentAwayCaptured(world, id, key) && !charMustered
                : !IsResidentAwayCaptured(world, id, key) && CustomDutyActive(world, id, CustomDutyKind.Butcher) && !charMustered;
            if (!live.TryGetValue(key, out var townPair) || !active)
            {
                CancelButcherRound(world, id, slot, cold, dropRow: true);
                continue;
            }
            var (town, state) = townPair;

            SyncDutyRow(world, slot, cold, ButcherRow, active: true);
            if (cold.Inventory is not { } inv) continue;

            if (!_butcherRounds.TryGetValue(id, out var round))
            {
                if (!CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isBuiltIn ? null : CustomDutyKind.Butcher))
                    continue;
                // Built-in beast handlers only start butchering when no animal care round or urgent care need is waiting.
                if (isBuiltIn && (_handlerRounds.ContainsKey(id) || PlanHandlerRound(world, town, key, id, table.Next[slot].Position, inv) is not null))
                    continue;

                var at0 = table.Next[slot].Position;
                var target = FindButcherTarget(world, town, state, at0, inv, claimed);
                if (target.IsNone) continue;

                if (!isBuiltIn) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.Butcher);
                round = new ButcherRound { Target = target, LastActiveTick = world.Tick };
                _butcherRounds[id] = round;
                claimed.Add(target);
                if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                continue;
            }

            if (!CanContinueAssignedDuty(world, key, id, c, slot, cold))
            {
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    CancelButcherRound(world, id);
                continue;
            }
            if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
            bool runningButcher = cold.Running is { Row: (TaskType)ButcherRow };
            bool justArrived = !runningButcher && round.Walking && table.Next[slot].Task == (byte)CharacterTask.Idle
                && cold.Running is null && !Orders.Holding(cold) && world.Tick - round.LastActiveTick <= SettlerEvery + 15;
            if (runningButcher || justArrived)
            {
                round.LastActiveTick = world.Tick;
            }
            else
            {
                if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                    CancelButcherRound(world, id);
                continue;
            }
            if (!round.Walking) continue;

            var at = table.Next[slot].Position;
            if (!round.Target.IsNone)
            {
                if (!table.TryResolveNext(round.Target, out int ts) || !table.Next[ts].Alive
                    || table.Cold(ts) is not { Inventory: { } ainv, Medical: { } amed } animal
                    || !IsButcherableAnimal(world, town, state, round.Target, animal, table.Next[ts].Position, inv))
                {
                    CancelButcherRound(world, id);
                }
                else
                {
                    var animalPos = table.Next[ts].Position;
                    if (Vector2.Distance(new(at.X, at.Z), new(animalPos.X, animalPos.Z)) > PorterReach)
                    {
                        if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                        {
                            _butcherSkip[round.Target] = world.Tick + TidySkipTicks;
                            Log($"{cold.Name}: butcher walk to {animal.Name} timed out; skipping");
                            CancelButcherRound(world, id);
                        }
                        else
                        {
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                round.Walking = false;
                                DecisionSystem.Request(world, slot);
                            }
                            continue;
                        }
                    }
                    else
                    {
                        int totalMoved = 0;
                        bool tookDeath = false;
                        for (int i = ainv.Items.Count - 1; i >= 0; i--)
                        {
                            var item = ainv.Items[i];
                            if (item.Section != Carried || item.LockedOn || item.Contents is not null || item.Quantity <= 0) continue;
                            if (!HasRoomForItem(inv, item)) continue;

                            bool wasDeath = item.Death;
                            item.Death = false;
                            int moved = MoveIntoCarrier(ainv, item, item.Quantity, inv);
                            if (wasDeath && ainv.Items.Contains(item) && item.Quantity > 0)
                                item.Death = true;
                            if (moved <= 0) continue;

                            totalMoved += moved;
                            if (wasDeath) tookDeath = true;
                            round.LootCounts[item.Record] = round.LootCounts.GetValueOrDefault(item.Record) + moved;
                            if (!round.LootRecords.Contains(item.Record))
                                round.LootRecords.Add(item.Record);
                        }

                        if (tookDeath && !amed.Dead)
                        {
                            amed.Butcher();
                            Log($"{cold.Name}: butchered downed {animal.Name} ({totalMoved} unit(s) taken)");
                        }
                        else if (totalMoved > 0)
                        {
                            Log($"{cold.Name}: looted {totalMoved} unit(s) from {animal.Name}");
                        }
                        else
                        {
                            _butcherSkip[round.Target] = world.Tick + TidySkipTicks;
                            CancelButcherRound(world, id);
                            TaskStart.End(world, slot, TaskEnd.Done);
                            DecisionSystem.Request(world, slot);
                            continue;
                        }

                        round.Target = CharacterId.None;
                        round.WalkStarted = 0;
                        round.StashBox = NextButcherStashBox(world, town.Number, id, inv, round);
                        if (round.StashBox is null)
                            CancelButcherRound(world, id);
                    }
                }
            }
            else if (round.StashBox is { } boxId)
            {
                if (world.Buildings.Find(boxId) is not { Complete: true, Destroyed: false } site
                    || world.Machines.Find(boxId) is not { Closed: false, Storage: { } stock } box
                    || !IsTownStock(world, site) || IsArmory(site))
                {
                    round.StashBox = NextButcherStashBox(world, town.Number, id, inv, round);
                    round.WalkStarted = 0;
                    if (round.StashBox is null) CancelButcherRound(world, id);
                }
                else if (!AtSiteStandSpot(world, slot, site))
                {
                    if (cold.PathFailed || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                    {
                        _butcherBoxSkip[(id, boxId)] = world.Tick + TidySkipTicks;
                        Log($"{cold.Name}: walk to {site.Name} ({boxId}) timed out while stashing butcher loot");
                        round.StashBox = NextButcherStashBox(world, town.Number, id, inv, round);
                        round.WalkStarted = 0;
                        if (round.StashBox is null) CancelButcherRound(world, id);
                    }
                    else
                    {
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                }
                else
                {
                    int stored = 0;
                    for (int ri = 0; ri < round.LootRecords.Count; ri++)
                    {
                        string rec = round.LootRecords[ri];
                        if (!round.LootCounts.TryGetValue(rec, out int left) || left <= 0) continue;
                        foreach (var (container, piece) in CarriedItems(inv).Where(p => p.Item.Record == rec).ToList())
                        {
                            int want = Math.Min(piece.Quantity, left);
                            if (want <= 0) break;
                            if (!BoxAcceptsWorkerItem(box, piece)) break;
                            int put = ItemMoves.Move(container, piece, want, stock, Carried);
                            if (put > 0)
                            {
                                left -= put;
                                stored += put;
                            }
                            if (put < want) break;
                        }
                        if (left <= 0) round.LootCounts.Remove(rec);
                        else round.LootCounts[rec] = left;
                    }
                    if (stored > 0)
                    {
                        world.Machines.Touch();
                        Log($"{cold.Name}: stashed {stored} butchered item unit(s) in {site.Name} ({boxId})");
                    }
                    CompactMainGrid(inv);
                    round.StashBox = NextButcherStashBox(world, town.Number, id, inv, round);
                    round.WalkStarted = 0;
                    if (round.StashBox is null) CancelButcherRound(world, id);
                }
            }
            else
            {
                CancelButcherRound(world, id);
            }

            round.Walking = false;
            TaskStart.End(world, slot, TaskEnd.Done);
            DecisionSystem.Request(world, slot);
        }
    }

    void StartButcher(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || !_butcherRounds.TryGetValue(cold.LastingId.Value, out var round))
            return;

        var from = table.Next[slot].Position;
        Vector3 point;
        string what;
        if (!round.Target.IsNone && table.TryResolveNext(round.Target, out int ts) && table.Next[ts].Alive)
        {
            point = table.Next[ts].Position;
            what = table.Cold(ts)?.Name ?? "animal";
        }
        else if (round.StashBox is { } boxId && world.Buildings.Find(boxId) is { Complete: true, Destroyed: false } site)
        {
            point = FindSiteStandSpot(world, site, from);
            what = site.Name;
        }
        else return;

        var result = TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)ButcherRow, TaskSource.Job)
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
        Log($"{cold.Name}: butcher walk to {what}: {result}");
    }

    sealed class ButcherJobSource(FiefdomSystem owner) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false, Medical: { Incapacitated: false, Crawling: false }, IsImprisoned: false, InCombat: false, Fleeing: false } cold)
                return DecisionCheck.No("unavailable");
            if (!cold.Carrying.IsNone || !cold.CarriedBy.IsNone || Orders.Holding(cold))
                return DecisionCheck.No("busy");
            if (cold.Running is { Row: (TaskType)ButcherRow, Source: TaskSource.Job } run && run.Job == k
                && table.Next[slot].Task == (byte)CharacterTask.GoTo)
                return DecisionCheck.Runs;
            return owner._butcherRounds.ContainsKey(cold.LastingId.Value)
                ? DecisionCheck.Run
                : DecisionCheck.No("no animal to butcher");
        }

        public void Start(World world, int slot, int k) => owner.StartButcher(world, slot, k);

        public void Stop(World world, int slot, int k)
        {
            if (world.Characters.Cold(slot) is { Running.Row: (TaskType)ButcherRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }
}
