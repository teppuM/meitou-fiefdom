using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// How a Fiefdom town responds when a resident is caught committing an internal town crime (saved on <see cref="TownState"/> from format 30).
/// </summary>
public enum LawPolicy : byte
{
    /// <summary>Marks the culprit on the Residents -> Law list so the player decides by hand.</summary>
    NotifyOnly = 0,

    /// <summary>Automatically takes restitution plus a fine from their home purse (or docks future wages until paid off).</summary>
    FineAuto = 1,

    /// <summary>Strips their job and evicts them from town.</summary>
    Exile = 2,

    /// <summary>Puts them in a town cage for a timed 24-hour sentence (while letting the player step in to choose another fate).</summary>
    ArrestAndCage = 3,

    /// <summary>Lets the town's steward decide the punishment (as the crime hooks' steward ruling says).</summary>
    StewardDecides = 4,
}

/// <summary>
/// The kinds of town crime residents commit while town crime is on.
/// </summary>
public enum CrimeKind : byte
{
    Pilfering = 1,
    Skimming = 2,
    Bribery = 3,
    AidingEscape = 4,
}

/// <summary>
/// Player or Steward enforcement actions on a caught resident crime record.
/// </summary>
public enum CrimeAction : byte
{
    Dismiss = 0,
    Fine = 1,
    StripPost = 2,
    Exile = 3,
    Arrest = 4,
    Release = 5,
    KeepCaged = 6,
    Enslave = 7,
}

/// <summary>
/// One caught internal crime awaiting a player decision or serving a cage sentence (saved in format 30).
/// </summary>
public sealed class CrimeRecord
{
    public int Serial { get; init; }
    public string Town { get; init; } = "";
    public ulong Culprit { get; init; }
    public string CulpritName { get; set; } = "";
    public CrimeKind Kind { get; init; }
    public long Amount { get; set; }
    public double CaughtAt { get; init; }
    public string Witness { get; set; } = "";
    public bool Caged { get; set; }
    public double ReleaseAt { get; set; } = double.NaN;
    public bool Indefinite { get; set; }
    public string CageId { get; set; } = "";

    public static string KindLabel(CrimeKind kind) => kind switch
    {
        CrimeKind.Pilfering => "pilfering town stock",
        CrimeKind.Skimming => "skimming town takings",
        CrimeKind.Bribery => "bribery",
        CrimeKind.AidingEscape => "aiding a prisoner escape",
        _ => "crime",
    };

    public static string PolicyLabel(LawPolicy policy) => policy switch
    {
        LawPolicy.NotifyOnly => "Notify",
        LawPolicy.FineAuto => "Fine",
        LawPolicy.Exile => "Exile",
        LawPolicy.ArrestAndCage => "Cage",
        LawPolicy.StewardDecides => "Steward",
        _ => "Notify",
    };

    public void Write(BinaryWriter w)
    {
        w.Write(Serial);
        w.Write(Town);
        w.Write(Culprit);
        w.Write(CulpritName);
        w.Write((byte)Kind);
        w.Write(Amount);
        w.Write(CaughtAt);
        w.Write(Witness);
        w.Write(Caged);
        w.Write(ReleaseAt);
        w.Write(Indefinite);
        w.Write(CageId);
    }

    public static CrimeRecord Read(BinaryReader r) => new()
    {
        Serial = r.ReadInt32(),
        Town = r.ReadString(),
        Culprit = r.ReadUInt64(),
        CulpritName = r.ReadString(),
        Kind = (CrimeKind)r.ReadByte(),
        Amount = r.ReadInt64(),
        CaughtAt = r.ReadDouble(),
        Witness = r.ReadString(),
        Caged = r.ReadBoolean(),
        ReleaseAt = r.ReadDouble(),
        Indefinite = r.ReadBoolean(),
        CageId = r.ReadString(),
    };

    public void Hash(ref StateHasher h)
    {
        h.Add(Serial);
        h.Add(Rng.StableHash(Town));
        h.Add(Culprit);
        h.Add((int)Kind);
        h.Add(Amount);
        h.Add(Caged);
        h.Add(Indefinite);
        h.Add(double.IsNaN(ReleaseAt) ? -1.0 : ReleaseAt);
        h.Add(Rng.StableHash(CageId));
    }
}
