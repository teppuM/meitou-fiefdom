using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// What a townsperson does when the guard captain musters the town against a raid.
/// </summary>
public enum MusterAnswer : byte
{
    /// <summary>Carries on as before (Fiefdom's answer for residents who are not guards).</summary>
    Stay = 0,

    /// <summary>Goes to the rally point with the guards (Fiefdom's answer for guards).</summary>
    Join = 1,

    /// <summary>Goes home and stays indoors.</summary>
    Shelter = 2,

    /// <summary>Stays asleep in bed (only for someone in bed; otherwise treated as <see cref="Stay"/>).</summary>
    SleepThrough = 3,
}

/// <summary>
/// Which other work posts a worker covers while on shift, after their own.
/// </summary>
public enum CoverScope : byte
{
    /// <summary>Only their own post.</summary>
    OwnPostOnly = 0,

    /// <summary>Posts of the same kind: any farm for a farmer, else the same machine type (Fiefdom's answer).</summary>
    SameKind = 1,

    /// <summary>Posts of the same kind, then any open machine in town.</summary>
    AnyMachine = 2,
}

/// <summary>
/// One named part of a town's pull (<see cref="IFiefdomDecisions.TownPullParts"/>): its label for the window and how much it adds (negative: takes
/// away).
/// </summary>
public readonly record struct TownPullPart(string Label, int Amount);

/// <summary>
/// Decisions Fiefdom makes about its towns that other code mods may adjust. Each method receives Fiefdom's own answer (or the answer
/// adjusted by mods registered before this one) through a <c>ref</c> parameter and may change it; leaving it alone keeps it. Every method
/// has an empty default, so a mod implements only the decisions it cares about.
/// <para>
/// Every call is made on the simulation thread and must give the same answer for the same world state: no clock time, no randomness not
/// drawn from the world's seed, no reading of the interface. Mods are asked in the ordinal order of their registered ids. A mod that throws
/// is switched off for the rest of that world and logged once. Fiefdom keeps every final answer within sane bounds. How often each method is
/// asked is given in its notes; the ones asked per worker every few seconds must allocate nothing.
/// </para>
/// <para>
/// Some decisions are also asked while Fiefdom builds what its window shows (the town's pull, for one); <see cref="FiefdomApi.AskingForDisplay"/>
/// is then true. Answer the same way, but never change anything in the game because of a question: a mod that keeps its own records of what
/// its answers did should do that only while <see cref="FiefdomApi.AskingForDisplay"/> is false.
/// </para>
/// </summary>
public interface IFiefdomDecisions
{
    /// <summary>
    /// The wage a townsperson is paid for a day's work (a post's shifts, or a role's day), before any fine is docked. Asked once per paid
    /// townsperson per day. Kept between 1 and three times <paramref name="baseWage"/> when the base is above 0; a base of 0 is never asked.
    /// </summary>
    void Wage(World world, ulong lastingId, string townKey, long baseWage, ref long wage) { }

    /// <summary>
    /// How many unpaid days a townsperson keeps working (<paramref name="stopAfterDays"/>: they stop once their unpaid days reach it;
    /// Fiefdom's answer 1) and how many until they leave town (<paramref name="leaveAfterDays"/>; Fiefdom's answer 3; <see cref="int.MaxValue"/>
    /// for never). Asked for townspeople with unpaid days: once a day when wages are paid, and each time their work is checked. Both are kept
    /// at 1 or more.
    /// </summary>
    void UnpaidPatience(World world, ulong lastingId, string townKey, ref int stopAfterDays, ref int leaveAfterDays) { }

    /// <summary>
    /// How many game hours a resident goes starving before leaving town (Fiefdom's answer: the setting). Asked per starving resident at each
    /// hunger check. Kept at one hour or more.
    /// </summary>
    void HungerPatience(World world, ulong lastingId, string townKey, ref double hours) { }

