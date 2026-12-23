using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace AuraLife.Windows;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<Bubble> _items = new();
    private readonly Dictionary<string, Msg> _msgs = new();
    private Api? _api;
    private CancellationTokenSource? _streamCts;
    // SSE 重连：n 从 0 起，等待 min(30s, 1s*2^min(5,n))；断开/恢复提示各只弹一次
    private int _streamRetries;
    private bool _streamWasDown;
    // 本会话 chatId（api/state 的 me.subject），过滤其他会话事件
    private string _chatId = "";
    // 录音起始时间：超过 60s 自动停止并发出（服务端只收 1~60s）
    private DateTime _recStartedAt;
    private bool _typingSent;
    private bool _hasMore;
    private bool _loadingOlder;
    private bool _stickToBottom = true;
    // 钉住的消息：前插/图片撑高后按 y 增量补回视口
    private string? _pinId;
    private double _pinContentY;
    private DateTime _pinUntil;
    private WinForms.NotifyIcon? _tray;
    // 气泡通知去抖：Windows 排队逐条放，太密会积压
    private DateTime _lastTipAt = DateTime.MinValue;
    private static readonly TimeSpan TipGap = TimeSpan.FromSeconds(6);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    private const int SW_RESTORE = 9;
    private readonly DispatcherTimer _voiceTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    // 录音计时：到 60s 自动停下来发出（服务端只收 1~60 秒）
    private readonly DispatcherTimer _recTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private MediaPlayer? _voicePlayer;
    private Bubble? _voiceBubble;
    private bool _recording;
    private static readonly SolidColorBrush RecBg = new(Color.FromRgb(0x4A, 0x20, 0x26));

    // 未发/失败气泡，永远垫在列表最后
    private readonly List<Bubble> _pendingRows = new();

    // mediaId -> 本地路径，列表重建后按钮仍是「打开」
    private readonly Dictionary<string, string> _filePaths = new();
    private string _lastDayKey = "";
    private int _unread;
    private string _search = "";
    // 待引用消息：输入区上方的预览条，发送成功才清（失败保留以便重试）
    private QuoteRef? _pendingQuote;
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.4) };
    // 头像 5 连击提示、第 6 击开调试面板，2.5s 内连点才累计
    private int _avatarTaps;
    private readonly DispatcherTimer _avatarTapTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    private ImageSource? _wallpaper;
    // 云公告：本会话已弹过的最高版本（SSE 广播与启动 GET 可能先后到）
    private int _announcementShown;
    // 当前独立分节窗口，azone 事件重载空间列表用
    private SettingsWindow? _sectionWindow;
    private bool _closed;
    private bool _loggingOut;
    // 是否主人（角色 owner）：记忆/日志/调试入口都只给主人
    private bool _isOwner;
    private DebugWindow? _debugWindow;
    // 服务端给的 AI 名字（改名会跟随），默认 AuraLife 只是没拿到时的占位
    private string _botName = "AuraLife";
    private bool _stateLoading;
    // 定期拉 /api/state：启动时服务端可能还没起，或之后被改名
    private readonly DispatcherTimer _stateTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    private static string BaseDir => Path.GetDirectoryName(Environment.ProcessPath)!;
    private static string StorePath => Path.Combine(BaseDir, "client.json");
    private static string DraftPath => Path.Combine(BaseDir, "draft.txt");

    public MainWindow()
    {
        InitializeComponent();
        MsgList.ItemsSource = _items;
        _voiceTimer.Tick += OnVoiceTick;
        _recTimer.Tick += OnRecTick;
        _draftTimer.Tick += OnDraftTick;
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBox.Visibility = Visibility.Collapsed;
        };
        _avatarTapTimer.Tick += (_, _) =>
        {
            _avatarTapTimer.Stop();
            _avatarTaps = 0;
        };
        _stateTimer.Tick += (_, _) => _ = LoadStateAsync();
        Theme.Changed += OnThemeChanged;
        LoadSaved();
        InitTray();
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _voiceTimer.Stop();
            _recTimer.Stop();
            _draftTimer.Stop();
            _toastTimer.Stop();
            _stateTimer.Stop();
            try { _streamCts?.Cancel(); } catch { }
            _tray?.Dispose();
            _tray = null;
            Theme.Changed -= OnThemeChanged;
        };
    }

    private void LoadSaved()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var j = JsonNode.Parse(File.ReadAllText(StorePath)) as JsonObject;
            var b = j?["base"]?.GetValue<string>() ?? "";
            var user = j?["user"]?.GetValue<string>() ?? "";
            var token = j?["token"]?.GetValue<string>() ?? "";
            if (b.Length > 0) AddrBox.Text = b;
            if (user.Length > 0) UserBox.Text = user;
            if (token.Length > 0 && b.Length > 0)
            {
                _api = new Api(b) { Token = token };
                _api.SessionExpired += OnSessionExpired;
                ShowChat();
                _ = StartAsync();
            }
        }
        catch { }
    }

    private void Save(string? token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            var j = new JsonObject
            {
                ["base"] = Normalize(AddrBox.Text),
                ["user"] = UserBox.Text.Trim(),
                ["token"] = token ?? _api?.Token ?? "",
            };
            File.WriteAllText(StorePath, j.ToJsonString());
        }
        catch { }
    }

    private static string Normalize(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return "";
        if (!s.StartsWith("http://") && !s.StartsWith("https://"))
        {
            var hostPort = s.Split('/')[0];
            var hasPort = hostPort.Contains(':') && hostPort[(hostPort.LastIndexOf(':') + 1)..].All(char.IsDigit);
            s = "http://" + (hasPort ? hostPort : hostPort + ":2332") + s[hostPort.Length..];
        }
        return s.TrimEnd('/');
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        ConnectBtn.IsEnabled = false;
        ConnectMsg.Text = "";
        var baseUrl = Normalize(AddrBox.Text);
        var user = UserBox.Text.Trim();
        var pass = PassBox.Password;
        if (baseUrl.Length == 0 || user.Length == 0 || pass.Length == 0)
        {
            ConnectMsg.Text = "请填写地址、用户名和密码。";
            ConnectBtn.IsEnabled = true;
            return;
        }
        try
        {
            var failReason = await DoLogin(baseUrl, user, pass, insecure: false);
            if (failReason is null) return;

            // https 失败多为自签证书：抓指纹让用户核对
            if (baseUrl.StartsWith("https://"))
            {
                var fp = await Api.CaptureFingerprintAsync(baseUrl + "/api/state");
                if (!string.IsNullOrEmpty(fp))
                {
                    var key = baseUrl["https://".Length..].TrimEnd('/');
                    var result = MessageBox.Show(
                        this,
                        "服务器用的是自签证书，系统不认。\n\n指纹（SHA-256）：\n" + fp + "\n\n如果和你在别处看到的指纹一致，就点「是」信任并连接。",
                        "信任这个证书吗？",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (result == MessageBoxResult.Yes)
                    {
                        Api.AcceptCert(key, fp);
                        await DoLogin(baseUrl, user, pass, insecure: true);
                        return;
                    }
                }
            }
            ConnectMsg.Text = failReason;
        }
        catch (Exception ex)
        {
            ConnectMsg.Text = "连接失败：" + ex.Message;
        }
        finally
        {
            ConnectBtn.IsEnabled = true;
        }
    }

    private async Task<string?> DoLogin(string baseUrl, string user, string pass, bool insecure)
    {
        var api = new Api(baseUrl, insecure);
        var r = await api.Login(user, pass);
        if (!OkOf(r))
        {
            api.Dispose();
            return ReasonOf(r, "登录失败，请检查用户名和密码。");
        }
        if (r["token"] is JsonValue tv && tv.TryGetValue<string>(out var token)) api.Token = token;
        try { _streamCts?.Cancel(); } catch { }
        _api?.Dispose();
        api.SessionExpired += OnSessionExpired;
        _api = api;
        Save(api.Token);
        ShowChat();
        await StartAsync();
        return null;
    }

    // 会话失效：token 过期，或服务端回 200 + {ok:false,reason:'没登录'} / 401。
    // 不能只提示，否则界面停在假在线状态，后续操作全失败。
    private void OnSessionExpired()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnSessionExpired));
            return;
        }
        if (_closed || _api is null) return;
        Toast("登录状态已失效，请重新登录。");
        DoLogout();
    }

    private void ShowChat()
    {
        ConnectPanel.Visibility = Visibility.Collapsed;
        ChatPanel.Visibility = Visibility.Visible;
        InputBox.Focus();
    }

    private async Task StartAsync()
    {
        var api = _api;
        if (api is null) return;
        // 名字/权限和聊天记录分开拉：任何一边失败都不该拖住另一边
        _ = LoadStateAsync();
        if (!_stateTimer.IsEnabled) _stateTimer.Start();
        try
        {
            var page = await api.MessagesPage("last");
            _msgs.Clear();
            foreach (var m in page.Messages)
                if (m.Id.Length > 0) _msgs[m.Id] = m;
            _hasMore = page.HasMore;
            _stickToBottom = true;
            RebuildRows(keepOffset: false);
            UpdateOlder();
            Scroll.ScrollToEnd();
        }
        catch (Exception ex)
        {
            StateText.Text = "无法读取消息：" + ex.Message;
        }
        _ = LoadAvatarAsync();
        _ = LoadWallpaperAsync();
        RestoreDraft();
        ConnectStream();
        _ = CheckAnnouncementAsync();
    }

    // 云公告：服务端按版本号去重，任一端确认过其它端就不再弹。fresh=false 说明已经看过。
    private async Task CheckAnnouncementAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var r = await api.Get("api/announcement");
            if (!OkOf(r)) return;
            if (r["announcement"] is not JsonObject ann) return;
            if (r["fresh"] is not JsonValue fv || !fv.TryGetValue<bool>(out var fresh) || !fresh) return;
            ShowAnnouncement(ann);
        }
        catch { }
    }

    // 弹一次公告（同版本只弹一次）；点了「知道了」才回 ack。
    private void ShowAnnouncement(JsonObject ann)
    {
        var ver = ann["version"] is JsonValue av && av.TryGetValue<int>(out var v) ? v : 0;
        if (ver <= _announcementShown) return;
        var body = Str(ann["body"], "") + (ann["date"] is JsonValue dv && dv.TryGetValue<string>(out var date) && date.Length > 0 ? "\n\n" + date : "");
        if (string.IsNullOrWhiteSpace(body)) return;
        _announcementShown = ver;
        var title = ver > 0 ? $"公告 v{ver} · {Str(ann["title"], "公告")}" : "公告";
        var api = _api;
        if (MessageBox.Show(this, body, title, MessageBoxButton.OK, MessageBoxImage.Information) == MessageBoxResult.OK && api is not null)
            _ = api.Post("api/announcement/ack");
    }

    // 云公告用：JsonNode 安全取字符串（本文件没有 SettingsWindow 的 S 重载，别在那边找）
    private static string Str(JsonNode? n, string def) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) ? s : def;

    private async Task LoadStateAsync()
    {
        var api = _api;
        if (api is null || _stateLoading) return;
        _stateLoading = true;
        try
        {
            var s = await api.State();
            // 服务端版本决定 SSE 走票据还是老 ?token=
            var ver = s["version"] is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : "";
            if (ver.Length > 0) api.ServerVersion = ver;
            // 引用是 1.91.78 新增：旧服务端隐藏「引用这条」（发了也会被忽略）
            Bubble.QuoteEnabled = ver.Length == 0 || Api.VersionCompare(ver, "1.91.78") >= 0;
            // 本会话 chatId：SSE 事件按它过滤
            if (s["me"] is JsonObject mm && mm["subject"] is JsonValue sj && sj.TryGetValue<string>(out var subj)) _chatId = subj;
            // 老服务端可能只在 api/config 里给名字
            var name = BotNameOf(s);
            if (name.Length == 0)
            {
                try { name = BotNameOf(await api.Get("api/config")); }
                catch { }
            }
            if (name.Length > 0) ApplyBotName(name);

            // 老服务端无 me.role，退回 api/config 的 owner
            var role = "";
            if (s["me"] is JsonObject me && me["role"] is JsonValue rv && rv.TryGetValue<string>(out var rs)) role = rs;
            var owner = role == "owner";
            if (role.Length == 0)
            {
                try
                {
                    var cfg = await api.Get("api/config");
                    owner = cfg["owner"] is JsonValue ov && ov.TryGetValue<bool>(out var ob) && ob;
                }
                catch { }
            }
            SetOwnerNav(owner);
        }
        catch { }
        finally { _stateLoading = false; }
    }

    private static string BotNameOf(JsonObject o) =>
        o["botName"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    private void ApplyBotName(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name == _botName) return;
        _botName = name;
        TitleText.Text = name;
        try
        {
            var items = _tray?.ContextMenuStrip?.Items;
            if (items is { Count: > 0 }) items[0].Text = "显示 " + name;
        }
        catch { }
        UpdateUnread();
    }

    private async Task LoadAvatarAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var bytes = await api.FetchBytes("api/avatar");
            var img = bytes is null ? null : await Task.Run(() => ImageUtil.ToImage(bytes));
            if (img is null)
            {
                AvatarBox.Visibility = Visibility.Collapsed;
                AvatarImage.Source = null;
                return;
            }
            AvatarImage.Source = img;
            AvatarBox.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private async Task LoadWallpaperAsync()
    {
        try
        {
            var path = Path.Combine(BaseDir, "wallpaper.jpg");
            _wallpaper = File.Exists(path)
                ? await Task.Run(() => ImageUtil.ToImage(File.ReadAllBytes(path)))
                : null;
        }
        catch { _wallpaper = null; }
        ApplyBackdrop();
    }

    private void ConnectStream()
    {
        var api = _api;
        if (api is null) return;
        _streamCts?.Cancel();
        var cts = new CancellationTokenSource();
        _streamCts = cts;
        var ct = cts.Token;
        _streamRetries = 0;
        _streamWasDown = false;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                // 1) 每次（重）连都重新取一次性票据；老服务端返回 null 则退回 ?token=
                string? ticket = null;
                try
                {
                    ticket = await api.StreamTicketAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    var reason = ex.Message;
                    Dispatcher.Invoke(() =>
                    {
                        StateText.Text = "连接断了，正在自动重连…";
                        if (_streamWasDown) return;
                        _streamWasDown = true;
                        Toast("实时连接凭证获取失败，正在重试…" + (reason.Length > 0 ? "（" + reason + "）" : ""));
                    });
                    await BackoffAsync(ct);
                    continue;
                }
                // 2) 连接 SSE。ticket 一次性，绝不能让 EventSource 自动重放同一 URL
                try
                {
                    await api.StreamAsync(
                        ticket: ticket,
                        onMessage: m => Dispatcher.Invoke(() => AddMessage(m)),
                        onOpen: () => Dispatcher.Invoke(() =>
                        {
                            StateText.Text = "已连接";
                            _streamRetries = 0;
                            if (_streamWasDown)
                            {
                                _streamWasDown = false;
                                Toast("连接已恢复");
                            }
                            // 每次连上/重连都补拉一次名字：启动时服务端可能还没起来
                            _ = LoadStateAsync();
                            // 断线期间漏掉的消息按 id 去重补拉
                            _ = ResyncAsync();
                            // 断线期间服务端可能拉到公告，连上后兜底检查一次
                            _ = CheckAnnouncementAsync();
                        }),
                        ct: ct,
                        onTyping: on => Dispatcher.Invoke(() => StateText.Text = on ? _botName + " 正在输入…" : "已连接"),
                        onHistory: (oldest, more) => Dispatcher.Invoke(() => TrimBefore(oldest, more)),
                        onRotate: () => Dispatcher.Invoke(() => _ = ReloadAfterRotateAsync()),
                        onNudge: text => Dispatcher.Invoke(() => Toast("Ta 主动找你：" + (string.IsNullOrWhiteSpace(text) ? "想你了" : text))),
                        onAzone: () => Dispatcher.Invoke(() => _sectionWindow?.RefreshSpace()),
                        onAnnouncement: root => Dispatcher.Invoke(() =>
                        {
                            // 服务端拉到新公告时广播；fresh 才弹（已确认过的其它端处理过）
                            var fr = root["fresh"] is JsonValue fv && fv.TryGetValue<bool>(out var b) && b;
                            if (fr && root["announcement"] is JsonObject ann) ShowAnnouncement(ann);
                        }),
                        chatId: _chatId);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    Dispatcher.Invoke(() =>
                    {
                        StateText.Text = "连接断了，正在自动重连…";
                        if (_streamWasDown) return;
                        _streamWasDown = true;
                        Toast("连接断了，正在自动重连…" + (ex.Message.Length > 0 ? "（" + ex.Message + "）" : ""));
                    });
                }
                if (ct.IsCancellationRequested) break;
                await BackoffAsync(ct);
            }
        }, ct);
    }

    // 指数退避：1s,2s,4s,8s,16s,30s,30s…（对齐 web：min(30s, 1s*2^min(5,n))）
    private async Task BackoffAsync(CancellationToken ct)
    {
        var n = Math.Min(5, _streamRetries);
        if (_streamRetries < 5) _streamRetries++;
        var ms = Math.Min(30000, 1000 * (int)Math.Pow(2, n));
        try { await Task.Delay(ms, ct); } catch { }
    }

    private async Task ResyncAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var lastT = _msgs.Values.Select(m => m.T).DefaultIfEmpty(0).Max();
            var page = await api.MessagesPage("last");
            var added = new List<Msg>();
            var changed = 0;
            foreach (var m in page.Messages)
            {
                if (m.Id.Length == 0) continue;
                if (_msgs.TryGetValue(m.Id, out var old))
                {
                    // 同一 id 内容更新（heard/媒体信息）：补拉时也要刷新
                    if (old == m) continue;
                    _msgs[m.Id] = m;
                    changed++;
                    continue;
                }
                _msgs[m.Id] = m;
                added.Add(m);
            }
            _hasMore = page.HasMore || _hasMore;
            foreach (var m in page.Messages) ReconcilePending(m);
            if (changed > 0)
            {
                RebuildRows(keepOffset: true);
                UpdateOlder();
                UpdateUnread();
                return;
            }
            if (added.Count == 0) return;
            if (added.All(m => m.T >= lastT))
            {
                // 全是新消息就追加，避免整表重排闪屏
                foreach (var m in added.OrderBy(x => x.T))
                    AppendRealRow(m, loadPic: true);
                if (_stickToBottom) Scroll.ScrollToEnd();
            }
            else
            {
                RebuildRows(keepOffset: true);
            }
            UpdateOlder();
            UpdateUnread();
        }
        catch { }
    }

    // rotate：上下文满、服务端换新的一段继续。旧聊天记录都还在，不能清空列表也不能说「已归档」。
    private async Task ReloadAfterRotateAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var page = await api.MessagesPage("last");
            var added = 0;
            foreach (var m in page.Messages)
            {
                if (m.Id.Length == 0) continue;
                if (_msgs.ContainsKey(m.Id)) { _msgs[m.Id] = m; continue; }
                _msgs[m.Id] = m;
                added++;
            }
            _hasMore = page.HasMore;
            if (added > 0) RebuildRows(keepOffset: false);
            UpdateOlder();
            if (_stickToBottom && added > 0) Scroll.ScrollToEnd();
            // 窗口不在前台时用短文案；前台用完整文案
            Toast(IsActive
                ? "这一段聊得有点长了，接着换新的一段继续（之前的聊天记录都还在）"
                : "刚才那段聊得长，已经换到新的一段继续");
        }
        catch (Exception ex)
        {
            StateText.Text = "换新会话后重拉记录失败：" + ex.Message;
        }
    }

    private void RebuildRows(bool keepOffset)
    {
        var offset = Scroll.VerticalOffset;
        var extent = Scroll.ExtentHeight;
        var stick = _stickToBottom;
        _items.Clear();
        _lastDayKey = "";
        foreach (var m in _msgs.Values.OrderBy(x => x.T).ThenBy(x => x.Id))
        {
            if (!MatchesSearch(m)) continue;
            AppendRealRow(m, loadPic: true);
        }
        foreach (var b in _pendingRows)
            if (!_items.Contains(b)) _items.Add(b);
        _stickToBottom = stick;
        if (keepOffset)
        {
            Scroll.UpdateLayout();
            // 布局落地后再补一次：UpdateLayout 后 ExtentHeight 常未算新页
            Scroll.ScrollToVerticalOffset(offset + (Scroll.ExtentHeight - extent));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Scroll.ScrollToVerticalOffset(offset + (Scroll.ExtentHeight - extent));
            }), DispatcherPriority.Loaded);
        }
        else if (stick)
        {
            Scroll.ScrollToEnd();
        }
        UpdateUnread();
    }

    // 视口顶第一条真实消息（日期条/待发气泡不算）
    private (string id, double contentY)? TopAnchor()
    {
        var content = (FrameworkElement)Scroll.Content;
        foreach (var b in _items)
        {
            if (b.Id.Length == 0) continue;
            if (b.IsDivider) continue; // 日期条 Id 非空但不能当锚点
            if (MsgList.ItemContainerGenerator.ContainerFromItem(b) is not FrameworkElement fe) continue;
            var viewY = fe.TranslatePoint(new Point(0, 0), Scroll).Y;
            if (viewY < -1) continue;
            var contentY = fe.TranslatePoint(new Point(0, 0), content).Y;
            return (b.Id, contentY);
        }
        return null;
    }

    // 按锚点 y 增量滚，用户滚动不改 contentY 故不抢滚
    private void PinToAnchor()
    {
        if (_pinId is null) return;
        if (DateTime.UtcNow > _pinUntil) { _pinId = null; return; }
        var content = (FrameworkElement)Scroll.Content;
        foreach (var b in _items)
        {
            if (b.Id != _pinId) continue;
            if (MsgList.ItemContainerGenerator.ContainerFromItem(b) is not FrameworkElement fe) return;
            var contentY = fe.TranslatePoint(new Point(0, 0), content).Y;
            var delta = contentY - _pinContentY;
            if (Math.Abs(delta) > 0.5)
            {
                Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + delta);
                _pinContentY = contentY;
            }
            return;
        }
    }

    private DispatcherTimer? _pinTimer;
    private int _pinTicks;

    // 先补一次，图片异步撑高后每 80ms 续补
    private void RepinDeferred()
    {
        if (_pinId is null) return;
        Dispatcher.BeginInvoke(new Action(PinToAnchor), DispatcherPriority.Loaded);
        Dispatcher.BeginInvoke(new Action(PinToAnchor), DispatcherPriority.ApplicationIdle);
        _pinTicks = 0;
        if (_pinTimer is null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
            timer.Tick += (_, _) => PinTick(timer);
            _pinTimer = timer;
        }
        _pinTimer.Stop();
        _pinTimer.Start();
    }

    private void PinTick(DispatcherTimer timer)
    {
        PinToAnchor();
        if (_pinId is null || ++_pinTicks > 60) // 60 × 80ms = 4.8s
        {
            timer.Stop();
            _pinTimer = null;
        }
    }

    private void AppendRealRow(Msg m, bool loadPic)
    {
        var day = DayKey(m.T);
        if (day != _lastDayKey)
        {
            _lastDayKey = day;
            InsertBeforeFailed(Bubble.Divider(DayLabel(m.T)));
        }
        var b = MakeBubble(m);
        InsertBeforeFailed(b);
        if (loadPic) _ = LoadPicAsync(b, m);
    }

    private void InsertBeforeFailed(Bubble b)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Out is not null)
            {
                _items.Insert(i, b);
                return;
            }
        }
        _items.Add(b);
    }

    private void AddMessage(Msg m)
    {
        var isNew = true;
        if (m.Id.Length > 0)
        {
            if (_msgs.TryGetValue(m.Id, out _))
            {
                // 同一 id 会重发（如语音转写补 heard）：按 id upsert，不能追加成两条
                isNew = false;
                _msgs[m.Id] = m;
                ReplaceBubble(m);
            }
            else
            {
                _msgs[m.Id] = m;
            }
        }
        if (isNew)
        {
            ReconcilePending(m);
            AppendRealRow(m, loadPic: true);
        }
        if (_stickToBottom) Scroll.ScrollToEnd();
        if (m.Who != "user" && (!IsActive || !_stickToBottom))
        {
            _unread++;
            if (!IsActive) Notify(m);
        }
        UpdateUnread();
    }

    // 服务端回显/补拉回来的真实消息到了：把还在列表里的乐观气泡按内容对上并移除，
    // 这样 SSE 断线时自己发的消息不会「消失」，也不会出现重复两条。
    // 匹配先精确后宽松：带得上特征（文本、文件名、表情 md5、语音时长、引用 id）就按特征对，
    // 对不上才退回「同类第一条」——避免手机端同时发的同类消息把这里的待发气泡提前收走。
    private void ReconcilePending(Msg m)
    {
        if (m.Who != "user") return;
        Bubble? loose = null;
        foreach (var b in _pendingRows.ToList())
        {
            var o = b.Out;
            if (o is null || o.Kind != m.Kind) continue;
            var quoteEq = (o.Quote is null) == (m.Quote is null)
                && (o.Quote is null || o.Quote.Id == m.Quote?.Id);
            var match = o.Kind switch
            {
                "text" => o.Text == m.Text && quoteEq,
                "file" => o.Name == m.FileName || (m.Text.Length > 0 && m.Text.Contains(o.Name)),
                "sticker" => m.Sticker.Length == 0 || o.StickerMd5 == m.Sticker,
                "voice" => m.Dur <= 0 || Math.Abs(o.Dur - m.Dur) <= 1,
                _ => true, // 图片：回显里没有可对齐的特征
            };
            if (!match)
            {
                loose ??= b; // 记住第一个同类但特征不符的，兜底用
                continue;
            }
            RemoveRow(b);
            return;
        }
        if (loose is not null) RemoveRow(loose);
    }

    // 已有气泡原地换成新数据（Bubble 大部分字段 init-only，只能换实例）
    private void ReplaceBubble(Msg m)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id != m.Id || _items[i].Out is not null) continue;
            var fresh = MakeBubble(m);
            _items[i] = fresh;
            _ = LoadPicAsync(fresh, m);
            return;
        }
    }

    private void TrimBefore(long oldest, bool hasMore)
    {
        _hasMore = hasMore;
        var gone = _msgs.Values.Where(m => m.T < oldest).ToList();
        if (gone.Count > 0)
        {
            foreach (var m in gone) _msgs.Remove(m.Id);
            RebuildRows(keepOffset: true);
        }
        UpdateOlder();
    }

    private async Task LoadOlderAsync()
    {
        var api = _api;
        if (api is null || _loadingOlder || !_hasMore) return;
        _loadingOlder = true;
        UpdateOlder();
        // 先记锚点再拉页，新页前插后按锚点摆回
        var anchor = TopAnchor();
        try
        {
            var before = _msgs.Values.Select(m => m.T).DefaultIfEmpty(0).Min();
            var page = await api.MessagesPage("prev", before);
            var added = 0;
            foreach (var m in page.Messages)
            {
                if (m.Id.Length == 0 || _msgs.ContainsKey(m.Id)) continue;
                _msgs[m.Id] = m;
                added++;
            }
            _hasMore = page.HasMore;
            if (added > 0)
            {
                // 交给 PinToAnchor 补偿，RebuildRows 不再自滚否则双倍
                RebuildRows(keepOffset: false);
                if (anchor is { } a)
                {
                    _pinId = a.id;
                    _pinContentY = a.contentY;
                    _pinUntil = DateTime.UtcNow.AddSeconds(5);
                    // 先同步钉一次，异步撑高交给 RepinDeferred
                    Scroll.UpdateLayout();
                    PinToAnchor();
                    RepinDeferred();
                }
            }
        }
        catch (Exception ex)
        {
            StateText.Text = "无法加载更早的记录：" + ex.Message;
        }
        finally
        {
            _loadingOlder = false;
            UpdateOlder();
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 列表长高时不重算粘底，否则误判成滚上去了
        if (e.ExtentHeightChange == 0)
            _stickToBottom = Scroll.VerticalOffset + Scroll.ViewportHeight >= Scroll.ScrollableHeight - 30;
        // 只有前台+停在底部才清未读，否则后台消息会立刻清掉红点
        if (_stickToBottom && IsActive && _unread > 0) ClearUnread();
        else UpdateUnread();
        if (e.ExtentHeightChange != 0) return;
    }

    private void OnLoadOlder(object sender, RoutedEventArgs e) => _ = LoadOlderAsync();

    private void UpdateOlder()
    {
        OlderBtn.Content = _loadingOlder ? "正在加载…" : "查看更早的记录";
        OlderBtn.IsEnabled = !_loadingOlder;
        OlderBtn.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
        OlderHint.Visibility = !_hasMore && _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateUnread()
    {
        Title = _unread > 0 ? $"{_botName} ({_unread})" : _botName;
        JumpBtn.Visibility = _unread > 0 && !_stickToBottom ? Visibility.Visible : Visibility.Collapsed;
        if (_tray is null) return;
        try
        {
            var t = _unread > 0 ? $"{_botName} ({_unread})" : _botName;
            _tray.Text = t.Length > 63 ? t[..63] : t;
        }
        catch { }
    }

    private void ClearUnread()
    {
        if (_unread == 0)
        {
            UpdateUnread();
            return;
        }
        _unread = 0;
        UpdateUnread();
    }

    private void OnActivated(object sender, EventArgs e) => ClearUnread();

    private void OnJumpBottom(object sender, RoutedEventArgs e)
    {
        _stickToBottom = true;
        Scroll.ScrollToEnd();
        ClearUnread();
    }

    private void OpenSearch()
    {
        SearchBar.Visibility = Visibility.Visible;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseSearch()
    {
        SearchBar.Visibility = Visibility.Collapsed;
        SearchBox.Clear();
        _search = "";
        SearchHint.Text = "在已加载的消息里搜索（文字 / 名字 / 说明）…";
        SearchHint.Visibility = Visibility.Visible;
        RebuildRows(keepOffset: false);
        InputBox.Focus();
    }

    private void OnSearchClose(object sender, RoutedEventArgs e) => CloseSearch();

    private void OnToggleSearch(object sender, RoutedEventArgs e)
    {
        if (SearchBar.Visibility == Visibility.Visible) CloseSearch();
        else OpenSearch();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var q = SearchBox.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (q == _search) return;
        _search = q;
        RebuildRows(keepOffset: false);
        if (_search.Length == 0)
        {
            StateText.Text = "已连接";
            return;
        }
        var n = _items.Count(b => b.Out is null && !b.IsDivider);
        StateText.Text = n == 0 ? "没有找到匹配的消息" : $"找到 {n} 条匹配";
        Scroll.ScrollToTop();
    }

    private bool MatchesSearch(Msg m)
    {
        if (_search.Length == 0) return true;
        return Has(m.Text) || Has(m.Name) || Has(m.Caption) || Has(m.Who) || Has(m.FileName);
    }

    private bool Has(string s) => s.Length > 0 && s.Contains(_search, StringComparison.OrdinalIgnoreCase);

    private Bubble MakeBubble(Msg m)
    {
        var mine = m.Who == "user";
        var expired = m.MediaExpired;
        var media = !expired && m.Kind is "image" or "sticker";
        var voice = !expired && m.Kind == "voice";
        var file = m.Kind == "file";
        var fileOk = file && !expired;

        var body = media || voice || fileOk
            ? ""
            : m.Kind switch
            {
                "sticker" => string.IsNullOrWhiteSpace(m.Caption)
                    ? (string.IsNullOrWhiteSpace(m.Name) ? "[表情]" : m.Name)
                    : m.Caption,
                "image" => mine ? "[图片]" : "[Ta 发来一张图]",
                "file" => mine ? "[文件]" : "[Ta 发来一个文件]",
                _ => m.Text,
            };
        if (expired) body = m.Kind switch
        {
            // 语音过期但有转写时，按 web 的做法只显示「听成了：…」
            "voice" => m.Heard.Trim().Length > 0 ? "" : "[语音已过期]",
            "file" => "文件已过期",
            _ => "图片已过期",
        };

        var t = m.T > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(m.T).ToLocalTime() : DateTimeOffset.Now;
        var voiceLen = voice ? (m.Dur > 0 ? $"{m.Dur}″" : "语音") : "";
        var bg = media ? Brushes.Transparent : Theme.Brush(mine ? "MineBg" : "TaBg");

        return new Bubble
        {
            Id = m.Id,
            Kind = m.Kind,
            Text = m.Text,
            Body = body,
            Clock = t.ToString("HH:mm"),
            Align = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Bg = bg,
            NormalBg = bg,
            Voice = voice ? m.Voice : "",
            VoiceTotalSec = voice ? m.Dur : 0,
            VoiceLen = voiceLen,
            VoiceLenIdle = voiceLen,
            Heard = m.Kind == "voice" ? m.Heard.Trim() : "",
            VoiceVisibility = voice ? Visibility.Visible : Visibility.Collapsed,
            PlainTextVisibility = media || voice || fileOk ? Visibility.Collapsed : Visibility.Visible,
            MediaId = m.MediaId,
            FileName = file ? (m.FileName.Length > 0 ? m.FileName : "文件") : "",
            FileSizeText = file ? FileSizeTextOf(m.Bytes) : "",
            FileVisibility = fileOk ? Visibility.Visible : Visibility.Collapsed,
            FileBtnText = fileOk && m.MediaId.Length > 0 && _filePaths.ContainsKey(m.MediaId) ? "打开" : "下载",
            QuoteId = m.Quote?.Id ?? "",
            QuoteName = m.Quote is null ? "" : (m.Quote.Who == "bot" ? _botName : "你"),
            QuoteText = m.Quote?.Text ?? "",
        };
    }

    private static string FileSizeTextOf(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        > 0 => $"{bytes} B",
        _ => "0 B",
    };

    private async Task LoadPicAsync(Bubble bubble, Msg m)
    {
        try
        {
            if (m.Kind == "image" && m.MediaId.Length > 0 && _api is not null)
            {
                var path = await MediaCache.FetchAsync(_api, m.MediaId);
                if (path is null) return;
                var bytes = await File.ReadAllBytesAsync(path);
                await SetPicOrGifAsync(bubble, bytes);
                return;
            }
            if (m.Kind == "image" && m.Image.Length > 0)
            {
                await SetPicOrGifAsync(bubble, Convert.FromBase64String(m.Image));
                return;
            }
            if (m.Kind == "sticker" && m.Sticker.Length > 0 && _api is not null)
            {
                var bytes = await _api.FetchBytes(_api.StickerUrl(m.Sticker));
                if (bytes is not null) await SetPicOrGifAsync(bubble, bytes);
            }
        }
        catch { }
        finally
        {
            // 图片撑高会挪内容，翻页期间重新钉
            if (_pinId is not null) RepinDeferred();
        }
    }

    private async Task SetPicOrGifAsync(Bubble bubble, byte[] bytes)
    {
        if (ImageUtil.IsGif(bytes))
        {
            // GIF 不能 Freeze（停动画）且必须在 UI 线程建
            var gif = ImageUtil.ToImageOrGif(bytes);
            if (gif is not null) bubble.Pic = gif;
            return;
        }
        // 静态图后台解码 + Freeze，避免卡 UI
        var img = await Task.Run(() => ImageUtil.ToImage(bytes));
        if (img is not null) bubble.Pic = img;
    }

    private static string DayKey(long ms) =>
        ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd") : "";

    private static string DayLabel(long ms)
    {
        var when = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().Date : DateTime.Today;
        var today = DateTime.Today;
        if (when == today) return "今天";
        if (when == today.AddDays(-1)) return "昨天";
        return when.Year == today.Year ? when.ToString("M月d日") : when.ToString("yyyy年M月d日");
    }

    private async void OnSend(object sender, RoutedEventArgs e) => await SendInputAsync();

    private async Task SendInputAsync()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0 || _api is null) return;
        await SendOutAsync(new Outbox { Kind = "text", Text = text }, clearInput: text);
    }

    private async Task SendOutAsync(Outbox o, string? clearInput = null)
    {
        var api = _api;
        if (api is null) return;
        // 待引用挂到这次发送上：成功才清预览条（失败保留，方便原样重试）
        if (o.Quote is null && _pendingQuote is not null) o = CloneWithQuote(o, _pendingQuote);
        var row = AddPendingRow(o);
        var (ok, reason) = await TrySendAsync(api, o);
        if (ok)
        {
            // 不能立刻 RemoveRow：服务端 POST /api/messages 只回 {ok:true}，
            // 真实消息要等 SSE 回显；以前直接移除，SSE 一断用户就看着自己消息消失。
            // 这里保留乐观气泡（清掉「发送中」），SSE 回显/补拉时按内容对上调 RemoveRow。
            row.MarkSent();
            if (o.Quote is not null) ClearPendingQuote();
            if (clearInput is not null && InputBox.Text.Trim() == clearInput) InputBox.Clear();
            if (o.Kind == "text") ClearDraft();
        }
        else
        {
            row.MarkFailed(reason);
        }
    }

    private static Outbox CloneWithQuote(Outbox o, QuoteRef q) => new()
    {
        Kind = o.Kind,
        Text = o.Text,
        B64 = o.B64,
        Mime = o.Mime,
        Name = o.Name,
        Dur = o.Dur,
        StickerMd5 = o.StickerMd5,
        Quote = q,
    };

    private Bubble AddPendingRow(Outbox o)
    {
        var bg = Theme.Brush("MineBg");
        var b = new Bubble
        {
            Id = "",
            Kind = o.Kind,
            Text = o.Text,
            Body = o.Label,
            Align = HorizontalAlignment.Right,
            Bg = bg,
            NormalBg = bg,
            Out = o,
            PlainTextVisibility = Visibility.Visible,
            QuoteId = o.Quote?.Id ?? "",
            QuoteName = o.Quote is null ? "" : (o.Quote.Who == "bot" ? _botName : "你"),
            QuoteText = o.Quote?.Text ?? "",
        };
        b.MarkSending();
        _pendingRows.Add(b);
        _items.Add(b);
        if (_stickToBottom) Scroll.ScrollToEnd();
        return b;
    }

    private void RemoveRow(Bubble b)
    {
        _pendingRows.Remove(b);
        _items.Remove(b);
    }

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b || b.Out is null) return;
        var api = _api;
        if (api is null) return;
        var o = b.Out;
        b.MarkSending();
        var (ok, reason) = await TrySendAsync(api, o);
        if (ok)
        {
            b.MarkSent();
            // 重试成功也算发送成功：清掉同一引用的预览条
            if (o.Quote is not null && _pendingQuote is not null && _pendingQuote.Id == o.Quote.Id) ClearPendingQuote();
            if (o.Kind == "text" && InputBox.Text.Trim() == o.Text) InputBox.Clear();
            if (o.Kind == "text") ClearDraft();
        }
        else
        {
            b.MarkFailed(reason);
        }
    }

    private void OnDiscard(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b || b.Out is null) return;
        RemoveRow(b);
    }

    private static async Task<(bool Ok, string Reason)> TrySendAsync(Api api, Outbox o)
    {
        JsonObject r;
        try
        {
            var q = o.Quote is null ? null : Api.QuoteToJson(o.Quote);
            r = o.Kind switch
            {
                "image" => await api.SendImage(o.B64, o.Mime, o.Name, q),
                "voice" => await api.SendVoice(o.B64, o.Mime, o.Dur, q),
                "sticker" => await api.SendSticker(o.StickerMd5, q),
                "file" => await api.SendFiles(new[] { (o.B64, o.Name, o.Mime) }, q),
                _ => await api.SendText(o.Text, q),
            };
        }
        catch (Exception ex)
        {
            return (false, "发送失败：" + ex.Message);
        }
        if (OkOf(r)) return (true, "");
        return (false, ReasonOf(r, "发送失败"));
    }

    private static bool OkOf(JsonObject? r) =>
        r?["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok;

    private static string ReasonOf(JsonObject? r, string fallback)
    {
        if (r?["reason"] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s;
        if (r?["message"] is JsonValue mv && mv.TryGetValue<string>(out var ms) && !string.IsNullOrWhiteSpace(ms)) return ms;
        return fallback;
    }

    private void OnInputKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SendInputAsync();
    }

    private void OnInputFocus(object sender, RoutedEventArgs e)
    {
        if (StickerBar.Visibility == Visibility.Visible) StickerBar.Visibility = Visibility.Collapsed;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_api is null) return;
        var on = InputBox.Text.Length > 0;
        if (on != _typingSent)
        {
            _typingSent = on;
            _ = _api.Typing(on);
        }
        // 停手 500ms 再落盘
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void OnDraftTick(object? sender, EventArgs e)
    {
        _draftTimer.Stop();
        SaveDraft();
    }

    private void SaveDraft()
    {
        try
        {
            var text = InputBox.Text;
            if (text.Length == 0)
            {
                if (File.Exists(DraftPath)) File.Delete(DraftPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(DraftPath)!);
            File.WriteAllText(DraftPath, text);
        }
        catch { }
    }

    private void RestoreDraft()
    {
        try
        {
            if (InputBox.Text.Length > 0 || !File.Exists(DraftPath)) return;
            var t = File.ReadAllText(DraftPath);
            if (t.Length == 0) return;
            InputBox.Text = t;
            InputBox.CaretIndex = t.Length;
        }
        catch { }
    }

    private void ClearDraft()
    {
        _draftTimer.Stop();
        try { if (File.Exists(DraftPath)) File.Delete(DraftPath); } catch { }
    }

    private async void OnPickImage(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "挑一张图",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            StateText.Text = "正在压缩图片…";
            var name = Path.GetFileName(dlg.FileName);
            var (b64, mime) = await Task.Run(() => ImageUtil.Prepare(dlg.FileName));
            if (b64.Length * 3L / 4 > 10L * 1024 * 1024)
            {
                StateText.Text = "已连接";
                Toast("图片过大（上限 10MB）");
                return;
            }
            StateText.Text = "已连接";
            await SendOutAsync(new Outbox { Kind = "image", B64 = b64, Mime = mime, Name = name });
        }
        catch (Exception ex)
        {
            StateText.Text = "已连接";
            Toast("发送失败：" + ex.Message);
        }
    }

    private async void OnPickFile(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "挑一个文件发给 Ta",
            Filter = "所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            StateText.Text = "正在读取文件…";
            var info = new FileInfo(dlg.FileName);
            if (info.Length == 0)
            {
                StateText.Text = "已连接";
                Toast("不能发送空文件");
                return;
            }
            // 服务端上限：请求体 32MB，files[].data（base64）≥30MB 会被静默丢弃。
            // 原始文件按 4/3 膨胀，约 22.5MB 起就不安全，这里按 base64 长度做拦截。
            var b64Len = (info.Length + 2) / 3 * 4;
            if (b64Len >= 30L * 1024 * 1024)
            {
                StateText.Text = "已连接";
                Toast("文件过大（编码后超过 30MB 上限），请拆分或压缩后重发");
                return;
            }
            var bytes = await File.ReadAllBytesAsync(dlg.FileName);
            var name = Path.GetFileName(dlg.FileName);
            StateText.Text = "已连接";
            await SendOutAsync(new Outbox
            {
                Kind = "file",
                Name = name,
                B64 = Convert.ToBase64String(bytes),
                Mime = MimeOfPath(name),
            });
        }
        catch (Exception ex)
        {
            StateText.Text = "已连接";
            Toast("发送失败：" + ex.Message);
        }
    }

    private async void OnFileAction(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b || b.Kind != "file") return;
        var api = _api;
        if (api is null || b.FileBusy) return;

        if (_filePaths.TryGetValue(b.MediaId, out var existing))
        {
            OpenFile(existing);
            return;
        }
        if (b.MediaId.Length == 0)
        {
            Toast("这个文件已不可用");
            return;
        }
        b.FileBusy = true;
        try
        {
            var bytes = await api.MediaBytes(b.MediaId);
            if (bytes is null || bytes.Length == 0)
            {
                Toast("文件已过期");
                return;
            }
            var name = b.FileName.Length > 0 ? b.FileName : "file";
            var safe = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
            if (safe.Length == 0) safe = "file";
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            var path = UniquePath(Path.Combine(downloads, safe));
            await File.WriteAllBytesAsync(path, bytes);
            _filePaths[b.MediaId] = path;
            b.FileBtnText = "打开";
            Toast("已下载到「下载」文件夹");
            OpenFile(path);
        }
        catch (Exception ex)
        {
            Toast("下载失败：" + ex.Message);
        }
        finally
        {
            b.FileBusy = false;
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; i < 1000; i++)
        {
            var p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    private void OpenFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            Toast("无法打开，请在「下载」文件夹中查找：\n" + path);
        }
    }

    private static string MimeOfPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".md" => "text/markdown",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".json" => "application/json",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream",
    };

    private void OnVoice(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        if (!_recording) StartRecording();
        else StopRecordingAndSend();
    }

    private void StartRecording()
    {
        var err = Mci.Start();
        if (err.Length > 0)
        {
            StateText.Text = "无法开始录音：" + err;
            return;
        }
        _recording = true;
        _recStartedAt = DateTime.UtcNow;
        VoiceGlyph.Text = "\uE71A";
        VoiceBtn.SetCurrentValue(BackgroundProperty, RecBg);
        StateText.Text = "正在录音，再次点击结束并发送（最长 60 秒）";
        _recTimer.Start();
    }

    // 60 秒自动停下来发出去：服务端只收 1~60 秒，超了会拒
    private void OnRecTick(object? sender, EventArgs e)
    {
        if (!_recording)
        {
            _recTimer.Stop();
            return;
        }
        if ((DateTime.UtcNow - _recStartedAt).TotalSeconds < 60) return;
        _recTimer.Stop();
        StopRecordingAndSend();
    }

    private void StopRecordingAndSend()
    {
        if (!_recording) return;
        _recTimer.Stop();
        _recording = false;
        VoiceGlyph.Text = "\uE720";
        VoiceBtn.ClearValue(BackgroundProperty);
        var path = Path.Combine(Path.GetTempPath(), $"aurachat-rec-{Guid.NewGuid():N}.wav");
        var got = Mci.StopAndRead(path);
        if (got is null)
        {
            StateText.Text = "录音失败：" + (Mci.LastError.Length > 0 ? Mci.LastError : "未知原因");
            return;
        }
        var dur = got.Value.Dur;
        if (dur < 1 || dur > 60)
        {
            Toast("语音时长需在 1 到 60 秒之间");
            return;
        }
        StateText.Text = "已连接";
        _ = SendOutAsync(new Outbox { Kind = "voice", B64 = got.Value.Base64, Mime = "audio/wav", Dur = dur });
    }

    private async void OnSticker(object sender, RoutedEventArgs e)
    {
        if (StickerBar.Visibility == Visibility.Visible)
        {
            StickerBar.Visibility = Visibility.Collapsed;
            return;
        }
        StickerBar.Visibility = Visibility.Visible;
        await FillStickersAsync();
    }

    private async Task FillStickersAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var list = await api.Stickers();
            StickerList.Children.Clear();
            if (list.Count == 0)
            {
                StickerList.Children.Add(new TextBlock
                {
                    Text = "表情库为空，可在设置中上传",
                    Foreground = Theme.Brush("Dim"),
                    Margin = new Thickness(8),
                });
                return;
            }
            foreach (var (id, name) in list)
                StickerList.Children.Add(MakeStickerButton(api, id, name));
        }
        catch (Exception ex)
        {
            StateText.Text = "表情列表加载失败：" + ex.Message;
        }
    }

    private UIElement MakeStickerButton(Api api, string id, string name)
    {
        var img = new Image { Width = 84, Height = 84, Stretch = Stretch.Uniform };
        var btn = new Button
        {
            Margin = new Thickness(4),
            Padding = new Thickness(2),
            ToolTip = name,
            Content = img,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        btn.Click += (_, _) => _ = SendOutAsync(new Outbox { Kind = "sticker", StickerMd5 = id });
        _ = Task.Run(async () =>
        {
            var bytes = await api.FetchBytes(api.StickerUrl(id));
            if (bytes is null) return;
            var bmp = ImageUtil.ToImage(bytes);
            if (bmp is null) return;
            Dispatcher.Invoke(() => img.Source = bmp);
        });
        return btn;
    }

    private void OnBubbleClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b || b.IsDivider) return;
        if (b.VoicePlaying)
        {
            StopVoice();
            return;
        }
        if (b.Voice.Length > 0)
        {
            PlayVoice(b, b.Voice);
            return;
        }
        if (b.VoiceVisibility == Visibility.Visible && b.MediaId.Length > 0)
        {
            _ = PlayMediaVoiceAsync(b, b.MediaId);
            return;
        }
        if (b.Pic is not null)
        {
            ViewerImage.Source = b.Pic;
            ImageViewer.Visibility = Visibility.Visible;
        }
    }

    private void OnBubbleRightDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is Bubble b && b.IsDivider) e.Handled = true;
    }

    // ---- 引用（v1.91.78）----

    private void ShowPendingQuote()
    {
        if (_pendingQuote is null)
        {
            QuoteBarText.Text = "";
            QuoteBar.Visibility = Visibility.Collapsed;
            return;
        }
        var name = _pendingQuote.Who == "bot" ? _botName : "你";
        QuoteBarText.Text = $"引用 {name}：{_pendingQuote.Text}";
        QuoteBar.Visibility = Visibility.Visible;
    }

    private void ClearPendingQuote()
    {
        if (_pendingQuote is null) return;
        _pendingQuote = null;
        ShowPendingQuote();
    }

    private void OnCancelQuote(object sender, RoutedEventArgs e) => ClearPendingQuote();

    // 右键菜单「引用这条」：DataContext 是这一行的 Bubble
    private void OnQuoteMessage(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b || b.IsDivider) return;
        if (b.Id.Length == 0 || !_msgs.TryGetValue(b.Id, out var m)) return;
        _pendingQuote = new QuoteRef(
            m.Id,
            m.Who == "bot" ? "bot" : "user",
            QuoteSummary(m),
            m.T,
            m.Kind.Length > 0 ? m.Kind : "text");
        ShowPendingQuote();
        InputBox.Focus();
    }

    // 点气泡里的引用块：跳到被引用的那条
    private void OnQuoteBubbleClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // 阻止父级气泡点击触发播放语音/打开大图
        if ((sender as FrameworkElement)?.DataContext is not Bubble b) return;
        if (b.QuoteId.Length == 0) return;
        _ = FocusQuotedAsync(b.QuoteId);
    }

    // 摘要规则与 web/app.js、服务端 src/chat/quote.js 一致
    private static string QuoteSummary(Msg m)
    {
        var text = m.Kind switch
        {
            "voice" => m.Heard.Trim().Length > 0
                ? "[语音] " + m.Heard.Trim()
                : (m.Text.Trim().Length > 0 ? m.Text : "[语音]"),
            "image" => "[图片]",
            "sticker" => "[表情" + (m.Name.Trim().Length > 0 ? " " + m.Name.Trim() : "") + "]",
            "file" => ("[文件] " + m.FileName).Trim(),
            _ => m.Text,
        };
        text = text.Trim();
        if (text.Length == 0) text = "[消息]";
        return text.Length > 300 ? text[..300] : text;
    }

    private async Task FocusQuotedAsync(string id)
    {
        var key = id.Trim();
        if (key.Length == 0) return;
        // 搜索过滤时目标可能没进列表，先退出搜索再找
        if (_search.Length > 0) CloseSearch();

        var row = FindRowById(key);
        if (row is null)
        {
            var api = _api;
            if (api is null)
            {
                Toast("那条消息不在当前加载的记录里");
                return;
            }
            var loc = await api.Locate(key);
            if (loc.Message is null)
            {
                // 旧服务端不认识 locate：按「不在当前加载的记录里」处理
                Toast(loc.Unsupported
                    ? "那条消息不在当前加载的记录里"
                    : (loc.Reason.Length > 0 ? loc.Reason : "那条消息已经找不到了"));
                return;
            }
            var fullId = loc.Message.Id;
            var targetT = loc.Message.T;
            var guard = 0;
            while (FindRowById(fullId) is null && _hasMore && guard++ < 200)
            {
                var before = OldestLoadedT();
                // 目标比当前最老还新却找不到：多半被过期清理了，不再翻页
                if (targetT > 0 && before > 0 && targetT > before) break;
                await LoadOlderAsync();
                if (OldestLoadedT() >= before) break; // 翻页无进展
            }
            row = FindRowById(fullId);
        }

        if (row is null)
        {
            Toast("那条消息不在当前加载的记录里");
            return;
        }
        ScrollToRow(row);
    }

    private Bubble? FindRowById(string id) =>
        _items.FirstOrDefault(b => !b.IsDivider && b.Id == id);

    private long OldestLoadedT() => _msgs.Count == 0 ? 0 : _msgs.Values.Min(m => m.T);

    private void ScrollToRow(Bubble b)
    {
        try
        {
            if (MsgList.ItemContainerGenerator.ContainerFromItem(b) is not FrameworkElement container) return;
            container.UpdateLayout();
            var pos = container.TransformToAncestor(Scroll).Transform(new Point(0, 0));
            var target = Scroll.VerticalOffset + pos.Y - (Scroll.ViewportHeight - container.ActualHeight) / 2;
            Scroll.ScrollToVerticalOffset(Math.Max(0, target));
            b.Flash();
        }
        catch { }
    }

    private async Task PlayMediaVoiceAsync(Bubble b, string mediaId)
    {
        var api = _api;
        if (api is null) return;
        var idle = b.VoiceLen;
        if (MediaCache.Cached(mediaId) is null) b.VoiceLen = "下载中…";
        try
        {
            var path = await MediaCache.FetchAsync(api, mediaId);
            if (path is null)
            {
                b.VoiceLen = idle;
                StateText.Text = "语音已过期";
                Toast("语音已过期");
                return;
            }
            PlayVoiceFile(b, path, deleteOnEnd: false);
        }
        catch
        {
            b.VoiceLen = idle;
            StateText.Text = "语音已过期";
            Toast("语音已过期");
        }
    }

    private void PlayVoice(Bubble bubble, string b64)
    {
        try
        {
            var bytes = Convert.FromBase64String(b64);
            var file = Path.Combine(Path.GetTempPath(), $"aurachat-voice-{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(file, bytes);
            PlayVoiceFile(bubble, file, deleteOnEnd: true);
        }
        catch
        {
            StateText.Text = "无法播放这条语音";
        }
    }

    private void PlayVoiceFile(Bubble bubble, string path, bool deleteOnEnd)
    {
        try
        {
            StopVoice(deleteOnEnd ? path : null);
            var p = new MediaPlayer();
            p.Open(new Uri(path));
            p.MediaEnded += (_, _) => Dispatcher.Invoke(() => StopVoice(deleteOnEnd ? path : null));
            p.Play();
            _voicePlayer = p;
            _voiceBubble = bubble;
            bubble.VoicePlaying = true;
            bubble.VoiceProgress = 0;
            _voiceTimer.Start();
        }
        catch
        {
            StopVoice();
            StateText.Text = "无法播放这条语音";
        }
    }

    private void OnVoiceTick(object? sender, EventArgs e)
    {
        if (_voicePlayer is null || _voiceBubble is null)
        {
            StopVoice();
            return;
        }
        var b = _voiceBubble;
        var pos = _voicePlayer.Position.TotalSeconds;
        var total = _voicePlayer.NaturalDuration.HasTimeSpan ? _voicePlayer.NaturalDuration.TimeSpan.TotalSeconds : 0;
        var shown = total > 0 ? total : b.VoiceTotalSec;
        b.VoiceProgress = total > 0 ? Math.Clamp(pos / total, 0, 1) : 0;
        b.VoiceLen = shown > 0
            ? $"{(int)pos}″ / {(int)Math.Round(shown)}″"
            : $"{(int)pos}″";
    }

    private void StopVoice(string? deletePath = null)
    {
        _voiceTimer.Stop();
        var p = _voicePlayer;
        _voicePlayer = null;
        if (p is not null)
        {
            try
            {
                p.Stop();
                p.Close();
            }
            catch { }
        }
        if (deletePath is not null)
        {
            try { if (File.Exists(deletePath)) File.Delete(deletePath); } catch { }
        }
        var b = _voiceBubble;
        _voiceBubble = null;
        if (b is null) return;
        b.VoicePlaying = false;
        b.VoiceProgress = 0;
        if (b.VoiceLenIdle.Length > 0) b.VoiceLen = b.VoiceLenIdle;
    }

    // 剪贴板写入：DWM/远程桌面/输入法等常会短暂持有剪贴板，WPF 的 Clipboard.SetText
    // 立刻开剪贴板且只试一次，右键菜单失焦时极易误报「剪贴板被占用」。
    // 退到 STA 线程 + 短重试（对齐 WinForms.Clipboard 的 STA 要求），仍失败才报「暂不可用」。
    internal static bool TrySetClipboard(string text)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                var thread = new Thread(() => WinForms.Clipboard.SetText(text));
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join(2000);
                if (!thread.IsAlive) return true;
            }
            catch { }
            Thread.Sleep(60);
        }
        return false;
    }

    private void OnCopyText(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b) return;
        if (b.Text.Length == 0) return;
        var ok = TrySetClipboard(b.Text);
        Toast(ok ? "已复制" : "复制失败：剪贴板暂不可用，请稍后再试");
    }

    private async void OnSaveImage(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b) return;
        var api = _api;
        byte[]? bytes = null;
        var ext = ".png";
        try
        {
            _msgs.TryGetValue(b.Id, out var m);
            if (b.MediaId.Length > 0 && api is not null)
            {
                bytes = await api.MediaBytes(b.MediaId);
                if (m is not null && m.MediaMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    ext = ExtOfMime(m.MediaMime);
            }
            else if (m is not null && m.Kind == "sticker" && m.Sticker.Length > 0 && api is not null)
            {
                bytes = await api.FetchBytes(api.StickerUrl(m.Sticker));
            }
            else if (m is not null && m.Image.Length > 0)
            {
                bytes = Convert.FromBase64String(m.Image);
                if (m.ImageMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    ext = ExtOfMime(m.ImageMime);
            }

            if (bytes is null || bytes.Length == 0)
            {
                Toast("图片已过期");
                return;
            }
            var file = Path.Combine(PicturesDir(), $"aurachat-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
            await File.WriteAllBytesAsync(file, bytes);
            Toast("已保存到「图片\\AuraLife」");
            MessageBox.Show(this, "图片已保存到：\n" + file, "保存图片", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Toast("保存失败：" + ex.Message);
        }
    }

    private async void OnSaveVoice(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Bubble b) return;
        var api = _api;
        byte[]? bytes = null;
        var ext = ".wav";
        try
        {
            _msgs.TryGetValue(b.Id, out var m);
            if (b.MediaId.Length > 0 && api is not null)
            {
                bytes = await api.MediaBytes(b.MediaId);
                if (m is not null && m.MediaMime.Length > 0) ext = ExtOfAudioMime(m.MediaMime);
            }
            else if (m is not null && m.Voice.Length > 0)
            {
                bytes = Convert.FromBase64String(m.Voice);
            }
            if (bytes is null || bytes.Length == 0)
            {
                Toast("语音已过期");
                return;
            }
            var file = Path.Combine(PicturesDir(), $"aurachat-voice-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
            await File.WriteAllBytesAsync(file, bytes);
            Toast("已保存到「图片\\AuraLife」");
            MessageBox.Show(this, "语音已保存到：\n" + file, "保存语音", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Toast("保存失败：" + ex.Message);
        }
    }

    private static string PicturesDir()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AuraLife");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string ExtOfMime(string mime) => mime.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        _ => ".png",
    };

    private static string ExtOfAudioMime(string mime) => mime.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/ogg" => ".ogg",
        "audio/webm" => ".webm",
        "audio/mp4" => ".m4a",
        _ => ".wav",
    };

    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.D && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OpenDebugConsole();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (ImageViewer.Visibility == Visibility.Visible)
            {
                ImageViewer.Visibility = Visibility.Collapsed;
                ViewerImage.Source = null;
                e.Handled = true;
                return;
            }
            if (SearchBar.Visibility == Visibility.Visible)
            {
                CloseSearch();
                e.Handled = true;
                return;
            }
            if (StickerBar.Visibility == Visibility.Visible)
            {
                StickerBar.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSearch();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnOpenSettings(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnCloseViewer(object sender, MouseButtonEventArgs e)
    {
        ImageViewer.Visibility = Visibility.Collapsed;
        ViewerImage.Source = null;
    }

    private void Toast(string text)
    {
        ToastText.Text = text;
        ToastBox.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

    // 标题栏随主题，否则深色主题顶白边
    private void ApplyTitleBar()
    {
        try
        {
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            var dark = Theme.IsDark ? 1 : 0;
            DwmSetWindowAttribute(h, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(h, 19, ref dark, sizeof(int)); // 老版本 Windows 的同一个参数
        }
        catch { }
    }

    private void OnThemeChanged()
    {
        ApplyBackdrop();
        RebuildRows(keepOffset: true);
    }

    private void ApplyBackdrop()
    {
        ApplyTitleBar();
        Theme.PaintBackdrop(BackdropLayer, BackdropUnder, BackdropImage, BackdropTint, _wallpaper);
        ChatPanel.Background = Theme.IsGlass ? Brushes.Transparent : Theme.Brush("Bg");
    }

    private void InitTray()
    {
        try
        {
            var ico = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            _tray = new WinForms.NotifyIcon
            {
                Icon = ico,
                Visible = true,
                Text = "AuraLife",
            };
            _tray.DoubleClick += (_, _) => ShowWindow();
            _tray.BalloonTipClicked += (_, _) => ShowWindow();
            _tray.ContextMenuStrip = new WinForms.ContextMenuStrip();
            _tray.ContextMenuStrip.Items.Add("显示 AuraLife", null, (_, _) => ShowWindow());
            _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => ExitApp());
        }
        catch
        {
            _tray = null;
        }
    }

    private void ShowWindow()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        // Activate() 会被前台锁挡掉，走 Win32 还原+置前
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindowAsync(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        Activate();
    }

    private void ExitApp()
    {
        _closed = true;
        Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        Hide();
        try { _tray?.ShowBalloonTip(2000, _botName, "窗口已收进托盘，右键托盘图标可退出。", WinForms.ToolTipIcon.Info); } catch { }
    }

    private void Notify(Msg m)
    {
        // 气泡通知去抖：Windows 排队逐条放，太密会积压
        var now = DateTime.UtcNow;
        if (now - _lastTipAt < TipGap) return;
        _lastTipAt = now;
        var body = m.Kind switch
        {
            "image" => "[图片]",
            "sticker" => "[表情]",
            "voice" => m.Dur > 0 ? $"[语音 {m.Dur}s]" : "[语音]",
            "file" => m.FileName.Length > 0 ? $"[文件] {m.FileName}" : "[文件]",
            _ => m.Text,
        };
        if (body.Length > 120) body = body[..120] + "…";
        try
        {
            _tray ??= CreateTray();
            _tray?.ShowBalloonTip(4000, _unread > 0 ? $"{_botName} ({_unread})" : _botName, body, WinForms.ToolTipIcon.None);
        }
        catch { }
    }

    private WinForms.NotifyIcon? CreateTray()
    {
        try
        {
            var tray = new WinForms.NotifyIcon
            {
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                Visible = true,
                Text = "AuraLife",
            };
            tray.DoubleClick += (_, _) => ShowWindow();
            tray.BalloonTipClicked += (_, _) => ShowWindow();
            return tray;
        }
        catch { return null; }
    }

    private void OnNavChat(object sender, RoutedEventArgs e) { }

    private void OnNavSpace(object sender, RoutedEventArgs e) => OpenSection("空间");

    private void OnNavMood(object sender, RoutedEventArgs e) => OpenSection("生命");

    private void OnNavMemory(object sender, RoutedEventArgs e) => OpenSection("记忆");

    private void OnNavLogs(object sender, RoutedEventArgs e) => OpenSection("日志");

    private void OnNavDebug(object sender, RoutedEventArgs e) => OpenDebugConsole();

    private void OnNavSettings(object sender, RoutedEventArgs e) => OnOpenSettings(sender, e);

    // 5 击提示、第 6 击开/关调试台（对齐 web：2.5s 内连点，5 击提示，6 击生效）
    private void OnAvatarClick(object sender, MouseButtonEventArgs e)
    {
        if (_api is null) return;
        _avatarTaps++;
        _avatarTapTimer.Stop();
        _avatarTapTimer.Start();
        if (_avatarTaps < 5) return;
        if (_avatarTaps == 5)
        {
            if (!_isOwner)
            {
                _avatarTaps = 0;
                Toast("只有主人能这么做。");
                return;
            }
            Toast(DebugGate.Enabled ? "再点一下头像，确认关闭调试台" : "再点一下头像，确认打开调试台");
            return;
        }
        _avatarTaps = 0;
        _avatarTapTimer.Stop();
        if (DebugGate.Enabled)
        {
            DebugGate.Enabled = false;
            UpdateDebugNav();
            _debugWindow?.Close();
            Toast("调试台已关闭");
            return;
        }
        DebugGate.Enabled = true;
        UpdateDebugNav();
        Toast("调试台已开启（左侧栏出现「调试」）");
        // web 第 6 击会自动切到调试视图；Win 端对应打开独立调试台窗口
        Dispatcher.BeginInvoke(new Action(() => OpenDebugConsole()), DispatcherPriority.Background);
    }

    private void SetOwnerNav(bool owner)
    {
        _isOwner = owner;
        var v = owner ? Visibility.Visible : Visibility.Collapsed;
        NavMemoryBtn.Visibility = v;
        NavLogsBtn.Visibility = v;
        UpdateDebugNav();
    }

    // 调试入口：主人 + 调试开关（debug.flag）都满足时，顶栏才出现「调试」
    private void UpdateDebugNav()
    {
        NavDebugBtn.Visibility = _isOwner && DebugGate.Enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenDebugConsole()
    {
        if (_closed) return;
        if (_api is null)
        {
            Toast("未连接服务器");
            return;
        }
        if (!_isOwner)
        {
            Toast("只有主人能这么做。");
            return;
        }
        // Ctrl+Shift+D 直接进入时把开关一并打开，出口仍走头像 6 击
        if (!DebugGate.Enabled)
        {
            DebugGate.Enabled = true;
            UpdateDebugNav();
        }
        if (_debugWindow is { IsVisible: true })
        {
            _debugWindow.Activate();
            return;
        }
        var w = new DebugWindow(_api) { Owner = this };
        w.Closed += (_, _) => _debugWindow = null;
        _debugWindow = w;
        w.Show();
    }

    private void OpenSection(string section)
    {
        if (_closed) return;
        if (_api is null)
        {
            Toast("未连接服务器");
            return;
        }
        var w = new SettingsWindow(_api, _api.Base, section, standalone: true) { Owner = this };
        _sectionWindow = w;
        w.ShowDialog();
        _sectionWindow = null;
        if (w.LoggedOut)
        {
            DoLogout();
            return;
        }
        applyAfterSettings();
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_api is null)
        {
            Toast("未连接服务器，无法修改设置");
            return;
        }
        var w = new SettingsWindow(_api, _api.Base) { Owner = this };
        w.ShowDialog();
        if (w.LoggedOut)
        {
            DoLogout();
            return;
        }
        applyAfterSettings();
    }

    private void applyAfterSettings()
    {
        _ = LoadStateAsync();
        _ = LoadAvatarAsync();
        _ = LoadWallpaperAsync();
        ApplyBackdrop();
    }

    private void OnLogout(object sender, RoutedEventArgs e) => DoLogout();

    private void DoLogout()
    {
        if (_loggingOut) return;
        _loggingOut = true;
        var oldApi = _api;
        _api = null;
        try { _streamCts?.Cancel(); } catch { }
        try { _streamCts?.Dispose(); } catch { }
        _streamCts = null;
        // 本地优先：清完本地状态马上回登录页；通知服务端注销放后台尽力而为，断网也不阻塞（最多等 4 秒）。
        if (oldApi is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await oldApi.Logout(TimeSpan.FromSeconds(4)); } catch { }
                finally { try { oldApi.Dispose(); } catch { } }
            });
        }
        try { _debugWindow?.Close(); } catch { }
        _debugWindow = null;
        _isOwner = false;
        UpdateDebugNav();
        _msgs.Clear();
        _pendingRows.Clear();
        _items.Clear();
        _pendingQuote = null;
        ShowPendingQuote();
        _lastDayKey = "";
        _hasMore = false;
        _loadingOlder = false;
        _unread = 0;
        _wallpaper = null;
        _search = "";
        _stateLoading = false;
        _stateTimer.Stop();
        _botName = "AuraLife";
        SearchBar.Visibility = Visibility.Collapsed;
        AvatarImage.Source = null;
        AvatarBox.Visibility = Visibility.Collapsed;
        ApplyBackdrop();
        UpdateUnread();
        UpdateOlder();
        Save("");
        ChatPanel.Visibility = Visibility.Collapsed;
        ConnectPanel.Visibility = Visibility.Visible;
        PassBox.Clear();
        ConnectMsg.Text = "";
        StateText.Text = "连接中…";
        TitleText.Text = _botName;
        try { if (File.Exists(DraftPath)) File.Delete(DraftPath); } catch { }
        _loggingOut = false;
    }
}
