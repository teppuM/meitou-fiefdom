using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 2: Residents

    static void BuildResidentsTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        bool showAnimals = !town.IsCityProperty;
        bool showSlaves = !town.IsCityProperty && (town.Slaves.Count > 0 || town.EnslavePrisoners);
        if (!showSlaves && s_resSubTab == 3) s_resSubTab = 0;
        bool showPrisoners = !town.IsCityProperty && town.Prisoners.Count > 0;
        if (!showPrisoners && s_resSubTab == 4) s_resSubTab = 0;
        bool showLaw = !town.IsCityProperty && town.Crimes.Count > 0;
        if (!showLaw && s_resSubTab == 5) s_resSubTab = 0;
        if (town.IsCityProperty && s_resSubTab >= 2) s_resSubTab = 0;

        // Top sub-tabs + People search/filter (drops search/filter to row 2 whenever sub-tabs would collide with it)
        const float barH = 26f;
        (string Id, string Label, int Val, bool Show)[] subs =
        [
            ("res-sub-0", FiefdomText.T($"People ({town.People.Count})"), 0, true),
            ("res-sub-1", FiefdomText.T($"Homes ({town.Homes.Count})"), 1, true),
            ("res-sub-2", FiefdomText.T($"Animals ({town.Animals.Count}/{town.AnimalCap})"), 2, showAnimals),
            ("res-sub-3", FiefdomText.T($"Slaves ({town.Slaves.Count})"), 3, showSlaves),
            ("res-sub-4", FiefdomText.T($"Prisoners ({town.Prisoners.Count})"), 4, showPrisoners),
            ("res-sub-5", FiefdomText.T($"Law ({town.Crimes.Count})"), 5, showLaw),
        ];
        var shownSubs = new List<(string Id, string Label, int Val, float RawW)>(subs.Length);
        float totalSubW = 0f;
        foreach (var s in subs)
        {
            if (!s.Show) continue;
            float sw = Math.Max(74f, s.Label.Length * 7.4f + 16f);
            shownSubs.Add((s.Id, s.Label, s.Val, sw));
            totalSubW += sw + 4f;
        }
        float subScale = totalSubW - 4f > w && totalSubW > 4f
            ? (w - 4f * (shownSubs.Count - 1)) / Math.Max(1f, totalSubW - 4f * shownSubs.Count) : 1f;
        float x = 0f;
        foreach (var s in shownSubs)
        {
            float sw = MathF.Floor(s.RawW * subScale);
            string fitLbl = FitText(s.Label, sw - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node(s.Id), UiNodeKind.Button)
            {
                Placement = P(sw, barH, x, 0f), Style = s_resSubTab == s.Val ? keys.SmallChosen : keys.Small,
                Text = fitLbl, Tooltip = fitLbl != s.Label ? s.Label : "", Action = keys.Do, Argument = $"res-sub:{s.Val}",
            });
            x += sw + 4f;
        }

        int missingPeople = 0, stalledPeople = 0;
        foreach (var pp in town.People)
        {
            if (pp.Status != ResidentStatus.Normal) missingPeople++;
            if (pp.ActivityKind == ResidentActivityKind.Stalled) stalledPeople++;
        }
        string stallLbl = stalledPeople > 0 ? FiefdomText.T($"Stalled ({stalledPeople})") : "Stalled";
        float stallW = ButtonW(stallLbl, stalledPeople > 0 ? 80f : 58f);
        string missLbl = missingPeople > 0 ? FiefdomText.T($"Missing ({missingPeople})") : "Missing";
        float missW = ButtonW(missLbl, missingPeople > 0 ? 84f : 62f);
        float idleW = ButtonW("Idle", 44f), workW = ButtonW("Working", 64f), allW = ButtonW("All", 38f);
        float rightControlsW = s_resSubTab == 0
            ? stallW + missW + idleW + workW + allW + 8f + 6f + (s_resSearch.Length > 0 ? 24f : 0f) + 156f + 60f
            : (s_resSearch.Length > 0 ? 24f : 0f) + 170f + 60f;
        bool resFilterSecondRow = x + rightControlsW + 8f > w;
        float resFilterY = resFilterSecondRow ? barH + 4f : 0f;
        {
            float right = 0f;
            if (s_resSubTab == 0)
            {
                (string Id, string Label, int Val, float W, bool Alert)[] rfilt =
                [
                    ("res-f-4", stallLbl, 4, stallW, stalledPeople > 0),
                    ("res-f-3", missLbl, 3, missW, missingPeople > 0),
                    ("res-f-2", "Idle", 2, idleW, false),
                    ("res-f-1", "Working", 1, workW, false),
                    ("res-f-0", "All", 0, allW, false),
                ];
                foreach (var rf in rfilt)
                {
                    parent.Children.Add(new UiNode(keys.Node(rf.Id), UiNodeKind.Button)
                    {
                        Placement = P(rf.W, barH, Right: right, Top: resFilterY), Style = s_resFilter == rf.Val ? keys.SmallChosen : keys.Small,
                        Text = rf.Alert && s_resFilter != rf.Val ? $"{HexBad}{rf.Label}" : rf.Label, Action = keys.Do, Argument = $"res-filter:{rf.Val}",
                    });
                    right += rf.W + 2f;
                }
                right += 6f;
            }
            if (s_resSearch.Length > 0)
            {
                parent.Children.Add(new UiNode(keys.Node("res-search-clr"), UiNodeKind.Button)
                {
                    Placement = P(21f, barH, Right: right, Top: resFilterY), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:res",
                });
                right += 24f;
            }
            float resSearchW = resFilterSecondRow ? Math.Clamp(w - right - 68f, 120f, 240f) : (s_resSubTab == 0 ? 156f : 170f);
            parent.Children.Add(new UiNode(keys.Node("res-search"), UiNodeKind.TextBox)
            {
                Placement = P(resSearchW, barH, Right: right, Top: resFilterY), Style = keys.Input, Text = s_resSearch,
                Action = keys.TextAction, Argument = "search:res", MaxLength = 40,
            });
            parent.Children.Add(new UiNode(keys.Node("res-search-lbl"), UiNodeKind.Label)
            {
                Placement = P(56f, barH, Right: right + resSearchW + 4f, Top: resFilterY), Style = keys.Note, Text = "Search:",
            });
        }

        float cardY = (resFilterSecondRow ? barH * 2f + 12f : barH + 8f);
        float cardH = Math.Max(100f, h - cardY);
        float rowW = Math.Max(200f, w - 26f);
        var card = new UiNode(keys.Node("res-card")) { Placement = P(w, cardH, 0f, cardY), Style = keys.Card };
        var rhead = new UiNode(keys.Node("res-col-head")) { Placement = P(w - 6f, 22f, 3f, 3f), Style = keys.HeaderBar, Pickable = false };
        if (s_resSubTab == 0)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-12f, 0.24f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-8f, 0.22f), 20f, new UiLength(4f, 0.24f), 1f), Style = keys.CardTitle, Text = "ASSIGNED POST" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-cash"), UiNodeKind.Label) { Placement = P(new UiLength(-6f, 0.09f), 20f, new UiLength(0f, 0.46f), 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}CASH") });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-3"), UiNodeKind.Label) { Placement = P(new UiLength(-96f, 0.45f), 20f, new UiLength(6f, 0.55f), 1f), Style = keys.CardTitle, Text = "RIGHT NOW" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-act"), UiNodeKind.Label) { Placement = P(80f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}ACTIONS") });
        }
        else if (s_resSubTab == 1)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-220f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "BUILDING" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(210f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}BEDS OCCUPIED") });
        }
        else if (s_resSubTab == 2)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(0f, 0.44f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "ANIMAL" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-104f, 0.56f), 20f, new UiLength(8f, 0.44f), 1f), Style = keys.CardTitle, Text = "ROLE" });
        }
        else if (s_resSubTab == 4)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-206f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "PRISONER & SENTENCE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(196f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}SENTENCE") });
        }
        else if (s_resSubTab == 5)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-280f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "CAUGHT RESIDENT & OFFENSE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(270f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}JUDGMENT") });
        }
        else
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-84f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME & STATUS" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(76f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}ACTION") });
        }
        card.Children.Add(rhead);

        int statsIdx = -1;
        if (s_resSubTab == 0 && s_statsLastingId != 0)
        {
            for (int si = 0; si < town.People.Count; si++)
                if (town.People[si].LastingId == s_statsLastingId) { statsIdx = si; break; }
            if (statsIdx < 0) s_statsLastingId = 0;
        }

        if (s_resSubTab == 0 && statsIdx >= 0)
        {
            BuildCitizenStatsSheet(parent, w, cardY, cardH, keys, town, statsIdx);
            return;
        }

        var scroll = new UiNode(keys.Node("res-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(w - 6f, cardH - 30f, 3f, 27f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (s_resSubTab == 0)
        {
            if (missingPeople > 0)
            {
                var warnRow = new UiNode(keys.Node("res-missing-banner"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = keys.NoticeBar, Pickable = false,
                };
                warnRow.Children.Add(new UiNode(keys.Node("res-missing-banner-txt"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 20f, 8f, 2f), Style = keys.Text,
                    Text = $"{HexBad}{Esc(FiefdomText.Plural("{1} resident enslaved or missing!", "{1} residents enslaved or missing!", missingPeople, missingPeople))} {HexInk}{Esc(FiefdomText.T("Job slots stay reserved until you click Unassign or Evict."))}",
                });
                scroll.Children.Add(warnRow);
            }
            string q = s_resSearch.Trim();
            int shown = 0;
            for (int i = 0; i < town.People.Count; i++)
            {
                var p = town.People[i];
                bool working = p.Post.Length > 0;
                bool away = p.Status != ResidentStatus.Normal;
                bool stalled = p.ActivityKind == ResidentActivityKind.Stalled;
                if (s_resFilter == 1 && (!working || away)) continue;
                if (s_resFilter == 2 && (working || away)) continue;
                if (s_resFilter == 3 && !away) continue;
                if (s_resFilter == 4 && !stalled) continue;
                string statusWord = p.Status switch
                {
                    ResidentStatus.Enslaved => "enslaved",
                    ResidentStatus.Captured => "captured",
                    ResidentStatus.Missing => "missing",
                    _ => working ? "working" : "idle",
                };
                string cashText = $"c.{FiefdomView.FormatNum(p.CashCats)}";
                if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.EffectiveRawName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Post.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Activity.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.CashNote.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !cashText.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !statusWord.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;

                var row = new UiNode(keys.Node($"res-person-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string displayName = p.LastingId != 0
                    ? FiefdomSystem.LiveWindowDisplayName(p.LastingId, p.EffectiveRawName, p.Name)
                    : p.Name;
                string nameFull = p.Tag.Length > 0 ? $"{displayName} · {p.Tag}" : displayName;
                string fitName = FitText(nameFull, rowW * 0.24f - 14f, 0.90f);
                int nameDot = fitName.IndexOf(" · ", StringComparison.Ordinal);
                string nameColour = away ? HexBad : stalled ? HexGold : HexBright;
                string nameStyled = nameDot >= 0
                    ? $"{nameColour}{Esc(fitName[..nameDot])} {HexDim}{Esc(fitName[(nameDot + 1)..])}"
                    : $"{nameColour}{Esc(fitName)}";
                row.Children.Add(new UiNode(keys.Node($"res-person-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-12f, 0.24f), 24f, 8f, 1f), Style = keys.Text, Text = nameStyled,
                    Tooltip = fitName != nameFull ? nameFull : "",
                });
                bool hasTitleHook = FiefdomSystem.HasCustomTitleEditor && !p.Id.IsNone;
                bool showRelocate = !away && town.RelocateTowns.Count > 0;
                bool showReclaim = p.FromPlayer && !away;
                bool showUnassign = away && working;
                bool showEvict = away;
                bool compactBtns = rowW < 940f;
                float evictBtnW = compactBtns ? 48f : 56f, unassignBtnW = compactBtns ? 62f : 72f;
                float relocateBtnW = compactBtns ? 60f : 86f, titleBtnW = compactBtns ? 42f : 50f, statsBtnW = compactBtns ? 42f : 48f, btnGap = 4f;
                string relocateLabel = p.RelocateTo.Length > 0 ? "Moving v" : (compactBtns ? "Move v" : "Relocate v");
                string reclaimLabel = compactBtns ? "Rejoin" : "Rejoin squad";
                float reclaimBtnW = compactBtns ? 56f : Math.Clamp(ButtonW(reclaimLabel, 98f), 98f, 114f);
                float btnArea = statsBtnW + btnGap
                    + (showEvict ? evictBtnW + btnGap : 0f)
                    + (showUnassign ? unassignBtnW + btnGap : 0f)
                    + (showRelocate ? relocateBtnW + btnGap : 0f)
                    + (showReclaim ? reclaimBtnW + btnGap : 0f)
                    + (!away && hasTitleHook ? titleBtnW + btnGap : 0f);
                float rightOffset = 8f + btnArea;
                float postW = Math.Max(32f, rowW * 0.22f - 10f);
                string postPlain = working ? (away ? FiefdomText.T($"{p.Post} (reserved)") : p.Post) : "No post";
                string fitPost = FitText(postPlain, postW, 0.90f);
                row.Children.Add(new UiNode(keys.Node($"res-post-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-8f, 0.22f), 24f, new UiLength(4f, 0.24f), 1f), Style = keys.Text,
                    Text = working ? $"{(away ? HexDim : HexInk)}{Esc(fitPost)}" : FiefdomText.T($"{HexDim}No post"),
                    Tooltip = working && fitPost != postPlain ? postPlain : "",
                });
                string cashColour = p.CashCats > 0 ? HexGold : HexDim;
                float cashColW = Math.Max(46f, rowW * 0.09f - 6f);
                string fitCash = FitText(cashText, cashColW - 2f, 0.88f);
                row.Children.Add(new UiNode(keys.Node($"res-cash-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-6f, 0.09f), 24f, new UiLength(0f, 0.46f), 1f), Style = keys.RightText,
                    Text = $"{cashColour}{Esc(fitCash)}",
                    Tooltip = Esc(p.CashNote.Length > 0 ? p.CashNote : cashText),
                });
                float statusW = Math.Max(36f, rowW * 0.45f - rightOffset - 10f);
                string rawActivity = p.Activity.Length > 0 ? p.Activity : (working ? "Working" : "Idle");
                string actColour = p.ActivityKind switch
                {
                    ResidentActivityKind.Away or ResidentActivityKind.Stalled => HexBad,
                    ResidentActivityKind.Working => HexGood,
                    ResidentActivityKind.Combat or ResidentActivityKind.Eating or ResidentActivityKind.Unloading or ResidentActivityKind.Healing => HexGold,
                    _ => HexDim,
                };
                string fitActivity = FitText(rawActivity, statusW - 4f, 0.88f);
                string stateText = p.Status switch
                {
                    ResidentStatus.Enslaved => $"{HexBad}{Esc(FitText("ENSLAVED", statusW - 4f, 0.88f))}",
                    ResidentStatus.Captured => $"{HexBad}{Esc(FitText("CAPTURED", statusW - 4f, 0.88f))}",
                    ResidentStatus.Missing => $"{HexBad}{Esc(FitText("MISSING", statusW - 4f, 0.88f))}",
                    _ => $"{actColour}{Esc(fitActivity)}",
                };
                string stateTip = p.Status switch
                {
                    ResidentStatus.Enslaved => "Enslaved by outsiders. Wages paused; job slot stays reserved until unassigned or evicted.",
                    ResidentStatus.Captured => "Captured by outsiders. Wages paused; job slot stays reserved until unassigned or evicted.",
                    ResidentStatus.Missing => "Hauled off-screen / missing from town. Wages paused; job slot stays reserved until unassigned or evicted.",
                    _ => Esc(rawActivity),
                };
                row.Children.Add(new UiNode(keys.Node($"res-state-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-(rightOffset + 10f), 0.45f), 24f, new UiLength(6f, 0.55f), 1f), Style = keys.Text,
                    Text = stateText,
                    Tooltip = stateTip,
                });
                float btnRight = 4f;
                row.Children.Add(new UiNode(keys.Node($"res-stats-{i}"), UiNodeKind.Button)
                {
                    Placement = P(statsBtnW, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Stats",
                    Tooltip = "Open full stats and cash sheet for this resident",
                    Action = keys.Do, Argument = $"char-stats:{p.LastingId}",
                });
                btnRight += statsBtnW + btnGap;
                if (showEvict)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-evict-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(evictBtnW, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Evict",
                        Tooltip = "Remove from town and dismiss from your faction",
                        Action = keys.Do, Argument = $"res-evict:{i}",
                    });
                    btnRight += evictBtnW + btnGap;
                }
                if (showUnassign)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-unassign-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(unassignBtnW, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Unassign",
                        Tooltip = "Free their reserved job slot without evicting them from town",
                        Action = keys.Do, Argument = $"res-unassign:{i}",
                    });
                    btnRight += unassignBtnW + btnGap;
                }
                if (showRelocate)
                {
                    bool moving = p.RelocateTo.Length > 0;
                    row.Children.Add(new UiNode(keys.Node($"res-relocate-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(relocateBtnW, 20f, Right: btnRight, Top: 3f), Style = moving ? keys.SmallChosen : keys.Small,
                        Text = relocateLabel,
                        Tooltip = moving
                            ? FiefdomText.T($"Currently moving to {p.RelocateTo}. Click to redirect or cancel.")
                            : "Relocate this resident to another outpost or City Property",
                        Action = keys.Do, Argument = $"dd:relocate-resident:{i}",
                    });
                    btnRight += relocateBtnW + btnGap;
                }
                if (showReclaim)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-reclaim-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(reclaimBtnW, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = reclaimLabel, Action = keys.Do, Argument = $"reclaim:{i}",
                    });
                    btnRight += reclaimBtnW + btnGap;
                }
                if (!away && hasTitleHook)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-title-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(titleBtnW, 20f, Right: btnRight, Top: 3f), Style = keys.Small, Text = "Title",
                        Tooltip = "Open Unintrusive Character Titles for this resident",
                        Action = keys.Do, Argument = $"char-title:{i}",
                    });
                }
                scroll.Children.Add(row);
                shown++;
            }
            if (shown == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-people-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                    Text = town.People.Count == 0 ? "  No residents yet." : "  No residents match the current filter.",
                });
            }
        }
        else if (s_resSubTab == 1)
        {
            string hq = s_resSearch.Trim();
            if (town.Homes.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-nohome"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No homes yet: select a building with beds and let residents live there.",
                });
            }
            else
            {
                for (int i = 0; i < town.Homes.Count; i++)
                {
                    var hm = town.Homes[i];
                    if (hq.Length > 0 && !hm.Name.Contains(hq, StringComparison.OrdinalIgnoreCase)) continue;
                    int free = Math.Max(0, hm.Beds - hm.Residents);
                    var row = new UiNode(keys.Node($"res-home-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    string fitHome = FitText(hm.Name, rowW - 224f, 0.90f);
                    row.Children.Add(new UiNode(keys.Node($"res-home-n-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-220f, 1f), 24f, 8f, 1f), Style = keys.Text, Text = $"{HexBright}{Esc(fitHome)}",
                        Tooltip = fitHome != hm.Name ? hm.Name : "",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-home-b-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(210f, 24f, Right: 8f, Top: 1f), Style = keys.RightText,
                        Text = FiefdomText.T($"{hm.Residents} / {hm.Beds} beds ({(free > 0 ? HexGood : HexDim)}{free} free{HexInk})"),
                    });
                    scroll.Children.Add(row);
                }
            }

            scroll.Children.Add(new UiNode(keys.Node("res-beds-hdr"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f, Top: 8f), Style = keys.Text, Text = FiefdomText.T($"  {HexGold}Town Beds"),
            });
            AddWrappedLines(scroll, keys, "res-beds-caveat",
                "Forbid beds to keep townsfolk out (assignments pause until allowed). Robots and animals cannot be assigned to regular beds.",
                rowW - 12f, keys.Note, 0.85f, 18f, "  ");

            if (town.TownBeds.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-beds-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No built beds in this town yet.",
                });
            }
            else
            {
                if (s_bedPickSite is not null && !town.TownBeds.Any(b => b.Site == s_bedPickSite))
                    s_bedPickSite = null;

                for (int i = 0; i < town.TownBeds.Count; i++)
                {
                    var bed = town.TownBeds[i];
                    if (hq.Length > 0
                        && !bed.Name.Contains(hq, StringComparison.OrdinalIgnoreCase)
                        && !bed.BuildingName.Contains(hq, StringComparison.OrdinalIgnoreCase)
                        && !bed.Owners.Any(o => o.Name.Contains(hq, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string statusPlain;
                    string statusHex;
                    if (bed.IsRepairBed)
                    {
                        statusPlain = bed.Forbidden ? "Forbidden (repair bed)" : "Repair bed (forbid only)";
                        statusHex = bed.Forbidden ? HexBad : HexDim;
                    }
                    else if (bed.Owners.Count == 0)
                    {
                        statusPlain = bed.Forbidden ? "Forbidden" : "Anyone";
                        statusHex = bed.Forbidden ? HexBad : HexDim;
                    }
                    else
                    {
                        string names = string.Join(", ", bed.Owners.Select(o => o.Name));
                        statusPlain = bed.Forbidden ? FiefdomText.T($"Forbidden (paused: {names})") : names;
                        statusHex = bed.Forbidden ? HexBad : HexGood;
                    }

                    float bedBtnsW = 8f + 76f + (!bed.IsRepairBed ? 76f + (bed.Owners.Count > 0 ? 68f : 0f) : 0f);
                    string bedFullPlain = $"{bed.Name} ({bed.BuildingName})  {statusPlain}";
                    string bedFitPlain = FitText(bedFullPlain, Math.Max(80f, rowW - bedBtnsW - 16f), 0.90f);
                    string bedStyled;
                    int spIdx = bedFitPlain.IndexOf("  ", StringComparison.Ordinal);
                    int pIdx = bedFitPlain.IndexOf(" (", StringComparison.Ordinal);
                    if (spIdx >= 0 && pIdx >= 0 && pIdx < spIdx)
                        bedStyled = $"{HexBright}{Esc(bedFitPlain[..pIdx])}{HexDim}{Esc(bedFitPlain[pIdx..spIdx])}  {statusHex}{Esc(bedFitPlain[(spIdx + 2)..])}";
                    else if (pIdx >= 0)
                        bedStyled = $"{HexBright}{Esc(bedFitPlain[..pIdx])}{HexDim}{Esc(bedFitPlain[pIdx..])}";
                    else
                        bedStyled = $"{HexBright}{Esc(bedFitPlain)}";

                    var row = new UiNode(keys.Node($"res-bed-{i}"))
                    {
                        Placement = P(UiLength.Fill, 28f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-bed-name-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-bedBtnsW - 8f, 1f), 24f, 8f, 2f), Style = keys.Text,
                        Text = bedStyled, Tooltip = bedFitPlain != bedFullPlain ? bedFullPlain : "",
                    });

                    float rightX = 8f;
                    row.Children.Add(new UiNode(keys.Node($"res-bed-forbid-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 22f, Right: rightX, Top: 3f),
                        Style = bed.Forbidden ? keys.SmallChosen : keys.Small,
                        Text = bed.Forbidden ? "Allow" : "Forbid",
                        Action = keys.Do,
                        Argument = $"bed-forbid:{i}",
                    });
                    rightX += 76f;

                    if (!bed.IsRepairBed)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-bed-assign-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(74f, 22f, Right: rightX, Top: 3f),
                            Style = bed.Owners.Count > 0 ? keys.SmallChosen : keys.Small,
                            Text = "Assign v",
                            Tooltip = "Choose which organic residents may use this bed",
                            Action = keys.Do,
                            Argument = $"dd:bed-owner:{i}",
                        });
                        rightX += 80f;

                        if (bed.Owners.Count > 0)
                        {
                            row.Children.Add(new UiNode(keys.Node($"res-bed-clear-{i}"), UiNodeKind.Button)
                            {
                                Placement = P(62f, 22f, Right: rightX, Top: 3f),
                                Style = keys.Small,
                                Text = "Clear",
                                Action = keys.Do,
                                Argument = $"bed-clear:{i}",
                            });
                        }
                    }

                    scroll.Children.Add(row);
                }
            }
        }
        else if (s_resSubTab == 2)
        {
            if (town.Animals.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noanimal"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No town animals yet. Right-click your animal in town and choose Settle in town.",
                });
            }
            else
            {
                string aq = s_resSearch.Trim();
                for (int i = 0; i < town.Animals.Count; i++)
                {
                    var a = town.Animals[i];
                    if (aq.Length > 0
                        && !a.Name.Contains(aq, StringComparison.OrdinalIgnoreCase)
                        && !a.Race.Contains(aq, StringComparison.OrdinalIgnoreCase)
                        && !a.Role.Contains(aq, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string tags = a.Robot ? " [machine]" : a.HasBackpack ? " [backpack]" : "";
                    var row = new UiNode(keys.Node($"res-animal-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    string animalFull = $"{a.Name} ({a.Race}{tags})";
                    string animalFit = FitText(animalFull, rowW * 0.44f - 14f, 0.90f);
                    int aParen = animalFit.IndexOf(" (", StringComparison.Ordinal);
                    string animalStyled = aParen >= 0
                        ? $"{HexBright}{Esc(animalFit[..aParen])} {HexDim}{Esc(animalFit[(aParen + 1)..])}"
                        : $"{HexBright}{Esc(animalFit)}";
                    row.Children.Add(new UiNode(keys.Node($"res-animal-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(0f, 0.44f), 24f, 8f, 1f), Style = keys.Text,
                        Text = animalStyled, Tooltip = animalFit != animalFull ? animalFull : "",
                    });
                    float animalReclaimW = Math.Clamp(ButtonW("Rejoin squad", 98f), 98f, 114f);
                    float animalRolePad = a.FromPlayer ? animalReclaimW + 16f : 16f;
                    string roleFit = FitText(a.Role, rowW * 0.56f - animalRolePad, 0.90f);
                    row.Children.Add(new UiNode(keys.Node($"res-animal-role-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-animalRolePad, 0.56f), 24f, new UiLength(8f, 0.44f), 1f), Style = keys.Text,
                        Text = Esc(roleFit), Tooltip = roleFit != a.Role ? a.Role : "",
                    });
                    if (a.FromPlayer)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-reclaim-animal-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(animalReclaimW, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Rejoin squad", Action = keys.Do, Argument = $"reclaim-animal:{i}",
                        });
                    }
                    scroll.Children.Add(row);
                }
            }
        }
        else if (s_resSubTab == 4)
        {
            string pq = s_resSearch.Trim();
            for (int i = 0; i < town.Prisoners.Count; i++)
            {
                var pr = town.Prisoners[i];
                if (pq.Length > 0
                    && !pr.Name.Contains(pq, StringComparison.OrdinalIgnoreCase)
                    && !pr.Faction.Contains(pq, StringComparison.OrdinalIgnoreCase))
                    continue;
                var row = new UiNode(keys.Node($"res-prisoner-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string factionPlain = pr.Faction.Length == 0 ? "" : $" · {pr.Faction}{(pr.Enemy ? " (enemy)" : "")}";
                bool canSendPrisoner = town.SisterTowns.Count > 0;
                float prBtnsW = canSendPrisoner ? 298f : 206f;
                string xferNote = pr.TransferTo.Length > 0 ? FiefdomText.T($" · Transfer: {pr.TransferTo}") : "";
                string prFull = $"{pr.Name}{factionPlain} · {SentenceText(pr, town)}{xferNote}";
                string prFit = FitText(prFull, rowW - prBtnsW - 4f, 0.90f);
                int prDot = prFit.IndexOf(" · ", StringComparison.Ordinal);
                string prStyled = prDot >= 0
                    ? $"{HexBright}{Esc(prFit[..prDot])} {HexDim}{Esc(prFit[(prDot + 1)..])}"
                    : $"{HexBright}{Esc(prFit)}";
                row.Children.Add(new UiNode(keys.Node($"res-prisoner-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-prBtnsW, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = prStyled, Tooltip = prFit != prFull ? Esc(prFull) : "",
                });
                if (canSendPrisoner)
                {
                    bool inTransit = pr.TransferTo.StartsWith("In transit", StringComparison.Ordinal);
                    row.Children.Add(new UiNode(keys.Node($"res-prisoner-xfer-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(86f, 20f, Right: 202f, Top: 3f), Style = pr.TransferTo.Length > 0 ? keys.SmallChosen : keys.Small,
                        Text = inTransit ? "In transit" : (pr.TransferTo.Length > 0 ? "Queued v" : "Transfer v"),
                        Tooltip = inTransit ? Esc(pr.TransferTo) : "Send this prisoner to a sister Fiefdom town via escorted prisoner convoy",
                        Action = inTransit ? "" : keys.Do, Argument = inTransit ? "" : $"dd:transfer-prisoner:{i}",
                    });
                }
                row.Children.Add(new UiNode(keys.Node($"res-sentence-{i}"), UiNodeKind.Button)
                {
                    Placement = P(126f, 20f, Right: 70f, Top: 3f), Style = pr.ByPlayer ? keys.SmallChosen : keys.Small,
                    Text = SentenceButton(pr) + " v",
                    Action = keys.Do, Argument = $"dd:prisoner-sentence:{i}",
                });
                row.Children.Add(new UiNode(keys.Node($"res-let-go-{i}"), UiNodeKind.Button)
                {
                    Placement = P(62f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Let go", Action = keys.Do, Argument = $"let-go:{IdText(pr.Id)}",
                });
                scroll.Children.Add(row);
            }
        }
        else if (s_resSubTab == 5)
        {
            string lq = s_resSearch.Trim();
            for (int i = 0; i < town.Crimes.Count; i++)
            {
                var cr = town.Crimes[i];
                if (lq.Length > 0
                    && !cr.CulpritName.Contains(lq, StringComparison.OrdinalIgnoreCase)
                    && !cr.Offense.Contains(lq, StringComparison.OrdinalIgnoreCase)
                    && !cr.Witness.Contains(lq, StringComparison.OrdinalIgnoreCase))
                    continue;
                var row = new UiNode(keys.Node($"res-crime-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string crFull = FiefdomText.T($"{cr.CulpritName} · {cr.Offense} (by {cr.Witness}; {cr.SentenceStatus})");
                string crFit = FitText(crFull, rowW - 284f, 0.90f);
                int crDot = crFit.IndexOf(" · ", StringComparison.Ordinal);
                string crStyled = crDot >= 0
                    ? $"{HexBright}{Esc(crFit[..crDot])} {HexBad}{Esc(crFit[(crDot + 1)..])}"
                    : $"{HexBright}{Esc(crFit)}";
                row.Children.Add(new UiNode(keys.Node($"res-crime-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-286f, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = crStyled, Tooltip = crFit != crFull ? crFull : "",
                });
                if (cr.Caged)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-rel-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(60f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Release",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Release}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-keep-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 102f, Top: 3f), Style = cr.Indefinite ? keys.SmallChosen : keys.Small, Text = "Keep",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.KeepCaged}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-enslave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 4f, Top: 3f), Style = keys.Danger, Text = "Slave",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Enslave}",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-strip-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Strip",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.StripPost}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-cage-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(50f, 20f, Right: 104f, Top: 3f), Style = keys.Small, Text = "Cage",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Arrest}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(48f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-drop-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(44f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Drop",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Dismiss}",
                    });
                }
                scroll.Children.Add(row);
            }
        }
        else
        {
            if (town.Slaves.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noslaves"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No enslaved workers in town.",
                });
            }
            else
            {
                string slq = s_resSearch.Trim();
                for (int i = 0; i < town.Slaves.Count; i++)
                {
                    var s = town.Slaves[i];
                    if (slq.Length > 0
                        && !s.Name.Contains(slq, StringComparison.OrdinalIgnoreCase)
                        && !s.Status.Contains(slq, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var row = new UiNode(keys.Node($"res-slave-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    bool canSendSlave = town.SisterTowns.Count > 0;
                    float slBtnsW = canSendSlave ? 174f : 84f;
                    string slXfer = s.TransferTo.Length > 0 ? FiefdomText.T($" · Transfer: {s.TransferTo}") : "";
                    string slFull = $"{s.Name} · {s.Status}{slXfer}";
                    string slFit = FitText(slFull, rowW - slBtnsW - 4f, 0.90f);
                    int slDot = slFit.IndexOf(" · ", StringComparison.Ordinal);
                    string slStyled = slDot >= 0
                        ? $"{HexBright}{Esc(slFit[..slDot])} {HexDim}{Esc(slFit[(slDot + 1)..])}"
                        : $"{HexBright}{Esc(slFit)}";
                    row.Children.Add(new UiNode(keys.Node($"res-slave-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-slBtnsW, 1f), 24f, 8f, 1f), Style = keys.Text,
                        Text = slStyled, Tooltip = slFit != slFull ? slFull : "",
                    });
                    if (canSendSlave)
                    {
                        bool inTransit = s.TransferTo.StartsWith("In transit", StringComparison.Ordinal);
                        row.Children.Add(new UiNode(keys.Node($"res-slave-xfer-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(86f, 20f, Right: 76f, Top: 3f), Style = s.TransferTo.Length > 0 ? keys.SmallChosen : keys.Small,
                            Text = inTransit ? "In transit" : (s.TransferTo.Length > 0 ? "Queued v" : "Transfer v"),
                            Tooltip = inTransit ? Esc(s.TransferTo) : "March this enslaved worker to a sister Fiefdom town under guard escort",
                            Action = inTransit ? "" : keys.Do, Argument = inTransit ? "" : $"dd:transfer-slave:{i}",
                        });
                    }
                    row.Children.Add(new UiNode(keys.Node($"res-free-slave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(68f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Free", Action = keys.Do, Argument = $"free-slave:{IdText(s.Id)}",
                    });
                    scroll.Children.Add(row);
                }
            }
        }

        card.Children.Add(scroll);
        parent.Children.Add(card);
    }

    #endregion

    #region Citizen Stats & Cash Sheet

    static readonly string[] StatColumnTitles =
    [
        "ATTRIBUTES & ATHLETIC",
        "MELEE & WEAPONS",
        "RANGED & STEALTH",
        "MEDICAL, SCIENCE & TRADES",
    ];

    static void BuildCitizenStatsSheet(UiNode parent, float w, float cardY, float cardH, Keys keys, TownView town, int index)
    {
        var p = town.People[index];
        var sheet = new UiNode(keys.Node("res-stats-sheet"))
        {
            Placement = P(w, cardH, 0f, cardY), Style = keys.Card,
        };

        // Top header bar with Prev / Next / Back controls
        var head = new UiNode(keys.Node("res-stats-head"))
        {
            Placement = P(w - 8f, 34f, 4f, 4f), Style = keys.HeaderBar,
        };
        const float backW = 112f, navW = 54f;
        float navRight = 6f;
        head.Children.Add(new UiNode(keys.Node("res-stats-close"), UiNodeKind.Button)
        {
            Placement = P(backW, 24f, Right: navRight, Top: 5f), Style = keys.SmallChosen, Text = "Back to People",
            Action = keys.Do, Argument = "char-stats-close",
        });
        navRight += backW + 4f;
        head.Children.Add(new UiNode(keys.Node("res-stats-next"), UiNodeKind.Button)
        {
            Placement = P(navW, 24f, Right: navRight, Top: 5f), Style = keys.Small, Text = "Next >",
            Enabled = town.People.Count > 1, Action = keys.Do, Argument = "char-stats-step:1",
        });
        navRight += navW + 4f;
        head.Children.Add(new UiNode(keys.Node("res-stats-prev"), UiNodeKind.Button)
        {
            Placement = P(navW, 24f, Right: navRight, Top: 5f), Style = keys.Small, Text = "< Prev",
            Enabled = town.People.Count > 1, Action = keys.Do, Argument = "char-stats-step:-1",
        });
        navRight += navW + 10f;

        string liveName = p.LastingId != 0
            ? FiefdomSystem.LiveWindowDisplayName(p.LastingId, p.EffectiveRawName, p.Name)
            : p.Name;
        string namePlain = p.RawName.Length > 0 && p.RawName != liveName
            ? $"{liveName} ({p.RawName})"
            : liveName;
        string metaPlain = p.Tag.Length > 0 ? $" · {p.Tag}" : "";
        string countPlain = $"  ({index + 1}/{town.People.Count})";
        float headTextW = Math.Max(120f, w - navRight - 28f);
        string headLinePlain = FitText(namePlain + metaPlain + countPlain, headTextW, 0.90f);
        string postText = p.Post.Length > 0 ? p.Post : "No post";
        string subPlain = postText + (p.Activity.Length > 0 ? $"  ·  {p.Activity}" : "");
        head.Children.Add(new UiNode(keys.Node("res-stats-name"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-navRight - 10f, 1f), 20f, 10f, 2f), Style = keys.CardTitle,
            Text = $"{HexBright}{Esc(headLinePlain)}",
            Tooltip = headLinePlain != namePlain + metaPlain + countPlain ? namePlain + metaPlain : "",
        });
        head.Children.Add(new UiNode(keys.Node("res-stats-sub"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-navRight - 10f, 1f), 14f, 10f, 18f), Style = keys.Note,
            Text = $"{HexInk}{Esc(FitText(subPlain, headTextW, 0.80f))}",
            Tooltip = subPlain,
        });
        sheet.Children.Add(head);

        // Cash / Purse readout bar
        var cashBar = new UiNode(keys.Node("res-stats-cashbar"))
        {
            Placement = P(w - 8f, 26f, 4f, 42f), Style = keys.NoticeBar, Pickable = false,
        };
        string cashAmount = $"c.{FiefdomView.FormatNum(p.CashCats)}";
        cashBar.Children.Add(new UiNode(keys.Node("res-stats-cash-val"), UiNodeKind.Label)
        {
            Placement = P(w - 24f, 22f, 10f, 2f), Style = keys.Text,
            Text = $"{HexBright}{FiefdomText.T("Cash available:")} {(p.CashCats > 0 ? HexGold : HexDim)}{Esc(cashAmount)}   {HexDim}{Esc(p.CashNote)}",
        });
        sheet.Children.Add(cashBar);

        if (p.Stats.Length == 0)
        {
            sheet.Children.Add(new UiNode(keys.Node("res-stats-empty"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 28f, 12f, 82f), Style = keys.Note,
                Text = "Stats are unavailable while this resident's area is unloaded. Move closer or wait for their zone to load.",
            });
            parent.Children.Add(sheet);
            return;
        }

        // Four side-by-side stat columns (fits all 33 stats on screen with zero scrolling, scaling row pitch on compact windows)
        float bodyY = 74f;
        float bodyH = Math.Max(120f, cardH - bodyY - 8f);
        float rowStep = Math.Clamp((bodyH - 28f) / 10f, 14f, 20f);
        float rowH = Math.Max(13f, rowStep - 1f);
        const float colGap = 6f;
        float colW = MathF.Floor((w - 16f - colGap * 3f) / 4f);
        int statCount = Math.Min(p.Stats.Length, CitizenStatFields.All.Length);

        for (int col = 0; col < 4; col++)
        {
            float cx = 8f + col * (colW + colGap);
            var colCard = new UiNode(keys.Node($"res-stat-col-{col}"))
            {
                Placement = P(colW, bodyH, cx, bodyY), Style = keys.RowOdd, Pickable = false,
            };
            var colHead = new UiNode(keys.Node($"res-stat-col-head-{col}"))
            {
                Placement = P(colW - 4f, 21f, 2f, 2f), Style = keys.HeaderBar, Pickable = false,
            };
            colHead.Children.Add(new UiNode(keys.Node($"res-stat-col-title-{col}"), UiNodeKind.Label)
            {
                Placement = P(colW - 14f, 19f, 7f, 1f), Style = keys.CardTitle,
                Text = FitText(FiefdomText.T(StatColumnTitles[col]), colW - 14f, 0.80f),
            });
            colCard.Children.Add(colHead);

            int rowIdx = 0;
            for (int si = 0; si < statCount; si++)
            {
                var entry = CitizenStatFields.All[si];
                if (entry.Column != col) continue;
                short val = p.Stats[si];
                string valHex = val >= 50 ? HexGold : val >= 25 ? HexGood : val <= 0 ? HexBad : HexBright;
                float ry = 26f + rowIdx * rowStep;
                var line = new UiNode(keys.Node($"res-stat-row-{si}"))
                {
                    Placement = P(colW - 8f, rowH, 4f, ry),
                    Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    Pickable = false,
                };
                line.Children.Add(new UiNode(keys.Node($"res-stat-lbl-{si}"), UiNodeKind.Label)
                {
                    Placement = P(colW - 52f, rowH - 1f, 6f, 0f), Style = keys.Text,
                    Text = $"{HexInk}{Esc(FitText(FiefdomText.T(entry.Label), colW - 54f, 0.82f))}",
                });
                line.Children.Add(new UiNode(keys.Node($"res-stat-val-{si}"), UiNodeKind.Label)
                {
                    Placement = P(40f, rowH - 1f, Right: 6f, Top: 0f), Style = keys.RightText,
                    Text = $"{valHex}{val.ToString(CultureInfo.InvariantCulture)}",
                });
                colCard.Children.Add(line);
                rowIdx++;
            }
            sheet.Children.Add(colCard);
        }

        parent.Children.Add(sheet);
    }

    #endregion
}
