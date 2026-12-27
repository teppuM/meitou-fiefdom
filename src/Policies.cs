using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Which sexes of a two-sex race a town rule applies to (bitmask: Male = 1, Female = 2, Both = 3). Single-sex races and animals ignore sex
/// splits and treat any non-zero mask as whole-race. Saved as a byte: never renumber.
/// </summary>
[Flags]
public enum SexMask : byte
{
    None = 0,
    Male = 1,
    Female = 2,
    Both = Male | Female,
}

/// <summary>
/// Who may work a work line, guard line, town role, or custom job. Saved as a byte: never renumber.
/// </summary>
public enum WorkSexRule : byte
{
    /// <summary>Anyone (men, women, and single-sex races; default).</summary>
    Anyone = 0,

    /// <summary>Men only (two-sex races with Female == false).</summary>
    MenOnly = 1,

    /// <summary>Women only (two-sex races with Female == true).</summary>
    WomenOnly = 2,
}

/// <summary>
/// What happens to someone of a race or faction the town attacks on sight once they are knocked down. Saved as a byte: never renumber.
/// </summary>
public enum DownedFate : byte
{
    /// <summary>Caged to await a sentence (the behaviour before fates existed, and the default).</summary>
    Cage = 0,

    /// <summary>Caged with the slavery sentence already given; while the town's slavery is off they are only kept.</summary>
    Enslave = 1,

    /// <summary>Never caged: once the fight is over a guard executes them where they lie, and a caged one is executed in the cage.</summary>
    Execute = 2,

    /// <summary>Caged with the recruitment sentence already given so jailors attempt to recruit them.</summary>
    Recruit = 3,
}

/// <summary>
/// What the town does with one of its slaves who ran off and is caught again. Saved as a byte: never renumber.
/// </summary>
public enum RunawayRule : byte
{
    /// <summary>Caged and put back to work (the behaviour before the rule existed, and the default).</summary>
    BringBack = 0,

    /// <summary>Let go: an escaped slave stops being the town's and nobody goes after them.</summary>
    LetGo = 1,

    /// <summary>Caged again and sentenced to death.</summary>
    Execute = 2,
}

/// <summary>
/// What porters strip from attackers lying in town, dead or knocked out. Saved as a byte: never renumber.
/// </summary>
public enum LootRule : byte
{
    /// <summary>Nothing (the default).</summary>
    Off = 0,

    /// <summary>Weapons and worn armour and clothing.</summary>
    Gear = 1,

    /// <summary>Everything they carry and wear, locked pieces (shackles) excepted.</summary>
    Everything = 2,

    /// <summary>Non-gear inventory items (such as bandages, food, and trade goods), leaving weapons, armour, and bags behind.</summary>
    ItemsOnly = 3,
}

/// <summary>
/// Which town policy a <see cref="SetTownPolicy"/> command sets. Sent between machines as a byte: never renumber.
/// </summary>
public enum PolicyKind : byte
{
    /// <summary>A race's <see cref="DownedFate"/> (the command's key is the RACE string id).</summary>
    RaceFate = 1,

    /// <summary>A faction's <see cref="DownedFate"/> (the command's key is the FACTION string id).</summary>
    FactionFate = 2,

    /// <summary>The sentence for prisoners nobody has sentenced while the town has no steward (a <see cref="Sentence"/>; Keep or None: held).</summary>
    NoStewardSentence = 3,

    /// <summary>The town's <see cref="RunawayRule"/>.</summary>
    Runaways = 4,

    /// <summary>The days of work after which a slave goes free (0: never; 15 or 30).</summary>
    FreeAfterDays = 5,

    /// <summary>The town's <see cref="LootRule"/>.</summary>
    Loot = 6,

    /// <summary>Which sexes of a race are kept out as settlers (key: RACE string id; value: <see cref="SexMask"/>).</summary>
    SettlerRaceSex = 7,

    /// <summary>Which sexes of a race the town's guards attack on sight (key: RACE string id; value: <see cref="SexMask"/>).</summary>
    AttackRaceSex = 8,

    /// <summary>Who may work a work line, guard line, town role, or custom job (key: work line key; value: <see cref="WorkSexRule"/>).</summary>
    LineSexRule = 9,
}

/// <summary>
/// Sets one of a town's policies (see <see cref="PolicyKind"/>); <paramref name="Key"/> names the race or faction for the fates and is empty otherwise.
/// </summary>
public sealed record SetTownPolicy(int Town, PolicyKind Kind, string Key, byte Value) : SettlerCommand, IPausedCommand;

/// <summary>
/// For testing: counts the town's slaves as enslaved <paramref name="Days"/> days earlier than they were, so freedom after service can be
/// checked without waiting the days out. Local games only (never sent between machines).
/// </summary>
public sealed record AgeTownSlaves(int Town, int Days) : SettlerCommand;
