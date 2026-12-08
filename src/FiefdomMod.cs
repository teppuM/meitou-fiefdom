using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;
using Meitou.Simulation;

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
        FiefdomSystem.RollPurpose = context.RngPurpose;
        context.AddSettings(FiefdomSettings.Current);
        Placement.Register(context);
        context.Log(GuardOptions.Available
            ? "town squads get their own squad options"
            : "this game has no per-squad options: town squads follow the player's AI tab");
        SortBuildings(context.Data);
        string settlers = SettlerData.Load(context.Data, context.Log);
        string catalog = ShopCatalog.Load(context.Data, context.Log);
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.MerchantRow, "Keeping a shop counter");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.RunnerRow, "Porter");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.KitRow, "Fetching a first aid kit");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.VisitorSitRow, "Sitting in town");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.TraderRow, "Caravan trader");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.PatrolRow, "Leading a road patrol");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.StewardRow, "Stewarding the town");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.GateGuardRow, "Guarding the gate");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.JailorRow, "Jailor");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.SlaveCageRow, "Returning to cage");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.StandPostRow, "Working at post");
        context.AddJobType((Meitou.Data.Gameplay.Ai.TaskType)FiefdomSystem.BeastHandlerRow, "Tending beasts");
        context.AddSystem(FiefdomSystem.ModId, FiefdomSystem.Create, SystemAnchor.End);
        EngineHooks.RegisterSlaveInventoryAccess(context);
        context.AddUi(new FiefdomUi());
        context.AddFrame(frame => FiefdomUi.UiScale = frame.UiScale);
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
        AddRow(context, "Fiefdom: open hire talk with first resident (testing)", HireTalkNow);
        AddRow(context, "Fiefdom: hire first resident (testing)", HireResidentNow);
        AddRow(context, "Fiefdom: manage inventory of first resident (testing)", ManageInventoryNow);
        AddRow(context, "Fiefdom: spawn caged prisoner (testing)", SpawnPrisonerNow);
        AddRow(context, "Fiefdom: free first town slave (testing)", FreeSlaveNow);
        AddRow(context, "Fiefdom: spawn test pack bull in squad (testing)", SpawnTestAnimalNow);
        AddRow(context, "Fiefdom: add a caravan trader (testing)", context => AddToLineNow(context, PostKind.Trader));
        AddRow(context, "Fiefdom: add a caravan guard (testing)", context => AddToLineNow(context, PostKind.CaravanGuard));
        AddRow(context, "Fiefdom: add a patrol leader (testing)", context => AddToLineNow(context, PostKind.PatrolLeader));
        AddRow(context, "Fiefdom: add a road guard (testing)", context => AddToLineNow(context, PostKind.RoadGuard));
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
        AddRow(context, "Fiefdom: make a townsperson steward, by name or the first idle (testing)", StewardByNameNow, hasField: true);
        AddRow(context, "Fiefdom: log the steward and the prisoners (testing)", LogStewardNow);
        AddRow(context, "Fiefdom: sentence a prisoner: none, keep, enslave or free, and its number (testing)", SentenceNow, hasField: true);
        AddRow(context, "Fiefdom: send the selected character to an inn bed (testing)", InnBedNow, hasField: true);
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
    /// The F10 row for testing: sets or clears a job title ("key|before|after", for example "counter|Merchant|" or "guard:patrol||the Guard").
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
        context.Enqueue(new SetJobTitle(key, before, after) { Tick = context.Tick });
        var preview = new JobTitle(JobTitle.Clean(before), JobTitle.Clean(after));
        return preview.IsEmpty ? $"Cleared title for {key}." : $"Set title for {key}: {preview.Format("Bob")}.";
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
        // The mods' speed call is newer than the oldest game the mod supports, so it is looked up by name.
        var ui = FiefdomSystem.Context?.GetType().GetProperty("Interface")?.GetValue(FiefdomSystem.Context);
        if (ui?.GetType().GetMethod("SetSpeed", [typeof(double)]) is not { } set) return "This version of the game has no speed call for mods.";
        return set.Invoke(ui, [speed]) is true ? $"Game speed {speed}." : $"The game refused speed {speed}.";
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
        float x = parts.Length > 0 && float.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out float a) ? a : 0;
        float z = parts.Length > 1 && float.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out float b) ? b : 0;
        foreach (int town in FiefdomSystem.View.Towns)
            context.Enqueue(new PlanFurniture(town, "3469-otto.mod", new System.Numerics.Vector3(x, 0, z)) { Tick = context.Tick });
        return $"Planned a shop counter in every home at {x} {z}; build it with your selection.";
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
    /// The F10 row for testing: puts Basic First Aid Kits (the field: how many, default 3) in every active merchant shop's stock.
    /// </summary>
    static string ShopKitsNow(DebugCommandContext context)
    {
        int count = int.TryParse(context.Field, out int n) ? n : 3;
        foreach (int town in FiefdomSystem.View.Towns) context.Enqueue(new FillTownShops(town, "209-gamedata.base", count) { Tick = context.Tick });
        return $"Put up to {count} Basic First Aid Kits in every town shop.";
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
                var target = town.People.FirstOrDefault(p => !p.Post.StartsWith("trader (", StringComparison.Ordinal)) ?? town.People[0];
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
    /// first townsperson with no post.
    /// </summary>
    static string StewardByNameNow(DebugCommandContext context)
    {
        string name = context.Field.Trim();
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
                $"{i} {p.Name} ({p.Faction}{(p.Enemy ? ", enemy" : "")}) {p.Sentence}{(p.ByPlayer ? " by player" : p.Sentence != Sentence.None ? " by steward" : "")}"));
            parts.Add($"{town.Name} steward {town.Steward} [{doing}]; prisoners: {(prisoners.Length > 0 ? prisoners : "none")}; news: "
                + string.Join(" / ", town.News.TakeLast(3)));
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
            "enslave" => Sentence.Enslave,
            "free" => Sentence.Free,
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
    /// On a game with mod console commands (MeitouClient 0.25.0 and later), adds <c>fiefdom &lt;words&gt; [= &lt;field&gt;]</c>: it runs the one Fiefdom
    /// F10 row whose name holds every word, with the text after "=" as the row's field, in one console line instead of a walk through the menu;
    /// <c>fiefdom</c> alone lists the rows. Found by reflection, since Fiefdom still runs on 0.24.0, which has no console commands.
    /// </summary>
    static void AddConsoleRows(ModContext context)
    {
        var add = typeof(ModContext).GetMethod("AddConsoleCommand");
        var contextType = typeof(DebugCommandContext).Assembly.GetType("Meitou.Modding.ConsoleCommandContext");
        if (add is null || contextType is null) return;
        var run = typeof(FiefdomMod).GetMethod(nameof(ConsoleRun), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(contextType).Invoke(null, null);
        add.Invoke(context, ["fiefdom", "fiefdom [words of a row's name] [= field]", "Runs one of Fiefdom's F10 menu rows by name; alone, lists them.", run]);
    }

    static Func<T, string> ConsoleRun<T>() where T : class => c => RunConsoleRow(c);

    /// <summary>
    /// Runs the row the console line names, handing it the same context the menu would: the field, the selection, the camera target, the tick
    /// and the command queue.
    /// </summary>
    static string RunConsoleRow(object c)
    {
        var t = c.GetType();
        T Get<T>(string name) => (T)t.GetProperty(name)!.GetValue(c)!;
        string line = string.Join(' ', Get<IReadOnlyList<string>>("Arguments"));
        int eq = line.IndexOf('=');
        string field = eq >= 0 ? line[(eq + 1)..].Trim() : "";
        var words = (eq >= 0 ? line[..eq] : line).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return string.Join("\n", Rows.Select(r => r.Label));
        var hits = Rows.Where(r => words.All(w => r.Label.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hits.Count > 1 && hits.Where(h => string.Equals(h.Label, "Fiefdom: " + string.Join(' ', words), StringComparison.OrdinalIgnoreCase)).ToList()
            is { Count: 1 } exact) hits = exact;
        if (hits.Count == 0) return $"No Fiefdom row holds \"{string.Join(' ', words)}\".";
        if (hits.Count > 1) return "Several Fiefdom rows match: " + string.Join("; ", hits.Select(h => h.Label));
        var context = new DebugCommandContext(field, Get<IReadOnlyList<CharacterId>>("Selected"), Get<System.Numerics.Vector3>("Target"),
            Get<long>("Tick"), Get<Action<SimCommand>>("Enqueue"));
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
        var cosmetic = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in db.OfType(FcsRecordType.Building))
        {
            var build = BuildingBuildData.From(record);
            if (CanTakeRules(build)) rules.Add(build.Id);
            if (build.LinkType == 3) gates.Add(build.Id);
            var machine = MachineData.From(db, record);
            if (machine is not null)
            {
                if (machine.IsStorage) storage.Add(build.Id);
                if (machine.Function == FiefdomSystem.ShopCounterFunction) counters.Add(build.Id);
            }
            if ((build.IsInteriorFurniture || build.IsExteriorFurniture) && !build.IsDoor && !build.IsNode
                && (machine is null || (!machine.IsStorage && !machine.Operable
                    && machine.Function != FiefdomSystem.ShopCounterFunction
                    && machine.Function != Meitou.Data.World.ObjectRanges.TurretFunction)))
            {
                cosmetic.Add(build.Id);
            }
        }
        FiefdomSystem.RuleRecords = rules;
        FiefdomSystem.StorageRecords = storage;
        FiefdomSystem.CounterRecords = counters;
        FiefdomSystem.GateRecords = gates;
        FiefdomSystem.CosmeticRecords = cosmetic;
    }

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