    /// <summary>
    /// Whether a worker is at their post right now, given their <paramref name="shift"/> and the hour of the day (0 to 24). Fiefdom's answer is
    /// the shift's hours (<see cref="FiefdomApi.DayShiftStarts"/>, <see cref="FiefdomApi.NightShiftStarts"/>). Asked per worker each time posts
    /// are checked (every few seconds): the most frequent decision, so answer without building lists or text.
    /// </summary>
    void OnDuty(World world, ulong lastingId, string townKey, Shift shift, double hourOfDay, ref bool onDuty) { }

    /// <summary>
    /// Which other posts a worker covers on shift after their own. Asked per worker each time posts are checked, so answer cheaply.
    /// </summary>
    void Cover(World world, ulong lastingId, string townKey, ref CoverScope scope) { }

    /// <summary>
    /// The steward's verdict on a group of settlers waiting at the town: whether they move in, the reason the news gives, what the steward says
    /// aloud, and any bribe taken from the group (paid from the group's money; while town crime is on, a bribe is itself a crime that may be
    /// found out). Fiefdom's answer comes from the steward's personality. Asked once per group the steward meets. The hard rules (homes, beds,
    /// the town's cap) still apply: a verdict letting in a group they forbid is turned into a refusal.
    /// </summary>
    void SettlerVerdict(World world, string townKey, ulong stewardLastingId, Applicants group, ref Verdict verdict) { }

    /// <summary>
    /// The steward's sentence on a prisoner with none set (Fiefdom's answer comes from the steward's personality). <paramref name="enemy"/> is
    /// whether the prisoner's faction is hostile to the player. A bribe is paid from the prisoner's people's money and, while town crime is
    /// on, is itself a crime that may be found out. Asked once per unsentenced prisoner the steward visits.
    /// </summary>
    void PrisonerSentence(World world, string townKey, ulong stewardLastingId, ulong prisonerLastingId, bool enemy, ref Ruling ruling) { }

    /// <summary>
    /// Whether the steward fills an open post from wherever they stand, rather than walking over to the idle townsperson first (Fiefdom's
    /// answer: false). Asked each time the steward takes up that duty.
    /// </summary>
    void StewardFillsPostsFromAfar(World world, string townKey, ulong stewardLastingId, ref bool fromAfar) { }

    /// <summary>
    /// The town's pull, which sets how often settlers and visitors come (Fiefdom's answer from beds, work, shops and inns). Asked when the pull
    /// is worked out (on the slow step and when the window is built). Kept between 0 and 100. The window's breakdown shows any change as
    /// "from other mods".
    /// </summary>
    void TownPull(World world, string townKey, ref int pull) { }

    /// <summary>
    /// Named parts of the town's pull: add any number of <see cref="TownPullPart"/>s to <paramref name="parts"/> (a part another mod added before
    /// may be changed or removed). Each part's amount (kept between -100 and 100) is added to Fiefdom's pull before <see cref="TownPull"/> is
    /// asked, and the window's breakdown shows each by its label ("+5 a bar in town"). Asked when the pull is worked out (on the slow step and when
    /// the window is built).
    /// </summary>
    void TownPullParts(World world, string townKey, IList<TownPullPart> parts) { }

    /// <summary>
    /// What a resident says when greeting one of the player's own people (Fiefdom's line, picked by their role and the day, or "My wages are
    /// late." and "I could do with a meal."). Set <paramref name="line"/> to change it; empty keeps them quiet. Asked at most once per resident a
    /// day and once per town every twenty seconds.
    /// </summary>
    void Greeting(World world, ulong lastingId, string townKey, ref string line) { }

    /// <summary>
    /// How many game hours until the next settler group, as a fraction of Fiefdom's wait (100 percent: Fiefdom's answer). Asked when the
    /// next arrival is scheduled. Kept between 10 and 1000 percent.
    /// </summary>
    void SettlerWait(World world, string townKey, ref int percent) { }

    /// <summary>
    /// How far from the town's centre the guards and captain watch for raiders, in world units (Fiefdom's answer: the town's radius plus 500).
    /// Asked every two seconds per town while it keeps watch. Kept between the town's radius and four times Fiefdom's answer.
    /// </summary>
    void WatchRange(World world, string townKey, ref float range) { }

