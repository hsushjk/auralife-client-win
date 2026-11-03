using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AuraLife.Windows;

public partial class SettingsWindow
{
    private static readonly (string Value, string Label)[] EdgeVoices =
    {
        ("zh-CN-XiaoxiaoNeural", "晓晓 · 温暖女声"),
        ("zh-CN-XiaoyiNeural", "晓伊 · 活泼女声"),
        ("zh-CN-XiaochenNeural", "晓辰 · 清亮女声"),
        ("zh-CN-XiaohanNeural", "晓涵 · 知性女声"),
        ("zh-CN-XiaomengNeural", "晓梦 · 少女"),
        ("zh-CN-XiaomoNeural", "晓墨 · 低柔女声"),
        ("zh-CN-YunxiNeural", "云希 · 少年"),
        ("zh-CN-YunjianNeural", "云健 · 浑厚男声"),
        ("zh-CN-YunxiaNeural", "云夏 · 少年"),
        ("zh-CN-YunyangNeural", "云扬 · 播报男声"),
        ("zh-CN-liaoning-XiaobeiNeural", "晓北 · 东北女声"),
        ("zh-CN-shaanxi-XiaoniNeural", "晓妮 · 陕西女声"),
        ("zh-HK-HiuMaanNeural", "曉曼 · 粤语女声"),
        ("zh-HK-WanLungNeural", "雲龍 · 粤语男声"),
        ("zh-TW-HsiaoChenNeural", "曉臻 · 台湾女声"),
        ("zh-TW-YunJheNeural", "雲哲 · 台湾男声"),
    };

    private async Task BuildVoiceAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var v = Sub(cfg, "voice");

        // 四档：关/edgetts/win 语音/自定义
        var mainVal = !B(v["enabled"], false) ? "off"
            : S(v["provider"], "edge") is "windows" ? "windows"
            : S(v["provider"], "edge") is "edge" ? "edge"
            : "custom";
        var main = Sel(new[] { "关", "edgetts", "win 语音", "自定义接口" },
            new[] { "off", "edge", "windows", "custom" }, mainVal);

        var edgeStatus = Text("正在看 edge-tts 装没装…", dim: true, size: 11);
        var edgeInstall = Btn("装好 edge-tts", async () =>
        {
            var r = await _api.PostSlow("api/voice/edge", new JsonObject());
            if (Ok(r)) Say("装好了");
            else Bad(Reason(r, "没装上"));
            await BuildVoiceAsync();
        });
        var edgeVoiceLabels = EdgeVoices.Select(e => e.Label).ToList();
        var edgeVoiceValues = EdgeVoices.Select(e => e.Value).ToList();
        var edgeVoice = Sel(edgeVoiceLabels, edgeVoiceValues, S(v["voice"], "zh-CN-XiaoxiaoNeural"));
        var edgePanel = new StackPanel();
        edgePanel.Children.Add(Field("edge-tts 状态", edgeStatus));
        edgePanel.Children.Add(Field("音色", edgeVoice));
        edgePanel.Children.Add(Wrap(edgeInstall));

        var windowsVoice = Input(S(v["voice"], "Microsoft Huihui Desktop"), 260);
        var windowsPanel = new StackPanel();
        windowsPanel.Children.Add(Field("音色", windowsVoice, "Windows 语音里的音色名，例如 Microsoft Huihui Desktop"));

        var rate = Sel(new[] { "很慢", "慢", "正常", "快", "很快" },
            new[] { "-30%", "-15%", "+0%", "+15%", "+30%" }, S(v["rate"], "+0%"));
        var ratePanel = new StackPanel();
        ratePanel.Children.Add(Field("语速", rate));

        var customPanel = new StackPanel();
        customPanel.Children.Add(Text(
            "语音走插件数据目录 local\\tts.mjs 自定义脚本，按 Interface.md 自己配——改完保存即生效。", dim: true, size: 11));

        var previewBox = Input("晚安啦，今天也辛苦了，明天见～", 460);
        _ttsText = previewBox;

