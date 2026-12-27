using Meitou.Data.Ui;
using Meitou.Game.Ui;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 6: Town Settings

    static void BuildSettingsTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        const float colGap = 10f;
        float leftW = MathF.Floor((w - colGap) * 0.54f);
        float rightW = w - colGap - leftW;
        float rightX = leftW + colGap;

        // Left card: Display & Visual Calm (local screen settings synced with Settings -> Mods -> Fiefdom)
        var visCard = MakeCard(keys, "setg-vis", "DISPLAY & VISUAL CALM (YOUR SCREEN)", "Syncs with Mod Settings", 0f, 0f, leftW, h);
        var vscroll = new UiNode(keys.Node("setg-vis-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(6f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };
        float vInnerW = Math.Max(200f, leftW - 34f);
        int vIdx = 0;

        void AddSettingToggle(UiNode into, string rowId, string title, string desc, string btnText, bool chosen, string arg, float btnW = 86f, bool enabled = true)
        {
            var descLines = WrapText(desc, CharsFor(vInnerW - 28f, 0.85f)).ToList();
            float rh = 28f + Math.Max(1, descLines.Count) * 16f + 6f;
            var row = new UiNode(keys.Node(rowId))
            {
                Placement = P(UiLength.Fill, rh), Style = vIdx++ % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node(rowId + "-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-(btnW + 18f), 1f), 22f, 8f, 3f), Style = keys.Text,
                Text = $"{HexBright}{Esc(title)}", Tooltip = Esc(desc),
            });
            row.Children.Add(new UiNode(keys.Node(rowId + "-btn"), UiNodeKind.Button)
            {
                Placement = P(btnW, 22f, Right: 6f, Top: 3f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = btnText, Enabled = enabled, Action = enabled ? keys.Do : "", Argument = enabled ? arg : "",
            });
            for (int di = 0; di < descLines.Count; di++)
            {
                row.Children.Add(new UiNode(keys.Node($"{rowId}-d{di}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-16f, 1f), 16f, 8f, 26f + di * 16f), Style = keys.Note,
                    Text = Esc(descLines[di]),
                });
            }
            into.Children.Add(row);
        }

        bool hideMap = FiefdomSettings.Current.HideSettlersOnMap;
        AddSettingToggle(vscroll, "setg-map-hide",
            "Hide town residents on the world map",
            "Hides unselected town residents, guards, merchants, town animals, and town slaves' blue dots on your world map (selected characters still show).",
            hideMap ? "Hidden" : "Shown", hideMap, "toggle-map-hide");

        bool hideNames = FiefdomSettings.Current.HideResidentNames;
        AddSettingToggle(vscroll, "setg-name-hide",
            "Hide town residents' overhead names",
            "Hides floating overhead names above unselected town residents, guards, merchants, town animals, and town slaves (your own squad members still show).",
            hideNames ? "Hidden" : "Shown", hideNames, "toggle-name-hide");

        bool hideRoofs = FiefdomSettings.Current.HideResidentInteriors;
        string roofDesc = EngineHooks.SupportsInteriorOpenerFilter
            ? "Stops unselected town residents, guards, merchants, town animals, and town slaves from popping building roofs open when they walk indoors (your own squad still opens interiors)."
            : "Stops unselected town residents from popping building roofs open when they walk indoors (waiting for a MeitouClient build with AddInteriorOpenerFilter).";
        AddSettingToggle(vscroll, "setg-roof-hide",
            "Keep roofs closed for town residents",
            roofDesc,
            hideRoofs ? "Closed" : "Open", hideRoofs, "toggle-interior-hide");

        visCard.Children.Add(vscroll);
        parent.Children.Add(visCard);

        // Right column: scrollable stack of Town Life + Multiplayer Permissions + Town Status / Danger Zone
        var rightScroll = new UiNode(keys.Node("setg-right-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW, h, rightX, 0f), Flow = UiFlow.Column, Gap = Px(8f), ScrollBar = true, ScrollStep = Px(28f),
        };
        float cardW = Math.Max(180f, rightW - 20f);
        float rightInnerW = Math.Max(140f, cardW - 16f);

        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        string lifeText = town.IsCityProperty
            ? "Lets hungry residents buy meals from your food counters or open NPC shops in town with their earned wages and gather at public seating during evening off-shift hours (18:00 to 23:00). Yields immediately to companion mod errands, shifts, and musters."
            : "Lets hungry residents buy meals from staffed town food counters with their earned wages and gather at public seating during evening off-shift hours (18:00 to 23:00). Yields immediately to companion mod errands, shifts, and musters.";
        var lifeDesc = WrapText(lifeText, CharsFor(rightInnerW - 32f, 0.85f)).ToList();
        float lifeH = Math.Max(112f, 30f + lifeDesc.Count * 16f + 38f);
        var lifeCard = MakeCard(keys, "setg-life", "TOWN LIFE", Esc(town.SettlementTier), 0f, 0f, cardW, lifeH);
        for (int i = 0; i < lifeDesc.Count; i++)
        {
            lifeCard.Children.Add(new UiNode(keys.Node($"setg-life-d-{i}"), UiNodeKind.Label)
            {
                Placement = P(rightInnerW, 16f, 8f, 28f + i * 16f), Style = keys.Note, Text = Esc(lifeDesc[i]),
            });
        }
        lifeCard.Children.Add(new UiNode(keys.Node("setg-local-life-btn"), UiNodeKind.Button)
        {
            Placement = P(178f, 24f, 8f, lifeH - 32f), Style = town.LocalResidentLife ? keys.SmallChosen : keys.Small,
            Text = town.LocalResidentLife ? "Local life: On" : "Local life: Off",
            Enabled = canManage, Action = canManage ? keys.Do : "", Argument = canManage ? "toggle-local-life" : "",
        });
        if (town.IsCityProperty)
        {
            lifeCard.Children.Add(new UiNode(keys.Node("setg-public-jobs-btn"), UiNodeKind.Button)
            {
                Placement = P(192f, 24f, 194f, lifeH - 32f), Style = town.PublicTownJobs ? keys.SmallChosen : keys.Small,
                Text = town.PublicTownJobs ? "Public town jobs: On" : "Public town jobs: Off",
                Tooltip = "Include standing outdoor public machines in the host city (such as public farms and wells) on the Work tab and in Town Farming.",
                Enabled = canManage, Action = canManage ? keys.Do : "", Argument = canManage ? "toggle-public-jobs" : "",
            });
        }
        rightScroll.Children.Add(lifeCard);

        bool mpShown = FiefdomSystem.LocalViewer.IsMultiplayer;
        if (mpShown)
        {
            bool leads = FiefdomSystem.LocalViewer.LeadsFaction;
            var mpDesc = WrapText("Owner and Leaders can always manage every town. Turn this on to let regular faction Members edit jobs, policies, and storage in this town.", CharsFor(rightInnerW - 32f, 0.85f)).ToList();
            float mpH = Math.Max(112f, 30f + mpDesc.Count * 16f + 38f);
            var mpCard = MakeCard(keys, "setg-mp", "MULTIPLAYER PERMISSIONS", leads ? "Leader" : "Member", 0f, 0f, cardW, mpH);
            for (int i = 0; i < mpDesc.Count; i++)
            {
                mpCard.Children.Add(new UiNode(keys.Node($"setg-mp-d-{i}"), UiNodeKind.Label)
                {
                    Placement = P(rightInnerW, 16f, 8f, 28f + i * 16f), Style = keys.Note, Text = Esc(mpDesc[i]),
                });
            }
            mpCard.Children.Add(new UiNode(keys.Node("policy-allow-members"), UiNodeKind.Button)
            {
                Placement = P(160f, 24f, 8f, mpH - 32f), Style = town.AllowMembersManage ? keys.SmallChosen : keys.Small,
                Text = town.AllowMembersManage ? "Members: Allowed" : (leads ? "Leaders only" : "Locked"),
                Enabled = leads, Action = leads ? keys.Do : "", Argument = leads ? "allow-members" : "",
            });
            rightScroll.Children.Add(mpCard);
        }

        string dzBody = town.IsCityProperty
            ? "Turning off Fiefdom for this city property stops wages, shifts, and jobs inside your owned buildings here. Saved building rules and storage marks stay if you turn it back on later."
            : "Turning off Fiefdom for this outpost stops settler arrivals, shifts, wages, and town management here. Your saved rules, storage marks, and settings are kept if you turn it back on later.";
        var dzLines = WrapText(dzBody, CharsFor(rightInnerW - 32f, 0.85f)).ToList();
        float dzH = Math.Max(112f, 30f + dzLines.Count * 16f + 38f);
        var dzCard = MakeCard(keys, "setg-danger", "TOWN STATUS", Esc(town.Name), 0f, 0f, cardW, dzH);
        for (int i = 0; i < dzLines.Count; i++)
        {
            dzCard.Children.Add(new UiNode(keys.Node($"setg-dz-d-{i}"), UiNodeKind.Label)
            {
                Placement = P(rightInnerW, 16f, 8f, 28f + i * 16f), Style = keys.Note, Text = Esc(dzLines[i]),
            });
        }
        bool canStop = FiefdomSystem.LocalViewer.LeadsFaction;
        dzCard.Children.Add(new UiNode(keys.Node("window-stop"), UiNodeKind.Button)
        {
            Placement = P(176f, 24f, 8f, dzH - 32f), Style = keys.Danger,
            Text = town.IsCityProperty ? "Stop city property..." : "Stop being a town...",
            Tooltip = town.IsCityProperty
                ? (canStop ? "Turn off Fiefdom management for your owned buildings in this settlement (asks confirmation first)." : "Only faction Owner or Leaders may stop a city property.")
                : (canStop ? "Turn off Fiefdom management for this outpost (asks confirmation first)." : "Only faction Owner or Leaders may stop a town."),
            Enabled = canStop,
            Action = canStop ? keys.Do : "",
            Argument = canStop ? "ask-stop-town" : "",
        });
        rightScroll.Children.Add(dzCard);
        parent.Children.Add(rightScroll);
    }

    #endregion
}
