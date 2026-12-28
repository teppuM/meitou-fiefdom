using System.Numerics;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Binary wire codec for <see cref="FiefdomView"/>, registered via <see cref="MpBridge.TryRegisterSnapshotExtra"/> as <c>fiefdom:view</c> on
/// MeitouClient 0.27.1+ so multiplayer servers replicate Fiefdom's UI view, job titles, and map-hidden character set to replica clients. Caches the
/// encoded payload by <see cref="FiefdomView"/> reference so ticks where the view did not change cost a single byte-array copy.
/// </summary>
public sealed class FiefdomViewCodec
{
    public const string ExtraName = "view";
    public const string ExtraKey = FiefdomSystem.ModId + ":" + ExtraName;
    const byte WireVersion = 14;

    readonly object _encodeLock = new();
    FiefdomView? _lastEncodedView;
    byte[]? _lastEncodedBytes;

    // Client-side fallback decode cache when running on a build whose ReplicaAssembler has not yet populated WorldSnapshot.Extras from ModExtras.
    static byte[]? s_lastDecodedPayload;
    static FiefdomView? s_lastDecodedView;
    static FiefdomView? s_lastSyncedView;
    static int s_lastSyncedSeat = int.MinValue;

    /// <summary>
    /// Syncs the local viewer standing and, on replica clients, syncs <see cref="FiefdomSystem.View"/>, display job titles, and map-hidden
    /// characters from <paramref name="snapshot"/>. Called once per frame from <c>ModContext.AddFrame</c>.
    /// </summary>
    internal static void SyncFromSnapshot(WorldSnapshot snapshot, FiefdomViewCodec codec)
    {
        FiefdomSystem.SyncLocalViewer(snapshot);

        FiefdomView? replicated = snapshot.Extra<FiefdomView>();
        int seatId = FiefdomSystem.LocalViewer.SeatId;
        if (replicated is null && seatId > 0 && MpBridge.FindModExtraPayload(snapshot, ExtraKey) is { } payload)
        {
            if (ReferenceEquals(payload, s_lastDecodedPayload) && s_lastDecodedView is not null)
            {
                replicated = s_lastDecodedView;
            }
            else
            {
                try
                {
                    using var ms = new MemoryStream(payload, writable: false);
                    using var r = new BinaryReader(ms, System.Text.Encoding.UTF8);
                    replicated = codec.Read(r);
                    s_lastDecodedPayload = payload;
                    s_lastDecodedView = replicated;
                }
                catch
                {
                    replicated = null;
                }
            }
        }

        if (replicated is null) return;
        if (ReferenceEquals(replicated, s_lastSyncedView) && seatId == s_lastSyncedSeat) return;

        // Only overwrite the static view on replica clients (SeatId > 0) or when no local FiefdomSystem has published one.
        // Never stamp s_lastSyncedView before the sync actually runs, or a pre-seat frame could suppress syncing once SeatId arrives.
        if (seatId > 0 || ReferenceEquals(FiefdomSystem.View, FiefdomView.Empty))
        {
            s_lastSyncedView = replicated;
            s_lastSyncedSeat = seatId;
            FiefdomSystem.View = replicated;
            FiefdomSystem.SyncReplicaRawNames(replicated);
            FiefdomSystem.SyncReplicaTitles(replicated.CharTitles);
            FiefdomSystem.MapHiddenCharacters = replicated.MapHidden is HashSet<CharacterId> hs ? hs : [.. replicated.MapHidden];
            FiefdomSystem.MapMobileCharacters = replicated.MapMobile is Dictionary<CharacterId, int> mm ? mm : new Dictionary<CharacterId, int>(replicated.MapMobile);
        }
    }

    public void Write(BinaryWriter w, FiefdomView view)
    {
        byte[] bytes;
        lock (_encodeLock)
        {
            if (ReferenceEquals(view, _lastEncodedView) && _lastEncodedBytes is not null)
            {
                bytes = _lastEncodedBytes;
            }
            else
            {
                using var ms = new MemoryStream(4096);
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                    WriteRaw(bw, view);
                bytes = ms.ToArray();
                _lastEncodedView = view;
                _lastEncodedBytes = bytes;
            }
        }
        w.Write(bytes);
    }

    public FiefdomView Read(BinaryReader r)
    {
        byte ver = r.ReadByte();
        if (ver is not (13 or WireVersion)) return FiefdomView.Empty;

        int n = r.ReadInt32();
        var towns = new HashSet<int>(n);
        for (int i = 0; i < n; i++) towns.Add(r.ReadInt32());

        n = r.ReadInt32();
        var townOwners = new Dictionary<int, int>(n);
        for (int i = 0; i < n; i++) townOwners[r.ReadInt32()] = r.ReadInt32();

        n = r.ReadInt32();
        var siteTown = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) siteTown[r.ReadString()] = r.ReadInt32();

