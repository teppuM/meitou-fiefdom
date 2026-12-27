using System.Runtime.CompilerServices;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;
using Meitou.Simulation;

[assembly: InternalsVisibleTo("Fiefdom.Tests")]

namespace Fiefdom;

/// <summary>
/// The mod's entry: sorts the game's buildings into those that can take rules and storage boxes, and registers the Fiefdom system and its
/// interface.
/// </summary>
public sealed class FiefdomMod : IMod
{
    /// <summary>
    /// Sorts the buildings, then registers the system (after every standard system) and the interface.
    /// </summary>
    public void Initialize(ModContext context)
    {
        FiefdomSystem.Context = context;
        context.AddTranslations("fiefdom");
        FiefdomText.Load(context, "fiefdom");
        FiefdomSystem.RollPurpose = context.RngPurpose;
        FiefdomSettings.Group = context.AddSettings(FiefdomSettings.Current);
        Placement.Register(context);
        context.Log("town squads get their own squad options");
        SortBuildings(context.Data);
        string settlers = SettlerData.Load(context.Data, context.Log);
        string catalog = ShopCatalog.Load(context.Data, context.Log);
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.MerchantRow, "Keeping a shop counter");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.RunnerRow, "Hauling town supplies");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.KitRow, "Fetching a first aid kit");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.VisitorSitRow, "Sitting in town");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.TraderRow, "Trading by caravan");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.PatrolRow, "Leading a road patrol");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.StewardRow, "Stewarding the town");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.GateGuardRow, "Guarding the gate");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.JailorRow, "Tending prisoners");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.SlaveCageRow, "Returning to cage");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.StandPostRow, "Working at post");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.BeastHandlerRow, "Tending beasts");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.ExecutionRow, "Carrying out an execution");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.RestRow, "Resting");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.IdleRestRow, "Resting in town");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.UnloadRow, "Clearing excess items");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.ButcherRow, "Butchering animals");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.MusterRow, "Holding muster post");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.IncinerateRow, "Incinerating items");
        context.AddSystem(FiefdomSystem.ModId, FiefdomSystem.Create, SystemAnchor.End);
        var viewCodec = new FiefdomViewCodec();
        if (MpBridge.Available)
        {
            MpBridge.TryRegisterSnapshotExtra(context, FiefdomViewCodec.ExtraName, viewCodec);
            FiefdomCommandCodecs.RegisterAll(context);
            context.Log("multiplayer bridge active (networked commands, snapshot view, faction roles)");
        }
        else
        {
            context.Log("single-player MeitouClient build detected (multiplayer bridge inactive)");
        }
        EngineHooks.RegisterSlaveInventoryAccess(context);
        context.Log(Spawns.SupportsAllowedRaces
            ? "settler race spawn filter active (SpawnOptions.AllowedRaces)"
            : "settler race spawn filter inactive (waiting for MeitouClient with SpawnOptions.AllowedRaces; using arrival partial admission)");
        context.AddUi(new FiefdomUi());
        context.AddFrame(frame =>
        {
            EngineHooks.BeginFrame();
            FiefdomUi.UiScale = frame.UiScale;
            FiefdomViewCodec.SyncFromSnapshot(frame.Snapshot, viewCodec);
            FiefdomUi.SyncTargetedCharacter(frame.Snapshot);
        });
        AddConsoleRows(context);
        AddRow(context, "Fiefdom: bring settlers now", BringNow);
        AddRow(context, "Fiefdom: plan beds in homes (testing)", PlanBedsNow, hasField: true);
        AddRow(context, "Fiefdom: make the selected character steward", StewardNow);
        AddRow(context, "Fiefdom: residents take open work posts (testing)", PostsNow);
        AddRow(context, "Fiefdom: plan a shop counter in homes (testing)", CounterNow, hasField: true);
        AddRow(context, "Fiefdom: put food in town stock (testing)", FoodNow, hasField: true);
        AddRow(context, "Fiefdom: plan two beds in each guardhouse (testing)", GuardBedsNow);
        AddRow(context, "Fiefdom: bring visitors now (testing)", VisitorsNow, hasField: true);
        AddRow(context, "Fiefdom: bring a trader caravan now (testing)", context =>
        {
            foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new BringCaravan(town) { Tick = context.Tick });
            return "A caravan is due now in every town open to the public with a staffed shop.";
        });
        AddRow(context, "Fiefdom: put first aid kits in town stock (testing)", KitsNow, hasField: true);
        AddRow(context, "Fiefdom: log what townspeople are doing", MindsNow);
        AddRow(context, "Fiefdom: set relations with a faction (testing)", RelationNow, hasField: true);
        AddRow(context, "Fiefdom: settle selected character in town (testing)", SettleNow);
        AddRow(context, "Fiefdom: reclaim first settled resident (testing)", ReclaimNow);
        AddRow(context, "Fiefdom: make the selected character guard captain (testing)", CaptainNow);
        AddRow(context, "Fiefdom: plan furniture in each guardhouse (testing)", GuardFurnitureNow, hasField: true);
        AddRow(context, "Fiefdom: put first aid kits in town shops (testing)", ShopKitsNow, hasField: true);
        AddRow(context, "Fiefdom: make the selected character's outfit the guard uniform (testing)", UniformNow);
        AddRow(context, "Fiefdom: set the game speed, up to 20 (testing)", SpeedNow, hasField: true);
        AddRow(context, "Fiefdom: put the guard uniform in town stock (testing)", c => StockUniform(c, StockUniformWhere.TownStock));
        AddRow(context, "Fiefdom: put the guard uniform in guardhouse armories (testing)", c => StockUniform(c, StockUniformWhere.Armories));
        AddRow(context, "Fiefdom: put the guard uniform in town shops (testing)", c => StockUniform(c, StockUniformWhere.Shops));
        AddRow(context, "Fiefdom: take the first guard off the guards (testing)", GuardOffNow);
        AddRow(context, "Fiefdom: set job title (testing)", SetTitleNow, hasField: true);
        AddRow(context, "Fiefdom: toggle cosmetic work post (testing)", CosmeticPostNow);
        AddRow(context, "Fiefdom: toggle enslave policy (testing)", EnslavePolicyNow);
        AddRow(context, "Fiefdom: multiplayer status", _ =>
        {
            var v = FiefdomSystem.View;
            var lv = FiefdomSystem.LocalViewer;
            var first = v.Details.Values.OrderBy(t => t.Number).FirstOrDefault();
            string tinfo = first is null ? "none" : $"{first.Name} (owner={first.OwnerFaction}, res={first.Residents}, autoCage={first.AutoCageHostiles}, allowMembers={first.AllowMembersManage})";
            return $"Fiefdom: towns={v.Towns.Count}, seat={lv.SeatId}, faction={lv.Faction}, role={lv.Role}, mp={lv.IsMultiplayer}, town={tinfo}";
        });
        AddRow(context, "Fiefdom: toggle auto-cage hostiles (testing)", context =>
        {
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                bool next = !town.AutoCageHostiles;
                context.Enqueue(new SetAutoCageHostiles(town.Number, next) { Tick = context.Tick });
                return $"{town.Name}: auto-cage hostiles {(next ? "ON" : "OFF")}.";
            }
            return "No Fiefdom town.";
        });
        AddRow(context, "Fiefdom: toggle civilians join fights (testing)", context =>
        {
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                bool next = !town.CiviliansJoinFights;
                context.Enqueue(new SetCiviliansJoinFights(town.Number, next) { Tick = context.Tick });
                return $"{town.Name}: civilians join fights {(next ? "ON" : "OFF")}.";
            }
            return "No Fiefdom town.";
        });
        AddRow(context, "Fiefdom: toggle member management (testing)", context =>
        {
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                bool next = !town.AllowMembersManage;
                context.Enqueue(new SetAllowMembersManage(town.Number, next) { Tick = context.Tick });
                return $"{town.Name}: member management {(next ? "ON" : "OFF")}.";
            }
            return "No Fiefdom town.";
        });
        AddRow(context, "Fiefdom: open hire talk with first resident (testing)", HireTalkNow);
        AddRow(context, "Fiefdom: hire first resident (testing)", HireResidentNow);
        AddRow(context, "Fiefdom: manage inventory of first resident (testing)", ManageInventoryNow);
        AddRow(context, "Fiefdom: spawn caged prisoner (testing)", SpawnPrisonerNow);
        AddRow(context, "Fiefdom: free first town slave (testing)", FreeSlaveNow);
        AddRow(context, "Fiefdom: spawn test pack bull in squad (testing)", SpawnTestAnimalNow);
        AddRow(context, "Fiefdom: add a caravan trader (testing)", context => AddToLineNow(context, PostKind.Trader));
        AddRow(context, "Fiefdom: add a caravan guard (testing)", context => AddToLineNow(context, PostKind.CaravanGuard));
        AddRow(context, "Fiefdom: add a road patrol leader (testing)", context => AddToLineNow(context, PostKind.PatrolLeader));
        AddRow(context, "Fiefdom: add a road patrol guard (testing)", context => AddToLineNow(context, PostKind.RoadGuard));
        AddRow(context, "Fiefdom: add a jailor (testing)", context => AddToLineNow(context, PostKind.Jailor));
        AddRow(context, "Fiefdom: add a gate guard (testing)", context => AddToLineNow(context, PostKind.GateGuard));
        AddRow(context, "Fiefdom: add a guard to the first guardhouse, by name (testing)", context =>
        {
            string name = context.Field.Trim();
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                if (town.Lines.FirstOrDefault(l => l.Kind == PostKind.Guard) is not { } line) continue;
                var guards = new HashSet<CharacterId>(town.Lines.Where(l => l.Kind is PostKind.Guard or PostKind.GateGuard).SelectMany(l => l.Holders).Select(h => h.Id));
                var who = town.People.FirstOrDefault(p => !guards.Contains(p.Id) && p.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
                if (who is null) return "No such townsperson.";
                context.Enqueue(new AddWorker(town.Number, line.Key, who.Id) { Tick = context.Tick });
                return $"{town.Name}: adding {who.Name} to {line.Name}.";
            }
            return "No Fiefdom town.";
        }, hasField: true);
        AddRow(context, "Fiefdom: set every road patrol's road, nearest town first (testing)", SetPatrolRoadsNow, hasField: true);
        AddRow(context, "Fiefdom: arrange road patrols evenly (testing)", context =>
        {
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                context.Enqueue(new ArrangePatrols(town.Number) { Tick = context.Tick });
                return $"{town.Name}: arranging road patrols evenly.";
            }
            return "No Fiefdom town.";
        });
        AddRow(context, "Fiefdom: log the road patrols (testing)", LogPatrolsNow);
        AddRow(context, "Fiefdom: log the work lines and custom jobs", LogWorkLinesNow);
        AddRow(context, "Fiefdom: set road patrol hours: day, night, both or two (testing)", context =>
        {
            var hours = context.Field.Trim() switch { "night" => Hours.Night, "both" => Hours.DayAndNight, "two" => Hours.TwoShifts, _ => Hours.Day };
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
                if (town.Lines.FirstOrDefault(l => l.Kind == PostKind.PatrolLeader) is { } line)
                {
                    context.Enqueue(new SetLineHours(town.Number, line.Key, hours) { Tick = context.Tick });
                    return $"{town.Name}: road patrols keep {hours}.";
                }
            return "No Fiefdom town.";
        }, hasField: true);
        AddRow(context, "Fiefdom: line places: <words of the line's name> <number or all> (testing)", context =>
        {
            var field = context.Field.Trim();
            int cut = field.LastIndexOf(' ');
            if (cut <= 0) return "Give a line's name and a number or all.";
            string words = field[..cut].Trim(), value = field[(cut + 1)..];
            int places = value == "all" ? -1 : int.TryParse(value, out int n) ? n : -2;
            if (places < -1) return "The places must be a number or all.";
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
                if (town.Lines.FirstOrDefault(l => l.AllPlaces >= 0 && l.Name.Contains(words, StringComparison.OrdinalIgnoreCase)) is { } line)
                {
                    context.Enqueue(new SetLinePlaces(town.Number, line.Key, places) { Tick = context.Tick });
                    return $"{town.Name}: {line.Name} ({line.Key}) places {value}, was {(line.Limited ? line.Places.ToString() : "all")} of {line.AllPlaces}.";
                }
            return "No such line.";
        }, hasField: true);
        AddRow(context, "Fiefdom: toggle road patrols defending the town (testing)", context =>
        {
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
                if (town.Lines.FirstOrDefault(l => l.Kind == PostKind.PatrolLeader) is { } line)
                {
                    context.Enqueue(new SetPatrolsDefend(town.Number, !line.PatrolsDefend) { Tick = context.Tick });
                    return $"{town.Name}: road patrols {(line.PatrolsDefend ? "stay out" : "defend the town")} in a raid.";
                }
            return "No Fiefdom town.";
        });
        AddRow(context, "Fiefdom: send out every caravan (testing)", SendCaravansNow);
        AddRow(context, "Fiefdom: arrange caravans evenly (testing)", ArrangeCaravansNow);
        AddRow(context, "Fiefdom: log the caravans (testing)", LogCaravansNow);
        AddRow(context, "Fiefdom: add a pack animal (testing)", context => AddAnimalNow(context, FiefdomSystem.PackAnimalLine));
        AddRow(context, "Fiefdom: add a caravan guard animal (testing)", context => AddAnimalNow(context, FiefdomSystem.CaravanAnimalLine));
        AddRow(context, "Fiefdom: move the first caravan animal to the next caravan (testing)", CycleAnimalNow);
        AddRow(context, "Fiefdom: let the town keep ten animals (testing)", AnimalCapNow);
        AddRow(context, "Fiefdom: make a townsperson steward, by name or the first idle; none dismisses (testing)", StewardByNameNow, hasField: true);
        AddRow(context, "Fiefdom: log the steward and the prisoners (testing)", LogStewardNow);
        AddRow(context, "Fiefdom: sentence a prisoner: none, keep, enslave or free, and its number (testing)", SentenceNow, hasField: true);
        AddRow(context, "Fiefdom: send the selected character to an inn bed (testing)", InnBedNow, hasField: true);
        AddRow(context, "Fiefdom: set town economy worker|guard|inn <cats|default> (testing)", context =>
        {
            var town = FiefdomSystem.View.Details.Values.OrderBy(t => t.Number).FirstOrDefault();
            if (town is null) return "No Fiefdom town.";
            string field = (context.Field ?? "").Trim();
            if (field.Length == 0)
            {
                var e = town.Economy;
                return $"{town.Name}: worker={e.EffectiveWorkerWage}c ({FiefdomText.Plain(e.WorkerWageStatus)}); guard={e.EffectiveGuardWage}c ({FiefdomText.Plain(e.GuardWageStatus)}); inn={e.EffectiveInnPrice}c/ceil={e.FairInnCeiling}c ({FiefdomText.Plain(e.InnPriceStatus)}); pull={town.Pull} [{string.Join("; ", town.PullReasons)}]; budgetWages={town.Budget.TotalWagesPerDay}c";
            }
            var parts = field.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return "Use: worker|guard|inn <cats|default>.";
            TownEconomyField? target = parts[0].ToLowerInvariant() switch
            {
                "worker" or "workers" => TownEconomyField.WorkerWage,
                "guard" or "guards" => TownEconomyField.GuardWage,
                "inn" or "bed" => TownEconomyField.InnPrice,
                _ => null,
            };
            if (target is not { } kind) return "First word must be worker, guard, or inn.";
            int? val = null;
            if (!parts[1].Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(parts[1], out int parsed) || parsed < 0) return "Second word must be a non-negative number or default.";
                val = parsed;
            }
            context.Enqueue(new SetTownEconomy(town.Number, kind, val) { Tick = context.Tick });
            return $"{town.Name}: setting {kind} to {(val is { } v ? $"{v}c" : "default")}.";
        }, hasField: true);
        AddRow(context, "Fiefdom: log town overview (testing)", _ =>
        {
            var parts = new List<string>();
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                string alerts = town.HealthAlerts.Count == 0
                    ? "none"
                    : string.Join(" | ", town.HealthAlerts.Select(a => $"[{a.Severity}] {FiefdomText.Plain(a.Summary)}: {FiefdomText.Plain(a.Detail)}"));
                string vis = FiefdomText.Plain(town.VisitorDrawNote);
                string shops = string.Join("; ", FiefdomSystem.View.Shops.Values.Where(s => s.Town == town.Number)
                    .OrderBy(s => s.Site, StringComparer.Ordinal)
                    .Select(s => $"{s.Site}={FiefdomSystem.GoodsSummary(s.Sells)}"));
                string line = $"{town.Name} (#{town.Number}, city={town.IsCityProperty}, inn={town.Economy.EffectiveInnPrice}c): visitorDraw=[{vis}]; alerts=[{alerts}]; shops=[{shops}]";
                FiefdomSystem.Log("overview: " + line);
                parts.Add(line);
            }
            return parts.Count == 0 ? "No Fiefdom town." : string.Join("\n", parts);
        });
        AddRow(context, "Fiefdom: log town crime: who switched it on, testing thieves, open cases (testing)", context =>
        {
            context.Enqueue(new DebugLogCrime { Tick = context.Tick });
            return "Logged town crime.";
        });
        AddRow(context, "Fiefdom: mark a character a thief: a name, or the selected character; 'no' first unmarks; switches town crime on (testing)", context =>
        {
            string field = (context.Field ?? "").Trim();
            bool thief = true;
            if (field.Equals("no", StringComparison.OrdinalIgnoreCase) || field.StartsWith("no ", StringComparison.OrdinalIgnoreCase))
            {
                thief = false;
                field = field[2..].Trim();
            }
            if (field.Length == 0 && context.Selected.Count == 0) return "Type a name or select a character first.";
            var target = field.Length == 0 ? context.Selected[0] : CharacterId.None;
            context.Enqueue(new DebugMarkThief(target, thief, field) { Tick = context.Tick });
            string whom = field.Length == 0 ? "the selected character" : field;
            return thief ? $"Marking {whom} a thief." : $"Unmarking {whom}.";
        }, hasField: true);
        AddRow(context, "Fiefdom: set town law policy: notify, fine, exile, cage, steward (testing)", context =>
        {
            var policy = (context.Field ?? "").Trim().ToLowerInvariant() switch
            {
                "fine" => LawPolicy.FineAuto,
                "exile" => LawPolicy.Exile,
                "cage" => LawPolicy.ArrestAndCage,
                "steward" => LawPolicy.StewardDecides,
                _ => LawPolicy.NotifyOnly,
            };
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                context.Enqueue(new SetLawPolicy(town.Number, policy) { Tick = context.Tick });
                return $"{town.Name}: law policy set to {policy}.";
            }
            return "No Fiefdom town.";
        }, hasField: true);
        AddRow(context, "Fiefdom: custom job test: new, duty <kind>, unduty <index>, move <index> <delta>, hire <name>, fire <name>, delete (testing)", CustomJobNow, hasField: true);
        AddRow(context, "Fiefdom: set town policy: race|faction <id> cage|enslave|execute, attack race|faction <id> on|off, nosteward keep|free|enslave|execute, runaways back|letgo|execute, freeafter 0|15|30, loot off|gear|all, ageslaves <days> (testing)", PolicyNow, hasField: true);
        AddRow(context, "Fiefdom: trigger test crime on first resident (testing)", context =>
        {
            string raw = (context.Field ?? "").Trim().ToLowerInvariant();
            bool caught = !raw.Contains("unseen");
            var kind = raw.Contains("skim") ? CrimeKind.Skimming
                : raw.Contains("bribe") ? CrimeKind.Bribery
                : raw.Contains("escape") ? CrimeKind.AidingEscape
                : CrimeKind.Pilfering;
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                if (town.People.Count == 0) continue;
                var culprit = town.People[0];
                context.Enqueue(new DebugTriggerCrime(town.Number, culprit.Id, kind, ForceCatch: caught, Amount: 150) { Tick = context.Tick });
                return $"{town.Name}: triggering {kind} on {culprit.Name} (caught={caught}).";
            }
            return "No Fiefdom town with residents.";
        }, hasField: true);
        // Kept last so the row numbers the test scripts use stay put.
        AddRow(context, "Fiefdom: restock town shops now (testing)", RestockShopsNow, hasField: true);
        AddRow(context, "Fiefdom: mark box town stock (testing)", context =>
        {
            string siteId = (context.Field ?? "").Trim();
            if (siteId.Length == 0) return "Give a storage site id.";
            context.Enqueue(new SetMark(siteId, StorageMark.TownStock) { Tick = context.Tick });
            return $"Marked {siteId} as Town stock.";
        }, hasField: true);
        AddRow(context, "Fiefdom: assign worker to line (testing)", context =>
        {
            string needle = (context.Field ?? "").Trim();
            if (needle.Length == 0) return "Give part of a work line name.";
            foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            {
                if (town.Lines.FirstOrDefault(l => l.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) is not { } line) continue;
                context.Enqueue(new AddWorker(town.Number, line.Key, CharacterId.None) { Tick = context.Tick });
                return $"{town.Name}: assigning an idle resident to {line.Name} ({line.Key}).";
            }
            return $"No work line matching '{needle}'.";
        }, hasField: true);
        AddRow(context, "Fiefdom: log town health", _ =>
        {
            var v = FiefdomSystem.View;
            if (v.Details.Count == 0) return "No Fiefdom town.";
            var parts = new List<string>();
            foreach (var t in v.Details.Values.OrderBy(t => t.Number))
            {
                string summary = t.HealthAlerts.Count == 0
                    ? "healthy (0 alerts)"
                    : string.Join("; ", t.HealthAlerts.Select(a => $"[{a.Severity}] {a.Summary}"));
                parts.Add($"{t.Name}: {summary}");
                FiefdomSystem.Context?.Log($"health {t.Name}: {summary}");
            }
            return string.Join(" | ", parts);
        });
        context.Log($"{FiefdomSystem.RuleRecords.Count} buildings can take rules, {FiefdomSystem.StorageRecords.Count} are storage; {settlers}");
    }

    /// <summary>
    /// The F10 row for testing: plans beds (the field: how many per home, 1 to 8, default 3) of the game's own Bed record in every Home of every
    /// Fiefdom town, for the selection to build.
    /// </summary>
    static string PlanBedsNow(DebugCommandContext context)
    {
        int count = int.TryParse(context.Field, out int n) ? n : 3;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new PlanBeds(town, "3460-otto.mod", count) { Tick = context.Tick });
        return $"Planned up to {count} beds per home; build them with your selection.";
    }

    /// <summary>
    /// The F10 row: the first selected character becomes steward of the Fiefdom town they stand in (the same as the right-click row).
    /// </summary>
    static string StewardNow(DebugCommandContext context)
    {
        if (context.Selected.Count == 0) return "Select one of your characters first.";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new AppointSteward(town, context.Selected[0]) { Tick = context.Tick });
        return "Appointed, if they stand in a Fiefdom town.";
    }

    /// <summary>
    /// The F10 row for testing: takes the first listed guard of the first Fiefdom town off the guards, as the Work tab's Take off button does
    /// (they move to a home with a free bed and hand in the guard uniform).
    /// </summary>
    static string GuardOffNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            foreach (var line in town.Lines)
                if (line.Kind is PostKind.Guard or PostKind.GateGuard && line.Holders.Count > 0)
                {
                    var guard = line.Holders[0];
                    context.Enqueue(new ReleaseGuard(guard.Id) { Tick = context.Tick });
                    return $"Taking {guard.Name} off the guards of {line.Name}.";
                }
        return "No town has a guard to take off.";
    }

    /// <summary>
    /// The F10 row for testing: sets or clears a job title ("key|before|after[|replace[|dialogue[|places]]]", for example
    /// "counter|Merchant|", "guard:patrol|Guard|of Squin||prefix", or "guard:gate|||Town Guard|none").
    /// With an empty field, sets sample titles for counter ("Merchant"), patrol guards ("the Guard"), and steward ("Steward").
    /// </summary>
    static string SetTitleNow(DebugCommandContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Field))
        {
            context.Enqueue(new SetJobTitle(FiefdomSystem.CounterTitleKey, "Merchant", "") { Tick = context.Tick });
            context.Enqueue(new SetJobTitle(FiefdomSystem.GuardPatrolTitleKey, "", "the Guard") { Tick = context.Tick });
            context.Enqueue(new SetJobTitle(FiefdomSystem.StewardTitleKey, "Steward", "") { Tick = context.Tick });
            return "Set sample titles: Merchant Bob, Bob the Guard, Steward Bob.";
        }
        string[] parts = context.Field.Split('|');
        string key = parts[0].Trim();
        string before = parts.Length > 1 ? parts[1] : "";
        string after = parts.Length > 2 ? parts[2] : "";
        string replace = parts.Length > 3 ? parts[3] : "";
        var dlg = JobTitleDialogueMode.Full;
        if (parts.Length > 4 && !string.IsNullOrWhiteSpace(parts[4]))
        {
            string rawDlg = parts[4].Trim();
            dlg = rawDlg.ToLowerInvariant() switch
            {
                "prefix" or "prefixonly" or "1" => JobTitleDialogueMode.PrefixOnly,
                "none" or "name" or "nameonly" or "2" => JobTitleDialogueMode.None,
                _ => JobTitleDialogueMode.Full,
            };
        }
        var places = JobTitlePlaces.All;
        if (parts.Length > 5 && byte.TryParse(parts[5].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out byte rawPlaces))
            places = JobTitle.CleanPlaces((JobTitlePlaces)rawPlaces);

        context.Enqueue(new SetJobTitle(key, before, after, replace, dlg, places) { Tick = context.Tick });
        var preview = new JobTitle(JobTitle.Clean(before), JobTitle.Clean(after), JobTitle.CleanReplace(replace), dlg, places);
        return preview.IsEmpty
            ? $"Cleared title for {key}."
            : $"Set title for {key}: {preview.Format("Bob")} (dialogue: {preview.FormatDialogue("Bob")}).";
    }

    /// <summary>
    /// The F10 row for testing: makes the selected character the guard captain of the Fiefdom town they stand in.
    /// </summary>
    static string CaptainNow(DebugCommandContext context)
    {
        if (context.Selected.Count == 0) return "Select one of your characters first.";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new AppointCaptain(town, context.Selected[0]) { Tick = context.Tick });
        return "Appointed guard captain, if they stand in a Fiefdom town.";
    }

    /// <summary>
    /// The F10 row for testing: plans one piece of furniture in every guardhouse of every Fiefdom town; the field is "record x z", the record and
    /// its offset from the guardhouse's middle (default a General Storage Chest 30 toward the back), for the selection to build.
    /// </summary>
    static string GuardFurnitureNow(DebugCommandContext context)
    {
        var parts = (context.Field ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string record = parts.Length > 0 ? parts[0] : "1459-gamedata.base";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        float x = parts.Length > 1 && float.TryParse(parts[1], inv, out float a) ? a : 0;
        float z = parts.Length > 2 && float.TryParse(parts[2], inv, out float b) ? b : 30;
        foreach (int town in FiefdomSystem.View.Towns)
            context.Enqueue(new PlanGuardFurniture(town, record, new System.Numerics.Vector3(x, 0, z)) { Tick = context.Tick });
        return $"Planned {record} in every guardhouse at {x} {z}; build it with your selection.";
    }

    /// <summary>
    /// The F10 row for testing: the selected character's armour and weapon become the uniform of the Fiefdom town they stand in.
    /// </summary>
    static string UniformNow(DebugCommandContext context)
    {
        if (context.Selected.Count == 0) return "Select one of your characters first.";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new SetUniform(town, context.Selected[0]) { Tick = context.Tick });
        return "Their outfit is the guard uniform, if they stand in a Fiefdom town.";
    }

    /// <summary>
    /// The F10 row for testing: runs the game at the typed speed (the speed buttons stop at 5; this goes to the game's own top of 20), so a
    /// test can cover game days in minutes. 0 pauses.
    /// </summary>
    static string SpeedNow(DebugCommandContext context)
    {
        double speed = double.TryParse(context.Field, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out double v) ? v : 20;
        if (FiefdomSystem.Context?.Interface is not { } ui) return "No game interface is active.";
        return ui.SetSpeed(speed) ? $"Game speed {speed}." : $"The game refused speed {speed}.";
    }

    /// <summary>
    /// The F10 rows for testing: one of each guard uniform piece into every Fiefdom town's first town-stock box, every guardhouse's first
    /// armory box, or every active town shop.
    /// </summary>
    static string StockUniform(DebugCommandContext context, StockUniformWhere where)
    {
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new StockTownUniform(town, where) { Tick = context.Tick });
        return $"Put one of each uniform piece in {where}.";
    }

    static string SettleNow(DebugCommandContext context)
    {
        if (context.Selected.Count == 0) return "Select one of your characters first.";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new SettleMember(town, context.Selected[0]) { Tick = context.Tick });
        return "Settled, if they stand in a Fiefdom town with room.";
    }

    static string ReclaimNow(DebugCommandContext context)
    {
        if (FiefdomSystem.View.Reclaimable.Count == 0) return "No reclaimable resident.";
        var who = FiefdomSystem.View.Reclaimable.First();
        context.Enqueue(new ReclaimResident(who) { Tick = context.Tick });
        return "Reclaiming settled resident.";
    }

    /// <summary>
    /// The F10 row for testing: plans the game's Shop Counter in every home of every Fiefdom town; the field is the offset from the home's middle,
    /// "x z" (0 0 if empty).
    /// </summary>
    static string CounterNow(DebugCommandContext context)
    {
        var parts = (context.Field ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string rec = "3469-otto.mod";
        int numStart = 0;
        if (parts.Length >= 1 && !float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            rec = parts[0];
            numStart = 1;
        }
        float x = parts.Length > numStart && float.TryParse(parts[numStart], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float a) ? a : 0;
        float z = parts.Length > numStart + 1 && float.TryParse(parts[numStart + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float b) ? b : 0;
        foreach (int town in FiefdomSystem.View.Towns)
            context.Enqueue(new PlanFurniture(town, rec, new System.Numerics.Vector3(x, 0, z)) { Tick = context.Tick });
        return $"Planned {rec} in every home at {x} {z}; build it with your selection.";
    }

    /// <summary>
    /// The F10 row for testing: plans two beds in the middle of every guardhouse of every Fiefdom town, for the selection to build.
    /// </summary>
    static string GuardBedsNow(DebugCommandContext context)
    {
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new PlanGuardBeds(town) { Tick = context.Tick });
        return "Planned two beds in every guardhouse; build them with your selection.";
    }

    /// <summary>
    /// The F10 row for testing: every Fiefdom town's next visitors are due now, as a group of at least the field's number of people when given.
    /// </summary>
    static string InnBedNow(DebugCommandContext context)
    {
        // The field may name any character by id ("slot.generation", as the channel's c:slot.gen), townspeople included.
        var parts = context.Field.Trim().Split('.');
        CharacterId who = parts.Length == 2 && int.TryParse(parts[0], out int slot) && int.TryParse(parts[1], out int gen) ? new CharacterId(slot, gen)
            : context.Selected.Count > 0 ? context.Selected[0] : CharacterId.None;
        if (who.IsNone) return "Select one of your characters first, or give a character id (slot.generation).";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new TakeInnBed(town, who) { Tick = context.Tick });
        return "Sending the selected character to a free inn bed.";
    }

    static string VisitorsNow(DebugCommandContext context)
    {
        int min = int.TryParse(context.Field.Trim(), out int n) ? n : 0;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new BringVisitors(town, min) { Tick = context.Tick });
        return "Visitors are due now in every town open to the public.";
    }

    /// <summary>
    /// The F10 row for testing: puts food (the field: how many Dried Meat, 10 if empty) into every Fiefdom town's first town-stock box.
    /// </summary>
    static string FoodNow(DebugCommandContext context)
    {
        int count = int.TryParse(context.Field, out int n) ? n : 10;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new FillTownStock(town, "42334-changes_otto.mod", count) { Tick = context.Tick });
        return $"Put up to {count} Dried Meat in town stock.";
    }

    /// <summary>
    /// The F10 row for testing: puts Basic First Aid Kits (the field: how many, default 3, then optionally another item's record id) in every
    /// active merchant shop's stock.
    /// </summary>
    static string ShopKitsNow(DebugCommandContext context)
    {
        var words = context.Field.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int count = words.Length > 0 && int.TryParse(words[0], out int n) ? n : 3;
        string record = words.Length > 1 ? words[1] : "209-gamedata.base";
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new FillTownShops(town, record, count) { Tick = context.Tick });
        return $"Put up to {count} of {record} in every town shop.";
    }

    /// <summary>
    /// The F10 row for testing: every active merchant shop sells the goods the field names as a number (Food 1, Medicine 2, Drugs 4, Weapons 8,
    /// Armour 16, Bags 32, Other 64, Robotics 128, added up; empty leaves them) and brings in outside goods now.
    /// </summary>
    static string RestockShopsNow(DebugCommandContext context)
    {
        var sells = int.TryParse(context.Field, out int n) ? (Goods)n : Goods.None;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new RestockTownShops(town, sells) { Tick = context.Tick });
        return sells == Goods.None ? "Every town shop restocks now." : $"Every town shop sells {sells} and restocks now.";
    }

    /// <summary>
    /// The F10 row for testing: puts the typed number (3 if empty) of the game's Basic First Aid Kit in each Fiefdom town's stock.
    /// </summary>
    static string KitsNow(DebugCommandContext context)
    {
        int count = int.TryParse(context.Field, out int n) ? n : 3;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new FillTownStock(town, "209-gamedata.base", count) { Tick = context.Tick });
        return $"Put up to {count} Basic First Aid Kits in town stock.";
    }

    /// <summary>
    /// The F10 row for testing: sets the player's relation with a faction, both ways. The field: "name=value", "name" (100), or empty for the
    /// United Cities at 100 (allied).
    /// </summary>
    static string RelationNow(DebugCommandContext context)
    {
        string field = context.Field.Trim();
        string name = field.Length == 0 ? "United Cities" : field.Split('=')[0].Trim();
        float value = field.Contains('=') && float.TryParse(field.Split('=')[1], out float v) ? Math.Clamp(v, -100, 100) : 100;
        context.Enqueue(new SetFactionRelation(name, value) { Tick = context.Tick });
        return $"Relation with {name} set to {value}.";
    }

    /// <summary>
    /// The F10 row for bug reports: writes each resident's and guard's squad role, goal and task to the game's log, once.
    /// </summary>
    static string MindsNow(DebugCommandContext context)
    {
        if (FiefdomSystem.View.Towns.Count == 0) return "No Fiefdom town.";
        context.Enqueue(new LogMinds(FiefdomSystem.View.Towns.Min()) { Tick = context.Tick });
        return "Written to the game's log (lines starting \"fiefdom: minds\").";
    }

    /// <summary>
    /// The F10 row for testing: every resident of every Fiefdom town without a post takes an open one.
    /// </summary>
    static string PostsNow(DebugCommandContext context)
    {
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new TakePosts(town) { Tick = context.Tick });
        return "Residents without a post take open ones; see the log.";
    }

    /// <summary>
    /// The F10 row for testing: the next group of every open Fiefdom town is due now.
    /// </summary>
    static string BringNow(DebugCommandContext context)
    {
        var towns = FiefdomSystem.View.Towns;
        foreach (int town in towns) context.Enqueue(new BringSettlers(town) { Tick = context.Tick });
        return towns.Count == 0 ? "No Fiefdom town." : $"Next group due now in {towns.Count} town(s); an open town with a free bed brings one.";
    }

    static string ManageInventoryNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.People.Count > 0)
            {
                var target = town.People.FirstOrDefault(p => !p.Post.StartsWith("caravan trader", StringComparison.OrdinalIgnoreCase)) ?? town.People[0];
                context.Enqueue(new Meitou.Simulation.Carrying.OpenLootOrder([], target.Id) { Tick = context.Tick });
                return $"Opening inventory of {target.Name}.";
            }
        return "No resident in any Fiefdom town.";
    }

    static string CosmeticPostNow(DebugCommandContext context)
    {
        var view = FiefdomSystem.View;
        foreach (string site in view.CosmeticEligible)
        {
            bool on = !view.CosmeticPosts.Contains(site);
            context.Enqueue(new SetCosmeticPost(site, on) { Tick = context.Tick });
            return $"Cosmetic work post {(on ? "ON" : "OFF")} for {site}.";
        }
        return "No eligible cosmetic furniture in a Fiefdom town.";
    }

    static string EnslavePolicyNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            bool next = !town.EnslavePrisoners;
            context.Enqueue(new SetEnslavePolicy(town.Number, next) { Tick = context.Tick });
            return $"{town.Name}: enslave prisoners policy {(next ? "ON" : "OFF")}.";
        }
        return "No Fiefdom town.";
    }

    /// <summary>
    /// The F10 rows for caravans: put the first idle resident of the first Fiefdom town on a line.
    /// </summary>
    static string AddToLineNow(DebugCommandContext context, PostKind kind)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.Lines.FirstOrDefault(l => l.Kind == kind) is { } line)
            {
                if (town.Unposted.Count > 0)
                {
                    context.Enqueue(new AddWorker(town.Number, line.Key, CharacterId.None) { Tick = context.Tick });
                    return $"{town.Name}: adding an idle resident to {line.Name}.";
                }
                // Nobody idle: take a resident who is not already a trader, a caravan guard or a guard.
                var taken = new HashSet<CharacterId>(town.Lines
                    .Where(l => l.Kind is PostKind.Trader or PostKind.CaravanGuard or PostKind.Guard or PostKind.GateGuard or PostKind.PatrolLeader or PostKind.RoadGuard)
                    .SelectMany(l => l.Holders).Select(h => h.Id));
                taken.Add(town.StewardId);
                if (town.People.FirstOrDefault(p => !taken.Contains(p.Id)) is { } person)
                {
                    context.Enqueue(new AddWorker(town.Number, line.Key, person.Id) { Tick = context.Tick });
                    return $"{town.Name}: adding {person.Name} to {line.Name}.";
                }
                return $"{town.Name}: nobody free for {line.Name}.";
            }
        return "No Fiefdom town.";
    }

    /// <summary>
    /// Sets every Road patrol of the first town to walk to one town: the field's number among the towns it may walk to (0, or no number, the
    /// nearest), or "none" to take every road away.
    /// </summary>
    static string SetPatrolRoadsNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.Lines.FirstOrDefault(l => l.Kind == PostKind.PatrolLeader) is { } line)
            {
                string field = context.Field.Trim();
                string road = field == "none" || town.TradeTowns.Count == 0 ? ""
                    : town.TradeTowns[Math.Clamp(int.TryParse(field, out int n) ? n : 0, 0, town.TradeTowns.Count - 1)].Id;
                foreach (var pt in line.Patrols) context.Enqueue(new SetPatrolRoad(town.Number, pt.Number, road) { Tick = context.Tick });
                string name = road.Length == 0 ? "no road" : town.TradeTowns.First(t => t.Id == road).Name;
                return $"{town.Name}: {line.Patrols.Count} road patrols set to {name}.";
            }
        return "No Fiefdom town.";
    }

    /// <summary>
    /// The F10 row for testing: makes the townsperson whose name holds the field (any case) the steward of their town; with the field empty, the
    /// first townsperson with no post; "none" dismisses every town's steward.
    /// </summary>
    static string StewardByNameNow(DebugCommandContext context)
    {
        string name = context.Field.Trim();
        if (name == "none")
        {
            foreach (int number in FiefdomSystem.View.Towns) context.Enqueue(new AppointSteward(number, CharacterId.None) { Tick = context.Tick });
            return "Stewards dismissed.";
        }
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            var who = name.Length == 0 ? town.People.FirstOrDefault(p => p.Post.Length == 0)
                : town.People.FirstOrDefault(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (who is null) continue;
            context.Enqueue(new AppointSteward(town.Number, who.Id) { Tick = context.Tick });
            return $"{town.Name}: {who.Name} appointed steward.";
        }
        return "No such townsperson.";
    }

    /// <summary>
    /// The F10 row for testing: logs each town's steward, what they are doing, and the prisoners with their sentences.
    /// </summary>
    static string LogStewardNow(DebugCommandContext context)
    {
        var parts = new List<string>();
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            string doing = town.People.FirstOrDefault(p => p.Id == town.StewardId)?.Post ?? "";
            string prisoners = string.Join("; ", town.Prisoners.Select((p, i) =>
                $"{i} {p.Name} ({p.Faction}{(p.Enemy ? ", enemy" : "")}) {p.Sentence}{(p.ByPlayer ? " by player" : p.ByPolicy ? " by policy" : p.Sentence != Sentence.None ? " by steward" : "")}"));
            parts.Add($"{town.Name} steward {town.Steward} [{doing}]; prisoners: {(prisoners.Length > 0 ? prisoners : "none")}; news: "
                + string.Join(" / ", town.News.TakeLast(3).Select(FiefdomText.ShowNews)));
        }
        string text = parts.Count > 0 ? string.Join(" | ", parts) : "No Fiefdom town.";
        FiefdomSystem.Log(text);
        return text;
    }

    /// <summary>
    /// The F10 row for testing: sentences prisoner number N of the first town's Prisoners list (field: "keep 0", "enslave 1", "free 0", "none 0").
    /// </summary>
    static string SentenceNow(DebugCommandContext context)
    {
        var words = context.Field.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sentence = words.Length == 0 ? Sentence.None : words[0].ToLowerInvariant() switch
        {
            "keep" => Sentence.Keep,
            "recruit" => Sentence.Recruit,
            "enslave" => Sentence.Enslave,
            "free" => Sentence.Free,
            "execute" => Sentence.Execute,
            _ => Sentence.None,
        };
        int n = words.Length > 1 && int.TryParse(words[1], out int v) ? v : 0;
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            if (n < 0 || n >= town.Prisoners.Count) continue;
            var who = town.Prisoners[n];
            context.Enqueue(new SetSentence(town.Number, who.Id, sentence) { Tick = context.Tick });
            return $"{town.Name}: {who.Name} sentenced: {sentence}.";
        }
        return "No such prisoner.";
    }

    /// <summary>
    /// The F10 row for testing: works the first town's last custom job through the same commands the Work tab sends ("new" makes one named
    /// "Test job"; "duty Engineer" adds a duty by its kind; "unduty 0" removes the duty at that place; "hire Shaku" and "fire Shaku" put a
    /// townsperson on the job or take them off; "delete" removes the job).
    /// </summary>
    static string CustomJobNow(DebugCommandContext context)
    {
        var w = (context.Field ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 0) return "Give an action.";
        var town = FiefdomSystem.View.Details.Values.OrderBy(t => t.Number).FirstOrDefault();
        if (town is null) return "No Fiefdom town.";
        if (w[0] == "new")
        {
            string baseKey = w.Length > 1 ? w[1].Trim() : "";
            context.Enqueue(new CreateCustomJob(town.Number, "Test job", baseKey) { Tick = context.Tick });
            return $"{town.Name}: custom job made{(baseKey.Length > 0 ? $" (baseline {baseKey})" : "")}.";
        }
        if (town.CustomJobs.Count == 0) return "No custom job.";
        var job = town.CustomJobs[^1];
        string arg = w.Length > 1 ? w[1].Trim() : "";
        SimCommand? cmd = w[0] switch
        {
            "duty" when Enum.TryParse<CustomDutyKind>(arg, true, out var kind) => new AddCustomJobDuty(job.Id, kind) { Tick = context.Tick },
            "unduty" when int.TryParse(arg, out int at) => new RemoveCustomJobDuty(job.Id, at) { Tick = context.Tick },
            "move" when arg.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var mi, var md] && int.TryParse(mi, out int from) && int.TryParse(md, out int by)
                => new MoveCustomJobDuty(job.Id, from, by) { Tick = context.Tick },
            "hire" or "fire" when town.People.FirstOrDefault(p => p.Name.Contains(arg, StringComparison.OrdinalIgnoreCase)) is { } who
                => w[0] == "hire" ? new AddCustomJobWorker(town.Number, job.Id, who.Id) { Tick = context.Tick }
                    : new RemoveCustomJobWorker(town.Number, job.Id, who.Id) { Tick = context.Tick },
            "title" => new SetJobTitle(FiefdomSystem.CustomJobLine + job.Id, arg, "") { Tick = context.Tick },
            "delete" => new DeleteCustomJob(job.Id) { Tick = context.Tick },
            _ => null,
        };
        if (cmd is null) return "Unknown action or name.";
        context.Enqueue(cmd);
        return $"{town.Name}: {job.Name}: {context.Field} (duties now: {string.Join(", ", job.Duties.Select(d => d.Kind))})";
    }

    /// <summary>
    /// The F10 row for testing: sets one of the first town's policies, as the Policies tab's buttons do.
    /// </summary>
    static string PolicyNow(DebugCommandContext context)
    {
        var w = (context.Field ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length < 1) return "Give a policy and a value.";
        var town = FiefdomSystem.View.Details.Values.OrderBy(t => t.Number).FirstOrDefault();
        if (town is null) return "No Fiefdom town.";
        if (w[0].Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            string races = string.Join("; ", town.Races.Select(r => $"{r.Name}({r.Id},two={r.TwoSexes},blk={r.BlockedMask})"));
            string pols = string.Join("; ", town.Policies.Where(p => !p.Faction).Select(p => $"{p.Name}({p.Id},two={p.TwoSexes},atk={p.AttackMask},fate={p.Fate})"));
            string grps = string.Join("; ", town.Groups.Select(g => $"#{g.Serial}:{g.Text}"));
            string ppl = string.Join("; ", town.People.Select(p => $"{p.Name}[{p.Tag}]={p.Post}"));
            string wl = string.Join("; ", town.Lines.Select(l => $"{l.Name}({l.Key},sex={l.SexRule},h={string.Join(",", l.Holders.Select(h => h.Name))})"));
            FiefdomSystem.Log($"{town.Name} policy-status races=[{races}]");
            FiefdomSystem.Log($"{town.Name} policy-status attack=[{pols}]");
            FiefdomSystem.Log($"{town.Name} policy-status groups=[{grps}]");
            FiefdomSystem.Log($"{town.Name} policy-status people=[{ppl}]");
            FiefdomSystem.Log($"{town.Name} policy-status lines=[{wl}]");
            return $"{town.Name}: {town.Races.Count} races, {town.Policies.Count(p => !p.Faction)} race policies, {town.Groups.Count} groups, {town.People.Count} people.";
        }
        if (w.Length < 2) return "Give a policy and a value.";
        string v = w[^1].ToLowerInvariant();
        SimCommand? cmd = w[0].ToLowerInvariant() switch
        {
            "race" or "faction" when w.Length >= 3 => new SetTownPolicy(town.Number, w[0] == "race" ? PolicyKind.RaceFate : PolicyKind.FactionFate,
                string.Join(' ', w[1..^1]), (byte)(v switch { "recruit" => DownedFate.Recruit, "enslave" => DownedFate.Enslave, "execute" => DownedFate.Execute, _ => DownedFate.Cage })) { Tick = context.Tick },
            "attack" when w.Length >= 4 && w[1] == "race" => new SetAttackOnSight(town.Number, string.Join(' ', w[2..^1]), v == "on") { Tick = context.Tick },
            "attack" when w.Length >= 4 && w[1] == "faction" => new SetFactionAttack(town.Number, string.Join(' ', w[2..^1]), v == "on") { Tick = context.Tick },
            "settler" when w.Length >= 3 => new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, string.Join(' ', w[1..^1]),
                (byte)(v switch { "men" => SexMask.Female, "women" => SexMask.Male, "out" => SexMask.Both, _ => SexMask.None })) { Tick = context.Tick },
            "attacksex" when w.Length >= 3 => new SetTownPolicy(town.Number, PolicyKind.AttackRaceSex, string.Join(' ', w[1..^1]),
                (byte)(v switch { "men" => SexMask.Male, "women" => SexMask.Female, "all" => SexMask.Both, _ => SexMask.None })) { Tick = context.Tick },
            "linesex" when w.Length >= 3 => new SetTownPolicy(town.Number, PolicyKind.LineSexRule, string.Join(' ', w[1..^1]),
                (byte)(v switch { "men" => WorkSexRule.MenOnly, "women" => WorkSexRule.WomenOnly, _ => WorkSexRule.Anyone })) { Tick = context.Tick },
            "nosteward" => new SetTownPolicy(town.Number, PolicyKind.NoStewardSentence, "",
                (byte)(v switch { "free" => Sentence.Free, "recruit" => Sentence.Recruit, "enslave" => Sentence.Enslave, "execute" => Sentence.Execute, _ => Sentence.Keep })) { Tick = context.Tick },
            "runaways" => new SetTownPolicy(town.Number, PolicyKind.Runaways, "",
                (byte)(v switch { "letgo" => RunawayRule.LetGo, "execute" => RunawayRule.Execute, _ => RunawayRule.BringBack })) { Tick = context.Tick },
            "freeafter" => new SetTownPolicy(town.Number, PolicyKind.FreeAfterDays, "", byte.TryParse(v, out byte d) ? d : (byte)0) { Tick = context.Tick },
            "loot" => new SetTownPolicy(town.Number, PolicyKind.Loot, "",
                (byte)(v switch { "gear" => LootRule.Gear, "items" => LootRule.ItemsOnly, "all" => LootRule.Everything, _ => LootRule.Off })) { Tick = context.Tick },
            "ageslaves" => new AgeTownSlaves(town.Number, int.TryParse(v, out int days) ? days : 0) { Tick = context.Tick },
            _ => null,
        };
        if (cmd is null) return "Unknown policy.";
        context.Enqueue(cmd);
        return $"{town.Name}: {context.Field}";
    }

    static string LogPatrolsNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            var leaders = town.Lines.FirstOrDefault(l => l.Kind == PostKind.PatrolLeader);
            var guards = town.Lines.FirstOrDefault(l => l.Kind == PostKind.RoadGuard);
            string Names(IEnumerable<HolderLine> holders) => string.Join(", ", holders.Select(h => h.Name + (h.Pinned ? "*" : "")));
            string text = $"{town.Name} road patrols ({(leaders?.PatrolsDefend ?? true ? "defend" : "stay out")}, {leaders?.Hours}): " + string.Join("; ", (leaders?.Patrols ?? []).Select(pt =>
                $"{pt.Number} {(pt.Leader.Length > 0 ? pt.Leader : "no leader")} to {(pt.RoadName.Length > 0 ? pt.RoadName : "nowhere")} ({pt.Stage}) [" +
                Names((guards?.Holders ?? []).Where(h => h.Group == pt.Number)) + "]"))
                + "; none [" + Names((guards?.Holders ?? []).Where(h => h.Group == 0)) + "]";
            FiefdomSystem.Log(text);
            return text;
        }
        return "No Fiefdom town.";
    }

    /// <summary>
    /// The F10 row that writes every town's Work tab to the log: each line with its kind, places (and the player's limit), hours and holders, and
    /// each custom job's duties in priority order; for reading a player's save without its window.
    /// </summary>
    static string LogWorkLinesNow(DebugCommandContext context)
    {
        int lines = 0;
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            foreach (var line in town.Lines)
            {
                lines++;
                string places = line.AllPlaces >= 0 && line.Limited ? $"{line.Places} of {line.AllPlaces}" : line.Places.ToString();
                string holders = string.Join(", ", line.Holders.Select(h => $"{h.Name} ({h.Shift})"));
                FiefdomSystem.Log($"work: {town.Name}: {line.Name} [{line.Kind}, {line.Where}] places {places}, {line.Hours}: {(holders.Length > 0 ? holders : "nobody")}");
                if (line.CustomJob is { } cj)
                    FiefdomSystem.Log($"work: {town.Name}:   custom job {cj.Name} ({cj.Id}) duties: {string.Join(" > ", cj.Duties.Select(d => d.Label))}");
            }
        return $"Wrote {lines} work line(s) to the game's log (lines starting \"fiefdom: work:\").";
    }

    static string SendCaravansNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader) is { } line)
            {
                foreach (var cv in line.Caravans) context.Enqueue(new SetCaravanApproved(town.Number, cv.Number, true) { Tick = context.Tick });
                return $"{town.Name}: sending out {line.Caravans.Count} caravans.";
            }
        return "No Fiefdom town.";
    }

    static string ArrangeCaravansNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            context.Enqueue(new ArrangeCaravans(town.Number) { Tick = context.Tick });
            return $"{town.Name}: arranging caravans evenly.";
        }
        return "No Fiefdom town.";
    }

    static string LogCaravansNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            var traders = town.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader);
            var guards = town.Lines.FirstOrDefault(l => l.Kind == PostKind.CaravanGuard);
            var animals = town.Lines.Where(l => l.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal)
                || l.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal)).SelectMany(l => l.Holders).ToList();
            string Names(IEnumerable<HolderLine> holders) => string.Join(", ", holders.Select(h => h.Name + (h.Pinned ? "*" : "")));
            string text = $"{town.Name} caravans: " + string.Join("; ", (traders?.Caravans ?? []).Select(cv =>
                $"{cv.Number} {(cv.Leader.Length > 0 ? cv.Leader : "no trader")} " +
                $"{((traders?.Holders.FirstOrDefault(h => h.Group == cv.Number)?.Approved ?? false) ? "sent out" : "held")} [" +
                Names((guards?.Holders ?? []).Where(h => h.Group == cv.Number)) + "] {" + Names(animals.Where(h => h.Group == cv.Number)) + "}"))
                + "; none [" + Names((guards?.Holders ?? []).Where(h => h.Group == 0)) + "] {" + Names(animals.Where(h => h.Group == 0)) + "}";
            FiefdomSystem.Log(text);
            return text;
        }
        return "No Fiefdom town.";
    }

    #region Testing rows from the console

    /// <summary>
    /// Fiefdom's F10 menu rows, kept so the console's <c>fiefdom</c> command can run them by name.
    /// </summary>
    static readonly List<(string Label, Func<DebugCommandContext, string> Run)> Rows = [];

    /// <summary>
    /// Adds an F10 menu row and keeps it for the console's <c>fiefdom</c> command.
    /// </summary>
    static void AddRow(ModContext context, string label, Func<DebugCommandContext, string> run, bool hasField = false)
    {
        context.AddDebugCommand(label, run, hasField);
        Rows.Add((label, run));
    }

    /// <summary>
    /// Registers <c>fiefdom &lt;words&gt; [= &lt;field&gt;]</c> in the dev console: runs the one Fiefdom F10 row whose name holds every word, with
    /// the text after "=" as the row's field; <c>fiefdom</c> alone lists the rows.
    /// </summary>
    static void AddConsoleRows(ModContext context)
    {
        context.AddConsoleCommand(
            "fiefdom",
            "fiefdom [words of a row's name] [= field]",
            "Runs one of Fiefdom's F10 menu rows by name; alone, lists them.",
            RunConsoleRow);
    }

    static string RunConsoleRow(ConsoleCommandContext c)
    {
        string line = string.Join(' ', c.Arguments);
        int eq = line.IndexOf('=');
        string field = eq >= 0 ? line[(eq + 1)..].Trim() : "";
        var words = (eq >= 0 ? line[..eq] : line).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return string.Join("\n", Rows.Select(r => r.Label));
        var hits = Rows.Where(r => words.All(w => r.Label.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hits.Count > 1 && hits.Where(h => string.Equals(h.Label, "Fiefdom: " + string.Join(' ', words), StringComparison.OrdinalIgnoreCase)).ToList()
            is { Count: 1 } exact) hits = exact;
        if (hits.Count == 0) return $"No Fiefdom row holds \"{string.Join(' ', words)}\".";
        if (hits.Count > 1) return "Several Fiefdom rows match: " + string.Join("; ", hits.Select(h => h.Label));
        var context = new DebugCommandContext(field, c.Selected, c.Target, c.Tick, c.Enqueue);
        return hits[0].Run(context);
    }

    #endregion

    static string AddAnimalNow(DebugCommandContext context, string linePrefix)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.Lines.FirstOrDefault(l => l.Key.StartsWith(linePrefix, StringComparison.Ordinal)) is { } line)
            {
                context.Enqueue(new AddWorker(town.Number, line.Key, CharacterId.None) { Tick = context.Tick });
                return $"{town.Name}: adding a free town animal to {line.Name}.";
            }
        return "No Fiefdom town with animals.";
    }

    static string AnimalCapNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            context.Enqueue(new SetAnimalCap(town.Number, 10) { Tick = context.Tick });
            return $"{town.Name}: may keep ten animals.";
        }
        return "No Fiefdom town.";
    }

    static string CycleAnimalNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            var line = town.Lines.FirstOrDefault(l => (l.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal)
                || l.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal)) && l.Holders.Count > 0);
            if (line is null) continue;
            var h = line.Holders[0];
            int next = 0;
            if (line.Caravans.Count > 0)
            {
                int at = -1;
                for (int i = 0; i < line.Caravans.Count; i++) if (line.Caravans[i].Number == h.Group) at = i;
                next = h.Group == 0 ? line.Caravans[0].Number : at + 1 < line.Caravans.Count ? line.Caravans[at + 1].Number : 0;
            }
            context.Enqueue(new SetAnimalCaravan(town.Number, h.Id, next) { Tick = context.Tick });
            return $"{town.Name}: moving {h.Name} to {(next == 0 ? "no caravan" : $"Caravan {next}")}.";
        }
        return "No caravan animal.";
    }

    static string SpawnPrisonerNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
        {
            context.Enqueue(new SpawnTestPrisoner(town.Number) { Tick = context.Tick });
            return $"Spawning a caged test prisoner in {town.Name}.";
        }
        return "No Fiefdom town.";
    }

    static string FreeSlaveNow(DebugCommandContext context)
    {
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            if (town.Slaves.Count > 0)
            {
                var slave = town.Slaves[0];
                context.Enqueue(new FreeTownSlave(town.Number, slave.Id) { Tick = context.Tick });
                return $"Freeing {slave.Name} in {town.Name}.";
            }
        return "No enslaved town workers to free.";
    }

    static string HireTalkNow(DebugCommandContext context)
    {
        var talker = context.Selected.Count > 0 ? context.Selected[0] : CharacterId.None;
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            foreach (var r in town.People)
                if (!r.FromPlayer)
                {
                    context.Enqueue(new StartHireTalk(talker, r.Id) { Tick = context.Tick });
                    return $"Opening hire conversation with {r.Name}.";
                }
        return "No hireable townsperson found.";
    }

    static string HireResidentNow(DebugCommandContext context)
    {
        if (FiefdomSystem.View.HireTalk is { } open)
        {
            context.Enqueue(new HireResident(open.Resident) { Tick = context.Tick });
            return $"Hiring {open.Name} for {open.Fee} cats.";
        }
        foreach (var town in FiefdomSystem.View.Details.Values.OrderBy(t => t.Number))
            foreach (var r in town.People)
                if (!r.FromPlayer)
                {
                    context.Enqueue(new HireResident(r.Id) { Tick = context.Tick });
                    return $"Hiring {r.Name}.";
                }
        return "No hireable townsperson found.";
    }

    /// <summary>
    /// The BUILDING records that can take rules (a building with an inside that is neither furniture nor a plain wall: houses and gates) and
    /// those that are storage (the game's own storage functions, with an inventory).
    /// </summary>
    static void SortBuildings(GameDatabase db)
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);
        var storage = new HashSet<string>(StringComparer.Ordinal);
        var counters = new HashSet<string>(StringComparer.Ordinal);
        var gates = new HashSet<string>(StringComparer.Ordinal);
        var furnaces = new HashSet<string>(StringComparer.Ordinal);
        var cosmetic = new HashSet<string>(StringComparer.Ordinal);
        var seats = new HashSet<string>(StringComparer.Ordinal);
        var turrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in db.OfType(FcsRecordType.Building))
        {
            var build = BuildingBuildData.From(record);
            if (CanTakeRules(build)) rules.Add(build.Id);
            if (build.IsWallGate) gates.Add(build.Id);
            var machine = MachineData.From(db, record);
            if (machine is not null)
            {
                if (machine.IsStorage) storage.Add(build.Id);
                if (machine.IsFurnace) furnaces.Add(build.Id);
                if (machine.Function == FiefdomSystem.ShopCounterFunction) counters.Add(build.Id);
                if (machine.Function == 17) seats.Add(build.Id); // BF_CHAIR: stools, benches, chairs, sitting pillows (not thrones)
                if (machine.Function == Meitou.Data.World.ObjectRanges.TurretFunction) turrets.Add(build.Id);
            }
            if ((build.IsInteriorFurniture || build.IsExteriorFurniture) && !build.IsDoor && !build.IsNode
                && (machine is null || !IsNonCosmeticMachine(machine)))
            {
                cosmetic.Add(build.Id);
            }
        }
        FiefdomSystem.RuleRecords = rules;
        FiefdomSystem.StorageRecords = storage;
        FiefdomSystem.CounterRecords = counters;
        FiefdomSystem.GateRecords = gates;
        FiefdomSystem.FurnaceRecords = furnaces;
        FiefdomSystem.CosmeticRecords = cosmetic;
        FiefdomSystem.SeatRecords = seats;
        FiefdomSystem.TurretRecords = turrets;
    }

    /// <summary>
    /// Returns true when <paramref name="machine"/> is a functional workstation, storage box, furnace, corpse furnace, shop counter, turret,
    /// generator, battery, rain collector, training dummy, bed, skeleton repair bed, cage, or gate rather than decorative furniture (such as
    /// chairs, stools, benches, thrones, tables, and lamps, which MeitouClient also registers in <c>world.Machines</c>).
    /// </summary>
    internal static bool IsNonCosmeticMachine(MachineData machine) =>
        machine.IsStorage
        || machine.Operable
        || machine.IsFurnace
        || machine.PowerCapacity > 0
        || machine.PowerOutput > 0
        || machine.Function is MachineData.GeneratorFunction
            or 6  // BF_BED
            or MachineData.TrainingFunction
            or 8  // BF_CAGE
            or FiefdomSystem.ShopCounterFunction
            or 11 // BF_CORPSE_DISPOSAL
            or Meitou.Data.World.ObjectRanges.TurretFunction
            or MachineData.ItemFurnaceFunction
            or 21 // BF_GATE
            or MachineData.BatteryFunction
            or 25 // BF_SKELETON_BED
            or MachineData.RainCollectorFunction;

    /// <summary>
    /// A building with an inside that is not furniture, a node, or a wall piece other than a gate.
    /// </summary>
    static bool CanTakeRules(BuildingBuildData b) =>
        b.HasInterior && !b.IsInteriorFurniture && !b.IsExteriorFurniture && !b.IsNode && !b.IsDoor
        && (!string.Equals(b.Category, "WALLS", StringComparison.OrdinalIgnoreCase) || b.LinkType == 3);

    static string SpawnTestAnimalNow(DebugCommandContext context)
    {
        foreach (int town in FiefdomSystem.View.Towns)
        {
            context.Enqueue(new SpawnTestAnimal(town) { Tick = context.Tick });
            return $"Spawning test pack bull in town {town}.";
        }
        return "No Fiefdom town.";
    }
}
