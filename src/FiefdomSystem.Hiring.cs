using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Opens Fiefdom's hiring conversation with a townsperson (<paramref name="Resident"/>). Implements <see cref="IPausedCommand"/> so it works
/// even while paused.
/// </summary>
public sealed record StartHireTalk(CharacterId Talker, CharacterId Resident) : SimCommand, IPausedCommand;

/// <summary>
/// Hires the townsperson (<paramref name="Resident"/>) into the player's squad for their hiring fee.
/// </summary>
public sealed record HireResident(CharacterId Resident) : SimCommand, IPausedCommand;

/// <summary>
/// Closes the open townsperson hiring conversation.
/// </summary>
public sealed record CloseHireTalk : SimCommand, IPausedCommand;

/// <summary>
/// Snapshot of an open townsperson hiring conversation for the interface.
/// </summary>
public sealed record HireTalkView(CharacterId Resident, string Name, string Role, string Line, string StatsSummary, long Fee, long PlayerMoney)
{
    public bool CanAfford => PlayerMoney >= Fee;
}

public sealed partial class FiefdomSystem
{
    #region Hiring townspeople through dialogue

    /// <summary>
    /// Currently open hiring conversations per player seat (seat id -> resident lasting id; not saved).
    /// </summary>
    readonly Dictionary<int, ulong> _hireTalkBySeat = [];

    static readonly StatsEnumerated[] HireStats =
    [
        StatsEnumerated.MeleeAttack,
        StatsEnumerated.MeleeDefence,
        StatsEnumerated.Toughness,
        StatsEnumerated.Labouring,
        StatsEnumerated.Farming,
        StatsEnumerated.Cooking,
        StatsEnumerated.SmithingWeapon,
        StatsEnumerated.SmithingArmour,
        StatsEnumerated.Science,
        StatsEnumerated.Medic,
        StatsEnumerated.Turrets,
    ];