        var panelHost = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        panelHost.Children.Add(edgePanel);
        panelHost.Children.Add(windowsPanel);
        panelHost.Children.Add(ratePanel);
        panelHost.Children.Add(customPanel);

        void ApplyMain()
        {
            var p = SelValue(main);
            edgePanel.Visibility = p == "edge" ? Visibility.Visible : Visibility.Collapsed;
            windowsPanel.Visibility = p == "windows" ? Visibility.Visible : Visibility.Collapsed;
            ratePanel.Visibility = p is "edge" or "windows" ? Visibility.Visible : Visibility.Collapsed;
            customPanel.Visibility = p == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
        main.SelectionChanged += (_, _) => ApplyMain();
        ApplyMain();

        try
        {
            var er = await _api.Get("api/voice/edge");
            var installed = B(er["installed"]);
            var dir = S(er["dir"]);
            edgeStatus.Text = installed
                ? "已经装好了" + (dir.Length > 0 ? "（" + dir + "）" : "")
                : "还没装；点了下面的按钮会自动下载，装一次就行";
            edgeInstall.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        }
        catch
        {
            edgeStatus.Text = "查不到 edge-tts 的状态（要主人登录）";
        }

        AddCard("语音",
            Field("用哪个引擎", main, "关=不发语音条；自定义=local\\tts.mjs，按 Interface.md 配"),
            panelHost,
            Text("先保存设置再试听；试听不影响真正发消息的开关。", dim: true, size: 11),
            Field("试听内容", previewBox),
            Wrap(Btn("生成", async () =>
            {
                await PreviewTtsAsync();
                await Task.CompletedTask;
            }, "primary")),
            Btn("保存", async () =>
            {
                var chosen = SelValue(main);
                var voicePatch = new JsonObject
                {
                    ["enabled"] = chosen != "off",
                    ["provider"] = chosen switch { "windows" => "windows", "custom" => "custom", _ => "edge" },
                    ["voice"] = chosen == "windows" ? windowsVoice.Text.Trim() : SelValue(edgeVoice),
                    ["rate"] = SelValue(rate),
                };
                var patch = new JsonObject
                {
                    ["voice"] = voicePatch,
                    ["local"] = new JsonObject { ["tts"] = chosen == "custom" },
                };
                if (await PatchConfigAsync(patch)) await BuildVoiceAsync();
            }, "primary"));
    }

    private async Task PreviewTtsAsync()
    {
        var text = _ttsText?.Text.Trim() ?? "";
        if (text.Length == 0) { Bad("先写一句要念的话。"); return; }
        try
        {
            var r = await _api.PostSlow("api/voice/test", new JsonObject { ["text"] = text });
            if (!Ok(r)) { Bad(Reason(r, "没生成出来")); return; }
            var b64 = S(r["data"]);
            if (b64.Length == 0) { Bad("没生成出来"); return; }
            var bytes = Convert.FromBase64String(b64);
            var mime = S(r["mime"], "audio/mpeg");
            _ttsMime = mime;
            var path = WriteTts(bytes, mime);
            _ttsPlayer ??= new MediaPlayer();
            _ttsPlayer.Open(new Uri(path));
            _ttsPlayer.Play();
            Say("引擎：" + S(r["engine"], "未知"));
        }
        catch (Exception ex)
        {
            Bad("试听失败了：" + ex.Message);
        }
    }