    /// <summary>
    /// The answer of one townsperson to a raid muster. <paramref name="isGuard"/> says whether they are one of the town's guards (Fiefdom's answer
    /// for a guard: <see cref="MusterAnswer.Join"/>; for anyone else: <see cref="MusterAnswer.Stay"/>). Asked per townsperson each time the captain
    /// musters (every two seconds while raiders are near).
    /// </summary>
    void Muster(World world, ulong lastingId, string townKey, bool isGuard, ref MusterAnswer answer) { }

    /// <summary>
    /// How far from the town's centre a guard chases a foe before turning back, in world units (Fiefdom's answer: the town's radius plus its
    /// hunting margin). Asked per hunting guard every two seconds. Kept between the town's radius and four times Fiefdom's answer.
    /// </summary>
    void ChaseRange(World world, ulong lastingId, string townKey, ref float range) { }

    /// <summary>
    /// Whether a road patrol turns home early after <paramref name="downed"/> of its <paramref name="members"/> went down (Fiefdom's answer:
    /// false, it carries on). Asked per patrol each time it checks its people while someone is down.
    /// </summary>
    void PatrolTurnsHome(World world, string townKey, ulong leaderLastingId, int downed, int members, ref bool turnHome) { }

    /// <summary>
    /// The hunger level below which the jailor feeds a caged prisoner or one of the town's slaves (Fiefdom's answer: the usual hungry line;
    /// higher feeds them sooner, lower lets them go hungrier). Asked per prisoner and slave each time a jailor looks for someone to feed.
    /// Kept between 0 and 300.
    /// </summary>
    void PrisonerCare(World world, string townKey, ulong jailorLastingId, ulong prisonerLastingId, ref float feedBelowHunger) { }

    /// <summary>
    /// A sale at a town shop counter with a merchant: the player's cut of <paramref name="price"/> (Fiefdom's answer: the cut setting) and how
    /// many extra items the visitor buys at that counter if they can (Fiefdom's answer: 0; only the visitor's first purchase there counts).
    /// Asked per sale. The cut is kept between 0 and the price, the extra items between 0 and 5.
    /// </summary>
    void SaleSplit(World world, string townKey, ulong merchantLastingId, long price, ref long playerCut, ref int extraItems) { }

    /// <summary>
    /// The percent of the usual price a merchant pays for the town's surplus (Fiefdom's answer: the wholesale setting). Asked each time a
    /// merchant checks the town's surplus and per surplus purchase. Kept between 1 and 100.
    /// </summary>
    void SurplusPrice(World world, string townKey, ulong merchantLastingId, ref int percent) { }

    /// <summary>
    /// Whether a caravan may set out now (Fiefdom's answer: true once it is ready). <paramref name="guards"/> is how many caravan guards go with
    /// it. Asked each time a ready caravan would leave.
    /// </summary>
    void CaravanMayLeave(World world, string townKey, int caravanNumber, ulong traderLastingId, int guards, ref bool mayLeave) { }

    /// <summary>
    /// What the player is paid for one batch of a caravan's goods sold at its destination (Fiefdom's answer: everything the batch made; less is
    /// money the sale did not make, more is a better price). Asked once per batch sold, up to 13 times a trip. Kept at 0 or more.
    /// </summary>
    void CaravanProceeds(World world, string townKey, ulong traderLastingId, ref long proceeds) { }
}

/// <summary>
/// What a resident who noticed a town crime does about it.
/// </summary>
public enum CrimeWitnessResponse : byte
{
    /// <summary>Lets it pass and says nothing.</summary>
    Ignore = 0,

    /// <summary>Reports it: the culprit is caught (Fiefdom's answer for guards).</summary>
    Report = 1,

    /// <summary>Keeps quiet for hush money (50 cats from the culprit's purse); reports it when the culprit cannot pay.</summary>
    TakeHushMoney = 2,
}

