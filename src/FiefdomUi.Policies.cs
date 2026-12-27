using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 4: Policies

    static void BuildPoliciesTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        bool lawShown = town.LawShown;
        bool sideBySide = w >= 760f;
        const float colGap = 10f;
        float leftW = sideBySide ? MathF.Floor((w - colGap) * 0.46f) : w;
        float rightW = sideBySide ? w - colGap - leftW : w;
        float leftH = sideBySide ? h : MathF.Floor(h * 0.44f);
        float rightX = sideBySide ? leftW + colGap : 0f;
        float rightY = sideBySide ? 0f : leftH + 8f;
        float rightH = sideBySide ? h : Math.Max(140f, h - rightY);

        // Left card: scrollable Law & Defense Policies (client display & MP settings moved to Settings tab)
        var leftCard = MakeCard(keys, "pol-top", "LAW, DEFENSE & LEADERSHIP", "", 0f, 0f, leftW, leftH);
        var pscroll = new UiNode(keys.Node("pol-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, leftH - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };
        float rowInnerW = Math.Max(200f, leftW - 52f);
        int rowIdx = 0;

        void AddTogglePolicyRow(string rowId, string lblId, string btnId, string title, string desc, string btnText, bool chosen,
            string arg, float btnW = 76f, bool enabled = true)
        {
            var descLines = WrapText(desc, CharsFor(rowInnerW - 20f, 0.85f)).ToList();
            float rh = 28f + Math.Max(1, descLines.Count) * 16f + 4f;
            var row = new UiNode(keys.Node(rowId))
            {
                Placement = P(UiLength.Fill, rh), Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node(lblId), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-(btnW + 18f), 1f), 22f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{Esc(title)}", Tooltip = desc,
            });
            row.Children.Add(new UiNode(keys.Node(btnId), UiNodeKind.Button)
            {
                Placement = P(btnW, 22f, Right: 6f, Top: 3f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = btnText, Action = enabled ? keys.Do : "", Argument = enabled ? arg : "",
            });
            for (int di = 0; di < descLines.Count; di++)
            {
                row.Children.Add(new UiNode(keys.Node($"{lblId}-d{di}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-12f, 1f), 16f, 8f, 26f + di * 16f), Style = keys.Note,
                    Text = Esc(descLines[di]),
                });
            }
            pscroll.Children.Add(row);
        }

        // Guard Captain selector row (searchable dropdown + Remove button)
        {
            bool hasCap = !town.CaptainId.IsNone;
            float capBtnsW = hasCap ? 174f : 104f;
            var capNoteLines = WrapText("Musters guards and turrets toward raids; right-click any character to appoint too.", CharsFor(rowInnerW - 20f, 0.85f)).ToList();
            var capRow = new UiNode(keys.Node("pol-rcap"))
            {
                Placement = P(UiLength.Fill, 28f + Math.Max(1, capNoteLines.Count) * 16f + 4f), Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            string capFull = FiefdomText.T($"Guard captain: {town.Captain}");
            string capFit = FitText(capFull, Math.Max(80f, rowInnerW - capBtnsW - 16f), 0.90f);
            capRow.Children.Add(new UiNode(keys.Node("pol-cap-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-(capBtnsW + 14f), 1f), 22f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{Esc(capFit)}", Tooltip = capFit != capFull ? Esc(capFull) : "",
            });
            capRow.Children.Add(new UiNode(keys.Node("pol-cap-pick"), UiNodeKind.Button)
            {
                Placement = P(98f, 22f, Right: hasCap ? 74f : 6f, Top: 3f), Style = keys.Small,
                Text = "Choose v", Tooltip = "Pick a resident to serve as Guard Captain and muster defenses during raids.",
                Action = keys.Do, Argument = "dd:captain",
            });
            if (hasCap)
            {
                capRow.Children.Add(new UiNode(keys.Node("pol-cap-clear"), UiNodeKind.Button)
                {
                    Placement = P(64f, 22f, Right: 6f, Top: 3f), Style = keys.Small,
                    Text = "Remove", Action = keys.Do, Argument = "captain-clear",
                });
            }
            for (int ci = 0; ci < capNoteLines.Count; ci++)
            {
                capRow.Children.Add(new UiNode(keys.Node(ci == 0 ? "pol-cap-note" : $"pol-cap-note-{ci}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-12f, 1f), 16f, 8f, 26f + ci * 16f), Style = keys.Note,
                    Text = Esc(capNoteLines[ci]),
                });
            }
            pscroll.Children.Add(capRow);
        }

        AddTogglePolicyRow("pol-r0", "pol-cage-lbl", "policy-auto-cage",
            "Auto-cage hostiles",
            "Guards and jailors haul downed hostiles into free town cages (off leaves cages free for you or other mods).",
            town.AutoCageHostiles ? "On" : "Off", town.AutoCageHostiles, "auto-cage", 68f);

        AddTogglePolicyRow("pol-rciv", "pol-civ-lbl", "policy-civ-fights",
            "Civilians join fights",
            "When off, non-guard townspeople stay at work while guards and turret gunners handle fights.",
            town.CiviliansJoinFights ? "On" : "Off", town.CiviliansJoinFights, "civ-fights", 68f);

        AddTogglePolicyRow("pol-r1", "pol-ens-lbl", "policy-enslave",
            "Allow slavery",
            "Jailors enslave prisoners sentenced to it (Residents -> Prisoners) and put slaves to work by day.",
            town.EnslavePrisoners ? "On" : "Off", town.EnslavePrisoners, "enslave", 68f);

        AddTogglePolicyRow("pol-rrec", "pol-rec-lbl", "policy-recruit",
            "Recruit prisoners",
            "Jailors periodically try to persuade unsentenced caged prisoners to join town as residents when a bed and cap space are free.",
            town.RecruitPrisoners ? "On" : "Off", town.RecruitPrisoners, "recruit-prisoners", 68f);

        // Slave uniform row
        bool hasSlaveUni = town.SlaveUniform.Length > 0;
        string suDesc = hasSlaveUni ? town.SlaveUniform : "None (stripped to shackles)";
        string suTip = s_targetedCharName.Length > 0
            ? FiefdomText.T($"Copy clothing worn by {s_targetedCharName}")
            : "Click or select any character wearing the clothing you want to copy";
        var suLines = WrapText(suDesc, CharsFor(rowInnerW - 20f, 0.85f)).ToList();
        var r2 = new UiNode(keys.Node("pol-r2"))
        {
            Placement = P(UiLength.Fill, 28f + Math.Max(1, suLines.Count) * 16f + 4f),
            Style = rowIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        float suBtnsReserve = hasSlaveUni ? 236f : 182f;
        string suTitleFit = FitText("Slave uniform", Math.Max(60f, rowInnerW - suBtnsReserve + 12f), 0.90f);
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-suBtnsReserve, 1f), 22f, 8f, 3f), Style = keys.Text,
            Text = $"{HexBright}{Esc(suTitleFit)}", Tooltip = suDesc,
        });
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-set"), UiNodeKind.Button)
        {
            Placement = P(162f, 22f, Right: hasSlaveUni ? 60f : 6f, Top: 3f), Style = keys.Small,
            Text = hasSlaveUni ? "Update from targeted" : "Use targeted outfit", Tooltip = suTip,
            Action = keys.Do, Argument = $"set-uniform:{FiefdomSystem.SlaveUniformKey}",
        });
        if (hasSlaveUni)
        {
            r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-clear"), UiNodeKind.Button)
            {
                Placement = P(50f, 22f, Right: 6f, Top: 3f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{FiefdomSystem.SlaveUniformKey}",
            });
        }
        for (int si = 0; si < suLines.Count; si++)
        {
            r2.Children.Add(new UiNode(keys.Node($"policy-slave-uniform-d{si}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-12f, 1f), 16f, 8f, 26f + si * 16f), Style = keys.Note,
                Text = hasSlaveUni ? $"{HexInk}{Esc(suLines[si])}" : Esc(suLines[si]),
            });
        }
        pscroll.Children.Add(r2);

        AddTogglePolicyRow("pol-no-steward", "policy-no-steward-lbl", "policy-no-steward",
            "With no steward",
            "Default sentence for unsentenced prisoners when the town has no steward.",
            (town.NoStewardSentence switch
            {
                Sentence.Free => "Let go",
                Sentence.Recruit => "Recruited",
                Sentence.Enslave => "Enslaved",
                Sentence.Execute => "Executed",
                _ => "Held",
            }) + " v", town.NoStewardSentence != Sentence.Keep, "dd:no-steward", 104f);

        AddTogglePolicyRow("pol-runaways", "policy-runaways-lbl", "policy-runaways",
            "Runaway slaves",
            "What guards do once an escaping town slave is caught.",
            (town.Runaways switch
            {
                RunawayRule.LetGo => "Let go",
                RunawayRule.Execute => "Executed",
                _ => "Brought back",
            }) + " v", town.Runaways != RunawayRule.BringBack, "dd:runaways", 118f);

        AddTogglePolicyRow("pol-free-after", "policy-free-after-lbl", "policy-free-after",
            "Slaves go free",
            "Automatically release town slaves after serving this many days.",
            (town.FreeAfterDays switch
            {
                15 => "15 days",
                30 => "30 days",
                _ => "Never",
            }) + " v", town.FreeAfterDays > 0, "dd:free-after", 104f);

        AddTogglePolicyRow("pol-loot", "policy-loot-lbl", "policy-loot",
            "Loot the fallen",
            "Porters strip downed hostiles in town into town stock.",
            (town.Loot switch
            {
                LootRule.Gear => "Weapons, armor",
                LootRule.ItemsOnly => "Items only",
                LootRule.Everything => "Everything",
                _ => "Off",
            }) + " v", town.Loot != LootRule.Off, "dd:loot", 128f);

        if (town.SisterTowns.Count > 0 || town.OverflowPrisonerTown.Length > 0)
        {
            string ovLabel = town.OverflowPrisonerTownName.Length > 0 ? town.OverflowPrisonerTownName : "None";
            AddTogglePolicyRow("pol-overflow-prison", "policy-overflow-prison-lbl", "policy-overflow-prison",
                "Overflow prison camp",
                "When local cages fill up (or always in dedicated mode), escort prisoners and slaves to this sister town whenever it has free cages.",
                FitText(ovLabel + " v", 124f, SmallButtonScale), town.OverflowPrisonerTown.Length > 0, "dd:overflow-prison", 136f);
            if (town.OverflowPrisonerTown.Length > 0)
            {
                AddTogglePolicyRow("pol-prison-mode", "policy-prison-mode-lbl", "policy-prison-mode",
                    "Prisoner camp mode",
                    "Overflow only waits until local cages are nearly full; Forward all sends eligible captives continuously.",
                    (town.ForwardAllPrisoners ? "Forward all" : "Overflow only") + " v", town.ForwardAllPrisoners, "dd:prison-camp-mode", 136f);
                AddTogglePolicyRow("pol-prison-batch", "policy-prison-batch-lbl", "policy-prison-batch",
                    "Convoy minimum batch",
                    "Wait until at least this many eligible captives and free destination cages are ready before launching a prisoner convoy.",
                    FiefdomText.T($"{town.PrisonerConvoyMinBatch} captive(s) v"), town.PrisonerConvoyMinBatch > 1, "dd:prison-convoy-batch", 136f);
            }
        }

        if (lawShown)
        {
            AddTogglePolicyRow("pol-r3", "policy-law-lbl", "policy-law-dd",
                "Town law",
                "How the town handles a resident caught committing a crime.",
                CrimeRecord.PolicyLabel(town.Law) + " v", town.Law != LawPolicy.NotifyOnly, "dd:law", 136f);
        }

        leftCard.Children.Add(pscroll);
        parent.Children.Add(leftCard);

        // Right card: Guard Response by Race or Faction (full height!)
        var rightCard = MakeCard(keys, "pol-card", "GUARD RESPONSE (RACES & FACTIONS)", "", rightX, rightY, rightW, rightH);
        float rx = 6f;
        float rInnerW = Math.Max(200f, rightW - 12f);
        const float barY = 28f, barH = 26f;
        int raceCount = 0, factionCount = 0;
        foreach (var line in town.Policies)
        {
            if (line.Faction) factionCount++;
            else raceCount++;
        }
        (string Id, string Label, bool Factions)[] kinds =
        [
            ("policy-kind-0", FiefdomText.T($"Races ({raceCount})"), false),
            ("policy-kind-1", FiefdomText.T($"Factions ({factionCount})"), true),
        ];
        foreach (var k in kinds)
        {
            float kw = Math.Max(78f, k.Label.Length * 7.5f + 18f);
            rightCard.Children.Add(new UiNode(keys.Node(k.Id), UiNodeKind.Button)
            {
                Placement = P(kw, barH, rx, barY), Style = s_policyFactions == k.Factions ? keys.SmallChosen : keys.Small,
                Text = k.Label, Action = keys.Do, Argument = $"policy-kind:{(k.Factions ? 1 : 0)}",
            });
            rx += kw + 4f;
        }
        rx += 6f;
        rightCard.Children.Add(new UiNode(keys.Node("policy-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(52f, barH, rx, barY), Style = keys.Note, Text = "Search:",
        });
        rx += 54f;
        float polSearchW = Math.Clamp(rightW - rx - 6f - (s_policySearch.Length > 0 ? 26f : 0f), 80f, 220f);
        rightCard.Children.Add(new UiNode(keys.Node("policy-search"), UiNodeKind.TextBox)
        {
            Placement = P(polSearchW, barH, rx, barY), Style = keys.Input, Text = s_policySearch,
            Action = keys.TextAction, Argument = "search:policy", MaxLength = 40,
        });
        rx += polSearchW + 4f;
        if (s_policySearch.Length > 0)
        {
            rightCard.Children.Add(new UiNode(keys.Node("policy-search-clr"), UiNodeKind.Button)
            {
                Placement = P(22f, barH, rx, barY), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:policy",
            });
        }

        string polHowText = s_policyFactions
            ? "Guards attack marked factions on sight inside town (costs relations). Once down they are caged, enslaved, or executed; your own sentence always wins."
            : "Guards attack marked races or sexes on sight inside town (costs relations). Once down they are caged, enslaved, or executed; your own sentence always wins.";
        var polHowLines = WrapText(polHowText, CharsFor(rInnerW - 32f, 0.85f)).ToList();
        float howY = barY + barH + 5f;
        for (int hi = 0; hi < polHowLines.Count; hi++)
        {
            rightCard.Children.Add(new UiNode(keys.Node(hi == 0 ? "policy-how" : $"policy-how-{hi}"), UiNodeKind.Label)
            {
                Placement = P(rInnerW - 10f, 16f, 8f, howY + hi * 16f), Style = keys.Note, Text = Esc(polHowLines[hi]),
            });
        }

        float headY = howY + polHowLines.Count * 16f + 6f;
        var phead = new UiNode(keys.Node("pol-col-head")) { Placement = P(rInnerW, 22f, 6f, headY), Style = keys.HeaderBar, Pickable = false };
        phead.Children.Add(new UiNode(keys.Node("pol-ch-1"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-246f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = s_policyFactions ? "FACTION & LAST SEEN" : "RACE & LAST SEEN",
        });
        phead.Children.Add(new UiNode(keys.Node("pol-ch-3"), UiNodeKind.Label)
        {
            Placement = P(100f, 20f, Right: 136f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}ONCE DOWN"),
        });
        phead.Children.Add(new UiNode(keys.Node("pol-ch-2"), UiNodeKind.Label)
        {
            Placement = P(126f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}GUARD RESPONSE"),
        });
        rightCard.Children.Add(phead);

        float scrollY = headY + 24f;
        float scrollH = Math.Max(20f, rightH - scrollY - 6f);
        float polRowW = Math.Max(200f, rInnerW - 18f);
        var scroll = new UiNode(keys.Node("policy-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rInnerW, scrollH, 6f, scrollY), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };

        string q = s_policySearch.Trim();
        int shown = 0;
        for (int i = 0; i < town.Policies.Count; i++)
        {
            var p = town.Policies[i];
            if (p.Faction != s_policyFactions) continue;
            if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            var row = new UiNode(keys.Node($"policy-row-{i}"))
            {
                Placement = P(UiLength.Fill, 28f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            string polFull = $"{FiefdomText.T(p.Name)} · {FiefdomText.T(p.Seen)}";
            string polFit = FitText(polFull, polRowW - 254f, 0.90f);
            int polDot = polFit.IndexOf(" · ", StringComparison.Ordinal);
            string polStyled = polDot >= 0
                ? $"{HexBright}{Esc(polFit[..polDot])} {HexDim}{Esc(polFit[(polDot + 1)..])}"
                : $"{HexBright}{Esc(polFit)}";
            row.Children.Add(new UiNode(keys.Node($"policy-name-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-246f, 1f), 24f, 8f, 2f), Style = keys.Text,
                Text = polStyled, Tooltip = polFit != polFull ? polFull : "",
            });
            if (p.Attack)
            {
                row.Children.Add(new UiNode(keys.Node($"policy-fate-{i}"), UiNodeKind.Button)
                {
                    Placement = P(104f, 22f, Right: 130f, Top: 3f), Style = p.Fate == DownedFate.Cage ? keys.Small : keys.SmallChosen,
                    Text = p.Fate switch { DownedFate.Recruit => "Recruit", DownedFate.Enslave => "Enslave", DownedFate.Execute => "Execute", _ => "Cage" },
                    Tooltip = p.Fate == DownedFate.Enslave && !town.EnslavePrisoners ? "Slavery is off: they are only caged until you allow it" : "",
                    Action = keys.Do, Argument = p.Faction ? $"fate-faction:{p.Id}" : $"fate:{p.Id}",
                });
            }
            string attackText = p.Faction || !p.TwoSexes
                ? (p.Attack ? "Attack on sight" : "Leave be")
                : p.AttackMask switch
                {
                    SexMask.Male => "Attack men",
                    SexMask.Female => "Attack women",
                    SexMask.Both => "Attack all",
                    _ => "Leave be",
                };
            row.Children.Add(new UiNode(keys.Node($"policy-attack-{i}"), UiNodeKind.Button)
            {
                Placement = P(122f, 22f, Right: 4f, Top: 3f), Style = p.Attack ? keys.SmallChosen : keys.Small,
                Text = attackText, Action = keys.Do, Argument = p.Faction ? $"attack-faction:{p.Id}" : $"attack:{p.Id}",
            });
            scroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
        {
            scroll.Children.Add(new UiNode(keys.Node("policy-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                Text = (s_policyFactions ? factionCount : raceCount) == 0 ? "  Nobody outside your faction has come near the town lately."
                    : s_policyFactions ? "  No factions match your search." : "  No races match your search.",
            });
        }

        rightCard.Children.Add(scroll);
        parent.Children.Add(rightCard);
    }

    #endregion
}