    // MediaPlayer 只认文件，试听结果先落临时文件。
    private static string WriteTts(byte[] bytes, string mime)
    {
        var ext = mime.Contains("wav") ? ".wav" : mime.Contains("ogg") ? ".ogg" : ".mp3";
        var path = Path.Combine(Path.GetTempPath(), "aurachat-tts" + ext);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private async Task BuildListenAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var v = Sub(cfg, "voice");

        var mainVal = S(v["asr"], "off") is "custom" ? "custom"
            : S(v["asr"], "off") is "dsh" ? "dsh" : "off";
        var main = Sel(new[] { "关", "dsh 自带", "自定义接口" }, new[] { "off", "dsh", "custom" }, mainVal);

        var lang = Input(S(v["asrLanguage"], "zh"), 140);

        var status = Text("正在看识别服务…", dim: true, size: 11);
        try
        {
            var st = await _api.State();
            var asr = Obj(st["asr"]);
            if (asr is null) status.Text = "查不到识别服务的状态。";
            else
            {
                var host = S(asr["host"]);
                var providers = Arr(asr["providers"]);
                if (host.Length == 0)
                    status.Text = "宿主没有提供语音识别（网页版没有；桌面版要启用语音输入）。";
                else if (providers is not null && providers.Count > 0)
                    status.Text = "可用：" + string.Join("、", providers.Select(p => S(p)));
                else
                    status.Text = "宿主有服务，但识别器还没注册（模型可能没下载完）。";
            }
        }
        catch { status.Text = "查不到（要主人登录）。"; }

        var customHint = Text("识别走插件数据目录 local\\asr.mjs 自定义脚本，按 Interface.md 自己配——改完保存即生效。", dim: true, size: 11);
        var dshPanel = new StackPanel();
        dshPanel.Children.Add(Field("识别服务", status));
        dshPanel.Children.Add(Field("识别语言", lang, "zh / en，留空自动"));

        void ApplyMain()
        {
            var p = SelValue(main);
            dshPanel.Visibility = p == "dsh" ? Visibility.Visible : Visibility.Collapsed;
            customHint.Visibility = p == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
        main.SelectionChanged += (_, _) => ApplyMain();
        ApplyMain();

        AddCard("听语音",
            Field("用哪个识别", main, "关=不转文字；自定义=local\\asr.mjs，按 Interface.md 配"),
            dshPanel,
            customHint,
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["voice"] = new JsonObject
                    {
                        ["asr"] = SelValue(main),
                        ["asrLanguage"] = lang.Text.Trim(),
                    },
                    ["local"] = new JsonObject { ["asr"] = SelValue(main) == "custom" },
                };
                if (await PatchConfigAsync(patch)) await BuildListenAsync();
            }, "primary"));
    }

    private async Task BuildImageGenAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var g = Sub(cfg, "imageGen");

        var mainVal = !B(g["enabled"], false) ? "off" : S(g["provider"], "code") is "code" ? "code" : "custom";
        var main = Sel(new[] { "关", "代码画", "自定义接口" }, new[] { "off", "code", "custom" }, mainVal);

        var codeHint = Text("代码画：Ta 会直接写一段绘图代码把图画出来，不用连接任何服务。", dim: true, size: 11);
        var customHint = Text("生图走插件数据目录 local\\image.mjs 自定义脚本，按 Interface.md 自己配——改完保存即生效。", dim: true, size: 11);

        void ApplyMain()
        {
            var p = SelValue(main);
            codeHint.Visibility = p == "code" ? Visibility.Visible : Visibility.Collapsed;
            customHint.Visibility = p == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }
        main.SelectionChanged += (_, _) => ApplyMain();
        ApplyMain();

        AddCard("生图",
            Field("用哪个方式", main, "关=不画；自定义=local\\image.mjs，按 Interface.md 配"),
            codeHint,
            customHint,
            Btn("保存", async () =>
            {
                var chosen = SelValue(main);
                var patch = new JsonObject
                {
                    ["imageGen"] = new JsonObject
                    {
                        ["enabled"] = chosen != "off",
                        ["provider"] = chosen == "custom" ? "custom" : "code",
                    },
                    ["local"] = new JsonObject { ["image"] = chosen == "custom" },
                };
                if (await PatchConfigAsync(patch)) await BuildImageGenAsync();
            }, "primary"));
    }

    private async Task BuildStickerAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var s = Sub(cfg, "stickers");

        var steal = Chk("偷表情", B(s["steal"], true));

        var upload = Btn("上传表情", async () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "图片|*.png;*.jpg;*.jpeg;*.gif;*.webp",
                Multiselect = true,
                Title = "选几张表情",
            };
            if (dlg.ShowDialog() != true) return;
            var okCount = 0;
            foreach (var f in dlg.FileNames)
            {
                try
                {
                    var (b64, mime) = await Task.Run(() => ImageUtil.Prepare(f, 600));
                    var r = await _api.Post("api/stickers/upload", new JsonObject
                    {
                        ["data"] = b64,
                        ["mime"] = mime,
                        ["from"] = "panel",
                    });
                    if (Ok(r)) okCount++;
                }
                catch { }
            }
            Say(okCount > 0 ? $"传上去 {okCount} 张" : "都没传上去");
            await BuildStickerAsync();
        }, "primary");

        AddCard("表情库",
            Switched(steal, "Ta 收到你发的图 / 表情，会自己挑着收进库。"),
            Wrap(upload),
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["stickers"] = new JsonObject
                    {
                        ["steal"] = steal.IsChecked == true,
                    },
                };
                if (await PatchConfigAsync(patch)) await BuildStickerAsync();
            }, "primary"));

        var stickers = new List<(string Md5, string Name)>();
        try
        {
            var r = await _api.Get("api/stickers");
            foreach (var it in Arr(r["items"]) ?? Arr(r["stickers"]) ?? new JsonArray())
            {
                if (Obj(it) is not { } o) continue;
                var md5 = S(o["md5"], S(o["hash"]));
                if (md5.Length == 0) continue;
                stickers.Add((md5, S(o["name"])));
            }
        }
        catch { }

        var grid = new WrapPanel();
        foreach (var (md5, stickerName) in stickers)
        {
            var img = new Image
            {
                Width = 84,
                Height = 84,
                Stretch = Stretch.UniformToFill,
            };
            try
            {
                var bytes = await _api.FetchBytes(_api.StickerUrl(md5));
                img.Source = bytes is null ? null : ImageUtil.ToImage(bytes);
            }
            catch { }
            var name = Input(stickerName, 96);
            name.Margin = new Thickness(0, 4, 0, 4);
            var saved = new TextBlock { FontSize = 10, Foreground = Theme.Brush("Dim") };
            var tile = new StackPanel
            {
                Width = 128,
                Margin = new Thickness(0, 0, 10, 10),
            };
            tile.Children.Add(new Border
            {
                Child = img,
                CornerRadius = new CornerRadius(8),
                Background = Theme.Brush("Bg"),
                ClipToBounds = true,
                Height = 84,
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 84,
            });
            tile.Children.Add(name);
            var renameBtn = IconBtn("\uE70F", "改名", action: async () =>
            {
                var r = await _api.Patch("api/stickers/" + md5, new JsonObject { ["name"] = name.Text.Trim() });
                if (Ok(r)) saved.Text = "存了";
                else saved.Text = Reason(r, "没存上");
            });
            var delBtn = IconBtn("\uE74D", "删除", danger: true, action: async () =>
            {
                var r = await _api.Delete("api/stickers/" + md5);
                if (Ok(r)) { Say("删掉了"); await BuildStickerAsync(); }
                else Bad(Reason(r, "没删掉"));
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(renameBtn);
            row.Children.Add(delBtn);
            tile.Children.Add(row);
            tile.Children.Add(saved);
            grid.Children.Add(tile);
        }

        AddCard("全部表情",
            Text(stickers.Count > 0 ? $"共 {stickers.Count} 张" : "还没有表情。", dim: stickers.Count == 0),
            grid);
    }

    private async Task BuildGuestAsync()
    {
        ResetBody();
        var user = Input("", 220);
        var nick = Input("", 220);
        var level = Sel(new[] { "只聊天、发日记（social）", "完全权限（full）" },
            new[] { "social", "full" }, "social");

        AddCard("创建客人",
            Text("给朋友开个号；密码只显示这一次。", dim: true),
            Row(Cell("用户名", user), Cell("昵称", nick)),
            Field("权限", level),
            Btn("创建", async () =>
            {
                var u = user.Text.Trim();
                if (u.Length == 0) { Bad("用户名不能空着。"); return; }
                var r = await _api.Post("api/guests", new JsonObject
                {
                    ["username"] = u,
                    ["displayName"] = nick.Text.Trim().Length > 0 ? nick.Text.Trim() : u,
                    ["level"] = SelValue(level),
                });
                if (!Ok(r)) { Bad(Reason(r, "没建成")); return; }
                var pw = S(r["password"]);
                MessageBox.Show(this,
                    $"账号建好了。\n\n用户名：{u}\n密码：{(pw.Length > 0 ? pw : "（服务端没返回）")}\n\n密码只显示这一次，请复制给朋友。",
                    "创建成功", MessageBoxButton.OK, MessageBoxImage.Information);
                user.Clear();
                nick.Clear();
                await BuildGuestAsync();
            }, "primary"));

        var listCard = new List<(string Subject, string Name, string Level)>();
        try
        {
            var r = await _api.Get("api/guests");
            foreach (var it in Arr(r["guests"]) ?? new JsonArray())
            {
                var o = Obj(it);
                if (o is null) continue;
                listCard.Add((S(o["subject"], S(o["username"])), S(o["name"], S(o["displayName"])), S(o["level"], "social")));
            }
        }
        catch { }

        var kids = new List<UIElement>();
        kids.Add(Text(listCard.Count > 0 ? $"共 {listCard.Count} 个客人" : "还没有客人。", dim: listCard.Count == 0));
        foreach (var g in listCard)
        {
            var nameText = Text(g.Name.Length > 0 ? g.Name : g.Subject, size: 13);
            var subText = Text("@" + g.Subject + " · " + g.Level, dim: true, size: 11);
            var lvl = Sel(new[] { "social", "full" }, new[] { "social", "full" }, g.Level);
            var change = Btn("改权限", async () =>
            {
                var r = await _api.Patch("api/guests/" + Uri.EscapeDataString(g.Subject),
                    new JsonObject { ["level"] = SelValue(lvl) });
                if (Ok(r)) Say("改好了");
                else Bad(Reason(r, "没改成"));
            });
            var reset = Btn("重置密码", async () =>
            {
                _guestPwSubject = _guestPwSubject == g.Subject ? "" : g.Subject;
                await BuildGuestAsync();
            });
            var del = IconBtn("\uE74D", "删除", danger: true, action: async () =>
            {
                if (MessageBox.Show(this, $"删掉客人「{g.Subject}」？", "删除客人",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                var r = await _api.Delete("api/guests/" + Uri.EscapeDataString(g.Subject));
                if (Ok(r)) { Say("删掉了"); await BuildGuestAsync(); }
                else Bad(Reason(r, "没删掉"));
            });

            var rowKids = new List<UIElement>
            {
                new StackPanel { Children = { nameText, subText }, MinWidth = 150 },
                lvl, change, reset, del,
            };
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 4),
            };
            foreach (var k in rowKids) row.Children.Add(k);
            kids.Add(row);

            if (_guestPwSubject == g.Subject)
            {
                var pw = Pw("新密码（至少 6 位）");
                pw.Width = 220;
                kids.Add(Row(pw, Btn("确定改", async () =>
                {
                    if (pw.Password.Length < 6) { Bad("新密码至少 6 位。"); return; }
                    var r = await _api.Patch("api/guests/" + Uri.EscapeDataString(g.Subject),
                        new JsonObject { ["password"] = pw.Password });
                    if (Ok(r))
                    {
                        Say("密码改好了");
                        _guestPwSubject = "";
                        await BuildGuestAsync();
                    }
                    else Bad(Reason(r, "密码没改成"));
                }, "primary"), IconBtn("\uE711", "取消", action: () =>
                {
                    _guestPwSubject = "";
                    return BuildGuestAsync();
                })));
            }
        }
        AddCard("客人名单", kids.ToArray());
    }
}