/// <summary>
/// Questions Fiefdom's town crime system asks. Town crime does nothing until at least one mod registers one of these
/// (<see cref="FiefdomApi.RegisterCrime"/>); then crimes happen, the Town law setting and the Law list appear in the window, and the mod
/// decides who does what by its own rules. Every method receives Fiefdom's plain answer through a <c>ref</c> parameter and may change it;
/// with several mods each sees the answer so far, in the ordinal order of their ids. The same rules as <see cref="IFiefdomDecisions"/>
/// apply: the simulation thread, the same answer for the same state, a mod that throws is switched off for that world.
/// </summary>
public interface IFiefdomCrime
{
    /// <summary>
    /// The chance, in thousandths, that a resident commits <paramref name="kind"/> now (Fiefdom's plain answer: 0, never). Asked for
    /// pilfering per resident at every crime check (every ten seconds) while the town has stock and they are in town, awake and free; for aiding
    /// an escape per guard and jailor at every crime check; for skimming per sale a merchant makes and per caravan return (1000: every time),
    /// and at the steward's audit to find who skimmed. Bribery is not asked here: it happens when a verdict or sentence carries a bribe.
    /// Behavior providers' crime risk percent scales the answer. Kept between 0 and 1000. Each resident commits at most one crime per twelve
    /// game hours.
    /// </summary>
    void CrimeChance(World world, ulong lastingId, string townKey, CrimeKind kind, ref int perThousand) { }

    /// <summary>
    /// The chance, in thousandths, that a townsperson close enough notices a crime. Fiefdom's plain answer for a guard comes from their
    /// Perception (25 percent plus 0.7 a point); for anyone else it is 0. Asked per townsperson in range when a crime happens. Kept between
    /// 0 and 1000.
    /// </summary>
    void Notice(World world, ulong watcherLastingId, ulong culpritLastingId, string townKey, CrimeKind kind, ref int perThousand) { }

    /// <summary>
    /// What a townsperson who noticed a crime does (Fiefdom's plain answer: <see cref="CrimeWitnessResponse.Report"/>). Asked once per noticing
    /// townsperson.
    /// </summary>
    void Respond(World world, ulong witnessLastingId, ulong culpritLastingId, string townKey, CrimeKind kind, ref CrimeWitnessResponse response) { }

    /// <summary>
    /// Whether the steward goes through the books at the daily audit when takings have come up short (Fiefdom's plain answer: false).
    /// </summary>
    void Audit(World world, string townKey, ulong stewardLastingId, ref bool audits) { }

    /// <summary>
    /// Whom a caught culprit names to lighten their own sentence: a resident of the same town with no open case (Fiefdom's plain answer: 0,
    /// nobody). The named resident gets no case of their own; the town hears of it. Asked once per caught culprit.
    /// </summary>
    void Informs(World world, ulong culpritLastingId, string townKey, ref ulong namedLastingId) { }

    /// <summary>
    /// The chance, in thousandths, that a resident falsely accuses someone of stealing at this crime check (Fiefdom's plain answer: 0). Asked
    /// per resident at every crime check, at most once per two game days after an accusation. Kept between 0 and 1000.
    /// </summary>
    void FalseAccusation(World world, ulong lastingId, string townKey, ref int perThousand) { }

    /// <summary>
    /// How the steward deals with a caught resident when the Town law is left to the steward. Fiefdom's plain answer: caging for aiding an
    /// escape or taking a bribe, a fine for anything else, and no bribe. When <paramref name="takesBribe"/> ends true, the steward drops the
    /// charge for 100 cats from the culprit, which is itself a crime that may be found out. For a culprit not yet caged, keeping caged
    /// becomes caging and releasing becomes dismissing.
    /// </summary>
    void StewardRuling(World world, string townKey, ulong stewardLastingId, ulong culpritLastingId, CrimeKind kind, ref CrimeAction action, ref bool takesBribe) { }

    /// <summary>
    /// The fine a caught resident pays (Fiefdom's plain answer: the amount taken plus the base fine). Asked once per fine. Kept at 50 or more.
    /// </summary>
    void Fine(World world, ulong culpritLastingId, string townKey, CrimeKind kind, ref long amount) { }
}

public static partial class FiefdomApi
{
    static volatile (string Id, IFiefdomDecisions Hook)[] s_decisions = [];
    static volatile (string Id, IFiefdomCrime Hook)[] s_crime = [];

