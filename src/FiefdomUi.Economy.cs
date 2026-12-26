using Meitou.Data.Ui;
using Meitou.Game.Ui;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 5: Economy & Stock

    static void BuildEconomyTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        const float colGap = 10f;
        float leftW = MathF.Floor((w - colGap) * 0.48f);
        float rightW = w - colGap - leftW;
        float rightX = leftW + colGap;

        // Left column: Daily Budget + Town Economy (scrollable when needed)
        var b = town.Budget;
        bool hasLastDay = town.LastPaid > 0 || town.LastUnpaid > 0;
        float budgetCardH = 28f + (hasLastDay ? 10 : 9) * 25f + 12f + 6f;
        float econCardH = town.IsCityProperty ? 28f + 2 * 40f + 8f : 28f + 3 * 40f + 8f;
        bool leftNeedsScroll = h < budgetCardH + 8f + econCardH;
        float lCardW = leftNeedsScroll ? leftW - 14f : leftW;
        float lKvW = lCardW - 12f;

        string netSign = b.NetPerDay >= 0 ? "+" : "";
        string netStr = FiefdomText.T($"{(b.NetPerDay >= 0 ? HexGood : HexBad)}{netSign}{FiefdomView.FormatNum(b.NetPerDay)} cats/day");
        var budget = MakeCard(keys, "ec-budget", "DAILY BUDGET (ESTIMATE)", netStr, 0f, 0f, lCardW, budgetCardH);
        float by = 28f;
        by = AddKvRow(budget, keys, "ec-b-w", by, 0, "Worker wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.WorkerWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-g", by, 1, "Guard wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.GuardWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-r", by, 2, "Town role wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.RoleWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-wt", by, 3, FiefdomText.T($"{HexBright}Total projected wages"), FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.TotalWagesPerDay)} cats/day"), lKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ec-b-mc", by, 4, "Merchant cuts (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayMerchantCut)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-ds", by, 5, "Direct sales & inn (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayDirectSales)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-tr", by, 6, "Caravan profit (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTraderProfit)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-tt", by, 7, FiefdomText.T($"{HexBright}Yesterday's total takings"), FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTakings)} cats"), lKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ec-b-td", by, 8, "Today's takings so far", FiefdomText.T($"{HexGold}+{FiefdomView.FormatNum(b.TodayTakings)} cats"), lKvW);
        if (hasLastDay)
        {
            string unpaidPart = town.LastUnpaid > 0 ? FiefdomText.T($", {HexBad}{town.LastUnpaid} unpaid") : "";
            AddKvRow(budget, keys, "ec-b-last", by, 9, "Last day change", FiefdomText.T($"{HexInk}{FiefdomView.FormatNum(town.LastPaid)} cats paid{unpaidPart}"), lKvW);
        }

        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        var econ = town.Economy;
        bool anyOverride = town.IsCityProperty
            ? econ.WorkerWageOverride.HasValue || econ.InnPriceOverride.HasValue
            : econ.WorkerWageOverride.HasValue || econ.GuardWageOverride.HasValue || econ.InnPriceOverride.HasValue;
        var econCard = MakeCard(keys, "ec-econ",
            "WAGES & INN PRICING",
            anyOverride ? "Custom rates" : "Global defaults",
            0f, leftNeedsScroll ? 0f : budgetCardH + 8f, lCardW, econCardH);
        float ey = 28f;
        int econRowIdx = 0;
        ey = AddEconomyRow(econCard, keys, "ec-e-worker", ey, econRowIdx++, lKvW, canManage,
            "Worker wage", FiefdomText.T($"{econ.EffectiveWorkerWage}c/shift"), econ.WorkerWageOverride.HasValue,
            FiefdomText.T(econ.WorkerWageStatus), econ.WorkerWageTone, "worker",
            town.IsCityProperty
                ? "Per-property shift wage for workstations, town roles, and custom jobs inside your owned buildings."
                : "Per-town shift wage for workstations, town roles, and non-guard custom jobs. Higher pay attracts skilled workers and raises pull; stingy pay risks quitting.");
        if (!town.IsCityProperty)
        {
            ey = AddEconomyRow(econCard, keys, "ec-e-guard", ey, econRowIdx++, lKvW, canManage,
                "Guard wage",
                econ.EffectivePatrolWage != econ.EffectiveGuardWage
                    ? FiefdomText.T($"{econ.EffectiveGuardWage}c/day (road: {econ.EffectivePatrolWage}c)")
                    : FiefdomText.T($"{econ.EffectiveGuardWage}c/day"),
                econ.GuardWageOverride.HasValue,
                FiefdomText.T(econ.GuardWageStatus), econ.GuardWageTone, "guard",
                "Per-town daily wage for town guards, gate guards, guard custom jobs, and road patrols. Higher pay attracts tougher recruits and raises pull; low pay causes resignations.");
        }
        AddEconomyRow(econCard, keys, "ec-e-inn", ey, econRowIdx, lKvW, canManage,
            "Inn bed price", econ.EffectiveInnPrice <= 0 ? "Free" : FiefdomText.T($"{econ.EffectiveInnPrice}c/night"), econ.InnPriceOverride.HasValue,
            FiefdomText.T(econ.InnPriceStatus), econ.InnPriceTone, "inn",
            town.IsCityProperty
                ? "Nightly bed price for local guests staying in your public guest inn buildings. Fair ceiling rises as you open stocked shops."
                : "Nightly bed price for visiting guests. Fair ceiling rises as your town opens stocked shops; overpriced rooms turn frugal visitors away and hurt draw.");

        if (leftNeedsScroll)
        {
            var leftScroll = new UiNode(keys.Node("ec-left-scroll"), UiNodeKind.ScrollView)
            {
                Placement = P(leftW, h, 0f, 0f), Flow = UiFlow.Column, Gap = Px(8f), ScrollBar = true, ScrollStep = Px(28f),
            };
            leftScroll.Children.Add(budget);
            leftScroll.Children.Add(econCard);
            parent.Children.Add(leftScroll);
        }
        else
        {
            parent.Children.Add(budget);
            parent.Children.Add(econCard);
        }

        // Right column top: Batch Storage Controls card
        int privateBoxes = Math.Max(0, counts.Boxes - counts.TownStock);
        float batchInnerW = rightW - 16f;
        var noteLines = WrapText("Townspeople eat, haul, and craft using Town stock boxes only. Private boxes stay untouched for your squad.", CharsFor(batchInnerW - 24f, 0.85f)).ToList();
        float extraNoteH = Math.Max(0, noteLines.Count - 2) * 16f;
        float batchCardH = 126f + extraNoteH;
        string boxSummary = FiefdomText.T($"{HexGood}{counts.TownStock} town stock{HexDim}, {HexGold}{privateBoxes} private");
        var batchCard = MakeCard(keys, "ec-batch", "STORAGE & BATCH CONTROLS", boxSummary, rightX, 0f, rightW, batchCardH);
        for (int ni = 0; ni < noteLines.Count; ni++)
        {
            batchCard.Children.Add(new UiNode(keys.Node(ni == 0 ? "ec-batch-note" : $"ec-batch-note-{ni}"), UiNodeKind.Label)
            {
                Placement = P(batchInnerW, 17f, 8f, 28f + ni * 16f), Style = keys.Note,
                Text = Esc(noteLines[ni]),
            });
        }

        float halfBtnW = MathF.Floor((batchInnerW - 6f) * 0.5f);
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-all-stock"), UiNodeKind.Button)
        {
            Placement = P(halfBtnW, 24f, 8f, 64f + extraNoteH),
            Style = privateBoxes > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText("Mark all town boxes...", halfBtnW - 10f, SmallButtonScale),
            Tooltip = "Mark every non-armory storage box in this town as Town stock (asks confirmation first).",
            Enabled = canManage && privateBoxes > 0,
            Action = keys.Do,
            Argument = "ask-batch-stock",
        });
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-bld-dd"), UiNodeKind.Button)
        {
            Placement = P(halfBtnW, 24f, 8f + halfBtnW + 6f, 64f + extraNoteH),
            Style = keys.Small,
            Text = FitText(FiefdomText.T($"By building ({town.BuildingBoxes.Count}) v"), halfBtnW - 10f, SmallButtonScale),
            Tooltip = "Choose a building to toggle all boxes inside between Town stock and As marked.",
            Enabled = canManage && town.BuildingBoxes.Count > 0,
            Action = keys.Do,
            Argument = "dd:batch-building",
        });

        string bldHint = town.BuildingBoxes.Count == 0
            ? "No indoor storage boxes found in buildings yet."
            : FiefdomText.Plural("{1} building holds storage boxes (pick By building to toggle one).",
                "{1} buildings hold storage boxes (pick By building to toggle one).", town.BuildingBoxes.Count, town.BuildingBoxes.Count);
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-hint"), UiNodeKind.Label)
        {
            Placement = P(batchInnerW, 20f, 8f, 94f + extraNoteH), Style = keys.Note,
            Text = FitText(bldHint, batchInnerW, 0.85f),
        });
        parent.Children.Add(batchCard);

        // Right column bottom: Stock & Reserves Breakdown card (searchable)
        float stockY = batchCardH + 8f;
        float stockH = Math.Max(140f, h - stockY);
        var stockCard = MakeCard(keys, "ec-stock", "STOCK & RESERVES BREAKDOWN", FiefdomText.T($"{town.StockReserves.Count} tracked"), rightX, stockY, rightW, stockH);

        // Search bar + Category floors button inside Stock card
        const float catBtnW = 122f;
        float clearW = s_stockSearch.Length > 0 ? 24f : 0f;
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 8f, 28f), Style = keys.Note, Text = "Search:",
        });
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search"), UiNodeKind.TextBox)
        {
            Placement = P(Math.Max(80f, rightW - 84f - clearW - catBtnW), 22f, 64f, 28f), Style = keys.Input, Text = s_stockSearch,
            Action = keys.TextAction, Argument = "search:stock", MaxLength = 40,
        });
        if (s_stockSearch.Length > 0)
        {
            stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search-clr"), UiNodeKind.Button)
            {
                Placement = P(20f, 22f, Right: catBtnW + 12f, Top: 28f), Style = keys.Small, Text = "X",
                Action = keys.Do, Argument = "clear-search:stock",
            });
        }
        int activeCatFloors = town.CategoryReserveFloors.Count;
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-cat-floors"), UiNodeKind.Button)
        {
            Placement = P(catBtnW, 22f, Right: 8f, Top: 28f), Style = activeCatFloors > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText(activeCatFloors > 0 ? FiefdomText.T($"Categories ({activeCatFloors}) v") : "Category floors v", catBtnW - 8f, SmallButtonScale),
            Tooltip = "Edit minimum Town Stock reserve floors by pool or goods category",
            Enabled = canManage, Action = keys.Do, Argument = "dd:reserve-cat",
        });

        // Column header
        var shead = new UiNode(keys.Node("ec-stock-head")) { Placement = P(rightW - 12f, 20f, 6f, 54f), Style = keys.HeaderBar, Pickable = false };
        shead.Children.Add(new UiNode(keys.Node("ec-sh-1"), UiNodeKind.Label) { Placement = P(new UiLength(-270f, 1f), 18f, 6f, 1f), Style = keys.CardTitle, Text = "ITEM / POOL" });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-2"), UiNodeKind.Label) { Placement = P(54f, 18f, Right: 204f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}STOCK") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-3"), UiNodeKind.Label) { Placement = P(54f, 18f, Right: 146f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}HELD") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-4"), UiNodeKind.Label) { Placement = P(58f, 18f, Right: 84f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}SURPLUS") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-5"), UiNodeKind.Label) { Placement = P(76f, 18f, Right: 4f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}FLOOR") });
        stockCard.Children.Add(shead);

        var stockScroll = new UiNode(keys.Node("ec-stock-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 12f, Math.Max(40f, stockH - 82f), 6f, 76f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(24f),
        };
        string sq = s_stockSearch.Trim();
        int shown = 0;
        float itemColW = Math.Max(64f, rightW - 294f);
        for (int i = 0; i < town.StockReserves.Count; i++)
        {
            var sr = town.StockReserves[i];
            if (sq.Length > 0 && !sr.Label.Contains(sq, StringComparison.OrdinalIgnoreCase)
                && !sr.Category.Contains(sq, StringComparison.OrdinalIgnoreCase))
                continue;
            var row = new UiNode(keys.Node($"ec-sr-{i}"))
            {
                Placement = P(UiLength.Fill, 24f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            string lblFull = $"{sr.Label} · {sr.Category}";
            string fitLbl = FitText(lblFull, itemColW, 0.85f);
            int dot = fitLbl.IndexOf(" · ", StringComparison.Ordinal);
            string styledLbl = dot >= 0
                ? $"{HexBright}{Esc(fitLbl[..dot])} {HexDim}{Esc(fitLbl[(dot + 1)..])}"
                : $"{HexBright}{Esc(fitLbl)}";
            string heldTip = FiefdomText.T($"Auto reserve: {sr.AutoReserve} | Custom floor: {(sr.CustomFloor > 0 ? sr.CustomFloor.ToString() : "Auto")} | Never-sell boxes: {sr.NeverSellHeld}");
            row.Children.Add(new UiNode(keys.Node($"ec-sr-l-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-270f, 1f), 22f, 6f, 1f), Style = keys.Text,
                Text = styledLbl, Tooltip = lblFull + "\n" + heldTip,
            });
            int targetReserve = Math.Max(sr.AutoReserve, sr.CustomFloor);
            string stockHex = sr.TotalInStock == 0 && targetReserve > 0 ? HexBad : sr.TotalInStock < targetReserve ? HexGold : HexInk;
            row.Children.Add(new UiNode(keys.Node($"ec-sr-t-{i}"), UiNodeKind.Label)
            {
                Placement = P(54f, 22f, Right: 204f, Top: 1f), Style = keys.RightText,
                Text = $"{stockHex}{FiefdomView.FormatNum(sr.TotalInStock)}",
            });
            row.Children.Add(new UiNode(keys.Node($"ec-sr-r-{i}"), UiNodeKind.Label)
            {
                Placement = P(54f, 22f, Right: 146f, Top: 1f), Style = keys.RightText,
                Text = $"{HexDim}{FiefdomView.FormatNum(sr.Reserved)}", Tooltip = heldTip,
            });
            row.Children.Add(new UiNode(keys.Node($"ec-sr-s-{i}"), UiNodeKind.Label)
            {
                Placement = P(58f, 22f, Right: 84f, Top: 1f), Style = keys.RightText,
                Text = $"{(sr.Surplus > 0 ? HexGood : HexDim)}{FiefdomView.FormatNum(sr.Surplus)}",
            });
            string floorLbl = sr.CustomFloor > 0 ? $">={sr.CustomFloor} v" : "Auto";
            row.Children.Add(new UiNode(keys.Node($"ec-sr-f-{i}"), UiNodeKind.Button)
            {
                Placement = P(74f, 20f, Right: 4f, Top: 2f),
                Style = sr.CustomFloor > 0 ? keys.SmallChosen : keys.Small,
                Text = FitText(floorLbl, 66f, SmallButtonScale),
                Tooltip = FiefdomText.T($"Set custom minimum reserve floor for {sr.Label}"),
                Enabled = canManage && sr.Key.Length > 0,
                Action = keys.Do, Argument = $"dd:reserve-floor:{(sr.IsCategory ? "c" : "i")}:{sr.Key}",
            });
            stockScroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
        {
            stockScroll.Children.Add(new UiNode(keys.Node("ec-sr-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note,
                Text = town.StockReserves.Count == 0 ? "  No town-stock reserves tracked yet." : "  No stock pools match your search.",
            });
        }
        stockCard.Children.Add(stockScroll);
        parent.Children.Add(stockCard);
    }

    #endregion
}
