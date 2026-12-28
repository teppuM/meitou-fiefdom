using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Reusable floating searchable dropdown

    internal sealed record DropdownOption(
        string Key,
        string Label,
        string SubLabel = "",
        string Group = "",
        bool Selected = false,
        bool Alert = false,
        string SearchExtra = "");

    sealed class DropdownState
    {
        public required string Id;
        public required string Title;
        public required float Width;
        public required bool ShowSearch;
        public required bool KeepOpenOnPick;
        public required bool RequiresManage;
        public required Func<TownView, IReadOnlyList<DropdownOption>> BuildOptions;
        public required Action<TownView, string> OnPick;
        public string Query = "";
        public int OpenGen;
    }

    static DropdownState? s_dropdown;
    static int s_dropdownGen;

    internal static bool IsDropdownOpen => s_dropdown is not null;

    static void CloseDropdown()
    {
        s_dropdown = null;
    }

    static void OpenDropdown(
        string id,
        string title,
        float width,
        Func<TownView, IReadOnlyList<DropdownOption>> buildOptions,
        Action<TownView, string> onPick,
        bool showSearch = true,
        bool keepOpenOnPick = false,
        bool requiresManage = false)
    {
        if (s_dropdown is { Id: var cur } && cur == id)
        {
            s_dropdown = null;
            return;
        }
        s_dropdown = new DropdownState
        {
            Id = id,
            Title = title,
            Width = Math.Clamp(width, 240f, 520f),
            ShowSearch = showSearch,
            KeepOpenOnPick = keepOpenOnPick,
            RequiresManage = requiresManage,
            BuildOptions = buildOptions,
            OnPick = onPick,
            Query = "",
            OpenGen = ++s_dropdownGen,
        };
    }

    /// <summary>
    /// Filters dropdown options by case-insensitive substring match against Label, SubLabel, and Group.
    /// </summary>
    internal static List<DropdownOption> FilterDropdownOptions(IReadOnlyList<DropdownOption> options, string query)
    {
        string q = (query ?? "").Trim();
        if (q.Length == 0) return [.. options];
        var result = new List<DropdownOption>(options.Count);
        for (int i = 0; i < options.Count; i++)
        {
            var o = options[i];
            if (o.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (o.SubLabel.Length > 0 && o.SubLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
                || (o.Group.Length > 0 && o.Group.Contains(q, StringComparison.OrdinalIgnoreCase))
                || (o.SearchExtra.Length > 0 && o.SearchExtra.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(o);
            }
        }
        return result;
    }

    /// <summary>
    /// Computes clamped (X, Y, Width, Height) in layout pixels for a floating dropdown popup inside a viewport of
    /// <paramref name="viewW"/> by <paramref name="viewH"/>.
    /// </summary>
    internal static (float X, float Y, float W, float H) ComputeDropdownRect(float viewW, float viewH, float desiredW, float desiredH)
    {
        float w = Math.Min(desiredW, Math.Max(220f, viewW - 24f));
        float h = Math.Min(desiredH, Math.Max(160f, viewH - 40f));
        float x = Math.Max(12f, MathF.Floor((viewW - w) * 0.5f));
        float y = Math.Max(20f, MathF.Floor((viewH - h) * 0.5f));
        return (x, y, w, h);
    }

    /// <summary>
    /// Handles Escape key presses to dismiss open popups in priority order: floating dropdown -> confirmation dialog -> main window.
    /// </summary>
    static bool HandleKeyInput(UiKeyInput input)
    {
        if (input.Kind != UiKeyInputKind.Down || !input.Cancel) return false;
        if (s_dropdown is not null)
        {
            CloseDropdown();
            return true;
        }
        if (s_confirm is not null)
        {
            s_confirm = null;
            return true;
        }
        if (s_window is not null)
        {
            s_window = null;
            ClearTitleUiState();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Builds the floating searchable dropdown popup on <see cref="UiOverlayLayer.Popup"/> (above all scroll views and window panels).
    /// </summary>
    static UiNode BuildDropdown(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("dd-backdrop")) { Visible = false, Layer = UiOverlayLayer.Popup };
        if (s_dropdown is not { } dd || s_window is not { } window) return hidden;
        if (!FiefdomSystem.View.Details.TryGetValue(window.Town, out var town))
        {
            CloseDropdown();
            return hidden;
        }

        var allOptions = dd.BuildOptions(town);
        var filtered = FilterDropdownOptions(allOptions, dd.Query);
        bool showSearch = dd.ShowSearch || allOptions.Count >= 6;

        int distinctGroups = 0;
        string lastG = "";
        foreach (var o in filtered)
        {
            if (o.Group.Length > 0 && o.Group != lastG) { distinctGroups++; lastG = o.Group; }
        }
        float contentH = Math.Max(32f, filtered.Count * 28f + distinctGroups * 22f + 6f);
        float chromeH = 34f + (showSearch ? 32f : 4f) + 12f;
        float desiredH = Math.Min(460f, chromeH + contentH);

        var view = LayoutView(frame);
        var (x, y, w, h) = ComputeDropdownRect(view.Width, view.Height, dd.Width, desiredH);

        var root = new UiNode(keys.Node("dd-backdrop"))
        {
            Style = keys.Backdrop,
            Layer = UiOverlayLayer.Popup,
            Action = keys.Do,
            Argument = "dd-close",
        };
        var panel = new UiNode(keys.Node("dd-panel"))
        {
            Placement = P(w, h, x, y),
            Style = keys.Panel,
        };

        // Header strip with title, match count, and close button
        var head = new UiNode(keys.Node("dd-head"))
        {
            Placement = P(w - 12f, 28f, 6f, 6f),
            Style = keys.HeaderBar,
        };
        string countTxt = dd.Query.Trim().Length > 0
            ? FiefdomText.T($"{filtered.Count}/{allOptions.Count}")
            : FiefdomText.T($"{allOptions.Count}");
        head.Children.Add(new UiNode(keys.Node("dd-title"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-96f, 1f), 24f, 8f, 2f),
            Style = keys.CardTitle,
            Text = $"{HexGold}{Esc(FitText(FiefdomText.T(dd.Title), w - 104f, 0.88f))}",
        });
        head.Children.Add(new UiNode(keys.Node("dd-count"), UiNodeKind.Label)
        {
            Placement = P(52f, 24f, Right: 30f, Top: 2f),
            Style = keys.RightText,
            Text = $"{HexDim}{Esc(countTxt)}",
        });
        head.Children.Add(new UiNode(keys.Node("dd-close-btn"), UiNodeKind.Button)
        {
            Placement = P(22f, 22f, Right: 4f, Top: 3f),
            Style = keys.Small,
            Text = "X",
            Action = keys.Do,
            Argument = "dd-close",
        });
        panel.Children.Add(head);

        float listTop = 38f;
        if (showSearch)
        {
            float clearW = dd.Query.Length > 0 ? 26f : 0f;
            panel.Children.Add(new UiNode(keys.Node($"dd-search-{dd.OpenGen}"), UiNodeKind.TextBox)
            {
                Placement = P(w - 16f - clearW, 24f, 8f, listTop),
                Style = keys.Input,
                Text = dd.Query,
                Focus = true,
                MaxLength = 40,
                Action = keys.TextAction,
                Argument = "search:dd",
            });
            if (dd.Query.Length > 0)
            {
                panel.Children.Add(new UiNode(keys.Node("dd-search-clr"), UiNodeKind.Button)
                {
                    Placement = P(22f, 24f, Right: 8f, Top: listTop),
                    Style = keys.Small,
                    Text = "X",
                    Action = keys.Do,
                    Argument = "clear-search:dd",
                });
            }
            listTop += 30f;
        }

        float scrollH = Math.Max(48f, h - listTop - 8f);
        var scroll = new UiNode(keys.Node($"dd-scroll-{dd.OpenGen}"), UiNodeKind.ScrollView)
        {
            Placement = P(w - 12f, scrollH, 6f, listTop),
            Flow = UiFlow.Column,
            Gap = Px(2f),
            ScrollBar = true,
            ScrollStep = Px(28f),
        };

        if (filtered.Count == 0)
        {
            scroll.Children.Add(new UiNode(keys.Node("dd-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 26f),
                Style = keys.Note,
                Text = allOptions.Count == 0 ? "  No choices available." : "  No choices match your search.",
            });
        }
        else
        {
            float rowInnerW = Math.Max(140f, w - 34f);
            string curGroup = "";
            for (int i = 0; i < filtered.Count; i++)
            {
                var opt = filtered[i];
                if (opt.Group.Length > 0 && opt.Group != curGroup)
                {
                    curGroup = opt.Group;
                    scroll.Children.Add(new UiNode(keys.Node($"dd-grp-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f),
                        Style = keys.GroupHead,
                        Text = Esc(FiefdomText.T(curGroup).ToUpperInvariant()),
                    });
                }

                string rawFull = opt.SubLabel.Length > 0 ? $"{opt.Label} · {opt.SubLabel}" : opt.Label;
                string fit = FitText(rawFull, rowInnerW - 14f, 0.90f);
                int dot = fit.IndexOf(" · ", StringComparison.Ordinal);
                string mainHex = opt.Alert ? HexBad : opt.Selected ? HexGold : HexBright;
                string styled = dot >= 0
                    ? $"{mainHex}{Esc(fit[..dot])} {HexDim}{Esc(fit[(dot + 1)..])}"
                    : $"{mainHex}{Esc(fit)}";

                var row = new UiNode(keys.Node($"dd-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f),
                    Style = opt.Selected ? keys.RowSelected : (i % 2 == 0 ? keys.RowEven : keys.RowOdd),
                };
                row.Children.Add(new UiNode(keys.Node($"dd-opt-{i}"), UiNodeKind.Button)
                {
                    Placement = P(UiLength.Fill, 24f, 0f, 1f),
                    Style = opt.Selected ? keys.RowBtnSelected : keys.RowBtn,
                    Text = styled,
                    Tooltip = Esc(rawFull),
                    Action = keys.Do,
                    Argument = $"dd-pick:{opt.Key}",
                });
                scroll.Children.Add(row);
            }
        }

        panel.Children.Add(scroll);
        root.Children.Add(panel);
        return root;
    }

    /// <summary>
    /// Opens one of Fiefdom's floating searchable dropdowns by its specification string (<c>dd:&lt;spec&gt;</c>).
    /// </summary>
    static void OpenFiefdomDropdown(TownView town, string spec)
    {
        int colon = spec.IndexOf(':');
        string kind = colon < 0 ? spec : spec[..colon];
        string sub = colon < 0 ? "" : spec[(colon + 1)..];
        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        bool isReadOnly = kind is "switch-town" or "news-cat" or "race-filter" or "cj-baseline" or "cj-delete-preset";
        if (!isReadOnly && !canManage) return;

        switch (kind)
        {
            case "switch-town":
                OpenDropdown("switch-town", "Switch Fiefdom Town", 360f, _ =>
                {
                    var list = new List<DropdownOption>();
                    var view = FiefdomSystem.View;
                    foreach (var tv in view.Details.Values
                        .Where(t => FiefdomSystem.LocalViewer.OwnsFaction(t.OwnerFaction))
                        .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(t => t.Number))
                    {
                        int blockers = tv.HealthAlerts.Count(a => a.Severity == HealthSeverity.Blocker);
                        string resPart = tv.IsCityProperty
                            ? FiefdomText.Plural("City property · {1} resident", "City property · {1} residents", tv.Residents, tv.Residents)
                            : FiefdomText.T($"{tv.Residents}/{tv.Cap} residents");
                        string subLbl = blockers > 0
                            ? $"{resPart} · {FiefdomText.Plural("{1} blocker", "{1} blockers", blockers, blockers)}"
                            : $"{resPart} · {tv.Region}";
                        list.Add(new DropdownOption(
                            tv.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            tv.Name, subLbl, Selected: s_window?.Town == tv.Number, Alert: blockers > 0));
                    }
                    return list;
                }, (_, picked) =>
                {
                    int target = Number(picked);
                    if (target != 0 && FiefdomSystem.View.Towns.Contains(target))
                    {
                        s_window = new Window(target);
                        s_line = null;
                        s_picking = false;
                        s_creatingCustomJob = false;
                        s_presetFeedback = "";
                        ClearTitleUiState();
                    }
                }, showSearch: true);
                break;

            case "news-cat":
                OpenDropdown("news-cat", "Filter Town News", 260f, _ =>
                [
                    .. NewsCategoryLabels.Select((lbl, idx) => new DropdownOption(
                        idx.ToString(System.Globalization.CultureInfo.InvariantCulture), lbl, Selected: s_newsCat == idx)),
                ], (_, picked) => s_newsCat = Math.Clamp(Number(picked), 0, NewsCategoryLabels.Length - 1), showSearch: false);
                break;

            case "race-filter":
                OpenDropdown("race-filter", "Filter Allowed Races", 260f, _ =>
                [
                    .. RaceFilterLabels.Select((lbl, idx) => new DropdownOption(
                        idx.ToString(System.Globalization.CultureInfo.InvariantCulture), lbl, Selected: s_raceFilter == idx)),
                ], (_, picked) => s_raceFilter = Math.Clamp(Number(picked), 0, RaceFilterLabels.Length - 1), showSearch: false);
                break;

            case "batch-building":
                OpenDropdown("batch-building", "Toggle Building Boxes as Town Stock", 420f, tv =>
                {
                    var list = new List<DropdownOption>(tv.BuildingBoxes.Count);
                    foreach (var bb in tv.BuildingBoxes)
                    {
                        string state = bb.AllTownStockRule
                            ? FiefdomText.T($"All town stock ({bb.TownStockBoxes} boxes) - click for As marked")
                            : FiefdomText.T($"{bb.TownStockBoxes} town stock, {bb.PrivateBoxes} private - click to mark all");
                        list.Add(new DropdownOption(bb.SiteId, bb.Name, state, Selected: bb.AllTownStockRule));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    if (tv.BuildingBoxes.FirstOrDefault(b => b.SiteId == picked) is { } bb)
                        Send(new BatchSetTownStock(tv.Number, bb.SiteId, !bb.AllTownStockRule) { Tick = 0 });
                }, showSearch: true, keepOpenOnPick: true, requiresManage: true);
                break;

            case "steward":
                OpenDropdown("steward", "Choose Town Steward", 380f, tv =>
                {
                    var list = new List<DropdownOption>
                    {
                        new("", "None (remove steward)", "", Selected: tv.StewardId.IsNone),
                    };
                    foreach (var p in tv.People.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (p.Id.IsNone || p.Status != ResidentStatus.Normal) continue;
                        string desc = p.Post.Length > 0 ? p.Post : "Idle";
                        if (p.Tag.Length > 0) desc = $"{p.Tag} · {desc}";
                        list.Add(new DropdownOption(IdText(p.Id), p.Name, desc, Selected: p.Id == tv.StewardId, SearchExtra: p.EffectiveRawName));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var cid = picked.Length == 0 ? CharacterId.None : ParseCharId(picked);
                    Send(new AppointSteward(tv.Number, cid) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;

            case "captain":
                OpenDropdown("captain", "Choose Guard Captain", 380f, tv =>
                {
                    var list = new List<DropdownOption>
                    {
                        new("", "None (remove guard captain)", "", Selected: tv.CaptainId.IsNone),
                    };
                    foreach (var p in tv.People.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (p.Id.IsNone || p.Status != ResidentStatus.Normal) continue;
                        string desc = p.Post.Length > 0 ? p.Post : "Idle";
                        if (p.Tag.Length > 0) desc = $"{p.Tag} · {desc}";
                        list.Add(new DropdownOption(IdText(p.Id), p.Name, desc, Selected: p.Id == tv.CaptainId, SearchExtra: p.EffectiveRawName));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var cid = picked.Length == 0 ? CharacterId.None : ParseCharId(picked);
                    Send(new AppointCaptain(tv.Number, cid) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;

            case "no-steward":
                OpenDropdown("no-steward", "Prisoners With No Steward", 300f, tv =>
                [
                    new(((int)Sentence.Keep).ToString(), "Held indefinitely", "Keep caged until you decide", Selected: tv.NoStewardSentence == Sentence.Keep),
                    new(((int)Sentence.Free).ToString(), "Let go", "Release unsentenced prisoners", Selected: tv.NoStewardSentence == Sentence.Free),
                    new(((int)Sentence.Recruit).ToString(), "Attempt recruitment", "Jailors persuade prisoners to join town", Selected: tv.NoStewardSentence == Sentence.Recruit),
                    new(((int)Sentence.Enslave).ToString(), "Enslaved", "Requires Allow slavery on", Selected: tv.NoStewardSentence == Sentence.Enslave),
                    new(((int)Sentence.Execute).ToString(), "Executed", "Guards execute unsentenced prisoners", Selected: tv.NoStewardSentence == Sentence.Execute),
                ], (tv, picked) => Send(new SetTownPolicy(tv.Number, PolicyKind.NoStewardSentence, "", (byte)Number(picked)) { Tick = 0 }), showSearch: false, requiresManage: true);
                break;

            case "runaways":
                OpenDropdown("runaways", "Runaway Slaves Policy", 300f, tv =>
                [
                    new(((int)RunawayRule.BringBack).ToString(), "Brought back", "Re-cage escaping slaves", Selected: tv.Runaways == RunawayRule.BringBack),
                    new(((int)RunawayRule.LetGo).ToString(), "Let go", "Allow escaped slaves to leave", Selected: tv.Runaways == RunawayRule.LetGo),
                    new(((int)RunawayRule.Execute).ToString(), "Executed", "Execute caught runaways", Selected: tv.Runaways == RunawayRule.Execute),
                ], (tv, picked) => Send(new SetTownPolicy(tv.Number, PolicyKind.Runaways, "", (byte)Number(picked)) { Tick = 0 }), showSearch: false, requiresManage: true);
                break;

            case "free-after":
                OpenDropdown("free-after", "Slaves Go Free After", 280f, tv =>
                [
                    new("0", "Never", "Serve until manually freed", Selected: tv.FreeAfterDays == 0),
                    new("15", "15 days", "Released after 15 game days", Selected: tv.FreeAfterDays == 15),
                    new("30", "30 days", "Released after 30 game days", Selected: tv.FreeAfterDays == 30),
                ], (tv, picked) => Send(new SetTownPolicy(tv.Number, PolicyKind.FreeAfterDays, "", (byte)Number(picked)) { Tick = 0 }), showSearch: false, requiresManage: true);
                break;

            case "loot":
                OpenDropdown("loot", "Loot the Fallen", 340f, tv =>
                [
                    new(((int)LootRule.Off).ToString(), "Off", "Leave fallen hostiles untouched", Selected: tv.Loot == LootRule.Off),
                    new(((int)LootRule.Gear).ToString(), "Weapons & armor", "Strip weapons and armor into town stock", Selected: tv.Loot == LootRule.Gear),
                    new(((int)LootRule.ItemsOnly).ToString(), "Items only", "Strip items like bandages and food; leave weapons and armor", Selected: tv.Loot == LootRule.ItemsOnly),
                    new(((int)LootRule.Everything).ToString(), "Everything", "Strip all items into town stock", Selected: tv.Loot == LootRule.Everything),
                ], (tv, picked) => Send(new SetTownPolicy(tv.Number, PolicyKind.Loot, "", (byte)Number(picked)) { Tick = 0 }), showSearch: false, requiresManage: true);
                break;

            case "law":
                OpenDropdown("law", "Town Law Policy", 320f, tv =>
                [
                    .. new LawPolicy[] { LawPolicy.NotifyOnly, LawPolicy.FineAuto, LawPolicy.Exile, LawPolicy.ArrestAndCage, LawPolicy.StewardDecides }
                        .Select(lp => new DropdownOption(((int)lp).ToString(), CrimeRecord.PolicyLabel(lp), Selected: tv.Law == lp)),
                ], (tv, picked) => Send(new SetLawPolicy(tv.Number, (LawPolicy)Number(picked)) { Tick = 0 }), showSearch: false, requiresManage: true);
                break;

            case "trader-dest":
                OpenDropdown("trader-dest", "Choose Caravan Destination", 400f, tv =>
                {
                    var list = new List<DropdownOption>
                    {
                        new("", "Nearest friendly town (automatic)", "Picks closest friendly market", Group: "Default", Selected: string.IsNullOrEmpty(tv.TraderDestination)),
                    };
                    foreach (var tt in tv.TradeTowns)
                    {
                        bool isSupply = FiefdomSystem.IsPlayerTownDestination(tt.Id, out _);
                        string grp = isSupply ? "Your towns (supply route)" : "Friendly NPC towns";
                        string subLbl = isSupply ? FiefdomText.T($"Inter-town supply · {tt.Distance}m")
                            : (tt.Region.Length > 0 ? FiefdomText.T($"{tt.Region} · {tt.Distance}m") : FiefdomText.T($"{tt.Distance}m"));
                        list.Add(new DropdownOption(tt.Id, tt.Name, subLbl, Group: grp, Selected: tv.TraderDestination == tt.Id));
                    }
                    return list;
                }, (tv, picked) => Send(new SetTraderDestination(tv.Number, picked) { Tick = 0 }), showSearch: true, requiresManage: true);
                break;

            case "caravan-route":
            {
                int num = Number(sub);
                OpenDropdown($"caravan-route:{num}", FiefdomText.T($"Caravan {num} Route"), 400f, tv =>
                {
                    var line = tv.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader);
                    var cv = line?.Caravans.FirstOrDefault(c => c.Number == num);
                    string curDest = cv?.Destination ?? "";
                    var list = new List<DropdownOption>
                    {
                        new("", "Use town default destination", "Follows town caravan setting", Group: "Default", Selected: curDest.Length == 0),
                    };
                    foreach (var tt in tv.TradeTowns)
                    {
                        bool isSupply = FiefdomSystem.IsPlayerTownDestination(tt.Id, out _);
                        string grp = isSupply ? "Your towns (supply route)" : "Friendly NPC towns";
                        string subLbl = isSupply ? FiefdomText.T($"Supply into town stock · {tt.Distance}m")
                            : (tt.Region.Length > 0 ? FiefdomText.T($"{tt.Region} · {tt.Distance}m") : FiefdomText.T($"{tt.Distance}m"));
                        list.Add(new DropdownOption(tt.Id, tt.Name, subLbl, Group: grp, Selected: curDest == tt.Id));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var line = tv.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader);
                    var cv = line?.Caravans.FirstOrDefault(c => c.Number == num);
                    var ret = FiefdomSystem.IsPlayerTownDestination(picked, out _) ? (cv?.ReturnGoods ?? Goods.None) : Goods.None;
                    Send(new SetCaravanRoute(tv.Number, num, picked, ret) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;
            }

            case "caravan-return":
            {
                int num = Number(sub);
                OpenDropdown($"caravan-return:{num}", FiefdomText.T($"Caravan {num} Backhaul Goods"), 340f, tv =>
                {
                    var line = tv.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader);
                    var cv = line?.Caravans.FirstOrDefault(c => c.Number == num);
                    var cur = cv?.ReturnGoods ?? Goods.None;
                    var list = new List<DropdownOption>
                    {
                        new("none", "No backhaul (one-way supply)", "Returns empty after delivery", Selected: cur == Goods.None),
                        new("all", "All surplus goods", "Brings back any surplus above reserve", Selected: cur == FiefdomSystem.DefaultTraderGoods),
                    };
                    Goods[] kinds = [Goods.Food, Goods.Medicine, Goods.Drugs, Goods.Weapons, Goods.Armour, Goods.Bags, Goods.Robotics, Goods.Other];
                    foreach (var k in kinds)
                    {
                        bool on = (cur & k) != 0;
                        list.Add(new DropdownOption(((int)k).ToString(), GoodsName(k), on ? "Included (click to remove)" : "Excluded (click to include)",
                            Group: "Toggle category", Selected: on));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var line = tv.Lines.FirstOrDefault(l => l.Kind == PostKind.Trader);
                    var cv = line?.Caravans.FirstOrDefault(c => c.Number == num);
                    if (cv is null) return;
                    string effDest = cv.Destination.Length > 0 ? cv.Destination : tv.TraderDestination;
                    Goods next = picked == "none" ? Goods.None
                        : picked == "all" ? FiefdomSystem.DefaultTraderGoods
                        : (cv.ReturnGoods ^ (Goods)Number(picked));
                    Send(new SetCaravanRoute(tv.Number, num, effDest, next) { Tick = 0 });
                }, showSearch: false, requiresManage: true);
                break;
            }

            case "transfer-prisoner":
            {
                int idx = Number(sub);
                OpenDropdown($"transfer-prisoner:{idx}", "Transfer Prisoner to Camp", 380f, tv =>
                {
                    if (Pick(tv.Prisoners, idx) is not { } pr) return [];
                    var list = new List<DropdownOption>();
                    if (pr.TransferTo.Length > 0 && !pr.TransferTo.StartsWith("In transit", StringComparison.Ordinal))
                        list.Add(new DropdownOption("", "Cancel transfer", FiefdomText.T($"Currently queued: {pr.TransferTo}"), Selected: false));
                    foreach (var st in tv.SisterTowns)
                    {
                        string cages = st.FreeCages > 0 ? FiefdomText.T($"{st.FreeCages} free cage(s) · {st.Distance}m") : FiefdomText.T($"No free cages · {st.Distance}m");
                        list.Add(new DropdownOption(st.Key, st.Name, cages, Alert: st.FreeCages == 0));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    if (Pick(tv.Prisoners, idx) is { } pr)
                        Send(new SetCaptiveTransfer(tv.Number, pr.Id, picked, pr.LastingId) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;
            }

            case "transfer-slave":
            {
                int idx = Number(sub);
                OpenDropdown($"transfer-slave:{idx}", "Transfer Slave to Camp", 380f, tv =>
                {
                    if (Pick(tv.Slaves, idx) is not { } sl) return [];
                    var list = new List<DropdownOption>();
                    if (sl.TransferTo.Length > 0 && !sl.TransferTo.StartsWith("In transit", StringComparison.Ordinal))
                        list.Add(new DropdownOption("", "Cancel transfer", FiefdomText.T($"Currently queued: {sl.TransferTo}"), Selected: false));
                    foreach (var st in tv.SisterTowns)
                    {
                        string cages = st.FreeCages > 0 ? FiefdomText.T($"{st.FreeCages} free cage(s) · {st.Distance}m") : FiefdomText.T($"No free cages · {st.Distance}m");
                        list.Add(new DropdownOption(st.Key, st.Name, cages, Alert: st.FreeCages == 0));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    if (Pick(tv.Slaves, idx) is { } sl)
                        Send(new SetCaptiveTransfer(tv.Number, sl.Id, picked, sl.LastingId) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;
            }

            case "overflow-prison":
                OpenDropdown("overflow-prison", "Overflow Prison Camp", 380f, tv =>
                {
                    var list = new List<DropdownOption>
                    {
                        new("", "Disabled (keep locally)", "Do not auto-transfer overflow prisoners", Selected: tv.OverflowPrisonerTown.Length == 0),
                    };
                    foreach (var st in tv.SisterTowns)
                    {
                        string cages = st.FreeCages > 0 ? FiefdomText.T($"{st.FreeCages} free cage(s) · {st.Distance}m") : FiefdomText.T($"No free cages · {st.Distance}m");
                        list.Add(new DropdownOption(st.Key, st.Name, cages, Selected: tv.OverflowPrisonerTown == st.Key, Alert: st.FreeCages == 0));
                    }
                    return list;
                }, (tv, picked) => Send(new SetOverflowPrisonerTown(tv.Number, picked) { Tick = 0 }), showSearch: true, requiresManage: true);
                break;

            case "relocate-resident":
            {
                int idx = Number(sub);
                OpenDropdown($"relocate-resident:{idx}", "Relocate Resident", 390f, tv =>
                {
                    if (Pick(tv.People, idx) is not { } p) return [];
                    var list = new List<DropdownOption>();
                    if (p.RelocateTo.Length > 0)
                        list.Add(new DropdownOption("", "Cancel relocation", FiefdomText.T($"Currently moving to {p.RelocateTo}"), Selected: false));
                    foreach (var opt in tv.RelocateTowns)
                    {
                        string kindWord = opt.IsCityProperty ? FiefdomText.T("City property") : FiefdomText.T("Outpost");
                        if (p.IsRobot)
                        {
                            string subLbl = FiefdomText.T($"{kindWord} · {opt.Residents}/{opt.Cap} cap · {opt.Distance}m");
                            list.Add(new DropdownOption(opt.Key, opt.Name, subLbl, Alert: opt.Residents >= opt.Cap));
                        }
                        else
                        {
                            string subLbl = FiefdomText.T($"{kindWord} · {opt.FreeBeds} free bed(s) · {opt.Residents}/{opt.Cap} cap · {opt.Distance}m");
                            list.Add(new DropdownOption(opt.Key, opt.Name, subLbl, Alert: opt.FreeBeds <= 0 || opt.Residents >= opt.Cap));
                        }
                    }
                    return list;
                }, (tv, picked) =>
                {
                    if (Pick(tv.People, idx) is { } p)
                        Send(new RelocateResident(tv.Number, p.Id, picked, p.LastingId) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;
            }

            case "patrol-road":
            {
                int holderIdx = Number(sub);
                OpenDropdown($"patrol-road:{holderIdx}", "Choose Road Patrol Destination", 400f, tv =>
                {
                    var line = ActiveLine(tv);
                    int groupNum = line is not null && Pick(line.Holders, holderIdx) is { } hh ? hh.Group : 0;
                    string curRoad = line?.Patrols.FirstOrDefault(p => p.Number == groupNum)?.Road ?? "";
                    var list = new List<DropdownOption>
                    {
                        new("", "No road (hold at home)", "", Group: "Default", Selected: string.IsNullOrEmpty(curRoad)),
                    };
                    foreach (var tt in tv.TradeTowns)
                    {
                        bool isOwn = FiefdomSystem.IsPlayerTownDestination(tt.Id, out _);
                        string grp = isOwn ? "Your settlements" : "Friendly NPC towns";
                        string reg = isOwn ? FiefdomText.T(tt.Region) : tt.Region;
                        string subLbl = reg.Length > 0 ? FiefdomText.T($"{reg} · {tt.Distance}m") : FiefdomText.T($"{tt.Distance}m");
                        list.Add(new DropdownOption(tt.Id, tt.Name, subLbl, Group: grp, Selected: curRoad == tt.Id));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var line = ActiveLine(tv);
                    if (line is not null && Pick(line.Holders, holderIdx) is { Group: > 0 } hh)
                        Send(new SetPatrolRoad(tv.Number, hh.Group, picked) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;
            }

            case "work-assign":
                OpenDropdown("work-assign", "Assign to Post", 400f, tv =>
                {
                    var line = ActiveLine(tv);
                    if (line is null) return [];
                    bool isAnimal = line.Kind is PostKind.AnimalRole or PostKind.AnimalOffer;
                    var list = new List<DropdownOption>();
                    if (isAnimal)
                    {
                        bool packLine = line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal);
                        for (int i = 0; i < tv.FreeAnimals.Count; i++)
                        {
                            var a = tv.FreeAnimals[i];
                            string subLbl = packLine ? $"{a.Race}{(a.HasBackpack ? " · backpack" : " · needs backpack")}" : a.Race;
                            list.Add(new DropdownOption($"a:{i}", a.Name, subLbl));
                        }
                    }
                    else
                    {
                        for (int i = 0; i < tv.Unposted.Count; i++)
                        {
                            var p = tv.Unposted[i];
                            bool ok = line.SexRule switch
                            {
                                WorkSexRule.MenOnly => p.TwoSexes && !p.Female,
                                WorkSexRule.WomenOnly => p.TwoSexes && p.Female,
                                _ => true,
                            };
                            if (!ok) continue;
                            list.Add(new DropdownOption($"p:{i}", p.Name, p.Tag, SearchExtra: p.EffectiveRawName));
                        }
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var line = ActiveLine(tv);
                    if (line is null) return;
                    if (picked.StartsWith("a:", StringComparison.Ordinal) && Pick(tv.FreeAnimals, Number(picked[2..])) is { } animal)
                        Send(new AddWorker(tv.Number, line.Key, animal.Id) { Tick = 0 });
                    else if (picked.StartsWith("p:", StringComparison.Ordinal) && Pick(tv.Unposted, Number(picked[2..])) is { } person)
                        Send(new AddWorker(tv.Number, line.Key, person.Id) { Tick = 0 });
                }, showSearch: true, requiresManage: true);
                break;

            case "cj-baseline":
                OpenDropdown("cj-baseline", "Choose Custom Job Baseline", 420f, tv =>
                {
                    var list = new List<DropdownOption>(tv.CustomJobBaselines.Count);
                    foreach (var b in tv.CustomJobBaselines)
                        list.Add(new DropdownOption(b.Key, b.Label, Selected: s_newCustomBaseline == b.Key));
                    return list;
                }, (tv, picked) =>
                {
                    s_newCustomBaseline = picked;
                    if (string.IsNullOrWhiteSpace(s_newCustomName) && picked.Length > 0)
                    {
                        var bl = tv.CustomJobBaselines.FirstOrDefault(b => b.Key == picked);
                        if (bl is not null)
                        {
                            string suggested = bl.Label.StartsWith("Copy: ", StringComparison.Ordinal) ? bl.Label[6..]
                                : bl.Label.StartsWith("Copy custom: ", StringComparison.Ordinal) ? bl.Label[13..]
                                : bl.Label;
                            int paren = suggested.IndexOf(" (", StringComparison.Ordinal);
                            if (paren > 0) suggested = suggested[..paren];
                            s_newCustomName = suggested.Length > 36 ? suggested[..36].Trim() : suggested.Trim();
                        }
                    }
                }, showSearch: true);
                break;

            case "cj-add-duty":
                OpenDropdown("cj-add-duty", "Add Duty to Custom Job", 440f, tv =>
                {
                    var cj = ActiveLine(tv)?.CustomJob;
                    if (cj is null) return [];
                    var list = new List<DropdownOption>();
                    foreach (var k in CustomDuty.AllTownWide)
                    {
                        if (tv.IsCityProperty && !FiefdomSystem.IsAllowedCityCustomDuty(k)) continue;
                        bool has = cj.Duties.Any(d => d.Kind == k);
                        list.Add(new DropdownOption($"tw:{(int)k}", CustomDuty.TownWideLabel(k), has ? "Already added" : "", Group: "Town-wide duties", Selected: has));
                    }
                    for (int i = 0; i < tv.CustomDutyOptions.Count; i++)
                    {
                        var opt = tv.CustomDutyOptions[i];
                        if (opt.Kind != CustomDutyKind.Bodyguard) continue;
                        bool has = cj.Duties.Any(d => d.Kind == opt.Kind && d.Site == opt.Site && d.Offer == opt.Offer);
                        list.Add(new DropdownOption($"opt:{i}", opt.Label, has ? "Already added" : "", Group: "Bodyguard (specific person)", Selected: has));
                    }
                    for (int i = 0; i < tv.CustomDutyOptions.Count; i++)
                    {
                        var opt = tv.CustomDutyOptions[i];
                        if (opt.Kind == CustomDutyKind.Bodyguard) continue;
                        bool has = cj.Duties.Any(d => d.Kind == opt.Kind && d.Site == opt.Site && d.Offer == opt.Offer);
                        list.Add(new DropdownOption($"opt:{i}", opt.Label, has ? "Already added" : "", Group: "Town buildings & posts", Selected: has));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var cj = ActiveLine(tv)?.CustomJob;
                    if (cj is null) return;
                    if (picked.StartsWith("tw:", StringComparison.Ordinal))
                        Send(new AddCustomJobDuty(cj.Id, (CustomDutyKind)Number(picked[3..]), "", 0) { Tick = 0 });
                    else if (picked.StartsWith("opt:", StringComparison.Ordinal) && Pick(tv.CustomDutyOptions, Number(picked[4..])) is { } opt)
                        Send(new AddCustomJobDuty(cj.Id, opt.Kind, opt.Site, opt.Offer) { Tick = 0 });
                }, showSearch: true, keepOpenOnPick: true, requiresManage: true);
                break;

            case "cj-load-preset":
                OpenDropdown("cj-load-preset", "Create Custom Job From Preset", 420f, _ =>
                {
                    var presets = CustomJobPresets.LoadAll();
                    var list = new List<DropdownOption>(presets.Count);
                    foreach (var pr in presets)
                    {
                        string subLbl = FiefdomText.T($"{pr.Duties.Count} duties{(pr.Capacity > 0 ? $" · cap {pr.Capacity}" : "")}{(pr.GuardClass ? " · guard" : "")}");
                        list.Add(new DropdownOption(pr.Name, pr.Name, subLbl));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    var pr = CustomJobPresets.LoadAll().FirstOrDefault(p => string.Equals(p.Name, picked, StringComparison.OrdinalIgnoreCase));
                    if (pr is not null)
                    {
                        Send(new ApplyCustomJobPreset(tv.Number, pr.Name, pr.Capacity, pr.GuardClass, pr.StewardFills, pr.Duties) { Tick = 0 });
                        s_creatingCustomJob = false;
                    }
                }, showSearch: true, requiresManage: true);
                break;

            case "cj-delete-preset":
                OpenDropdown("cj-delete-preset", "Delete Saved Preset", 380f, _ =>
                {
                    var presets = CustomJobPresets.LoadAll();
                    var list = new List<DropdownOption>(presets.Count);
                    foreach (var pr in presets)
                        list.Add(new DropdownOption(pr.Name, pr.Name, FiefdomText.T($"{pr.Duties.Count} duties"), Alert: true));
                    return list;
                }, (_, picked) => CustomJobPresets.Delete(picked), showSearch: true);
                break;

            case "bed-owner":
            {
                int bedIdx = Number(sub);
                OpenDropdown($"bed-owner:{bedIdx}", "Assign Bed Owners (click to toggle)", 380f, tv =>
                {
                    if (bedIdx < 0 || bedIdx >= tv.TownBeds.Count) return [];
                    var bed = tv.TownBeds[bedIdx];
                    var assigned = new HashSet<ulong>(bed.Owners.Select(o => o.Id));
                    var list = new List<DropdownOption>(tv.BedEligibleResidents.Count);
                    foreach (var (rid, rname) in tv.BedEligibleResidents)
                    {
                        bool on = assigned.Contains(rid);
                        list.Add(new DropdownOption(rid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            $"{(on ? "[x] " : "[ ] ")}{rname}", on ? "Assigned" : "", Selected: on));
                    }
                    return list;
                }, (tv, picked) =>
                {
                    if (bedIdx >= 0 && bedIdx < tv.TownBeds.Count && ulong.TryParse(picked, out ulong rid))
                        Send(new ToggleBedOwner(tv.TownBeds[bedIdx].Site, rid) { Tick = 0 });
                }, showSearch: true, keepOpenOnPick: true, requiresManage: true);
                break;
            }

            case "prisoner-sentence":
            {
                int pIdx = Number(sub);
                OpenDropdown($"prisoner-sentence:{pIdx}", "Choose Prisoner Sentence", 320f, tv =>
                {
                    if (pIdx < 0 || pIdx >= tv.Prisoners.Count) return [];
                    var pr = tv.Prisoners[pIdx];
                    return
                    [
                        new(((int)Sentence.None).ToString(), "Town decides", "Steward or town policy decides", Selected: !pr.ByPlayer),
                        new(((int)Sentence.Keep).ToString(), "Hold indefinitely", "Keep caged until changed", Selected: pr.ByPlayer && pr.Sentence == Sentence.Keep),
                        new(((int)Sentence.Recruit).ToString(), "Attempt recruitment", pr.RecruitStatus.Length > 0 ? pr.RecruitStatus : "Jailors persuade prisoner to join town", Selected: pr.ByPlayer && pr.Sentence == Sentence.Recruit),
                        new(((int)Sentence.Enslave).ToString(), "Enslave", tv.EnslavePrisoners ? "Jailors enslave this prisoner" : "Slavery is off in Law & Defense", Selected: pr.ByPlayer && pr.Sentence == Sentence.Enslave),
                        new(((int)Sentence.Free).ToString(), "Let go", "Release immediately", Selected: pr.ByPlayer && pr.Sentence == Sentence.Free),
                        new(((int)Sentence.Execute).ToString(), "Execute", "Guards carry out execution", Selected: pr.ByPlayer && pr.Sentence == Sentence.Execute, Alert: true),
                    ];
                }, (tv, picked) =>
                {
                    if (pIdx >= 0 && pIdx < tv.Prisoners.Count)
                        Send(new SetSentence(tv.Number, tv.Prisoners[pIdx].Id, (Sentence)Number(picked)) { Tick = 0 });
                }, showSearch: false, requiresManage: true);
                break;
            }

            case "incinerate-grade":
                OpenDropdown("incinerate-grade", "Max Incinerator Gear Quality", 320f, tv =>
                [
                    .. Enumerable.Range(0, 6).Select(g => new DropdownOption(
                        g.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        FiefdomSystem.GradeBucketLabel((byte)g),
                        g == 0 ? "Lowest tier only" : FiefdomText.T($"Up to {FiefdomSystem.GradeBucketLabel((byte)g)}"),
                        Selected: tv.IncinerateMaxGrade == g)),
                ], (tv, picked) =>
                    Send(new SetIncinerateFilter(tv.Number, tv.IncinerateCategories, (byte)Math.Clamp(Number(picked), 0, 5)) { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;

            case "disposal-boxes":
                OpenDropdown("disposal-boxes", "Item Furnace Disposal Boxes", 400f, tv =>
                {
                    var list = new List<DropdownOption>(tv.DisposalBoxes.Count);
                    foreach (var db in tv.DisposalBoxes)
                    {
                        list.Add(new DropdownOption(
                            db.SiteId,
                            $"{(db.IsDisposal ? "[x] " : "[ ] ")}{db.Name}",
                            db.IsDisposal ? "Disposal box (excluded from Town Stock)" : "Normal container",
                            Selected: db.IsDisposal));
                    }
                    return list;
                }, (tv, picked) => Send(new ToggleDisposalBox(tv.Number, picked) { Tick = 0 }),
                showSearch: true, keepOpenOnPick: true, requiresManage: true);
                break;

            case "reserve-cat":
                OpenDropdown("reserve-cat", "Category Reserve Floors", 360f, tv =>
                {
                    var list = new List<DropdownOption>(FiefdomSystem.AllReserveCategoryKeys.Length);
                    foreach (string ck in FiefdomSystem.AllReserveCategoryKeys)
                    {
                        int cur = tv.CategoryReserveFloors.GetValueOrDefault(ck);
                        list.Add(new DropdownOption(ck, FiefdomSystem.ReserveCategoryDisplayLabel(ck),
                            cur > 0 ? FiefdomText.T($"Floor: >= {cur}") : "Auto (town needs)", Selected: cur > 0));
                    }
                    return list;
                }, (tv, picked) => OpenFiefdomDropdown(tv, $"reserve-floor:c:{picked}"),
                showSearch: false, requiresManage: true);
                break;

            case "reserve-floor":
            {
                int sep = sub.IndexOf(':');
                if (sep <= 0 || sep + 1 >= sub.Length) break;
                bool isCat = sub[..sep] == "c";
                string key = sub[(sep + 1)..];
                OpenDropdown($"reserve-floor:{sub}", "Set Reserve Floor", 320f, tv =>
                {
                    int cur = isCat
                        ? tv.CategoryReserveFloors.GetValueOrDefault(key)
                        : (tv.StockReserves.FirstOrDefault(r => !r.IsCategory && r.Key == key)?.CustomFloor ?? 0);
                    var list = new List<DropdownOption>
                    {
                        new("0", "Auto (use town needs)", "Clear custom minimum floor", Selected: cur == 0),
                    };
                    if (cur > 0)
                    {
                        list.Add(new DropdownOption(Math.Max(0, cur - 10).ToString(), "-10", FiefdomText.T($"Set to {Math.Max(0, cur - 10)}")));
                        list.Add(new DropdownOption(Math.Max(0, cur - 1).ToString(), "-1", FiefdomText.T($"Set to {Math.Max(0, cur - 1)}")));
                        list.Add(new DropdownOption(Math.Min(99999, cur + 1).ToString(), "+1", FiefdomText.T($"Set to {Math.Min(99999, cur + 1)}")));
                        list.Add(new DropdownOption(Math.Min(99999, cur + 10).ToString(), "+10", FiefdomText.T($"Set to {Math.Min(99999, cur + 10)}")));
                    }
                    foreach (int preset in new[] { 5, 10, 25, 50, 100, 250, 500, 1000 })
                        list.Add(new DropdownOption(preset.ToString(), FiefdomText.T($"Keep {preset}"), FiefdomText.T($"Never sell or export below {preset}"), Selected: cur == preset));
                    return list;
                }, (tv, picked) => Send(new SetReserveFloor(tv.Number, isCat, key, Math.Clamp(Number(picked), 0, 99999)) { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;
            }

            case "trader-wep-grade":
                OpenDropdown("trader-wep-grade", "Max Caravan Weapon Quality", 320f, tv =>
                [
                    .. Enumerable.Range(0, 6).Select(g => new DropdownOption(
                        g.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        FiefdomSystem.GradeBucketLabel((byte)g),
                        g == 5 ? "All weapon grades allowed" : FiefdomText.T($"Up to {FiefdomSystem.GradeBucketLabel((byte)g)}"),
                        Selected: tv.TraderMaxWeaponGrade == g)),
                ], (tv, picked) => Send(new SetTraderQualityCap(tv.Number, false, (byte)Math.Clamp(Number(picked), 0, 5)) { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;

            case "trader-arm-grade":
                OpenDropdown("trader-arm-grade", "Max Caravan Armor Quality", 320f, tv =>
                [
                    .. Enumerable.Range(0, 6).Select(g => new DropdownOption(
                        g.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        FiefdomSystem.GradeBucketLabel((byte)g),
                        g == 5 ? "All armor grades allowed" : FiefdomText.T($"Up to {FiefdomSystem.GradeBucketLabel((byte)g)}"),
                        Selected: tv.TraderMaxArmourGrade == g)),
                ], (tv, picked) => Send(new SetTraderQualityCap(tv.Number, true, (byte)Math.Clamp(Number(picked), 0, 5)) { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;

            case "prison-camp-mode":
                OpenDropdown("prison-camp-mode", "Prisoner Camp Mode", 360f, tv =>
                [
                    new("0", "Overflow only", "Keep local cages until nearly full (<=1 free)", Selected: !tv.ForwardAllPrisoners),
                    new("1", "Forward all captives", "Continuously send eligible prisoners and slaves to camp", Selected: tv.ForwardAllPrisoners),
                ], (tv, picked) => Send(new SetPrisonerConvoyRules(tv.Number, tv.PrisonerConvoyMinBatch, picked == "1") { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;

            case "prison-convoy-batch":
                OpenDropdown("prison-convoy-batch", "Prisoner Convoy Minimum Batch", 340f, tv =>
                [
                    .. new[] { 1, 2, 3, 4, 6, 8, 12, 16 }.Select(b => new DropdownOption(
                        b.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        FiefdomText.T($"{b} captive(s)"),
                        b == 1 ? "Depart as soon as 1 captive is ready" : FiefdomText.T($"Wait for at least {b} captives and {b} free cages"),
                        Selected: tv.PrisonerConvoyMinBatch == b)),
                ], (tv, picked) => Send(new SetPrisonerConvoyRules(tv.Number, Math.Clamp(Number(picked), 1, 16), tv.ForwardAllPrisoners) { Tick = 0 }),
                showSearch: false, requiresManage: true);
                break;
        }
    }

    static CharacterId ParseCharId(string text)
    {
        int dot = text.IndexOf('.');
        if (dot <= 0) return CharacterId.None;
        return int.TryParse(text[..dot], out int slot) && int.TryParse(text[(dot + 1)..], out int gen)
            ? new CharacterId(slot, gen)
            : CharacterId.None;
    }

    #endregion
}
