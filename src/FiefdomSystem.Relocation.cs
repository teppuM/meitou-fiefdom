using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Relocates a town resident from <paramref name="Town"/> to another player-owned Fiefdom outpost or City Property
/// (<paramref name="DestTownKey"/>). Passing an empty destination cancels an active relocation and sends them back home.
/// </summary>
public sealed record RelocateResident(int Town, CharacterId Character, string DestTownKey, ulong LastingId = 0) : SimCommand, IPausedCommand;

/// <summary>
/// Active inter-settlement relocation state for one resident (saved in format 45).
/// </summary>
internal sealed class ResidentRelocation
{
    public string OriginTown = "";
    public int OriginOwner = -1;
    public string DestTown = "";
    public bool Returning;
    public bool IsRobot;
    public string Name = "";
    public double StartedAt;
    public double ExpectedArrive;
    public long LastWalkTick;
    public int PathRetries;
}

public sealed partial class FiefdomSystem
{
    #region Inter-settlement resident relocation

    internal const string RelocateTag = "relocate:";

    /// <summary>
    /// Residents currently walking between settlements (outpost or City Property), keyed by lasting id (saved in format 45).
    /// </summary>
    readonly SortedDictionary<ulong, ResidentRelocation> _relocations = [];

    /// <summary>
    /// Parses the origin town key from a relocation travel squad tag (<c>relocate:&lt;townKey&gt;#&lt;lastingId&gt;</c>).
    /// </summary>
    internal static string? ParseRelocateSquadTown(string tag)
    {
        if (!tag.StartsWith(RelocateTag, StringComparison.Ordinal)) return null;
        string rest = tag[RelocateTag.Length..];
        int hash = rest.IndexOf('#');
        string key = hash >= 0 ? rest[..hash] : rest;
        return key.Length > 0 ? key : null;
    }

    void ClearRelocationState() => _relocations.Clear();

    void WriteRelocations(BinaryWriter w)
    {
        w.Write(_relocations.Count);
        foreach (var (id, rel) in _relocations)
        {
            w.Write(id);
            w.Write(rel.OriginTown);
            w.Write(rel.OriginOwner);
            w.Write(rel.DestTown);
            w.Write(rel.Returning);
            w.Write(rel.IsRobot);
            w.Write(rel.Name);
            w.Write(rel.StartedAt);
            w.Write(rel.ExpectedArrive);
            w.Write(rel.LastWalkTick);
            w.Write(rel.PathRetries);
        }
    }

