using Meitou.Data.Ui;
using Meitou.Game.Ui;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 0: Overview & Health

    static bool MatchesNewsCategory(string line, int cat)
    {
        if (cat <= 0) return true;
        string low = line.ToLowerInvariant();
        return cat switch
        {
            1 => low.Contains("cat") || low.Contains("wage") || low.Contains("paid") || low.Contains("shop") || low.Contains("caravan") || low.Contains("inn") || low.Contains("surplus") || low.Contains("stock"),
            2 => low.Contains("guard") || low.Contains("raid") || low.Contains("muster") || low.Contains("attack") || low.Contains("cage") || low.Contains("patrol") || low.Contains("kill") || low.Contains("execut"),
            3 => low.Contains("settler") || low.Contains("moved in") || low.Contains("visitor") || low.Contains("left") || low.Contains("evict") || low.Contains("steward") || low.Contains("hire"),
            4 => low.Contains("porter") || low.Contains("jailor") || low.Contains("handler") || low.Contains("custom job") || low.Contains("work") || low.Contains("slave") || low.Contains("post"),
            5 => low.Contains("crime") || low.Contains("thief") || low.Contains("caught") || low.Contains("fine") || low.Contains("exile") || low.Contains("skim") || low.Contains("bribe"),
            _ => true,
        };
    }

    static void BuildOverviewTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        float y = 0f;

        // Pin waiting and incoming settler groups right at the top
        foreach (var group in town.Groups)
        {
            float btnArea = !group.Waiting ? 0f : group.CannotAccept is null ? 156f : 80f;
            float txtW = Math.Max(160f, w - btnArea - 20f);
            int maxChars = Math.Max(24, CharsFor(txtW - 20f, 0.90f));
            string prefix = group.Waiting ? "At the gate: " : "On their way: ";
            var lines = WrapText(prefix + group.Text, maxChars).ToList();
            var whyLines = group.Waiting && group.CannotAccept is { } why ? WrapText(FiefdomText.T($"Cannot accept: {why}."), maxChars).ToList() : [];
            float barH = Math.Max(32f, (lines.Count + whyLines.Count) * 18f + 12f);

            var bar = new UiNode(keys.Node($"ov-group-{group.Serial}")) { Placement = P(w, barH, 0f, y), Style = group.Waiting ? keys.NoticeBar : keys.RowOdd };
            float ly = 6f;
            for (int li = 0; li < lines.Count; li++)
            {
                string lineTxt = li == 0
                    ? $"{(group.Waiting ? HexGold : HexBright)}{prefix}{HexInk}{Esc(lines[li][prefix.Length..])}"
                    : $"{HexInk}{Esc(lines[li])}";
                bar.Children.Add(new UiNode(keys.Node($"ov-group-txt-{group.Serial}-{li}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Text, Text = lineTxt,
                });
                ly += 18f;
            }
            for (int wi = 0; wi < whyLines.Count; wi++)
            {
                bar.Children.Add(new UiNode(keys.Node($"ov-group-why-{group.Serial}-{wi}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Note, Text = $"{HexBad}{Esc(whyLines[wi])}",
                });
                ly += 18f;
            }
            if (group.Waiting)
            {
                if (group.CannotAccept is null)
                {
                    bar.Children.Add(new UiNode(keys.Node($"ov-accept-{group.Serial}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 24f, Right: 82f, Top: 4f), Style = keys.SmallChosen, Text = "Accept", Action = keys.Do, Argument = $"accept:{group.Serial}",
                    });
                }
                bar.Children.Add(new UiNode(keys.Node($"ov-refuse-{group.Serial}"), UiNodeKind.Button)
                {
                    Placement = P(70f, 24f, Right: 6f, Top: 4f), Style = keys.Small, Text = "Refuse", Action = keys.Do, Argument = $"refuse:{group.Serial}",
                });
            }
            parent.Children.Add(bar);
            y += barH + 6f;
        }

        float remH = Math.Max(140f, h - y);
        const float colGap = 10f;
        float leftW = MathF.Floor((w - colGap) * 0.52f);
        float rightW = w - colGap - leftW;
        float rightX = leftW + colGap;

        // Left column top: Town Health panel (spacious, up to 6 rows visible)
        float healthCardH;
        if (town.HealthAlerts.Count == 0)
        {
            healthCardH = 56f;
            var healthCard = MakeCard(keys, "ov-health", "TOWN HEALTH", $"{HexGood}All clear", 0f, y, leftW, healthCardH);
            string okFull = FiefdomText.T("No setup blockers, stalled stations, or missing supplies.");
            string okFit = FitText(okFull, Math.Max(80f, leftW - 92f), 0.90f);
            healthCard.Children.Add(new UiNode(keys.Node("ov-health-ok-txt"), UiNodeKind.Label)
            {
                Placement = P(leftW - 16f, 20f, 8f, 30f), Style = keys.Text,
                Text = $"{HexGood}All clear: {HexInk}{Esc(okFit)}",
                Tooltip = okFit != okFull ? Esc(okFull) : "",
            });
            parent.Children.Add(healthCard);
        }
        else
        {
            int blockers = 0, warnings = 0;
            foreach (var a in town.HealthAlerts)
            {
                if (a.Severity == HealthSeverity.Blocker) blockers++;
                else if (a.Severity == HealthSeverity.Warning) warnings++;
            }
            string blockerPart = FiefdomText.Plural("{1} blocker", "{1} blockers", blockers, blockers);
            string warnPart = FiefdomText.Plural("{1} warning", "{1} warnings", warnings, warnings);
            string notePart = FiefdomText.Plural("{1} note", "{1} notes", town.HealthAlerts.Count, town.HealthAlerts.Count);
            string countBadge = blockers > 0
                ? (warnings > 0 ? $"{HexBad}{Esc(blockerPart)}, {Esc(warnPart)}" : $"{HexBad}{Esc(blockerPart)}")
                : warnings > 0
                    ? $"{HexGold}{Esc(warnPart)}"
                    : $"{HexDim}{Esc(notePart)}";

            int visibleRows = Math.Clamp(town.HealthAlerts.Count, 2, 6);
            healthCardH = Math.Min(remH - 180f, 34f + visibleRows * 26f + 6f);
            healthCardH = Math.Max(90f, healthCardH);
            var healthCard = MakeCard(keys, "ov-health", "TOWN HEALTH", countBadge, 0f, y, leftW, healthCardH);
            var healthScroll = new UiNode(keys.Node("ov-health-scroll"), UiNodeKind.ScrollView)
            {
                Placement = P(leftW - 12f, healthCardH - 34f, 6f, 28f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(26f),
            };
            float rowInnerW = leftW - 28f;
            for (int ai = 0; ai < town.HealthAlerts.Count; ai++)
            {
                var alert = town.HealthAlerts[ai];
                string sevHex = alert.Severity == HealthSeverity.Blocker ? HexBad : alert.Severity == HealthSeverity.Warning ? HexGold : HexDim;
                string sevTag = alert.Severity == HealthSeverity.Blocker ? "BLOCKER" : alert.Severity == HealthSeverity.Warning ? "WARN" : "NOTE";
                bool hasJump = alert.ActionArg.Length > 0 || (alert.ActionTab.Length > 0 && alert.ActionTab != FiefdomWindow.OverviewTab);
                float btnW = hasJump ? 76f : 0f;
                float textW = Math.Max(120f, rowInnerW - btnW - 14f);
                float prefixW = (sevTag.Length + 3) * 7.2f;
                string fitSummary = FitText(alert.Summary, Math.Max(48f, textW - prefixW), 0.88f);
                string escTip = Esc($"{alert.Summary}\n{alert.Detail}");

                var arow = new UiNode(keys.Node($"ov-health-row-{ai}"))
                {
                    Placement = P(UiLength.Fill, 24f),
                    Style = alert.Severity == HealthSeverity.Blocker ? keys.NoticeBar : (ai % 2 == 0 ? keys.RowEven : keys.RowOdd),
                    Tooltip = Esc(alert.Detail),
                };
                arow.Children.Add(new UiNode(keys.Node($"ov-health-txt-{ai}"), UiNodeKind.Label)
                {
                    Placement = P(textW, 20f, 6f, 2f), Style = keys.Text,
                    Text = $"{sevHex}[{sevTag}] {HexInk}{Esc(fitSummary)}",
                    Tooltip = escTip,
                });
                if (hasJump)
                {
                    string jumpArg = alert.ActionArg.Length > 0 ? alert.ActionArg : $"jump-tab:{alert.ActionTab}";
                    string jumpLbl = alert.ActionArg switch
                    {
                        "jump-missing" => "View",
                        "jump-stalled" => "Inspect",
                        "jump-prisoners" => "Cages",
                        _ => "Open",
                    };
                    arow.Children.Add(new UiNode(keys.Node($"ov-health-btn-{ai}"), UiNodeKind.Button)
                    {
                        Placement = P(68f, 20f, Right: 4f, Top: 2f), Style = alert.Severity == HealthSeverity.Blocker ? keys.SmallChosen : keys.Small,
                        Text = jumpLbl, Tooltip = Esc(alert.Detail), Action = keys.Do, Argument = jumpArg,
                    });
                }
                healthScroll.Children.Add(arow);
            }
            healthCard.Children.Add(healthScroll);
            parent.Children.Add(healthCard);
        }

        // Left column bottom: Town Summary card
        float sumY = y + healthCardH + 8f;
        float sumH = Math.Max(140f, h - sumY);
        string summaryRight = town.IsCityProperty
            ? FiefdomText.T($"City Property · {town.Region}")
            : string.IsNullOrEmpty(town.SettlementTier) ? town.Region : $"{town.SettlementTier} · {town.Region}";
        var summary = MakeCard(keys, "ov-summary", "TOWN SUMMARY", summaryRight, 0f, sumY, leftW, sumH);
        var sumScroll = new UiNode(keys.Node("ov-sum-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, sumH - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(24f),
        };
        int totalPlaces = town.Lines.Sum(l => l.Capacity == int.MaxValue || l.Kind is PostKind.CaravanGuard or PostKind.RoadGuard ? l.Holders.Count : l.Capacity);
        int filledPlaces = town.Lines.Sum(l => l.Holders.Count);
        float kvW = leftW - 24f;
        int sRow = 0;

        void AddSumKv(string id, string label, string val)
        {
            var r = new UiNode(keys.Node(id)) { Placement = P(UiLength.Fill, 24f), Style = sRow++ % 2 == 0 ? keys.RowEven : keys.RowOdd, Pickable = false };
            r.Children.Add(new UiNode(keys.Node(id + "-k"), UiNodeKind.Label) { Placement = P(new UiLength(-190f, 1f), 22f, 6f, 1f), Style = keys.Text, Text = label });
            r.Children.Add(new UiNode(keys.Node(id + "-v"), UiNodeKind.Label) { Placement = P(182f, 22f, Right: 6f, Top: 1f), Style = keys.RightText, Text = val });
            sumScroll.Children.Add(r);
        }

        AddSumKv("ov-s-bld", "Buildings", FiefdomText.T($"{counts.Buildings} ({counts.Homes} homes, {counts.Storehouses} storehouses)"));
        AddSumKv("ov-s-posts", "Work posts", FiefdomText.T($"{filledPlaces} of {totalPlaces} places filled"));
        AddSumKv("ov-s-boxes", "Storage boxes", FiefdomText.T($"{counts.TownStock} town stock, {Math.Max(0, counts.Boxes - counts.TownStock)} private"));
        if (town.IsCityProperty)
        {
            AddSumKv("ov-s-scope", "Scope", town.PublicTownJobs ? "Owned buildings + public town jobs" : "Owned buildings only");
            AddSumKv("ov-s-steward", "Steward", Esc(FitText(town.Steward, 174f, 0.90f)));
        }
        else
        {
            AddSumKv("ov-s-steward", "Steward", Esc(FitText(town.Steward, 174f, 0.90f)));
            AddSumKv("ov-s-captain", "Guard captain", Esc(FitText(town.Captain, 174f, 0.90f)));
        }
        long net = town.Budget.NetPerDay;
        string netSign = net >= 0 ? "+" : "";
        AddSumKv("ov-s-net", "Daily net estimate", FiefdomText.T($"{(net >= 0 ? HexGood : HexBad)}{netSign}{FiefdomView.FormatNum(net)} cats/day"));

        string visNote = FiefdomText.T(town.VisitorDrawNote);
        int maxVisChars = Math.Max(18, CharsFor(kvW - 124f, 0.90f));
        var visLines = WrapText(visNote, maxVisChars).ToList();
        var visRow = new UiNode(keys.Node("ov-s-vis"))
        {
            Placement = P(UiLength.Fill, visLines.Count * 18f + 6f), Style = sRow++ % 2 == 0 ? keys.RowEven : keys.RowOdd, Pickable = false,
        };
        visRow.Children.Add(new UiNode(keys.Node("ov-s-vis-k"), UiNodeKind.Label)
        {
            Placement = P(96f, 18f, 6f, 3f), Style = keys.Text, Text = "Visitor draw",
        });
        for (int vi = 0; vi < visLines.Count; vi++)
        {
            visRow.Children.Add(new UiNode(keys.Node($"ov-s-vis-v-{vi}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 18f, Right: 6f, Top: 3f + vi * 18f), Style = keys.RightText, Text = Esc(visLines[vi]),
            });
        }
        sumScroll.Children.Add(visRow);
        summary.Children.Add(sumScroll);
        parent.Children.Add(summary);

        // Right column: Full-height Town News card with Search bar + Category filter dropdown
        var newsCard = MakeCard(keys, "ov-news", "TOWN NEWS", FiefdomText.T($"{town.News.Count}/{TownState.NewsLines}"), rightX, y, rightW, remH);
        float catW = 114f;
        float clrW = s_newsSearch.Length > 0 ? 24f : 0f;
        newsCard.Children.Add(new UiNode(keys.Node("ov-news-cat"), UiNodeKind.Button)
        {
            Placement = P(catW, 22f, 6f, 28f), Style = s_newsCat > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText(FiefdomText.T($"{NewsCategoryLabels[Math.Clamp(s_newsCat, 0, NewsCategoryLabels.Length - 1)]} v"), catW - 8f, SmallButtonScale),
            Action = keys.Do, Argument = "dd:news-cat",
        });
        newsCard.Children.Add(new UiNode(keys.Node("ov-news-search"), UiNodeKind.TextBox)
        {
            Placement = P(Math.Max(80f, rightW - catW - 18f - clrW), 22f, catW + 10f, 28f),
            Style = keys.Input, Text = s_newsSearch, Action = keys.TextAction, Argument = "search:news", MaxLength = 40,
        });
        if (s_newsSearch.Length > 0)
        {
            newsCard.Children.Add(new UiNode(keys.Node("ov-news-clr"), UiNodeKind.Button)
            {
                Placement = P(20f, 22f, Right: 6f, Top: 28f), Style = keys.Small, Text = "X",
                Action = keys.Do, Argument = "clear-search:news",
            });
        }

        var newsScroll = new UiNode(keys.Node("ov-news-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 12f, Math.Max(60f, remH - 60f), 6f, 54f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(24f),
        };
        string nq = s_newsSearch.Trim();
        int maxNewsChars = Math.Max(22, CharsFor(rightW - 60f, 0.90f));
        int idx = 0;
        for (int i = town.News.Count - 1; i >= 0; i--)
        {
            string shownNews = FiefdomText.ShowNews(town.News[i]);
            if (!MatchesNewsCategory(shownNews, s_newsCat)) continue;
            if (nq.Length > 0 && !shownNews.Contains(nq, StringComparison.OrdinalIgnoreCase)) continue;
            var wrapped = WrapText(shownNews, maxNewsChars).ToList();
            var entry = new UiNode(keys.Node($"ov-news-{i}"))
            {
                Placement = P(UiLength.Fill, wrapped.Count * 18f + 4f),
                Style = idx % 2 == 0 ? keys.RowEven : keys.RowOdd,
                Pickable = false,
            };
            for (int wi = 0; wi < wrapped.Count; wi++)
            {
                entry.Children.Add(new UiNode(keys.Node($"ov-news-{i}-{wi}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-12f, 1f), 18f, 6f, 2f + wi * 18f), Style = keys.Text, Text = Esc(wrapped[wi]),
                });
            }
            newsScroll.Children.Add(entry);
            idx++;
        }
        if (idx == 0)
        {
            newsScroll.Children.Add(new UiNode(keys.Node("ov-news-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 22f), Style = keys.Note,
                Text = town.News.Count == 0 ? "Nothing yet." : "No news lines match your filter.",
            });
        }
        newsCard.Children.Add(newsScroll);
        parent.Children.Add(newsCard);
    }

    static float AddEconomyRow(UiNode card, Keys keys, string id, float y, int rowIdx, float rowW, bool canManage,
        string label, string valueText, bool isCustom, string statusText, EconomyTone tone, string argPrefix, string tooltip)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(new UiLength(-12f, 1f), 38f, 6f, y),
            Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
            Tooltip = tooltip,
        };
        float defW = ButtonW("Default", 54f), shift = defW - 54f;
        row.Children.Add(new UiNode(keys.Node(id + "-lbl"), UiNodeKind.Label)
        {
            Placement = P(canManage ? new UiLength(-200f - shift, 1f) : new UiLength(-130f, 1f), 18f, 6f, 2f), Style = keys.Text, Text = label, Tooltip = tooltip,
        });
        if (canManage)
        {
            row.Children.Add(new UiNode(keys.Node(id + "-minus"), UiNodeKind.Button)
            {
                Placement = P(24f, 19f, Right: 168f + shift, Top: 1f), Style = keys.Small, Text = "-", Action = keys.Do, Argument = $"econ:{argPrefix}-minus",
            });
            row.Children.Add(new UiNode(keys.Node(id + "-val"), UiNodeKind.Label)
            {
                Placement = P(78f, 18f, Right: 88f + shift, Top: 2f), Style = keys.RightText, Text = $"{(isCustom ? HexGold : HexBright)}{Esc(valueText)}",
            });
            row.Children.Add(new UiNode(keys.Node(id + "-plus"), UiNodeKind.Button)
            {
                Placement = P(24f, 19f, Right: 62f + shift, Top: 1f), Style = keys.Small, Text = "+", Action = keys.Do, Argument = $"econ:{argPrefix}-plus",
            });
            if (isCustom)
            {
                row.Children.Add(new UiNode(keys.Node(id + "-def"), UiNodeKind.Button)
                {
                    Placement = P(defW, 19f, Right: 4f, Top: 1f), Style = keys.Small, Text = "Default", Action = keys.Do, Argument = $"econ:{argPrefix}-default",
                });
            }
            else
            {
                row.Children.Add(new UiNode(keys.Node(id + "-def-lbl"), UiNodeKind.Label)
                {
                    Placement = P(defW, 18f, Right: 4f, Top: 2f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}Default"),
                });
            }
        }
        else
        {
            row.Children.Add(new UiNode(keys.Node(id + "-val"), UiNodeKind.Label)
            {
                Placement = P(120f, 18f, Right: 6f, Top: 2f), Style = keys.RightText, Text = $"{(isCustom ? HexGold : HexBright)}{Esc(valueText)}",
            });
        }
        string toneHex = tone switch
        {
            EconomyTone.Positive => HexGood,
            EconomyTone.Warning => HexGold,
            EconomyTone.Bad => HexBad,
            _ => HexDim,
        };
        string fitStatus = FitText(statusText, Math.Max(80f, rowW - 14f), 0.85f);
        row.Children.Add(new UiNode(keys.Node(id + "-status"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-12f, 1f), 16f, 6f, 21f), Style = keys.Note,
            Text = $"{toneHex}{Esc(fitStatus)}",
            Tooltip = fitStatus != statusText ? statusText : tooltip,
        });
        card.Children.Add(row);
        return y + 40f;
    }

    #endregion
}
