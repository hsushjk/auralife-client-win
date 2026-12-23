using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AuraLife.Windows;

// 独立调试台：对齐 web 调试台（app.js:309-526）
// 左：状态快照（11 行，5 秒自动刷新）；右：测试按钮 + 8 模块动作（结构化表单）+ 操作结果（pretty JSON + 复制 + 最近 20 次）
public partial class DebugWindow : Window
{
    private sealed record FieldControl(DebugField Field, Func<string> Read);

    private readonly Api _api;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly List<(string Label, string Body)> _history = new();
    private readonly Dictionary<string, StackPanel> _formHosts = new();
    private readonly Dictionary<Button, DispatcherTimer> _armed = new();
    private bool _closed;
    private string _lastOut = "";

    public DebugWindow(Api api)
    {
        _api = api;
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshSnapshotAsync();
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusText.Text = "";
        };
        _api.SessionExpired += OnSessionExpired;
        BuildActions();
    }

    private void OnSessionExpired()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            StatusText.Text = "登录状态已失效，请重新登录。";
            Close();
        });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await VerifyOwnerAsync();
        if (_closed) return;
        await RefreshSnapshotAsync();
        _timer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _api.SessionExpired -= OnSessionExpired;
        _timer.Stop();
        _statusTimer.Stop();
        foreach (var t in _armed.Values) t.Stop();
        _armed.Clear();
    }

    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    // 调试台只给主人：普通客人进来只会看到提示并关闭（对齐 web isOwner 门槛）
    private async Task VerifyOwnerAsync()
    {
        try
        {
            var st = await _api.State();
            if (!Api.Ok(st)) return;
            var role = (st["me"] as JsonObject)?["role"] is JsonValue rv ? rv.ToString() : "";
            if (role.Length > 0 && role != "owner")
            {
                MessageBox.Show(this, "只有主人能这么做。", "调试台", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
            }
        }
        catch
        {
            // 读不到角色不拦（断网/旧服务端），动作本身服务端还会再校验
        }
    }

    private void BuildActions()
    {
        foreach (var mod in DebugActionCatalog.Modules)
        {
            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            var forms = new StackPanel();
            _formHosts[mod.Name] = forms;

            foreach (var action in mod.Actions)
            {
                var btn = new Button
                {
                    Style = (Style)FindResource("GhostButton"),
                    Content = action.Title,
                    Tag = action,
                    Margin = new Thickness(0, 0, 6, 6),
                };
                btn.Click += OnActionClick;
                buttons.Children.Add(btn);
            }

            var body = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
            body.Children.Add(buttons);
            body.Children.Add(forms);

            var expander = new Expander
            {
                Header = new TextBlock { Text = mod.Title, FontWeight = FontWeights.SemiBold, FontSize = 13 },
                Content = body,
                IsExpanded = mod.Name is "memory" or "identity",
                Margin = new Thickness(0, 0, 0, 4),
                Foreground = Theme.Brush("Fg"),
            };
            ActionsPanel.Children.Add(expander);
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not DebugAction action) return;

        if (action.Fields.Length > 0)
        {
            ToggleForm(action);
            return;
        }

        if (action.Dangerous && !await ConfirmDangerAsync(btn, action)) return;
        await ExecuteAsync(action, new Dictionary<string, string>(), btn);
    }

    // 危险动作两击：第一击变红「再点一次确认」，3 秒内再点才执行
    private async Task<bool> ConfirmDangerAsync(Button btn, DebugAction action)
    {
        if (_armed.TryGetValue(btn, out var timer) && timer.IsEnabled)
        {
            timer.Stop();
            _armed.Remove(btn);
            RestoreButton(btn, action);
            return true;
        }

        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _armed.Remove(btn);
            RestoreButton(btn, action);
        };
        _armed[btn] = t;
        t.Start();
        btn.Content = "再点一次确认";
        btn.Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0x64, 0x6B));
        await Task.CompletedTask;
        return false;
    }

    private static void RestoreButton(Button btn, DebugAction action)
    {
        btn.Content = action.Title;
        btn.ClearValue(ForegroundProperty);
    }

    private void ToggleForm(DebugAction action)
    {
        if (!_formHosts.TryGetValue(action.Module, out var host)) return;
        var tag = action.Module + "." + action.Action;
        foreach (var child in host.Children.OfType<Border>().ToList())
        {
            if (child.Tag as string == tag)
            {
                host.Children.Remove(child);
                return;
            }
        }
        host.Children.Add(BuildForm(action));
    }

    private Border BuildForm(DebugAction action)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = action.Module + "." + action.Action + " · " + action.Title,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var controls = new List<FieldControl>();
        foreach (var field in action.Fields)
        {
            var label = new TextBlock
            {
                Text = field.Label,
                Foreground = Theme.Brush("Dim"),
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 3),
            };
            panel.Children.Add(label);

            if (field.Kind == DebugFieldKind.Select)
            {
                var combo = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
                var labels = field.Options ?? Array.Empty<string>();
                var values = field.OptionValues ?? labels;
                foreach (var l in labels) combo.Items.Add(l);
                var idx = Array.IndexOf(values, field.Default);
                combo.SelectedIndex = idx >= 0 ? idx : 0;
                var opts = values;
                panel.Children.Add(combo);
                controls.Add(new FieldControl(field, () =>
                {
                    var i = combo.SelectedIndex;
                    return i >= 0 && i < opts.Length ? opts[i] : "";
                }));
            }
            else if (field.Kind == DebugFieldKind.Multiline)
            {
                var box = new TextBox
                {
                    Text = field.Default,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 64,
                    MaxHeight = 120,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Margin = new Thickness(0, 0, 0, 2),
                };
                panel.Children.Add(box);
                controls.Add(new FieldControl(field, () => box.Text));
            }
            else
            {
                var box = new TextBox
                {
                    Text = field.Default,
                    Width = field.Kind == DebugFieldKind.Number ? 120 : 300,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                if (field.Kind == DebugFieldKind.Number && field.Min is not null && field.Max is not null)
                    box.ToolTip = $"范围 {field.Min} ~ {field.Max}";
                else if (field.Hint is { Length: > 0 })
                    box.ToolTip = field.Hint;
                panel.Children.Add(box);
                controls.Add(new FieldControl(field, () => box.Text));
            }
        }

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var run = new Button
        {
            Content = "执行",
            Style = (Style)FindResource("GhostButton"),
            Margin = new Thickness(0, 0, 8, 0),
        };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)FindResource("GhostButton"),
        };

        Border? card = null;
        run.Click += async (_, _) =>
        {
            var values = new Dictionary<string, string>();
            foreach (var c in controls) values[c.Field.Key] = c.Read();
            run.IsEnabled = false;
            try
            {
                await ExecuteAsync(action, values, run);
            }
            finally
            {
                run.IsEnabled = true;
                if (card is not null && card.Parent is StackPanel host) host.Children.Remove(card);
            }
        };
        cancel.Click += (_, _) =>
        {
            if (card is not null && card.Parent is StackPanel host) host.Children.Remove(card);
        };
        row.Children.Add(run);
        row.Children.Add(cancel);
        panel.Children.Add(row);

        card = new Border
        {
            Tag = action.Module + "." + action.Action,
            Background = Theme.Brush("Bg"),
            BorderBrush = Theme.Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 4, 0, 6),
            Child = panel,
        };
        return card;
    }

    private async Task ExecuteAsync(DebugAction action, Dictionary<string, string> values, Button? sender)
    {
        JsonObject payload;
        try
        {
            payload = action.Build(values);
        }
        catch (InvalidOperationException ex)
        {
            Status("参数错误：" + ex.Message, success: false);
            return;
        }

        var body = new JsonObject
        {
            ["module"] = action.Module,
            ["action"] = action.Action,
        };
        foreach (var kv in payload.ToList())
        {
            body[kv.Key] = kv.Value?.DeepClone();
        }

        if (sender is not null) sender.IsEnabled = false;
        Status("执行中…", success: true);
        try
        {
            var resp = action.Slow ? await _api.PostSlow("api/debug", body) : await _api.Post("api/debug", body);
            var ok = Api.Ok(resp);
            ShowResult(action.Module + "." + action.Action, resp);
            Status(ok ? action.Module + "." + action.Action + " 完成" : Api.ReasonOf(resp, "失败"), ok);
        }
        catch (Exception ex)
        {
            Status("执行失败：" + ex.Message, success: false);
        }
        finally
        {
            if (sender is not null) sender.IsEnabled = true;
        }
        await RefreshSnapshotAsync();
    }

    private async void OnTestDrive(object sender, RoutedEventArgs e) => await RunTestAsync("drive", DriveBtn);

    private async void OnTestDiary(object sender, RoutedEventArgs e) => await RunTestAsync("diary", DiaryBtn);

    private async void OnTestSocial(object sender, RoutedEventArgs e) => await RunTestAsync("social", SocialBtn);

    private async Task RunTestAsync(string what, Button btn)
    {
        btn.IsEnabled = false;
        Status("正在执行…", success: true);
        try
        {
            var resp = await _api.Post("api/test", new JsonObject { ["what"] = what });
            ShowResult("test:" + what, resp);
            Status(Api.Ok(resp) ? "执行完成" : Api.ReasonOf(resp, "失败"), Api.Ok(resp));
        }
        catch (Exception ex)
        {
            Status("执行失败：" + ex.Message, success: false);
        }
        finally
        {
            btn.IsEnabled = true;
        }
        await RefreshSnapshotAsync();
    }

    private void ShowResult(string label, JsonObject resp)
    {
        _lastOut = resp.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        OutBox.Text = _lastOut;
        _history.Insert(0, ($"{DateTime.Now:HH:mm:ss}  {label}", _lastOut));
        if (_history.Count > 20) _history.RemoveRange(20, _history.Count - 20);
        HistoryBox.Items.Clear();
        foreach (var (l, _) in _history) HistoryBox.Items.Add(l);
        HistoryBox.SelectedIndex = -1;
    }

    private void OnHistoryPick(object sender, SelectionChangedEventArgs e)
    {
        var i = HistoryBox.SelectedIndex;
        if (i < 0 || i >= _history.Count) return;
        _lastOut = _history[i].Body;
        OutBox.Text = _lastOut;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_lastOut.Length == 0)
        {
            Status("暂无可复制的结果", success: false);
            return;
        }
        try
        {
            Clipboard.SetText(_lastOut);
            Status("已复制", success: true);
        }
        catch
        {
            var ok = MainWindow.TrySetClipboard(_lastOut);
            Status(ok ? "已复制" : "复制失败：剪贴板暂不可用，请稍后再试", success: ok);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshSnapshotAsync();

    private void Status(string text, bool success)
    {
        StatusText.Text = text;
        StatusText.Foreground = success
            ? Theme.Brush("Dim")
            : new SolidColorBrush(Color.FromRgb(0xF0, 0x64, 0x6B));
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    // 11 行状态快照，逐行对齐 web（app.js:399-425）
    private async Task RefreshSnapshotAsync()
    {
        if (_closed) return;
        JsonObject life;
        JsonObject selfResp;
        try
        {
            var tasks = new[] { _api.Get("api/life"), _api.Get("api/self") };
            await Task.WhenAll(tasks);
            life = tasks[0].Result;
            selfResp = tasks[1].Result;
        }
        catch
        {
            SnapText.Text = "无法读取 /api/life（未登录或接口异常）";
            SnapAt.Text = "5 秒自动刷新 · " + DateTime.Now.ToString("HH:mm:ss");
            return;
        }

        if (!Api.Ok(life))
        {
            SnapText.Text = "无法读取 /api/life（未登录或接口异常）";
            SnapAt.Text = "5 秒自动刷新 · " + DateTime.Now.ToString("HH:mm:ss");
            return;
        }

        var c = life["chemistry"] as JsonObject ?? new JsonObject();
        var en = life["energy"] as JsonObject ?? new JsonObject();
        var wishesArr = life["wishes"] as JsonArray ?? new JsonArray();
        var alarms = life["alarms"] as JsonArray ?? new JsonArray();
        var identity = life["identity"] as JsonObject ?? new JsonObject();
        var memory = life["memory"] as JsonObject ?? new JsonObject();
        var drive = life["drive"] as JsonObject ?? new JsonObject();
        var context = life["context"] as JsonObject;
        var boot = life["boot"] as JsonObject;
        var selfObj = life["self"] as JsonObject;
        var selfArr = life["self"] as JsonArray;
        var selfData = (selfResp["self"] as JsonObject) ?? selfObj ?? new JsonObject();

        var open = wishesArr.OfType<JsonObject>().Where(w => Str(w["status"]) == "open").ToList();
        var closedN = wishesArr.OfType<JsonObject>().Count(w => Str(w["status"]) == "closed");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var sb = new StringBuilder();
        sb.Append("内分泌  多巴胺 ").Append(Fx(c["dopamine"], 50))
          .Append(" · 皮质醇 ").Append(Fx(c["cortisol"], 20))
          .Append(" · 血清素 ").Append(Fx(c["serotonin"], 50))
          .Append("（基线 50/20/50，半衰 25/90/180 分钟）\n");

        var hist = (c["history"] as JsonArray)?.OfType<JsonObject>().Take(8).ToList() ?? new List<JsonObject>();
        if (hist.Count > 0)
        {
            sb.Append("  最近事件：\n");
            foreach (var h in hist)
            {
                var d = D(h["dopamine"]);
                sb.Append("    ").Append(Fmt(h["at"])).Append("  ")
                  .Append(d > 0 ? "+" : "").Append(Fx(h["dopamine"] == null ? d : h["dopamine"]))
                  .Append('/').Append(Fx(h["cortisol"]))
                  .Append('/').Append(Fx(h["serotonin"])).Append("  ")
                  .Append(Str(h["reason"])).Append('\n');
            }
        }
        else
        {
            sb.Append("  最近事件：（没有）\n");
        }

        sb.Append("体力    ").Append(Math.Round(D(en["level"], 100))).Append("/100\n");

        sb.Append("执念    未了 ").Append(open.Count).Append(" 条 · 已了结 ").Append(closedN).Append(" 条\n");
        foreach (var w in open.Take(6))
        {
            sb.Append("  ・").Append(Str(w["text"]))
              .Append("（想念 ").Append(Fx(WishTension(w, now)))
              .Append("/100 · 基础 ").Append(Fx(w["baseTension"], 0))
              .Append("）");
            var id = Str(w["id"]);
            if (id.Length > 8) sb.Append("  #").Append(id[..8]);
            sb.Append('\n');
        }

        var alarmsOpen = alarms.OfType<JsonObject>().Where(a => !IsTrue(a["fired"])).Take(4).ToList();
        sb.Append("闹钟    ").Append(alarmsOpen.Count).Append(" 个未响");
        if (alarmsOpen.Count > 0)
        {
            sb.Append("：").Append(string.Join("；", alarmsOpen.Select(a => Fmt(a["at"]) + " " + Str(a["reason"]))));
        }
        sb.Append('\n');

        var selfCount = selfArr?.Count ?? CountSelf(selfData);
        var version = selfData["version"];
        sb.Append("自我    ").Append(selfCount).Append(" 条");
        if (version is not null) sb.Append(" · v").Append(version.ToJsonString());
        sb.Append('\n');

        var name = Str(identity["name"]);
        sb.Append("身份    ");
        if (name.Length > 0)
        {
            sb.Append(name).Append(" · 叫你「").Append(Str(identity["ownerName"])).Append("」");
        }
        else
        {
            sb.Append("还没改（用出厂种子）");
        }
        if (Str(identity["body"]).Length > 0) sb.Append(" · 底色已自定");
        sb.Append('\n');

        sb.Append("记忆    ").Append(L(memory["currentFacts"])).Append(" 条生效 · ")
          .Append(L(memory["episodes"])).Append(" 事件 · ")
          .Append(L(memory["edges"])).Append(" 联想\n");

        sb.Append("主动搭话  今日 ").Append(L(drive["count"])).Append(" 次");
        if (drive["lastAssess"] is JsonObject la)
        {
            sb.Append(" · 最近评估 ").Append(Fmt(la["at"]))
              .Append(' ').Append(IsTrue(la["awake"]) ? "醒着" : "在睡")
              .Append(" 冲动 ").Append(L(la["urge"])).Append("/100");
        }
        else
        {
            sb.Append(" · 还没评估过");
        }
        var lastSpoke = drive["lastSpokeAt"];
        if (lastSpoke is not null && L(lastSpoke) > 0)
        {
            sb.Append(" · 上次开口 ").Append(Fmt(lastSpoke));
            if (IsTrue(drive["coldMarked"])) sb.Append(" · 已记「被冷落」");
        }
        sb.Append(IsTrue(drive["inQuiet"]) ? " · ⚠ 睡眠时段" : " · 醒着时段");
        sb.Append("（阈值 ").Append(L(drive["threshold"], 55)).Append("）\n");

        if (context is not null)
        {
            sb.Append("上下文  ").Append(Fx(context["ratio"])).Append("% (估算 ")
              .Append(L(context["tokens"])).Append('/').Append(L(context["window"])).Append(')');
            if (D(context["ratio"]) >= 85) sb.Append(" ⚠ 快满了");
            sb.Append('\n');
        }

        if (boot is not null && L(boot["at"]) > 0)
        {
            sb.Append("代码    ").Append(Fmt(boot["at"])).Append(" 加载\n");
        }
        else
        {
            sb.Append("代码    ⚠ 旧版（DSH 没重启，新代码没生效）\n");
        }

        SnapText.Text = sb.ToString().TrimEnd('\n');
        SnapAt.Text = "5 秒自动刷新 · " + DateTime.Now.ToString("HH:mm:ss");
    }

    private static int CountSelf(JsonObject self)
    {
        var n = 0;
        foreach (var k in new[] { "traits", "values", "boundaries" })
        {
            if (self[k] is JsonArray a) n += a.Count;
        }
        return n;
    }

    private static double WishTension(JsonObject w, long now)
    {
        if (w["tension"] is JsonValue tv && tv.TryGetValue<double>(out var direct)) return direct;
        var b = D(w["baseTension"], 80);
        var rate = D(w["tensionRate"], 5);
        var since = L(w["lastUsedAt"]) > 0 ? L(w["lastUsedAt"]) : L(w["createdAt"]);
        if (since <= 0) return b;
        var minutes = Math.Max(0, (now - since) / 60000.0);
        return Math.Clamp(b + rate * minutes / 60.0, 0, 100);
    }

    private static string Str(JsonNode? n)
    {
        if (n is null) return "";
        try { return n is JsonValue v ? v.ToString() : n.ToJsonString(); }
        catch { return ""; }
    }

    private static bool IsTrue(JsonNode? n)
    {
        return n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    private static double D(JsonNode? n, double def = 0)
    {
        if (n is JsonValue v)
        {
            try { return v.GetValue<double>(); } catch { }
        }
        return def;
    }

    private static long L(JsonNode? n, long def = 0)
    {
        if (n is JsonValue v)
        {
            try { return v.GetValue<long>(); } catch { }
            try { return (long)v.GetValue<double>(); } catch { }
        }
        return def;
    }

    private static string Fx(JsonNode? n, double def = 0) => (Math.Round(D(n, def) * 10) / 10).ToString("0.#");

    private static string Fmt(JsonNode? ms)
    {
        var t = L(ms);
        return t > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(t).ToLocalTime().ToString("MM/dd HH:mm") : "—";
    }
}