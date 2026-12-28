using System.IO;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// One duty kind that can be placed in a custom job's ordered priority list.
/// </summary>
public enum CustomDutyKind : byte
{
    FirstAid = 1,
    Robotics = 2,
    Rescue = 3,
    Engineer = 4,
    DeliverMeals = 5,
    TidyItems = 6,
    Jailor = 7,
    CorpseDisposal = 8,
    TownPatrol = 9,
    GuardCaptain = 10,
    BeastHandler = 11,
    StewardDuties = 12,
    OperateMachine = 13,
    ManTurret = 14,
    GuardGate = 15,
    StandPost = 16,
    HaulStorage = 17,
    ModOffer = 18,
    HaulAllStorage = 19,
    FillWorkstations = 20,
    TownResearch = 21,
    TownMining = 22,
    TownFarming = 23,
    Rest = 24,
    Butcher = 25,
    Incinerate = 26,
    Bodyguard = 27,
}

/// <summary>
/// One entry in a custom job's ordered priority list. Town-wide duties leave <see cref="Site"/> empty; building duties name the target site ID;
/// character-targeted duties (<see cref="CustomDutyKind.Bodyguard"/>) store the protected character's stable lasting ID.
/// </summary>
public sealed record CustomDuty(CustomDutyKind Kind, string Site = "", int Offer = 0)
{
    /// <summary>
    /// Whether this duty references a specific building site in town.
    /// </summary>
    public bool NeedsSite => Kind is CustomDutyKind.OperateMachine or CustomDutyKind.ManTurret or CustomDutyKind.GuardGate
        or CustomDutyKind.StandPost or CustomDutyKind.HaulStorage or CustomDutyKind.ModOffer;

    /// <summary>
    /// Whether this duty targets a specific character (stored by stable lasting ID in <see cref="Site"/>).
    /// </summary>
    public bool NeedsCharacter => Kind == CustomDutyKind.Bodyguard;

    /// <summary>
    /// Whether this duty is a native Kenshi perma-job synced onto the character's job list while on shift.
    /// </summary>
    public bool IsNativePermaJob => Kind is CustomDutyKind.FirstAid or CustomDutyKind.Robotics or CustomDutyKind.Rescue
        or CustomDutyKind.Engineer or CustomDutyKind.OperateMachine or CustomDutyKind.ManTurret
        or CustomDutyKind.HaulStorage or CustomDutyKind.ModOffer
        or CustomDutyKind.HaulAllStorage or CustomDutyKind.FillWorkstations
        or CustomDutyKind.TownResearch or CustomDutyKind.TownMining or CustomDutyKind.TownFarming
        or CustomDutyKind.Rest or CustomDutyKind.Bodyguard;

    /// <summary>
    /// Whether this duty makes a custom job Guard-class (barracks housing, guard wage, kit carrying, muster participation).
    /// </summary>
    public bool IsGuardDuty => Kind is CustomDutyKind.TownPatrol or CustomDutyKind.GuardGate or CustomDutyKind.GuardCaptain;

    /// <summary>
    /// Short display label for a town-wide duty kind.
    /// </summary>
    public static string TownWideLabel(CustomDutyKind kind) => kind switch
    {
        CustomDutyKind.FirstAid => "First Aid (medic)",
        CustomDutyKind.Robotics => "Robotics (repair)",
        CustomDutyKind.Rescue => "Rescue allies",
        CustomDutyKind.Engineer => "Engineer (build & repair)",
        CustomDutyKind.DeliverMeals => "Deliver meals",
        CustomDutyKind.TidyItems => "Tidy loose items",
        CustomDutyKind.Jailor => "Jailor (cage, feed & recruit)",
        CustomDutyKind.CorpseDisposal => "Corpse disposal",
        CustomDutyKind.TownPatrol => "Town guard patrol",
        CustomDutyKind.GuardCaptain => "Guard Captain (muster)",
        CustomDutyKind.BeastHandler => "Beast handler",
        CustomDutyKind.StewardDuties => "Steward duties",
        CustomDutyKind.HaulAllStorage => "Haul to storage (all)",
        CustomDutyKind.FillWorkstations => "Fill workstations (all)",
        CustomDutyKind.TownResearch => "Research (all benches)",
        CustomDutyKind.TownMining => "Mine resources (best yield)",
        CustomDutyKind.TownFarming => "Farm crops (all farms)",
        CustomDutyKind.Rest => "Rest (sit on chair)",
        CustomDutyKind.Butcher => "Butcher (loot animals)",
        CustomDutyKind.Incinerate => "Incinerate unwanted items",
        _ => kind.ToString(),
    };

    /// <summary>
    /// All town-wide duty kinds in display order for the duty picker.
    /// </summary>
    public static readonly CustomDutyKind[] AllTownWide =
    [
        CustomDutyKind.FirstAid,
        CustomDutyKind.Robotics,
        CustomDutyKind.Rescue,
        CustomDutyKind.Engineer,
        CustomDutyKind.FillWorkstations,
        CustomDutyKind.HaulAllStorage,
        CustomDutyKind.TownResearch,
        CustomDutyKind.TownMining,
        CustomDutyKind.TownFarming,
        CustomDutyKind.DeliverMeals,
        CustomDutyKind.TidyItems,
        CustomDutyKind.Butcher,
        CustomDutyKind.Incinerate,
        CustomDutyKind.Jailor,
        CustomDutyKind.CorpseDisposal,
        CustomDutyKind.TownPatrol,
        CustomDutyKind.GuardCaptain,
        CustomDutyKind.BeastHandler,
        CustomDutyKind.StewardDuties,
        CustomDutyKind.Rest,
    ];
}

