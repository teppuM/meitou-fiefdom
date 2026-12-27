using Meitou.Modding;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Registers all player-facing Fiefdom <see cref="SimCommand"/> types with MeitouClient's networked command registry on 0.27.1+ via
/// <see cref="MpBridge.TryRegisterCommand{T}"/>, each paired with a compact binary codec and <see cref="FiefdomSystem.AllowForWorld"/> so
/// unauthorized remote seats are rejected at the server's command gate. Clean no-op on single-player 0.27.0 builds.
/// </summary>
static class FiefdomCommandCodecs
{
    static void Reg<T>(ModContext ctx, string name, Action<BinaryWriter, T> write, Func<BinaryReader, long, T> read) where T : SimCommand =>
        MpBridge.TryRegisterCommand(ctx, name, write, read, static (world, cmd) => FiefdomSystem.AllowForWorld(world, cmd));

    static void WriteC(BinaryWriter w, CharacterId c) => FiefdomViewCodec.WriteCharId(w, c);
    static CharacterId ReadC(BinaryReader r) => FiefdomViewCodec.ReadCharId(r);

    public static void RegisterAll(ModContext ctx)
    {
        // Town & permissions
        Reg<SetTown>(ctx, "set-town", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetTown(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetCityProperty>(ctx, "set-city-property", (w, c) => { w.Write(c.TownNumber); w.Write(c.On); }, (r, t) => new SetCityProperty(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetPublicTownJobs>(ctx, "set-public-town-jobs", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetPublicTownJobs(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetAllowMembersManage>(ctx, "set-allow-members", (w, c) => { w.Write(c.Town); w.Write(c.Allow); }, (r, t) => new SetAllowMembersManage(r.ReadInt32(), r.ReadBoolean()) { Tick = t });

        // Building, storage, shop, bed, and cosmetic post rules
        Reg<SetRule>(ctx, "set-rule", (w, c) => { w.Write(c.Site); w.Write((byte)c.Rule); w.Write(c.On); }, (r, t) => new SetRule(r.ReadString(), (BuildingRule)r.ReadByte(), r.ReadBoolean()) { Tick = t });
        Reg<SetMark>(ctx, "set-mark", (w, c) => { w.Write(c.Site); w.Write((byte)c.Mark); }, (r, t) => new SetMark(r.ReadString(), (StorageMark)r.ReadByte()) { Tick = t });
        Reg<SetLiving>(ctx, "set-living", (w, c) => { w.Write(c.Site); w.Write((byte)c.Living); }, (r, t) => new SetLiving(r.ReadString(), (Living)r.ReadByte()) { Tick = t });
        Reg<SetDuty>(ctx, "set-duty", (w, c) => { w.Write(c.Site); w.Write(c.Gate); }, (r, t) => new SetDuty(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetSells>(ctx, "set-sells", (w, c) => { w.Write(c.Site); w.Write((int)c.Goods); }, (r, t) => new SetSells(r.ReadString(), (Goods)r.ReadInt32()) { Tick = t });
        Reg<SetBuySurplus>(ctx, "set-buy-surplus", (w, c) => { w.Write(c.Site); w.Write(c.On); }, (r, t) => new SetBuySurplus(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetCosmeticPost>(ctx, "set-cosmetic-post", (w, c) => { w.Write(c.Site); w.Write(c.On); }, (r, t) => new SetCosmeticPost(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetBedForbidden>(ctx, "set-bed-forbidden", (w, c) => { w.Write(c.Site); w.Write(c.Forbidden); }, (r, t) => new SetBedForbidden(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<ToggleBedOwner>(ctx, "toggle-bed-owner", (w, c) => { w.Write(c.Site); w.Write(c.ResidentId); }, (r, t) => new ToggleBedOwner(r.ReadString(), r.ReadUInt64()) { Tick = t });
        Reg<ClearBedOwners>(ctx, "clear-bed-owners", (w, c) => w.Write(c.Site), (r, t) => new ClearBedOwners(r.ReadString()) { Tick = t });

        // Settlers, residents, and hiring
        Reg<SetOpen>(ctx, "set-open", (w, c) => { w.Write(c.Town); w.Write(c.Open); }, (r, t) => new SetOpen(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetCap>(ctx, "set-cap", (w, c) => { w.Write(c.Town); w.Write(c.Cap); }, (r, t) => new SetCap(r.ReadInt32(), r.ReadInt32()) { Tick = t });
        Reg<SetPace>(ctx, "set-pace", (w, c) => { w.Write(c.Town); w.Write((byte)c.Pace); }, (r, t) => new SetPace(r.ReadInt32(), (ArrivalPace)r.ReadByte()) { Tick = t });
        Reg<SetAllowHarmed>(ctx, "set-allow-harmed", (w, c) => { w.Write(c.Town); w.Write(c.Allow); }, (r, t) => new SetAllowHarmed(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetRaceBlocked>(ctx, "set-race-blocked", (w, c) => { w.Write(c.Town); w.Write(c.Race); w.Write(c.Blocked); }, (r, t) => new SetRaceBlocked(r.ReadInt32(), r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<AppointSteward>(ctx, "appoint-steward", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); }, (r, t) => new AppointSteward(r.ReadInt32(), ReadC(r)) { Tick = t });
        Reg<AppointCaptain>(ctx, "appoint-captain", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); }, (r, t) => new AppointCaptain(r.ReadInt32(), ReadC(r)) { Tick = t });
        Reg<AnswerGroup>(ctx, "answer-group", (w, c) => { w.Write(c.Serial); w.Write(c.Accept); }, (r, t) => new AnswerGroup(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<EvictResident>(ctx, "evict-resident", (w, c) => { WriteC(w, c.Character); w.Write(c.LastingId); }, (r, t) => new EvictResident(ReadC(r)) { Tick = t, LastingId = r.ReadUInt64() });
        Reg<RelocateResident>(ctx, "relocate-resident", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); w.Write(c.DestTownKey ?? ""); w.Write(c.LastingId); }, (r, t) => new RelocateResident(r.ReadInt32(), ReadC(r), r.ReadString(), r.ReadUInt64()) { Tick = t });
        Reg<SettleMember>(ctx, "settle-member", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); }, (r, t) => new SettleMember(r.ReadInt32(), ReadC(r)) { Tick = t });
        Reg<ReclaimResident>(ctx, "reclaim-resident", (w, c) => WriteC(w, c.Character), (r, t) => new ReclaimResident(ReadC(r)) { Tick = t });
        Reg<ReleaseGuard>(ctx, "release-guard", (w, c) => { WriteC(w, c.Character); w.Write(c.LastingId); }, (r, t) => new ReleaseGuard(ReadC(r)) { Tick = t, LastingId = r.ReadUInt64() });
        Reg<StartHireTalk>(ctx, "start-hire-talk", (w, c) => { WriteC(w, c.Talker); WriteC(w, c.Resident); }, (r, t) => new StartHireTalk(ReadC(r), ReadC(r)) { Tick = t });
        Reg<HireResident>(ctx, "hire-resident", (w, c) => WriteC(w, c.Resident), (r, t) => new HireResident(ReadC(r)) { Tick = t });
        Reg<CloseHireTalk>(ctx, "close-hire-talk", (_, _) => { }, (_, t) => new CloseHireTalk { Tick = t });

        // Work posts, shifts, titles, uniforms
        Reg<AddWorker>(ctx, "add-worker", (w, c) => { w.Write(c.Town); w.Write(c.Line); WriteC(w, c.Character); }, (r, t) => new AddWorker(r.ReadInt32(), r.ReadString(), ReadC(r)) { Tick = t });
        Reg<RemoveWorker>(ctx, "remove-worker", (w, c) => { w.Write(c.Town); w.Write(c.Line); }, (r, t) => new RemoveWorker(r.ReadInt32(), r.ReadString()) { Tick = t });
        Reg<SetLineHours>(ctx, "set-line-hours", (w, c) => { w.Write(c.Town); w.Write(c.Line); w.Write((byte)c.Hours); }, (r, t) => new SetLineHours(r.ReadInt32(), r.ReadString(), (Hours)r.ReadByte()) { Tick = t });
        Reg<SetLinePlaces>(ctx, "set-line-places", (w, c) => { w.Write(c.Town); w.Write(c.Line); w.Write(c.Places); }, (r, t) => new SetLinePlaces(r.ReadInt32(), r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<SetLineHidden>(ctx, "set-line-hidden", (w, c) => { w.Write(c.Town); w.Write(c.Line); w.Write(c.Hidden); }, (r, t) => new SetLineHidden(r.ReadInt32(), r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<PutIdleToWork>(ctx, "put-idle-to-work", (w, c) => w.Write(c.Town), (r, t) => new PutIdleToWork(r.ReadInt32()) { Tick = t });
        Reg<AssignPost>(ctx, "assign-post", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); w.Write(c.Site); w.Write(c.Offer); }, (r, t) => new AssignPost(r.ReadInt32(), ReadC(r), r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<ClearPost>(ctx, "clear-post", (w, c) => { WriteC(w, c.Character); w.Write(c.LastingId); }, (r, t) => new ClearPost(ReadC(r)) { Tick = t, LastingId = r.ReadUInt64() });
        Reg<SetShift>(ctx, "set-shift", (w, c) => { WriteC(w, c.Character); w.Write((byte)c.Shift); }, (r, t) => new SetShift(ReadC(r), (Shift)r.ReadByte()) { Tick = t });
        Reg<SetJobTitle>(ctx, "set-job-title",
            (w, c) => { w.Write(c.TitleKey ?? ""); w.Write(c.Before ?? ""); w.Write(c.After ?? ""); w.Write(c.Replace ?? ""); w.Write((byte)c.Dialogue); w.Write((byte)c.Places); },
            (r, t) => new SetJobTitle(r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString(), (JobTitleDialogueMode)r.ReadByte(), (JobTitlePlaces)r.ReadByte()) { Tick = t });
        Reg<SetUniform>(ctx, "set-uniform", (w, c) => { w.Write(c.Town); WriteC(w, c.From); }, (r, t) => new SetUniform(r.ReadInt32(), ReadC(r)) { Tick = t });
        Reg<SetJobUniform>(ctx, "set-job-uniform", (w, c) => { w.Write(c.Town); w.Write(c.JobKey); WriteC(w, c.From); w.Write(c.Clear); }, (r, t) => new SetJobUniform(r.ReadInt32(), r.ReadString(), ReadC(r), r.ReadBoolean()) { Tick = t });

        // Policies, prisoners, slaves, law
        Reg<SetAttackOnSight>(ctx, "set-attack-race", (w, c) => { w.Write(c.Town); w.Write(c.Race); w.Write(c.Attack); }, (r, t) => new SetAttackOnSight(r.ReadInt32(), r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetFactionAttack>(ctx, "set-attack-faction", (w, c) => { w.Write(c.Town); w.Write(c.Faction); w.Write(c.Attack); }, (r, t) => new SetFactionAttack(r.ReadInt32(), r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetEnslavePolicy>(ctx, "set-enslave-policy", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetEnslavePolicy(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetRecruitPolicy>(ctx, "set-recruit-policy", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetRecruitPolicy(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetAutoCageHostiles>(ctx, "set-auto-cage", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetAutoCageHostiles(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetCiviliansJoinFights>(ctx, "set-civ-fights", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetCiviliansJoinFights(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetLocalResidentLife>(ctx, "set-local-life", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetLocalResidentLife(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetTownEconomy>(ctx, "set-town-economy", (w, c) => { w.Write(c.Town); w.Write((byte)c.Field); w.Write(c.Value ?? -1); }, (r, t) => { int town = r.ReadInt32(); var field = (TownEconomyField)r.ReadByte(); int v = r.ReadInt32(); return new SetTownEconomy(town, field, v >= 0 ? v : null) { Tick = t }; });
        Reg<SetTownPolicy>(ctx, "set-town-policy", (w, c) => { w.Write(c.Town); w.Write((byte)c.Kind); w.Write(c.Key); w.Write(c.Value); }, (r, t) => new SetTownPolicy(r.ReadInt32(), (PolicyKind)r.ReadByte(), r.ReadString(), r.ReadByte()) { Tick = t });
        Reg<FreeTownSlave>(ctx, "free-town-slave", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); }, (r, t) => new FreeTownSlave(r.ReadInt32(), ReadC(r)) { Tick = t });
        Reg<SetSentence>(ctx, "set-sentence", (w, c) => { w.Write(c.Town); WriteC(w, c.Character); w.Write((byte)c.Sentence); }, (r, t) => new SetSentence(r.ReadInt32(), ReadC(r), (Sentence)r.ReadByte()) { Tick = t });
        Reg<SetLawPolicy>(ctx, "set-law-policy", (w, c) => { w.Write(c.Town); w.Write((byte)c.Policy); }, (r, t) => new SetLawPolicy(r.ReadInt32(), (LawPolicy)r.ReadByte()) { Tick = t });
        Reg<ResolveCrime>(ctx, "resolve-crime", (w, c) => { w.Write(c.Town); w.Write(c.Serial); w.Write((byte)c.Action); }, (r, t) => new ResolveCrime(r.ReadInt32(), r.ReadInt32(), (CrimeAction)r.ReadByte()) { Tick = t });

        // Traders, caravans, patrols, animals
        Reg<SetTraderDestination>(ctx, "set-trader-dest", (w, c) => { w.Write(c.Town); w.Write(c.Destination); }, (r, t) => new SetTraderDestination(r.ReadInt32(), r.ReadString()) { Tick = t });
        Reg<SetTraderGoods>(ctx, "set-trader-goods", (w, c) => { w.Write(c.Town); w.Write((int)c.Kind); w.Write(c.On); }, (r, t) => new SetTraderGoods(r.ReadInt32(), (Goods)r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetTraderQualityCap>(ctx, "set-trader-quality-cap", (w, c) => { w.Write(c.Town); w.Write(c.Armour); w.Write(c.MaxGrade); }, (r, t) => new SetTraderQualityCap(r.ReadInt32(), r.ReadBoolean(), r.ReadByte()) { Tick = t });
        Reg<ClearTraderSalesHistory>(ctx, "clear-trader-sales", (w, c) => w.Write(c.Town), (r, t) => new ClearTraderSalesHistory(r.ReadInt32()) { Tick = t });
        Reg<SetIncinerateFilter>(ctx, "set-incinerate-filter", (w, c) => { w.Write(c.Town); w.Write((byte)c.Categories); w.Write(c.MaxGrade); }, (r, t) => new SetIncinerateFilter(r.ReadInt32(), (IncinerateCategory)r.ReadByte(), r.ReadByte()) { Tick = t });
        Reg<ToggleDisposalBox>(ctx, "toggle-disposal-box", (w, c) => { w.Write(c.Town); w.Write(c.BoxSiteId ?? ""); }, (r, t) => new ToggleDisposalBox(r.ReadInt32(), r.ReadString()) { Tick = t });
        Reg<SetBoxNeverSell>(ctx, "set-box-never-sell", (w, c) => { w.Write(c.Site ?? ""); w.Write(c.NeverSell); }, (r, t) => new SetBoxNeverSell(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetReserveFloor>(ctx, "set-reserve-floor", (w, c) => { w.Write(c.Town); w.Write(c.IsCategory); w.Write(c.Key ?? ""); w.Write(c.Floor); }, (r, t) => new SetReserveFloor(r.ReadInt32(), r.ReadBoolean(), r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<SetPrisonerConvoyRules>(ctx, "set-prisoner-convoy-rules", (w, c) => { w.Write(c.Town); w.Write(c.MinBatch); w.Write(c.ForwardAll); }, (r, t) => new SetPrisonerConvoyRules(r.ReadInt32(), r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetGuardCaravan>(ctx, "set-guard-caravan", (w, c) => { w.Write(c.Town); WriteC(w, c.Guard); w.Write(c.Number); }, (r, t) => new SetGuardCaravan(r.ReadInt32(), ReadC(r), r.ReadInt32()) { Tick = t });
        Reg<ArrangeCaravans>(ctx, "arrange-caravans", (w, c) => w.Write(c.Town), (r, t) => new ArrangeCaravans(r.ReadInt32()) { Tick = t });
        Reg<SetCaravanApproved>(ctx, "set-caravan-approved", (w, c) => { w.Write(c.Town); w.Write(c.Number); w.Write(c.On); }, (r, t) => new SetCaravanApproved(r.ReadInt32(), r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetCaravanRoute>(ctx, "set-caravan-route", (w, c) => { w.Write(c.Town); w.Write(c.Number); w.Write(c.Destination ?? ""); w.Write((int)c.ReturnGoods); }, (r, t) => new SetCaravanRoute(r.ReadInt32(), r.ReadInt32(), r.ReadString(), (Goods)r.ReadInt32()) { Tick = t });
        Reg<SetCaptiveTransfer>(ctx, "set-captive-transfer", (w, c) => { w.Write(c.Town); WriteC(w, c.Captive); w.Write(c.DestTownKey ?? ""); w.Write(c.LastingId); }, (r, t) => new SetCaptiveTransfer(r.ReadInt32(), ReadC(r), r.ReadString(), r.ReadUInt64()) { Tick = t });
        Reg<SetOverflowPrisonerTown>(ctx, "set-overflow-prison", (w, c) => { w.Write(c.Town); w.Write(c.DestTownKey ?? ""); }, (r, t) => new SetOverflowPrisonerTown(r.ReadInt32(), r.ReadString()) { Tick = t });
        Reg<SetAnimalCaravan>(ctx, "set-animal-caravan", (w, c) => { w.Write(c.Town); WriteC(w, c.Animal); w.Write(c.Number); }, (r, t) => new SetAnimalCaravan(r.ReadInt32(), ReadC(r), r.ReadInt32()) { Tick = t });
        Reg<SetPatrolRoad>(ctx, "set-patrol-road", (w, c) => { w.Write(c.Town); w.Write(c.Number); w.Write(c.Road); }, (r, t) => new SetPatrolRoad(r.ReadInt32(), r.ReadInt32(), r.ReadString()) { Tick = t });
        Reg<SetRoadGuardPatrol>(ctx, "set-road-guard-patrol", (w, c) => { w.Write(c.Town); WriteC(w, c.Guard); w.Write(c.Number); }, (r, t) => new SetRoadGuardPatrol(r.ReadInt32(), ReadC(r), r.ReadInt32()) { Tick = t });
        Reg<ArrangePatrols>(ctx, "arrange-patrols", (w, c) => w.Write(c.Town), (r, t) => new ArrangePatrols(r.ReadInt32()) { Tick = t });
        Reg<SetPatrolsDefend>(ctx, "set-patrols-defend", (w, c) => { w.Write(c.Town); w.Write(c.On); }, (r, t) => new SetPatrolsDefend(r.ReadInt32(), r.ReadBoolean()) { Tick = t });
        Reg<SetAnimalCap>(ctx, "set-animal-cap", (w, c) => { w.Write(c.Town); w.Write(c.Cap); }, (r, t) => new SetAnimalCap(r.ReadInt32(), r.ReadInt32()) { Tick = t });
        Reg<SetAnimalRole>(ctx, "set-animal-role", (w, c) => { w.Write(c.Town); WriteC(w, c.Animal); w.Write((byte)c.Role); w.Write(c.Site); w.Write(c.JobType); }, (r, t) => new SetAnimalRole(r.ReadInt32(), ReadC(r), (AnimalRole)r.ReadByte(), r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<ReclaimAnimal>(ctx, "reclaim-animal", (w, c) => WriteC(w, c.Animal), (r, t) => new ReclaimAnimal(ReadC(r)) { Tick = t });
        Reg<EvictAnimal>(ctx, "evict-animal", (w, c) => WriteC(w, c.Animal), (r, t) => new EvictAnimal(ReadC(r)) { Tick = t });

        // Custom jobs & batch storage
        Reg<BatchSetTownStock>(ctx, "batch-town-stock",
            (w, c) => { w.Write(c.Town); w.Write(c.BuildingSite ?? ""); w.Write(c.TownStock); },
            (r, t) => new BatchSetTownStock(r.ReadInt32(), r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<ApplyCustomJobPreset>(ctx, "cj-apply-preset",
            (w, c) =>
            {
                var duties = c.Duties ?? [];
                int count = Math.Min(duties.Count, 64);
                w.Write(c.Town); w.Write(c.Name ?? ""); w.Write(c.Capacity); w.Write(c.GuardClass); w.Write(c.StewardFills);
                w.Write(count);
                for (int i = 0; i < count; i++) w.Write((byte)duties[i]);
            },
            (r, t) =>
            {
                int town = r.ReadInt32(); string name = r.ReadString(); int cap = r.ReadInt32(); bool gc = r.ReadBoolean(); bool sf = r.ReadBoolean();
                int count = Math.Clamp(r.ReadInt32(), 0, 64);
                var duties = new List<CustomDutyKind>(count);
                for (int i = 0; i < count; i++) duties.Add((CustomDutyKind)r.ReadByte());
                return new ApplyCustomJobPreset(town, name, cap, gc, sf, duties) { Tick = t };
            });
        Reg<CreateCustomJob>(ctx, "cj-create", (w, c) => { w.Write(c.Town); w.Write(c.Name); w.Write(c.BaselineKey); }, (r, t) => new CreateCustomJob(r.ReadInt32(), r.ReadString(), r.ReadString()) { Tick = t });
        Reg<RenameCustomJob>(ctx, "cj-rename", (w, c) => { w.Write(c.JobId); w.Write(c.Name); }, (r, t) => new RenameCustomJob(r.ReadString(), r.ReadString()) { Tick = t });
        Reg<SetCustomJobCapacity>(ctx, "cj-capacity", (w, c) => { w.Write(c.JobId); w.Write(c.Capacity); }, (r, t) => new SetCustomJobCapacity(r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<SetCustomJobGuardClass>(ctx, "cj-guard-class", (w, c) => { w.Write(c.JobId); w.Write(c.GuardClass); }, (r, t) => new SetCustomJobGuardClass(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<SetCustomJobStewardFills>(ctx, "cj-steward-fills", (w, c) => { w.Write(c.JobId); w.Write(c.StewardFills); }, (r, t) => new SetCustomJobStewardFills(r.ReadString(), r.ReadBoolean()) { Tick = t });
        Reg<AddCustomJobDuty>(ctx, "cj-add-duty", (w, c) => { w.Write(c.JobId); w.Write((byte)c.Kind); w.Write(c.Site); w.Write(c.Offer); }, (r, t) => new AddCustomJobDuty(r.ReadString(), (CustomDutyKind)r.ReadByte(), r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<RemoveCustomJobDuty>(ctx, "cj-remove-duty", (w, c) => { w.Write(c.JobId); w.Write(c.Index); }, (r, t) => new RemoveCustomJobDuty(r.ReadString(), r.ReadInt32()) { Tick = t });
        Reg<MoveCustomJobDuty>(ctx, "cj-move-duty", (w, c) => { w.Write(c.JobId); w.Write(c.Index); w.Write(c.Delta); }, (r, t) => new MoveCustomJobDuty(r.ReadString(), r.ReadInt32(), r.ReadInt32()) { Tick = t });
        Reg<DeleteCustomJob>(ctx, "cj-delete", (w, c) => w.Write(c.JobId), (r, t) => new DeleteCustomJob(r.ReadString()) { Tick = t });
        Reg<AddCustomJobWorker>(ctx, "cj-add-worker", (w, c) => { w.Write(c.Town); w.Write(c.JobId); WriteC(w, c.Character); }, (r, t) => new AddCustomJobWorker(r.ReadInt32(), r.ReadString(), ReadC(r)) { Tick = t });
        Reg<RemoveCustomJobWorker>(ctx, "cj-remove-worker", (w, c) => { w.Write(c.Town); w.Write(c.JobId); WriteC(w, c.Character); }, (r, t) => new RemoveCustomJobWorker(r.ReadInt32(), r.ReadString(), ReadC(r)) { Tick = t });
    }
}
