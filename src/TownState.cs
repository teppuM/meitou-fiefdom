namespace Fiefdom;

/// <summary>
/// How fast settlers come, against the pull score's pace.
/// </summary>
public enum ArrivalPace : byte
{
    /// <summary>
    /// Half as often.
    /// </summary>
    Slow = 0,
    /// <summary>
    /// The pull score's pace.
    /// </summary>
    Normal = 1,
    /// <summary>
    /// Twice as often.
    /// </summary>
    Fast = 2,
}

/// <summary>
/// One Fiefdom town's own state, kept in the mod's save data under the town's key (the value of its tag on the outpost, which stays the same
/// across loads where the outpost's number does not): the player's settler settings, the steward, when the next group is due, and the town's
/// recent news. Changed only in the system's serial steps.
/// </summary>
public sealed class TownState
{
    /// <summary>
    /// The default population cap: a safety valve for performance, not a design limit.
    /// </summary>
    public const int DefaultCap = 60;

    /// <summary>
    /// The most lines the town's news keeps.
    /// </summary>
    public const int NewsLines = 40;

    /// <summary>
    /// The town's key (its tag's value).
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// Whether settlers may come (Open) or not (Closed). Closed when the town is made.
    /// </summary>
    public bool Open { get; set; }

    /// <summary>
    /// The most residents the town takes.
    /// </summary>
    public int Cap { get; set; } = DefaultCap;

    /// <summary>
    /// How fast settlers come.
    /// </summary>
    public ArrivalPace Pace { get; set; } = ArrivalPace.Normal;

    /// <summary>
    /// Whether settlers the town's weather would hurt may come.
    /// </summary>
    public bool AllowHarmed { get; set; }

