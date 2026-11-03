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

    private async Task RunTestAsync(string what, string okText)
    {
        var r = await _api.PostSlow("api/test", new JsonObject { ["what"] = what });
        if (Ok(r)) Say(S(r["message"]) is { Length: > 0 } m ? m : okText);
        else Bad(Reason(r, "没做成"));
    }

    private async Task BuildSpaceAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        var r = await _api.Get("api/diary");
        if (!Ok(r))
        {
            Bad(Reason(r, "读不到动态"));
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
            AddCard("空间", Text("还没有动态。", dim: true));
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
                Content = "评论",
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
            if (comments.Count == 0) card.Children.Add(Text("还没有评论", dim: true, size: 11));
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
                    // 发完重载本页看新评论
                    Say("");
                    await BuildSpaceAsync();
                }
                else Bad(Reason(pr, "没发出去"));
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
            Content = "发送",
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
                Say("");
                await BuildSpaceAsync();
            }
            else Bad(Reason(pr, "没发出去"));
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

    private async Task BuildMoodAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        var r = await _api.Get("api/life");
        if (!Ok(r))
        {
            Bad(Reason(r, "读不到生命状态（只有主人能看）"));
            return;
        }
        var cfg = await LoadConfigAsync() ?? new JsonObject();

        var chem = Obj(r["chemistry"]) ?? new JsonObject();
        var energy = Obj(r["energy"]) ?? new JsonObject();
        var wishes = Arr(r["wishes"]) ?? new JsonArray();
        var alarms = Arr(r["alarms"]) ?? new JsonArray();
        var self = Obj(r["self"]) ?? new JsonObject();
        var idn = Obj(r["identity"]) ?? new JsonObject();
        var drive = Obj(r["drive"]) ?? new JsonObject();
        var ctx = Obj(r["context"]) ?? new JsonObject();
        var mdl = Obj(r["model"]) ?? new JsonObject();
        var boot = Obj(r["boot"]) ?? new JsonObject();
        var persona = Obj(r["persona"]) ?? new JsonObject();

        // 器官列表：统计行和底部列表共用
        var organsR = await _api.Get("api/organs");
        var organs = Ok(organsR) ? Arr(organsR["organs"]) ?? new JsonArray() : new JsonArray();
        var activeOrgans = organs.Select(Obj).Count(o => o is not null && S(o["status"]) == "active");

        var assess = Obj(drive["lastAssess"]) ?? new JsonObject();
        var selfTraits = Arr(self["traits"]) ?? new JsonArray();
        var selfValues = Arr(self["values"]) ?? new JsonArray();
        var selfBounds = Arr(self["boundaries"]) ?? new JsonArray();
        var openWishes = wishes.Select(Obj).Count(w => w is not null && S(w["status"], "open") == "open");
        AddCard("状态",
            KV("多巴胺", F1(chem["dopamine"])),
            KV("皮质醇", F1(chem["cortisol"])),
            KV("血清素", F1(chem["serotonin"])),
            KV("体力", F1(energy["level"])),
            KV("执念", $"{openWishes} 条"),
            KV("器官", $"{activeOrgans} 个"),
            KV("自我", $"{selfTraits.Count + selfValues.Count + selfBounds.Count} 条"),
            KV("冲动", assess.Count > 0 ? $"{D(assess["urge"], 0):0} / 100" : "—"));

        var botName = S(cfg["botName"]).Length > 0 ? S(cfg["botName"]) : "AuraLife";
        var ownerName = S(cfg["ownerName"]).Length > 0 ? S(cfg["ownerName"]) : "主人";
        var driveCfg = Obj(cfg["drive"]) ?? new JsonObject();
        var bootAt = L(boot["at"], 0) > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(L(boot["at"], 0)).ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " 加载"
            : "旧版（DSH 还没重启加载新代码）";
        var modelLine = S(mdl["model"]).Length > 0
            ? $"{S(mdl["model"])} @{S(mdl["provider"])} · 思考：{S(mdl["reasoningEffort"])}"
            : "默认";
        var ratio = ctx["ratio"]?.GetValue<double>() ?? 0;
        AddCard("现在",
            KV("总开关", B(cfg["enabled"], true) ? "开" : "关"),
            KV("Ta 认为Ta 是", S(idn["name"]).Length > 0 ? S(idn["name"]) : botName),
            KV("Ta 认为你是", S(idn["ownerName"]).Length > 0 ? S(idn["ownerName"]) : ownerName),
            KV("主动搭话", B(driveCfg["enabled"]) ? "开" : "关"),
            KV("模型", modelLine),
            KV("AuraLife 启动", bootAt),
            KV("上下文", $"{ratio:0.#}% (估算 {N(ctx["tokens"])}/{N(ctx["window"])})"));

        var hist = Arr(chem["history"]) ?? new JsonArray();
        var histKids = new List<UIElement>();
        if (hist.Count == 0) histKids.Add(Text("还没有变化记录。", dim: true));
        for (var i = Math.Max(0, hist.Count - 30); i < hist.Count; i++)
        {
            if (Obj(hist[i]) is not { } h) continue;
            var parts = new List<string>();
            foreach (var k in new[] { "dopamine", "cortisol", "serotonin" })
            {
                var d = D(h[k]);
                if (Math.Abs(d) < 0.05) continue;
                var zh = k switch { "dopamine" => "多巴胺", "cortisol" => "皮质醇", _ => "血清素" };
                parts.Add(d > 0 ? $"{zh} ↑{d:0.#}" : $"{zh} ↓{Math.Abs(d):0.#}");
            }
            var reason = S(h["reason"]);
            var line = parts.Count > 0
                ? string.Join(" · ", parts) + (reason.Length > 0 ? " — " + reason : "")
                : reason.Length > 0 ? "— " + reason : "—";
            histKids.Add(CompactCard(
                Text(line, size: 12.5),
                Text(Fmt(L(h["at"])), dim: true, size: 11)));
        }
        AddCard("内分泌变化记录", histKids.ToArray());

        var urge = D(assess["urge"], 0);
        var rhythm = Obj(drive["rhythm"]) ?? new JsonObject();
        var quietFrom = S(rhythm["quietFrom"]).Length > 0 ? S(rhythm["quietFrom"]) : "02:00";
        var quietTo = S(rhythm["quietTo"]).Length > 0 ? S(rhythm["quietTo"]) : "07:00";
        AddCard("身体",
            KV("体力", $"{Math.Round(D(energy["level"], 0)):0} / 100"),
            KV("冲动（主动找你的动力）", assess.Count > 0 ? $"{urge:0} / 100" : "（还没自我评估过）"),
            KV("当前作息", $"{quietFrom}-{quietTo}"));

        var wishKids = new List<UIElement>();
        if (wishes.Count == 0) wishKids.Add(Text("心里还没有惦记的事。", dim: true));
        foreach (var it in wishes)
        {
            var w = Obj(it) ?? new JsonObject();
            var text = S(w["text"]);
            if (text.Length == 0) continue;
            var open = S(w["status"]) == "open";
            string meta;
            if (!open)
            {
                meta = "已了结";
            }
            else
            {
                var ageH = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - L(w["createdAt"], 0)) / 3600_000.0);
                var baseT = double.IsFinite(D(w["baseTension"])) ? D(w["baseTension"]) : 80;
                var rate = double.IsFinite(D(w["tensionRate"])) ? D(w["tensionRate"]) : 5;
                var relief = double.IsFinite(D(w["relief"])) ? D(w["relief"]) : 0;
                var tension = Math.Max(0, Math.Min(100, Math.Round(baseT + ageH * rate - relief)));
                var used = L(w["lastUsedAt"], 0) > 0 ? $" · 上次拿来当由头 {Fmt(L(w["lastUsedAt"], 0))}" : " · 还没拿来当过由头";
                meta = $"惦记中 · 想念 {tension:0}/100{used}";
            }
            wishKids.Add(CompactCard(
                Text(text, size: 13),
                Text(meta, dim: true, size: 11)));
        }
        AddCard("执念", wishKids.ToArray());

        var alarmKids = new List<UIElement>();
        if (alarms.Count == 0) alarmKids.Add(Text("Ta 还没给自己设闹钟。", dim: true));
        var alarmRows = alarms
            .Select(Obj)
            .Where(a => a is not null)
            .OrderBy(a => L(a!["at"], 0))
            .ToList();
        foreach (var a in alarmRows)
        {
            var at = L(a!["at"], 0);
            var time = at > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().ToString("MM-dd HH:mm") : "时间没定";
            var fired = B(a["fired"]);
            var reason = S(a["reason"]);
            alarmKids.Add(CompactCard(
                Text(reason.Length > 0 ? reason : "（没写原因）", size: 13),
                Text(time + (fired ? " · 已响过" : ""), dim: true, size: 11)));
        }
        AddCard("闹钟", alarmKids.ToArray());

        var personaKids = new List<UIElement>();
        personaKids.Add(KV("Ta 认为Ta 是", S(idn["name"]).Length > 0 ? S(idn["name"]) : botName));
        personaKids.Add(KV("Ta 认为你是", S(idn["ownerName"]).Length > 0 ? S(idn["ownerName"]) : ownerName));
        var idnUpd = L(idn["updatedAt"], 0);
        personaKids.Add(KV("版本", idnUpd > 0
            ? "Ta 自己改的 · " + DateTimeOffset.FromUnixTimeMilliseconds(idnUpd).ToLocalTime().ToString("yyyy-MM-dd")
            : "Ta 还没改过人格（出厂种子在用）"));
        if (S(idn["body"]).Length > 0)
        {
            personaKids.Add(Text("底色（Ta 自己定的）：", dim: true, size: 11));
            personaKids.Add(Text(S(idn["body"]), size: 12.5));
        }
        else if (S(persona["body"]).Length > 0)
        {
            var seedName = S(persona["name"]);
            personaKids.Add(Text("底色（出厂种子" + (seedName.Length > 0 ? " · " + seedName : "") + "，Ta 还没自己改）：", dim: true, size: 11));
            personaKids.Add(Text(S(persona["body"]), size: 12.5));
        }
        else
        {
            personaKids.Add(Text("出厂没写底色——Ta 的人格全看 Ta 自己长。", dim: true, size: 11));
        }
        var selfUpd = L(self["updatedAt"], 0);
        personaKids.Add(KV("上次长出新认识", selfUpd > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(selfUpd).ToLocalTime().ToString("yyyy-MM-dd")
            : "还没长出新认识"));
        foreach (var (key, head) in new[] { ("traits", "性格"), ("values", "看重"), ("boundaries", "底线") })
        {
            var arr = Arr(self[key]) ?? new JsonArray();
            // 三组标题 0 条也显示
            personaKids.Add(Text($"{head}（{arr.Count}）", dim: true, size: 11));
            if (arr.Count == 0)
            {
                personaKids.Add(Text("还没有。", dim: true, size: 11));
                continue;
            }
            foreach (var it in arr)
            {
                var o = Obj(it) ?? new JsonObject();
                var label = S(o["label"]);
                if (label.Length == 0) continue;
                var src = S(o["src"]) switch
                {
                    "told" => "Ta说过",
                    "inferred" => "我推测",
                    "self_did" => "我自己做的",
                    "manual" => "手动",
                    "imagined" => "想象的",
                    "" => "",
                    _ => S(o["src"]),
                };
                var conf = $"信度 {Math.Round(D(o["conf"], 0) * 100):0}%";
                personaKids.Add(KV(label, src.Length > 0 ? conf + " · " + src : conf));
            }
        }
        AddCard("人格", personaKids.ToArray());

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
                avatarKids.Add(Text("Ta 的头像", dim: true, size: 11));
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

        var organKids = new List<UIElement>();
        if (organs.Count == 0) organKids.Add(Text("还没有器官。", dim: true));
        foreach (var it in organs)
        {
            var o = Obj(it) ?? new JsonObject();
            var oid = S(o["id"]);
            var name = S(o["name"]);
            var desc = S(o["description"]);
            var src = S(o["source"]) == "self-made" ? "Ta 自己写的" : "内置";
            var status = S(o["status"]) switch
            {
                "active" => "运行中",
                "tripped" => "已熔断",
                _ => S(o["status"]),
            };
            var kids = new List<UIElement>
            {
                Text(name.Length > 0 ? $"{name}  {oid}" : oid, size: 12.5),
            };
            if (desc.Length > 0) kids.Add(Text(desc, dim: true, size: 11));
            var caps = Arr(o["capabilities"]) ?? new JsonArray();
            var capText = string.Join(" · ", caps.Select(c => S(c)));
            if (capText.Length > 0) kids.Add(Text($"能力：{capText}", dim: true, size: 11));
            kids.Add(Text($"来源 {src} · 状态 {status}", dim: true, size: 11));
            organKids.Add(CompactCard(kids.ToArray()));
        }
        AddCard("器官", organKids.ToArray());
    }

    private async Task BuildMemoryAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        var r = await _api.Get("api/memory");
        if (!Ok(r))
        {
            Bad(Reason(r, "读不到记忆"));
            return;
        }

        var st = Obj(r["stats"]) ?? new JsonObject();
        Body.Children.Add(Text(
            $"事实 {L(st["facts"], 0)} 条（有效 {L(st["currentFacts"], 0)} · 已失效 {L(st["superseded"], 0) + L(st["archived"], 0)}）  ·  事件 {L(st["episodes"], 0)}  ·  联想 {L(st["edges"], 0)}",
            dim: true, size: 11));

        var tabs = new[] { "事实", "事件", "联想" };
        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 12) };
        foreach (var t in tabs)
        {
            var on = _memTab == t;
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
            b.Click += (_, _) =>
            {
                _memTab = name;
                _ = BuildMemoryAsync();
            };
            bar.Children.Add(b);
        }
        Body.Children.Add(bar);

        switch (_memTab)
        {
            case "事件":
                RenderEpisodes(r);
                break;
            case "联想":
                RenderEdges(r);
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
            Body.Children.Add(Text("还没有记忆，聊几句就有了。", dim: true, size: 12));
            return;
        }
        foreach (var it in facts)
        {
            var f = Obj(it) ?? new JsonObject();
            var text = S(f["text"]);
            if (text.Length == 0) continue;
            var src = S(f["src"]) switch
            {
                "told" => "Ta 听说的",
                "inferred" => "Ta 推的",
                "self_did" => "Ta 自己做的",
                "imagined" => "Ta 想的",
                _ => S(f["src"]),
            };
            var dead = L(f["invalidAt"], 0) > 0;
            var hard = B(f["archived"]);
            var t0 = L(f["t0"], 0) > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(L(f["t0"], 0)).ToLocalTime().ToString("yyyy-MM-dd")
                : "";
            var badge = (dead ? "已失效 " : "") + (hard ? "硬档 " : "") + $"置信{D(f["conf"], 0):0.0} 命中{L(f["hits"], 0)}";
            Body.Children.Add(Card(
                Text(text, size: 13),
                Text($"{src} · {t0} · {badge}", dim: true, size: 11)));
        }
    }

    private void RenderEpisodes(JsonObject r)
    {
        var eps = Arr(r["episodes"]) ?? new JsonArray();
        if (eps.Count == 0)
        {
            Body.Children.Add(Text("还没有事件——每天会从聊天里整理出「Ta 经历了什么」。", dim: true, size: 12));
            return;
        }
        foreach (var it in eps)
        {
            var e = Obj(it) ?? new JsonObject();
            var summary = S(e["summary"]);
            if (summary.Length == 0) continue;
            var t0 = L(e["t0"], 0) > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(L(e["t0"], 0)).ToLocalTime().ToString("MM-dd HH:mm") : "";
            var t1 = L(e["t1"], 0) > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(L(e["t1"], 0)).ToLocalTime().ToString("MM-dd HH:mm") : "";
            Body.Children.Add(Card(
                Text(summary, size: 13),
                Text(t0 + " ~ " + t1, dim: true, size: 11)));
        }
    }

    private void RenderEdges(JsonObject r)
    {
        var edges = Arr(r["edges"]) ?? new JsonArray();
        if (edges.Count == 0)
        {
            Body.Children.Add(Text("还没有联想——每天重放回忆时会把相关的事连成线。", dim: true, size: 12));
            return;
        }
        // a/b 是 fact/episode 的 id，映射到各自文本
        var label = new Dictionary<string, string>();
        foreach (var it in Arr(r["facts"]) ?? new JsonArray())
        {
            if (Obj(it) is { } f && S(f["id"]).Length > 0) label[S(f["id"])] = S(f["text"]);
        }
        foreach (var it in Arr(r["episodes"]) ?? new JsonArray())
        {
            if (Obj(it) is { } e && S(e["id"]).Length > 0) label[S(e["id"])] = S(e["summary"]);
        }
        string Name(string id) =>
            id.Length > 0 && label.TryGetValue(id, out var t) && t.Length > 0 ? t : id;
        foreach (var it in edges)
        {
            var e = Obj(it) ?? new JsonObject();
            var kind = S(e["kind"]);
            var kindZh = kind == "evidence" ? "凭据" : kind == "assoc" ? "关联" : kind;
            var why = S(e["why"]);
            var at = L(e["at"], 0);
            var meta = (kindZh.Length > 0 ? kindZh + " · " : "")
                + $"强度 {(int)Math.Round(D(e["w"], 0) * 100)}%"
                + (why.Length > 0 ? " · " + why : "")
                + (at > 0 ? " · " + Fmt(at) : "");
            Body.Children.Add(Card(
                Text($"{Name(S(e["a"]))} ↔ {Name(S(e["b"]))}", size: 13),
                Text(meta, dim: true, size: 11)));
        }
    }

    private async Task BuildLogsPageAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var clear = IconBtn("\uE74D", "清空日志", danger: true, action: async () =>
        {
            var r = await _api.Post("api/logs/clear", new JsonObject());
            if (Ok(r)) Say($"清掉了 {L(r["cleared"])} 条");
            else Bad(Reason(r, "没清掉"));
            await BuildLogsPageAsync();
        });
        bar.Children.Add(clear);
        HeadRight.Children.Add(bar);

        var r = await _api.Get("api/logs");
        if (!Ok(r))
        {
            AddCard(null, Text(Reason(r, "读不到日志（要先以主人身份登录）"), dim: true));
            return;
        }
        var logs = Arr(r["logs"]) ?? new JsonArray();
        var sb = new StringBuilder();
        if (logs.Count == 0) sb.Append("还没有日志");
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
        AddCard(null, view);
    }

    // 调试面板：模块 + 动作 + 参数 JSON → POST /api/debug
    private Task BuildDebugAsync()
    {
        ResetBody();
        HeadRight.Children.Clear();

        // consolidate/replay 会烧 token，标出来
        static string ActLabel(string a) => a is "consolidate" or "replay" ? a + "（会烧 token）" : a;

        var mods = new (string Mod, string[] Acts)[]
        {
            ("memory", new[] { "list", "consolidate", "replay", "seed", "forget", "clear" }),
            ("chemistry", new[] { "set", "reset", "event" }),
            ("energy", new[] { "set", "reset", "spend" }),
            ("wishes", new[] { "list", "add", "resolve", "clear" }),
            ("self", new[] { "list", "set", "remove", "reset" }),
            ("identity", new[] { "set", "reset" }),
            ("alarm", new[] { "list", "set", "cancel", "clear" }),
            ("chat", new[] { "inject", "prune" }),
        };
        var modNames = mods.Select(m => m.Mod).ToArray();
        var modSel = Sel(modNames, modNames, "memory");
        var actSel = Sel(mods[0].Acts.Select(ActLabel).ToArray(), mods[0].Acts, "list");
        modSel.SelectionChanged += (_, _) =>
        {
            var m = SelValue(modSel);
            var acts = mods.FirstOrDefault(x => x.Mod == m).Acts ?? mods[0].Acts;
            actSel.Items.Clear();
            foreach (var a in acts) actSel.Items.Add(new ComboBoxItem { Content = ActLabel(a), Tag = a });
            if (actSel.Items.Count > 0) actSel.SelectedIndex = 0;
        };
        var argsBox = Input("{}", 480, multi: true, height: 60);
        var resultBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 220,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Theme.Brush("Bg"),
        };

        AddCard("调试台",
            Text("这里能改记忆/生命状态，别在正式陪伴数据上乱玩。", dim: true, size: 11),
            Field("模块", modSel),
            Field("动作", actSel),
            Field("参数（JSON，会合到 module / action 上）", argsBox),
            Btn("执行", async () =>
            {
                var body = new JsonObject
                {
                    ["module"] = SelValue(modSel),
                    ["action"] = SelValue(actSel),
                };
                var args = argsBox.Text.Trim();
                if (args.Length > 0)
                {
                    try
                    {
                        if (JsonNode.Parse(args) is JsonObject o)
                            foreach (var kv in o) body[kv.Key] = kv.Value?.DeepClone();
                        else
                        {
                            Bad("参数得是一个 JSON 对象，像 {\"text\": \"...\"}");
                            return;
                        }
                    }
                    catch
                    {
                        Bad("参数不是合法 JSON");
                        return;
                    }
                }
                var action = SelValue(actSel);
                // 会调模型的走慢请求
                var resp = action is "consolidate" or "replay"
                    ? await _api.PostSlow("api/debug", body)
                    : await _api.Post("api/debug", body);
                resultBox.Text = Js(resp, 4000);
                if (Ok(resp)) Say("执行好了");
                else Bad(Reason(resp, "没执行成"));
            }, "primary"),
            Field("结果", resultBox));

        AddCard("试一下（会调模型）",
            Wrap(
                Btn("让Ta现在来找你", () => RunTestAsync("drive", "让Ta现在来找你")),
                Btn("让Ta写一篇日记", () => RunTestAsync("diary", "让Ta写一篇日记")),
                Btn("让Ta回访评论", () => RunTestAsync("social", "让Ta回访评论"))));
        return Task.CompletedTask;
    }
}