    /// <summary>
    /// Whether <paramref name="character"/> is a Fiefdom townsperson who can be hired through dialogue (alive, awake, not lent from another mod,
    /// and not already from the player's own squad; those reclaim for free).
    /// </summary>
    bool CanHireTownsperson(World world, CharacterId character, out int slot, out CharacterCold cold, out Resident resident)
    {
        slot = -1;
        cold = null!;
        resident = null!;
        var table = world.Characters;
        if (!table.TryResolveNext(character, out slot) || !table.Next[slot].Alive) return false;
        if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false, Medical.Incapacitated: false } c || !IsHumanMember(world, c)) return false;
        if (c.LastingId.IsNone || !_residents.TryGetValue(c.LastingId.Value, out var r)) return false;
        if (r.FromPlayer || !CanLeaveOrEvict(world, c.LastingId.Value)) return false;
        cold = c;
        resident = r;
        return true;
    }

    /// <summary>
    /// Deterministic hiring fee based on the settings base fee plus the character's top four skills above 10.
    /// </summary>
    static long HireFeeOf(CharacterCold cold)
    {
        long baseFee = FiefdomSettings.Current.HireBaseFee;
        if (cold.Stats is not { } stats) return baseFee;

        // Average of top 4 skills across combat and trades.
        float[] vals = new float[HireStats.Length];
        for (int i = 0; i < HireStats.Length; i++) vals[i] = stats[HireStats[i]];
        Array.Sort(vals);
        float topAvg = (vals[^1] + vals[^2] + vals[^3] + vals[^4]) * 0.25f;
        long extra = topAvg > 10f ? (long)Math.Round((topAvg - 10f) * 150f / 100f) * 100L : 0L;
        return Math.Clamp(baseFee + extra, 0L, 25000L);
    }

    static string HireStatsSummary(CharacterCold cold)
    {
        if (cold.Stats is not { } s) return "";
        int atk = (int)MathF.Floor(s[StatsEnumerated.MeleeAttack]);
        int def = (int)MathF.Floor(s[StatsEnumerated.MeleeDefence]);
        int tgh = (int)MathF.Floor(s[StatsEnumerated.Toughness]);
        int lab = (int)MathF.Floor(s[StatsEnumerated.Labouring]);
        return $"Attack {atk}, Defence {def}, Toughness {tgh}, Labouring {lab}";
    }

    string RoleLabelOf(World world, ulong id) => RoleOf(id) switch
    {
        TownRole.Guard => "town guard",
        TownRole.GateGuard => "gate guard",
        TownRole.Porter => "town porter",
        TownRole.Jailor => "town jailor",
        TownRole.Trader => "caravan trader",
        TownRole.CaravanGuard => "caravan guard",
        TownRole.BeastHandler => "beast handler",
        TownRole.PatrolLeader => "road patrol leader",
        TownRole.RoadGuard => "road patrol guard",
        TownRole.Steward => "town steward",
        TownRole.CustomJob => CustomJobOf(id)?.Name ?? "custom worker",
        TownRole.Post => IsMerchant(world, _holders[id]) ? "shopkeeper" : $"worker ({NameOfPost(world, _holders[id])})",
        TownRole.None => "resident",
    };

    string HireLineOf(World world, int slot, CharacterCold cold, string role, long fee)
    {
        string p = Steward.NameOf(PersonalityOf(world, slot, cold)).ToLowerInvariant();
        string feeText = fee > 0 ? $"{FiefdomView.FormatNum(fee)} cats" : "no fee";
        return p switch
        {
            "honourable" => $"You built this place and kept us safe. As a {role}, I owe you my loyalty. Give me {feeText} to settle my affairs here and I will march with your squad.",
            "brave" => $"Standing around as a {role} gets dull fast. Pay me {feeText} for my gear and I am ready to fight at your side.",
            "smart" => $"I have been keeping my eyes open as a {role}. If you want someone capable in your squad, {feeText} buys my contract.",
            "kind" => $"I am glad to help out as a {role}, and I would be proud to travel with you too. {feeText} covers what I leave behind here.",
            "cruel" => $"I am wasted here as a {role}. Hand over {feeText} and I will join your outfit.",
            "fearful" => $"It is safer behind these walls, honestly... but if you really need a {role} on the road, {feeText} and I will come along.",
            "traitorous" => $"A {role}'s life only pays so much. Put {feeText} in my hand and I am yours, no questions asked.",
            "dumb" or "maniacal" => $"Wait, you want ME in the squad? Being a {role} is fine, sure, just give me {feeText} and point me where to go!",
            _ => $"You run this town, boss. If you want a {role} to join your squad directly, give me {feeText} to settle up here and I am with you.",
        };
    }

    void ApplyStartHireTalk(World world, StartHireTalk cmd)
    {
        if (!CanHireTownsperson(world, cmd.Resident, out int rSlot, out var rCold, out var resident)) return;
        var seat = SeatOf(world, cmd);
        if (TownOwnerIndex(world, resident.Town) != seat.FactionIndex) return;

        // If the talker is alive and far away, walk closer while opening.
        if (!cmd.Talker.IsNone && world.Characters.TryResolveNext(cmd.Talker, out int tSlot) && world.Characters.Next[tSlot].Alive)
        {
            var a = world.Characters.Next[tSlot].Position;
            var b = world.Characters.Next[rSlot].Position;
            if (Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z)) > 35f)
                MovementSystem.GoTo(world.Characters, tSlot, new Vector2(b.X, b.Z), (byte)SpeedMode.Walk);
        }

        _hireTalkBySeat[seat.Id] = rCold.LastingId.Value;
        _dirty = true;
        PublishBuiltView(world);
    }

    void ApplyHireResident(World world, HireResident cmd)
    {
        if (_player is null || _ai is null) return;
        var seat = SeatOf(world, cmd);
        if (!CanHireTownsperson(world, cmd.Resident, out int slot, out var cold, out var resident))
        {
            _hireTalkBySeat.Remove(seat.Id);
            _dirty = true;
            PublishBuiltView(world);
            return;
        }

        int townOwner = TownOwnerIndex(world, resident.Town);
        if (seat.FactionIndex != townOwner || !IsHumanFaction(world, townOwner)) return;

        long fee = HireFeeOf(cold);
        if (MpBridge.GetMoney(world, townOwner) < fee)
        {
            PostFactionMessage(world, townOwner, $"You need {FiefdomView.FormatNum(fee)} cats to hire {resident.Name}.");
            return;
        }

        if (MpBridge.CappedHeads(world, townOwner) >= MpBridge.MaxFactionSize(world, townOwner, _data))
        {
            PostFactionMessage(world, townOwner, "Your faction is at its maximum size.");
            return;
        }

        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        bool MayUseSquad(Squad s) => !s.Dead && !s.Independent && s.Faction == townOwner && s.Members.Count < maxSquad
            && seat.MayControl(s.Id);
        var active = world.Squads.Find(seat.Squad);
        var target = active is not null && MayUseSquad(active)
            ? active
            : MpBridge.LedSquads(world, townOwner).FirstOrDefault(MayUseSquad);
        if (target is null)
        {
            PostFactionMessage(world, townOwner, "All of your controllable squads are full.");
            return;
        }

        ulong id = cold.LastingId.Value;
        bool wasGuard = IsGuard(id);
        string homeSite = resident.Home;
        if (!MoveTo(world, cmd.Resident, target, preferredSeat: seat.Id))
        {
            PostFactionMessage(world, townOwner, $"{resident.Name} could not join {target.Name}.");
            return;
        }

        if (wasGuard) HandInGuardUniform(world, cold, homeSite, resident.Town);

        MpBridge.AddMoney(world, townOwner, -fee);
        cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
        PurgeDepartedResident(world, id, resident.Town, cmd.Resident, keepFactionCaptain: true);
        TownOf(resident.Town).Tell(world.GameHours, $"{ActorPrefix(world, cmd)}{resident.Name} was hired into {target.Name} for {FiefdomView.FormatNum(fee)} cats");
        Log($"{resident.Town}: {resident.Name} hired into player squad {target.Name} ({target.Id}) for {fee} cats");
        world.Bark(cmd.Resident, FiefdomText.T("Glad to be aboard!"));
        RebuildTitles(world);
        _dirty = true;
        PublishBuiltView(world);
    }

    void ApplyCloseHireTalk(World world, CloseHireTalk cmd)
    {
        var seat = SeatOf(world, cmd);
        if (!_hireTalkBySeat.Remove(seat.Id)) return;
        _dirty = true;
        PublishBuiltView(world);
    }

    IReadOnlyDictionary<int, HireTalkView> BuildHireTalkViews(World world)
    {
        if (_hireTalkBySeat.Count == 0) return EmptyHireTalks;
        var map = new Dictionary<int, HireTalkView>(_hireTalkBySeat.Count);
        List<int>? drop = null;
        foreach (var (seatId, lastingId) in _hireTalkBySeat)
        {
            var c = world.LastingIds.Find(new LastingId(lastingId));
            if (c.IsNone || !CanHireTownsperson(world, c, out int slot, out var cold, out var resident))
            {
                (drop ??= []).Add(seatId);
                continue;
            }
            int townOwner = TownOwnerIndex(world, resident.Town);
            long money = MpBridge.GetMoney(world, townOwner);
            long fee = HireFeeOf(cold);
            string role = RoleLabelOf(world, lastingId);
            string line = HireLineOf(world, slot, cold, role, fee);
            string shownName = PreviewJobTitleAt(lastingId, resident.Name, Meitou.Localisation.ShownPlace.Dialogue);
            map[seatId] = new HireTalkView(c, shownName, role, line, HireStatsSummary(cold), fee, money);
        }
        if (drop is not null)
            foreach (int seatId in drop) _hireTalkBySeat.Remove(seatId);
        return map;
    }

    static readonly IReadOnlyDictionary<int, HireTalkView> EmptyHireTalks = new Dictionary<int, HireTalkView>();

    #endregion
}
