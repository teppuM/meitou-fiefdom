using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Marks or unmarks a piece of cosmetic furniture (<paramref name="Site"/>) as a Fiefdom work post.
/// </summary>
public sealed record SetCosmeticPost(string Site, bool On) : SimCommand, IPausedCommand;

public sealed partial class FiefdomSystem
{
    #region Cosmetic work posts

    /// <summary>
    /// Fiefdom's claimed job row for standing or sitting at a cosmetic furniture work post. Permanent: never renumber.
    /// </summary>
    public const int StandPostRow = 7317;

    /// <summary>
    /// How close a cosmetic-post worker stands to their furniture piece.
    /// </summary>
    const float CosmeticPostReach = 18f;

    /// <summary>
    /// The BUILDING records that are cosmetic furniture (interior or exterior furniture that is neither storage, a shop counter, a turret, nor an
    /// operable machine). Set once from the game data when the mod starts.
    /// </summary>
    public static IReadOnlySet<string> CosmeticRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// Cosmetic furniture building ids marked by the player as work posts (saved in format 18).
    /// </summary>
    readonly SortedSet<string> _cosmeticPosts = new(StringComparer.Ordinal);

    /// <summary>
    /// Active cosmetic-post walks by character lasting id (not saved: resumed on next tick).
    /// </summary>
    readonly Dictionary<ulong, string> _cosmeticWalking = [];

    /// <summary>
    /// Whether <paramref name="site"/> is eligible to be marked as a cosmetic work post (complete player furniture in a Fiefdom town, not a
    /// machine, turret, counter, storage box, bed, or cage).
    /// </summary>
    bool CanBeCosmeticPost(World world, BuildSite site)
    {
        if (!site.Complete || site.Destroyed || !CosmeticRecords.Contains(site.Record) || !IsHumanFaction(world, site.Owner)) return false;
        if (world.Machines.Find(site.Id) is { } m && FiefdomMod.IsNonCosmeticMachine(m.Data)) return false;
        if (HasBedOrCageFixture(world, site.Id)) return false;
        if (TownOf(world, site) < 0 && string.IsNullOrEmpty(site.Parent)) return false;
        return true;
    }

    static bool HasBedOrCageFixture(World world, string siteId)
    {
        if (world.Fixtures.Find(siteId + "@bed0") is { Kind: FixtureKind.Bed or FixtureKind.Cage }) return true;
        if (world.Fixtures.Find(siteId) is { Kind: FixtureKind.Bed or FixtureKind.Cage }) return true;
        foreach (var fix in world.Fixtures.OfBuilding(siteId))
            if (fix.Kind is FixtureKind.Bed or FixtureKind.Cage) return true;
        return false;
    }

    /// <summary>
    /// Handles <see cref="SetCosmeticPost"/>: marks or unmarks cosmetic furniture as a work post.
    /// </summary>
    void ApplyCosmeticPost(World world, SetCosmeticPost command)
    {
        if (world.Buildings.Find(command.Site) is not { } site || !CanBeCosmeticPost(world, site)) return;
        int townNumber = TownOf(world, site);
        if (townNumber == 0 || FindTownByNumber(world, townNumber) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (IsCityProperty(town) && string.IsNullOrEmpty(site.Parent)) return;

        if (command.On)
        {
            if (_cosmeticPosts.Add(site.Id))
            {
                TownOf(key).Tell(world.GameHours, $"{site.Name} marked as a work post");
                Log($"{town.Name}: cosmetic work post ON for {site.Name} ({site.Id})");
            }
        }
        else
        {
            if (_cosmeticPosts.Remove(site.Id))
            {
                TownOf(key).Tell(world.GameHours, $"{site.Name} is no longer a work post");
                Log($"{town.Name}: cosmetic work post OFF for {site.Name} ({site.Id})");
            }
        }
        _postsAt = (-1, -1);
        _dirty = true;
    }

    /// <summary>
    /// Steps cosmetic-post workers once a second: walks them to their marked furniture piece (or seats them on it if it is a chair/stool/bench)
    /// and keeps them at the post while on shift.
    /// </summary>
    readonly List<(ulong Id, string Site)> _cosmeticStepScratch = [];

    void StepCosmeticPosts(World world)
    {
        if (world.Tick % 30 != 0) return;

        _cosmeticStepScratch.Clear();
        foreach (var (hid, holder) in _holders)
            if (holder.Offer == 0 && holder.CustomKind is null && _cosmeticPosts.Contains(holder.Site))
                _cosmeticStepScratch.Add((hid, holder.Site));
        foreach (var (cid, _) in _customJobHolders)
        {
            if (CustomJobOf(cid) is not { } def) continue;
            foreach (var d in def.Duties)
                if (d.Kind == CustomDutyKind.StandPost && !string.IsNullOrEmpty(d.Site))
                {
                    _cosmeticStepScratch.Add((cid, d.Site));
                    break;
                }
        }
        if (_cosmeticStepScratch.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, postSiteId) in _cosmeticStepScratch)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold)
            {
                _cosmeticWalking.Remove(id);
                continue;
            }