        n = r.ReadInt32();
        var rules = new Dictionary<string, BuildingRule>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) rules[r.ReadString()] = (BuildingRule)r.ReadByte();

        n = r.ReadInt32();
        var marks = new Dictionary<string, StorageMark>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) marks[r.ReadString()] = (StorageMark)r.ReadByte();

        n = r.ReadInt32();
        var inStorehouse = new HashSet<string>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) inStorehouse.Add(r.ReadString());

        n = r.ReadInt32();
        var counts = new Dictionary<int, TownCounts>(n);
        for (int i = 0; i < n; i++)
            counts[r.ReadInt32()] = new TownCounts(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());

        n = r.ReadInt32();
        var details = new Dictionary<int, TownView>(n);
        for (int i = 0; i < n; i++)
        {
            int num = r.ReadInt32();
            details[num] = ReadTownView(r, ver);
        }

        n = r.ReadInt32();
        var residents = new Dictionary<CharacterId, int>(n);
        for (int i = 0; i < n; i++) residents[ReadCharId(r)] = r.ReadInt32();

        n = r.ReadInt32();
        var reclaimable = new HashSet<CharacterId>(n);
        for (int i = 0; i < n; i++) reclaimable.Add(ReadCharId(r));

        n = r.ReadInt32();
        var areas = new List<TownArea>(n);
        for (int i = 0; i < n; i++)
            areas.Add(new TownArea(r.ReadInt32(), r.ReadString(), new Vector2(r.ReadSingle(), r.ReadSingle()), r.ReadSingle()));

        n = r.ReadInt32();
        var shops = new Dictionary<string, CounterShopView>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            string site = r.ReadString();
            int town = r.ReadInt32();
            var sells = (Goods)r.ReadInt32();
            bool buy = r.ReadBoolean();
            string? mname = ReadNullableString(r);
            long purse = r.ReadInt64();
            int stockCount = r.ReadInt32();
            shops[site] = new CounterShopView(site, town, sells, buy, mname, purse, stockCount);
        }

        n = r.ReadInt32();
        var titles = new Dictionary<string, JobTitle>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) titles[r.ReadString()] = ReadJobTitle(r);

        n = r.ReadInt32();
        var cosmeticPosts = new HashSet<string>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) cosmeticPosts.Add(r.ReadString());

        n = r.ReadInt32();
        var cosmeticEligible = new HashSet<string>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) cosmeticEligible.Add(r.ReadString());

        n = r.ReadInt32();
        var hireTalks = new Dictionary<int, HireTalkView>(n);
        for (int i = 0; i < n; i++)
        {
            int seatId = r.ReadInt32();
            hireTalks[seatId] = new HireTalkView(ReadCharId(r), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadInt64(), r.ReadInt64());
        }

        n = r.ReadInt32();
        var slaves = new Dictionary<CharacterId, int>(n);
        for (int i = 0; i < n; i++) slaves[ReadCharId(r)] = r.ReadInt32();

        n = r.ReadInt32();
        var animals = new Dictionary<CharacterId, (int Town, bool FromPlayer)>(n);
        for (int i = 0; i < n; i++) animals[ReadCharId(r)] = (r.ReadInt32(), r.ReadBoolean());

        n = r.ReadInt32();
        var beds = new Dictionary<string, BedView>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            var bed = ReadBedView(r);
            beds[bed.Site] = bed;
        }

        n = r.ReadInt32();
        var settleable = new HashSet<CharacterId>(n);
        for (int i = 0; i < n; i++) settleable.Add(ReadCharId(r));

        n = r.ReadInt32();
        var charTitles = new Dictionary<ulong, JobTitle>(n);
        for (int i = 0; i < n; i++) charTitles[r.ReadUInt64()] = ReadJobTitle(r);

        n = r.ReadInt32();
        var mapHidden = new HashSet<CharacterId>(n);
        for (int i = 0; i < n; i++) mapHidden.Add(ReadCharId(r));

        n = r.ReadInt32();
        var mapMobile = new Dictionary<CharacterId, int>(n);
        for (int i = 0; i < n; i++) mapMobile[ReadCharId(r)] = r.ReadInt32();

        n = r.ReadInt32();
        var charJobUniforms = new Dictionary<CharacterId, (int Town, string UniformKey, string JobLabel)>(n);
        for (int i = 0; i < n; i++)
            charJobUniforms[ReadCharId(r)] = (r.ReadInt32(), r.ReadString(), r.ReadString());

        n = r.ReadInt32();
        var disposalBoxes = new HashSet<string>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) disposalBoxes.Add(r.ReadString());

        n = r.ReadInt32();
        var neverSellBoxes = new HashSet<string>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) neverSellBoxes.Add(r.ReadString());

        return new FiefdomView(towns, siteTown, rules, marks, inStorehouse, counts, details, residents, reclaimable, areas, shops, titles,
            cosmeticPosts, cosmeticEligible, hireTalks.GetValueOrDefault(0), slaves, animals, beds, settleable)
        {
            TownOwners = townOwners,
            HireTalks = hireTalks,
            CharTitles = charTitles,
            MapHidden = mapHidden,
            MapMobile = mapMobile,
            CharJobUniforms = charJobUniforms,
            DisposalBoxes = disposalBoxes,
            NeverSellBoxes = neverSellBoxes,
        };
    }

    static void WriteRaw(BinaryWriter w, FiefdomView v)
    {
        w.Write(WireVersion);

        w.Write(v.Towns.Count);
        foreach (int t in v.Towns) w.Write(t);

        w.Write(v.TownOwners.Count);
        foreach (var (t, owner) in v.TownOwners) { w.Write(t); w.Write(owner); }

        w.Write(v.SiteTown.Count);
        foreach (var (s, t) in v.SiteTown) { w.Write(s); w.Write(t); }

        w.Write(v.Rules.Count);
        foreach (var (s, rule) in v.Rules) { w.Write(s); w.Write((byte)rule); }

        w.Write(v.Marks.Count);
        foreach (var (s, mark) in v.Marks) { w.Write(s); w.Write((byte)mark); }

        w.Write(v.InStorehouse.Count);
        foreach (string s in v.InStorehouse) w.Write(s);

        w.Write(v.Counts.Count);
        foreach (var (t, c) in v.Counts) { w.Write(t); w.Write(c.Buildings); w.Write(c.Homes); w.Write(c.Storehouses); w.Write(c.Boxes); w.Write(c.TownStock); }

        w.Write(v.Details.Count);
        foreach (var (num, d) in v.Details) { w.Write(num); WriteTownView(w, d); }

        w.Write(v.Residents.Count);
        foreach (var (cid, t) in v.Residents) { WriteCharId(w, cid); w.Write(t); }

        w.Write(v.Reclaimable.Count);
        foreach (var cid in v.Reclaimable) WriteCharId(w, cid);

        w.Write(v.Areas.Count);
        foreach (var a in v.Areas) { w.Write(a.Town); w.Write(a.Name); w.Write(a.Centre.X); w.Write(a.Centre.Y); w.Write(a.Radius); }

        w.Write(v.Shops.Count);
        foreach (var (_, s) in v.Shops)
        {
            w.Write(s.Site); w.Write(s.Town); w.Write((int)s.Sells); w.Write(s.BuySurplus);
            WriteNullableString(w, s.MerchantName); w.Write(s.Purse); w.Write(s.StockCount);
        }

        w.Write(v.Titles.Count);
        foreach (var (k, jt) in v.Titles) { w.Write(k); WriteJobTitle(w, jt); }

        w.Write(v.CosmeticPosts.Count);
        foreach (string s in v.CosmeticPosts) w.Write(s);

        w.Write(v.CosmeticEligible.Count);
        foreach (string s in v.CosmeticEligible) w.Write(s);

        w.Write(v.HireTalks.Count);
        foreach (var (seatId, ht) in v.HireTalks)
        {
            w.Write(seatId); WriteCharId(w, ht.Resident); w.Write(ht.Name); w.Write(ht.Role); w.Write(ht.Line);
            w.Write(ht.StatsSummary); w.Write(ht.Fee); w.Write(ht.PlayerMoney);
        }

        w.Write(v.Slaves.Count);
        foreach (var (cid, t) in v.Slaves) { WriteCharId(w, cid); w.Write(t); }

        w.Write(v.Animals.Count);
        foreach (var (cid, info) in v.Animals) { WriteCharId(w, cid); w.Write(info.Town); w.Write(info.FromPlayer); }

        w.Write(v.Beds.Count);
        foreach (var (_, bed) in v.Beds) WriteBedView(w, bed);

        w.Write(v.Settleable.Count);
        foreach (var cid in v.Settleable) WriteCharId(w, cid);

        w.Write(v.CharTitles.Count);
        foreach (var (lid, jt) in v.CharTitles) { w.Write(lid); WriteJobTitle(w, jt); }

        w.Write(v.MapHidden.Count);
        foreach (var cid in v.MapHidden) WriteCharId(w, cid);

        w.Write(v.MapMobile.Count);
        foreach (var (cid, owner) in v.MapMobile) { WriteCharId(w, cid); w.Write(owner); }

        w.Write(v.CharJobUniforms.Count);
        foreach (var (cid, u) in v.CharJobUniforms) { WriteCharId(w, cid); w.Write(u.Town); w.Write(u.UniformKey); w.Write(u.JobLabel); }

        w.Write(v.DisposalBoxes.Count);
        foreach (string db in v.DisposalBoxes) w.Write(db);

        w.Write(v.NeverSellBoxes.Count);
        foreach (string ns in v.NeverSellBoxes) w.Write(ns);
    }

    static void WriteJobTitle(BinaryWriter w, JobTitle jt)
    {
        w.Write(jt.Before);
        w.Write(jt.After);
        w.Write(jt.Replace);
        w.Write((byte)jt.Dialogue);
        w.Write((byte)jt.Places);
    }

    static JobTitle ReadJobTitle(BinaryReader r) => new(
        r.ReadString(),
        r.ReadString(),
        r.ReadString(),
        JobTitle.CleanDialogue((JobTitleDialogueMode)r.ReadByte()),
        JobTitle.CleanPlaces((JobTitlePlaces)r.ReadByte()));

    static void WriteTownView(BinaryWriter w, TownView t)
    {
        w.Write(t.Number); w.Write(t.Name); w.Write(t.Region); w.Write(t.Open); w.Write(t.Cap);
        w.Write((byte)t.Pace); w.Write(t.AllowHarmed); w.Write(t.Harms);
        w.Write(t.Races.Count);
        foreach (var rc in t.Races) { w.Write(rc.Id); w.Write(rc.Name); w.Write(rc.Group); w.Write(rc.Blocked); w.Write((byte)rc.BlockedMask); w.Write(rc.TwoSexes); }
        w.Write(t.Steward); w.Write(t.StewardNote); w.Write(t.Pull);
        WriteStrings(w, t.PullReasons);
        w.Write(t.NextGroup); w.Write(t.Residents); w.Write(t.Beds); w.Write(t.FreeBeds);
        w.Write(t.Homes.Count);
        foreach (var h in t.Homes) { w.Write(h.Name); w.Write(h.Residents); w.Write(h.Beds); }
        w.Write(t.Groups.Count);
        foreach (var g in t.Groups) { w.Write(g.Serial); w.Write(g.Text); w.Write(g.Waiting); WriteNullableString(w, g.CannotAccept); }
        WriteStrings(w, t.News);
        WriteCharId(w, t.StewardId);
        w.Write(t.Posts.Count);
        foreach (var p in t.Posts)
        {
            w.Write(p.Site); w.Write(p.Name); w.Write((byte)p.Kind); w.Write(p.Places);
            WriteHolders(w, p.Holders); w.Write(p.DayOpen); w.Write(p.NightOpen); w.Write((int)p.Sells);
        }
        WritePeople(w, t.Unposted);
        w.Write(t.Lines.Count);
        foreach (var l in t.Lines) WriteWorkLine(w, l);
        WritePeople(w, t.People);
        w.Write(t.LastPaid); w.Write(t.LastUnpaid);
        w.Write(t.Policies.Count);
        foreach (var pol in t.Policies) { w.Write(pol.Id); w.Write(pol.Name); w.Write(pol.Attack); w.Write(pol.Seen); w.Write(pol.Faction); w.Write((byte)pol.Fate); w.Write((byte)pol.AttackMask); w.Write(pol.TwoSexes); }
        w.Write(t.Captain); WriteCharId(w, t.CaptainId); w.Write(t.Uniform);
        var b = t.Budget;
        w.Write(b.WorkerWagesPerDay); w.Write(b.GuardWagesPerDay); w.Write(b.RoleWagesPerDay);
        w.Write(b.YesterdayMerchantCut); w.Write(b.YesterdayDirectSales); w.Write(b.YesterdayTraderProfit); w.Write(b.TodayTakings);
        w.Write(t.EnslavePrisoners); w.Write(t.TraderDestination); w.Write((int)t.TraderGoods);
        w.Write(t.TradeTowns.Count);
        foreach (var tt in t.TradeTowns) { w.Write(tt.Id); w.Write(tt.Name); w.Write(tt.Distance); w.Write(tt.Region); }
        w.Write(t.Slaves.Count);
        foreach (var sl in t.Slaves) { WriteCharId(w, sl.Id); w.Write(sl.Name); w.Write(sl.Status); w.Write(sl.TransferTo); w.Write(sl.LastingId); }
        w.Write(t.SlaveUniform); w.Write(t.AnimalCap);
        WriteAnimals(w, t.Animals);
        WriteAnimals(w, t.FreeAnimals);
        w.Write(t.VisitorDrawNote);
        w.Write(t.Prisoners.Count);
        foreach (var pr in t.Prisoners) { WriteCharId(w, pr.Id); w.Write(pr.Name); w.Write(pr.Faction); w.Write(pr.Enemy); w.Write((byte)pr.Sentence); w.Write(pr.ByPlayer); w.Write(pr.ByPolicy); w.Write(pr.TransferTo); w.Write(pr.LastingId); w.Write(pr.RecruitStatus); }
        w.Write((byte)t.Law); w.Write(t.LawShown);
        w.Write(t.Crimes.Count);
        foreach (var cr in t.Crimes) { w.Write(cr.Serial); w.Write(cr.CulpritName); w.Write(cr.Offense); w.Write(cr.Witness); w.Write(cr.Amount); w.Write(cr.Caged); w.Write(cr.Indefinite); w.Write(cr.SentenceStatus); }
        w.Write(t.TownBeds.Count);
        foreach (var bed in t.TownBeds) WriteBedView(w, bed);
        w.Write(t.BedEligibleResidents.Count);
        foreach (var (id, name) in t.BedEligibleResidents) { w.Write(id); w.Write(name); }
        w.Write(t.CustomJobs.Count);
        foreach (var cj in t.CustomJobs) WriteCustomJobView(w, cj);
        w.Write(t.CustomDutyOptions.Count);
        foreach (var o in t.CustomDutyOptions) { w.Write((byte)o.Kind); w.Write(o.Site); w.Write(o.Offer); w.Write(o.Label); }
        w.Write(t.CustomJobBaselines.Count);
        foreach (var bl in t.CustomJobBaselines) { w.Write(bl.Key); w.Write(bl.Label); }
        w.Write(t.Key); w.Write(t.OwnerFaction); w.Write(t.AllowMembersManage); w.Write(t.AutoCageHostiles); w.Write(t.CiviliansJoinFights);
        w.Write((byte)t.NoStewardSentence); w.Write((byte)t.Runaways); w.Write(t.FreeAfterDays); w.Write((byte)t.Loot);
        WriteTownEconomy(w, t.Economy);
        w.Write(t.HealthAlerts.Count);
        foreach (var a in t.HealthAlerts)
        {
            w.Write((byte)a.Severity);
            w.Write(a.Summary);
            w.Write(a.Detail);
            w.Write(a.ActionTab);
            w.Write(a.ActionArg);
        }
        w.Write(t.StockReserves.Count);
        foreach (var sr in t.StockReserves)
        {
            w.Write(sr.Label); w.Write(sr.Category); w.Write(sr.TotalInStock); w.Write(sr.Reserved); w.Write(sr.Surplus);
            w.Write(sr.Key); w.Write(sr.IsCategory); w.Write(sr.AutoReserve); w.Write(sr.CustomFloor); w.Write(sr.NeverSellHeld);
        }
        w.Write(t.BuildingBoxes.Count);
        foreach (var bb in t.BuildingBoxes)
        {
            w.Write(bb.SiteId); w.Write(bb.Name); w.Write(bb.TownStockBoxes); w.Write(bb.PrivateBoxes); w.Write(bb.AllTownStockRule);
        }
        w.Write(t.SisterTowns.Count);
        foreach (var st in t.SisterTowns) { w.Write(st.Key); w.Write(st.Name); w.Write(st.Distance); w.Write(st.FreeCages); }
        w.Write(t.RelocateTowns.Count);
        foreach (var rt in t.RelocateTowns)
        {
            w.Write(rt.Key); w.Write(rt.Name); w.Write(rt.IsCityProperty);
            w.Write(rt.Distance); w.Write(rt.FreeBeds); w.Write(rt.Residents); w.Write(rt.Cap);
        }
        w.Write(t.OverflowPrisonerTown); w.Write(t.OverflowPrisonerTownName); w.Write(t.ActivePrisonerConvoys);
        w.Write(t.LocalResidentLife); w.Write(t.SettlementTier);
        w.Write(t.IsCityProperty); w.Write(t.CitySiteIndex); w.Write(t.PublicTownJobs);
        w.Write(t.StewardUniform); w.Write(t.RecruitPrisoners);
        w.Write(t.StewardRawName); w.Write(t.CaptainRawName);
        w.Write(t.TraderSales.Count);
        foreach (var s in t.TraderSales)
        {
            w.Write(s.ItemRecord); w.Write(s.ItemName); w.Write(s.Quantity); w.Write(s.GradeBucket); w.Write(s.CatsEarned);
            w.Write(s.TraderName); w.Write(s.CaravanNumber); w.Write(s.ShopName); w.Write(s.DestinationName); w.Write(s.Day); w.Write(s.Hour);
        }
        w.Write((byte)t.IncinerateCategories); w.Write(t.IncinerateMaxGrade);
        w.Write(t.DisposalBoxes.Count);
        foreach (var db in t.DisposalBoxes) { w.Write(db.SiteId); w.Write(db.Name); w.Write(db.IsDisposal); }
        w.Write(t.CategoryReserveFloors.Count);
        foreach (var (k, fv) in t.CategoryReserveFloors) { w.Write(k); w.Write(fv); }
        w.Write(t.TraderMaxWeaponGrade); w.Write(t.TraderMaxArmourGrade);
        w.Write(t.PrisonerConvoyMinBatch); w.Write(t.ForwardAllPrisoners);
    }

    static TownView ReadTownView(BinaryReader r, byte ver)
    {
        int number = r.ReadInt32(); string name = r.ReadString(); string region = r.ReadString();
        bool open = r.ReadBoolean(); int cap = r.ReadInt32(); var pace = (ArrivalPace)r.ReadByte();
        bool allowHarmed = r.ReadBoolean(); string harms = r.ReadString();
        int n = r.ReadInt32(); var races = new List<RaceChoice>(n);
        for (int i = 0; i < n; i++) races.Add(new RaceChoice(r.ReadString(), r.ReadString(), r.ReadString(), r.ReadBoolean(), (SexMask)r.ReadByte(), r.ReadBoolean()));
        string steward = r.ReadString(); string stewardNote = r.ReadString(); int pull = r.ReadInt32();
        var pullReasons = ReadStrings(r);
        string nextGroup = r.ReadString(); int residents = r.ReadInt32(); int beds = r.ReadInt32(); int freeBeds = r.ReadInt32();
        n = r.ReadInt32(); var homes = new List<HomeLine>(n);
        for (int i = 0; i < n; i++) homes.Add(new HomeLine(r.ReadString(), r.ReadInt32(), r.ReadInt32()));
        n = r.ReadInt32(); var groups = new List<GroupLine>(n);
        for (int i = 0; i < n; i++) groups.Add(new GroupLine(r.ReadInt32(), r.ReadString(), r.ReadBoolean(), ReadNullableString(r)));
        var news = ReadStrings(r);
        var stewardId = ReadCharId(r);
        n = r.ReadInt32(); var posts = new List<PostLine>(n);
        for (int i = 0; i < n; i++)
            posts.Add(new PostLine(r.ReadString(), r.ReadString(), (PostKind)r.ReadByte(), r.ReadInt32(), ReadHolders(r), r.ReadBoolean(), r.ReadBoolean(), (Goods)r.ReadInt32()));
        var unposted = ReadPeople(r, ver);
        n = r.ReadInt32(); var lines = new List<WorkLine>(n);
        for (int i = 0; i < n; i++) lines.Add(ReadWorkLine(r));
        var people = ReadPeople(r, ver);
        long lastPaid = r.ReadInt64(); int lastUnpaid = r.ReadInt32();
        n = r.ReadInt32(); var policies = new List<PolicyLine>(n);
        for (int i = 0; i < n; i++) policies.Add(new PolicyLine(r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadString(), r.ReadBoolean(), (DownedFate)r.ReadByte(), (SexMask)r.ReadByte(), r.ReadBoolean()));
        string captain = r.ReadString(); var captainId = ReadCharId(r); string uniform = r.ReadString();
        var budget = new TownBudget(r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64());
        bool enslave = r.ReadBoolean(); string traderDest = r.ReadString(); var traderGoods = (Goods)r.ReadInt32();
        n = r.ReadInt32(); var tradeTowns = new List<TradeTownOption>(n);
        for (int i = 0; i < n; i++) tradeTowns.Add(new TradeTownOption(r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadString()));
        n = r.ReadInt32(); var slaves = new List<SlaveLine>(n);
        for (int i = 0; i < n; i++) slaves.Add(new SlaveLine(ReadCharId(r), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadUInt64()));
        string slaveUniform = r.ReadString(); int animalCap = r.ReadInt32();
        var animals = ReadAnimals(r);
        var freeAnimals = ReadAnimals(r);
        string visitorDraw = r.ReadString();
        n = r.ReadInt32(); var prisoners = new List<PrisonerLine>(n);
        for (int i = 0; i < n; i++) prisoners.Add(new PrisonerLine(ReadCharId(r), r.ReadString(), r.ReadString(), r.ReadBoolean(), (Sentence)r.ReadByte(), r.ReadBoolean(), r.ReadBoolean(), r.ReadString(), r.ReadUInt64(), r.ReadString()));
        var law = (LawPolicy)r.ReadByte(); bool lawShown = r.ReadBoolean();
        n = r.ReadInt32(); var crimes = new List<CrimeLine>(n);
        for (int i = 0; i < n; i++) crimes.Add(new CrimeLine(r.ReadInt32(), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadInt64(), r.ReadBoolean(), r.ReadBoolean(), r.ReadString()));
        n = r.ReadInt32(); var townBeds = new List<BedView>(n);
        for (int i = 0; i < n; i++) townBeds.Add(ReadBedView(r));
        n = r.ReadInt32(); var bedEligible = new List<(ulong, string)>(n);
        for (int i = 0; i < n; i++) bedEligible.Add((r.ReadUInt64(), r.ReadString()));
        n = r.ReadInt32(); var customJobs = new List<CustomJobView>(n);
        for (int i = 0; i < n; i++) customJobs.Add(ReadCustomJobView(r));
        n = r.ReadInt32(); var dutyOptions = new List<CustomDutyOption>(n);
        for (int i = 0; i < n; i++) dutyOptions.Add(new CustomDutyOption((CustomDutyKind)r.ReadByte(), r.ReadString(), r.ReadInt32(), r.ReadString()));
        n = r.ReadInt32(); var baselines = new List<CustomJobBaseline>(n);
        for (int i = 0; i < n; i++) baselines.Add(new CustomJobBaseline(r.ReadString(), r.ReadString()));
        string key = r.ReadString(); int ownerFaction = r.ReadInt32(); bool allowMembers = r.ReadBoolean(); bool autoCage = r.ReadBoolean(); bool civFights = r.ReadBoolean();
        var noSteward = (Sentence)r.ReadByte(); var runaways = (RunawayRule)r.ReadByte(); int freeAfter = r.ReadInt32();
        var rawLoot = (LootRule)r.ReadByte(); var loot = Enum.IsDefined(rawLoot) ? rawLoot : LootRule.Off;
        var economy = ReadTownEconomy(r);
        n = r.ReadInt32(); var healthAlerts = new List<TownHealthAlert>(n);
        for (int i = 0; i < n; i++)
            healthAlerts.Add(new TownHealthAlert((HealthSeverity)r.ReadByte(), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString()));
        n = r.ReadInt32(); var stockReserves = new List<StockReserveLine>(n);
        for (int i = 0; i < n; i++)
            stockReserves.Add(new StockReserveLine(
                r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(),
                r.ReadString(), r.ReadBoolean(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
        n = r.ReadInt32(); var buildingBoxes = new List<BuildingBoxSummary>(n);
        for (int i = 0; i < n; i++)
            buildingBoxes.Add(new BuildingBoxSummary(r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadBoolean()));
        n = r.ReadInt32(); var sisterTowns = new List<SisterTownOption>(n);
        for (int i = 0; i < n; i++)
            sisterTowns.Add(new SisterTownOption(r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadInt32()));
        n = r.ReadInt32(); var relocateTowns = new List<RelocateTownOption>(n);
        for (int i = 0; i < n; i++)
            relocateTowns.Add(new RelocateTownOption(r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
        string overflowTown = r.ReadString(); string overflowTownName = r.ReadString(); int activeConvoys = r.ReadInt32();
        bool localResidentLife = r.ReadBoolean(); string settlementTier = r.ReadString();
        bool isCityProperty = r.ReadBoolean(); int citySiteIndex = r.ReadInt32(); bool publicTownJobs = r.ReadBoolean();
        string stewardUniform = r.ReadString(); bool recruitPrisoners = r.ReadBoolean();
        string stewardRawName = r.ReadString(); string captainRawName = r.ReadString();
        n = r.ReadInt32(); var traderSales = new List<TownState.TraderSaleEntry>(n);
        for (int i = 0; i < n; i++)
            traderSales.Add(new TownState.TraderSaleEntry(
                r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadByte(), r.ReadInt64(),
                r.ReadString(), r.ReadInt32(), r.ReadString(), r.ReadString(), r.ReadInt32(), r.ReadSingle()));
        var incinerateCats = (IncinerateCategory)r.ReadByte() & IncinerateCategory.All;
        byte incinerateMaxGrade = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
        n = r.ReadInt32(); var disposalBoxes = new List<DisposalBoxOption>(n);
        for (int i = 0; i < n; i++)
            disposalBoxes.Add(new DisposalBoxOption(r.ReadString(), r.ReadString(), r.ReadBoolean()));
        n = r.ReadInt32(); var categoryFloors = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++) categoryFloors[r.ReadString()] = r.ReadInt32();
        byte traderMaxWep = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
        byte traderMaxArm = (byte)Math.Clamp((int)r.ReadByte(), 0, 5);
        int convictMinBatch = Math.Clamp(r.ReadInt32(), 1, 16);
        bool forwardAllPrisoners = r.ReadBoolean();

        return new TownView(number, name, region, open, cap, pace, allowHarmed, harms, races, steward, stewardNote, pull, pullReasons, nextGroup,
            residents, beds, freeBeds, homes, groups, news, stewardId, posts, unposted, lines, people, lastPaid, lastUnpaid, policies, captain,
            captainId, uniform, budget, enslave, traderDest, traderGoods, tradeTowns, slaves, slaveUniform, animalCap, animals, freeAnimals,
            visitorDraw, prisoners, law, lawShown, crimes, townBeds, bedEligible, customJobs, dutyOptions, baselines)
        {
            Key = key,
            OwnerFaction = ownerFaction,
            AllowMembersManage = allowMembers,
            AutoCageHostiles = autoCage,
            CiviliansJoinFights = civFights,
            NoStewardSentence = noSteward,
            Runaways = runaways,
            FreeAfterDays = freeAfter,
            Loot = loot,
            Economy = economy,
            HealthAlerts = healthAlerts,
            StockReserves = stockReserves,
            BuildingBoxes = buildingBoxes,
            SisterTowns = sisterTowns,
            RelocateTowns = relocateTowns,
            OverflowPrisonerTown = overflowTown,
            OverflowPrisonerTownName = overflowTownName,
            ActivePrisonerConvoys = activeConvoys,
            LocalResidentLife = localResidentLife,
            SettlementTier = settlementTier,
            IsCityProperty = isCityProperty,
            CitySiteIndex = citySiteIndex,
            PublicTownJobs = publicTownJobs,
            StewardUniform = stewardUniform,
            RecruitPrisoners = recruitPrisoners,
            StewardRawName = stewardRawName,
            CaptainRawName = captainRawName,
            TraderSales = traderSales,
            IncinerateCategories = incinerateCats,
            IncinerateMaxGrade = incinerateMaxGrade,
            DisposalBoxes = disposalBoxes,
            CategoryReserveFloors = categoryFloors,
            TraderMaxWeaponGrade = traderMaxWep,
            TraderMaxArmourGrade = traderMaxArm,
            PrisonerConvoyMinBatch = convictMinBatch,
            ForwardAllPrisoners = forwardAllPrisoners,
        };
    }

    static void WriteTownEconomy(BinaryWriter w, TownEconomyView e)
    {
        w.Write(e.WorkerWageOverride ?? -1); w.Write(e.EffectiveWorkerWage); w.Write(e.GlobalWorkerWage); w.Write(e.WorkerWageStatus); w.Write((byte)e.WorkerWageTone);
        w.Write(e.GuardWageOverride ?? -1); w.Write(e.EffectiveGuardWage); w.Write(e.GlobalGuardWage); w.Write(e.EffectivePatrolWage); w.Write(e.GuardWageStatus); w.Write((byte)e.GuardWageTone);
        w.Write(e.InnPriceOverride ?? -1); w.Write(e.EffectiveInnPrice); w.Write(e.GlobalInnPrice); w.Write(e.FairInnCeiling); w.Write(e.InnPriceStatus); w.Write((byte)e.InnPriceTone);
    }

    static TownEconomyView ReadTownEconomy(BinaryReader r)
    {
        int wOv = r.ReadInt32(); int wEff = r.ReadInt32(); int wGlob = r.ReadInt32(); string wSt = r.ReadString(); var wTone = (EconomyTone)r.ReadByte();
        int gOv = r.ReadInt32(); int gEff = r.ReadInt32(); int gGlob = r.ReadInt32(); int pEff = r.ReadInt32(); string gSt = r.ReadString(); var gTone = (EconomyTone)r.ReadByte();
        int iOv = r.ReadInt32(); int iEff = r.ReadInt32(); int iGlob = r.ReadInt32(); int iFair = r.ReadInt32(); string iSt = r.ReadString(); var iTone = (EconomyTone)r.ReadByte();
        return new TownEconomyView(
            wOv >= 0 ? wOv : null, wEff, wGlob, wSt, wTone,
            gOv >= 0 ? gOv : null, gEff, gGlob, pEff, gSt, gTone,
            iOv >= 0 ? iOv : null, iEff, iGlob, iFair, iSt, iTone);
    }

    static void WriteWorkLine(BinaryWriter w, WorkLine l)
    {
        w.Write(l.Key); w.Write(l.Name); w.Write(l.Where); w.Write((byte)l.Kind); w.Write(l.Places); w.Write((byte)l.Hours);
        WriteHolders(w, l.Holders); WriteStrings(w, l.Sites); w.Write((int)l.Sells);
        w.Write(l.Gate); w.Write(l.BuySurplus); w.Write(l.UniformKey); w.Write(l.Uniform);
        w.Write(l.Purse); w.Write(l.StockCount);
        w.Write(l.CustomWage.HasValue); if (l.CustomWage.HasValue) w.Write(l.CustomWage.Value);
        w.Write(l.TitleKey);
        w.Write(l.Caravans.Count);
        foreach (var c in l.Caravans)
        {
            w.Write(c.Number); w.Write(c.Leader); w.Write(c.Guards); w.Write(c.Approved); w.Write(c.Stage); w.Write(c.PackAnimals); w.Write(c.GuardAnimals); w.Write(c.Away);
            w.Write(c.Destination); w.Write(c.DestinationName); w.Write((int)c.ReturnGoods); w.Write(c.IsSupplyRoute);
        }
        w.Write(l.Patrols.Count);
        foreach (var p in l.Patrols) { w.Write(p.Number); w.Write(p.Leader); w.Write(p.Guards); w.Write(p.Road); w.Write(p.RoadName); w.Write(p.Stage); w.Write(p.Away); w.Write(p.RoadPos.X); w.Write(p.RoadPos.Y); w.Write(p.RoadRegion); }
        w.Write(l.PatrolsDefend);
        w.Write(l.CustomJob is not null);
        if (l.CustomJob is { } cj) WriteCustomJobView(w, cj);
        w.Write(l.AllPlaces); w.Write(l.Limited); w.Write(l.Hidden); w.Write((byte)l.SexRule);
    }

    static WorkLine ReadWorkLine(BinaryReader r)
    {
        string key = r.ReadString(); string name = r.ReadString(); string where = r.ReadString();
        var kind = (PostKind)r.ReadByte(); int places = r.ReadInt32(); var hours = (Hours)r.ReadByte();
        var holders = ReadHolders(r); var sites = ReadStrings(r); var sells = (Goods)r.ReadInt32();
        bool gate = r.ReadBoolean(); bool buy = r.ReadBoolean(); string uniformKey = r.ReadString(); string uniform = r.ReadString();
        long purse = r.ReadInt64(); int stockCount = r.ReadInt32();
        long? customWage = r.ReadBoolean() ? r.ReadInt64() : null;
        string titleKey = r.ReadString();
        int n = r.ReadInt32(); var caravans = new List<CaravanLine>(n);
        for (int i = 0; i < n; i++)
            caravans.Add(new CaravanLine(r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadBoolean(), r.ReadString(), r.ReadInt32(), r.ReadInt32())
            {
                Away = r.ReadBoolean(),
                Destination = r.ReadString(),
                DestinationName = r.ReadString(),
                ReturnGoods = (Goods)r.ReadInt32(),
                IsSupplyRoute = r.ReadBoolean(),
            });
        n = r.ReadInt32(); var patrols = new List<PatrolLine>(n);
        for (int i = 0; i < n; i++) patrols.Add(new PatrolLine(r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadString(), r.ReadString(), r.ReadString()) { Away = r.ReadBoolean(), RoadPos = new System.Numerics.Vector2(r.ReadSingle(), r.ReadSingle()), RoadRegion = r.ReadString() });
        bool defend = r.ReadBoolean();
        CustomJobView? customJob = r.ReadBoolean() ? ReadCustomJobView(r) : null;
        int allPlaces = r.ReadInt32(); bool limited = r.ReadBoolean(); bool hidden = r.ReadBoolean(); var sexRule = (WorkSexRule)r.ReadByte();
        return new WorkLine(key, name, where, kind, places, hours, holders, sites, sells)
        {
            AllPlaces = allPlaces, Limited = limited, Hidden = hidden, SexRule = sexRule,
            Gate = gate, BuySurplus = buy, UniformKey = uniformKey, Uniform = uniform, Purse = purse, StockCount = stockCount,
            CustomWage = customWage, TitleKey = titleKey, Caravans = caravans, Patrols = patrols, PatrolsDefend = defend, CustomJob = customJob,
        };
    }

    static void WriteHolders(BinaryWriter w, IReadOnlyList<HolderLine> holders)
    {
        w.Write(holders.Count);
        foreach (var h in holders)
        {
            WriteCharId(w, h.Id); w.Write(h.Name); w.Write((byte)h.Shift); w.Write(h.Eating); w.Write(h.Unpaid);
            w.Write(h.Group); w.Write(h.Pinned); w.Write(h.Approved); w.Write(h.GroupSize);
            w.Write(h.LastingId); w.Write((byte)h.Status); w.Write(h.RawName);
        }
    }

    static List<HolderLine> ReadHolders(BinaryReader r)
    {
        int n = r.ReadInt32(); var list = new List<HolderLine>(n);
        for (int i = 0; i < n; i++)
            list.Add(new HolderLine(ReadCharId(r), r.ReadString(), (Shift)r.ReadByte(), r.ReadBoolean(), r.ReadBoolean())
            { Group = r.ReadInt32(), Pinned = r.ReadBoolean(), Approved = r.ReadBoolean(), GroupSize = r.ReadInt32(), LastingId = r.ReadUInt64(), Status = (ResidentStatus)r.ReadByte(), RawName = r.ReadString() });
        return list;
    }

    static void WritePeople(BinaryWriter w, IReadOnlyList<PersonLine> people)
    {
        w.Write(people.Count);
        foreach (var p in people)
        {
            WriteCharId(w, p.Id); w.Write(p.Name); w.Write(p.Post); w.Write(p.FromPlayer); w.Write(p.Tag);
            w.Write(p.TwoSexes); w.Write(p.Female); w.Write(p.LastingId); w.Write((byte)p.Status);
            w.Write((byte)p.ActivityKind); w.Write(p.Activity);
            w.Write(p.IsRobot); w.Write(p.RelocateTo); w.Write(p.RawName);
            w.Write(p.CashCats); w.Write(p.CashNote);
            int statLen = Math.Min(p.Stats.Length, byte.MaxValue);
            w.Write((byte)statLen);
            for (int si = 0; si < statLen; si++) w.Write(p.Stats[si]);
        }
    }

    static List<PersonLine> ReadPeople(BinaryReader r, byte ver)
    {
        int n = r.ReadInt32(); var list = new List<PersonLine>(n);
        for (int i = 0; i < n; i++)
        {
            var id = ReadCharId(r); string name = r.ReadString(); string post = r.ReadString();
            bool fromPlayer = r.ReadBoolean(); string tag = r.ReadString();
            bool twoSexes = r.ReadBoolean(); bool female = r.ReadBoolean();
            ulong lastingId = r.ReadUInt64(); var status = (ResidentStatus)r.ReadByte();
            var actKind = (ResidentActivityKind)r.ReadByte(); string activity = r.ReadString();
            bool isRobot = r.ReadBoolean(); string relocateTo = r.ReadString(); string rawName = r.ReadString();
            long cashCats = 0L;
            string cashNote = "";
            short[] stats = [];
            if (ver >= 14)
            {
                cashCats = r.ReadInt64();
                cashNote = r.ReadString();
                int statLen = r.ReadByte();
                if (statLen > 0)
                {
                    stats = new short[statLen];
                    for (int si = 0; si < statLen; si++) stats[si] = r.ReadInt16();
                }
            }
            list.Add(new PersonLine(id, name, post, fromPlayer, tag, twoSexes, female, lastingId, status, actKind, activity, isRobot, relocateTo)
            {
                RawName = rawName,
                CashCats = cashCats,
                CashNote = cashNote,
                Stats = stats,
            });
        }
        return list;
    }

    static void WriteAnimals(BinaryWriter w, IReadOnlyList<AnimalLine> animals)
    {
        w.Write(animals.Count);
        foreach (var a in animals) { WriteCharId(w, a.Id); w.Write(a.Name); w.Write(a.Race); w.Write(a.Role); w.Write(a.Robot); w.Write(a.HasBackpack); w.Write(a.FromPlayer); }
    }

    static List<AnimalLine> ReadAnimals(BinaryReader r)
    {
        int n = r.ReadInt32(); var list = new List<AnimalLine>(n);
        for (int i = 0; i < n; i++) list.Add(new AnimalLine(ReadCharId(r), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean()));
        return list;
    }

    static void WriteBedView(BinaryWriter w, BedView b)
    {
        w.Write(b.Site); w.Write(b.Town); w.Write(b.Name); w.Write(b.BuildingId); w.Write(b.BuildingName);
        w.Write(b.IsRepairBed); w.Write(b.Forbidden);
        w.Write(b.Owners.Count);
        foreach (var (id, name) in b.Owners) { w.Write(id); w.Write(name); }
    }

    static BedView ReadBedView(BinaryReader r)
    {
        string site = r.ReadString(); int town = r.ReadInt32(); string name = r.ReadString();
        string bId = r.ReadString(); string bName = r.ReadString(); bool repair = r.ReadBoolean(); bool forbidden = r.ReadBoolean();
        int n = r.ReadInt32(); var owners = new List<(ulong, string)>(n);
        for (int i = 0; i < n; i++) owners.Add((r.ReadUInt64(), r.ReadString()));
        return new BedView(site, town, name, bId, bName, repair, forbidden, owners);
    }

    static void WriteCustomJobView(BinaryWriter w, CustomJobView cj)
    {
        w.Write(cj.Id); w.Write(cj.Name); w.Write(cj.Capacity); w.Write(cj.GuardClass); w.Write(cj.EffectiveGuardClass);
        w.Write(cj.StewardFills); w.Write(cj.DailyWageEstimate);
        w.Write(cj.Duties.Count);
        foreach (var d in cj.Duties) { w.Write((byte)d.Kind); w.Write(d.Site); w.Write(d.Offer); w.Write(d.Label); }
    }

    static CustomJobView ReadCustomJobView(BinaryReader r)
    {
        string id = r.ReadString(); string name = r.ReadString(); int cap = r.ReadInt32();
        bool gc = r.ReadBoolean(); bool egc = r.ReadBoolean(); bool sf = r.ReadBoolean(); long wage = r.ReadInt64();
        int n = r.ReadInt32(); var duties = new List<CustomDutyView>(n);
        for (int i = 0; i < n; i++) duties.Add(new CustomDutyView((CustomDutyKind)r.ReadByte(), r.ReadString(), r.ReadInt32(), r.ReadString()));
        return new CustomJobView(id, name, cap, gc, egc, sf, wage, duties);
    }

    static void WriteStrings(BinaryWriter w, IReadOnlyList<string> items)
    {
        w.Write(items.Count);
        foreach (string s in items) w.Write(s);
    }

    static List<string> ReadStrings(BinaryReader r)
    {
        int n = r.ReadInt32(); var list = new List<string>(n);
        for (int i = 0; i < n; i++) list.Add(r.ReadString());
        return list;
    }

    static void WriteNullableString(BinaryWriter w, string? s)
    {
        w.Write(s is not null);
        if (s is not null) w.Write(s);
    }

    static string? ReadNullableString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    internal static void WriteCharId(BinaryWriter w, CharacterId c) { w.Write(c.Slot); w.Write(c.Generation); }
    internal static CharacterId ReadCharId(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());
}