    /// <summary>
    /// The hour of the day the day shift starts and the night shift ends.
    /// </summary>
    public const double DayShiftStarts = FiefdomSystem.DayShiftStarts;

    /// <summary>
    /// The hour of the day the night shift starts and the day shift ends.
    /// </summary>
    public const double NightShiftStarts = FiefdomSystem.NightShiftStarts;

    /// <summary>
    /// Registers (or replaces, under the same id) a mod's answers to Fiefdom's decisions. Usually called once when the mod loads.
    /// </summary>
    public static void RegisterDecisions(string hookId, IFiefdomDecisions hook)
    {
        if (string.IsNullOrWhiteSpace(hookId)) throw new ArgumentException("Hook id is required.", nameof(hookId));
        ArgumentNullException.ThrowIfNull(hook);
        lock (s_gate) s_decisions = WithHook(s_decisions, hookId, hook);
    }

    /// <summary>
    /// Removes a mod's answers to Fiefdom's decisions; true when there were some.
    /// </summary>
    public static bool UnregisterDecisions(string hookId)
    {
        lock (s_gate)
        {
            var before = s_decisions;
            s_decisions = WithoutHook(before, hookId);
            return s_decisions.Length != before.Length;
        }
    }

    /// <summary>
    /// Registers (or replaces, under the same id) a mod's answers to the town crime system's questions, which switches town crime on.
    /// </summary>
    public static void RegisterCrime(string hookId, IFiefdomCrime hook)
    {
        if (string.IsNullOrWhiteSpace(hookId)) throw new ArgumentException("Hook id is required.", nameof(hookId));
        ArgumentNullException.ThrowIfNull(hook);
        lock (s_gate) s_crime = WithHook(s_crime, hookId, hook);
    }

    /// <summary>
    /// Removes a mod's answers to the town crime system; true when there were some. Town crime stops once none are left (open cases stay
    /// listed until judged).
    /// </summary>
    public static bool UnregisterCrime(string hookId)
    {
        lock (s_gate)
        {
            var before = s_crime;
            s_crime = WithoutHook(before, hookId);
            return s_crime.Length != before.Length;
        }
    }

    /// <summary>
    /// True while some mod has registered a crime hook. (In a world where every registered crime hook threw and was switched off, Fiefdom
    /// treats crime as off.)
    /// </summary>
    public static bool CrimeActive => s_crime.Length > 0;

    /// <summary>
    /// True while Fiefdom is building what its window shows. A decision or crime hook asked then must not change anything in the game.
    /// </summary>
    public static bool AskingForDisplay { get; internal set; }

    /// <summary>
    /// The registered decision hooks, in the order they are asked (never null; replaced whole on every change, so it is safe to keep while
    /// iterating).
    /// </summary>
    internal static (string Id, IFiefdomDecisions Hook)[] DecisionHooks => s_decisions;

    /// <summary>
    /// The registered crime hooks, in the order they are asked.
    /// </summary>
    internal static (string Id, IFiefdomCrime Hook)[] CrimeHooks => s_crime;

    /// <summary>
    /// A copy of <paramref name="hooks"/> with <paramref name="hook"/> under <paramref name="id"/>, sorted by id.
    /// </summary>
    static (string Id, T Hook)[] WithHook<T>((string Id, T Hook)[] hooks, string id, T hook)
    {
        var list = new List<(string Id, T Hook)>(hooks.Length + 1);
        foreach (var h in hooks) if (!string.Equals(h.Id, id, StringComparison.Ordinal)) list.Add(h);
        list.Add((id, hook));
        list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return [.. list];
    }

    /// <summary>
    /// A copy of <paramref name="hooks"/> without the one under <paramref name="id"/>.
    /// </summary>
    static (string Id, T Hook)[] WithoutHook<T>((string Id, T Hook)[] hooks, string? id)
    {
        if (string.IsNullOrEmpty(id)) return hooks;
        var list = new List<(string Id, T Hook)>(hooks.Length);
        foreach (var h in hooks) if (!string.Equals(h.Id, id, StringComparison.Ordinal)) list.Add(h);
        return list.Count == hooks.Length ? hooks : [.. list];
    }
}