            if (cold.Running is not { Row: (TaskType)StandPostRow })
            {
                _cosmeticWalking.Remove(id);
                continue;
            }

            if (world.Buildings.Find(postSiteId) is not { Complete: true } site)
            {
                TaskStart.End(world, slot, TaskEnd.Stopped);
                _cosmeticWalking.Remove(id);
                continue;
            }

            // If already seated on this furniture, stay seated.
            if (cold.InSomething != HeldState.None && cold.InWhat == site.Id) continue;

            // If it is a seat and free, sit on it.
            if (_production is not null && _production.CanSit(world, slot, site.Id) == SeatAnswer.Seated)
            {
                if (_production.SitOn(world, slot, site.Id, (TaskType)StandPostRow, TaskSource.Job) == SeatAnswer.Seated)
                {
                    _cosmeticWalking.Remove(id);
                    continue;
                }
            }

            var pos = table.Next[slot].Position;
            float dist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(site.Position.X, site.Position.Z));
            if (dist <= CosmeticPostReach)
            {
                _cosmeticWalking.Remove(id);
                if (table.Next[slot].Task == (byte)CharacterTask.GoTo) TaskStart.Stand(table, slot);
                continue;
            }

            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
            {
                var target = new Vector2(site.Position.X, site.Position.Z);
                MovementSystem.GoTo(world.Characters, slot, target, (byte)SpeedMode.Walk);
                _cosmeticWalking[id] = site.Id;
            }
        }
    }

    /// <summary>
    /// Chooser job source for <see cref="StandPostRow"/>: starts walking to the marked cosmetic furniture piece.
    /// </summary>
    void StartCosmeticPost(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        if (jobIndex < 0 || jobIndex >= cold.Jobs.Count) return;
        string? siteId = cold.Jobs[jobIndex].Site;
        if (string.IsNullOrEmpty(siteId) || !_cosmeticPosts.Contains(siteId) || world.Buildings.Find(siteId) is not { Complete: true } site)
            return;

        if (_production is not null && _production.CanSit(world, slot, site.Id) == SeatAnswer.Seated)
        {
            if (_production.SitOn(world, slot, site.Id, (TaskType)StandPostRow, TaskSource.Job) == SeatAnswer.Seated) return;
        }

        var pos = world.Characters.Next[slot].Position;
        float dist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(site.Position.X, site.Position.Z));
        var task = dist > CosmeticPostReach ? CharacterTask.GoTo : CharacterTask.Idle;
        TaskStart.Start(world, slot, new TaskRequest(task, (TaskType)StandPostRow, TaskSource.Job)
        {
            Job = jobIndex,
            Point = site.Position,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    sealed class StandPostJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false } cold)
                return DecisionCheck.No("unavailable");
            if (cold.Running is { Row: (TaskType)StandPostRow, Source: TaskSource.Job } run && run.Job == jobIndex)
                return DecisionCheck.Runs;
            if (jobIndex < 0 || jobIndex >= cold.Jobs.Count) return DecisionCheck.No("no job");
            string? siteId = cold.Jobs[jobIndex].Site;
            return !string.IsNullOrEmpty(siteId) && system._cosmeticPosts.Contains(siteId) && world.Buildings.Find(siteId) is { Complete: true }
                ? DecisionCheck.Run : DecisionCheck.No("post gone");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartCosmeticPost(world, slot, jobIndex);
    }

    #endregion
}
