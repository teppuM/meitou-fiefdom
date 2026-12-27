using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 1: Work

    static void BuildWorkTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        if (town.Lines.Count == 0)
        {
            var empty = MakeCard(keys, "work-empty", "WORK POSTS", "", 0f, 0f, w, h);
            empty.Children.Add(new UiNode(keys.Node("work-none"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 24f, 12f, 36f), Style = keys.Text, Text = "No work posts yet.",
            });
            empty.Children.Add(new UiNode(keys.Node("work-none-how"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 44f, 12f, 64f), Style = keys.Note,
                Text = "Build benches, farms, wells, mines, turrets or shop counters, or set a building's Lives here to Guards.",
            });
            parent.Children.Add(empty);
            return;
        }

        // Row 1: Toolbar (Search + Clear, All/Open/Assigned, Sort, + New custom job, Put idle to work)
        float x = 0f;
        const float barH = 26f;
        bool hasIdle = town.Unposted.Count > 0;
        bool narrowBar = w < 780f;
        float idleBtnW = hasIdle ? (narrowBar ? 132f : 162f) : 0f;
        float newCustomW = narrowBar ? 106f : 122f;
        float sortW = narrowBar ? 98f : 122f;
        float rightUsed = newCustomW + (hasIdle ? idleBtnW + 6f : 0f);
        float fixedLeft = 56f + 44f + 2f + 56f + 2f + 74f + 6f + sortW + 14f;
        float maxSearch = Math.Clamp(w - fixedLeft - rightUsed, 64f, 168f);
        float searchW = s_workSearch.Length > 0 ? Math.Max(46f, maxSearch - 24f) : maxSearch;

        parent.Children.Add(new UiNode(keys.Node("work-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(54f, barH, x, 0f), Style = keys.Note, Text = "Search:",
        });
        x += 56f;
        parent.Children.Add(new UiNode(keys.Node("work-search"), UiNodeKind.TextBox)
        {
            Placement = P(searchW, barH, x, 0f), Style = keys.Input, Text = s_workSearch, Action = keys.TextAction, Argument = "search:work", MaxLength = 40,
        });
        x += searchW + 3f;
        if (s_workSearch.Length > 0)
        {
            parent.Children.Add(new UiNode(keys.Node("work-search-clr"), UiNodeKind.Button)
            {
                Placement = P(21f, barH, x, 0f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:work",
            });
            x += 24f;
        }
        x += 4f;

        (string Id, string Label, int Val, float W)[] filters =
        [
            ("work-all", "All", 0, ButtonW("All", 44f)),
            ("work-open", "Open", 1, ButtonW("Open", 56f)),
            ("work-assigned", "Assigned", 2, ButtonW("Assigned", 74f)),
        ];
        foreach (var f in filters)
        {
            parent.Children.Add(new UiNode(keys.Node(f.Id), UiNodeKind.Button)
            {
                Placement = P(f.W, barH, x, 0f), Style = s_workFilter == f.Val ? keys.SmallChosen : keys.Small,
                Text = f.Label, Action = keys.Do, Argument = $"work-filter:{f.Val}",
            });
            x += f.W + 2f;
        }
        x += 4f;

        string sortText = FitText(WorkSortLabels[s_workSort], sortW - 10f, SmallButtonScale);
        parent.Children.Add(new UiNode(keys.Node("work-sort"), UiNodeKind.Button)
        {
            Placement = P(sortW, barH, x, 0f), Style = keys.Small, Text = sortText,
            Tooltip = sortText != WorkSortLabels[s_workSort] ? WorkSortLabels[s_workSort] : "",
            Action = keys.Do, Argument = "work-sort",
        });

        string newCustomText = narrowBar ? "+ Custom job" : "+ New custom job";
        parent.Children.Add(new UiNode(keys.Node("work-new-custom"), UiNodeKind.Button)
        {
            Placement = P(newCustomW, barH, Right: hasIdle ? idleBtnW + 6f : 0f, Top: 0f),
            Style = s_creatingCustomJob ? keys.SmallChosen : keys.Small,
            Text = newCustomText, Tooltip = "Create a new custom town job", Action = keys.Do, Argument = "cj-open-new",
        });

        if (hasIdle)
        {
            string idleLabel = FiefdomText.T($"Put {town.Unposted.Count} idle to work");
            string fitIdle = FitText(idleLabel, idleBtnW - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node("work-idle"), UiNodeKind.Button)
            {
                Placement = P(idleBtnW, barH, Right: 0f, Top: 0f), Style = keys.SmallChosen,
                Text = fitIdle, Tooltip = fitIdle != idleLabel ? idleLabel : "", Action = keys.Do, Argument = "work-idle",
            });
        }

        // Row 2: Category pills with counts (scaled cleanly to stay within w) plus hidden-jobs toggle when any are hidden
        int hiddenCount = 0;
        int[] catCounts = new int[WorkCategoryNames.Length];
        foreach (var line in town.Lines)
        {
            if (line.Hidden) hiddenCount++;
            if (!s_showHiddenWork && line.Hidden) continue;
            catCounts[0]++;
            catCounts[WorkCategoryOf(line)]++;
        }
        bool showHiddenBtn = hiddenCount > 0 || s_showHiddenWork;
        string hiddenBtnLbl = FiefdomText.T($"Hidden ({hiddenCount})");
        float hiddenBtnW = showHiddenBtn ? Math.Max(78f, ButtonW(hiddenBtnLbl, 82f)) : 0f;
        float catsAvailW = showHiddenBtn ? Math.Max(120f, w - hiddenBtnW - 6f) : w;
        if (s_workCat > 0 && catCounts[s_workCat] == 0) s_workCat = 0;
        var shownCats = new List<(int Idx, string Cap, float RawW)>(WorkCategoryNames.Length);
        float totalCatW = 0f;
        for (int c = 0; c < WorkCategoryNames.Length; c++)
        {
            if (c > 0 && catCounts[c] == 0) continue;
            string cap = $"{FiefdomText.T(WorkCategoryNames[c])} ({catCounts[c]})";
            float cw = Math.Max(60f, ColumnsOf(cap) * 7.2f + 16f);
            shownCats.Add((c, cap, cw));
            totalCatW += cw + 4f;
        }
        float catScale = totalCatW - 4f > catsAvailW && totalCatW > 4f
            ? (catsAvailW - 4f * (shownCats.Count - 1)) / Math.Max(1f, totalCatW - 4f * shownCats.Count) : 1f;
        float cx = 0f;
        const float catY = 30f, catH = 22f;
        foreach (var (c, cap, rawW) in shownCats)
        {
            float cw = MathF.Floor(rawW * catScale);
            string fitCap = FitText(cap, cw - 10f, SmallButtonScale);
            parent.Children.Add(new UiNode(keys.Node($"work-cat-{c}"), UiNodeKind.Button)
            {
                Placement = P(cw, catH, cx, catY), Style = s_workCat == c ? keys.SmallChosen : keys.Small,
                Text = fitCap, Tooltip = fitCap != cap ? cap : "", Action = keys.Do, Argument = $"work-cat:{c}",
            });
            cx += cw + 4f;
        }
        if (showHiddenBtn)
        {
            parent.Children.Add(new UiNode(keys.Node("work-show-hidden"), UiNodeKind.Button)
            {
                Placement = P(hiddenBtnW, catH, Right: 0f, Top: catY),
                Style = s_showHiddenWork ? keys.SmallChosen : keys.Small,
                Text = FitText(hiddenBtnLbl, hiddenBtnW - 10f, SmallButtonScale),
                Tooltip = s_showHiddenWork ? "Hide hidden job lines again" : "Show hidden job lines so you can restore them",
                Action = keys.Do, Argument = "work-show-hidden",
            });
        }

        // Filter and sort work lines (retaining their original index in town.Lines for action arguments)
        string q = s_workSearch.Trim();
        var visible = new List<int>(town.Lines.Count);
        for (int i = 0; i < town.Lines.Count; i++)
        {
            var line = town.Lines[i];
            if (!s_showHiddenWork && line.Hidden) continue;
            if (s_workCat > 0 && WorkCategoryOf(line) != s_workCat) continue;
            bool lineUnlimited = (!line.Limited && line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard)
                || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
            if (s_workFilter == 1 && !lineUnlimited && line.Holders.Count >= line.Capacity) continue;
            if (s_workFilter == 2 && line.Holders.Count == 0) continue;
            if (q.Length > 0
                && !line.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !line.Where.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !WorkCategoryNames[WorkCategoryOf(line)].Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            visible.Add(i);
        }

        if (s_workSort == 0)
        {
            visible.Sort((a, b) =>
            {
                int cmp = WorkCategoryOf(town.Lines[a]).CompareTo(WorkCategoryOf(town.Lines[b]));
                if (cmp != 0) return cmp;
                cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else if (s_workSort == 1)
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
            });
        }

        // Ensure a valid selected line from the visible list for the right-hand inspector
        WorkLine? selected = s_line is { } selKey ? town.Lines.FirstOrDefault(l => l.Key == selKey) : null;
        if ((selected is null || (visible.Count > 0 && !visible.Any(vi => town.Lines[vi].Key == selected.Key))) && visible.Count > 0)
        {
            selected = town.Lines[visible[0]];
            s_line = selected.Key;
        }

        // Split panes: left scrollable list (57%), right scrollable inspector (43%)
        const float splitY = catY + catH + 8f, splitGap = 10f;
        float splitH = Math.Max(120f, h - splitY);
        float leftW = MathF.Floor((w - splitGap) * 0.57f);
        float rightW = w - splitGap - leftW;

        var leftCard = new UiNode(keys.Node("work-left")) { Placement = P(leftW, splitH, 0f, splitY), Style = keys.Card };
        var colHead = new UiNode(keys.Node("work-col-head")) { Placement = P(leftW - 4f, 22f, 2f, 2f), Style = keys.HeaderBar, Pickable = false };
        colHead.Children.Add(new UiNode(keys.Node("work-ch-name"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-182f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "WORKSTATION & LOCATION",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-hours"), UiNodeKind.Label)
        {
            Placement = P(78f, 20f, Right: 96f, Top: 1f), Style = keys.CardTitle, Text = "SHIFT",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-staff"), UiNodeKind.Label)
        {
            Placement = P(82f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}STAFF"),
        });
        leftCard.Children.Add(colHead);

        var leftScroll = new UiNode(keys.Node("work-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 4f, splitH - 28f, 2f, 26f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(30f),
        };

        if (visible.Count == 0)
        {
            leftScroll.Children.Add(new UiNode(keys.Node("work-none-match"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 28f), Style = keys.Note, Text = "  No workstations match the current filter.",
            });
        }
        else
        {
            int lastCat = -1;
            int rowIdx = 0;
            foreach (int i in visible)
            {
                var line = town.Lines[i];
                int cat = WorkCategoryOf(line);
                if (s_workSort == 0 && s_workCat == 0 && cat != lastCat)
                {
                    lastCat = cat;
                    leftScroll.Children.Add(new UiNode(keys.Node($"work-gh-{cat}"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = keys.GroupHead, Text = FiefdomText.T(WorkCategoryNames[cat]).ToUpperInvariant(),
                    });
                }

                bool isSel = selected is not null && selected.Key == line.Key;
                var row = new UiNode(keys.Node($"work-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 28f),
                    Style = isSel ? keys.RowSelected : (rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd),
                };
                if (isSel)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-sel-bar-{i}"))
                    {
                        Placement = P(3f, 28f, 0f, 0f), Style = keys.GoldAccent, Pickable = false,
                    });
                }

                string shortWhere = FiefdomText.T(line.Where.StartsWith("in the ", StringComparison.OrdinalIgnoreCase) ? line.Where[7..] : line.Where);
                string wagePlain = line.CustomWage is { } cw ? FiefdomText.T($" ({cw}c)") : "";
                string sexPlain = line.SexRule switch { WorkSexRule.MenOnly => " · " + FiefdomText.T("men"), WorkSexRule.WomenOnly => " · " + FiefdomText.T("women"), _ => "" };
                int lineAway = 0, lineEnslaved = 0;
                foreach (var hh in line.Holders)
                {
                    if (hh.Status == ResidentStatus.Normal) continue;
                    lineAway++;
                    if (hh.Status == ResidentStatus.Enslaved) lineEnslaved++;
                }
                string awayTag = lineAway > 0
                    ? (lineEnslaved == lineAway ? FiefdomText.T($" · {lineAway} ENSLAVED") : FiefdomText.T($" · {lineAway} MISSING"))
                    : "";
                string hiddenTag = line.Hidden ? " · " + FiefdomText.T("hidden") : "";
                string fullRowPlain = $"{FiefdomText.T(line.Name)} · {shortWhere}{wagePlain}{sexPlain}{hiddenTag}{awayTag}";
                float rowLabelW = Math.Max(80f, leftW - 206f);
                string fitRowPlain = FitText(fullRowPlain, rowLabelW, 0.90f);
                string labelText;
                int awayIdx = awayTag.Length > 0 ? fitRowPlain.IndexOf(awayTag, StringComparison.Ordinal) : -1;
                string headPart = awayIdx >= 0 ? fitRowPlain[..awayIdx] : fitRowPlain;
                int dotIdx = headPart.IndexOf(" · ", StringComparison.Ordinal);
                if (dotIdx >= 0)
                    labelText = $"{(isSel ? HexGold : HexBright)}{Esc(headPart[..dotIdx])} {HexDim}{Esc(headPart[(dotIdx + 1)..])}";
                else
                    labelText = $"{(isSel ? HexGold : HexBright)}{Esc(headPart)}";
                if (awayIdx >= 0)
                    labelText += $"{HexBad}{Esc(fitRowPlain[awayIdx..])}";
                else if (lineAway > 0)
                    labelText += $" {HexBad}!";
                row.Children.Add(new UiNode(keys.Node($"work-people-{i}"), UiNodeKind.Button)
                {
                    Placement = P(new UiLength(-178f, 1f), 26f, 3f, 1f),
                    Style = isSel ? keys.RowBtnSelected : keys.RowBtn,
                    Text = labelText,
                    Tooltip = lineAway > 0 ? FiefdomText.T($"{fullRowPlain} (job slot reserved; open to Take off)") : (fitRowPlain != fullRowPlain ? fullRowPlain : ""),
                    Action = keys.Do,
                    Argument = $"people:{i}",
                });

                // Shift cell (keeps work-hours-{i} ID for test harness)
                bool fixedHours = line.Kind is PostKind.Runner or PostKind.Jailor or PostKind.Trader or PostKind.CaravanGuard or PostKind.BeastHandler or PostKind.AnimalRole or PostKind.AnimalOffer or PostKind.RoadGuard;
                if (fixedHours)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(78f, 22f, Right: 92f, Top: 3f), Style = keys.Note, Text = line.Kind == PostKind.RoadGuard ? "As patrol" : "All day",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(78f, 22f, Right: 92f, Top: 3f), Style = line.Hours != Hours.DayAndNight ? keys.SmallChosen : keys.Small,
                        Text = HoursShort(line.Hours), Action = keys.Do, Argument = $"hours:{i}",
                    });
                }

                // Minus, Count, Plus stepper (keeps work-minus-{i} / work-plus-{i} IDs)
                row.Children.Add(new UiNode(keys.Node($"work-minus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 66f, Top: 3f), Style = keys.Small, Text = "-", Action = keys.Do, Argument = $"minus:{i}",
                    Enabled = line.Holders.Count > 0,
                });

                bool unlimited = (!line.Limited && line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard)
                    || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
                string countHex = line.Holders.Count == 0 ? HexDim : (!unlimited && line.Holders.Count >= line.Capacity ? HexGood : HexGold);
                string countText = unlimited ? $"{countHex}{line.Holders.Count}"
                    : line.Limited && line.Places == 0 && line.Holders.Count == 0 ? FiefdomText.T($"{HexDim}off")
                    : $"{countHex}{line.Holders.Count}/{line.Capacity}";
                row.Children.Add(new UiNode(keys.Node($"work-n-{i}"), UiNodeKind.Label)
                {
                    Placement = P(38f, 22f, Right: 26f, Top: 3f), Style = keys.CenterText, Text = countText,
                });

                bool canAdd = unlimited || line.Holders.Count < line.Capacity;
                row.Children.Add(new UiNode(keys.Node($"work-plus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 2f, Top: 3f), Style = keys.Small, Text = "+", Action = keys.Do, Argument = $"plus:{i}",
                    Enabled = canAdd,
                });

                leftScroll.Children.Add(row);
                rowIdx++;
            }
        }

        leftCard.Children.Add(leftScroll);
        parent.Children.Add(leftCard);

        // Right pane: Inspector for selected work line
        float inspW = Math.Max(180f, rightW - 38f);
        var rightCard = new UiNode(keys.Node("work-right")) { Placement = P(rightW, splitH, leftW + splitGap, splitY), Style = keys.Card };
        var detailScroll = new UiNode(keys.Node("work-detail-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 8f, splitH - 8f, 4f, 4f), Flow = UiFlow.Column, Gap = Px(5f), Padding = Px(4f), ScrollBar = true, ScrollStep = Px(26f),
        };
        if (s_creatingCustomJob)
            BuildNewCustomJobPanel(detailScroll, keys, town, inspW);
        else if (selected is not null)
            BuildWorkInspector(detailScroll, keys, town, selected, inspW);
        else
            detailScroll.Children.Add(new UiNode(keys.Node("work-det-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note, Text = "Select a workstation on the left.",
            });
        rightCard.Children.Add(detailScroll);
        parent.Children.Add(rightCard);
    }

    static void BuildNewCustomJobPanel(UiNode into, Keys keys, TownView town, float inspW)
    {
        into.Children.Add(new UiNode(keys.Node("cj-new-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead, Text = FiefdomText.T($"  {HexGold}New Custom Job"),
        });
        AddWrappedLines(into, keys, "cj-new-tip", "Name your job and optionally copy an existing job as a baseline.", inspW - 8f, keys.Note, 0.85f, 17f, "  ");

        var nameRow = new UiNode(keys.Node("cj-new-name-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, 4f, 2f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-box"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-66f, 1f), 22f, 62f, 2f), Style = keys.Input,
            Text = s_newCustomName, Action = keys.TextAction, Argument = "cj-new-name:0", MaxLength = 36,
        });
        into.Children.Add(nameRow);

        var actRow = new UiNode(keys.Node("cj-new-act-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        actRow.Children.Add(new UiNode(keys.Node("cj-create-btn"), UiNodeKind.Button)
        {
            Placement = P(136f, 22f, 4f, 2f), Style = keys.SmallChosen,
            Text = "Create custom job", Action = keys.Do, Argument = "cj-create",
        });
        actRow.Children.Add(new UiNode(keys.Node("cj-cancel-btn"), UiNodeKind.Button)
        {
            Placement = P(70f, 22f, 146f, 2f), Style = keys.Small,
            Text = "Cancel", Action = keys.Do, Argument = "cj-open-new",
        });
        into.Children.Add(actRow);

        string curBaseLabel = town.CustomJobBaselines.FirstOrDefault(b => b.Key == s_newCustomBaseline)?.Label ?? "Blank (no duties)";
        var baseRow = new UiNode(keys.Node("cj-base-dd-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        baseRow.Children.Add(new UiNode(keys.Node("cj-base-hdr"), UiNodeKind.Label)
        {
            Placement = P(66f, 22f, 4f, 2f), Style = keys.Note, Text = "Baseline:",
        });
        baseRow.Children.Add(new UiNode(keys.Node("cj-base-dd"), UiNodeKind.Button)
        {
            Placement = P(new UiLength(-74f, 1f), 22f, 70f, 2f), Style = s_newCustomBaseline.Length > 0 ? keys.SmallChosen : keys.Small,
            Text = Esc(FitText(curBaseLabel + " v", inspW - 86f, SmallButtonScale)),
            Tooltip = Esc(curBaseLabel), Action = keys.Do, Argument = "dd:cj-baseline",
        });
        into.Children.Add(baseRow);

        var presets = CustomJobPresets.LoadAll();
        var presetRow = new UiNode(keys.Node("cj-preset-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        float halfP = MathF.Floor((inspW - 14f) * 0.5f);
        presetRow.Children.Add(new UiNode(keys.Node("cj-load-preset-btn"), UiNodeKind.Button)
        {
            Placement = P(halfP, 22f, 4f, 2f), Style = presets.Count > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText(FiefdomText.T($"Load preset ({presets.Count}) v"), halfP - 8f, SmallButtonScale),
            Enabled = presets.Count > 0, Action = keys.Do, Argument = "dd:cj-load-preset",
        });
        presetRow.Children.Add(new UiNode(keys.Node("cj-del-preset-btn"), UiNodeKind.Button)
        {
            Placement = P(halfP, 22f, 8f + halfP, 2f), Style = keys.Small,
            Text = FitText("Delete preset v", halfP - 8f, SmallButtonScale),
            Enabled = presets.Count > 0, Action = keys.Do, Argument = "dd:cj-delete-preset",
        });
        into.Children.Add(presetRow);
    }

    static void BuildCustomJobEditor(UiNode into, Keys keys, TownView town, CustomJobView cj, float inspW)
    {
        var nameRow = new UiNode(keys.Node("cj-edit-name-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-edit-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(46f, 22f, 0f, 1f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node($"cj-edit-name-box-{cj.Id}"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 48f, 1f), Style = keys.Input,
            Text = cj.Name, Action = keys.TextAction, Argument = $"cj-rename:{cj.Id}", MaxLength = 36,
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-delete-btn"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
            Text = "Delete", Action = keys.Do, Argument = "cj-delete",
        });
        into.Children.Add(nameRow);

        string capText = cj.Capacity == 0 ? "Limit: None" : FiefdomText.T($"Limit: {cj.Capacity}");
        string stewardText = cj.StewardFills ? "Steward: Yes" : "Steward: No";
        if (town.IsCityProperty)
        {
            into.Children.Add(MakeButtonRow(keys, "cj-opt-row", 22f, inspW,
                ("cj-cap-btn", capText, "cj-cap", false),
                ("cj-steward-btn", stewardText, "cj-steward", cj.StewardFills)));
        }
        else
        {
            string guardText = cj.EffectiveGuardClass && !cj.GuardClass ? "Guard: Duty"
                : cj.GuardClass ? "Guard: Yes" : "Guard: No";
            into.Children.Add(MakeButtonRow(keys, "cj-opt-row", 22f, inspW,
                ("cj-cap-btn", capText, "cj-cap", false),
                ("cj-guard-btn", guardText, "cj-guard", cj.EffectiveGuardClass),
                ("cj-steward-btn", stewardText, "cj-steward", cj.StewardFills)));
        }

        AddWrappedLines(into, keys, "cj-wage-note",
            FiefdomText.T($"Wage: {FiefdomView.FormatNum(cj.DailyWageEstimate)} cats/day (automatic from role and shift)"), inspW, keys.Note, 0.85f, 17f);

        var dutyHdr = new UiNode(keys.Node("cj-duty-hdr")) { Placement = P(UiLength.Fill, 22f), Pickable = false };
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-duty-hdr-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-196f, 1f), 20f, 0f, 1f), Style = keys.Text,
            Text = $"{HexGold}{FitText("Duties (priority order):", inspW - 198f, 0.90f)}",
        });
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-save-preset-btn"), UiNodeKind.Button)
        {
            Placement = P(92f, 20f, Right: 100f, Top: 1f), Style = keys.Small,
            Text = "Save preset", Tooltip = "Save this custom job's town-wide duties as a cross-save preset.",
            Action = keys.Do, Argument = "cj-save-preset",
        });
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-add-duty-btn"), UiNodeKind.Button)
        {
            Placement = P(96f, 20f, Right: 0f, Top: 1f), Style = keys.SmallChosen,
            Text = "+ Add duty v", Action = keys.Do, Argument = "dd:cj-add-duty",
        });
        into.Children.Add(dutyHdr);
        if (s_presetFeedback.Length > 0)
            AddWrappedLines(into, keys, "cj-preset-fb", s_presetFeedback, inspW, keys.Note, 0.85f, 17f);

        if (cj.Duties.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("cj-duty-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  No duties yet. Press + Add duty.",
            });
        }
        else
        {
            float dutyLabelW = Math.Max(80f, inspW - 96f);
            for (int i = 0; i < cj.Duties.Count; i++)
            {
                var d = cj.Duties[i];
                var drow = new UiNode(keys.Node($"cj-duty-{i}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string numPrefix = $"{i + 1}. ";
                string fitDuty = FitText(d.Label, dutyLabelW - numPrefix.Length * 7f, 0.90f);
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-lbl-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-86f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    Text = $"{HexGold}{i + 1}.{HexBright} {Esc(fitDuty)}",
                    Tooltip = fitDuty != d.Label ? d.Label : "",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-up-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 58f, Top: 2f), Style = keys.Small, Text = "^",
                    Enabled = i > 0, Action = keys.Do, Argument = $"cj-up:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-dn-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 30f, Top: 2f), Style = keys.Small, Text = "v",
                    Enabled = i < cj.Duties.Count - 1, Action = keys.Do, Argument = $"cj-down:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-rm-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 2f, Top: 2f), Style = keys.Small, Text = "x",
                    Action = keys.Do, Argument = $"cj-rem-duty:{i}",
                });
                into.Children.Add(drow);
            }
        }
    }

    static void BuildWorkInspector(UiNode into, Keys keys, TownView town, WorkLine line, float inspW)
    {
        bool unlimited = (!line.Limited && line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard)
            || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
        bool isAnimal = line.Kind is PostKind.AnimalRole or PostKind.AnimalOffer;
        bool isGuard = line.Kind is PostKind.Guard or PostKind.GateGuard;

        // Inspector header row
        var head = new UiNode(keys.Node("insp-head")) { Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead };
        string fullHeadPlain = $"{FiefdomText.T(line.Name)} · {FiefdomText.T(line.Where)}";
        float hideBtnW = line.Hidden ? 80f : 76f;
        string fitHeadPlain = FitText(fullHeadPlain, Math.Max(40f, inspW - 92f - hideBtnW - 6f), 0.90f);
        int headDot = fitHeadPlain.IndexOf(" · ", StringComparison.Ordinal);
        string headText = headDot >= 0
            ? $"{HexBright}{Esc(fitHeadPlain[..headDot])} {HexDim}{Esc(fitHeadPlain[(headDot + 1)..])}"
            : $"{HexBright}{Esc(fitHeadPlain)}";
        head.Children.Add(new UiNode(keys.Node("insp-title"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-84f - hideBtnW - 6f, 1f), 24f, 4f, 1f), Style = keys.Text,
            Text = headText, Tooltip = fitHeadPlain != fullHeadPlain ? fullHeadPlain : "",
        });
        head.Children.Add(new UiNode(keys.Node("insp-cap"), UiNodeKind.Label)
        {
            Placement = P(78f, 24f, Right: hideBtnW + 8f, Top: 1f), Style = keys.RightText,
            Text = unlimited ? FiefdomText.T($"{HexGold}{line.Holders.Count} assigned") : $"{HexGold}{line.Holders.Count} / {line.Capacity}",
        });
        head.Children.Add(new UiNode(keys.Node("people-hide-line"), UiNodeKind.Button)
        {
            Placement = P(hideBtnW, 20f, Right: 2f, Top: 3f),
            Style = line.Hidden ? keys.SmallChosen : keys.Small,
            Text = line.Hidden ? "Show job" : "Hide job",
            Tooltip = line.Hidden
                ? "Restore this job line to the Work tab and allow automatic staffing again"
                : "Hide this job line from the Work tab and pause automatic staffing for it",
            Action = keys.Do, Argument = "hide-line",
        });
        into.Children.Add(head);

        // Station-specific controls
        if (isGuard)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
            string dutyHow = line.Kind == PostKind.GateGuard
                ? "Flanks the inside of the gate facing out; sleeps in barracks first, else resident beds."
                : "Patrols buildings on shift; sleeps in barracks first, else resident beds.";
            AddWrappedLines(into, keys, "people-duty-how", dutyHow, inspW, keys.Note, 0.85f, 17f);

            var capRow = new UiNode(keys.Node("insp-cap-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            string fullCapText = FiefdomText.T($"Captain: {town.Captain}");
            string fitCapText = FitText(fullCapText, inspW - 112f, 0.90f);
            capRow.Children.Add(new UiNode(keys.Node("people-captain"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = Esc(fitCapText), Tooltip = fitCapText != fullCapText ? fullCapText : "",
            });
            capRow.Children.Add(new UiNode(keys.Node("people-captain-title-btn"), UiNodeKind.Button)
            {
                Placement = P(104f, 22f, Right: 0f, Top: 1f), Style = s_editCaptainTitle ? keys.SmallChosen : keys.Small,
                Text = s_editCaptainTitle ? "Hide title" : "Captain title", Action = keys.Do, Argument = "toggle-captain-title",
            });
            into.Children.Add(capRow);
            if (s_editCaptainTitle)
                AddCompactTitleEditor(into, keys, "people-captain-title", FiefdomSystem.CaptainTitleKey,
                    town.CaptainRawName.Length > 0 ? town.CaptainRawName : (town.Captain is "none" or "away" ? "Steve" : town.Captain), "Captain title", inspW);
        }
        else if (line.Kind == PostKind.CustomJob && line.CustomJob is { } cj)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            BuildCustomJobEditor(into, keys, town, cj, inspW);
            if (cj.Duties.Any(d => d.Kind == CustomDutyKind.Incinerate))
                AddIncinerateControls(into, keys, town, inspW);
        }
        else if (line.Kind == PostKind.Counter)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
            var tier = FiefdomSystem.ShopTierOf(line.Sells);
            string shopPlain = FiefdomText.T($"Purse: {FiefdomView.FormatNum(line.Purse)}c  |  Stock: {line.StockCount}  |  {tier.Label}");
            if (ColumnsOf(shopPlain) <= CharsFor(inspW, 0.85f))
            {
                into.Children.Add(new UiNode(keys.Node("people-shop-status"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                    Text = FiefdomText.T($"Purse: {HexBright}{FiefdomView.FormatNum(line.Purse)}c  {HexDim}|  Stock: {HexBright}{line.StockCount}  {HexDim}|  {HexGold}{tier.Label}"),
                });
            }
            else
            {
                AddWrappedLines(into, keys, "people-shop-status", shopPlain, inspW, keys.Note, 0.85f, 17f);
            }
            AddGoodsGrid(into, keys, "people-sells", "sells", line.Sells, inspW);
            var surp = new UiNode(keys.Node("insp-surplus")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            string surpFull = FiefdomText.T($"Buy town surplus ({FiefdomSettings.Current.MerchantWholesalePercent}% wholesale)");
            string surpFit = FitText(surpFull, inspW - 74f, 0.90f);
            string surplusTip = FiefdomText.T("When On, this merchant buys extra items from Fiefdom Town stock (after town reserves and Never sell boxes are held back). Unstaffed base game Shop stock containers are separate.");
            surp.Children.Add(new UiNode(keys.Node("insp-surplus-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = surpFit, Tooltip = surpFit != surpFull ? surpFull + "\n" + surplusTip : surplusTip,
            });
            surp.Children.Add(new UiNode(keys.Node("people-buy-surplus"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.BuySurplus ? keys.SmallChosen : keys.Small,
                Text = line.BuySurplus ? "On" : "Off", Tooltip = surplusTip, Action = keys.Do, Argument = "buy-surplus",
            });
            into.Children.Add(surp);
        }
        else if (line.Kind == PostKind.Trader)
        {
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
            string destName = "Nearest friendly town";
            if (!string.IsNullOrEmpty(town.TraderDestination))
                destName = town.TradeTowns.FirstOrDefault(t => t.Id == town.TraderDestination)?.Name ?? "Nearest friendly town";
            var destRow = new UiNode(keys.Node("insp-dest")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            destRow.Children.Add(new UiNode(keys.Node("insp-dest-lbl"), UiNodeKind.Label)
            {
                Placement = P(86f, 22f, 0f, 1f), Style = keys.Text, Text = "Destination:",
            });
            string fitDest = FitText(destName + " v", inspW - 104f, SmallButtonScale);
            destRow.Children.Add(new UiNode(keys.Node("people-trader-dest"), UiNodeKind.Button)
            {
                Placement = P(new UiLength(-90f, 1f), 22f, 90f, 1f), Style = !string.IsNullOrEmpty(town.TraderDestination) ? keys.SmallChosen : keys.Small,
                Text = Esc(fitDest), Tooltip = Esc(destName), Action = keys.Do, Argument = "dd:trader-dest",
            });
            into.Children.Add(destRow);
            into.Children.Add(new UiNode(keys.Node("people-trader-goods"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = "Surplus goods to export:",
            });
            AddGoodsGrid(into, keys, "people-tgoods", "trader-goods", town.TraderGoods, inspW);
            var qRow = new UiNode(keys.Node("insp-trader-qcap")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            float halfQW = MathF.Floor((inspW - 6f) * 0.5f);
            qRow.Children.Add(new UiNode(keys.Node("trader-wep-grade"), UiNodeKind.Button)
            {
                Placement = P(halfQW, 22f, 0f, 1f), Style = town.TraderMaxWeaponGrade < 5 ? keys.SmallChosen : keys.Small,
                Text = FitText(FiefdomText.T($"Max weapon: {FiefdomSystem.GradeBucketLabel(town.TraderMaxWeaponGrade)} v"), halfQW - 8f, SmallButtonScale),
                Tooltip = "Maximum weapon/crossbow quality NPC caravan traders may export from Town Stock",
                Action = keys.Do, Argument = "dd:trader-wep-grade",
            });
            qRow.Children.Add(new UiNode(keys.Node("trader-arm-grade"), UiNodeKind.Button)
            {
                Placement = P(inspW - halfQW - 6f, 22f, halfQW + 6f, 1f), Style = town.TraderMaxArmourGrade < 5 ? keys.SmallChosen : keys.Small,
                Text = FitText(FiefdomText.T($"Max armor: {FiefdomSystem.GradeBucketLabel(town.TraderMaxArmourGrade)} v"), inspW - halfQW - 14f, SmallButtonScale),
                Tooltip = "Maximum armor quality NPC caravan traders may export from Town Stock",
                Action = keys.Do, Argument = "dd:trader-arm-grade",
            });
            into.Children.Add(qRow);
            AddWrappedLines(into, keys, "people-trader-caravans",
                "Each trader leads a caravan of their own. A caravan waits at home until you press Send out; Hold keeps it home once its current run is over.",
                inspW, keys.Note, 0.85f, 17f);
            foreach (var cv in line.Caravans)
            {
                string where = cv.Stage.Length > 0 ? (cv.Approved ? cv.Stage : FiefdomText.T($"{cv.Stage}, then held")) : cv.Approved ? "at home" : "held at home";
                string leader = cv.Leader.Length > 0 ? cv.Leader : "no trader";
                AddWrappedLines(into, keys, $"insp-caravan-{cv.Number}",
                    FiefdomText.T($"Caravan {cv.Number}: {leader}, {CaravanCounts(cv)} · {where}"), inspW, keys.Text, 0.90f, 18f);
                var rrow = new UiNode(keys.Node($"insp-caravan-rrow-{cv.Number}")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                float routeW = cv.IsSupplyRoute ? MathF.Floor((inspW - 6f) * 0.54f) : inspW;
                string routeLbl = FitText(FiefdomText.T($"Route: {cv.DestinationName} v"), routeW - 10f, SmallButtonScale);
                rrow.Children.Add(new UiNode(keys.Node($"insp-caravan-route-{cv.Number}"), UiNodeKind.Button)
                {
                    Placement = P(routeW, 22f, 0f, 1f), Style = cv.Destination.Length > 0 ? keys.SmallChosen : keys.Small,
                    Text = Esc(routeLbl), Tooltip = FiefdomText.T($"Set destination or inter-town supply route for Caravan {cv.Number}"),
                    Action = keys.Do, Argument = $"dd:caravan-route:{cv.Number}",
                });
                if (cv.IsSupplyRoute)
                {
                    float retW = inspW - routeW - 6f;
                    string retText = cv.ReturnGoods == Goods.None ? "Backhaul: None v" : FiefdomText.T($"Backhaul: {FiefdomSystem.GoodsSummary(cv.ReturnGoods)} v");
                    rrow.Children.Add(new UiNode(keys.Node($"insp-caravan-ret-{cv.Number}"), UiNodeKind.Button)
                    {
                        Placement = P(retW, 22f, routeW + 6f, 1f), Style = cv.ReturnGoods != Goods.None ? keys.SmallChosen : keys.Small,
                        Text = Esc(FitText(retText, retW - 10f, SmallButtonScale)), Tooltip = "Choose surplus goods to haul back from the destination town",
                        Action = keys.Do, Argument = $"dd:caravan-return:{cv.Number}",
                    });
                }
                into.Children.Add(rrow);
            }
            AddTraderSalesHistorySection(into, keys, town, inspW);
        }
        else if (line.Kind is PostKind.Machine or PostKind.Turret or PostKind.Offer or PostKind.Custom or PostKind.Cosmetic or PostKind.Furnace)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
            if (line.Kind == PostKind.Furnace) AddIncinerateControls(into, keys, town, inspW);
        }
        else if (line.Kind == PostKind.PatrolLeader)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours, inspW));
            if (line.AllPlaces >= 0) into.Children.Add(MakePlacesRow(keys, line, inspW));
            var defendRow = new UiNode(keys.Node("insp-patrol-defend")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            const string defFull = "Come home to defend the town in a raid";
            string defFit = FitText(defFull, inspW - 74f, 0.90f);
            defendRow.Children.Add(new UiNode(keys.Node("insp-patrol-defend-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = defFit, Tooltip = defFit != defFull ? defFull : "",
            });
            defendRow.Children.Add(new UiNode(keys.Node("people-patrol-defend"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.PatrolsDefend ? keys.SmallChosen : keys.Small,
                Text = line.PatrolsDefend ? "On" : "Off", Action = keys.Do, Argument = "patrol-defend",
            });
            into.Children.Add(defendRow);
            int patrolDayWage = town.Economy.EffectivePatrolWage;
            AddWrappedLines(into, keys, "people-patrol-note",
                FiefdomText.T($"Each leader takes a Road patrol along the road to the town you pick (click a leader's road to change it) and fights what it meets ({patrolDayWage}c/day). A short road is walked back and forth all shift; a long one once a shift, resting at the far end."),
                inspW, keys.Note, 0.85f, 17f);
            foreach (var pt in line.Patrols)
            {
                string leader = pt.Leader.Length > 0 ? pt.Leader : "no leader";
                string guards = pt.Guards == 1 ? "1 road patrol guard" : FiefdomText.T($"{pt.Guards} road patrol guards");
                string regionSuffix = pt.RoadRegion.Length > 0 ? $" ({FiefdomText.T(pt.RoadRegion)})" : "";
                string road = pt.RoadName.Length > 0 ? FiefdomText.T($"road to {pt.RoadName}{regionSuffix}") : "no road";
                AddWrappedLines(into, keys, $"insp-patrol-{pt.Number}",
                    FiefdomText.T($"Road patrol {pt.Number}: {leader}, {guards}, {road} · {pt.Stage}"), inspW, keys.Text, 0.90f, 18f);
            }
        }
        else
        {
            if (line.AllPlaces >= 0 && line.Kind is PostKind.Runner or PostKind.Jailor or PostKind.BeastHandler or PostKind.CaravanGuard or PostKind.RoadGuard)
                into.Children.Add(MakePlacesRow(keys, line, inspW));
            int roleDayWage = town.Economy.EffectiveWorkerWage * 2;
            int roadGuardDayWage = town.Economy.EffectivePatrolWage;
            string roleNote = line.Kind switch
            {
                PostKind.Jailor => FiefdomText.T($"Cages hostiles, feeds prisoners, and attempts recruitment on prisoners marked to recruit ({roleDayWage}c/day)."),
                PostKind.CaravanGuard => FiefdomText.T($"Each walks with their own caravan and rescues its downed ({roleDayWage}c/day). Click a guard's caravan to move them (* = set by hand)."),
                PostKind.BeastHandler => FiefdomText.T($"Feeds, heals, repairs, trains town animals up to skill {FiefdomSettings.Current.BeastTrainingCap}, and butchers fallen wild animals ({roleDayWage}c/day)."),
                PostKind.Runner => FiefdomText.T($"Delivers food, tidies loose items (including near gates), fills workstations, and hauls to storage ({roleDayWage}c/day)."),
                PostKind.RoadGuard => FiefdomText.T($"Each walks the road with their own Road patrol, keeping its hours, and carries its downed home ({roadGuardDayWage}c/day). Click a guard's patrol to move them (* = set by hand)."),
                _ when line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) => "Pack animals wearing a backpack haul extra goods for their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ when line.Key.StartsWith(FiefdomSystem.GuardAnimalLine, StringComparison.Ordinal) => "Guard animals patrol and muster with your town guards.",
                _ when line.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal) => "Caravan guard animals walk and fight alongside their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ => "Town animals assigned to this building's job.",
            };
            AddWrappedLines(into, keys, "insp-role-note", roleNote, inspW, keys.Note, 0.85f, 17f);
            if (line.Kind == PostKind.CaravanGuard || IsCaravanAnimalLine(line))
            {
                string caravanSummary = line.Caravans.Count == 0 ? "No caravans yet: assign a caravan trader."
                    : string.Join("  ", line.Caravans.Select(cv => $"{cv.Number}: {(cv.Leader.Length > 0 ? cv.Leader : "no trader")} ({(line.Kind == PostKind.CaravanGuard ? cv.Guards : line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) ? cv.PackAnimals : cv.GuardAnimals)})"));
                AddWrappedLines(into, keys, "insp-caravan-summary", caravanSummary, inspW, keys.Note, 0.85f, 17f);
                var arrangeRow = new UiNode(keys.Node("insp-caravan-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                arrangeRow.Children.Add(new UiNode(keys.Node("people-caravan-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "caravan-arrange",
                });
                into.Children.Add(arrangeRow);
            }
            if (line.Kind == PostKind.RoadGuard)
            {
                string summary = line.Patrols.Count == 0 ? "No road patrols yet: assign a road patrol leader."
                    : string.Join("  ", line.Patrols.Select(pt => $"{pt.Number}: {(pt.Leader.Length > 0 ? pt.Leader : "no leader")} ({pt.Guards})"));
                AddWrappedLines(into, keys, "insp-patrol-summary", summary, inspW, keys.Note, 0.85f, 17f);
                var arrangeRow = new UiNode(keys.Node("insp-patrol-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                arrangeRow.Children.Add(new UiNode(keys.Node("people-patrol-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "patrol-arrange",
                });
                into.Children.Add(arrangeRow);
            }
        }

        if (!isAnimal)
            into.Children.Add(MakeSexRuleRow(keys, line.SexRule, inspW));

        // Assigned holders section
        into.Children.Add(new UiNode(keys.Node("insp-assigned-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.CardTitle, Text = "ASSIGNED",
        });

        if (line.Holders.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("insp-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "Nobody assigned yet.",
            });
        }
        else
        {
            for (int j = 0; j < line.Holders.Count; j++)
            {
                var h = line.Holders[j];
                bool canSwap = line.Kind is PostKind.Machine or PostKind.Turret or PostKind.Counter or PostKind.Offer or PostKind.Custom or PostKind.Cosmetic or PostKind.Furnace
                    && line.Hours == Hours.TwoShifts;
                bool caravanBtn = line.Kind is PostKind.Trader or PostKind.CaravanGuard or PostKind.PatrolLeader or PostKind.RoadGuard || IsCaravanAnimalLine(line);
                string groupSuffix = line.Kind switch
                {
                    PostKind.Trader when h.Group > 0 => FiefdomText.T($" (Caravan {h.Group})"),
                    PostKind.PatrolLeader when h.Group > 0 => FiefdomText.T($" (Road patrol {h.Group})"),
                    _ => "",
                };
                string shiftPlain = isAnimal ? "" : $" · {Names.Of(h.Shift)}";
                string awayPlain = h.Status switch
                {
                    ResidentStatus.Enslaved => " [ENSLAVED]",
                    ResidentStatus.Captured => " [CAPTURED]",
                    ResidentStatus.Missing => " [MISSING]",
                    _ => "",
                };
                string statusPlain = awayPlain.Length > 0 ? awayPlain : (h.Unpaid ? " (unpaid)" : h.Eating ? " (eating)" : "");
                string fullHolderPlain = $"{h.Name}{groupSuffix}{shiftPlain}{statusPlain}";

                var wrow = new UiNode(keys.Node($"insp-wrow-{j}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = j % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                float btnsW = 68f + (canSwap ? 68f : 0f) + (caravanBtn ? 92f : 0f);
                float nameMaxW = Math.Max(60f, inspW - btnsW - 12f);
                string fitHolderPlain = FitText(fullHolderPlain, nameMaxW, 0.90f);
                string holderText;
                int awayPos = awayPlain.Length > 0 ? fitHolderPlain.IndexOf(awayPlain, StringComparison.Ordinal) : -1;
                string bodyPlain = awayPos >= 0 ? fitHolderPlain[..awayPos] : fitHolderPlain;
                int sep = bodyPlain.IndexOf(" · ", StringComparison.Ordinal);
                if (sep >= 0)
                    holderText = $"{(awayPlain.Length > 0 ? HexBad : HexBright)}{Esc(bodyPlain[..sep])} {HexDim}{Esc(bodyPlain[(sep + 1)..])}";
                else
                    holderText = $"{(awayPlain.Length > 0 ? HexBad : HexBright)}{Esc(bodyPlain)}";
                if (awayPos >= 0)
                    holderText += $"{HexBad}{Esc(fitHolderPlain[awayPos..])}";
                wrow.Children.Add(new UiNode(keys.Node($"people-name-{j}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-btnsW - 8f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    // A trader's or patrol leader's group is shown beside their name here only, so the job title preview keeps the bare name.
                    Text = holderText,
                    Tooltip = awayPlain.Length > 0 ? FiefdomText.T($"{fullHolderPlain} - slot reserved until taken off or evicted") : (fitHolderPlain != fullHolderPlain ? fullHolderPlain : ""),
                });
                float btnRight = 2f;
                string offArg = isAnimal ? $"animal-off:{j}" : isGuard ? $"guard-off:{j}" : $"take-off:{j}";
                wrow.Children.Add(new UiNode(keys.Node($"people-off-{j}"), UiNodeKind.Button)
                {
                    Placement = P(64f, 20f, Right: btnRight, Top: 2f), Style = keys.Small,
                    Text = "Take off", Action = keys.Do, Argument = offArg,
                });
                btnRight += 68f;
                if (canSwap)
                {
                    wrow.Children.Add(new UiNode(keys.Node($"people-swap-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(64f, 20f, Right: btnRight, Top: 2f), Style = keys.Small,
                        Text = h.Shift == Shift.Day ? "To night" : "To day", Action = keys.Do, Argument = $"swap:{j}",
                    });
                    btnRight += 68f;
                }
                if (caravanBtn)
                {
                    string caravanText = line.Kind switch
                    {
                        PostKind.Trader => h.Approved ? "Hold" : "Send out",
                        PostKind.PatrolLeader => line.Patrols.FirstOrDefault(pt => pt.Number == h.Group) is { RoadName.Length: > 0 } led ? led.RoadName : "No road",
                        PostKind.RoadGuard => (h.Group == 0 ? "No patrol" : FiefdomText.T($"Patrol {h.Group}")) + (h.Pinned ? "*" : ""),
                        _ => (h.Group == 0 ? "No caravan" : FiefdomText.T($"Caravan {h.Group}")) + (h.Pinned ? "*" : ""),
                    };
                    string fitCaravan = FitText(caravanText, 78f, SmallButtonScale);
                    wrow.Children.Add(new UiNode(keys.Node($"people-caravan-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(88f, 20f, Right: btnRight, Top: 2f),
                        Style = line.Kind == PostKind.Trader && !h.Approved ? keys.SmallChosen : keys.Small,
                        Text = Esc(fitCaravan), Tooltip = fitCaravan != caravanText ? caravanText : "", Action = keys.Do,
                        Argument = line.Kind switch
                        {
                            PostKind.Trader => $"caravan-approve:{j}",
                            PostKind.PatrolLeader => $"dd:patrol-road:{j}",
                            PostKind.RoadGuard => $"patrol-cycle:{j}",
                            _ => IsCaravanAnimalLine(line) ? $"animal-caravan-cycle:{j}" : $"caravan-cycle:{j}",
                        },
                    });
                }
                into.Children.Add(wrow);
            }
        }

        // Searchable floating dropdown picker for Assign by name / Assign town animal
        if (unlimited || line.Holders.Count < line.Capacity)
        {
            int avail = isAnimal ? town.FreeAnimals.Count : town.Unposted.Count(p => line.SexRule switch
            {
                WorkSexRule.MenOnly => p.TwoSexes && !p.Female,
                WorkSexRule.WomenOnly => p.TwoSexes && p.Female,
                _ => true,
            });
            string pickLabel = isAnimal
                ? FiefdomText.T($"+ Assign town animal ({avail} free) v")
                : line.SexRule != WorkSexRule.Anyone
                    ? FiefdomText.T($"+ Assign by name ({avail} eligible) v")
                    : FiefdomText.T($"+ Assign by name ({avail} idle) v");
            into.Children.Add(new UiNode(keys.Node("people-pick"), UiNodeKind.Button)
            {
                Placement = P(UiLength.Fill, 24f), Style = avail > 0 ? keys.SmallChosen : keys.Small,
                Text = FitText(pickLabel, inspW - 12f, SmallButtonScale),
                Enabled = avail > 0, Action = keys.Do, Argument = "dd:work-assign",
            });
        }
        else if (isGuard)
        {
            AddWrappedLines(into, keys, "people-full", "Every bed is taken: build more beds here for more guards.", inspW, keys.Note, 0.85f, 17f);
        }

        // Uniform section
        string uniKey = line.UniformKey.Length > 0 ? line.UniformKey : (isGuard ? FiefdomSystem.GuardUniformKey : "");
        string uniText = line.UniformKey.Length > 0 ? line.Uniform : (isGuard ? town.Uniform : "");
        if (!isAnimal && uniKey.Length > 0)
            AddCompactUniformRow(into, keys, "people-uniform", "Uniform", uniText, uniKey, inspW);

        // Job title editor
        if (!isAnimal && line.TitleKey.Length > 0)
            AddCompactTitleEditor(into, keys, "people-title-edit", line.TitleKey, line.Holders.Count > 0 ? line.Holders[0].EffectiveRawName : "Bob", "Job title", inspW);
    }

    internal static int PlacesMinusTarget(WorkLine line)
    {
        bool unlimitedDefault = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard;
        int target = !line.Limited && unlimitedDefault
            ? (line.Kind == PostKind.Guard && line.Hours == Hours.TwoShifts
                ? Math.Max(0, (line.Holders.Count - 1) / 2)
                : Math.Max(0, line.Holders.Count > 0 ? line.Holders.Count - 1 : 0))
            : Math.Max(0, line.Places - 1);
        return line.AllPlaces > 0 ? Math.Min(Math.Max(0, line.AllPlaces - 1), target) : 0;
    }

    /// <summary>
    /// The row that lowers how many may work a line on each shift: its count (or Closed / unlimited), then fewer, more and all.
    /// </summary>
    static UiNode MakePlacesRow(Keys keys, WorkLine line, float rowWidthPx)
    {
        bool unlimitedDefault = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard;
        var row = new UiNode(keys.Node("insp-places")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        string text = !line.Limited ? (unlimitedDefault ? FiefdomText.T("Places a shift: unlimited") : FiefdomText.T($"Places a shift: all {line.AllPlaces}"))
            : line.Places == 0 ? FiefdomText.T($"Places a shift: {HexBad}closed{HexDim} (of {line.AllPlaces})")
            : FiefdomText.T($"Places a shift: {HexGold}{line.Places}{HexDim} of {line.AllPlaces}");
        int minusTarget = PlacesMinusTarget(line);
        row.Children.Add(new UiNode(keys.Node("people-places"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-122f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = text,
            Tooltip = "How many are sent to this work on each shift. Lower it to keep people off it; 0 closes it.",
        });
        row.Children.Add(new UiNode(keys.Node("people-places-minus"), UiNodeKind.Button)
        {
            Placement = P(26f, 22f, Right: 92f, Top: 1f), Style = keys.Small, Text = "-", Action = keys.Do,
            Argument = $"set-places:{minusTarget}", Enabled = !line.Limited || line.Places > 0,
        });
        row.Children.Add(new UiNode(keys.Node("people-places-plus"), UiNodeKind.Button)
        {
            Placement = P(26f, 22f, Right: 62f, Top: 1f), Style = keys.Small, Text = "+", Action = keys.Do,
            Argument = $"set-places:{line.Places + 1}", Enabled = line.Limited,
        });
        row.Children.Add(new UiNode(keys.Node("people-places-all"), UiNodeKind.Button)
        {
            Placement = P(58f, 22f, Right: 0f, Top: 1f), Style = line.Limited ? keys.Small : keys.SmallChosen, Text = "All", Action = keys.Do,
            Argument = "set-places:all", Enabled = line.Limited,
        });
        return row;
    }

    static UiNode MakeSexRuleRow(Keys keys, WorkSexRule current, float rowWidthPx)
    {
        var row = new UiNode(keys.Node("insp-sex-rule")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row.Children.Add(new UiNode(keys.Node("people-sex-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-250f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = "Allowed:",
            Tooltip = "Who can work this job (automatic and manual staffing). Single-sex races match Anyone.",
        });
        (string Id, string Label, WorkSexRule Val, float Right, float W)[] opts =
        [
            ("people-sex-0", "Anyone", WorkSexRule.Anyone, 182f, 64f),
            ("people-sex-1", "Men only", WorkSexRule.MenOnly, 100f, 78f),
            ("people-sex-2", "Women only", WorkSexRule.WomenOnly, 0f, 96f),
        ];
        foreach (var o in opts)
        {
            row.Children.Add(new UiNode(keys.Node(o.Id), UiNodeKind.Button)
            {
                Placement = P(o.W, 22f, Right: o.Right, Top: 1f),
                Style = current == o.Val ? keys.SmallChosen : keys.Small,
                Text = o.Label, Action = keys.Do, Argument = $"set-sex-rule:{(int)o.Val}",
            });
        }
        return row;
    }

    static void AddTraderSalesHistorySection(UiNode into, Keys keys, TownView town, float inspW)
    {
        int total = town.TraderSales.Count;
        var hdr = new UiNode(keys.Node("sales-hdr-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        string toggleLbl = FiefdomText.T($"Sales history ({total}) {(s_salesOpen ? "^" : "v")}");
        float clearW = total > 0 && s_salesOpen ? 92f : 0f;
        hdr.Children.Add(new UiNode(keys.Node("sales-toggle"), UiNodeKind.Button)
        {
            Placement = P(new UiLength(clearW > 0 ? -clearW - 4f : 0f, 1f), 22f, 0f, 1f),
            Style = s_salesOpen ? keys.SmallChosen : keys.Small,
            Text = FitText(toggleLbl, inspW - clearW - 10f, SmallButtonScale),
            Action = keys.Do, Argument = "sales-toggle",
        });
        if (clearW > 0)
        {
            hdr.Children.Add(new UiNode(keys.Node("sales-clear"), UiNodeKind.Button)
            {
                Placement = P(clearW, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                Text = "Clear history", Action = keys.Do, Argument = "sales-clear",
            });
        }
        into.Children.Add(hdr);
        if (!s_salesOpen) return;

        if (total == 0)
        {
            into.Children.Add(new UiNode(keys.Node("sales-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                Text = "No caravan sales recorded yet.",
            });
            return;
        }

        float sClrW = s_salesSearch.Length > 0 ? 24f : 0f;
        var sRow = new UiNode(keys.Node("sales-search-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        sRow.Children.Add(new UiNode(keys.Node("sales-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(52f, 22f, 0f, 1f), Style = keys.Note, Text = "Search:",
        });
        sRow.Children.Add(new UiNode(keys.Node("sales-search"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f - sClrW, 1f), 22f, 54f, 1f), Style = keys.Input,
            Text = s_salesSearch, MaxLength = 40, Action = keys.TextAction, Argument = "search:sales",
        });
        if (sClrW > 0)
        {
            sRow.Children.Add(new UiNode(keys.Node("sales-search-clr"), UiNodeKind.Button)
            {
                Placement = P(21f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                Text = "X", Action = keys.Do, Argument = "clear-search:sales",
            });
        }
        into.Children.Add(sRow);

        string q = s_salesSearch.Trim();
        var scroll = new UiNode(keys.Node("sales-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(UiLength.Fill, 150f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(24f),
        };
        int shown = 0;
        for (int i = town.TraderSales.Count - 1; i >= 0; i--)
        {
            var s = town.TraderSales[i];
            string grade = s.GradeBucket <= 5 ? $" ({FiefdomText.T(FiefdomSystem.GradeBucketLabel(s.GradeBucket))})" : "";
            string cvTag = s.CaravanNumber > 0 ? FiefdomText.T($"Caravan {s.CaravanNumber}") : s.TraderName;
            float dispHour = s.Hour >= 23.95f ? 0f : Math.Clamp(s.Hour, 0f, 23.9f);
            int dispDay = s.Hour >= 23.95f ? s.Day + 1 : s.Day;
            string lineText = FiefdomText.T($"{s.Quantity}x {s.ItemName}{grade} · {FiefdomView.FormatNum(s.CatsEarned)}c");
            string subText = FiefdomText.T($"{cvTag} · {s.ShopName}, {s.DestinationName} · D{dispDay} {dispHour:0.0}h");
            if (q.Length > 0
                && !lineText.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !subText.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !s.TraderName.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            var row = new UiNode(keys.Node($"sales-row-{i}"))
            {
                Placement = P(UiLength.Fill, 34f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node($"sales-t1-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-8f, 1f), 17f, 4f, 1f), Style = keys.Text,
                Text = $"{HexBright}{Esc(FitText(lineText, inspW - 28f, 0.86f))}", Tooltip = lineText,
            });
            row.Children.Add(new UiNode(keys.Node($"sales-t2-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-8f, 1f), 15f, 4f, 18f), Style = keys.Note,
                Text = $"{HexDim}{Esc(FitText(subText, inspW - 28f, 0.78f))}", Tooltip = subText,
            });
            scroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
            scroll.Children.Add(new UiNode(keys.Node("sales-no-match"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 22f), Style = keys.Note, Text = "  No matching sales.",
            });
        into.Children.Add(scroll);
    }

    static void AddIncinerateControls(UiNode into, Keys keys, TownView town, float inspW)
    {
        into.Children.Add(new UiNode(keys.Node("inc-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.CardTitle, Text = "INCINERATOR FILTERS",
        });
        AddWrappedLines(into, keys, "inc-tip",
            "Empties finished Raw Iron first, then burns matching items from disposal boxes or loose ground. Food, kits, ammo, uniforms, and blueprints stay safe.",
            inspW, keys.Note, 0.83f, 16f);
        var cats = town.IncinerateCategories;
        into.Children.Add(MakeButtonRow(keys, "inc-cats", 22f, inspW,
            ("inc-cat-wep", "Weapons", $"inc-cat:{(int)IncinerateCategory.Weapons}", (cats & IncinerateCategory.Weapons) != 0),
            ("inc-cat-arm", "Armor", $"inc-cat:{(int)IncinerateCategory.Armour}", (cats & IncinerateCategory.Armour) != 0),
            ("inc-cat-rob", "Limbs", $"inc-cat:{(int)IncinerateCategory.Robotics}", (cats & IncinerateCategory.Robotics) != 0),
            ("inc-cat-clu", "Clutter", $"inc-cat:{(int)IncinerateCategory.Clutter}", (cats & IncinerateCategory.Clutter) != 0)));

        var gRow = new UiNode(keys.Node("inc-grade-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        gRow.Children.Add(new UiNode(keys.Node("inc-grade-lbl"), UiNodeKind.Label)
        {
            Placement = P(84f, 22f, 0f, 1f), Style = keys.Text, Text = "Max quality:",
        });
        string gLabel = FiefdomSystem.GradeBucketLabel(town.IncinerateMaxGrade);
        gRow.Children.Add(new UiNode(keys.Node("inc-grade-dd"), UiNodeKind.Button)
        {
            Placement = P(new UiLength(-86f, 1f), 22f, 86f, 1f), Style = keys.Small,
            Text = Esc(FitText(gLabel + " v", inspW - 96f, SmallButtonScale)),
            Action = keys.Do, Argument = "dd:incinerate-grade",
        });
        into.Children.Add(gRow);

        int dispCount = town.DisposalBoxes.Count(b => b.IsDisposal);
        string dispLabel = dispCount == 0
            ? "Disposal boxes: none v"
            : FiefdomText.T($"Disposal boxes: {dispCount} selected v");
        into.Children.Add(new UiNode(keys.Node("inc-disposal-dd"), UiNodeKind.Button)
        {
            Placement = P(UiLength.Fill, 22f), Style = dispCount > 0 ? keys.SmallChosen : keys.Small,
            Text = Esc(FitText(dispLabel, inspW - 10f, SmallButtonScale)),
            Tooltip = "Designate containers excluded from normal Town Stock for burning",
            Enabled = town.DisposalBoxes.Count > 0,
            Action = keys.Do, Argument = "dd:disposal-boxes",
        });
    }

    static UiNode MakeShiftRow(Keys keys, Hours current, float rowWidthPx)
    {
        Hours[] all = [Hours.DayAndNight, Hours.Day, Hours.Night, Hours.TwoShifts];
        return MakeButtonRow(keys, "insp-shifts", 22f, rowWidthPx,
            [.. all.Select(h => ($"people-hours-{(int)h}", HoursShort(h), $"set-hours:{(int)h}", current == h))]);
    }

    static void AddGoodsGrid(UiNode into, Keys keys, string idPrefix, string verb, Goods current, float rowWidthPx)
    {
        Goods[] kinds = [Goods.Food, Goods.Medicine, Goods.Drugs, Goods.Weapons, Goods.Armour, Goods.Bags, Goods.Robotics, Goods.Other];
        var row1 = kinds[..4].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        var row2 = kinds[4..].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r1", 22f, rowWidthPx, row1));
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r2", 22f, rowWidthPx, row2));
    }

    static void AddCompactUniformRow(UiNode into, Keys keys, string prefix, string label, string uniformText, string uniformKey, float inspW)
    {
        var row = new UiNode(keys.Node(prefix + "-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        bool has = uniformText.Length > 0;
        float btnW = has ? 148f : 106f;
        string targetTip = s_targetedCharName.Length > 0
            ? FiefdomText.T($"Copy outfit worn by {s_targetedCharName}")
            : "Click or select any character wearing the outfit you want to copy";
        row.Children.Add(new UiNode(keys.Node(prefix), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-btnW - 6f, 1f), 22f, 0f, 1f), Style = keys.Note,
            Text = has ? $"{label}:" : FiefdomText.T($"{label}: none"),
            Tooltip = has ? $"{label}: {uniformText}" : targetTip,
        });
        row.Children.Add(new UiNode(keys.Node(prefix + "-set"), UiNodeKind.Button)
        {
            Placement = P(has ? 92f : 104f, 22f, Right: has ? 52f : 0f, Top: 1f), Style = keys.Small,
            Text = "Use targeted", Tooltip = targetTip, Action = keys.Do, Argument = $"set-uniform:{uniformKey}",
        });
        if (has)
        {
            row.Children.Add(new UiNode(keys.Node(prefix + "-clear"), UiNodeKind.Button)
            {
                Placement = P(48f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{uniformKey}",
            });
        }
        into.Children.Add(row);
        if (has)
            AddWrappedLines(into, keys, prefix + "-items", uniformText, inspW - 6f, keys.Note, 0.85f, 17f, "  ");
    }

    static string TitleNodeTag(string titleKey)
    {
        Span<char> buf = titleKey.Length <= 48 ? stackalloc char[titleKey.Length] : new char[titleKey.Length];
        for (int i = 0; i < titleKey.Length; i++)
        {
            char ch = titleKey[i];
            buf[i] = char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_';
        }
        return new string(buf);
    }

    static int CountTitlePlaces(JobTitlePlaces places)
    {
        int n = 0;
        foreach (var (flag, _, _) in JobTitle.AllPlaces)
            if ((places & flag) != 0) n++;
        return n;
    }

    static void AddCompactTitleEditor(UiNode into, Keys keys, string idPrefix, string titleKey, string sampleName, string heading, float inspW)
    {
        var cur = CurrentTitle(titleKey);
        string tag = $"{idPrefix}-{TitleNodeTag(titleKey)}-{s_titleEditGen}";
        string scope = titleKey.StartsWith(FiefdomSystem.CustomJobLine, StringComparison.Ordinal) ? "this custom job" : "all towns";
        bool placesOpen = s_titlePlacesKey == titleKey;
        int placeCount = CountTitlePlaces(cur.Places);

        var headRow = new UiNode(keys.Node(idPrefix + "-head-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-head"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-138f, 1f), 22f, 0f, 1f), Style = keys.Note,
            Text = FitText(FiefdomText.T($"{heading} ({scope}):"), Math.Max(80f, inspW - 140f), 0.85f),
        });
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-places-btn"), UiNodeKind.Button)
        {
            Placement = P(84f, 22f, Right: 50f, Top: 1f),
            Style = placesOpen || cur.Places != JobTitlePlaces.All ? keys.SmallChosen : keys.Small,
            Text = cur.Places == JobTitlePlaces.All ? "Places" : FiefdomText.T($"Places {placeCount}/7"),
            Tooltip = "Choose which non-dialogue places show this job title",
            Action = keys.Do, Argument = $"title-places-toggle:{titleKey}",
        });
        headRow.Children.Add(new UiNode(keys.Node(idPrefix + "-clear"), UiNodeKind.Button)
        {
            Placement = P(46f, 22f, Right: 0f, Top: 1f), Style = keys.Small, Text = "Clear",
            Tooltip = "Clear this job title and reset dialogue and place options",
            Action = keys.Do, Argument = $"title-clear:{titleKey}",
        });
        into.Children.Add(headRow);

        string shownResult = cur.IsEmpty ? sampleName : cur.Format(sampleName);
        string previewPlain = cur.Places == JobTitlePlaces.None && !cur.IsEmpty
            ? FiefdomText.T($"Shown as: {sampleName} (hidden outside dialogue)")
            : FiefdomText.T($"Shown as: {shownResult}");
        string previewFit = FitText(previewPlain, inspW, 0.90f);
        into.Children.Add(new UiNode(keys.Node(idPrefix + "-preview"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.Text,
            Text = cur.IsEmpty || cur.Places == JobTitlePlaces.None ? $"{HexDim}{Esc(previewFit)}" : $"{HexGold}{Esc(previewFit)}",
            Tooltip = previewFit != previewPlain ? previewPlain : "",
        });

        if (!cur.IsEmpty || cur.Dialogue != JobTitleDialogueMode.Full)
        {
            string dlgResult = cur.IsEmpty ? sampleName : cur.FormatDialogue(sampleName);
            bool dlgPlain = cur.Dialogue == JobTitleDialogueMode.None || string.Equals(dlgResult, sampleName, StringComparison.Ordinal);
            string dlgText = cur.Dialogue == JobTitleDialogueMode.None
                ? FiefdomText.T($"Dialogue: {sampleName} (no title)")
                : cur.IsEmpty && cur.Dialogue == JobTitleDialogueMode.PrefixOnly
                    ? FiefdomText.T($"Dialogue: {sampleName} (prefix only)")
                    : FiefdomText.T($"Dialogue: {dlgResult}");
            string dlgFit = FitText(dlgText, inspW, 0.85f);
            into.Children.Add(new UiNode(keys.Node(idPrefix + "-dlg-preview"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 17f), Style = keys.Note,
                Text = dlgPlain ? $"{HexDim}{Esc(dlgFit)}" : $"{HexInk}{Esc(dlgFit)}",
                Tooltip = dlgFit != dlgText ? dlgText : "",
            });
        }

        string ignoredTip = cur.HasReplace ? "Ignored while Replace is filled" : "";

        var row1 = new UiNode(keys.Node(idPrefix + "-inputs")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row1.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl1"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Prefix:", Tooltip = ignoredTip,
        });
        row1.Children.Add(new UiNode(keys.Node(tag + "-before"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.Before,
            Tooltip = ignoredTip, Action = keys.TextAction, Argument = $"before:{titleKey}", MaxLength = JobTitle.MaxPartLength,
        });
        into.Children.Add(row1);

        var row2 = new UiNode(keys.Node(idPrefix + "-inputs-2")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row2.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl2"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Suffix:", Tooltip = ignoredTip,
        });
        row2.Children.Add(new UiNode(keys.Node(tag + "-after"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.After,
            Tooltip = ignoredTip, Action = keys.TextAction, Argument = $"after:{titleKey}", MaxLength = JobTitle.MaxPartLength,
        });
        into.Children.Add(row2);

        const string replaceTip = "Fully re-titles the character (overrides Prefix and Suffix). Write {$n} where their regular name goes, or omit {$n} to replace their name completely.";
        var row3 = new UiNode(keys.Node(idPrefix + "-inputs-3")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row3.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl3"), UiNodeKind.Label)
        {
            Placement = P(54f, 22f, 0f, 1f), Style = keys.Note, Text = "Replace:", Tooltip = replaceTip,
        });
        row3.Children.Add(new UiNode(keys.Node(tag + "-replace"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-56f, 1f), 22f, 56f, 1f), Style = keys.Input, Text = cur.Replace,
            Tooltip = replaceTip, Action = keys.TextAction, Argument = $"replace:{titleKey}", MaxLength = JobTitle.MaxReplaceLength,
        });
        into.Children.Add(row3);

        var row4 = new UiNode(keys.Node(idPrefix + "-dlg-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row4.Children.Add(new UiNode(keys.Node(idPrefix + "-dlg-lbl"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, 0f, 1f), Style = keys.Note, Text = "Dialogue:",
            Tooltip = "How this job title appears in dialogue, speech bubbles, and spoken names",
        });
        float segW = Math.Max(32f, MathF.Floor((inspW - 72f) / 3f));
        (JobTitleDialogueMode Mode, string Label, string Tip)[] dlgModes =
        [
            (JobTitleDialogueMode.Full, "Full", "Show the full job title in dialogue"),
            (JobTitleDialogueMode.PrefixOnly, "Prefix only", "Show only the prefix (first part) in dialogue, dropping any suffix"),
            (JobTitleDialogueMode.None, "Name only", "Exclude this job title from dialogue, showing only their regular name"),
        ];
        for (int i = 0; i < dlgModes.Length; i++)
        {
            var m = dlgModes[i];
            row4.Children.Add(new UiNode(keys.Node($"{idPrefix}-dlg-{i}"), UiNodeKind.Button)
            {
                Placement = P(segW, 22f, 58f + i * (segW + 2f), 1f),
                Style = cur.Dialogue == m.Mode ? keys.SmallChosen : keys.Small,
                Text = FitText(m.Label, segW - 6f, SmallButtonScale),
                Tooltip = m.Tip,
                Action = keys.Do, Argument = $"title-dlg:{(int)m.Mode}:{titleKey}",
            });
        }
        into.Children.Add(row4);

        if (placesOpen)
        {
            float colW = Math.Max(80f, (inspW - 4f) * 0.5f);
            for (int rowIdx = 0; rowIdx < 4; rowIdx++)
            {
                var pr = new UiNode(keys.Node($"{idPrefix}-pl-row-{rowIdx}")) { Placement = P(UiLength.Fill, 22f), Pickable = false };
                int leftIdx = rowIdx;
                if (leftIdx < JobTitle.AllPlaces.Length)
                {
                    var pl = JobTitle.AllPlaces[leftIdx];
                    bool on = (cur.Places & pl.Flag) != 0;
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-{(int)pl.Flag}"), UiNodeKind.Button)
                    {
                        Placement = P(colW, 20f, 0f, 1f),
                        Style = on ? keys.SmallChosen : keys.Small,
                        Text = FitText(on ? FiefdomText.T($"[X] {pl.Label}") : $"[ ] {pl.Label}", colW - 6f, SmallButtonScale),
                        Tooltip = pl.Description,
                        Action = keys.Do, Argument = $"title-place:{(int)pl.Flag}:{titleKey}",
                    });
                }
                int rightIdx = rowIdx + 4;
                if (rightIdx < JobTitle.AllPlaces.Length)
                {
                    var pl = JobTitle.AllPlaces[rightIdx];
                    bool on = (cur.Places & pl.Flag) != 0;
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-{(int)pl.Flag}"), UiNodeKind.Button)
                    {
                        Placement = P(colW, 20f, colW + 4f, 1f),
                        Style = on ? keys.SmallChosen : keys.Small,
                        Text = FitText(on ? FiefdomText.T($"[X] {pl.Label}") : $"[ ] {pl.Label}", colW - 6f, SmallButtonScale),
                        Tooltip = pl.Description,
                        Action = keys.Do, Argument = $"title-place:{(int)pl.Flag}:{titleKey}",
                    });
                }
                else
                {
                    float halfW = Math.Max(36f, (colW - 2f) * 0.5f);
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-all"), UiNodeKind.Button)
                    {
                        Placement = P(halfW, 20f, colW + 4f, 1f),
                        Style = cur.Places == JobTitlePlaces.All ? keys.SmallChosen : keys.Small,
                        Text = "All", Tooltip = "Show in all non-dialogue places",
                        Action = keys.Do, Argument = $"title-places-all:{titleKey}",
                    });
                    pr.Children.Add(new UiNode(keys.Node($"{idPrefix}-pl-none"), UiNodeKind.Button)
                    {
                        Placement = P(halfW, 20f, colW + 4f + halfW + 2f, 1f),
                        Style = cur.Places == JobTitlePlaces.None ? keys.SmallChosen : keys.Small,
                        Text = "None", Tooltip = "Hide in all non-dialogue places",
                        Action = keys.Do, Argument = $"title-places-none:{titleKey}",
                    });
                }
                into.Children.Add(pr);
            }
        }
    }

    #endregion
}