    void ReadRelocations(BinaryReader r)
    {
        _relocations.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            var rel = new ResidentRelocation
            {
                OriginTown = r.ReadString(),
                OriginOwner = r.ReadInt32(),
                DestTown = r.ReadString(),
                Returning = r.ReadBoolean(),
                IsRobot = r.ReadBoolean(),
                Name = r.ReadString(),
                StartedAt = r.ReadDouble(),
                ExpectedArrive = r.ReadDouble(),
                LastWalkTick = r.ReadInt64(),
                PathRetries = r.ReadInt32(),
            };
            if (!double.IsNaN(rel.StartedAt) && !double.IsInfinity(rel.StartedAt)
                && !double.IsNaN(rel.ExpectedArrive) && !double.IsInfinity(rel.ExpectedArrive)
                && rel.OriginTown.Length > 0 && rel.DestTown.Length > 0)
            {
                _relocations[id] = rel;
            }
        }
    }

    void HashRelocations(ref StateHasher h)
    {
        h.Add(_relocations.Count + 4550);
        foreach (var (id, rel) in _relocations)
        {
            h.Add(id);
            h.Add(Rng.StableHash(rel.OriginTown));
            h.Add(rel.OriginOwner + 4570);
            h.Add(Rng.StableHash(rel.DestTown));
            h.Add(rel.Returning ? 1 : 0);
            h.Add(rel.IsRobot ? 1 : 0);
            h.Add((long)Math.Clamp(rel.StartedAt * 100.0, long.MinValue / 2, long.MaxValue / 2));
            h.Add((long)Math.Clamp(rel.ExpectedArrive * 100.0, long.MinValue / 2, long.MaxValue / 2));
            h.Add(rel.PathRetries + 4560);
        }
    }

    void CountInboundRelocations(string destTownKey, ulong excludeId, out int total, out int organic)
    {
        total = 0;
        organic = 0;
        foreach (var (id, rel) in _relocations)
        {
            if (id == excludeId || rel.Returning || rel.DestTown != destTownKey) continue;
            total++;
            if (!rel.IsRobot) organic++;
        }
    }

    bool CanSettlementReceiveRelocation(World world, PlayerTown destTown, TownState destState, bool isRobot, ulong excludeId, out string reason)
    {
        reason = "";
        CountInboundRelocations(destState.Key, excludeId, out int inboundTotal, out int inboundOrganic);
        if (ResidentsOf(destState.Key) + inboundTotal >= destState.Cap)
        {
            reason = $"{destTown.Name} is at its resident cap ({destState.Cap}).";
            return false;
        }
        if (isRobot) return true;

        var homes = Homes(world, destTown);
        if (homes.Count == 0)
        {
            reason = $"{destTown.Name} has no Residents building yet.";
            return false;
        }
        int freeBeds = homes.Sum(h => h.Free);
        if (freeBeds - inboundOrganic <= 0)
        {
            reason = $"{destTown.Name} has no free resident beds.";
            return false;
        }
        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        bool anySquadRoom = homes.Any(h => h.Free > 0 && (HomeSquadOf(world, h.Site.Id)?.Members.Count ?? 0) < maxSquad);
        if (!anySquadRoom)
        {
            reason = $"{destTown.Name}'s home squads are full.";
            return false;
        }
        return true;
    }

    Vector3 ResolveRelocationTargetPoint(World world, PlayerTown targetTown)
    {
        var homes = Homes(world, targetTown);
        if (homes.Count > 0)
            return homes.OrderBy(h => h.Site.Id, StringComparer.Ordinal).First().Site.Position;
        return TownAnchorPos(world, targetTown);
    }

    Squad? MakeRelocateSquad(World world, PlayerTown originTown, string originKey, ulong lid, Vector3 at)
    {
        string tag = $"{RelocateTag}{originKey}#{lid}";
        var existing = TaggedSquad(world, tag);
        if (existing is not null) return existing;
        if (_ai is null || _player is null) return null;
        var squad = MpBridge.NewSquad(world, originTown.Owner, _data.Db, at, "Fiefdom");
        if (squad is null) return null;
        squad.Name = $"{originTown.Name} relocation";
        squad.ModTags[ModId] = tag;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        _player.Inputs(world,
        [
            new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick },
            new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick },
        ]);
        GiveTownSquadOptions(world, squad, "resident");
        return squad;
    }

    void ApplyRelocateResident(World world, RelocateResident cmd)
    {
        var originTown = FindTownByNumber(world, cmd.Town);
        if (originTown is null || KeyOf(originTown) is not { } originKey) return;
        ulong lid = ResidentLasting(world, cmd.Character, cmd.LastingId);
        if (lid == 0 || !_residents.TryGetValue(lid, out var res) || res.Town != originKey) return;

        string destKey = (cmd.DestTownKey ?? "").Trim();
        var table = world.Characters;
        var cid = world.LastingIds.Find(new LastingId(lid));
        int slot = -1;
        bool loaded = !cid.IsNone && table.TryResolveNext(cid, out slot) && table.Next[slot].Alive && table.Cold(slot) is not null;
        var cold = loaded ? table.Cold(slot)! : null;
        var pos = loaded ? table.Next[slot].Position : Vector3.Zero;
        string actor = ActorPrefix(world, cmd);

        // Cancel an active relocation.
        if (destKey.Length == 0)
        {
            if (!_relocations.TryGetValue(lid, out var active)) return;
            if (loaded && InTown(world, pos, originTown))
            {
                if (CompleteRelocationArrival(world, lid, res, originTown, originKey, active, isReturn: true))
                    TownOf(originKey).Tell(world.GameHours, $"{actor}cancelled relocation of {res.Name}");
                return;
            }
            active.Returning = true;
            active.PathRetries = 0;
            active.LastWalkTick = 0;
            if (loaded && cold is not null && !cold.InCombat && cold.Medical is { Dead: false, Incapacitated: false })
            {
                cold.OrderQueue.Clear();
                world.GiveOrder(cid, TaskType.MoveCusOrdered, point: ResolveRelocationTargetPoint(world, originTown));
            }
            TownOf(originKey).Tell(world.GameHours, $"{actor}{res.Name} is returning to {originTown.Name}");
            _dirty = true;
            return;
        }

        if (destKey == originKey) return;
        var destTown = FindTown(world, destKey);
        if (destTown is null || destTown.Owner != originTown.Owner)
        {
            PostFactionMessage(world, originTown.Owner, "Destination settlement is no longer available.");
            return;
        }
        var destState = TownOf(destKey);

        // Redirect while already on the road.
        if (_relocations.TryGetValue(lid, out var existing))
        {
            if (!CanSettlementReceiveRelocation(world, destTown, destState, existing.IsRobot, lid, out string redirectWhy))
            {
                PostFactionMessage(world, originTown.Owner, redirectWhy);
                return;
            }
            var newTarget = ResolveRelocationTargetPoint(world, destTown);
            float rDist = loaded ? Vector2.Distance(new(pos.X, pos.Z), new(newTarget.X, newTarget.Z)) : Vector2.Distance(Centre(originTown), Centre(destTown));
            existing.DestTown = destKey;
            existing.Returning = false;
            existing.PathRetries = 0;
            existing.LastWalkTick = 0;
            existing.ExpectedArrive = world.GameHours + Math.Clamp(rDist / 50.0, 24.0, 144.0);
            if (loaded && cold is not null && !cold.InCombat && cold.Medical is { Dead: false, Incapacitated: false })
            {
                cold.OrderQueue.Clear();
                world.GiveOrder(cid, TaskType.MoveCusOrdered, point: newTarget);
            }
            TownOf(originKey).Tell(world.GameHours, $"{actor}{res.Name} redirected to relocate to {destTown.Name}");
            destState.Tell(world.GameHours, $"{res.Name} is relocating here from {originTown.Name}");
            _dirty = true;
            return;
        }

        if (!CanLeaveOrEvict(world, lid))
        {
            PostFactionMessage(world, originTown.Owner, $"{res.Name} is on loan from another mod and cannot be relocated.");
            return;
        }
        if (IsResidentAwayCaptured(world, lid, originKey) || IsInPrisonerConvoy(lid) || IsOnAwayTownGroup(world, lid, originKey))
        {
            PostFactionMessage(world, originTown.Owner, $"{res.Name} is currently away and cannot relocate right now.");
            return;
        }
        if (!loaded || cold is null || cold.Medical is not { Dead: false, Incapacitated: false } || cold.IsImprisoned || !cold.CarriedBy.IsNone)
        {
            PostFactionMessage(world, originTown.Owner, $"{res.Name} must be awake, uncaged, and standing free to relocate.");
            return;
        }

        bool robot = IsRobot(cold);
        if (!CanSettlementReceiveRelocation(world, destTown, destState, robot, lid, out string blockWhy))
        {
            PostFactionMessage(world, originTown.Owner, blockWhy);
            return;
        }

        // Create and enter the travel squad before mutating uniforms, rations, roles, beds, or fines so failures leave the resident intact.
        var oldSq = world.Squads.Find(cold.SquadId);
        int oldLiving = oldSq is not null ? Math.Max(1, LivingIn(world, oldSq)) : 1;
        long share = oldSq is { OwnPurse: true, Money: > 0 } ? oldSq.Money / oldLiving : 0;
        var travelSq = MakeRelocateSquad(world, originTown, originKey, lid, pos);
        if (travelSq is null || !MoveTo(world, cid, travelSq))
        {
            PostFactionMessage(world, originTown.Owner, $"Could not start relocation for {res.Name}.");
            return;
        }
        if (oldSq is { OwnPurse: true, Money: > 0 } && oldSq.Id != travelSq.Id)
        {
            long moveCats = LivingIn(world, oldSq) == 0 ? oldSq.Money : share;
            oldSq.Money -= moveCats;
            travelSq.Money += moveCats;
        }

        // Hand in worn uniforms at origin before departing.
        if (IsGuard(lid)) HandInGuardUniform(world, cold, res.Home, originKey);
        else HandInCurrentJobUniform(world, lid);

        // Give organic travelers up to 2 food units from origin town stock if they carry none.
        if (!robot && cold.Inventory is { } inv && !HasFoodAnywhere(inv))
        {
            int packed = 0;
            foreach (var (_, boxStock) in TownStock(world, originTown.Number))
            {
                while (packed < 2 && boxStock.Items.FirstOrDefault(i => i.IsFood) is { } food)
                {
                    int moved = ItemMoves.Move(boxStock, food, 1, inv, null);
                    if (moved <= 0) break;
                    packed += moved;
                }
                if (packed >= 2) break;
            }
            if (packed > 0) world.Machines.Touch();
        }

        // Clear roles, guard tracking, bed ownership, steward/captain, passive flag, and sleep/chair tasks.
        WakeForDuty(world, cid, slot, cold, lid, clearPatrolWalk: true);
        ClearOtherRoles(world, lid);
        ClearGuardTracking(world, lid);
        ClearResidentLeftovers(lid, originKey, cid);
        cold.Orders &= ~CharacterOrders.Passive;

        var destPos = ResolveRelocationTargetPoint(world, destTown);
        float dist = Vector2.Distance(new(pos.X, pos.Z), new(destPos.X, destPos.Z));
        _residents[lid] = res with { Home = robot ? "" : res.Home };
        _relocations[lid] = new ResidentRelocation
        {
            OriginTown = originKey,
            OriginOwner = originTown.Owner,
            DestTown = destKey,
            Returning = false,
            IsRobot = robot,
            Name = cold.Name,
            StartedAt = world.GameHours,
            ExpectedArrive = world.GameHours + Math.Clamp(dist / 50.0, 24.0, 144.0),
            LastWalkTick = world.Tick,
            PathRetries = 0,
        };
        cold.OrderQueue.Clear();
        world.GiveOrder(cid, TaskType.MoveCusOrdered, point: destPos);
        TownOf(originKey).Tell(world.GameHours, $"{actor}{cold.Name} set out to relocate to {destTown.Name}");
        destState.Tell(world.GameHours, $"{cold.Name} is relocating here from {originTown.Name}");
        Log($"{originTown.Name}: {cold.Name} set out to relocate to {destTown.Name} ({dist:0}u away)");
        _dirty = true;
    }

    bool CompleteRelocationArrival(World world, ulong lid, Resident res, PlayerTown targetTown, string targetKey, ResidentRelocation reloc, bool isReturn)
    {
        var cid = world.LastingIds.Find(new LastingId(lid));
        if (cid.IsNone || !world.Characters.TryResolveNext(cid, out int slot) || world.Characters.Cold(slot) is not { } cold)
            return false;

        bool robot = IsRobot(cold);
        Squad? destSquad;
        string newHome;
        if (robot)
        {
            destSquad = RobotHomeSquad(world, targetTown, targetKey);
            newHome = "";
        }
        else
        {
            int maxSquad = MpBridge.MaxSquadSize(world, _data);
            var homes = Homes(world, targetTown);
            var pickedHome = (isReturn ? homes.Find(h => h.Site.Id == res.Home && h.Free > 0 && (HomeSquadOf(world, h.Site.Id)?.Members.Count ?? 0) < maxSquad) : null)
                ?? homes.FirstOrDefault(h => h.Free > 0 && (HomeSquadOf(world, h.Site.Id)?.Members.Count ?? 0) < maxSquad);
            if (pickedHome is null)
            {
                if (!isReturn) return false;
                pickedHome = homes.FirstOrDefault(h => (HomeSquadOf(world, h.Site.Id)?.Members.Count ?? 0) < maxSquad);
                if (pickedHome is null) return false;
            }
            destSquad = HomeSquad(world, targetTown, pickedHome);
            newHome = pickedHome.Site.Id;
        }
        if (destSquad is null) return false;

        var travelSquad = world.Squads.Find(cold.SquadId);
        if (!MoveTo(world, cid, destSquad)) return false;
        if (travelSquad is { OwnPurse: true, Money: > 0 } && travelSquad.Id != destSquad.Id)
        {
            destSquad.Money += travelSquad.Money;
            travelSquad.Money = 0;
        }

        cold.OrderQueue.Clear();
        StopWalk(world, slot);
        _residents[lid] = res with { Town = targetKey, Home = newHome };
        _relocations.Remove(lid);
        RebuildBedFilter();
        RebuildTitles(world);
        if (isReturn)
        {
            TownOf(targetKey).Tell(world.GameHours, $"{cold.Name} returned to {targetTown.Name}");
            Log($"{targetTown.Name}: {cold.Name} returned from cancelled/failed relocation");
        }
        else
        {
            TownOf(targetKey).Tell(world.GameHours, $"{cold.Name} arrived and settled in {targetTown.Name}");
            EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, targetKey, targetTown.Name, actorLastingId: lid, detail: cold.Name);
            Log($"{targetTown.Name}: {cold.Name} arrived and settled from {reloc.OriginTown}");
        }
        _dirty = true;
        return true;
    }

    void StepRelocations(World world)
    {
        if (_relocations.Count == 0) return;
        var table = world.Characters;
        foreach (var (lid, reloc) in _relocations.ToList())
        {
            if (!_residents.TryGetValue(lid, out var res))
            {
                _relocations.Remove(lid);
                _dirty = true;
                continue;
            }
            var originTown = FindTown(world, reloc.OriginTown);
            int originOwner = originTown?.Owner ?? (reloc.OriginOwner >= 0 ? reloc.OriginOwner : TownOwnerIndex(world, reloc.OriginTown));
            var destTown = FindTown(world, reloc.DestTown);
            bool destValid = destTown is not null && destTown.Owner == originOwner;
            if (!reloc.Returning && !destValid)
            {
                if (originTown is not null)
                {
                    reloc.Returning = true;
                    reloc.PathRetries = 0;
                    reloc.LastWalkTick = 0;
                    TownOf(reloc.OriginTown).Tell(world.GameHours, $"{res.Name} is returning: destination settlement is gone");
                    _dirty = true;
                }
                else
                {
                    _relocations.Remove(lid);
                    Log($"{res.Name}: relocation ended because neither settlement is active");
                    _dirty = true;
                    continue;
                }
            }
            else if (reloc.Returning && originTown is null)
            {
                if (destValid)
                {
                    reloc.Returning = false;
                    reloc.PathRetries = 0;
                    reloc.LastWalkTick = 0;
                    TownOf(reloc.DestTown).Tell(world.GameHours, $"{res.Name} is heading back to {destTown!.Name}: origin settlement is gone");
                    _dirty = true;
                }
                else
                {
                    _relocations.Remove(lid);
                    Log($"{res.Name}: relocation ended because neither settlement is active");
                    _dirty = true;
                    continue;
                }
            }

            string targetKey = reloc.Returning ? reloc.OriginTown : reloc.DestTown;
            var targetTown = reloc.Returning ? originTown : destTown;
            if (targetTown is null) continue;

            var cid = world.LastingIds.Find(new LastingId(lid));
            if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { } cold)
                continue;
            if (cold.Medical is { Dead: true })
            {
                _relocations.Remove(lid);
                _dirty = true;
                continue;
            }
            if (IsResidentAwayCaptured(world, lid, res.Town) || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone)
                continue;

            var pos = table.Next[slot].Position;
            var targetPos = ResolveRelocationTargetPoint(world, targetTown);
            float dist = Vector2.Distance(new(pos.X, pos.Z), new(targetPos.X, targetPos.Z));
            bool arrived = InTown(world, pos, targetTown) && (dist <= 220f || cold.WalkEnd == WalkEnd.Finished);
            if (arrived)
            {
                if (!reloc.Returning && !CanSettlementReceiveRelocation(world, targetTown, TownOf(targetKey), IsRobot(cold), lid, out string fullWhy))
                {
                    if (originTown is null)
                    {
                        _relocations.Remove(lid);
                        TownOf(targetKey).Tell(world.GameHours, $"{res.Name} arrived from a vanished settlement, but {targetTown.Name} cannot take them ({fullWhy})");
                        Log($"{targetTown.Name}: {res.Name} relocation cleared (origin gone, destination ineligible: {fullWhy})");
                        _dirty = true;
                        continue;
                    }
                    reloc.Returning = true;
                    reloc.PathRetries = 0;
                    reloc.LastWalkTick = 0;
                    TownOf(reloc.OriginTown).Tell(world.GameHours, $"{res.Name} could not move into {targetTown.Name} ({fullWhy}) and is returning to {originTown.Name}");
                    _dirty = true;
                    continue;
                }
                if (CompleteRelocationArrival(world, lid, res, targetTown, targetKey, reloc, reloc.Returning))
                    continue;
                if (reloc.Returning)
                {
                    if (destValid && CanSettlementReceiveRelocation(world, destTown!, TownOf(reloc.DestTown), IsRobot(cold), lid, out _))
                    {
                        reloc.Returning = false;
                        reloc.PathRetries = 0;
                        reloc.LastWalkTick = 0;
                        TownOf(reloc.DestTown).Tell(world.GameHours, $"{res.Name} could not settle back into {targetTown.Name} and is heading to {destTown!.Name}");
                        _dirty = true;
                    }
                    else
                    {
                        _relocations.Remove(lid);
                        TownOf(targetKey).Tell(world.GameHours, $"{res.Name} returned to {targetTown.Name} but has no home squad with room: build a resident bed");
                        Log($"{targetTown.Name}: {res.Name} relocation cleared without an eligible home squad");
                        _dirty = true;
                    }
                    continue;
                }
            }

            if (!reloc.Returning && world.GameHours >= reloc.ExpectedArrive)
            {
                if (originTown is null)
                {
                    _relocations.Remove(lid);
                    TownOf(reloc.DestTown).Tell(world.GameHours, $"{res.Name} could not reach {destTown?.Name ?? reloc.DestTown} and their origin settlement is gone");
                    Log($"{res.Name}: relocation timed out with origin settlement gone");
                    _dirty = true;
                    continue;
                }
                reloc.Returning = true;
                reloc.PathRetries = 0;
                reloc.LastWalkTick = 0;
                TownOf(reloc.OriginTown).Tell(world.GameHours, $"{res.Name} could not reach {destTown?.Name ?? reloc.DestTown} in time and is returning");
                _dirty = true;
                continue;
            }

            if (cold.InCombat || table.Next[slot].Task == (byte)CharacterTask.Treat || table.Next[slot].Task == (byte)CharacterTask.GoTo)
                continue;
            if (world.Tick - reloc.LastWalkTick < 150) continue;

            if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
            {
                reloc.PathRetries++;
                if (reloc.PathRetries >= 10 && !reloc.Returning)
                {
                    if (originTown is null)
                    {
                        _relocations.Remove(lid);
                        TownOf(reloc.DestTown).Tell(world.GameHours, $"{res.Name} could not find a road to {destTown?.Name ?? reloc.DestTown} and their origin settlement is gone");
                        Log($"{res.Name}: relocation path failed with origin settlement gone");
                        _dirty = true;
                        continue;
                    }
                    reloc.Returning = true;
                    reloc.PathRetries = 0;
                    reloc.LastWalkTick = 0;
                    TownOf(reloc.OriginTown).Tell(world.GameHours, $"{res.Name} could not find a road to {destTown?.Name ?? reloc.DestTown} and is returning");
                    _dirty = true;
                    continue;
                }
            }
            var step = reloc.PathRetries > 0 && reloc.PathRetries % 2 == 1
                ? UnstuckStep(pos, targetPos, lid, reloc.PathRetries)
                : targetPos;
            world.GiveOrder(cid, TaskType.MoveCusOrdered, point: step);
            reloc.LastWalkTick = world.Tick;
        }
    }

    #endregion
}
