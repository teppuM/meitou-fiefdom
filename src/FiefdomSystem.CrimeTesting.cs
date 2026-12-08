using Meitou.Simulation;

namespace Fiefdom;

/// <summary>Testing command: marks or unmarks <paramref name="Character"/> (or, when <paramref name="Name"/> is given, the player-faction
/// character of that name, since townspeople cannot be selected) as a thief for Fiefdom's own testing crime hook, which registers itself on
/// first use and so switches town crime on for the rest of the session.</summary>
public sealed record DebugMarkThief(CharacterId Character, bool Thief, string Name = "") : SimCommand;

/// <summary>Testing command: logs whether town crime is on, which mods switched it on, the thieves marked for testing and the open cases.</summary>
public sealed record DebugLogCrime : SimCommand;

public sealed partial class FiefdomSystem
{
    #region Testing crime hook

    /// <summary>
    /// The world the hooks are asked about from places that are not handed one (set on every step and on load).
    /// </summary>
    World? _hookWorld;

    /// <summary>
    /// Characters marked as thieves by hand for testing, by lasting id (not saved; the hook that reads them registers only once a testing row
    /// is used).
    /// </summary>
    readonly SortedSet<ulong> _testingThieves = [];

    /// <summary>
    /// The id Fiefdom's own testing crime hook is registered under.
    /// </summary>
    const string TestingCrimeId = "fiefdom-testing";

    /// <summary>
    /// Switches town crime on with Fiefdom's testing hook, if it is not on already.
    /// </summary>
    void EnsureTestingCrime()
    {
        if (Array.Exists(FiefdomApi.CrimeHooks, h => h.Id == TestingCrimeId)) return;
        FiefdomApi.RegisterCrime(TestingCrimeId, new TestingCrime(this));
        Log("crime testing: town crime switched on by the testing hook for this session");
    }

    /// <summary>
    /// Handles a testing crime command; returns true when handled.
    /// </summary>
    bool ApplyTestingCrimeCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case DebugMarkThief mark:
                var who = mark.Character;
                if (!string.IsNullOrWhiteSpace(mark.Name))
                {
                    who = CharacterId.None;
                    for (int s = 0; s < world.Characters.HighWater && who.IsNone; s++)
                        if (world.Characters.Next[s].Alive && world.Characters.Cold(s) is { IsPlayer: true } c
                            && string.Equals(c.Name, mark.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                            who = world.Characters.IdOf(s);
                }
                if (who.IsNone || !world.Characters.TryResolveNext(who, out int slot) || world.Characters.Cold(slot) is not { } cold)
                {
                    Log("crime testing: character not found");
                    return true;
                }
                ulong lid = world.LastingIds.GetOrGive(who).Value;
                if (mark.Thief) _testingThieves.Add(lid);
                else _testingThieves.Remove(lid);
                EnsureTestingCrime();
                Log($"crime testing: {cold.Name} {(mark.Thief ? "marked" : "no longer marked")} as a thief");
                return true;

            case DebugLogCrime:
                var hooks = FiefdomApi.CrimeHooks;
                Log($"town crime: {(hooks.Length > 0 ? "on, switched on by " + string.Join(", ", hooks.Select(h => h.Id)) : "off")}");
                foreach (ulong t in _testingThieves)
                    Log($"  testing thief: {(_residents.TryGetValue(t, out var r) ? r.Name : "not a resident")} (lid={t})");
                foreach (var rec in _crimes.Values)
                    Log($"  case #{rec.Serial} in {rec.Town}: {rec.CulpritName} {CrimeRecord.KindLabel(rec.Kind)} ({rec.Amount}c), caught by {rec.Witness}{(rec.Caged ? ", caged" : "")}");
                return true;
        }
        return false;
    }

    /// <summary>
    /// The hook behind the testing rows: marked thieves pilfer, skim and (as guards or jailors) let prisoners out; residents who are not
    /// thieves notice half the time; the steward audits.
    /// </summary>
    sealed class TestingCrime(FiefdomSystem system) : IFiefdomCrime
    {
        public void CrimeChance(World world, ulong lastingId, string townKey, CrimeKind kind, ref int perThousand)
        {
            if (!system._testingThieves.Contains(lastingId)) return;
            perThousand = Math.Max(perThousand, kind switch
            {
                CrimeKind.Pilfering => 125,
                CrimeKind.Skimming => 1000,
                CrimeKind.AidingEscape => 83,
                _ => 0,
            });
        }

        public void Notice(World world, ulong watcherLastingId, ulong culpritLastingId, string townKey, CrimeKind kind, ref int perThousand)
        {
            if (!system._testingThieves.Contains(watcherLastingId)) perThousand = Math.Max(perThousand, 500);
        }

        public void Audit(World world, string townKey, ulong stewardLastingId, ref bool audits) => audits = true;
    }

    #endregion
}
