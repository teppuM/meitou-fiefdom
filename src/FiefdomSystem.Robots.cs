using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Homeless robotic residents and guards

    internal const string RobotHomeTag = "robots:";
    internal const string RobotGuardTag = "robot-guards:";

    /// <summary>
    /// Parses a town-scoped homeless robot squad tag (<c>robots:&lt;townKey&gt;#&lt;n&gt;</c> or <c>robot-guards:&lt;townKey&gt;#&lt;n&gt;</c>).
    /// Uses <c>#</c> for chunk separation so City Property keys containing colons (such as <c>city:1</c>) parse unambiguously.
    /// </summary>
    internal static string? ParseRobotSquadTown(string tag, out bool isGuard)
    {
        if (tag.StartsWith(RobotGuardTag, StringComparison.Ordinal))
        {
            isGuard = true;
            string rest = tag[RobotGuardTag.Length..];
            int hash = rest.IndexOf('#');
            string key = hash >= 0 ? rest[..hash] : rest;
            return key.Length > 0 ? key : null;
        }
        if (tag.StartsWith(RobotHomeTag, StringComparison.Ordinal))
        {
            isGuard = false;
            string rest = tag[RobotHomeTag.Length..];
            int hash = rest.IndexOf('#');
            string key = hash >= 0 ? rest[..hash] : rest;
            return key.Length > 0 ? key : null;
        }
        isGuard = false;
        return null;
    }

    /// <summary>
    /// Anchor position for a settlement (for City Properties, prefers the first non-ruined owned host building sorted by key).
    /// </summary>
    Vector3 TownAnchorPos(World world, PlayerTown town)
    {
        if (!IsCityProperty(town)) return town.Position;
        var rt = EnsureCityPropertyRuntime(world);
        string? bestKey = null;
        Vector3 bestPos = town.Position;
        string? anyKey = null;
        Vector3 anyPos = town.Position;
        for (int i = 0; i < rt.OwnedHosts.Count; i++)
        {
            var h = rt.OwnedHosts[i];
            if (h.TownNumber != town.Number) continue;
            if (anyKey is null || StringComparer.Ordinal.Compare(h.HostKey, anyKey) < 0)
            {
                anyKey = h.HostKey;
                anyPos = h.Pos;
            }
            if (FindSiteOrShell(world, h.HostKey) is { Ruined: false, Destroyed: false }
                && (bestKey is null || StringComparer.Ordinal.Compare(h.HostKey, bestKey) < 0))
            {
                bestKey = h.HostKey;
                bestPos = h.Pos;
            }
        }
        return bestKey is not null ? bestPos : anyPos;
    }

    Squad? RobotHomeSquad(World world, PlayerTown town, string townKey) =>
        EnsureRobotSquad(world, town, townKey, isGuard: false);

    Squad? RobotGuardSquad(World world, PlayerTown town, string townKey) =>
        EnsureRobotSquad(world, town, townKey, isGuard: true);

    Squad? EnsureRobotSquad(World world, PlayerTown town, string townKey, bool isGuard)
    {
        if (_ai is null || _player is null) return null;
        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        var existing = new List<Squad>();
        int maxChunk = 0;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Faction != town.Owner || IsLentSquad(squad.Id)) continue;
            if (!squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseRobotSquadTown(tag, out bool rg) is not { } parsedKey || rg != isGuard || parsedKey != townKey) continue;
            existing.Add(squad);
            int hash = tag.IndexOf('#');
            if (hash >= 0 && int.TryParse(tag.AsSpan(hash + 1), out int chunk) && chunk > maxChunk)
                maxChunk = chunk;
        }
        existing.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Members.Count < maxSquad)
            {
                GiveTownSquadOptions(world, existing[i], isGuard ? "guard" : "resident");
                return existing[i];
            }
        }

        int nextChunk = maxChunk + 1;
        string prefix = isGuard ? RobotGuardTag : RobotHomeTag;
        string pkg = isGuard ? PatrolPackage : ResidentPackage;
        var made = MpBridge.NewSquad(world, town.Owner, _data.Db, TownAnchorPos(world, town), "Fiefdom");
        if (made is null) return null;
        made.Name = $"{town.Name} {(isGuard ? "guards" : "residents")}";
        made.ModTags[ModId] = $"{prefix}{townKey}#{nextChunk}";
        List<SimCommand> ai = [new SetSquadAutonomy(made.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(pkg) is not null) ai.Add(new ChangeAi(made.Id, pkg) { Tick = world.Tick });
        SendAiForSquad(world, made, ai);
        _player.Inputs(world,
        [
            new SetSquadUncounted(made.Id, true, ModId) { Tick = world.Tick },
            new SetSquadPurse(made.Id, true, ModId) { Tick = world.Tick },
        ]);
        GiveTownSquadOptions(world, made, isGuard ? "guard" : "resident");
        Log($"{town.Name}: {(isGuard ? "robot guard" : "robot resident")} squad {made.Id} made ({made.ModTags[ModId]})");
        return made;
    }

    /// <summary>
    /// Ensures robotic residents and guards never mark any building as their home: clears stale <see cref="Resident.Home"/> and bed ownership
    /// entries, and migrates robots out of legacy building-homed squads into town-scoped homeless robot squads. Runs on save load and every 300 ticks.
    /// </summary>
    void MigrateHomelessRobots(World world)
    {
        if (_residents.Count == 0) return;
        var table = world.Characters;
        bool bedsChanged = false;
        foreach (var (id, r) in _residents.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold || !IsRobot(cold) || !IsHumanMember(world, cold)) continue;
            if (IsLentSquad(cold.SquadId)) continue;

            if (_bedOwners.Count > 0)
            {
                foreach (string bedId in _bedOwners.Keys.ToList())
                {
                    if (_bedOwners[bedId].Remove(id))
                    {
                        bedsChanged = true;
                        if (_bedOwners[bedId].Count == 0) _bedOwners.Remove(bedId);
                    }
                }
            }

            var curSq = world.Squads.Find(cold.SquadId);
            string tag = curSq is not null && curSq.ModTags.TryGetValue(ModId, out string? t) ? t : "";
            bool inActiveDutyOrTravel = tag.StartsWith(ShopTag, StringComparison.Ordinal)
                || tag.StartsWith(RoadTag, StringComparison.Ordinal)
                || tag.StartsWith(PatrolRoadTag, StringComparison.Ordinal)
                || tag.StartsWith(ConvoyRoadTag, StringComparison.Ordinal)
                || tag.StartsWith(RelocateTag, StringComparison.Ordinal);

            if (inActiveDutyOrTravel)
            {
                if (r.Home.Length > 0)
                {
                    _residents[id] = r with { Home = "" };
                    _dirty = true;
                }
                continue;
            }

            bool wantGuard = IsGuardOrCustomGuard(id);
            bool alreadyInRightRobotSquad = ParseRobotSquadTown(tag, out bool curIsGuard) is { } curTownKey
                && curIsGuard == wantGuard && curTownKey == r.Town;

            if (!alreadyInRightRobotSquad && FindTown(world, r.Town) is { } town)
            {
                var destSq = wantGuard ? RobotGuardSquad(world, town, r.Town) : RobotHomeSquad(world, town, r.Town);
                if (destSq is not null)
                {
                    int oldLiving = curSq is not null ? Math.Max(1, LivingIn(world, curSq)) : 1;
                    long share = curSq is { OwnPurse: true, Money: > 0 } ? curSq.Money / oldLiving : 0;
                    if (MoveTo(world, c, destSq))
                    {
                        if (curSq is { OwnPurse: true, Money: > 0 })
                        {
                            long moveCats = LivingIn(world, curSq) == 0 ? curSq.Money : share;
                            curSq.Money -= moveCats;
                            destSq.Money += moveCats;
                        }
                        _residents[id] = r with { Home = "" };
                        _dirty = true;
                        continue;
                    }
                }
            }

            if (r.Home.Length > 0)
            {
                _residents[id] = r with { Home = "" };
                _dirty = true;
            }
        }
        if (bedsChanged)
        {
            RebuildBedFilter();
            _dirty = true;
        }
    }

    #endregion
}
