using System.Collections;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// A job another code mod offers on its buildings for people or animals to take (the game's job offers, <c>ModContext.AddJobOffer</c>): its job
/// type, the building records it is offered on, the caption the building's menu shows, and who may take it.
/// </summary>
public sealed record OfferedJob(int Type, IReadOnlySet<string> Buildings, string Caption, bool ForPeople = true, bool ForAnimals = false);

/// <summary>
/// The jobs code mods offer to people and animals, read once from the game's list. Found by reflection, so Fiefdom still loads on a game without
/// job offers; there the list is empty.
/// </summary>
static class JobOffers
{
    /// <summary>
    /// The game's flags for offer takers (<c>ModJobTakers.People</c> = 1, <c>ModJobTakers.Animals</c> = 2).
    /// </summary>
    const int People = 1;
    const int Animals = 2;

    /// <summary>
    /// The player system, whose extensions hold the game's offers (<see cref="Bind"/>).
    /// </summary>
    static PlayerSystem? s_player;

    /// <summary>
    /// The people offers, once read; null until then.
    /// </summary>
    static IReadOnlyList<OfferedJob>? s_offers;

    /// <summary>
    /// The animal-only (or animal-capable) offers, once read.
    /// </summary>
    static IReadOnlyList<OfferedJob>? s_animalOffers;

    /// <summary>
    /// All offers by job type.
    /// </summary>
    static Dictionary<int, OfferedJob> s_byType = [];

    /// <summary>
    /// The building records any people offer names.
    /// </summary>
    static HashSet<string> s_buildings = new(StringComparer.Ordinal);

    static void EnsureLoaded()
    {
        if (s_offers is not null) return;

        var all = Read();
        var people = all.Where(o => o.ForPeople).ToList();
        var animals = all.Where(o => o.ForAnimals).ToList();
        s_byType = all.ToDictionary(o => o.Type);
        s_buildings = new HashSet<string>(people.SelectMany(o => o.Buildings), StringComparer.Ordinal);
        s_offers = people;
        s_animalOffers = animals;
        foreach (var offer in people) FiefdomSystem.Context?.Log($"other mods' work: \"{offer.Caption}\" (job {offer.Type}) on {offer.Buildings.Count} building kind(s)");
        foreach (var offer in animals) FiefdomSystem.Context?.Log($"other mods' animal work: \"{offer.Caption}\" (job {offer.Type}) on {offer.Buildings.Count} building kind(s)");
    }

    /// <summary>
    /// The offers for people, in the order the mods registered them.
    /// </summary>
    public static IReadOnlyList<OfferedJob> All()
    {
        EnsureLoaded();
        return s_offers!;
    }

    /// <summary>
    /// The offers for animals, in the order the mods registered them.
    /// </summary>
    public static IReadOnlyList<OfferedJob> AllAnimals()
    {
        EnsureLoaded();
        return s_animalOffers!;
    }

    /// <summary>
    /// Points the reader at a new world's player system; the offers are read again on the next call.
    /// </summary>
    public static void Bind(PlayerSystem? player)
    {
        s_player = player;
        s_offers = null;
        s_animalOffers = null;
    }

    /// <summary>
    /// The offer of job type <paramref name="type"/>, if any mod offers it.
    /// </summary>
    public static OfferedJob? Of(int type)
    {
        EnsureLoaded();
        return s_byType.GetValueOrDefault(type);
    }

    /// <summary>
    /// Whether some people offer names building record <paramref name="record"/>.
    /// </summary>
    public static bool OnAny(string record)
    {
        EnsureLoaded();
        return s_buildings.Contains(record);
    }

    /// <summary>
    /// Reads the game's offers through the player system's extensions; empty on a game without them.
    /// </summary>
    static List<OfferedJob> Read()
    {
        var offers = new List<OfferedJob>();
        object? extensions = s_player?.GetType().GetProperty("Extensions")?.GetValue(s_player);
        if (extensions?.GetType().GetProperty("JobOffers")?.GetValue(extensions) is not IEnumerable list)
        {
            FiefdomSystem.Context?.Log("this game has no job offers: other mods' work does not show in the Work tab");
            return offers;
        }

        foreach (object? offer in list)
            if (offer is not null && Convert(offer) is { } read) offers.Add(read);

        return offers;
    }

    /// <summary>
    /// One of the game's offers as Fiefdom's, or null when neither people nor animals can take it.
    /// </summary>
    static OfferedJob? Convert(object offer)
    {
        var type = offer.GetType();
        int takers = System.Convert.ToInt32(type.GetProperty("Takers")?.GetValue(offer) ?? 0);
        bool forPeople = (takers & People) != 0;
        bool forAnimals = (takers & Animals) != 0;
        if (!forPeople && !forAnimals) return null;

        int job = System.Convert.ToInt32(type.GetProperty("Type")?.GetValue(offer) ?? 0);
        var buildings = type.GetProperty("Buildings")?.GetValue(offer) as IEnumerable<string> ?? [];
        string caption = type.GetProperty("Caption")?.GetValue(offer) as string ?? "";
        return new OfferedJob(job, new HashSet<string>(buildings, StringComparer.Ordinal), caption, forPeople, forAnimals);
    }
}