/// <summary>
/// A player-defined custom job belonging to one Fiefdom town (save format 32).
/// </summary>
public sealed class CustomJobDef
{
    public string Id { get; init; } = "";
    public string Town { get; init; } = "";
    public string Name { get; set; } = "Custom job";
    /// <summary>0 = unlimited, otherwise max assigned workers.</summary>
    public int Capacity { get; set; }
    /// <summary>Explicit Guard-class toggle (also true automatically when any guard duty is included).</summary>
    public bool GuardClass { get; set; }
    /// <summary>Whether the Steward may auto-staff idle residents into this custom job (default false).</summary>
    public bool StewardFills { get; set; }
    public List<CustomDuty> Duties { get; } = [];

    /// <summary>
    /// Whether this custom job uses Guard-class housing, wages, kit-carrying, and muster rules.
    /// </summary>
    public bool EffectiveGuardClass => GuardClass || Duties.Any(static d => d.IsGuardDuty);

    public void Write(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Town);
        w.Write(Name);
        w.Write(Capacity);
        w.Write(GuardClass);
        w.Write(StewardFills);
        w.Write(Duties.Count);
        foreach (var d in Duties)
        {
            w.Write((byte)d.Kind);
            w.Write(d.Site);
            w.Write(d.Offer);
        }
    }

    public static CustomJobDef Read(BinaryReader r)
    {
        var def = new CustomJobDef
        {
            Id = r.ReadString(),
            Town = r.ReadString(),
            Name = r.ReadString(),
            Capacity = r.ReadInt32(),
            GuardClass = r.ReadBoolean(),
            StewardFills = r.ReadBoolean(),
        };
        for (int n = r.ReadInt32(); n > 0; n--)
            def.Duties.Add(new CustomDuty((CustomDutyKind)r.ReadByte(), r.ReadString(), r.ReadInt32()));
        return def;
    }

    public void Hash(ref StateHasher hasher)
    {
        hasher.Add(Rng.StableHash(Id) + 1200);
        hasher.Add(Rng.StableHash(Town));
        hasher.Add(Rng.StableHash(Name));
        hasher.Add(Capacity);
        hasher.Add(GuardClass);
        hasher.Add(StewardFills);
        hasher.Add(Duties.Count);
        foreach (var d in Duties)
        {
            hasher.Add((int)d.Kind);
            hasher.Add(Rng.StableHash(d.Site));
            hasher.Add(d.Offer);
        }
    }
}

/// <summary>
/// One duty in a custom job, formatted for the Work tab inspector.
/// </summary>
public sealed record CustomDutyView(CustomDutyKind Kind, string Site, int Offer, string Label);

/// <summary>
/// One selectable building-specific duty in town for the custom job editor's add-duty picker.
/// </summary>
public sealed record CustomDutyOption(CustomDutyKind Kind, string Site, int Offer, string Label);

/// <summary>
/// One copyable baseline job (built-in Fiefdom job, town workstation, or another town's custom job) for creating a new custom job.
/// </summary>
public sealed record CustomJobBaseline(string Key, string Label);

/// <summary>
/// Snapshot of one custom job for the Work tab inspector and editor.
/// </summary>
public sealed record CustomJobView(
    string Id,
    string Name,
    int Capacity,
    bool GuardClass,
    bool EffectiveGuardClass,
    bool StewardFills,
    long DailyWageEstimate,
    IReadOnlyList<CustomDutyView> Duties);

/// <summary>Creates a new custom job in <paramref name="Town"/>, optionally copying duties from <paramref name="BaselineKey"/>.</summary>
public sealed record CreateCustomJob(int Town, string Name, string BaselineKey = "") : SimCommand, IPausedCommand;

/// <summary>Renames an existing custom job.</summary>
public sealed record RenameCustomJob(string JobId, string Name) : SimCommand, IPausedCommand;

/// <summary>Cycles or sets a custom job's headcount capacity (0 = unlimited).</summary>
public sealed record SetCustomJobCapacity(string JobId, int Capacity) : SimCommand, IPausedCommand;

/// <summary>Toggles a custom job's explicit Guard-class flag, moving active workers cleanly between home and guard squads.</summary>
public sealed record SetCustomJobGuardClass(string JobId, bool GuardClass) : SimCommand, IPausedCommand;

/// <summary>Toggles whether the Steward may auto-staff idle residents into this custom job.</summary>
public sealed record SetCustomJobStewardFills(string JobId, bool StewardFills) : SimCommand, IPausedCommand;

/// <summary>Adds a duty to a custom job's priority list.</summary>
public sealed record AddCustomJobDuty(string JobId, CustomDutyKind Kind, string Site = "", int Offer = 0) : SimCommand, IPausedCommand;

/// <summary>Removes the duty at <paramref name="Index"/> from a custom job.</summary>
public sealed record RemoveCustomJobDuty(string JobId, int Index) : SimCommand, IPausedCommand;

/// <summary>Moves the duty at <paramref name="Index"/> up (<paramref name="Delta"/> = -1) or down (+1) in priority.</summary>
public sealed record MoveCustomJobDuty(string JobId, int Index, int Delta) : SimCommand, IPausedCommand;

/// <summary>Deletes a custom job, returning all its workers to idle and handing in their uniforms.</summary>
public sealed record DeleteCustomJob(string JobId) : SimCommand, IPausedCommand;

/// <summary>Assigns an idle or chosen town resident to a custom job.</summary>
public sealed record AddCustomJobWorker(int Town, string JobId, CharacterId Character) : SimCommand, IPausedCommand;

/// <summary>Removes a resident from their custom job (or the last assigned worker when <paramref name="Character"/> is none).</summary>
public sealed record RemoveCustomJobWorker(int Town, string JobId, CharacterId Character) : SimCommand, IPausedCommand;
