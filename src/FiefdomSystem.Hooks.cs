using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Asking other mods' decision and crime hooks (<see cref="IFiefdomDecisions"/>, <see cref="IFiefdomCrime"/>). Each method starts from
/// Fiefdom's own answer, lets every registered hook adjust it in order, and keeps the result within bounds. With no hook registered each
/// costs one length check and returns Fiefdom's answer. A hook that throws is left out for the rest of this world and logged once.
/// </summary>
public sealed partial class FiefdomSystem
{
    #region Hook bookkeeping

    /// <summary>
    /// Ids of decision hooks that threw in this world and are left out (not saved: a reload asks them again).
    /// </summary>
    readonly HashSet<string> _brokenDecisions = new(StringComparer.Ordinal);

    /// <summary>
    /// Ids of crime hooks that threw in this world and are left out.
    /// </summary>
    readonly HashSet<string> _brokenCrime = new(StringComparer.Ordinal);

    /// <summary>
    /// Ids of caravan sale handlers that threw in this world and are left out.
    /// </summary>
    readonly HashSet<string> _brokenCaravanSales = new(StringComparer.Ordinal);

    /// <summary>
    /// True while some mod has switched town crime on in this world: a crime hook is registered that has not been switched off here for
    /// throwing.
    /// </summary>
    bool CrimeActive
    {
        get
        {
            var hooks = FiefdomApi.CrimeHooks;
            if (hooks.Length == 0) return false;
            if (_brokenCrime.Count == 0) return true;
            foreach (var (id, _) in hooks)
                if (!_brokenCrime.Contains(id)) return true;
            return false;
        }
    }

    /// <summary>
    /// Leaves a decision hook out after it threw, and logs it once.
    /// </summary>
    void DecisionFailed(string id, string decision, Exception ex)
    {
        if (_brokenDecisions.Add(id)) Log($"decision hook {id} threw in {decision} and is switched off for this world: {ex.Message}");
    }

    /// <summary>
    /// Leaves a crime hook out after it threw, and logs it once.
    /// </summary>
    void CrimeFailed(string id, string question, Exception ex)
    {
        if (_brokenCrime.Add(id)) Log($"crime hook {id} threw in {question} and is switched off for this world: {ex.Message}");
    }

    /// <summary>
    /// Whether the decision hook <paramref name="id"/> is still asked in this world.
    /// </summary>
    bool DecisionOn(string id) => _brokenDecisions.Count == 0 || !_brokenDecisions.Contains(id);

    /// <summary>
    /// Whether the crime hook <paramref name="id"/> is still asked in this world.
    /// </summary>
    bool CrimeOn(string id) => _brokenCrime.Count == 0 || !_brokenCrime.Contains(id);

    #endregion

    #region Decisions

