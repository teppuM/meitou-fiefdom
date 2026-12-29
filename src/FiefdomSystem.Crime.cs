using System.Numerics;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>Sets a town's Law policy for caught internal resident crimes.</summary>
public sealed record SetLawPolicy(int Town, LawPolicy Policy) : SimCommand, IPausedCommand;

/// <summary>Resolves or updates one caught resident crime record (fine, strip post, exile, arrest, release, keep caged, enslave, dismiss).</summary>
public sealed record ResolveCrime(int Town, int Serial, CrimeAction Action) : SimCommand, IPausedCommand;

/// <summary>Debug command: triggers an internal town crime on <paramref name="Culprit"/> (optionally forcing a witness catch) for testing.</summary>
public sealed record DebugTriggerCrime(int Town, CharacterId Culprit, CrimeKind Kind, bool ForceCatch = true, long Amount = 150) : SimCommand;

public sealed partial class FiefdomSystem
{
    #region Town crime (inert until a mod switches it on)

    /// <summary>Default timed jail sentence in game hours when a caught resident is arrested and caged.</summary>
    const double DefaultResidentSentenceHours = 24.0;

    /// <summary>Base fine added on top of restitution when fining a caught resident.</summary>
    const long BaseCrimeFine = 100;

    /// <summary>Minimum game hours between autonomous internal crime attempts per resident.</summary>
    const double CrimeCooldownHours = 12.0;

    /// <summary>Minimum game hours between false accusations per resident.</summary>
    const double ParanoidCooldownHours = 48.0;

    /// <summary>How often (in ticks) <see cref="StepCrimes"/> runs autonomous crime checks: every 10 seconds.</summary>
    const int CrimeStepEvery = 300;

    /// <summary>Active caught resident crimes awaiting decision or serving a cage sentence, by serial (saved in format 33).</summary>
    readonly SortedDictionary<int, CrimeRecord> _crimes = [];

    /// <summary>Unwitnessed pilfering count per town key (saved in format 33; triggers symptom news every 2 acts).</summary>
    readonly SortedDictionary<string, int> _unwitnessedPilfer = new(StringComparer.Ordinal);

    /// <summary>Unwitnessed skimming count per town key (saved in format 33; triggers symptom news every 2 acts and enables Steward audits).</summary>
    readonly SortedDictionary<string, int> _unwitnessedSkim = new(StringComparer.Ordinal);

    /// <summary>Unwitnessed bribery count per town key (saved in format 33; triggers symptom news every 2 acts).</summary>
    readonly SortedDictionary<string, int> _unwitnessedBribe = new(StringComparer.Ordinal);

    /// <summary>Game hour each resident last attempted an autonomous internal crime (saved in format 33).</summary>
    readonly SortedDictionary<ulong, double> _lastCrimeAt = [];

    /// <summary>Unpaid fine balance owed by a resident, docked from their future wages (saved in format 33).</summary>
    readonly SortedDictionary<ulong, long> _fineOwed = [];

    /// <summary>Game hour each resident last made a false accusation (saved in format 33).</summary>
    readonly SortedDictionary<ulong, double> _lastParanoidAt = [];

    /// <summary>
    /// Handles crime commands; returns true when handled.
    /// </summary>
    bool ApplyCrimeCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetLawPolicy lp:
                if (world.Buildings.FindTown(lp.Town) is not { } pt || !IsFiefdom(world, pt) || KeyOf(pt) is not { } pkey) return true;
                var st = TownOf(pkey);
                if (st.Law != lp.Policy)
                {
                    st.Law = lp.Policy;
                    st.Tell(world.GameHours, $"town law policy: {CrimeRecord.PolicyLabel(lp.Policy)}");
                    Log($"{pt.Name}: law policy set to {lp.Policy}");
                    _dirty = true;
                }
                return true;

            case ResolveCrime rc:
                if (world.Buildings.FindTown(rc.Town) is not { } rt || !IsFiefdom(world, rt) || KeyOf(rt) is not { } rkey) return true;
                if (!_crimes.TryGetValue(rc.Serial, out var rec) || rec.Town != rkey) return true;
                ApplyCrimeAction(world, rt, TownOf(rkey), rec, rc.Action, "you");
                return true;

            case DebugTriggerCrime dbg:
                ApplyDebugTriggerCrime(world, dbg);
                return true;