    /// <summary>
    /// The races the player keeps out wholly (RACE string ids). Every race not here or in <see cref="BlockedRaceSexes"/> may settle, so races
    /// other mods add are welcome until the player says otherwise.
    /// </summary>
    public SortedSet<string> BlockedRaces { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Partial-sex settler blocks for two-sex races (RACE string id -> Male or Female kept out; whole-race blocks stay in
    /// <see cref="BlockedRaces"/> for full backward compatibility; saved in format 38).
    /// </summary>
    public SortedDictionary<string, SexMask> BlockedRaceSexes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Partial-sex attack-on-sight rules for two-sex races (RACE string id -> Male or Female attacked on sight; whole-race marks stay in
    /// <see cref="AttackOnSight"/> for full backward compatibility; saved in format 38).
    /// </summary>
    public SortedDictionary<string, SexMask> AttackRaceSexes { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether any settler race or race-sex block is active in this town.</summary>
    public bool HasAnyBlockedRace => BlockedRaces.Count > 0 || BlockedRaceSexes.Count > 0;

    /// <summary>Whether any race or race-sex attack-on-sight rule is active in this town.</summary>
    public bool HasAnyAttackRace => AttackOnSight.Count > 0 || AttackRaceSexes.Count > 0;

    /// <summary>The settler blocked mask for <paramref name="raceId"/> (<see cref="SexMask.None"/> means all welcome).</summary>
    public SexMask BlockedMaskOf(string raceId) =>
        BlockedRaces.Contains(raceId) ? SexMask.Both : BlockedRaceSexes.GetValueOrDefault(raceId);

    /// <summary>The attack-on-sight mask for <paramref name="raceId"/> (<see cref="SexMask.None"/> means leave be).</summary>
    public SexMask AttackMaskOf(string raceId) =>
        AttackOnSight.Contains(raceId) ? SexMask.Both : AttackRaceSexes.GetValueOrDefault(raceId);

    /// <summary>Sets the settler blocked mask for <paramref name="raceId"/>, keeping whole-race blocks in <see cref="BlockedRaces"/>.</summary>
    public bool SetBlockedMask(string raceId, SexMask mask)
    {
        mask = SettlerData.NormalizeMask(raceId, mask);
        if (BlockedMaskOf(raceId) == mask) return false;
        if (mask == SexMask.Both)
        {
            BlockedRaces.Add(raceId);
            BlockedRaceSexes.Remove(raceId);
        }
        else if (mask == SexMask.None)
        {
            BlockedRaces.Remove(raceId);
            BlockedRaceSexes.Remove(raceId);
        }
        else
        {
            BlockedRaces.Remove(raceId);
            BlockedRaceSexes[raceId] = mask;
        }
        return true;
    }

    /// <summary>Sets the attack-on-sight mask for <paramref name="raceId"/>, keeping whole-race marks in <see cref="AttackOnSight"/>.</summary>
    public bool SetAttackMask(string raceId, SexMask mask)
    {
        mask = SettlerData.NormalizeMask(raceId, mask);
        if (AttackMaskOf(raceId) == mask) return false;
        if (mask == SexMask.Both)
        {
            AttackOnSight.Add(raceId);
            AttackRaceSexes.Remove(raceId);
        }
        else if (mask == SexMask.None)
        {
            AttackOnSight.Remove(raceId);
            AttackRaceSexes.Remove(raceId);
        }
        else
        {
            AttackOnSight.Remove(raceId);
            AttackRaceSexes[raceId] = mask;
        }
        return true;
    }

    /// <summary>
    /// The steward's lasting id (0: none).
    /// </summary>
    public ulong Steward { get; set; }

    /// <summary>
    /// The guard captain's lasting id (0: none).
    /// </summary>
    public ulong Captain { get; set; }

    /// <summary>
    /// The guard uniform, one "slot|record" entry per piece (an equipment section, or "weapon"), in order; empty: guards wear their own.
    /// </summary>
    public List<string> Uniform { get; } = [];

    /// <summary>
    /// Per-job uniforms for non-guard town jobs and enslaved workers, keyed by uniform key (each work line's title key, or "slave"), each holding
    /// "slot|record" entries in order (saved in format 21).
    /// </summary>
    public SortedDictionary<string, List<string>> JobUniforms { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether regular faction Members (not just the faction Owner and Leaders) may manage this town in multiplayer (default false; saved in
    /// format 35).
    /// </summary>
    public bool AllowMembersManage { get; set; }

    /// <summary>
    /// Whether town guards and jailors automatically haul downed hostiles into free cages in town (default true; saved in format 35). Switching
    /// this off leaves corpse disposal intact while keeping cages free for the player or other prisoner mods.
    /// </summary>
    public bool AutoCageHostiles { get; set; } = true;

    /// <summary>
    /// Whether non-guard townspeople (workers, merchants, porters, unemployed residents) run to join fights in town (default false; saved in
    /// format 39). When off, non-guards keep the Passive order so they stay at work while guards, turret gunners, and patrols handle fights.
    /// </summary>
    public bool CiviliansJoinFights { get; set; }

    /// <summary>
    /// The game hour the next group is due (NaN: not worked out yet).
    /// </summary>
    public double NextArrival { get; set; } = double.NaN;

    /// <summary>
    /// The game hour the next visitors are due (NaN: not worked out yet).
    /// </summary>
    public double NextVisit { get; set; } = double.NaN;

    /// <summary>
    /// When the next trader caravan from the region is due, in game hours (NaN: not yet set; saved in format 34).
    /// </summary>
    public double NextCaravan { get; set; } = double.NaN;

    /// <summary>
    /// The town's recent news, oldest first: who came and why, who left, who died.
    /// </summary>
    public List<string> News { get; } = [];

    /// <summary>
    /// The game hours at which residents of this town were killed, for the pull score (only the last few days are kept).
    /// </summary>
    public List<double> Killings { get; } = [];

    /// <summary>
    /// The game hours at which residents left the town hungry, for the pull score (only the last few days are kept).
    /// </summary>
    public List<double> Leavings { get; } = [];

    /// <summary>
    /// The races (people or animals) the town's guards attack on sight inside the town (RACE string ids).
    /// </summary>
    public SortedSet<string> AttackOnSight { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The races of everyone not of the player's faction seen in or near the town lately, with the game hour last seen (for the Policies tab).
    /// </summary>
    public SortedDictionary<string, double> Seen { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The factions the town's guards attack on sight inside the town, whatever their race (FACTION string ids; saved in format 33).
    /// </summary>
    public SortedSet<string> AttackFactions { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The factions of everyone not of the player's faction seen in or near the town lately, with the game hour last seen (for the Policies
    /// tab; saved in format 33).
    /// </summary>
    public SortedDictionary<string, double> SeenFactions { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Town policy: when on, town jailors shackle and enslave non-player prisoners held in the town's cages (saved in format 18).
    /// </summary>
    public bool EnslavePrisoners { get; set; }

    /// <summary>
    /// Town policy: when on, unsentenced eligible caged prisoners are marked for recruitment by jailors (saved in format 45).
    /// </summary>
    public bool RecruitPrisoners { get; set; }

    /// <summary>
    /// Destination NPC town id for town traders (empty: nearest friendly town; saved in format 18).
    /// </summary>
    public string TraderDestination { get; set; } = "";

    /// <summary>
    /// Goods categories exported by town traders from town stock above reserve (saved in format 18).
    /// </summary>
    public Goods TraderGoods { get; set; } = FiefdomSystem.DefaultTraderGoods;

    /// <summary>
    /// Maximum number of town animals in this town (0: no animals; saved in format 22).
    /// </summary>
    public int AnimalCap { get; set; }

    /// <summary>
    /// Town Law policy for caught internal resident crimes (saved in format 30).
    /// </summary>
    public LawPolicy Law { get; set; } = LawPolicy.NotifyOnly;

    /// <summary>
    /// What happens to people of a race the town attacks on sight once they are down (RACE string id; only fates other than
    /// <see cref="DownedFate.Cage"/> are kept; saved in format 36).
    /// </summary>
    public SortedDictionary<string, DownedFate> RaceFates { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What happens to people of a faction the town attacks on sight once they are down (FACTION string id; only fates other than
    /// <see cref="DownedFate.Cage"/> are kept; saved in format 36).
    /// </summary>
    public SortedDictionary<string, DownedFate> FactionFates { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The sentence given to prisoners nobody has sentenced while the town has no steward: <see cref="Sentence.Keep"/> holds them indefinitely
    /// (the behaviour before the policy existed, and the default); saved in format 36.
    /// </summary>
    public Sentence NoStewardSentence { get; set; } = Sentence.Keep;

    /// <summary>
    /// What the town does with a slave who ran off and is caught again (saved in format 36).
    /// </summary>
    public RunawayRule Runaways { get; set; } = RunawayRule.BringBack;

    /// <summary>
    /// The days of work after which a slave goes free (0: never; saved in format 36).
    /// </summary>
    public int FreeAfterDays { get; set; }

    /// <summary>
    /// What porters strip from attackers lying in town (saved in format 36).
    /// </summary>
    public LootRule Loot { get; set; } = LootRule.Off;

    /// <summary>
    /// Per-town worker shift wage override in cats (null: use global setting; saved in format 39).
    /// </summary>
    public int? WorkerWageOverride { get; set; }

    /// <summary>
    /// Per-town daily guard wage override in cats (null: use global setting; saved in format 39).
    /// </summary>
    public int? GuardWageOverride { get; set; }

    /// <summary>
    /// Per-town overnight inn bed price override in cats (null: use global setting; saved in format 39).
    /// </summary>
    public int? InnPriceOverride { get; set; }

    /// <summary>
    /// Optional sister Fiefdom town key receiving automatic overflow prisoner and slave transfers when this town's cages are full (saved in format 42).
    /// </summary>
    public string OverflowPrisonerTown { get; set; } = "";

    /// <summary>
    /// Whether built-in local resident life (circular meal purchases at staffed food counters or open NPC town shops and off-shift evening public
    /// seating) runs in this town (default true; saved in format 43).
    /// </summary>
    public bool LocalResidentLife { get; set; } = true;

    /// <summary>
    /// For scoped City Properties: whether standing outdoor public operable town machines in the host NPC settlement (such as public farms and
    /// wells) are listed as assignable work posts and included in town farming (default true; saved in format 47).
    /// </summary>
    public bool PublicTownJobs { get; set; } = true;

    /// <summary>
    /// One itemized sale completed by a town caravan trader at a friendly NPC shop (saved in format 46).
    /// </summary>
    public sealed record TraderSaleEntry(
        string ItemRecord,
        string ItemName,
        int Quantity,
        byte GradeBucket,
        long CatsEarned,
        string TraderName,
        int CaravanNumber,
        string ShopName,
        string DestinationName,
        int Day,
        float Hour);

    /// <summary>
    /// Maximum number of itemized caravan sales retained per town.
    /// </summary>
    public const int MaxTraderSalesHistory = 60;

    /// <summary>
    /// Work-line keys hidden by the player from the Work tab and skipped by automatic staffing while hidden (saved in format 46).
    /// </summary>
    public SortedSet<string> HiddenLines { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Bounded FIFO ledger of itemized caravan sales completed at friendly NPC shops (saved in format 46).
    /// </summary>
    public List<TraderSaleEntry> TraderSales { get; } = [];

    /// <summary>
    /// Item categories permitted to be burned by Item Furnace workers or the Incinerate custom duty (default None; saved in format 46).
    /// </summary>
    public IncinerateCategory IncinerateCategories { get; set; } = IncinerateCategory.None;

    /// <summary>
    /// Maximum gear quality bucket (0..5) allowed to be burned by Item Furnace workers (default 1 = Shoddy; saved in format 46).
    /// </summary>
    public byte IncinerateMaxGrade { get; set; } = 1;

    /// <summary>
    /// Custom per-pool/category minimum reserve floors in Town Stock ("food", "medkits", "robotkits", "Weapons", "Armour", "Robotics", "Drugs", "Bags", "Other"; saved in format 46).
    /// </summary>
    public SortedDictionary<string, int> CategoryReserveFloors { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Custom per-item minimum reserve floors in Town Stock, keyed by item record id (saved in format 46).
    /// </summary>
    public SortedDictionary<string, int> ItemReserveFloors { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Maximum weapon/crossbow quality bucket (0..5) NPC caravan traders may export from Town Stock (default 5 = all; saved in format 46).
    /// </summary>
    public byte TraderMaxWeaponGrade { get; set; } = 5;

    /// <summary>
    /// Maximum armor quality bucket (0..5) NPC caravan traders may export from Town Stock (default 5 = all; saved in format 46).
    /// </summary>
    public byte TraderMaxArmourGrade { get; set; } = 5;

    /// <summary>
    /// Minimum captive headcount (1..16) required before a prisoner transfer convoy departs (default 1; saved in format 46).
    /// </summary>
    public int PrisonerConvoyMinBatch { get; set; } = 1;

    /// <summary>
    /// When true and an overflow prison camp is set, forward all eligible local captives immediately instead of waiting for cages to fill (saved in format 46).
    /// </summary>
    public bool ForwardAllPrisoners { get; set; }

    /// <summary>
    /// Appends an itemized caravan sale, merging with the tail entry when the same caravan sold the same item/grade at the same shop within 0.05 game hours.
    /// </summary>
    public void RecordTraderSale(TraderSaleEntry entry)
    {
        if (entry.Quantity <= 0) return;
        if (TraderSales.Count > 0)
        {
            var last = TraderSales[^1];
            if (last.ItemRecord == entry.ItemRecord
                && last.GradeBucket == entry.GradeBucket
                && last.CaravanNumber == entry.CaravanNumber
                && last.TraderName == entry.TraderName
                && last.ShopName == entry.ShopName
                && last.DestinationName == entry.DestinationName
                && last.Day == entry.Day
                && MathF.Abs(last.Hour - entry.Hour) <= 0.05f)
            {
                TraderSales[^1] = last with
                {
                    Quantity = last.Quantity + entry.Quantity,
                    CatsEarned = last.CatsEarned + entry.CatsEarned,
                };
                return;
            }
        }
        TraderSales.Add(entry);
        if (TraderSales.Count > MaxTraderSalesHistory)
            TraderSales.RemoveRange(0, TraderSales.Count - MaxTraderSalesHistory);
    }

    /// <summary>
    /// Adds a fixed line to the news, dropping the oldest past <see cref="NewsLines"/>. Stored in English and translated when shown
    /// (<see cref="FiefdomText.ShowNews"/>).
    /// </summary>
    public void Tell(double hours, string line) => AddNews(FiefdomText.EncodeNews(DayOf(hours), line, []));

    /// <summary>
    /// Adds a line written as <c>$"..."</c> to the news: stored as its English pattern and values, translated when shown.
    /// </summary>
    public void Tell(double hours, TextPattern line) => AddNews(FiefdomText.EncodeNews(DayOf(hours), line.Pattern, line.Args));

    /// <summary>
    /// Adds <paramref name="ifTrue"/> or <paramref name="ifFalse"/> to the news by <paramref name="which"/>, each written as <c>$"..."</c>.
    /// </summary>
    public void Tell(double hours, bool which, TextPattern ifTrue, TextPattern ifFalse) => Tell(hours, which ? ifTrue : ifFalse);

    void AddNews(string stored)
    {
        News.Add(stored);
        if (News.Count > NewsLines) News.RemoveRange(0, News.Count - NewsLines);
    }

    /// <summary>
    /// The day number the game's clock shows for a game hour.
    /// </summary>
    public static int DayOf(double hours) => (int)Math.Floor(hours / 24);

    /// <summary>
    /// Writes the state in the current save format.
    /// </summary>
    public void Write(BinaryWriter w) => Write(w, FiefdomSystem.SaveVersion);

    /// <summary>
    /// Writes the state at save format <paramref name="version"/> (used by historical save-version unit tests).
    /// </summary>
    internal void Write(BinaryWriter w, int version)
    {
        w.Write(Key);
        w.Write(Open);
        w.Write(Cap);
        w.Write((byte)Pace);
        w.Write(AllowHarmed);
        w.Write(BlockedRaces.Count);
        foreach (string race in BlockedRaces) w.Write(race);
        w.Write(Steward);
        w.Write(NextArrival);
        w.Write(News.Count);
        foreach (string line in News) w.Write(line);
        w.Write(Killings.Count);
        foreach (double at in Killings) w.Write(at);
        w.Write(Leavings.Count);
        foreach (double at in Leavings) w.Write(at);
        w.Write(AttackOnSight.Count);
        foreach (string race in AttackOnSight) w.Write(race);
        w.Write(Seen.Count);
        foreach (var (race, at) in Seen)
        {
            w.Write(race);
            w.Write(at);
        }
        w.Write(NextVisit);
        w.Write(Captain);
        w.Write(Uniform.Count);
        foreach (string entry in Uniform) w.Write(entry);
        w.Write(EnslavePrisoners);
        w.Write(TraderDestination);
        w.Write((int)TraderGoods);
        w.Write(JobUniforms.Count);
        foreach (var (jobKey, entries) in JobUniforms)
        {
            w.Write(jobKey);
            w.Write(entries.Count);
            foreach (string entry in entries) w.Write(entry);
        }
        w.Write(AnimalCap);
        w.Write((byte)Law);
        w.Write(AttackFactions.Count);
        foreach (string faction in AttackFactions) w.Write(faction);
        w.Write(SeenFactions.Count);
        foreach (var (faction, at) in SeenFactions)
        {
            w.Write(faction);
            w.Write(at);
        }
        w.Write(NextCaravan);
        w.Write(AllowMembersManage);
        w.Write(AutoCageHostiles);
        w.Write(RaceFates.Count);
        foreach (var (race, fate) in RaceFates)
        {
            w.Write(race);
            w.Write((byte)fate);
        }
        w.Write(FactionFates.Count);
        foreach (var (faction, fate) in FactionFates)
        {
            w.Write(faction);
            w.Write((byte)fate);
        }
        w.Write((byte)NoStewardSentence);
        w.Write((byte)Runaways);
        w.Write(FreeAfterDays);
        w.Write((byte)Loot);
        w.Write(BlockedRaceSexes.Count);
        foreach (var (race, mask) in BlockedRaceSexes)
        {
            w.Write(race);
            w.Write((byte)mask);
        }
        w.Write(AttackRaceSexes.Count);
        foreach (var (race, mask) in AttackRaceSexes)
        {
            w.Write(race);
            w.Write((byte)mask);
        }
        w.Write(WorkerWageOverride ?? -1);
        w.Write(GuardWageOverride ?? -1);
        w.Write(InnPriceOverride ?? -1);
        w.Write(CiviliansJoinFights);
        w.Write(OverflowPrisonerTown);
        if (version >= 43) w.Write(LocalResidentLife);
        if (version >= 45) w.Write(RecruitPrisoners);
        if (version >= 46)
        {
            w.Write(HiddenLines.Count);
            foreach (string line in HiddenLines) w.Write(line);
            w.Write(TraderSales.Count);
            foreach (var s in TraderSales)
            {
                w.Write(s.ItemRecord);
                w.Write(s.ItemName);
                w.Write(s.Quantity);
                w.Write(s.GradeBucket);
                w.Write(s.CatsEarned);
                w.Write(s.TraderName);
                w.Write(s.CaravanNumber);
                w.Write(s.ShopName);
                w.Write(s.DestinationName);
                w.Write(s.Day);
                w.Write(s.Hour);
            }
            w.Write((byte)IncinerateCategories);
            w.Write(IncinerateMaxGrade);
            w.Write(CategoryReserveFloors.Count);
            foreach (var (k, v) in CategoryReserveFloors) { w.Write(k); w.Write(v); }
            w.Write(ItemReserveFloors.Count);
            foreach (var (k, v) in ItemReserveFloors) { w.Write(k); w.Write(v); }
            w.Write(TraderMaxWeaponGrade);
            w.Write(TraderMaxArmourGrade);
            w.Write(PrisonerConvoyMinBatch);
            w.Write(ForwardAllPrisoners);
        }
        if (version >= 47) w.Write(PublicTownJobs);
    }

    /// <summary>
    /// Reads what <see cref="Write"/> wrote, in the save data's format <paramref name="version"/> (format 2 had no hungry leavings, formats before
    /// 7 no policies, before 8 no visits, before 15 no guard captain, before 16 no uniform, before 18 no enslave policy or trader settings, before
    /// 21 no per-job uniforms, before 22 no animal cap, before 33 no faction policies, before 34 no caravan time, before 35 no co-op management or auto-caging switch, before 36 no fates,
    /// no-steward sentence, runaway rule, freedom after service or looting).
    /// </summary>
    public static TownState Read(BinaryReader r, int version)
    {
        var town = new TownState { Key = r.ReadString() };
        town.Open = r.ReadBoolean();
        town.Cap = r.ReadInt32();
        town.Pace = (ArrivalPace)r.ReadByte();
        town.AllowHarmed = r.ReadBoolean();
        for (int n = r.ReadInt32(); n > 0; n--) town.BlockedRaces.Add(r.ReadString());
        town.Steward = r.ReadUInt64();
        town.NextArrival = r.ReadDouble();
        for (int n = r.ReadInt32(); n > 0; n--) town.News.Add(r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--) town.Killings.Add(r.ReadDouble());
        if (version >= 3)
            for (int n = r.ReadInt32(); n > 0; n--) town.Leavings.Add(r.ReadDouble());
        if (version >= 7)
        {
            for (int n = r.ReadInt32(); n > 0; n--) town.AttackOnSight.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--) town.Seen[r.ReadString()] = r.ReadDouble();
        }
        if (version >= 8) town.NextVisit = r.ReadDouble();
        if (version >= 15) town.Captain = r.ReadUInt64();
        if (version >= 16)
            for (int n = r.ReadInt32(); n > 0; n--) town.Uniform.Add(r.ReadString());
        if (version >= 18)
        {
            town.EnslavePrisoners = r.ReadBoolean();
            town.TraderDestination = r.ReadString();
            town.TraderGoods = (Goods)r.ReadInt32();
        }
        if (version >= 21)
        {
            for (int k = r.ReadInt32(); k > 0; k--)
            {
                string jobKey = r.ReadString();
                int count = r.ReadInt32();
                var list = new List<string>(count);
                for (int n = 0; n < count; n++) list.Add(r.ReadString());
                if (list.Count > 0) town.JobUniforms[jobKey] = list;
            }
        }
        if (version >= 22) town.AnimalCap = r.ReadInt32();
        if (version >= 30) town.Law = (LawPolicy)r.ReadByte();
        if (version >= 33)
        {
            for (int n = r.ReadInt32(); n > 0; n--) town.AttackFactions.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--) town.SeenFactions[r.ReadString()] = r.ReadDouble();
        }
        if (version >= 34) town.NextCaravan = r.ReadDouble();
        if (version >= 35)
        {
            town.AllowMembersManage = r.ReadBoolean();
            town.AutoCageHostiles = r.ReadBoolean();
        }
        if (version >= 36)
        {
            for (int n = r.ReadInt32(); n > 0; n--) town.RaceFates[r.ReadString()] = (DownedFate)r.ReadByte();
            for (int n = r.ReadInt32(); n > 0; n--) town.FactionFates[r.ReadString()] = (DownedFate)r.ReadByte();
            town.NoStewardSentence = (Sentence)r.ReadByte();
            town.Runaways = (RunawayRule)r.ReadByte();
            town.FreeAfterDays = r.ReadInt32();
            var rawLoot = (LootRule)r.ReadByte();
            town.Loot = Enum.IsDefined(rawLoot) ? rawLoot : LootRule.Off;
        }
        if (version >= 38)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string race = r.ReadString();
                var mask = (SexMask)r.ReadByte() & SexMask.Both;
                if (mask is SexMask.Male or SexMask.Female) town.BlockedRaceSexes[race] = mask;
                else if (mask == SexMask.Both) town.BlockedRaces.Add(race);
            }
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string race = r.ReadString();
                var mask = (SexMask)r.ReadByte() & SexMask.Both;
                if (mask is SexMask.Male or SexMask.Female) town.AttackRaceSexes[race] = mask;
                else if (mask == SexMask.Both) town.AttackOnSight.Add(race);
            }
        }
        if (version >= 39)
        {
            int wWage = r.ReadInt32();
            town.WorkerWageOverride = wWage >= 0 ? Math.Clamp(wWage, FiefdomSystem.MinWorkerWage, FiefdomSystem.MaxWorkerWage) : null;
            int gWage = r.ReadInt32();
            town.GuardWageOverride = gWage >= 0 ? Math.Clamp(gWage, FiefdomSystem.MinGuardWage, FiefdomSystem.MaxGuardWage) : null;
            int innPrice = r.ReadInt32();
            town.InnPriceOverride = innPrice >= 0 ? Math.Clamp(innPrice, FiefdomSystem.MinInnPrice, FiefdomSystem.MaxInnPrice) : null;
            town.CiviliansJoinFights = r.ReadBoolean();
        }
        if (version >= 42)
            town.OverflowPrisonerTown = r.ReadString();
        if (version >= 43)
            town.LocalResidentLife = r.ReadBoolean();
        if (version >= 45)
            town.RecruitPrisoners = r.ReadBoolean();
        if (version >= 46)
        {
            for (int n = r.ReadInt32(); n > 0; n--) town.HiddenLines.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--)
                town.TraderSales.Add(new TraderSaleEntry(
                    r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadByte(), r.ReadInt64(),
                    r.ReadString(), r.ReadInt32(), r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadSingle()));
            town.IncinerateCategories = (IncinerateCategory)r.ReadByte() & IncinerateCategory.All;
            town.IncinerateMaxGrade = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string ck = r.ReadString();
                int cv = Math.Clamp(r.ReadInt32(), 0, 99999);
                if (cv > 0) town.CategoryReserveFloors[ck] = cv;
            }
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string ik = r.ReadString();
                int iv = Math.Clamp(r.ReadInt32(), 0, 99999);
                if (iv > 0) town.ItemReserveFloors[ik] = iv;
            }
            town.TraderMaxWeaponGrade = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
            town.TraderMaxArmourGrade = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
            town.PrisonerConvoyMinBatch = Math.Clamp(r.ReadInt32(), 1, 16);
            town.ForwardAllPrisoners = r.ReadBoolean();
        }
        if (version >= 47) town.PublicTownJobs = r.ReadBoolean();
        return town;
    }

    /// <summary>
    /// Adds the state to the world's state hash.
    /// </summary>
    public void Hash(ref Meitou.Simulation.StateHasher h)
    {
        h.Add(Meitou.Simulation.Rng.StableHash(Key));
        h.Add(Open ? 1 : 0);
        h.Add(Cap);
        h.Add((int)Pace);
        h.Add(AllowHarmed ? 1 : 0);
        foreach (string race in BlockedRaces) h.Add(Meitou.Simulation.Rng.StableHash(race));
        foreach (var (race, mask) in BlockedRaceSexes) h.Add((long)Meitou.Simulation.Rng.StableHash(race) + 91 + (int)mask);
        h.Add((long)Steward);
        h.Add((long)Captain + 11);
        foreach (string entry in Uniform) h.Add(Meitou.Simulation.Rng.StableHash(entry));
        h.Add(JobUniforms.Count);
        foreach (var (jobKey, entries) in JobUniforms)
        {
            h.Add(Meitou.Simulation.Rng.StableHash(jobKey));
            h.Add(entries.Count);
            foreach (string entry in entries) h.Add(Meitou.Simulation.Rng.StableHash(entry));
        }
        h.Add(AnimalCap);
        h.Add((int)Law + 30);
        if (!double.IsNaN(NextArrival)) h.Add((long)(NextArrival * 1000));
        if (!double.IsNaN(NextVisit)) h.Add((long)(NextVisit * 1000) + 7);
        if (!double.IsNaN(NextCaravan)) h.Add((long)(NextCaravan * 1000) + 13);
        h.Add(News.Count);
        h.Add(Killings.Count);
        h.Add(Leavings.Count);
        foreach (string race in AttackOnSight) h.Add(Meitou.Simulation.Rng.StableHash(race) + 1);
        foreach (var (race, mask) in AttackRaceSexes) h.Add((long)Meitou.Simulation.Rng.StableHash(race) + 97 + (int)mask);
        h.Add(Seen.Count);
        foreach (string faction in AttackFactions) h.Add(Meitou.Simulation.Rng.StableHash(faction) + 3);
        h.Add(SeenFactions.Count);
        h.Add(EnslavePrisoners ? 1 : 0);
        h.Add(AllowMembersManage ? 1 : 0);
        h.Add(AutoCageHostiles ? 1 : 0);
        foreach (var (race, fate) in RaceFates) h.Add((long)Meitou.Simulation.Rng.StableHash(race) + 5 + (int)fate);
        foreach (var (faction, fate) in FactionFates) h.Add((long)Meitou.Simulation.Rng.StableHash(faction) + 7 + (int)fate);
        h.Add((int)NoStewardSentence + 40);
        h.Add((int)Runaways + 50);
        h.Add(FreeAfterDays + 60);
        h.Add((int)Loot + 70);
        h.Add(Meitou.Simulation.Rng.StableHash(TraderDestination));
        h.Add((int)TraderGoods);
        h.Add((WorkerWageOverride ?? -1) + 101);
        h.Add((GuardWageOverride ?? -1) + 102);
        h.Add((InnPriceOverride ?? -1) + 103);
        h.Add(CiviliansJoinFights ? 105 : 104);
        h.Add(Meitou.Simulation.Rng.StableHash(OverflowPrisonerTown) + 106);
        h.Add(LocalResidentLife ? 108 : 107);
        h.Add(RecruitPrisoners ? 110 : 109);
        h.Add(HiddenLines.Count + 111);
        foreach (string line in HiddenLines) h.Add(Meitou.Simulation.Rng.StableHash(line) + 113);
        h.Add(TraderSales.Count + 117);
        foreach (var s in TraderSales)
        {
            h.Add(Meitou.Simulation.Rng.StableHash(s.ItemRecord) + 119);
            h.Add(s.Quantity);
            h.Add(s.GradeBucket);
            h.Add(s.CatsEarned);
            h.Add(Meitou.Simulation.Rng.StableHash(s.TraderName));
            h.Add(s.CaravanNumber);
            h.Add(Meitou.Simulation.Rng.StableHash(s.ShopName));
            h.Add(Meitou.Simulation.Rng.StableHash(s.DestinationName));
            h.Add(s.Day);
            h.Add(float.IsFinite(s.Hour) ? s.Hour : 0f);
        }
        h.Add((int)IncinerateCategories + 123);
        h.Add((int)IncinerateMaxGrade + 127);
        h.Add(CategoryReserveFloors.Count + 131);
        foreach (var (k, v) in CategoryReserveFloors) { h.Add(Meitou.Simulation.Rng.StableHash(k) + 137); h.Add(v); }
        h.Add(ItemReserveFloors.Count + 139);
        foreach (var (k, v) in ItemReserveFloors) { h.Add(Meitou.Simulation.Rng.StableHash(k) + 149); h.Add(v); }
        h.Add((int)TraderMaxWeaponGrade + 151);
        h.Add((int)TraderMaxArmourGrade + 157);
        h.Add(PrisonerConvoyMinBatch + 163);
        h.Add(ForwardAllPrisoners ? 167 : 169);
        h.Add(PublicTownJobs ? 173 : 179);
    }
}

/// <summary>
/// Where a group of would-be settlers is.
/// </summary>
public enum GroupStage : byte
{
    /// <summary>
    /// On its way to the town.
    /// </summary>
    Travelling = 0,
    /// <summary>
    /// At the town, waiting for the player's answer.
    /// </summary>
    Waiting = 1,
}

/// <summary>
/// A group the mod brought toward one of its towns: found again by its platoon's tag after a load.
/// </summary>
public sealed class SettlerGroup
{
    /// <summary>
    /// The group's number (never reused in a save), which its platoon's tag carries.
    /// </summary>
    public required int Serial { get; init; }

    /// <summary>
    /// The town's key.
    /// </summary>
    public required string Town { get; init; }

    /// <summary>
    /// The SQUAD_TEMPLATE it was made from.
    /// </summary>
    public required string Template { get; init; }

    /// <summary>
    /// The game hour it was made.
    /// </summary>
    public required double Since { get; init; }

    /// <summary>
    /// Where it is.
    /// </summary>
    public GroupStage Stage { get; set; }

    /// <summary>
    /// The game hour it reached the town (NaN while travelling).
    /// </summary>
    public double ArrivedAt { get; set; } = double.NaN;

    /// <summary>
    /// Whether the player accepted it while it was out of the world; it moves in once it is back.
    /// </summary>
    public bool Accepted { get; set; }

    /// <summary>
    /// How many walks toward the town its leader has been given.
    /// </summary>
    public int Walks { get; set; }

    /// <summary>
    /// Whether the group comes to visit (to shop, sit about and go on) rather than to settle.
    /// </summary>
    public bool Visiting { get; init; }

    /// <summary>
    /// Whether a visiting group is a trader caravan that comes to trade with the town's merchants (saved in format 34).
    /// </summary>
    public bool Trading { get; init; }

    /// <summary>
    /// A visiting group's own AI package, given back when the visit ends ("" until it arrives).
    /// </summary>
    public string Package { get; set; } = "";

    /// <summary>
    /// Whether a visiting group has been to the town's shop and done its buying.
    /// </summary>
    public bool Shopped { get; set; }

    /// <summary>
    /// Whether a visiting group has checked into a public guest building (inn) for the night.
    /// </summary>
    public bool StayedNight { get; set; }

    /// <summary>
    /// When a visiting group's stay ends in game hours (NaN: default <c>ArrivedAt + VisitHours</c>).
    /// </summary>
    public double LeaveAt { get; set; } = double.NaN;

    /// <summary>
    /// The tag its platoon carries.
    /// </summary>
    public string Tag => $"{FiefdomSystem.ModId}:group:{Serial}";

    /// <summary>
    /// Writes the group.
    /// </summary>
    public void Write(BinaryWriter w)
    {
        w.Write(Serial);
        w.Write(Town);
        w.Write(Template);
        w.Write(Since);
        w.Write((byte)Stage);
        w.Write(ArrivedAt);
        w.Write(Accepted);
        w.Write(Walks);
        w.Write(Visiting);
        w.Write(Package);
        w.Write(Shopped);
        w.Write(StayedNight);
        w.Write(LeaveAt);
        w.Write(Trading);
    }

    /// <summary>
    /// Reads what <see cref="Write"/> wrote, in the save data's format <paramref name="version"/> (before 8, only settlers).
    /// </summary>
    public static SettlerGroup Read(BinaryReader r, int version)
    {
        int serial = r.ReadInt32();
        string town = r.ReadString(), template = r.ReadString();
        double since = r.ReadDouble();
        var stage = (GroupStage)r.ReadByte();
        double arrived = r.ReadDouble();
        bool accepted = r.ReadBoolean();
        int walks = r.ReadInt32();
        bool visiting = version >= 8 && r.ReadBoolean();
        string package = version >= 8 ? r.ReadString() : "";
        bool shopped = version >= 9 && r.ReadBoolean();
        bool stayedNight = version >= 14 && r.ReadBoolean();
        double leaveAt = version >= 14 ? r.ReadDouble() : double.NaN;
        bool trading = version >= 34 && r.ReadBoolean();
        return new SettlerGroup
        {
            Serial = serial, Town = town, Template = template, Since = since, Stage = stage, ArrivedAt = arrived, Accepted = accepted, Walks = walks,
            Visiting = visiting, Trading = trading, Package = package, Shopped = shopped, StayedNight = stayedNight, LeaveAt = leaveAt,
        };
    }
}

/// <summary>
/// A resident: which town took them in, which home they live in, when they came, their name for the news, and whether they came from the player's
/// own squad (which lets the player take them back later).
/// </summary>
public sealed record Resident(string Town, string Home, double Since, string Name, bool FromPlayer = false);