    /// <summary>
    /// A townsperson's wage for a day's work, after the decision hooks and the behavior providers' wage percent.
    /// </summary>
    internal long DecideWage(World world, ulong lid, string townKey, long baseWage)
    {
        if (baseWage <= 0) return baseWage;
        long wage = baseWage;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length > 0 && lid != 0)
        {
            foreach (var (id, hook) in hooks)
            {
                if (!DecisionOn(id)) continue;
                var wageWas = wage;
                try { hook.Wage(world, lid, townKey, baseWage, ref wage); }
                catch (Exception ex) { wage = wageWas; DecisionFailed(id, nameof(IFiefdomDecisions.Wage), ex); }
            }
            wage = Math.Clamp(wage, 1, baseWage * 3);
        }
        if (FiefdomApi.HasBehaviorProviders)
        {
            var ext = ExternalBehaviorOf(world, lid, townKey);
            if (ext.WagePercent != 100) wage = Math.Max(1, wage * ext.WagePercent / 100);
        }
        return wage;
    }

    /// <summary>
    /// How many unpaid days a townsperson keeps working and how many until they leave, after the decision hooks and the behavior providers'
    /// patience days.
    /// </summary>
    internal (int StopAfter, int LeaveAfter) DecideUnpaidPatience(World? world, ulong lid, string townKey)
    {
        int stop = 1, leave = TownBaseUnpaidLeaveDays(lid, townKey);
        var hooks = FiefdomApi.DecisionHooks;
        if (world is not null && hooks.Length > 0 && lid != 0)
        {
            foreach (var (id, hook) in hooks)
            {
                if (!DecisionOn(id)) continue;
                var stopWas = stop;
                var leaveWas = leave;
                try { hook.UnpaidPatience(world, lid, townKey, ref stop, ref leave); }
                catch (Exception ex) { stop = stopWas; leave = leaveWas; DecisionFailed(id, nameof(IFiefdomDecisions.UnpaidPatience), ex); }
            }
            stop = Math.Max(1, stop);
            leave = Math.Max(1, leave);
        }
        if (world is not null && leave < int.MaxValue && FiefdomApi.HasBehaviorProviders)
        {
            var ext = ExternalBehaviorOf(world, lid, townKey);
            if (ext.UnpaidPatienceDaysDelta != 0) leave = Math.Max(1, leave + ext.UnpaidPatienceDaysDelta);
        }
        return (stop, leave);
    }

    /// <summary>
    /// How many game hours a resident goes starving before leaving.
    /// </summary>
    double DecideHungerPatience(World world, ulong lid, string townKey, double hours)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return hours;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var hoursWas = hours;
            try { hook.HungerPatience(world, lid, townKey, ref hours); }
            catch (Exception ex) { hours = hoursWas; DecisionFailed(id, nameof(IFiefdomDecisions.HungerPatience), ex); }
        }
        return double.IsFinite(hours) ? Math.Max(1.0, hours) : 1.0;
    }

    /// <summary>
    /// Whether a worker is at their post at <paramref name="hours"/> (game hours since the start).
    /// </summary>
    bool DecideOnDuty(World world, ulong lid, string townKey, Shift shift, double hours)
    {
        bool on = OnShift(shift, hours);
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || lid == 0) return on;
        double hourOfDay = hours % 24;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var onWas = on;
            try { hook.OnDuty(world, lid, townKey, shift, hourOfDay, ref on); }
            catch (Exception ex) { on = onWas; DecisionFailed(id, nameof(IFiefdomDecisions.OnDuty), ex); }
        }
        return on;
    }

    /// <summary>
    /// Which other posts a worker covers after their own.
    /// </summary>
    CoverScope DecideCover(World world, ulong lid, string townKey)
    {
        var scope = CoverScope.SameKind;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || lid == 0) return scope;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var scopeWas = scope;
            try { hook.Cover(world, lid, townKey, ref scope); }
            catch (Exception ex) { scope = scopeWas; DecisionFailed(id, nameof(IFiefdomDecisions.Cover), ex); }
        }
        return scope is CoverScope.OwnPostOnly or CoverScope.SameKind or CoverScope.AnyMachine ? scope : CoverScope.SameKind;
    }

    /// <summary>
    /// The steward's verdict on a settler group, starting from <paramref name="verdict"/> (the personality's).
    /// </summary>
    Verdict DecideSettlerVerdict(World world, string townKey, ulong stewardLid, Applicants group, Verdict verdict)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return verdict;
        var start = verdict;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var verdictWas = verdict;
            try { hook.SettlerVerdict(world, townKey, stewardLid, group, ref verdict); }
            catch (Exception ex) { verdict = verdictWas; DecisionFailed(id, nameof(IFiefdomDecisions.SettlerVerdict), ex); }
        }
        verdict ??= start;
        if (verdict.Admit && group.HardRefusal is { } refusal) verdict = new Verdict(false, refusal, verdict.Says);
        if (!verdict.Admit || verdict.Bribe < 0) verdict = verdict with { Bribe = 0 };
        else if (verdict.Bribe > group.Purse) verdict = verdict with { Bribe = Math.Max(0, group.Purse) };
        return verdict;
    }

    /// <summary>
    /// The steward's sentence on a prisoner, starting from <paramref name="ruling"/> (the personality's).
    /// </summary>
    Ruling DecidePrisonerSentence(World world, string townKey, ulong stewardLid, ulong prisonerLid, bool enemy, long purse, Ruling ruling)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return ruling;
        var start = ruling;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var rulingWas = ruling;
            try { hook.PrisonerSentence(world, townKey, stewardLid, prisonerLid, enemy, ref ruling); }
            catch (Exception ex) { ruling = rulingWas; DecisionFailed(id, nameof(IFiefdomDecisions.PrisonerSentence), ex); }
        }
        ruling ??= start;
        if (ruling.Sentence == Sentence.None) ruling = start;
        if (ruling.Bribe < 0) ruling = ruling with { Bribe = 0 };
        else if (ruling.Bribe > purse) ruling = ruling with { Bribe = Math.Max(0, purse) };
        return ruling;
    }

    /// <summary>
    /// Whether the steward fills open posts from where they stand.
    /// </summary>
    bool DecideStewardFillsFromAfar(World world, string townKey, ulong stewardLid)
    {
        bool fromAfar = false;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return fromAfar;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var fromAfarWas = fromAfar;
            try { hook.StewardFillsPostsFromAfar(world, townKey, stewardLid, ref fromAfar); }
            catch (Exception ex) { fromAfar = fromAfarWas; DecisionFailed(id, nameof(IFiefdomDecisions.StewardFillsPostsFromAfar), ex); }
        }
        return fromAfar;
    }

    /// <summary>
    /// The town's pull after the decision hooks.
    /// </summary>
    int DecideTownPull(World world, string townKey, int pull)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return pull;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var pullWas = pull;
            try { hook.TownPull(world, townKey, ref pull); }
            catch (Exception ex) { pull = pullWas; DecisionFailed(id, nameof(IFiefdomDecisions.TownPull), ex); }
        }
        return Math.Clamp(pull, 0, 100);
    }

    /// <summary>
    /// The named parts other mods add to the town's pull (each amount kept between -100 and 100); empty without decision hooks.
    /// </summary>
    List<TownPullPart> DecideTownPullParts(World world, string townKey)
    {
        var parts = new List<TownPullPart>();
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return parts;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var partsWas = parts.ToArray();
            try { hook.TownPullParts(world, townKey, parts); }
            catch (Exception ex)
            {
                parts.Clear();
                parts.AddRange(partsWas);
                DecisionFailed(id, nameof(IFiefdomDecisions.TownPullParts), ex);
            }
        }
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            var p = parts[i];
            if (p.Amount == 0) parts.RemoveAt(i);
            else parts[i] = p with { Label = string.IsNullOrWhiteSpace(p.Label) ? "from other mods" : p.Label.Trim(), Amount = Math.Clamp(p.Amount, -100, 100) };
        }
        return parts;
    }

    /// <summary>
    /// A resident's greeting after the decision hooks ("" keeps them quiet).
    /// </summary>
    string DecideGreeting(World world, ulong lid, string townKey, string line)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return line;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var lineWas = line;
            try { hook.Greeting(world, lid, townKey, ref line); }
            catch (Exception ex) { line = lineWas; DecisionFailed(id, nameof(IFiefdomDecisions.Greeting), ex); }
            line ??= "";
        }
        return line.Length > 200 ? line[..200] : line;
    }

    /// <summary>
    /// The wait until the next settler group, in percent of Fiefdom's.
    /// </summary>
    int DecideSettlerWait(World world, string townKey)
    {
        int percent = 100;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return percent;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var percentWas = percent;
            try { hook.SettlerWait(world, townKey, ref percent); }
            catch (Exception ex) { percent = percentWas; DecisionFailed(id, nameof(IFiefdomDecisions.SettlerWait), ex); }
        }
        return Math.Clamp(percent, 10, 1000);
    }

    /// <summary>
    /// How far out the town watches for raiders.
    /// </summary>
    float DecideWatchRange(World world, string townKey, float townRadius, float range)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return range;
        float plain = range;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var rangeWas = range;
            try { hook.WatchRange(world, townKey, ref range); }
            catch (Exception ex) { range = rangeWas; DecisionFailed(id, nameof(IFiefdomDecisions.WatchRange), ex); }
        }
        return float.IsFinite(range) ? Math.Clamp(range, townRadius, plain * 4) : plain;
    }

    /// <summary>
    /// One townsperson's answer to a muster.
    /// </summary>
    MusterAnswer DecideMuster(World world, ulong lid, string townKey, bool isGuard)
    {
        var answer = isGuard ? MusterAnswer.Join : MusterAnswer.Stay;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || lid == 0) return answer;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var answerWas = answer;
            try { hook.Muster(world, lid, townKey, isGuard, ref answer); }
            catch (Exception ex) { answer = answerWas; DecisionFailed(id, nameof(IFiefdomDecisions.Muster), ex); }
        }
        return answer is MusterAnswer.Stay or MusterAnswer.Join or MusterAnswer.Shelter or MusterAnswer.SleepThrough ? answer : MusterAnswer.Stay;
    }

    /// <summary>
    /// How far a hunting guard chases before turning back.
    /// </summary>
    float DecideChaseRange(World world, ulong lid, string townKey, float townRadius, float range)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || lid == 0) return range;
        float plain = range;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var rangeWas = range;
            try { hook.ChaseRange(world, lid, townKey, ref range); }
            catch (Exception ex) { range = rangeWas; DecisionFailed(id, nameof(IFiefdomDecisions.ChaseRange), ex); }
        }
        return float.IsFinite(range) ? Math.Clamp(range, townRadius, plain * 4) : plain;
    }

    /// <summary>
    /// Whether a road patrol turns home after losses.
    /// </summary>
    bool DecidePatrolTurnsHome(World world, string townKey, ulong leaderLid, int downed, int members)
    {
        bool turn = false;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return turn;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var turnWas = turn;
            try { hook.PatrolTurnsHome(world, townKey, leaderLid, downed, members, ref turn); }
            catch (Exception ex) { turn = turnWas; DecisionFailed(id, nameof(IFiefdomDecisions.PatrolTurnsHome), ex); }
        }
        return turn;
    }

    /// <summary>
    /// The hunger below which the jailor feeds a prisoner or a town slave.
    /// </summary>
    float DecidePrisonerCare(World world, string townKey, ulong jailorLid, ulong prisonerLid, float feedBelow)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return feedBelow;
        float plain = feedBelow;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var feedBelowWas = feedBelow;
            try { hook.PrisonerCare(world, townKey, jailorLid, prisonerLid, ref feedBelow); }
            catch (Exception ex) { feedBelow = feedBelowWas; DecisionFailed(id, nameof(IFiefdomDecisions.PrisonerCare), ex); }
        }
        return float.IsFinite(feedBelow) ? Math.Clamp(feedBelow, 0f, 300f) : plain;
    }

    /// <summary>
    /// The player's cut of a merchant's sale, and how many extra items the visitor buys.
    /// </summary>
    (long Cut, int Extra) DecideSaleSplit(World world, string townKey, ulong merchantLid, long price, long cut)
    {
        int extra = 0;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || merchantLid == 0) return (cut, extra);
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var cutWas = cut;
            var extraWas = extra;
            try { hook.SaleSplit(world, townKey, merchantLid, price, ref cut, ref extra); }
            catch (Exception ex) { cut = cutWas; extra = extraWas; DecisionFailed(id, nameof(IFiefdomDecisions.SaleSplit), ex); }
        }
        return (Math.Clamp(cut, 0, Math.Max(0, price)), Math.Clamp(extra, 0, 5));
    }

    /// <summary>
    /// The percent of the usual price a merchant pays for town surplus.
    /// </summary>
    int DecideSurplusPrice(World world, string townKey, ulong merchantLid, int percent)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || merchantLid == 0) return percent;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var percentWas = percent;
            try { hook.SurplusPrice(world, townKey, merchantLid, ref percent); }
            catch (Exception ex) { percent = percentWas; DecisionFailed(id, nameof(IFiefdomDecisions.SurplusPrice), ex); }
        }
        return Math.Clamp(percent, 1, 100);
    }

    /// <summary>
    /// Whether a ready caravan may set out.
    /// </summary>
    bool DecideCaravanMayLeave(World world, string townKey, int caravanNumber, ulong traderLid, int guards)
    {
        bool may = true;
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0) return may;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var mayWas = may;
            try { hook.CaravanMayLeave(world, townKey, caravanNumber, traderLid, guards, ref may); }
            catch (Exception ex) { may = mayWas; DecisionFailed(id, nameof(IFiefdomDecisions.CaravanMayLeave), ex); }
        }
        return may;
    }

    /// <summary>
    /// What a returning caravan's trader hands over.
    /// </summary>
    long DecideCaravanProceeds(World world, string townKey, ulong traderLid, long proceeds)
    {
        var hooks = FiefdomApi.DecisionHooks;
        if (hooks.Length == 0 || traderLid == 0) return proceeds;
        foreach (var (id, hook) in hooks)
        {
            if (!DecisionOn(id)) continue;
            var proceedsWas = proceeds;
            try { hook.CaravanProceeds(world, townKey, traderLid, ref proceeds); }
            catch (Exception ex) { proceeds = proceedsWas; DecisionFailed(id, nameof(IFiefdomDecisions.CaravanProceeds), ex); }
        }
        return Math.Max(0, proceeds);
    }

    internal const long MaxCaravanStackPrice = 1_000_000_000_000L;

    /// <summary>
    /// What one stack a caravan trader sells makes, after the registered sale handlers have seen it.
    /// </summary>
    internal long AskCaravanSale(World world, string townKey, string destinationId, string itemRecord, int units, long price) =>
        AskCaravanSaleCore(world, townKey, destinationId, itemRecord, units, price, _brokenCaravanSales);

    internal static long AskCaravanSaleCore(World world, string townKey, string destinationId, string itemRecord, int units, long price,
        HashSet<string> broken)
    {
        var handlers = FiefdomApi.CaravanSaleHandlers;
        if (handlers.Length == 0 || units <= 0) return price;
        foreach (var (id, handler) in handlers)
        {
            if (broken.Contains(id)) continue;
            try { price = Math.Clamp(handler(world, townKey, destinationId, itemRecord, units, price), 0L, MaxCaravanStackPrice); }
            catch (Exception ex)
            {
                broken.Add(id);
                Log($"caravan sale handler {id} threw and is switched off for this world: {ex.Message}");
            }
        }
        return Math.Clamp(price, 0L, MaxCaravanStackPrice);
    }

    #endregion

    #region Crime questions

    /// <summary>
    /// The chance in thousandths that a resident commits <paramref name="kind"/> now.
    /// </summary>
    int AskCrimeChance(World world, ulong lid, string townKey, CrimeKind kind)
    {
        int chance = 0;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var chanceWas = chance;
            try { hook.CrimeChance(world, lid, townKey, kind, ref chance); }
            catch (Exception ex) { chance = chanceWas; CrimeFailed(id, nameof(IFiefdomCrime.CrimeChance), ex); }
        }
        return Math.Clamp(chance, 0, 1000);
    }

    /// <summary>
    /// The chance in thousandths that a townsperson in range notices a crime, starting from Fiefdom's plain answer.
    /// </summary>
    int AskNotice(World world, ulong watcher, ulong culprit, string townKey, CrimeKind kind, int chance)
    {
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var chanceWas = chance;
            try { hook.Notice(world, watcher, culprit, townKey, kind, ref chance); }
            catch (Exception ex) { chance = chanceWas; CrimeFailed(id, nameof(IFiefdomCrime.Notice), ex); }
        }
        return Math.Clamp(chance, 0, 1000);
    }

    /// <summary>
    /// What a townsperson who noticed a crime does about it.
    /// </summary>
    CrimeWitnessResponse AskRespond(World world, ulong witness, ulong culprit, string townKey, CrimeKind kind)
    {
        var response = CrimeWitnessResponse.Report;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var responseWas = response;
            try { hook.Respond(world, witness, culprit, townKey, kind, ref response); }
            catch (Exception ex) { response = responseWas; CrimeFailed(id, nameof(IFiefdomCrime.Respond), ex); }
        }
        return response is CrimeWitnessResponse.Ignore or CrimeWitnessResponse.Report or CrimeWitnessResponse.TakeHushMoney
            ? response : CrimeWitnessResponse.Report;
    }

    /// <summary>
    /// Whether the steward audits the books today.
    /// </summary>
    bool AskAudit(World world, string townKey, ulong stewardLid)
    {
        bool audits = false;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var auditsWas = audits;
            try { hook.Audit(world, townKey, stewardLid, ref audits); }
            catch (Exception ex) { audits = auditsWas; CrimeFailed(id, nameof(IFiefdomCrime.Audit), ex); }
        }
        return audits;
    }

    /// <summary>
    /// Whom a caught culprit names, or 0.
    /// </summary>
    ulong AskInforms(World world, ulong culprit, string townKey)
    {
        ulong named = 0;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var namedWas = named;
            try { hook.Informs(world, culprit, townKey, ref named); }
            catch (Exception ex) { named = namedWas; CrimeFailed(id, nameof(IFiefdomCrime.Informs), ex); }
        }
        return named;
    }

    /// <summary>
    /// The chance in thousandths that a resident falsely accuses someone at this crime check.
    /// </summary>
    int AskFalseAccusation(World world, ulong lid, string townKey)
    {
        int chance = 0;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var chanceWas = chance;
            try { hook.FalseAccusation(world, lid, townKey, ref chance); }
            catch (Exception ex) { chance = chanceWas; CrimeFailed(id, nameof(IFiefdomCrime.FalseAccusation), ex); }
        }
        return Math.Clamp(chance, 0, 1000);
    }

    /// <summary>
    /// How the steward deals with a caught resident, and whether they take a bribe to drop it.
    /// </summary>
    (CrimeAction Action, bool Bribe) AskStewardRuling(World world, string townKey, ulong stewardLid, ulong culprit, CrimeKind kind)
    {
        var action = kind is CrimeKind.AidingEscape or CrimeKind.Bribery ? CrimeAction.Arrest : CrimeAction.Fine;
        var plain = action;
        bool bribe = false;
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var actionWas = action;
            var bribeWas = bribe;
            try { hook.StewardRuling(world, townKey, stewardLid, culprit, kind, ref action, ref bribe); }
            catch (Exception ex) { action = actionWas; bribe = bribeWas; CrimeFailed(id, nameof(IFiefdomCrime.StewardRuling), ex); }
        }
        return (Enum.IsDefined(action) ? action : plain, bribe);
    }

    /// <summary>
    /// The fine a caught resident pays, starting from Fiefdom's plain amount.
    /// </summary>
    long AskFine(World world, ulong culprit, string townKey, CrimeKind kind, long amount)
    {
        foreach (var (id, hook) in FiefdomApi.CrimeHooks)
        {
            if (!CrimeOn(id)) continue;
            var amountWas = amount;
            try { hook.Fine(world, culprit, townKey, kind, ref amount); }
            catch (Exception ex) { amount = amountWas; CrimeFailed(id, nameof(IFiefdomCrime.Fine), ex); }
        }
        return Math.Max(50, amount);
    }

    #endregion
}
