using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AuraLife.Windows;

public partial class SettingsWindow
{
    private string _memTab = "事实";
    // 生命页 7 个 tab（对齐 web views/life.js）
    private string _lifeTab = "总览";
    // 器官设置表单正在编辑的器官 id；非空时替代器官列表显示
    private string? _organSettingsId;

    private const double BarWidth = 420;

    private static string N(JsonNode? n) => n is null ? "—" : n.ToString();

    // 生命页数值统一 1 位小数
    private static string F1(JsonNode? n, string fallback = "—")
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.0", CultureInfo.InvariantCulture);
            if (v.TryGetValue<long>(out var l)) return ((double)l).ToString("0.0", CultureInfo.InvariantCulture);
        }
        return fallback;
    }

    // web format.js fmtClock
    private static string FmtClock(long ms) =>
        ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("HH:mm") : "";

    // web format.js fmtDay：今天 HH:MM，否则 M月D日 HH:MM
    private static string FmtDayClock(long ms)
    {
        if (ms <= 0) return "—";
        var t = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
        var head = t.Date == DateTime.Today ? "今天 " : $"{t.Month}月{t.Day}日 ";
        return head + t.ToString("HH:mm");
    }

    private static string ClipText(string s, int max) =>
        s.Length > max ? s[..max] : s;

    // tab 条：当前项高亮（记忆页/生命页共用）
    private WrapPanel TabBar(string current, IReadOnlyList<string> tabs, Func<string, Task> onPick)
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 12) };
        foreach (var t in tabs)
        {
            var on = t == current;
            var b = new Button
            {
                Content = t,
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 76,
                Height = 32,
            };
            if (on) b.Background = Theme.Brush("Accent");
            else b.Style = (Style)Application.Current.FindResource("GhostButton");
            var name = t;
            b.Click += (_, _) => _ = onPick(name);
            bar.Children.Add(b);
        }
        return bar;
    }

    private async Task RunTestAsync(string what, string okText)
    {
        var r = await _api.PostSlow("api/test", new JsonObject { ["what"] = what });
        if (Ok(r)) Say(S(r["message"]) is { Length: > 0 } m ? m : okText);
        else Bad(Reason(r, "测试失败"));
    }

    private async Task BuildSpaceAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        var r = await _api.Get("api/diary");
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取记录"));
            return;
        }
        var entries = Arr(r["entries"]) ?? new JsonArray();
        var stats = Obj(r["stats"]) ?? new JsonObject();
        var head = $"共 {L(stats["total"], entries.Count)} 篇 · 今天 {L(stats["today"])} 篇";
        var planned = L(stats["planned"]);
        if (planned > 0) head += $" · 计划 {planned} 篇";
        HeadStat(head);

        if (entries.Count == 0)
        {
            AddCard("空间", Text("还没有记录。", dim: true));
            return;
        }

        foreach (var it in entries)
        {
            if (Obj(it) is not { } entry) continue;
            var id = S(entry["id"]);
            var card = new StackPanel();

            var input = new TextBox
            {
                Margin = new Thickness(0, 6, 8, 0),
                MinWidth = 200,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var send = new Button
            {
                Content = "留言",
                MinWidth = 64,
                Height = 30,
                Margin = new Thickness(0, 6, 0, 0),
            };
            var sendRow = new DockPanel();
            DockPanel.SetDock(send, Dock.Right);
            sendRow.Children.Add(send);
            sendRow.Children.Add(input);

            var headRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var hsp = new StackPanel { Orientation = Orientation.Horizontal };
            hsp.Children.Add(new TextBlock
            {
                Text = DiaryTime(L(entry["at"])),
                FontSize = 11.5,
                Foreground = Theme.Brush("Dim"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (S(entry["visibility"], "all") == "self")
            {
                hsp.Children.Add(new TextBlock
                {
                    Text = "仅主人可见",
                    FontSize = 11,
                    Foreground = Theme.Brush("Dim"),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            headRow.Children.Add(hsp);
            card.Children.Add(headRow);
            card.Children.Add(Text(S(entry["text"]), size: 13.5));

            var comments = Arr(entry["comments"]) ?? new JsonArray();
            if (comments.Count == 0) card.Children.Add(Text("还没有留言", dim: true, size: 11));
            foreach (var c in comments)
            {
                if (Obj(c) is not { } cm) continue;
                card.Children.Add(CommentBlock(cm, id, S(cm["id"]), false));
                foreach (var rp in Arr(cm["replies"]) ?? new JsonArray())
                {
                    if (Obj(rp) is not { } rv) continue;
                    card.Children.Add(CommentBlock(rv, id, S(cm["id"]), true));
                }
            }

            card.Children.Add(sendRow);

            async Task PostComment()
            {
                var text = input.Text.Trim();
                if (text.Length == 0) return;
                var pr = await _api.Post("api/diary/comment", new JsonObject
                {
                    ["entryId"] = id,
                    ["text"] = text,
                });
                if (Ok(pr))
                {
                    // 发完重载本页看新留言
                    Say("已留言");
                    await BuildSpaceAsync();
                }
                else Bad(Reason(pr, "留言失败"));
            }

            send.Click += async (_, _) => await PostComment();
            input.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
                {
                    e.Handled = true;
                    await PostComment();
                }
            };

            AddCard(null, card);
        }
    }

    private FrameworkElement CommentBlock(JsonObject cm, string entryId, string commentId, bool indent)
    {
        var wrap = new StackPanel { Margin = new Thickness(indent ? 22 : 0, 4, 0, 4) };
        var line = new DockPanel();

        var replyInput = new TextBox
        {
            Margin = new Thickness(0, 4, 8, 0),
            MinWidth = 200,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var replySend = new Button
        {
            Content = "留言",
            MinWidth = 64,
            Height = 30,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var replyRow = new DockPanel { Visibility = Visibility.Collapsed };
        DockPanel.SetDock(replySend, Dock.Right);
        replyRow.Children.Add(replySend);
        replyRow.Children.Add(replyInput);

        async Task PostReply()
        {
            var t = replyInput.Text.Trim();
            if (t.Length == 0) return;
            var pr = await _api.Post("api/diary/reply", new JsonObject
            {
                ["entryId"] = entryId,
                ["commentId"] = commentId,
                ["text"] = t,
            });
            if (Ok(pr))
            {
                Say("已留言");
                await BuildSpaceAsync();
            }
            else Bad(Reason(pr, "留言失败"));
        }
        replySend.Click += async (_, _) => await PostReply();
        replyInput.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                await PostReply();
            }
        };

        var reply = IconBtn("\u21A9", "回复", font: new FontFamily("Segoe UI Symbol"),
            action: () =>
            {
                replyRow.Visibility = replyRow.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                if (replyRow.Visibility == Visibility.Visible) replyInput.Focus();
                return Task.CompletedTask;
            });
        DockPanel.SetDock(reply, Dock.Right);
        line.Children.Add(reply);

        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(new System.Windows.Documents.Run(S(cm["name"], S(cm["from"])))
        {
            FontSize = 12,
            Foreground = Theme.Brush("Fg"),
            FontWeight = FontWeights.SemiBold,
        });
        text.Inlines.Add(new System.Windows.Documents.Run("  " + S(cm["text"]))
        {
            FontSize = 12.5,
            Foreground = Theme.Brush("Fg"),
        });
        text.Inlines.Add(new System.Windows.Documents.Run("  " + Fmt(L(cm["at"])))
        {
            FontSize = 10.5,
            Foreground = Theme.Brush("Dim"),
        });
        line.Children.Add(text);
        wrap.Children.Add(line);
        wrap.Children.Add(replyRow);
        return wrap;
    }

    private static string DiaryTime(long ms)
    {
        if (ms <= 0) return "—";
        var t = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
        var today = DateTimeOffset.Now.ToLocalTime().Date;
        var d = t.Date;
        var head = d == today ? "今天" : d == today.AddDays(-1) ? "昨天" : $"{t.Month}月{t.Day}日";
        return $"{head} {t:HH:mm}";
    }

    // ============ 生命页（7 tab，对齐 web views/life.js） ============

    private async Task BuildMoodAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        // 器官设置表单：替代 tab + 列表
        if (_organSettingsId is { Length: > 0 })
        {
            await RenderOrganSettingsAsync(_organSettingsId);
            return;
        }

        var tabs = new[] { "总览", "闹钟", "内分泌", "身体", "执念", "人格", "器官" };
        Body.Children.Add(TabBar(_lifeTab, tabs, t =>
        {
            _lifeTab = t;
            return BuildMoodAsync();
        }));

        // 器官 / 执念各自独立接口，不依赖 /api/life
        if (_lifeTab == "器官") { await RenderOrgansAsync(); return; }
        if (_lifeTab == "执念") { await RenderWishesAsync(); return; }

        var r = await _api.Get("api/life");
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取生命状态"));
            return;
        }

        switch (_lifeTab)
        {
            case "闹钟":
                RenderAlarms(r);
                break;
            case "内分泌":
                RenderChemistry(r);
                break;
            case "身体":
                RenderBody(r);
                break;
            case "人格":
                await RenderPersonaAsync(r);
                break;
            default:
                await RenderOverviewAsync(r);
                break;
        }
    }

    // ---------- 总览 ----------

    private async Task RenderOverviewAsync(JsonObject r)
    {
        var cfg = await LoadConfigAsync() ?? new JsonObject();
        var chem = Obj(r["chemistry"]) ?? new JsonObject();
        var wishes = Arr(r["wishes"]) ?? new JsonArray();
        var self = Obj(r["self"]) ?? new JsonObject();
        var drive = Obj(r["drive"]) ?? new JsonObject();
        var idn = Obj(r["identity"]) ?? new JsonObject();
        var mdl = Obj(r["model"]) ?? new JsonObject();
        var boot = Obj(r["boot"]) ?? new JsonObject();
        var ctx = Obj(r["context"]);
        var rhythm = Obj(drive["rhythm"]) ?? new JsonObject();
        var assess = Obj(drive["lastAssess"]) ?? new JsonObject();

        var openWishes = wishes.Select(Obj).Count(w => w is not null && S(w!["status"], "open") == "open");
        var selfCount = (Arr(self["traits"]) ?? new JsonArray()).Count
            + (Arr(self["values"]) ?? new JsonArray()).Count
            + (Arr(self["boundaries"]) ?? new JsonArray()).Count;

        // 器官数（单独接口；读不到给 — 而不是卡住整页）
        var organCount = "—";
        try
        {
            var organR = await _api.Get("api/organs");
            if (Ok(organR))
                organCount = (Arr(organR["organs"]) ?? new JsonArray()).Select(Obj)
                    .Count(o => o is not null && S(o!["status"]) == "active").ToString();
        }
        catch { }

        var quietFrom = S(rhythm["quietFrom"], "02:00");
        var quietTo = S(rhythm["quietTo"], "07:00");

        var grid = new WrapPanel();
        grid.Children.Add(OvCard("内分泌", rows: new[]
        {
            ("多巴胺", F1(chem["dopamine"], "50.0")),
            ("皮质醇", F1(chem["cortisol"], "20.0")),
            ("血清素", F1(chem["serotonin"], "50.0")),
        }));
        grid.Children.Add(OvCard("冲动（主动找你的动力）",
            assess.Count > 0 ? $"{D(assess["urge"], 0):0} / 100" : "—"));
        grid.Children.Add(OvCard("执念", $"{openWishes}", "件惦记着"));
        grid.Children.Add(OvCard("自我", $"{selfCount}", "条 · v" + L(self["version"])));
        grid.Children.Add(OvCard("器官", organCount, "个"));
        grid.Children.Add(OvCard("当前作息", $"{quietFrom}-{quietTo}", "Ta 的睡眠时段"));
        Body.Children.Add(grid);

        var nowKids = new List<UIElement>();
        nowKids.Add(OvRow("总开关", B(cfg["enabled"], true) ? "开" : "关"));
        nowKids.Add(OvRow("Ta 认为Ta 是",
            S(idn["name"]).Length > 0 ? S(idn["name"]) : (S(cfg["botName"]).Length > 0 ? S(cfg["botName"]) : "AuraLife")));
        nowKids.Add(OvRow("Ta 认为你是",
            S(idn["ownerName"]).Length > 0 ? S(idn["ownerName"]) : (S(cfg["ownerName"]).Length > 0 ? S(cfg["ownerName"]) : "主人")));
        nowKids.Add(OvRow("主动搭话", B(Sub(cfg, "drive")["enabled"]) ? "开" : "关"));
        nowKids.Add(OvRow("模型", mdl.Count > 0
            ? $"{S(mdl["model"])}{(S(mdl["provider"]).Length > 0 ? " @" + S(mdl["provider"]) : "")} · 思考：{S(mdl["reasoningEffort"], "low")}"
            : "默认"));
        var bootAt = L(boot["at"], 0);
        if (bootAt > 0)
            nowKids.Add(OvRow("AuraLife 启动时间", Fmt(bootAt) + " 加载"));
        else
            nowKids.Add(OvRow("AuraLife 启动时间", "旧版（DSH 还没重启加载新代码）", danger: true));
        if (ctx is not null)
        {
            var ratio = D(ctx["ratio"], 0);
            var line = $"{ratio:0.#}% (估算 {N(ctx["tokens"])}/{N(ctx["window"])})";
            if (ratio >= 85) line += " · 快满了，会自动归档开新会话";
            nowKids.Add(OvRow("上下文", line, danger: ratio >= 85));
        }
        AddCard("现在", nowKids.ToArray());
    }

    // 总览小卡：固定宽，WrapPanel 排布；rows 非空时是「内分泌」多行卡
    private Border OvCard(string title, string? value = null, string? sub = null, (string, string)[]? rows = null)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            Foreground = Theme.Brush("Dim"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        if (rows is { Length: > 0 })
        {
            foreach (var (k, v) in rows)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var l = new TextBlock { Text = k, FontSize = 12.5, Foreground = Theme.Brush("Dim") };
                var rv = new TextBlock
                {
                    Text = v,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Theme.Brush("Fg"),
                };
                Grid.SetColumn(l, 0);
                Grid.SetColumn(rv, 1);
                row.Children.Add(l);
                row.Children.Add(rv);
                sp.Children.Add(row);
            }
        }
        else
        {
            sp.Children.Add(new TextBlock
            {
                Text = value ?? "",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Brush("Fg"),
            });
            if (sub is { Length: > 0 })
                sp.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = Theme.Brush("Dim") });
        }
        return new Border
        {
            Background = Theme.Brush("Panel"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 10, 10),
            Width = 210,
            Child = sp,
        };
    }

    // 两端对齐行：label 左（暗色），value 右（可换危险色）
    private UIElement OvRow(string label, string value, bool danger = false)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var l = new TextBlock { Text = label, FontSize = 12.5, Foreground = Theme.Brush("Dim" ) };
        var v = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320,
            TextAlignment = TextAlignment.Right,
            Foreground = danger
                ? new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B))
                : Theme.Brush("Fg"),
        };
        Grid.SetColumn(l, 0);
        Grid.SetColumn(v, 1);
        g.Children.Add(l);
        g.Children.Add(v);
        return g;
    }

    // ---------- 闹钟 ----------

    private void RenderAlarms(JsonObject r)
    {
        var all = (Arr(r["alarms"]) ?? new JsonArray()).Select(Obj)
            .Where(o => o is not null).OrderBy(o => L(o!["at"], 0)).ToList();
        var kids = new List<UIElement>();
        // 闹钟不分「未响/已响」两截，一列到底，已响的用灰字标出
        if (all.Count == 0) kids.Add(Text("Ta 还没给自己设闹钟", dim: true));
        foreach (var a in all)
        {
            var fired = B(a!["fired"]);
            var at = L(a!["at"], 0);
            var time = at > 0 ? FmtDayClock(at) : "时间未定";
            var reason = ClipText(S(a!["reason"]), 60);
            var row = fired
                ? Text(time + "  " + reason + "（已响过）", dim: true, size: 12.5)
                : Text(time + "  " + reason, size: 12.5);
            row.TextWrapping = TextWrapping.Wrap;
            kids.Add(CompactCard(row));
        }
        AddCard(null, kids.ToArray());
    }

    // ---------- 内分泌 ----------

    // 与服务端 chemistry.js 的 CHEM 一致（基线 / 半衰期，单位分钟）
    private static readonly (string Key, string Label, int Baseline, int HalfLifeMin, string Note)[] ChemMeta =
    {
        ("dopamine", "多巴胺", 50, 25, "开心、奖励、做成事会涨；相位性尖峰，兴头半小时左右"),
        ("cortisol", "皮质醇", 20, 90, "压力、受挫、被怼会涨"),
        ("serotonin", "血清素", 50, 180, "安全感；被感谢被依赖会涨，皮质醇长期偏高会把它拖低"),
    };

    private void RenderChemistry(JsonObject r)
    {
        var chem = Obj(r["chemistry"]) ?? new JsonObject();
        var valueKids = new List<UIElement>();
        foreach (var (key, label, baseline, _, _) in ChemMeta)
            valueKids.Add(OvRow(label, F1(chem[key], baseline + ".0")));
        AddCard("内分泌", valueKids.ToArray());

        // 数值区只放数值；基线/半衰期/说明集中在「会推它的事」一节
        var noteKids = new List<UIElement>();
        foreach (var (_, label, baseline, halfLifeMin, note) in ChemMeta)
        {
            var head = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2) };
            head.Inlines.Add(new System.Windows.Documents.Run(label) { FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new System.Windows.Documents.Run($"（基线 {baseline} · 半衰期 {halfLifeMin} 分钟）")
            {
                FontSize = 12,
                Foreground = Theme.Brush("Dim"),
            });
            noteKids.Add(head);
            noteKids.Add(Text(note, dim: true, size: 12));
        }
        AddCard("会推它的事", noteKids.ToArray());

        var hist = Arr(chem["history"]) ?? new JsonArray();
        var histKids = new List<UIElement>();
        if (hist.Count == 0) histKids.Add(Text("还没有变化记录。", dim: true));
        for (var i = Math.Max(0, hist.Count - 20); i < hist.Count; i++)
        {
            if (Obj(hist[i]) is not { } h) continue;
            var parts = new List<string>();
            foreach (var (k, zh, _, _, _) in ChemMeta)
            {
                var d = D(h[k]);
                if (d == 0) continue;
                parts.Add(d > 0 ? $"{zh} ↑{d:0.#}" : $"{zh} ↓{Math.Abs(d):0.#}");
            }
            var reason = S(h["reason"]);
            var line = parts.Count > 0
                ? string.Join(" · ", parts) + (reason.Length > 0 ? " — " + reason : "")
                : reason.Length > 0 ? "— " + reason : "—";
            var row = Text(line, size: 12.5);
            row.TextWrapping = TextWrapping.Wrap;
            histKids.Add(CompactCard(row, Text(FmtDayClock(L(h["at"])), dim: true, size: 11)));
        }
        AddCard("激素变化记录", histKids.ToArray());
    }

    // ---------- 身体 ----------

    private void RenderBody(JsonObject r)
    {
        var d = Obj(r["drive"]) ?? new JsonObject();
        var a = Obj(d["lastAssess"]) ?? new JsonObject();
        var rhythm = Obj(d["rhythm"]) ?? new JsonObject();
        var quietFrom = S(rhythm["quietFrom"], "02:00");
        var quietTo = S(rhythm["quietTo"], "07:00");

        var urgeBlock = new StackPanel();
        var big = new StackPanel { Orientation = Orientation.Horizontal };
        big.Children.Add(new TextBlock
        {
            Text = a.Count > 0 ? $"{D(a["urge"], 0):0}" : "—",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Brush("Fg"),
        });
        big.Children.Add(new TextBlock
        {
            Text = " / 100",
            FontSize = 13,
            Foreground = Theme.Brush("Dim"),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(2, 0, 0, 2),
        });
        urgeBlock.Children.Add(big);
        urgeBlock.Children.Add(Text(
            $"想不想找你，由 Ta 自己评估——以挂念着的事、心情、内分泌、你多久没来计算。冲动过 {L(d["threshold"], 55)} 且醒着，Ta 就会主动开口"
            + (a.Count > 0 && B(a["quiet"]) ? $"此刻在 Ta 自己的睡眠时段（{quietFrom}-{quietTo}），不会醒。" : ""),
            dim: true, size: 12));
        if (a.Count > 0)
        {
            var assessLine = $"最近一次自我评估 {FmtClock(L(a["at"]))}：{(B(a["awake"]) ? "醒着" : "在睡")}，想找你的冲动 {D(a["urge"], 0):0}/100"
                + (S(a["topic"]).Length > 0 ? $"，想聊「{S(a["topic"])}」。" : "。");
            urgeBlock.Children.Add(Text(assessLine, dim: true, size: 12));
        }
        else
        {
            urgeBlock.Children.Add(Text("Ta 还没做过自我评估（闲置超过 20 分钟才会评估一次）。", dim: true, size: 12));
        }
        AddCard("冲动（主动找你的动力）", urgeBlock);

        AddCard("作息",
            OvRow("睡眠时段", $"{quietFrom} - {quietTo}"),
            Text("Ta 自己会随生活节奏调。", dim: true, size: 12));
    }

    // ---------- 执念 ----------

    private async Task RenderWishesAsync()
    {
        var r = await _api.Get("api/wishes");
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取执念"));
            return;
        }
        var items = Arr(r["wishes"]) ?? new JsonArray();
        var kids = new List<UIElement>();
        if (items.Count == 0) kids.Add(Text("心里还没有惦记的事。", dim: true));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var it in items)
        {
            var w = Obj(it) ?? new JsonObject();
            var text = S(w["text"]);
            if (text.Length == 0) continue;
            var open = S(w["status"], "open") == "open";
            string meta;
            if (!open)
            {
                var closedBy = S(w["closedBy"]);
                meta = "已了结" + (closedBy.Length > 0 ? " · " + closedBy : "");
            }
            else
            {
                // 与服务端 wishTension 一致：base + 每小时·rate − relief，clamp 0~100
                var ageH = Math.Max(0, (now - L(w["createdAt"], 0)) / 3600_000.0);
                var baseT = double.IsFinite(D(w["baseTension"])) ? D(w["baseTension"]) : 80;
                var rate = double.IsFinite(D(w["tensionRate"])) ? D(w["tensionRate"]) : 5;
                var relief = double.IsFinite(D(w["relief"])) ? D(w["relief"]) : 0;
                var tension = Math.Clamp(Math.Round(baseT + ageH * rate - relief), 0, 100);
                var used = L(w["lastUsedAt"], 0) > 0
                    ? "上次拿来当由头 " + FmtDayClock(L(w["lastUsedAt"], 0))
                    : "还没拿来当过由头";
                meta = $"惦记中 · 想念 {tension:0}/100 · {used}";
            }
            kids.Add(CompactCard(
                Text(text, size: 13),
                Text(meta, dim: true, size: 11)));
        }
        AddCard("惦记着", kids.ToArray());
    }

    // ---------- 人格 ----------

    // 人格 = 名字 + 对你的称呼 + 底色。出厂只是种子，之后完全由 Ta 接管；这里只读，不提供修改入口
    private async Task RenderPersonaAsync(JsonObject r)
    {
        var persona = Obj(r["persona"]);
        var self = Obj(r["self"]) ?? new JsonObject();
        var idn = Obj(r["identity"]) ?? new JsonObject();
        var cfg = await LoadConfigAsync() ?? new JsonObject();

        var effName = S(idn["name"]).Length > 0 ? S(idn["name"])
            : (S(cfg["botName"]).Length > 0 ? S(cfg["botName"]) : "AuraLife");
        var effOwner = S(idn["ownerName"]).Length > 0 ? S(idn["ownerName"])
            : (S(cfg["ownerName"]).Length > 0 ? S(cfg["ownerName"]) : "主人");

        var nowKids = new List<UIElement>
        {
            OvRow("Ta 认为Ta 是", effName),
            OvRow("Ta 认为你是", effOwner),
            OvRow("版本", L(idn["updatedAt"], 0) > 0
                ? "Ta 自己改的 · " + DateTimeOffset.FromUnixTimeMilliseconds(L(idn["updatedAt"], 0)).ToLocalTime().ToString("yyyy-MM-dd")
                : "Ta 还没改过人格（出厂种子在用）"),
        };
        if (S(idn["body"]).Length > 0)
        {
            nowKids.Add(Text("底色（Ta 自己定的）：", dim: true, size: 11));
            var body = Text(S(idn["body"]), size: 12.5);
            body.TextWrapping = TextWrapping.Wrap;
            nowKids.Add(body);
        }
        else if (persona is not null && S(persona["body"]).Length > 0)
        {
            var seedName = S(persona["name"]);
            nowKids.Add(Text("底色（出厂种子" + (seedName.Length > 0 ? " · " + seedName : "") + "，Ta 还没自己改）：", dim: true, size: 11));
            var body = Text(S(persona["body"]), size: 12.5);
            body.TextWrapping = TextWrapping.Wrap;
            nowKids.Add(body);
        }
        else
        {
            nowKids.Add(Text("出厂没写底色——Ta 的人格全看 Ta 自己长。", dim: true, size: 11));
        }
        AddCard("现在的人格", nowKids.ToArray());

        var avatarKids = new List<UIElement>();
        try
        {
            var avBytes = await _api.FetchBytes("api/avatar");
            var avImg = avBytes is null ? null : await Task.Run(() => ImageUtil.ToImage(avBytes));
            if (avImg is not null)
            {
                var box = new Border
                {
                    Width = 44,
                    Height = 44,
                    CornerRadius = new CornerRadius(22),
                    Background = Theme.Brush("TaBg"),
                    ClipToBounds = true,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 6),
                };
                box.Child = new Image { Source = avImg, Width = 44, Height = 44, Stretch = Stretch.UniformToFill };
                avatarKids.Add(box);
                avatarKids.Add(Text("头像（只能由 Ta 自己换）", dim: true, size: 11));
            }
            else
            {
                avatarKids.Add(Text("还没设置头像。", dim: true));
            }
        }
        catch
        {
            avatarKids.Add(Text("还没设置头像。", dim: true));
        }
        AddCard("形象", avatarKids.ToArray());

        var selfKids = new List<UIElement>
        {
            OvRow("上次长出新认识", L(self["updatedAt"], 0) > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(L(self["updatedAt"], 0)).ToLocalTime().ToString("yyyy-MM-dd")
                : "还没长出新认识"),
        };
        foreach (var (key, head) in new[] { ("traits", "性格"), ("values", "看重"), ("boundaries", "底线") })
        {
            var arr = Arr(self[key]) ?? new JsonArray();
            selfKids.Add(Text($"{head}（{arr.Count}）", dim: true, size: 11));
            if (arr.Count == 0)
            {
                selfKids.Add(Text("还没有。", dim: true, size: 11));
                continue;
            }
            foreach (var it in arr)
            {
                var o = Obj(it) ?? new JsonObject();
                var label = S(o["label"]);
                if (label.Length == 0) continue;
                var src = SrcZh(S(o["src"]));
                var conf = $"信度 {Math.Round(D(o["conf"], 0) * 100):0}%";
                selfKids.Add(OvRow(label, src.Length > 0 ? conf + " · " + src : conf));
            }
        }
        selfKids.Add(Text("每天重放记忆时 Ta 从自己的经历里长出来。长出来的可以覆盖底色。", dim: true, size: 11));
        AddCard("Ta 自己认定的", selfKids.ToArray());
    }

    private static string SrcZh(string src) => src switch
    {
        "told" => "你说过",
        "inferred" => "我推测",
        "self_did" => "我自己做的",
        "manual" => "手动",
        "imagined" => "想象的",
        "" => "",
        _ => src,
    };

    // ---------- 器官 ----------

    private async Task RenderOrgansAsync()
    {
        var r = await _api.Get("api/organs");
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取器官列表"));
            return;
        }
        var organs = (Arr(r["organs"]) ?? new JsonArray()).Select(Obj).Where(o => o is not null).ToList();
        var tripped = organs.Where(o => S(o!["status"]) == "tripped").ToList();
        var builtin = organs.Where(o => S(o!["status"]) == "active" && S(o!["source"]) == "builtin").ToList();
        var selfMade = organs.Where(o => S(o!["status"]) == "active" && S(o!["source"]) == "self-made").ToList();

        if (tripped.Count > 0)
        {
            var kids = new List<UIElement>();
            foreach (var o in tripped)
                kids.Add(OrganRow(o!, null));
            AddCard($"熔断停用（{tripped.Count}）", kids.ToArray());
        }

        var builtinKids = new List<UIElement>();
        foreach (var o in builtin) builtinKids.Add(OrganRow(o!, null));
        if (builtinKids.Count == 0) builtinKids.Add(Text("还没有。", dim: true, size: 12));
        AddCard($"出厂自带（{builtin.Count}）", builtinKids.ToArray());

        var selfKids = new List<UIElement>();
        foreach (var o in selfMade) selfKids.Add(OrganRow(o!, o));
        if (selfKids.Count == 0) selfKids.Add(Text("还没有。", dim: true, size: 12));
        AddCard($"Ta 自己长的（{selfMade.Count}）", selfKids.ToArray());
    }

    private StackPanel OrganRow(JsonObject o, JsonObject? withSettings)
    {
        var oid = S(o["id"]);
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(Text(S(o["name"]).Length > 0 ? $"{S(o["name"])}  {oid}" : oid, size: 12.5));
        if (S(o["description"]).Length > 0) sp.Children.Add(Text(S(o["description"]), dim: true, size: 11));
        var caps = Arr(o["capabilities"]) ?? new JsonArray();
        var capParts = caps.Select(c => Obj(c) is { } cap ? S(cap["name"]) : S(c)).Where(s => s.Length > 0).ToList();
        if (capParts.Count > 0) sp.Children.Add(Text("能力：" + string.Join(" · ", capParts), dim: true, size: 11));
        if (withSettings is not null)
        {
            var settingsCount = (Arr(withSettings["settings"]) ?? new JsonArray()).Count;
            if (settingsCount > 0)
                sp.Children.Add(Btn($"设置（{settingsCount} 项）", () =>
                {
                    _organSettingsId = oid;
                    return BuildMoodAsync();
                }));
        }
        return sp;
    }

    // 器官设置表单：schema 驱动（对齐 web renderOrgans 的 data-orgset 表单）
    private async Task RenderOrganSettingsAsync(string orgId)
    {
        HeadStat(orgId);
        var r = await _api.Get("api/organs/settings?org=" + Uri.EscapeDataString(orgId));
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取器官设置"));
            return;
        }
        var schema = Arr(r["schema"]) ?? new JsonArray();
        var values = Obj(r["values"]) ?? new JsonObject();

        var kids = new List<UIElement>();
        if (schema.Count == 0) kids.Add(Text("这个器官没有声明设置项。", dim: true));

        // 控件读取器：保存时按 schema 收集
        var readers = new List<(string Key, Func<JsonNode> Read)>();
        foreach (var it in schema)
        {
            if (Obj(it) is not { } s) continue;
            var key = S(s["key"]);
            var label = S(s["label"]).Length > 0 ? S(s["label"]) : key;
            var type = S(s["type"]);
            JsonNode? current = values[key] ?? s["default"]?.DeepClone();
            FrameworkElement control;
            Func<JsonNode> read;
            if (type == "boolean")
            {
                var chk = new CheckBox { IsChecked = B(current), Margin = new Thickness(0, 0, 0, 4) };
                control = chk;
                read = () => (JsonValue)(chk.IsChecked == true);
            }
            else
            {
                var text = current is null ? "" : current.ToString();
                var box = new TextBox
                {
                    Text = text,
                    Width = type == "number" ? 120 : 300,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 6),
                };
                control = box;
                read = () =>
                {
                    if (type == "number") return (JsonValue)(DblOf(box.Text, 0));
                    return (JsonValue)ClipText(box.Text.Trim(), 200);
                };
            }
            readers.Add((key, read));
            kids.Add(Field(label, control, key));
        }

        kids.Add(Wrap(
            Btn("保存", async () =>
            {
                var body = new JsonObject { ["org"] = orgId };
                var vals = new JsonObject();
                foreach (var (key, read) in readers) vals[key] = read();
                body["values"] = vals;
                var pr = await _api.Post("api/organs/settings", body);
                if (Ok(pr)) Say("已保存");
                else Bad(Reason(pr, "保存失败"));
            }, "primary"),
            Btn("返回", () =>
            {
                _organSettingsId = null;
                return BuildMoodAsync();
            })));
        kids.Add(Text("Ta 的器官代码会用这些值。", dim: true, size: 11));

        AddCard("器官设置", kids.ToArray());
    }

    // ============ 记忆页（事实 / 事件 / 联想 / 衰减） ============

    private async Task BuildMemoryAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        var r = await _api.Get("api/memory");
        if (!Ok(r))
        {
            Bad(Reason(r, "无法读取记忆"));
            return;
        }

        var st = Obj(r["stats"]) ?? new JsonObject();
        Body.Children.Add(Text(
            $"事实 {L(st["facts"], 0)} 条（有效 {L(st["currentFacts"], 0)} · 已失效 {L(st["superseded"], 0) + L(st["archived"], 0)}）  ·  事件 {L(st["episodes"], 0)}  ·  联想 {L(st["edges"], 0)}",
            dim: true, size: 11));

        var tabs = new[] { "事实", "事件", "联想", "衰减" };
        Body.Children.Add(TabBar(_memTab, tabs, t =>
        {
            _memTab = t;
            return BuildMemoryAsync();
        }));

        switch (_memTab)
        {
            case "事件":
                RenderEpisodes(r);
                break;
            case "联想":
                RenderEdges(r);
                break;
            case "衰减":
                RenderDecay(r);
                break;
            default:
                RenderFacts(r);
                break;
        }
    }

    private Border Card(params UIElement[] kids)
    {
        var sp = new StackPanel();
        foreach (var k in kids) sp.Children.Add(k);
        return new Border
        {
            Background = Theme.Brush("Panel"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Margin = new Thickness(0, 0, 0, 12),
            Child = sp,
        };
    }

    // 列表条目用，行距/内边距收紧
    private Border CompactCard(params UIElement[] kids)
    {
        var sp = new StackPanel();
        foreach (var k in kids) sp.Children.Add(k);
        if (sp.Children.Count > 0 && sp.Children[^1] is TextBlock tb) tb.Margin = new Thickness(0);
        return new Border
        {
            Background = Theme.Brush("Panel"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 0, 6),
            Child = sp,
        };
    }

    private void RenderFacts(JsonObject r)
    {
        var facts = Arr(r["facts"]) ?? new JsonArray();
        if (facts.Count == 0)
        {
            Body.Children.Add(Text("还没有记忆", dim: true, size: 12));
            return;
        }
        // 死行 = 已被墓碑化，或被新版本取代
        var supersededIds = new HashSet<string>();
        foreach (var it in facts)
            if (Obj(it) is { } f0 && S(f0["supersedes"]).Length > 0) supersededIds.Add(S(f0["supersedes"]));
        foreach (var it in facts)
        {
            var f = Obj(it) ?? new JsonObject();
            var text = S(f["text"]);
            if (text.Length == 0) continue;
            var id = S(f["id"]);
            var dead = L(f["invalidAt"], 0) > 0 || supersededIds.Contains(id);
            var isNew = S(f["supersedes"]).Length > 0;
            var tags = new List<string>();
            var about = S(f["aboutName"]);
            if (about.Length > 0) tags.Add(about);
            foreach (var t in Arr(f["tags"]) ?? new JsonArray())
            {
                var ts = S(t);
                if (ts.Length > 0) tags.Add(ts);
            }
            tags.Add(FmtDayClock(L(f["t0"])));
            tags.Add(SrcZh(S(f["src"])));
            tags.Add($"信度 {Math.Round(D(f["conf"], 0) * 100):0}%");
            if (B(f["archived"])) tags.Add("硬档");
            if (dead) tags.Add("已失效");
            if (isNew) tags.Add("新版本");
            var row = Text(text, size: 13, dim: dead);
            row.TextWrapping = TextWrapping.Wrap;
            Body.Children.Add(Card(
                row,
                Text(string.Join(" · ", tags), dim: true, size: 11)));
        }
    }

    private void RenderEpisodes(JsonObject r)
    {
        var eps = Arr(r["episodes"]) ?? new JsonArray();
        Body.Children.Add(Text(
            $"共 {eps.Count} 段事件 · 一段对话自动合成一个事件，带情绪起止",
            dim: true, size: 12));
        if (eps.Count == 0)
        {
            Body.Children.Add(Text("还没有事件", dim: true, size: 12));
            return;
        }
        foreach (var it in eps)
        {
            var e = Obj(it) ?? new JsonObject();
            var summary = S(e["summary"]);
            if (summary.Length == 0) summary = "（无摘要）";
            var t0 = L(e["t0"], 0);
            var t1 = L(e["t1"], 0);
            var meta = FmtDayClock(t0)
                + (t1 > 0 && t1 != t0 ? " – " + FmtDayClock(t1) : "")
                + $" · 重要度 {Math.Round(D(e["salience"], 0) * 100):0}%";
            var tags = new List<string>();
            foreach (var t in Arr(e["tags"]) ?? new JsonArray())
            {
                var ts = S(t);
                if (ts.Length > 0) tags.Add(ts);
            }
            if (tags.Count > 0) meta += " · " + string.Join(" · ", tags);
            var row = Text(summary, size: 13);
            row.TextWrapping = TextWrapping.Wrap;
            Body.Children.Add(Card(
                row,
                Text(meta, dim: true, size: 11)));
        }
    }

    private void RenderEdges(JsonObject r)
    {
        var edges = Arr(r["edges"]) ?? new JsonArray();
        Body.Children.Add(Text(
            $"共 {edges.Count} 条联想 · 凌晨重放时把相关的事连起来，回忆时顺藤摸瓜",
            dim: true, size: 12));
        if (edges.Count == 0)
        {
            Body.Children.Add(Text("还没有联想", dim: true, size: 12));
            return;
        }
        // a/b 是 fact/episode 的 id，映射到各自文本（事件加前缀，对不上用短 id 兜底）
        var label = new Dictionary<string, string>();
        foreach (var it in Arr(r["facts"]) ?? new JsonArray())
        {
            if (Obj(it) is { } f && S(f["id"]).Length > 0) label[S(f["id"])] = S(f["text"]);
        }
        foreach (var it in Arr(r["episodes"]) ?? new JsonArray())
        {
            if (Obj(it) is { } e && S(e["id"]).Length > 0)
                label[S(e["id"])] = "事件：" + (S(e["summary"]).Length > 0 ? S(e["summary"]) : S(e["id"]));
        }
        string Name(string id) =>
            id.Length > 0 && label.TryGetValue(id, out var t) && t.Length > 0 ? t
                : (id.Length > 8 ? id[..8] : id);
        foreach (var it in edges)
        {
            var e = Obj(it) ?? new JsonObject();
            var kind = S(e["kind"]);
            var kindZh = kind == "evidence" ? "证据" : kind == "assoc" ? "相关" : kind;
            var why = S(e["why"]);
            var meta = (kindZh.Length > 0 ? kindZh + " · " : "")
                + $"强度 {(int)Math.Round(D(e["w"], 0) * 100)}%"
                + (why.Length > 0 ? " · " + why : "");
            var row = Text($"{Name(S(e["a"]))} ↔ {Name(S(e["b"]))}", size: 13);
            row.TextWrapping = TextWrapping.Wrap;
            Body.Children.Add(Card(
                row,
                Text(meta, dim: true, size: 11)));
        }
    }

    // ---------- 衰减（2.0.0：decay 数据在 /api/memory 响应里） ----------

    private void RenderDecay(JsonObject r)
    {
        var d = Obj(r["decay"]) ?? new JsonObject();
        Body.Children.Add(Text(
            "记忆都会慢慢淡去，被想起就会重新清晰。这里画的，就是每晚整理时真正在跑的规律。",
            dim: true, size: 12));

        Body.Children.Add(DecayHead("事实"));
        var facts = Arr(d["facts"]) ?? new JsonArray();
        if (facts.Count == 0) Body.Children.Add(Text("还没有记忆", dim: true, size: 12));
        foreach (var it in facts)
        {
            if (Obj(it) is not { } f) continue;
            var text = S(f["text"]);
            if (text.Length == 0) continue;
            var archived = B(f["archived"]);
            var pct = (int)Math.Round(D(f["r"], 1) * 100);
            var grade = pct >= 60 ? 0 : pct >= 25 ? 1 : 2;
            var pending = B(f["pendingForget"]);
            string countdown;
            if (pending)
                countdown = "已在遗忘线下，下次凌晨整理会淡掉（再想起就续上）";
            else if (f["fadeDays"] is JsonValue)
                countdown = $"不再被提起的话约 {L(f["fadeDays"])} 天后" + (archived ? "磨灭" : "模糊");
            else
                countdown = "刚想起过，还很清晰";
            var line = Text((archived ? "硬档 · 烙印清晰度 " : "清晰度 ") + pct + "% · " + countdown,
                dim: pending, size: 11);
            var sp = new StackPanel();
            var main = Text(text, size: 13, dim: pending);
            main.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(main);
            sp.Children.Add(line);
            sp.Children.Add(DecayBar(pct, grade));
            sp.Margin = new Thickness(0, 0, 0, 8);
            Body.Children.Add(sp);
        }

        Body.Children.Add(DecayHead("事件和梦"));
        var eps = Arr(d["episodes"]) ?? new JsonArray();
        if (eps.Count == 0) Body.Children.Add(Text("还没有事件", dim: true, size: 12));
        foreach (var it in eps)
        {
            if (Obj(it) is not { } e) continue;
            var summary = S(e["summary"]);
            if (summary.Length == 0) continue;
            var anchored = B(e["anchored"]);
            var keepDays = Math.Max(1, L(e["keepDays"], 1));
            var leftDays = L(e["leftDays"], 0);
            var pct = anchored ? 100 : (int)Math.Round((double)leftDays / keepDays * 100);
            var grade = pct >= 60 ? 0 : pct >= 25 ? 1 : 2;
            string labelLine;
            if (anchored)
                labelLine = "和记得的事连着，不会自己退场";
            else if (leftDays <= 0)
                labelLine = "已在退场边缘，下次凌晨整理收进冷箱";
            else
                labelLine = $"再过约 {leftDays} 天没被想起就收进冷箱";
            var sp = new StackPanel();
            var main = Text(summary, size: 13);
            main.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(main);
            sp.Children.Add(Text(FmtDayClock(L(e["t0"])) + " · " + labelLine, dim: true, size: 11));
            sp.Children.Add(DecayBar(pct, grade));
            sp.Margin = new Thickness(0, 0, 0, 8);
            Body.Children.Add(sp);
        }

        Body.Children.Add(DecayHead("冷箱"));
        var cold = Obj(d["cold"]) ?? new JsonObject();
        var rows = L(cold["rows"], 0);
        var shards = Arr(cold["shards"]) ?? new JsonArray();
        string coldLine;
        if (rows > 0)
        {
            var parts = shards.Select(s => Obj(s) is { } sh
                ? $"{S(sh["file"])}（{L(sh["rows"])} 行）" : "").Where(s => s.Length > 0).ToList();
            coldLine = "已收进 " + rows + " 行退场的记忆：" + string.Join("、", parts) + "。翻箱：数据目录 mem/cold/。";
        }
        else
        {
            coldLine = "还是空的——退场的旧事、旧梦和被取代的旧想法都会收在这里，翻箱可查（mem/cold/）。";
        }
        var coldText = Text(coldLine, dim: true, size: 12);
        coldText.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(coldText);
    }

    private static TextBlock DecayHead(string title) => new()
    {
        Text = title,
        FontWeight = FontWeights.SemiBold,
        FontSize = 13,
        Foreground = Theme.Brush("Fg"),
        Margin = new Thickness(0, 12, 0, 4),
    };

    // 衰减进度条：grade 0 正常 / 1 中等（<60%）/ 2 偏低（<25%）
    private FrameworkElement DecayBar(double pct, int grade)
    {
        var w = Math.Clamp(pct, 2, 100);
        var fill = new Border
        {
            Background = grade == 2
                ? new SolidColorBrush(Color.FromRgb(0xD0, 0x87, 0x70))
                : Theme.Brush("Accent"),
            Opacity = grade == 2 ? 0.8 : grade == 1 ? 0.55 : 0.9,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Max(6, BarWidth * w / 100.0),
        };
        return new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = Theme.Brush("Line"),
            Width = BarWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0),
            Child = fill,
        };
    }

    private async Task BuildLogsPageAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var refresh = IconBtn("\uE72C", "刷新", action: () => BuildLogsPageAsync());
        var clear = IconBtn("\uE74D", "清空日志", danger: true, action: async () =>
        {
            var r = await _api.Post("api/logs/clear", new JsonObject());
            if (Ok(r)) Say($"已清除 {L(r["cleared"])} 条");
            else Bad(Reason(r, "清除失败"));
            await BuildLogsPageAsync();
        });
        bar.Children.Add(refresh);
        bar.Children.Add(clear);
        HeadRight.Children.Add(bar);

        var r = await _api.Get("api/logs");
        if (!Ok(r))
        {
            AddCard(null, Text("无法读取日志：" + Reason(r, "未知原因"), dim: true));
            return;
        }
        var logs = Arr(r["logs"]) ?? new JsonArray();
        var stats = Obj(r["stats"]);
        var count = L(stats?["count"], logs.Count);
        var bytes = L(stats?["bytes"], 0);
        var maxMB = L(r["maxMB"], 2);
        var summary = $"v{S(r["version"], _serverVersion)} · {count} 条 · 约 {bytes / 1048576.0:0.0} MB / 上限 {maxMB} MB";
        var sb = new StringBuilder();
        if (logs.Count == 0) sb.Append("还没有日志。");
        for (var i = logs.Count - 1; i >= 0; i--)
        {
            if (Obj(logs[i]) is not { } e) continue;
            var t = S(e["time"]);
            if (t.Length == 0) t = Fmt(L(e["t"]));
            sb.Append(t).Append(" [").Append(S(e["level"], "info")).Append("] ");
            var area = S(e["area"]);
            if (area.Length > 0) sb.Append(area).Append(' ');
            sb.Append(S(e["text"])).Append('\n');
        }
        var view = new TextBox
        {
            Text = sb.ToString().TrimEnd(),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 11.5,
            Height = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Theme.Brush("Bg"),
            BorderBrush = Theme.Brush("Line"),
            Padding = new Thickness(10),
        };
        AddCard(null, Text(summary, dim: true, size: 11), view);
    }
}