            case DebugMarkThief or DebugLogCrime:
                return ApplyTestingCrimeCommand(world, command);
        }
        return false;
    }

    void ApplyDebugTriggerCrime(World world, DebugTriggerCrime dbg)
    {
        if (world.Buildings.FindTown(dbg.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var table = world.Characters;
        if (dbg.Culprit.IsNone || !table.TryResolveNext(dbg.Culprit, out int slot) || table.Cold(slot) is not { } cold) return;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
        if (lid == 0 || !_residents.ContainsKey(lid))
        {
            Log($"crime debug: {cold.Name} is not a resident of {town.Name}");
            return;
        }
        EnsureTestingCrime();
        var state = TownOf(key);
        if (dbg.ForceCatch)
        {
            OnCrimeCaught(world, town, state, lid, cold.Name, dbg.Kind, dbg.Amount, "your squad", 0);
        }
        else
        {
            var pos = table.Next[slot].Position;
            ReportOrHideCrime(world, town, state, lid, cold.Name, pos, dbg.Kind, dbg.Amount);
        }
    }

    readonly List<ulong> _crimeResidentScratch = [];
    readonly List<(BuildSite Site, Inventory Stock)> _crimeStockScratch = [];
    readonly List<int> _crimeReleaseScratch = [];

    /// <summary>
    /// Whether <paramref name="culpritId"/> is off cooldown and has no unresolved case of <paramref name="kind"/> already open.
    /// </summary>
    bool CanLogCrime(ulong culpritId, CrimeKind kind, double now)
    {
        if (_lastCrimeAt.TryGetValue(culpritId, out double last) && now - last < CrimeCooldownHours) return false;
        foreach (var rec in _crimes.Values)
            if (rec.Culprit == culpritId && rec.Kind == kind && !rec.Caged) return false;
        return true;
    }

    /// <summary>
    /// Periodic crime step: releases timed resident cage sentences when their clock expires and, while town crime is on, lets residents commit
    /// crimes and make false accusations as the crime hooks' chances say.
    /// </summary>
    void StepCrimes(World world)
    {
        StepTimedSentences(world);
        if (!CrimeActive || world.Tick % CrimeStepEvery != 0) return;

        var table = world.Characters;
        _crimeResidentScratch.Clear();
        foreach (ulong lid in _residents.Keys) _crimeResidentScratch.Add(lid);

        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            _crimeStockScratch.Clear();
            foreach (var box in TownStock(world, town.Number)) _crimeStockScratch.Add(box);

            foreach (ulong lid in _crimeResidentScratch)
            {
                if (!_residents.TryGetValue(lid, out var res) || res.Town != state.Key) continue;
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false } cold || cold.Faction != town.Owner) continue;
                if (cold.InSomething == HeldState.Bed || cold.InCombat) continue;
                var pos = table.Next[slot].Position;
                if (!InTown(world, pos, town)) continue;
                int crimeRiskPct = FiefdomApi.HasBehaviorProviders ? ExternalBehaviorOf(world, lid, state.Key).CrimeRiskPercent : 100;
                if (crimeRiskPct <= 0) continue;

                // 1. Pilfering nearby town stock
                if (_crimeStockScratch.Count > 0 && CanLogCrime(lid, CrimeKind.Pilfering, world.GameHours)
                    && ScaledCrimeChance(AskCrimeChance(world, lid, state.Key, CrimeKind.Pilfering), crimeRiskPct) is > 0 and var pilferChance)
                {
                    ulong roll = Rng.Hash(world.Seed, lid, RollPurpose, (ulong)(world.Tick / CrimeStepEvery) + 7401UL);
                    if (Rng.Int(roll, 1000) < pilferChance && TryPilferTownStock(world, town, state, lid, slot, cold, pos, _crimeStockScratch))
                        _lastCrimeAt[lid] = world.GameHours;
                }

                // 2. A guard or jailor letting a prisoner out for a bribe
                if ((IsGuardOrCustomGuard(lid) || _jailors.ContainsKey(lid) || HasCustomDuty(lid, CustomDutyKind.Jailor))
                    && (!_lastCrimeAt.TryGetValue(lid, out double lastB) || world.GameHours - lastB >= CrimeCooldownHours * 2)
                    && ScaledCrimeChance(AskCrimeChance(world, lid, state.Key, CrimeKind.AidingEscape), crimeRiskPct) is > 0 and var escapeChance)
                {
                    ulong roll = Rng.Hash(world.Seed, lid, RollPurpose, (ulong)(world.Tick / CrimeStepEvery) + 7402UL);
                    if (Rng.Int(roll, 1000) < escapeChance && TryCorruptAidEscape(world, town, state, lid, slot, cold, pos))
                        _lastCrimeAt[lid] = world.GameHours;
                }

                // 3. A false accusation in town news
                if ((!_lastParanoidAt.TryGetValue(lid, out double lastP) || world.GameHours - lastP >= ParanoidCooldownHours)
                    && AskFalseAccusation(world, lid, state.Key) is > 0 and var accuseChance)
                {
                    ulong roll = Rng.Hash(world.Seed, lid, RollPurpose, (ulong)(world.Tick / CrimeStepEvery) + 7403UL);
                    if (Rng.Int(roll, 1000) < accuseChance)
                    {
                        var innocent = _residents.Where(kv => kv.Key != lid && kv.Value.Town == state.Key && !_lastCrimeAt.ContainsKey(kv.Key)
                            && !_crimes.Values.Any(c => c.Culprit == kv.Key)).ToList();
                        if (innocent.Count > 0)
                        {
                            var pick = innocent[Rng.Int(Rng.Hash(world.Seed, lid, RollPurpose, (ulong)world.Tick), innocent.Count)];
                            _lastParanoidAt[lid] = world.GameHours;
                            state.Tell(world.GameHours, $"{cold.Name} suspects {pick.Value.Name} of stealing from town stock, though nothing is missing");
                            EmitTownEvent(world, FiefdomTownEventKind.ResidentAccused, state.Key, town.Name, actorLastingId: lid, targetLastingId: pick.Key,
                                detail: "stealing from town stock");
                            _dirty = true;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// A crime hook's chance in thousandths, scaled by the behavior providers' crime risk percent.
    /// </summary>
    static int ScaledCrimeChance(int perThousand, int riskPercent) =>
        perThousand <= 0 || riskPercent <= 0 ? 0 : (int)Math.Min(1000L, (long)perThousand * riskPercent / 100);

    /// <summary>
    /// Releases any resident whose timed cage sentence has finished (unless marked KeepCaged indefinitely).
    /// </summary>
    void StepTimedSentences(World world)
    {
        if (_crimes.Count == 0) return;
        _crimeReleaseScratch.Clear();
        foreach (var rec in _crimes.Values)
        {
            if (!rec.Caged || rec.Indefinite || double.IsNaN(rec.ReleaseAt)) continue;
            if (world.GameHours >= rec.ReleaseAt) _crimeReleaseScratch.Add(rec.Serial);
        }
        foreach (int serial in _crimeReleaseScratch)
        {
            if (!_crimes.TryGetValue(serial, out var rec)) continue;
            if (FindTown(world, rec.Town) is not { } town) continue;
            ApplyCrimeAction(world, town, TownOf(rec.Town), rec, CrimeAction.Release, "sentence served");
        }
    }

    /// <summary>
    /// Attempts to pilfer 1 small item from the nearest town-stock box within 220 units into the thief's inventory.
    /// </summary>
    bool TryPilferTownStock(World world, PlayerTown town, TownState state, ulong lid, int slot, CharacterCold cold, Vector3 pos,
        List<(BuildSite Site, Inventory Stock)> stockBoxes)
    {
        if (cold.Inventory is not { } inv) return false;
        BuildSite? nearSite = null;
        Inventory? nearStock = null;
        float bestD2 = 220f * 220f;
        foreach (var (site, stock) in stockBoxes)
        {
            if (stock.Items.Count == 0) continue;
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), new(site.Position.X, site.Position.Z));
            if (d2 < bestD2) { bestD2 = d2; nearSite = site; nearStock = stock; }
        }
        if (nearSite is null || nearStock is null) return false;

        ItemInstance? loot = null;
        foreach (var item in nearStock.Items)
        {
            if (item.Quantity <= 0 || item.LockedOn) continue;
            loot = item;
            break;
        }
        if (loot is null) return false;

        long val = 100;
        if (ItemMoves.Move(nearStock, loot, 1, inv, null) <= 0) return false;
        world.Machines.Touch();
        Log($"{town.Name}: {cold.Name} pilfered 1 {loot.Name} (val {val}) from {nearSite.Id}");
        ReportOrHideCrime(world, town, state, lid, cold.Name, pos, CrimeKind.Pilfering, val);
        return true;
    }

    /// <summary>
    /// Corrupt guard or jailor takes a bribe from an occupied cage prisoner's squad purse (or 150 cats) and lets them slip out.
    /// </summary>
    bool TryCorruptAidEscape(World world, PlayerTown town, TownState state, ulong lid, int slot, CharacterCold cold, Vector3 pos)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } pc || pc.Faction == town.Owner) continue;
            if (CageBuildingOf(world, cageId) is not { } cageSite || cageSite.Owner != town.Owner || TownOf(world, cageSite) != town.Number) continue;
            var cagePos = CagePositionOf(world, cageId, cageSite);
            if (Vector2.DistanceSquared(new(pos.X, pos.Z), new(cagePos.X, cagePos.Z)) > 260f * 260f) continue;

            var prisonerId = table.IdOf(s);
            if (world.Squads.Find(pc.SquadId) is not { Money: >= 50 } psq) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } gsq) continue;
            long bribe = Math.Min(300, psq.Money);
            psq.Money -= bribe;
            gsq.Money += bribe;
            world.Fixtures.Release(world, prisonerId, town.Owner, jailer: true);
            Log($"{town.Name}: corrupt {cold.Name} took {bribe}c to let prisoner {pc.Name} slip out of {cageId}");
            ReportOrHideCrime(world, town, state, lid, cold.Name, pos, CrimeKind.AidingEscape, bribe);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Runs witness checks on an internal crime; either catches the culprit (Stage 2) or records an unnamed symptom (Stage 1).
    /// </summary>
    internal void ReportOrHideCrime(World world, PlayerTown town, TownState state, ulong culpritLid, string culpritName, Vector3 at,
        CrimeKind kind, long amount)
    {
        if (!CrimeActive || IsCityProperty(town)) return;
        if (TryWitnessCrime(world, town, state, culpritLid, at, kind, amount, out string witness, out ulong witnessLid))
        {
            OnCrimeCaught(world, town, state, culpritLid, culpritName, kind, amount, witness, witnessLid);
            return;
        }
        RecordUnwitnessedCrime(world, state, kind);
    }

    /// <summary>
    /// Stage 1: increments unwitnessed crime counters and posts unnamed symptoms in town news.
    /// </summary>
    void RecordUnwitnessedCrime(World world, TownState state, CrimeKind kind)
    {
        switch (kind)
        {
            case CrimeKind.Pilfering:
                int p = _unwitnessedPilfer.GetValueOrDefault(state.Key) + 1;
                _unwitnessedPilfer[state.Key] = p;
                if (p % 2 == 0) state.Tell(world.GameHours, "goods are going missing from town stock");
                break;
            case CrimeKind.Skimming:
                int sk = _unwitnessedSkim.GetValueOrDefault(state.Key) + 1;
                _unwitnessedSkim[state.Key] = sk;
                if (sk % 2 == 0) state.Tell(world.GameHours, "the day's takings are coming up short");
                break;
            case CrimeKind.AidingEscape:
                state.Tell(world.GameHours, "a prisoner slipped their cage without the lock being broken");
                break;
            case CrimeKind.Bribery:
                int b = _unwitnessedBribe.GetValueOrDefault(state.Key) + 1;
                _unwitnessedBribe[state.Key] = b;
                if (b % 2 == 0) state.Tell(world.GameHours, "word is someone took coin to bend the town's rules");
                break;
        }
        _dirty = true;
    }

    /// <summary>
    /// Stage 2: checks whether a player squad member, a guard or a resident nearby catches the crime. Your own people always do; guards and
    /// residents notice as the crime hooks say (guards by their Perception unless a hook says otherwise) and then report it, let it pass, or
    /// keep quiet for hush money.
    /// </summary>
    bool TryWitnessCrime(World world, PlayerTown town, TownState state, ulong culpritLid, Vector3 at, CrimeKind kind, long amount, out string witness,
        out ulong witnessLid)
    {
        witness = "";
        witnessLid = 0;
        var table = world.Characters;

        // 1. Player's own controllable squad member nearby sees it directly.
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false } c || c.Faction != town.Owner) continue;
            if (SquadRegistry.IsAnimal(c) || c.InSomething == HeldState.Bed || world.Squads.Find(c.SquadId) is not { Independent: false }) continue;
            ulong wlid = c.LastingId.IsNone ? 0 : c.LastingId.Value;
            if (wlid == culpritLid || _residents.ContainsKey(wlid)) continue;
            if (Vector2.DistanceSquared(new(at.X, at.Z), new(table.Next[s].Position.X, table.Next[s].Position.Z)) <= 260f * 260f)
            {
                witness = "your squad";
                witnessLid = wlid;
                return true;
            }
        }

        // 2. Town guards nearby, then 3. other residents nearby.
        for (int pass = 0; pass < 2; pass++)
        {
            bool guards = pass == 0;
            float range = guards ? 300f : 220f;
            foreach (var (wlid, res) in _residents)
            {
                if (wlid == culpritLid || res.Town != state.Key || IsGuardOrCustomGuard(wlid) != guards) continue;
                var wid = world.LastingIds.Find(new LastingId(wlid));
                if (wid.IsNone || !table.TryResolveNext(wid, out int ws) || !table.Next[ws].Alive) continue;
                if (table.Cold(ws) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false } wc) continue;
                if (wc.InSomething == HeldState.Bed) continue;
                if (Vector2.DistanceSquared(new(at.X, at.Z), new(table.Next[ws].Position.X, table.Next[ws].Position.Z)) > range * range) continue;

                int plain = 0;
                if (guards)
                {
                    float perc = wc.Stats is not null ? wc.Stats[StatsEnumerated.Perception] : 0f;
                    plain = (int)(Math.Clamp(0.25f + Math.Clamp(perc, 0f, 100f) * 0.007f, 0.05f, 0.98f) * 1000f);
                }
                int chance = AskNotice(world, wlid, culpritLid, state.Key, kind, plain);
                if (chance <= 0) continue;
                ulong roll = Rng.Hash(world.Seed, wlid ^ culpritLid, RollPurpose, (ulong)world.Tick + 7410UL);
                if (Rng.Int(roll, 1000) >= chance) continue;

                switch (AskRespond(world, wlid, culpritLid, state.Key, kind))
                {
                    case CrimeWitnessResponse.Ignore:
                        continue;
                    case CrimeWitnessResponse.TakeHushMoney when PayHushBribe(world, culpritLid, wlid, 50):
                        continue;
                }
                witness = guards ? $"Guard {wc.Name}" : wc.Name;
                witnessLid = wlid;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Moves hush money from <paramref name="payerLid"/>'s purse to <paramref name="receiverLid"/>'s; true when it was paid.
    /// </summary>
    bool PayHushBribe(World world, ulong payerLid, ulong receiverLid, long amount)
    {
        var pId = world.LastingIds.Find(new LastingId(payerLid));
        var rId = world.LastingIds.Find(new LastingId(receiverLid));
        if (pId.IsNone || rId.IsNone) return false;
        if (!world.Characters.TryResolveNext(pId, out int ps) || world.Characters.Cold(ps) is not { } pc) return false;
        if (!world.Characters.TryResolveNext(rId, out int rs) || world.Characters.Cold(rs) is not { } rc) return false;
        if (world.Squads.Find(pc.SquadId) is not { OwnPurse: true, Money: >= 25 } psq || world.Squads.Find(rc.SquadId) is not { OwnPurse: true } rsq)
            return false;
        long paid = Math.Min(amount, psq.Money);
        psq.Money -= paid;
        rsq.Money += paid;
        Log($"crime: {pc.Name} paid {paid}c hush money to {rc.Name}");
        string townKey = _residents.TryGetValue(payerLid, out var payer) ? payer.Town : "";
        EmitTownEvent(world, FiefdomTownEventKind.HushMoneyPaid, townKey, FindTown(world, townKey)?.Name ?? townKey, actorLastingId: payerLid,
            targetLastingId: receiverLid, detail: $"{paid}c");
        return true;
    }

    /// <summary>
    /// Daily steward audit when takings have come up short: if a crime hook says the steward goes through the books, the first merchant or
    /// trader a crime hook gives any chance of skimming is caught.
    /// </summary>
    void AuditTownBooks(World world, PlayerTown town, TownState state)
    {
        if (_unwitnessedSkim.GetValueOrDefault(state.Key) <= 0) return;
        if (state.Steward == 0 || StewardHere(world, town, state) is not { } stewardSlot) return;
        string stewardName = world.Characters.Cold(stewardSlot)?.Name ?? "Steward";
        if (!AskAudit(world, state.Key, state.Steward)) return;

        foreach (var (lid, res) in _residents)
        {
            if (res.Town != state.Key || lid == state.Steward) continue;
            bool handlesMoney = _traders.ContainsKey(lid) || (_holders.TryGetValue(lid, out var h) && IsMerchant(world, h));
            if (!handlesMoney || AskCrimeChance(world, lid, state.Key, CrimeKind.Skimming) <= 0) continue;

            _unwitnessedSkim[state.Key] = 0;
            OnCrimeCaught(world, town, state, lid, res.Name, CrimeKind.Skimming, 200, $"Steward {stewardName}'s audit", state.Steward);
            return;
        }
    }

    /// <summary>
    /// Called when an internal crime is proven: opens the case, lets the culprit name someone else if a crime hook says so, and applies the
    /// town's Law policy.
    /// </summary>
    void OnCrimeCaught(World world, PlayerTown town, TownState state, ulong culpritLid, string culpritName, CrimeKind kind, long amount, string witness,
        ulong witnessLid)
    {
        if (kind == CrimeKind.Pilfering) _unwitnessedPilfer[state.Key] = 0;
        else if (kind == CrimeKind.Skimming) _unwitnessedSkim[state.Key] = 0;
        else if (kind == CrimeKind.Bribery) _unwitnessedBribe[state.Key] = 0;

        int serial = ++_serial;
        var rec = new CrimeRecord
        {
            Serial = serial,
            Town = state.Key,
            Culprit = culpritLid,
            CulpritName = culpritName,
            Kind = kind,
            Amount = amount,
            CaughtAt = world.GameHours,
            Witness = witness,
        };
        _crimes[serial] = rec;
        state.Tell(world.GameHours, $"{culpritName} was caught {CrimeRecord.KindLabel(kind)} by {witness}");
        EmitTownEvent(world, FiefdomTownEventKind.CrimeDiscovered, state.Key, town.Name, actorLastingId: culpritLid, targetLastingId: witnessLid,
            detail: CrimeRecord.KindLabel(kind));
        Log($"{town.Name}: crime #{serial} caught: {culpritName} ({kind}, {amount}c) by {witness}");

        // The culprit may name someone else in town who has no case open, to lighten their own sentence.
        ulong named = AskInforms(world, culpritLid, state.Key);
        if (named != 0 && named != culpritLid && _residents.TryGetValue(named, out var namedRes) && namedRes.Town == state.Key
            && !_crimes.Values.Any(c => c.Culprit == named))
        {
            state.Tell(world.GameHours, $"{culpritName} informed on {namedRes.Name} to lighten their own sentence");
            EmitTownEvent(world, FiefdomTownEventKind.ResidentInformedOn, state.Key, town.Name, actorLastingId: culpritLid, targetLastingId: named,
                detail: CrimeRecord.KindLabel(kind));
        }

        _dirty = true;
        ApplyLawPolicy(world, town, state, rec);
    }

    void ApplyLawPolicy(World world, PlayerTown town, TownState state, CrimeRecord rec)
    {
        switch (state.Law)
        {
            case LawPolicy.NotifyOnly:
                break;
            case LawPolicy.FineAuto:
                ApplyCrimeAction(world, town, state, rec, CrimeAction.Fine, "town law");
                break;
            case LawPolicy.Exile:
                ApplyCrimeAction(world, town, state, rec, CrimeAction.Exile, "town law");
                break;
            case LawPolicy.ArrestAndCage:
                ApplyCrimeAction(world, town, state, rec, CrimeAction.Arrest, "town law");
                break;
            case LawPolicy.StewardDecides:
                ApplyStewardLawDecision(world, town, state, rec);
                break;
        }
    }

    void ApplyStewardLawDecision(World world, PlayerTown town, TownState state, CrimeRecord rec)
    {
        if (state.Steward == 0 || state.Steward == rec.Culprit || StewardHere(world, town, state) is not { } stewardSlot)
            return;
        string stewardName = world.Characters.Cold(stewardSlot)?.Name ?? "Steward";

        var (chosen, takesBribe) = AskStewardRuling(world, state.Key, state.Steward, rec.Culprit, rec.Kind);
        if (!rec.Caged && chosen == CrimeAction.KeepCaged) chosen = CrimeAction.Arrest;
        else if (!rec.Caged && chosen == CrimeAction.Release) chosen = CrimeAction.Dismiss;

        // A steward who takes a bribe drops the charge, which is itself a crime that may be found out.
        if (takesBribe && PayHushBribe(world, rec.Culprit, state.Steward, 100))
        {
            _crimes.Remove(rec.Serial);
            state.Tell(world.GameHours, $"Steward {stewardName} dropped the charge against {rec.CulpritName}");
            EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "dismissed");
            _dirty = true;
            ReportOrHideCrime(world, town, state, state.Steward, stewardName, world.Characters.Next[stewardSlot].Position, CrimeKind.Bribery, 100);
            return;
        }

        ApplyCrimeAction(world, town, state, rec, chosen, $"Steward {stewardName}");
    }

    /// <summary>
    /// Executes one enforcement action on a caught resident crime record.
    /// </summary>
    void ApplyCrimeAction(World world, PlayerTown town, TownState state, CrimeRecord rec, CrimeAction action, string actor)
    {
        var cid = world.LastingIds.Find(new LastingId(rec.Culprit));
        int slot = -1;
        bool live = !cid.IsNone && world.Characters.TryResolveNext(cid, out slot) && world.Characters.Next[slot].Alive
            && world.Characters.Cold(slot) is not null;
        var cold = live ? world.Characters.Cold(slot) : null;

        switch (action)
        {
            case CrimeAction.Dismiss:
                _crimes.Remove(rec.Serial);
                state.Tell(world.GameHours, $"charge against {rec.CulpritName} was dismissed ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "dismissed");
                break;

            case CrimeAction.Fine:
            {
                long total = AskFine(world, rec.Culprit, state.Key, rec.Kind, Math.Max(BaseCrimeFine, rec.Amount + BaseCrimeFine));

                long paidNow = 0;
                if (cold is not null && world.Squads.Find(cold.SquadId) is { OwnPurse: true, Money: > 0 } sq)
                {
                    paidNow = Math.Min(total, sq.Money);
                    sq.Money -= paidNow;
                    AddTownMoney(world, town, paidNow);
                }
                long rem = total - paidNow;
                if (rem > 0) _fineOwed[rec.Culprit] = _fineOwed.GetValueOrDefault(rec.Culprit) + rem;
                if (rec.Caged && cold is { IsImprisoned: true })
                    world.Fixtures.Release(world, cid, town.Owner, jailer: true);
                _crimes.Remove(rec.Serial);
                string note = rem > 0 ? FiefdomText.Sub($"{paidNow}c paid, {rem}c docked from future wages") : FiefdomText.Sub($"{paidNow}c paid");
                state.Tell(world.GameHours, $"{rec.CulpritName} was fined {total}c ({note}; {actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: $"fined {total}c");
                Log($"{town.Name}: crime #{rec.Serial} fined {rec.CulpritName} {total}c ({FiefdomText.Plain(note)})");
                break;
            }

            case CrimeAction.StripPost:
                StripAllRoles(world, state, rec.Culprit);
                _crimes.Remove(rec.Serial);
                state.Tell(world.GameHours, $"{rec.CulpritName} was stripped of their post ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "stripped of post");
                Log($"{town.Name}: crime #{rec.Serial} stripped post of {rec.CulpritName}");
                break;

            case CrimeAction.Exile:
                if (live && !CanLeaveOrEvict(world, rec.Culprit))
                {
                    state.Tell(world.GameHours, $"{rec.CulpritName} is on loan and cannot be exiled");
                    Log($"{town.Name}: crime #{rec.Serial} exile refused ({rec.CulpritName} cannot be evicted)");
                    break;
                }
                if (rec.Caged && cold is { IsImprisoned: true })
                    world.Fixtures.Release(world, cid, town.Owner, jailer: true);
                StripAllRoles(world, state, rec.Culprit);
                if (live)
                {
                    Evict(world, cid);
                    if (world.Characters.TryResolveNext(cid, out int exileSlot) && world.Characters.Cold(exileSlot) is { } exileCold && exileCold.Faction != town.Owner)
                        GrantReleaseAmnesty(world, town, state, cid, exileSlot, exileCold);
                }
                _crimes.Remove(rec.Serial);
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "exiled");
                Log($"{town.Name}: crime #{rec.Serial} exiled {rec.CulpritName} ({actor})");
                break;

            case CrimeAction.Arrest:
            {
                if (!live || cold is null)
                {
                    _crimes.Remove(rec.Serial);
                    EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "dismissed");
                    break;
                }
                var cage = FreeTownCage(world, town.Number);
                if (cage is null)
                {
                    state.Tell(world.GameHours, $"no free cage for {rec.CulpritName}: awaiting your decision");
                    Log($"{town.Name}: crime #{rec.Serial} arrest deferred (no free cage)");
                    break;
                }
                if (cold.InSomething == HeldState.Bed)
                {
                    world.Fixtures.GetOutOfBed(world, cid);
                    TaskStart.End(world, slot, TaskEnd.Stopped);
                }
                if (!world.Fixtures.Imprison(world, cid, cage, prisonTime: (float)DefaultResidentSentenceHours))
                {
                    state.Tell(world.GameHours, $"could not cage {rec.CulpritName} right now: awaiting your decision");
                    Log($"{town.Name}: crime #{rec.Serial} arrest deferred (Imprison returned false)");
                    break;
                }
                StripAllRoles(world, state, rec.Culprit);
                rec.Caged = true;
                rec.CageId = cage.Id;
                rec.ReleaseAt = world.GameHours + DefaultResidentSentenceHours;
                rec.Indefinite = false;
                state.Tell(world.GameHours, $"{rec.CulpritName} was caged for {(int)DefaultResidentSentenceHours}h ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: $"caged {(int)DefaultResidentSentenceHours}h");
                Log($"{town.Name}: crime #{rec.Serial} caged {rec.CulpritName} in {cage.Id} until hour {rec.ReleaseAt:F1}");
                break;
            }

            case CrimeAction.Release:
                if (live && cold is { IsImprisoned: true })
                    world.Fixtures.Release(world, cid, town.Owner, jailer: true);
                _crimes.Remove(rec.Serial);
                state.Tell(world.GameHours, $"{rec.CulpritName} was released from the cage ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "released");
                Log($"{town.Name}: crime #{rec.Serial} released {rec.CulpritName} ({actor})");
                break;

            case CrimeAction.KeepCaged:
                rec.Indefinite = true;
                rec.ReleaseAt = double.NaN;
                state.Tell(world.GameHours, $"{rec.CulpritName} will be kept caged indefinitely ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "caged indefinitely");
                Log($"{town.Name}: crime #{rec.Serial} keeping {rec.CulpritName} caged indefinitely");
                break;

            case CrimeAction.Enslave:
            {
                if (!live || cold is null)
                {
                    _crimes.Remove(rec.Serial);
                    EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "dismissed");
                    break;
                }
                if (!CanLeaveOrEvict(world, rec.Culprit))
                {
                    state.Tell(world.GameHours, $"{rec.CulpritName} is on loan and cannot be expelled or enslaved");
                    Log($"{town.Name}: crime #{rec.Serial} enslave refused ({rec.CulpritName} cannot be evicted)");
                    break;
                }
                string cageId = rec.CageId;
                if (!cold.IsImprisoned)
                {
                    var cage = FreeTownCage(world, town.Number);
                    if (cage is null)
                    {
                        state.Tell(world.GameHours, $"no free cage to enslave {rec.CulpritName}");
                        break;
                    }
                    if (cold.InSomething == HeldState.Bed)
                    {
                        world.Fixtures.GetOutOfBed(world, cid);
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                    }
                    if (!world.Fixtures.Imprison(world, cid, cage, prisonTime: 100f))
                    {
                        state.Tell(world.GameHours, $"could not cage {rec.CulpritName} right now to enslave");
                        break;
                    }
                    cageId = cage.Id;
                }
                StripAllRoles(world, state, rec.Culprit);
                Evict(world, cid);
                if (cold.Faction == town.Owner || _residents.ContainsKey(rec.Culprit))
                {
                    state.Tell(world.GameHours, $"could not expel {rec.CulpritName} from the faction before enslaving");
                    Log($"{town.Name}: crime #{rec.Serial} enslave aborted (eviction failed)");
                    break;
                }
                int masterSquad = -1;
                foreach (var (jlid, jtown) in _jailors)
                {
                    if (jtown != state.Key) continue;
                    var jcid = world.LastingIds.Find(new LastingId(jlid));
                    if (!jcid.IsNone && world.Characters.TryResolveNext(jcid, out int js) && world.Characters.Cold(js) is { } jc)
                    {
                        masterSquad = jc.SquadId;
                        break;
                    }
                }
                string beforeCrimeName = cold.Name;
                EnslaveCharacter(world, town.Number, slot, cid, cold, masterSquad, state.Key, cageId, out _);
                _crimes.Remove(rec.Serial);
                string crimeSlaveName = !string.Equals(beforeCrimeName, cold.Name, StringComparison.Ordinal)
                    ? $"{cold.Name} ({beforeCrimeName})"
                    : rec.CulpritName;
                state.Tell(world.GameHours, $"{crimeSlaveName} was expelled and enslaved ({actor})");
                EmitTownEvent(world, FiefdomTownEventKind.CrimeSentenced, state.Key, town.Name, actorLastingId: rec.Culprit, detail: "enslaved");
                Log($"{town.Name}: crime #{rec.Serial} expelled and enslaved {crimeSlaveName} ({actor})");
                break;
            }
        }
        _dirty = true;
    }

    void StripAllRoles(World world, TownState state, ulong lid)
    {
        if (state.Steward == lid) state.Steward = 0;
        if (state.Captain == lid) state.Captain = 0;
        if (IsGuard(lid))
        {
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (!cid.IsNone) Apply(world, new ReleaseGuard(cid) { Tick = world.Tick });
        }
        ClearGuardTracking(world, lid);
        ClearOtherRoles(world, lid);
    }

    /// <summary>
    /// Docks any owed crime fine from <paramref name="wage"/> before paying the resident, transferring the docked cats to the player.
    /// </summary>
    internal long DockFineFromWage(World world, ulong lid, long wage)
    {
        if (wage <= 0 || !_fineOwed.TryGetValue(lid, out long owed) || owed <= 0) return wage;
        long dock = Math.Min(wage, owed);
        owed -= dock;
        if (owed <= 0) _fineOwed.Remove(lid);
        else _fineOwed[lid] = owed;
        if (_residents.TryGetValue(lid, out var res)) AddTownMoney(world, res.Town, dock);
        else world.Player.Money += dock;
        return wage - dock;
    }

    void ClearCrimeState()
    {
        _crimes.Clear();
        _unwitnessedPilfer.Clear();
        _unwitnessedSkim.Clear();
        _unwitnessedBribe.Clear();
        _lastCrimeAt.Clear();
        _fineOwed.Clear();
        _lastParanoidAt.Clear();
    }

    void WriteCrimes(BinaryWriter w)
    {
        w.Write(_crimes.Count);
        foreach (var rec in _crimes.Values) rec.Write(w);
        w.Write(_unwitnessedPilfer.Count);
        foreach (var (k, v) in _unwitnessedPilfer) { w.Write(k); w.Write(v); }
        w.Write(_unwitnessedSkim.Count);
        foreach (var (k, v) in _unwitnessedSkim) { w.Write(k); w.Write(v); }
        w.Write(_unwitnessedBribe.Count);
        foreach (var (k, v) in _unwitnessedBribe) { w.Write(k); w.Write(v); }
        w.Write(_lastCrimeAt.Count);
        foreach (var (k, v) in _lastCrimeAt) { w.Write(k); w.Write(v); }
        w.Write(_fineOwed.Count);
        foreach (var (k, v) in _fineOwed) { w.Write(k); w.Write(v); }
        w.Write(_lastParanoidAt.Count);
        foreach (var (k, v) in _lastParanoidAt) { w.Write(k); w.Write(v); }
    }

    void ReadCrimes(BinaryReader r)
    {
        ClearCrimeState();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var rec = CrimeRecord.Read(r);
            _crimes[rec.Serial] = rec;
        }
        for (int n = r.ReadInt32(); n > 0; n--) _unwitnessedPilfer[r.ReadString()] = r.ReadInt32();
        for (int n = r.ReadInt32(); n > 0; n--) _unwitnessedSkim[r.ReadString()] = r.ReadInt32();
        for (int n = r.ReadInt32(); n > 0; n--) _unwitnessedBribe[r.ReadString()] = r.ReadInt32();
        for (int n = r.ReadInt32(); n > 0; n--) _lastCrimeAt[r.ReadUInt64()] = r.ReadDouble();
        for (int n = r.ReadInt32(); n > 0; n--) _fineOwed[r.ReadUInt64()] = r.ReadInt64();
        for (int n = r.ReadInt32(); n > 0; n--) _lastParanoidAt[r.ReadUInt64()] = r.ReadDouble();
    }

    void HashCrimes(ref StateHasher hasher)
    {
        hasher.Add(_crimes.Count + 995);
        foreach (var rec in _crimes.Values) rec.Hash(ref hasher);
        foreach (var (k, v) in _unwitnessedPilfer) { hasher.Add(Rng.StableHash(k)); hasher.Add(v + 1); }
        foreach (var (k, v) in _unwitnessedSkim) { hasher.Add(Rng.StableHash(k)); hasher.Add(v + 2); }
        foreach (var (k, v) in _unwitnessedBribe) { hasher.Add(Rng.StableHash(k)); hasher.Add(v + 3); }
        foreach (var (k, v) in _lastCrimeAt) { hasher.Add(k); hasher.Add(BitConverter.DoubleToInt64Bits(v)); }
        foreach (var (k, v) in _fineOwed) { hasher.Add(k); hasher.Add(v); }
        foreach (var (k, v) in _lastParanoidAt) { hasher.Add(k); hasher.Add(BitConverter.DoubleToInt64Bits(v)); }
    }

    #endregion
}
