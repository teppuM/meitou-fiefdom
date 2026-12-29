using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;

namespace Fiefdom;

/// <summary>
/// Switches whether regular faction Members (in addition to the faction Owner and Leaders) may manage a Fiefdom town in multiplayer. Only the
/// faction Owner or a Leader may change this policy.
/// </summary>
public sealed record SetAllowMembersManage(int Town, bool Allow) : SettlerCommand, IPausedCommand;

/// <summary>
/// Switches whether guards and jailors automatically haul downed hostiles into free cages in a Fiefdom town.
/// </summary>
public sealed record SetAutoCageHostiles(int Town, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets whether non-guard townspeople run to join fights in a Fiefdom town (off by default so civilians keep working while guards handle fights).
/// </summary>
public sealed record SetCiviliansJoinFights(int Town, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Snapshot of the local client's multiplayer standing, refreshed each frame from <see cref="WorldSnapshot"/> via <see cref="MpBridge"/> on both
/// host and replica clients (always <see cref="SinglePlayer"/> on non-multiplayer builds).
/// </summary>
/// <param name="Role">0 = Member, 1 = Leader, 2 = Owner.</param>
public readonly record struct ViewerStanding(int SeatId, int Faction, byte Mode, byte Role, int PresentPlayers)
{
    public static readonly ViewerStanding SinglePlayer = new(0, -1, 0, 2, 1);

    /// <summary>Whether the session has more than one seat (multiplayer).</summary>
    public bool IsMultiplayer => SeatId > 0 || PresentPlayers > 1;

    /// <summary>Whether this viewer leads their faction (Owner or Leader, or local single-player seat 0).</summary>
    public bool LeadsFaction => SeatId == 0 || Role != 0;

    /// <summary>Whether this viewer may manage a town owned by their faction.</summary>
    public bool CanManage(TownView town) => LeadsFaction || town.AllowMembersManage;

    /// <summary>Whether this viewer owns or belongs to the faction that owns <paramref name="ownerFaction"/>.</summary>
    public bool OwnsFaction(int ownerFaction) => Faction < 0 || ownerFaction == Faction;
}

public sealed partial class FiefdomSystem
{
    #region Multiplayer faction helpers and permissions

    /// <summary>
    /// The local interface's current viewer standing, updated each frame from <see cref="WorldSnapshot"/>.
    /// </summary>
    public static ViewerStanding LocalViewer { get; set; } = ViewerStanding.SinglePlayer;

    /// <summary>
    /// Updates <see cref="LocalViewer"/> from the current <see cref="WorldSnapshot"/> (called on the UI thread every frame).
    /// </summary>
    internal static void SyncLocalViewer(WorldSnapshot snapshot) => LocalViewer = MpBridge.ReadViewer(snapshot);

    /// <summary>
    /// Whether <paramref name="factionIndex"/> belongs to any living human faction in <paramref name="world"/>.
    /// </summary>
    internal static bool IsHumanFaction(World world, int factionIndex) => MpBridge.IsHumanFaction(world, factionIndex);

    /// <summary>
    /// Posts a HUD notification message to the players of <paramref name="factionIndex"/> only (never broadcasting across rival clans).
    /// </summary>
    internal static void PostFactionMessage(World world, int factionIndex, string message) =>
        MpBridge.PostMessage(world, factionIndex, FiefdomText.T(message));

    /// <summary>
    /// <see cref="PostFactionMessage(World, int, string)"/> for a message written as <c>$"..."</c>, translated by its English pattern.
    /// </summary>
    internal static void PostFactionMessage(World world, int factionIndex, TextPattern message) =>
        MpBridge.PostMessage(world, factionIndex, FiefdomText.T(message));

    /// <summary>
    /// <paramref name="ifTrue"/> or <paramref name="ifFalse"/> by <paramref name="which"/>, each written as <c>$"..."</c>.
    /// </summary>
    internal static void PostFactionMessage(World world, int factionIndex, bool which, TextPattern ifTrue, TextPattern ifFalse) =>
        PostFactionMessage(world, factionIndex, which ? ifTrue : ifFalse);

    /// <summary>
    /// The owning faction index of the town identified by <paramref name="townKey"/>, or <see cref="PlayerState.Faction"/> as a safe fallback when
    /// the town is not currently loaded.
    /// </summary>
    internal static int TownOwnerIndex(World world, string townKey)
    {
        foreach (var town in world.Buildings.Towns)
            if (KeyOf(town) == townKey) return town.Owner;
        if (s_byWorld.TryGetValue(world, out var sys) && sys._cityProperties.TryGetValue(townKey, out var cp))
            return cp.OwnerFaction;
        return world.Player.Faction;
    }

    /// <summary>
    /// Adds <paramref name="delta"/> cats to the owning faction's purse for <paramref name="townKey"/>.
    /// </summary>
    internal static void AddTownMoney(World world, string townKey, long delta) =>
        MpBridge.AddMoney(world, TownOwnerIndex(world, townKey), delta);

    /// <summary>
    /// Adds <paramref name="delta"/> cats to <paramref name="town"/>'s owning faction purse.
    /// </summary>
    internal static void AddTownMoney(World world, PlayerTown town, long delta) =>
        MpBridge.AddMoney(world, town.Owner, delta);

    /// <summary>
    /// Spends <paramref name="amount"/> cats from <paramref name="townKey"/>'s owning faction purse when it can afford it; returns true if paid.
    /// </summary>
    internal static bool TrySpendTownMoney(World world, string townKey, long amount) =>
        MpBridge.TrySpendMoney(world, TownOwnerIndex(world, townKey), amount);

    /// <summary>
    /// Current cats in <paramref name="townKey"/>'s owning faction purse.
    /// </summary>
    internal static long TownMoney(World world, string townKey) =>
        MpBridge.GetMoney(world, TownOwnerIndex(world, townKey));

    /// <summary>
    /// Stamps a controlling seat of <paramref name="squad"/>'s faction onto each command and feeds them to <see cref="_ai"/>.
    /// Required in multiplayer because <c>SquadAutonomy.PlayerSquad</c> rejects seat 0 for non-default clan squads.
    /// </summary>
    void SendAiForSquad(World world, Squad squad, IReadOnlyList<SimCommand> commands)
    {
        if (_ai is null || commands.Count == 0) return;
        int seat = MpBridge.SeatIdForFaction(world, squad.Faction, squad.Id);
        for (int i = 0; i < commands.Count; i++) MpBridge.SetCommandSeat(commands[i], seat);
        _ai.Inputs(world, commands);
    }

    void SendAiForSquad(World world, Squad squad, SimCommand command) =>
        SendAiForSquad(world, squad, [command]);

    /// <summary>
    /// Stamps a controlling seat of <paramref name="squad"/>'s faction onto each command and feeds them to <see cref="_player"/>.
    /// Required in multiplayer (especially dedicated Free Clans servers where seat 0 has no active faction, so <c>SquadManagement.Apply</c>
    /// drops seat-0 <c>SetSquadUncounted</c>, <c>SetSquadPurse</c>, and <c>SetSquadOptions</c> commands).
    /// </summary>
    void SendPlayerForSquad(World world, Squad squad, IReadOnlyList<SimCommand> commands)
    {
        if (_player is null || commands.Count == 0) return;
        int seat = MpBridge.SeatIdForFaction(world, squad.Faction, squad.Id);
        for (int i = 0; i < commands.Count; i++) MpBridge.SetCommandSeat(commands[i], seat);
        _player.Inputs(world, commands);
    }

    void SendPlayerForSquad(World world, Squad squad, SimCommand command) =>
        SendPlayerForSquad(world, squad, [command]);

    /// <summary>
    /// Ensures a non-lent Fiefdom town squad carries <see cref="Squad.Uncounted"/>, optional <see cref="Squad.OwnPurse"/>, and its town
    /// <see cref="Squad.OwnOptions"/> via seat-stamped <see cref="_player"/> commands so dedicated Free Clans servers never drop them.
    /// </summary>
    void EnsureTownSquadPlayerFlags(World world, Squad squad, bool ownPurse, string optionsKind)
    {
        if (_player is null) return;
        if (!IsLentSquad(squad.Id))
        {
            List<SimCommand>? cmds = null;
            if (!squad.Uncounted)
                (cmds ??= []).Add(new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick });
            if (ownPurse && !squad.OwnPurse)
                (cmds ??= []).Add(new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick });
            if (cmds is not null)
                SendPlayerForSquad(world, squad, cmds);
        }
        GiveTownSquadOptions(world, squad, optionsKind);
    }

    /// <summary>
    /// Parses a Fiefdom squad tag that may carry an overflow chunk suffix (<c>prefix&lt;key&gt;</c> for chunk 1, <c>prefix&lt;key&gt;#2</c>
    /// for chunk 2, etc.). Returns the base key without any chunk suffix, or null when <paramref name="tag"/> does not match
    /// <paramref name="prefix"/>.
    /// </summary>
    internal static string? ParseChunkedTag(string tag, string prefix, out int chunk)
    {
        chunk = 1;
        if (!tag.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string rest = tag[prefix.Length..];
        int hash = rest.LastIndexOf('#');
        if (hash > 0
            && int.TryParse(rest.AsSpan(hash + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            && parsed >= 2)
        {
            chunk = parsed;
            return rest[..hash];
        }
        return rest.Length > 0 ? rest : null;
    }

    internal static string? ParseHomeSite(string tag) => ParseChunkedTag(tag, HomeTag, out _);
    internal static string? ParseGuardSite(string tag) => ParseChunkedTag(tag, GuardTag, out _);
    internal static string? ParseAnimalTown(string tag) => ParseChunkedTag(tag, AnimalTag, out _);

    /// <summary>
    /// Stamps a controlling seat of <paramref name="squad"/>'s faction onto <paramref name="command"/> and feeds it to <see cref="_trade"/>.
    /// Required in multiplayer because <c>TradeSystem.SetShop</c> checks <c>squad.Faction == seat.Faction.Index</c>.
    /// </summary>
    void SendTradeForSquad(World world, Squad squad, SimCommand command)
    {
        if (_trade is null) return;
        MpBridge.SetCommandSeat(command, MpBridge.SeatIdForFaction(world, squad.Faction, squad.Id));
        _trade.Inputs(world, [command]);
    }

    /// <summary>
    /// Stamps a controlling seat of <paramref name="c"/>'s faction onto <paramref name="command"/> and feeds it to <see cref="_production"/>.
    /// Required in multiplayer because <c>ProductionSystem.AddJobs</c> calls <c>world.Ordered</c>, which blocks seat 0 from ordering clan characters.
    /// </summary>
    void SendProductionForChar(World world, CharacterId c, SimCommand command)
    {
        if (_production is null) return;
        if (world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            MpBridge.SetCommandSeat(command, MpBridge.SeatIdForFaction(world, cold.Faction, cold.SquadId));
        _production.Inputs(world, [command]);
    }

    /// <summary>
    /// Stamps a controlling seat of <paramref name="town"/>'s owning faction onto <paramref name="command"/> and feeds it to <see cref="_construction"/>.
    /// Required in multiplayer so placed buildings are owned by the clan instead of faction 0.
    /// </summary>
    void SendConstructionForTown(World world, PlayerTown town, SimCommand command)
    {
        if (_construction is null) return;
        MpBridge.SetCommandSeat(command, MpBridge.SeatIdForFaction(world, town.Owner));
        _construction.Inputs(world, [command]);
    }

    /// <summary>
    /// Stamps a controlling seat of <paramref name="c"/>'s faction onto <paramref name="command"/> and enqueues it on <see cref="World.Commands"/>.
    /// Required in multiplayer because <c>PickUpOrder</c>, <c>AttackOrder</c>, and <c>StopCommand</c> filter characters through <c>world.Ordered</c>.
    /// </summary>
    static void EnqueueOrderForChar(World world, CharacterId c, SimCommand command)
    {
        if (world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            MpBridge.SetCommandSeat(command, MpBridge.SeatIdForFaction(world, cold.Faction, cold.SquadId));
        world.Commands.Enqueue(command);
    }

    /// <summary>
    /// Stamps a controlling seat for <paramref name="chars"/> (all belonging to the same town faction) onto <paramref name="command"/> and enqueues it.
    /// </summary>
    static void EnqueueOrderForChars(World world, IReadOnlyList<CharacterId> chars, SimCommand command)
    {
        for (int i = 0; i < chars.Count; i++)
        {
            if (world.Characters.TryResolveNext(chars[i], out int slot) && world.Characters.Cold(slot) is { } cold)
            {
                MpBridge.SetCommandSeat(command, MpBridge.SeatIdForFaction(world, cold.Faction, cold.SquadId));
                break;
            }
        }
        world.Commands.Enqueue(command);
    }

    /// <summary>
    /// The seat info for <paramref name="command"/>, falling back to seat 0 when unknown.
    /// </summary>
    internal static MpBridge.SeatInfo SeatOf(World world, SimCommand? command) =>
        MpBridge.SeatOfOrHost(world, command);

    /// <summary>
    /// A short prefix naming the acting player in multiplayer (<c>"Alice: "</c>), or empty in single-player, for Town News accountability.
    /// </summary>
    internal static string ActorPrefix(World world, SimCommand command)
    {
        if (MpBridge.SeatCount(world) <= 1) return "";
        var seat = MpBridge.TrySeatOf(world, command);
        return seat is null || seat.Value.Id == 0 ? "" : $"{seat.Value.Name}: ";
    }

    /// <summary>
    /// Whether <paramref name="command"/>'s sending seat belongs to <paramref name="ownerFaction"/> and has permission to manage a town (Owner or
    /// Leader, or Member when <paramref name="allowMembers"/> is true). Seat 0 (local single-player / server-internal) is always allowed for its own
    /// faction.
    /// </summary>
    internal static bool SeatCanManage(World world, SimCommand command, int ownerFaction, bool allowMembers)
    {
        if (MpBridge.TrySeatOf(world, command) is not { } seat) return false;
        if (!seat.FactionExists || seat.FactionIndex != ownerFaction) return false;
        if (seat.Id == 0) return true;
        return seat.Leads || allowMembers;
    }

    /// <summary>
    /// Whether <paramref name="command"/>'s sending seat may control <paramref name="character"/>'s squad (checked for player-controlled characters
    /// so a teammate cannot settle, appoint, or move someone from a squad they do not control).
    /// </summary>
    internal static bool SeatMayControlCharacter(World world, SimCommand command, CharacterId character)
    {
        if (MpBridge.TrySeatOf(world, command) is not { } seat) return false;
        if (!world.Characters.TryResolveNext(character, out int slot) || world.Characters.Cold(slot) is not { } cold) return false;
        if (cold.Faction != seat.FactionIndex) return false;
        if (seat.Id == 0) return true;
        if (world.Squads.Find(cold.SquadId) is { Independent: true }) return true;
        return seat.MayControl(cold.SquadId);
    }

    /// <summary>
    /// Static entry point for <c>ModContext.RegisterCommand</c>'s admission predicate: routes to the world's <see cref="FiefdomSystem"/> instance.
    /// </summary>
    internal static bool AllowForWorld(World world, SimCommand command) =>
        s_byWorld.TryGetValue(world, out var sys) && sys.AllowCommand(world, command);

    /// <summary>
    /// Whether <paramref name="command"/>'s sending seat is allowed to execute <paramref name="command"/> against <paramref name="world"/>. Used as
    /// both the network <c>RegisterCommand</c> admission check and the server-side guard in <see cref="ApplyCommands"/>.
    /// </summary>
    internal bool AllowCommand(World world, SimCommand command)
    {
        if (MpBridge.TrySeatOf(world, command) is not { FactionExists: true } seat) return false;
        if (seat.Id == 0) return true;

        bool leads = seat.Leads;

        // Role-restricted leadership policy: only Owner or Leader may change member management permissions or turn a town on/off.
        switch (command)
        {
            case SetAllowMembersManage am:
                return TownOwnedBySeat(world, am.Town, seat) && leads;

            case SetTown st:
                return TownOwnedBySeat(world, st.Town, seat) && leads;

            case SetCityProperty cp:
                return CanToggleCityProperty(world, cp, seat);
            case SetPublicTownJobs ptj:
                return TownManageableBySeat(world, ptj.Town, seat);

            case SetRule sr:
                return SiteManageableBySeat(world, sr.Site, seat);
            case SetMark sm:
                return SiteManageableBySeat(world, sm.Site, seat);
            case SetLiving sl:
                return SiteManageableBySeat(world, sl.Site, seat);
            case SetDuty sd:
                return SiteManageableBySeat(world, sd.Site, seat);
            case SetSells ss:
                return SiteManageableBySeat(world, ss.Site, seat);
            case SetBuySurplus sb:
                return SiteManageableBySeat(world, sb.Site, seat);
            case SetCosmeticPost scp:
                return SiteManageableBySeat(world, scp.Site, seat);
            case SetBedForbidden sbf:
                return SiteManageableBySeat(world, sbf.Site, seat);
            case ToggleBedOwner tbo:
                return SiteManageableBySeat(world, tbo.Site, seat);
            case ClearBedOwners cbo:
                return SiteManageableBySeat(world, cbo.Site, seat);

            // Per-character town commands: check the resident's / animal's / slave's town.
            case EvictResident er:
                return ResidentManageableBySeat(world, er.Character, seat, er.LastingId);
            case ReclaimResident rr:
                return ResidentManageableBySeat(world, rr.Character, seat);
            case ReleaseGuard rg:
                return ResidentManageableBySeat(world, rg.Character, seat, rg.LastingId);
            case ClearPost cp:
                return ResidentManageableBySeat(world, cp.Character, seat, cp.LastingId);
            case SetShift sh:
                return ResidentManageableBySeat(world, sh.Character, seat);
            case ReclaimAnimal ra:
                return AnimalManageableBySeat(world, ra.Animal, seat);
            case EvictAnimal ea:
                return AnimalManageableBySeat(world, ea.Animal, seat);

            // Character-targeting commands that also take a player-controlled character: verify squad control too.
            case SettleMember smem:
                return TownManageableBySeat(world, smem.Town, seat) && SeatMayControlCharacter(world, command, smem.Character);
            case AppointSteward ast:
                return TownManageableBySeat(world, ast.Town, seat) && (ast.Character.IsNone || SeatMayControlCharacter(world, command, ast.Character));
            case AppointCaptain acap:
                return TownManageableBySeat(world, acap.Town, seat) && (acap.Character.IsNone || SeatMayControlCharacter(world, command, acap.Character));
            case SetUniform su:
                return TownManageableBySeat(world, su.Town, seat);
            case SetJobUniform sju:
                return TownManageableBySeat(world, sju.Town, seat);

            // Hiring: talking is open to any faction member (to inspect); actually spending faction money to hire requires management permission.
            case StartHireTalk ht:
                return ResidentFactionMatchesSeat(world, ht.Resident, seat);
            case CloseHireTalk:
                return true;
            case HireResident hr:
                return ResidentManageableBySeat(world, hr.Resident, seat);

            // Settler arrival groups (keyed by serial).
            case AnswerGroup ag:
                return _groups.TryGetValue(ag.Serial, out var grp) && TownKeyManageableBySeat(world, grp.Town, seat);

            // Job titles: custom jobs are scoped to their owning town; shared job titles follow the faction's leader/member rules.
            case SetJobTitle jt:
            {
                string normKey = NormalizeTitleKey(jt.TitleKey ?? "");
                if (normKey.StartsWith(CustomJobLine, StringComparison.Ordinal))
                    return CustomJobManageableBySeat(world, normKey[CustomJobLine.Length..], seat);
                return leads || AnyOwnedTownAllowsMembers(world, seat.FactionIndex);
            }

            // Custom job commands keyed by job id.
            case CreateCustomJob ccj:
                return TownManageableBySeat(world, ccj.Town, seat);
            case ApplyCustomJobPreset acjp:
                return TownManageableBySeat(world, acjp.Town, seat);
            case BatchSetTownStock bsts:
                return !string.IsNullOrEmpty(bsts.BuildingSite)
                    ? SiteManageableBySeat(world, bsts.BuildingSite, seat)
                    : TownManageableBySeat(world, bsts.Town, seat);
            case SetBoxNeverSell sbns:
                return SiteManageableBySeat(world, sbns.Site, seat);
            case SetReserveFloor srf:
                return TownManageableBySeat(world, srf.Town, seat);
            case RenameCustomJob rcj:
                return CustomJobManageableBySeat(world, rcj.JobId, seat);
            case SetCustomJobCapacity scjc:
                return CustomJobManageableBySeat(world, scjc.JobId, seat);
            case SetCustomJobGuardClass scjg:
                return CustomJobManageableBySeat(world, scjg.JobId, seat);
            case SetCustomJobStewardFills scjs:
                return CustomJobManageableBySeat(world, scjs.JobId, seat);
            case AddCustomJobDuty acjd:
                return CustomJobManageableBySeat(world, acjd.JobId, seat);
            case RemoveCustomJobDuty rcjd:
                return CustomJobManageableBySeat(world, rcjd.JobId, seat);
            case MoveCustomJobDuty mcjd:
                return CustomJobManageableBySeat(world, mcjd.JobId, seat);
            case DeleteCustomJob dcj:
                return CustomJobManageableBySeat(world, dcj.JobId, seat);
            case AddCustomJobWorker acjw:
                return TownManageableBySeat(world, acjw.Town, seat);
            case RemoveCustomJobWorker rcjw:
                return TownManageableBySeat(world, rcjw.Town, seat);

            // Town-numbered commands.
            case SetOpen c: return TownManageableBySeat(world, c.Town, seat);
            case SetCap c: return TownManageableBySeat(world, c.Town, seat);
            case SetPace c: return TownManageableBySeat(world, c.Town, seat);
            case SetAllowHarmed c: return TownManageableBySeat(world, c.Town, seat);
            case SetRaceBlocked c: return TownManageableBySeat(world, c.Town, seat);
            case SetAttackOnSight c: return TownManageableBySeat(world, c.Town, seat);
            case SetFactionAttack c: return TownManageableBySeat(world, c.Town, seat);
            case SetEnslavePolicy c: return TownManageableBySeat(world, c.Town, seat);
            case SetRecruitPolicy c: return TownManageableBySeat(world, c.Town, seat);
            case SetAutoCageHostiles c: return TownManageableBySeat(world, c.Town, seat);
            case SetCiviliansJoinFights c: return TownManageableBySeat(world, c.Town, seat);
            case SetLocalResidentLife c: return TownManageableBySeat(world, c.Town, seat);
            case SetTownEconomy c: return TownManageableBySeat(world, c.Town, seat);
            case SetTownPolicy c: return TownManageableBySeat(world, c.Town, seat);
            case FreeTownSlave c: return TownManageableBySeat(world, c.Town, seat);
            case SetSentence c: return TownManageableBySeat(world, c.Town, seat);
            case SetLawPolicy c: return TownManageableBySeat(world, c.Town, seat);
            case ResolveCrime c: return TownManageableBySeat(world, c.Town, seat);
            case SetTraderDestination c: return TownManageableBySeat(world, c.Town, seat);
            case SetTraderGoods c: return TownManageableBySeat(world, c.Town, seat);
            case SetTraderQualityCap c: return TownManageableBySeat(world, c.Town, seat);
            case ClearTraderSalesHistory c: return TownManageableBySeat(world, c.Town, seat);
            case SetIncinerateFilter c: return TownManageableBySeat(world, c.Town, seat);
            case ToggleDisposalBox c: return TownManageableBySeat(world, c.Town, seat);
            case SetPrisonerConvoyRules c: return TownManageableBySeat(world, c.Town, seat);
            case SetAnimalCap c: return TownManageableBySeat(world, c.Town, seat);
            case SetAnimalRole c: return TownManageableBySeat(world, c.Town, seat);
            case SetGuardCaravan c: return TownManageableBySeat(world, c.Town, seat);
            case ArrangeCaravans c: return TownManageableBySeat(world, c.Town, seat);
            case SetCaravanApproved c: return TownManageableBySeat(world, c.Town, seat);
            case SetCaravanRoute c: return TownManageableBySeat(world, c.Town, seat);
            case SetCaptiveTransfer c:
                if (!TownManageableBySeat(world, c.Town, seat) || c.Town < 0) return false;
                if (string.IsNullOrWhiteSpace(c.DestTownKey)) return true;
                return FindTown(world, c.DestTownKey.Trim()) is { } cdt && !IsCityProperty(cdt) && TownManageableBySeat(world, cdt.Number, seat);
            case SetOverflowPrisonerTown c:
                if (!TownManageableBySeat(world, c.Town, seat) || c.Town < 0) return false;
                if (string.IsNullOrWhiteSpace(c.DestTownKey)) return true;
                return FindTown(world, c.DestTownKey.Trim()) is { } odt && !IsCityProperty(odt) && TownManageableBySeat(world, odt.Number, seat);
            case RelocateResident rr:
                if (!TownManageableBySeat(world, rr.Town, seat)) return false;
                if (string.IsNullOrWhiteSpace(rr.DestTownKey)) return true;
                return FindTown(world, rr.DestTownKey.Trim()) is { } dt && TownManageableBySeat(world, dt.Number, seat);
            case SetAnimalCaravan c: return TownManageableBySeat(world, c.Town, seat);
            case SetPatrolRoad c: return TownManageableBySeat(world, c.Town, seat);
            case SetRoadGuardPatrol c: return TownManageableBySeat(world, c.Town, seat);
            case ArrangePatrols c: return TownManageableBySeat(world, c.Town, seat);
            case SetPatrolsDefend c: return TownManageableBySeat(world, c.Town, seat);
            case AddWorker c: return TownManageableBySeat(world, c.Town, seat);
            case RemoveWorker c: return TownManageableBySeat(world, c.Town, seat);
            case SetLineHours c: return TownManageableBySeat(world, c.Town, seat);
            case SetLinePlaces c: return TownManageableBySeat(world, c.Town, seat);
            case SetLineHidden c: return TownManageableBySeat(world, c.Town, seat);
            case PutIdleToWork c: return TownManageableBySeat(world, c.Town, seat);
            case AssignPost c: return TownManageableBySeat(world, c.Town, seat);

            // Debug / testing / external mod API commands: never allowed from a regular remote player seat.
            default:
                return false;
        }
    }

    bool TownOwnedBySeat(World world, int townNumber, MpBridge.SeatInfo seat) =>
        FindTownByNumber(world, townNumber) is { } town && town.Owner == seat.FactionIndex;

    bool TownManageableBySeat(World world, int townNumber, MpBridge.SeatInfo seat)
    {
        if (FindTownByNumber(world, townNumber) is not { } town || !IsFiefdom(world, town)) return false;
        if (town.Owner != seat.FactionIndex) return false;
        if (seat.Leads) return true;
        return KeyOf(town) is { } key && _towns.TryGetValue(key, out var state) && state.AllowMembersManage;
    }

    bool TownKeyManageableBySeat(World world, string townKey, MpBridge.SeatInfo seat)
    {
        if (FindTown(world, townKey) is { } town)
            return TownManageableBySeat(world, town.Number, seat);
        return false;
    }

    bool SiteManageableBySeat(World world, string siteId, MpBridge.SeatInfo seat)
    {
        if (FindSiteOrShell(world, siteId) is not { } site || site.Owner != seat.FactionIndex) return false;
        return TownManageableBySeat(world, TownOf(world, site), seat);
    }

    bool ResidentFactionMatchesSeat(World world, CharacterId character, MpBridge.SeatInfo seat)
    {
        if (!world.Characters.TryResolveNext(character, out int slot) || world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return false;
        return _residents.TryGetValue(cold.LastingId.Value, out var res) && TownOwnerIndex(world, res.Town) == seat.FactionIndex;
    }

    bool ResidentManageableBySeat(World world, CharacterId character, MpBridge.SeatInfo seat, ulong fallbackId = 0)
    {
        ulong id = ResidentLasting(world, character, fallbackId);
        return id != 0 && _residents.TryGetValue(id, out var res) && TownKeyManageableBySeat(world, res.Town, seat);
    }

    bool AnimalManageableBySeat(World world, CharacterId animal, MpBridge.SeatInfo seat)
    {
        if (!world.Characters.TryResolveNext(animal, out int slot) || world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return false;
        return _animals.TryGetValue(cold.LastingId.Value, out var a) && TownKeyManageableBySeat(world, a.Town, seat);
    }

    bool CustomJobManageableBySeat(World world, string jobId, MpBridge.SeatInfo seat) =>
        _customJobs.TryGetValue(jobId, out var job) && TownKeyManageableBySeat(world, job.Town, seat);

    bool AnyOwnedTownAllowsMembers(World world, int factionIndex)
    {
        foreach (var (town, state) in LiveTowns(world))
            if (town.Owner == factionIndex && state.AllowMembersManage)
                return true;
        return false;
    }

    /// <summary>
    /// Applies <see cref="SetAllowMembersManage"/> to a Fiefdom town.
    /// </summary>
    void ApplySetAllowMembersManage(World world, SetAllowMembersManage command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (state.AllowMembersManage == command.Allow) return;
        state.AllowMembersManage = command.Allow;
        state.Tell(world.GameHours, $"{ActorPrefix(world, command)}member town management {(command.Allow ? "allowed" : "restricted to leaders")}");
        _dirty = true;
    }

    /// <summary>
    /// Applies <see cref="SetAutoCageHostiles"/> to a Fiefdom town.
    /// </summary>
    void ApplySetAutoCageHostiles(World world, SetAutoCageHostiles command)
    {
        if (world.Buildings.FindTown(command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (state.AutoCageHostiles == command.On) return;
        state.AutoCageHostiles = command.On;
        state.Tell(world.GameHours, $"{ActorPrefix(world, command)}auto-caging hostiles {(command.On ? "enabled" : "disabled")}");
        _dirty = true;
    }

    /// <summary>
    /// Applies <see cref="SetCiviliansJoinFights"/> to a Fiefdom town and immediately updates resident Passive flags.
    /// </summary>
    void ApplySetCiviliansJoinFights(World world, SetCiviliansJoinFights command)
    {
        if (world.Buildings.FindTown(command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (state.CiviliansJoinFights == command.On) return;
        state.CiviliansJoinFights = command.On;
        SyncCivilianPassive(world, key);
        state.Tell(world.GameHours, $"{ActorPrefix(world, command)}non-guards {(command.On ? "now join fights" : "now stay out of fights")}");
        _dirty = true;
    }

    /// <summary>
    /// Cage filters that threw in this world (disabled for the rest of the world so a faulty companion mod never breaks Fiefdom).
    /// </summary>
    readonly HashSet<string> _brokenCageFilters = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether Fiefdom may use cage building <paramref name="cageSiteId"/> (picking it for a captive, or sentencing, enslaving, releasing, or
    /// feeding its occupant). Fast no-op when no external cage filter is registered.
    /// </summary>
    internal bool CageAllowed(World world, string cageSiteId)
    {
        if (!FiefdomApi.HasCageFilters || string.IsNullOrEmpty(cageSiteId)) return true;
        string? buildingId = CageBuildingOf(world, cageSiteId)?.Id;
        foreach (var (id, allows) in FiefdomApi.SnapshotCageFilters())
        {
            if (_brokenCageFilters.Contains(id)) continue;
            try
            {
                if (!allows(world, cageSiteId)) return false;
                if (buildingId is not null && !string.Equals(buildingId, cageSiteId, StringComparison.Ordinal) && !allows(world, buildingId))
                    return false;
            }
            catch (Exception e)
            {
                _brokenCageFilters.Add(id);
                Log($"cage filter '{id}' threw and was disabled for this world: {e.Message}");
            }
        }
        return true;
    }

    /// <summary>
    /// Town areas, bed filters and resident filters that threw in this world (disabled for the rest of the world, as cage filters are).
    /// </summary>
    readonly HashSet<string> _brokenTownAreas = new(StringComparer.Ordinal);
    readonly HashSet<string> _brokenBedFilters = new(StringComparer.Ordinal);
    readonly HashSet<string> _brokenResidentFilters = new(StringComparer.Ordinal);

    /// <summary>
    /// What other mods' town areas say of <paramref name="at"/>: inside <paramref name="town"/>, neither in nor near it, or null when the town's
    /// radius decides. Fast no-op when none is registered.
    /// </summary>
    bool? AskTownArea(World world, Vector3 at, PlayerTown town)
    {
        if (!FiefdomApi.HasTownAreas || KeyOf(town) is not { } key) return null;
        foreach (var (id, contains) in FiefdomApi.TownAreas)
        {
            if (_brokenTownAreas.Contains(id)) continue;
            try
            {
                if (contains(world, key, at) is { } inside) return inside;
            }
            catch (Exception e)
            {
                _brokenTownAreas.Add(id);
                Log($"town area '{id}' threw and was disabled for this world: {e.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// The squared distance on the ground from <paramref name="town"/>'s centre, for deciding who is in or near it: as another mod's town area
    /// has it, someone it takes in is never farther than the radius, and someone it leaves out is out of any reach.
    /// </summary>
    float TownDist2(World world, Vector3 at, PlayerTown town)
    {
        float d2 = Vector2.DistanceSquared(new(at.X, at.Z), Centre(town));
        return AskTownArea(world, at, town) switch
        {
            true => MathF.Min(d2, town.Radius * town.Radius),
            false => float.MaxValue,
            null => d2,
        };
    }

    /// <summary>The square root of <see cref="TownDist2"/>.</summary>
    float TownDist(World world, Vector3 at, PlayerTown town) => MathF.Sqrt(TownDist2(world, at, town));

    /// <summary>
    /// Whether Fiefdom may take on the person with lasting id <paramref name="lid"/> (0, no lasting id yet: always).
    /// </summary>
    bool PersonAllowed(World world, ulong lid) =>
        !FiefdomApi.HasResidentFilters || lid == 0
            || FiltersAllow(world, lid, FiefdomApi.ResidentFilters, _brokenResidentFilters, "resident");

    /// <inheritdoc cref="PersonAllowed(World, ulong)"/>
    bool PersonAllowed(World world, CharacterCold cold) => PersonAllowed(world, cold.LastingId.IsNone ? 0 : cold.LastingId.Value);

    /// <summary>
    /// Asks every filter not in <paramref name="broken"/>; one that throws goes there and no longer counts.
    /// </summary>
    static bool FiltersAllow<T>(World world, T what, (string Id, Func<World, T, bool> Allows)[] filters, HashSet<string> broken, string kind)
    {
        foreach (var (id, allows) in filters)
        {
            if (broken.Contains(id)) continue;
            try
            {
                if (!allows(world, what)) return false;
            }
            catch (Exception e)
            {
                broken.Add(id);
                Log($"{kind} filter '{id}' threw and was disabled for this world: {e.Message}");
            }
        }
        return true;
    }

    /// <summary>Whether guards and jailors may automatically haul downed hostiles into cages in <paramref name="state"/>.</summary>
    internal static bool AutoCagingAllowed(TownState state) => state.AutoCageHostiles && !FiefdomApi.IsAutoCagingSuppressed;

    /// <summary>Whether town stewards may automatically sentence caged prisoners.</summary>
    internal static bool StewardSentencingAllowed => !FiefdomApi.IsStewardSentencingSuppressed;

    /// <summary>Whether jailors may enslave and work caged prisoners in <paramref name="state"/>.</summary>
    internal static bool SlaveryAllowed(TownState state) => state.EnslavePrisoners && !FiefdomApi.IsSlaverySuppressed;

    #endregion
}
