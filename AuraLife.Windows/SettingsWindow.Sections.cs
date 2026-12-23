using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AuraLife.Windows;

public partial class SettingsWindow
{
    private async Task BuildDataAsync()
    {
        ResetBody();

        AddCard("备份",
            Wrap(Btn("备份全部数据", DoBackupAsync, "primary")),
            Text("包含：数据目录里的所有文件：记忆（含冷箱）、聊天记录、媒体、设置、人格、用户，不筛减", dim: true, size: 11),
            Text("恢复：停用插件（或退出 DSH），把压缩包里的 auralife-backup-…/ 覆盖到数据目录 auralife/，再启动", dim: true, size: 11));
        await Task.CompletedTask;
    }

    private async Task DoBackupAsync()
    {
        Say("正在打包…");
        var (bytes, name, reason) = await _api.BackupAsync();
        if (bytes is null)
        {
            Bad(reason.Length > 0 ? reason : "备份失败");
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存备份",
            Filter = "备份（zip）|*.zip",
            FileName = name.Length > 0 ? name : "auralife-backup.zip",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
        }
        catch (Exception ex)
        {
            Bad("备份文件写入失败：" + ex.Message);
            return;
        }
        Say("备份已保存：" + dlg.FileName);
    }

    private async Task BuildMasterAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var enabled = Chk("启用", B(cfg["enabled"], true));

        AddCard("总开关",
            Switched(enabled, "停用所有功能：不回消息、不主动搭话、不写动态、不自驱。"),
            Btn("保存", async () =>
            {
                var patch = new JsonObject { ["enabled"] = enabled.IsChecked == true };
                if (await PatchConfigAsync(patch)) await BuildMasterAsync();
            }, "primary"));
    }

    private async Task BuildAppearanceAsync()
    {
        ResetBody();
        var labels = new List<string> { "跟随系统", "浅色", "深色", "亚克力", "毛玻璃" };
        var values = new List<string> { "follow", "light", "dark", "acrylic", "frosted" };
        var cur = Theme.Mode switch
        {
            AppTheme.Light => "light",
            AppTheme.Dark => "dark",
            AppTheme.Acrylic => "acrylic",
            AppTheme.Frosted => "frosted",
            _ => "follow",
        };
        var themeSel = Sel(labels, values, cur);
        var fitSel = Sel(
            new List<string> { "铺满裁切", "完整显示", "柔焦铺底" },
            new List<string> { "crop", "fit", "soft" },
            Theme.Fit switch { BackdropFit.Fit => "fit", BackdropFit.Soft => "soft", _ => "crop" });

        var pick = Btn("选择背景图", async () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
                Title = "选择背景图",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                // 大图先压到长边 1600 再落盘：原样 Copy 会让每次切主题/启动解码都变慢（对齐安卓 prepareImage）
                var (b64, _) = await Task.Run(() => ImageUtil.Prepare(dlg.FileName));
                if (b64.Length == 0) { Bad("背景图读取失败"); return; }
                await File.WriteAllBytesAsync(WallpaperPath, Convert.FromBase64String(b64));
            }
            catch (Exception ex)
            {
                Bad("背景图保存失败：" + ex.Message);
                return;
            }
            Say("已更换背景图");
            await LoadWallpaperAsync();
        });
        var clear = Btn("清除背景图", async () =>
        {
            try { if (File.Exists(WallpaperPath)) File.Delete(WallpaperPath); } catch { }
            await LoadWallpaperAsync();
        }, "danger");

        // 网页端也是即点即换，无「应用」按钮
        themeSel.SelectionChanged += (_, _) =>
        {
            var want = SelValue(themeSel) switch
            {
                "light" => AppTheme.Light,
                "dark" => AppTheme.Dark,
                "acrylic" => AppTheme.Acrylic,
                "frosted" => AppTheme.Frosted,
                _ => AppTheme.Follow,
            };
            if (want == Theme.Mode) return;
            Theme.Set(want);
            Say("已切换主题");
        };

        var shade = SliderRow("遮罩深浅", 0, 100, 10, Theme.Shade, "%", out var shadeSlider, out _,
            "越大越遮、正文越清晰；背景图太花时调高");
        shadeSlider.ValueChanged += (_, _) =>
        {
            var v = (int)Math.Round(shadeSlider.Value);
            if (v == Theme.Shade) return;
            Theme.SetBackdrop(Theme.Fit, v);
            Say("已调整遮罩");
        };
        fitSel.SelectionChanged += (_, _) =>
        {
            var want = SelValue(fitSel) switch
            {
                "fit" => BackdropFit.Fit,
                "soft" => BackdropFit.Soft,
                _ => BackdropFit.Crop,
            };
            if (want == Theme.Fit) return;
            Theme.SetBackdrop(want, Theme.Shade);
            Say("已切换背景填充");
        };

        AddCard("外观",
            Field("主题", themeSel, "主题仅保存在本机，不与服务端同步，选择即生效"),
            Text("仅 亚克力 / 毛玻璃 支持背景图。", dim: true),
            Field("背景填充", fitSel, "完整显示会保留整张图，柔焦铺底更糊、更像毛玻璃"),
            shade,
            Wrap(pick, clear),
            Text("背景图与填充/遮罩仅保存在本机，不上传服务端；尺寸较大时切换会变慢；亚克力模糊程度更高，毛玻璃更淡。", dim: true, size: 11));
        await Task.CompletedTask;
    }

    private async Task BuildModelAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;

        var labels = new List<string> { "默认（跟随 DSH）" };
        var values = new List<string> { "" };
        try
        {
            var r = await _api.Get("api/models");
            foreach (var it in Arr(r["models"]) ?? new JsonArray())
            {
                var o = Obj(it);
                if (o is null) continue;
                var prov = S(o["provider"]);
                if (o["models"] is JsonArray ms)
                {
                    foreach (var mm in ms)
                    {
                        var name = S(mm);
                        if (name.Length == 0) continue;
                        labels.Add(prov.Length > 0 ? prov + " / " + name : name);
                        values.Add(prov.Length > 0 ? prov + "::" + name : name);
                    }
                }
                else
                {
                    var name = S(o["model"]);
                    if (name.Length == 0) continue;
                    labels.Add(prov.Length > 0 ? prov + " / " + name : name);
                    values.Add(prov.Length > 0 ? prov + "::" + name : name);
                }
            }
        }
        catch { }

        var m = Sub(cfg, "model");
        var modelSel = Sel(labels, values, S(m["model"]));
        // off/low/high/max/custom；custom 值存 reasoningEffort
        var effortSel = Sel(new[] { "关", "低", "高", "拉满", "自定义" },
            new[] { "off", "low", "high", "max", "custom" }, S(m["reasoningEffort"], "low"));
        var effortCustom = Input(S(m["reasoningEffortCustom"]), width: 520);

        AddCard("模型",
            Field("模型", modelSel, "不指定则使用 DSH 的默认模型"),
            Field("思考强度", effortSel, "越高思考越久，消耗 token 也越多"),
            Field("自定义强度（按平台文档填写）", effortCustom),
            Btn("保存", async () =>
            {
                var sel = SelValue(modelSel);
                var effort = SelValue(effortSel);
                if (effort == "custom") effort = effortCustom.Text.Trim().Length > 0 ? effortCustom.Text.Trim() : "low";
                var patch = new JsonObject
                {
                    ["model"] = new JsonObject
                    {
                        ["model"] = sel,
                        ["reasoningEffort"] = effort,
                    },
                };
                if (await PatchConfigAsync(patch)) await BuildModelAsync();
            }, "primary"));
    }

    private async Task BuildReplyAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var m = Sub(cfg, "merge");

        // 连发合并服务端恒开，此处仅保留两个等待时间
        var wait = Input(D(m["waitSec"], 2.5).ToString("0.#", CultureInfo.InvariantCulture), 120);
        var typing = Input(D(m["waitTypingSec"], 5).ToString("0.#", CultureInfo.InvariantCulture), 120);

        AddCard("回复节奏",
            Field("停顿几秒再回", wait, "你停下以后先等几秒，看你还发不发"),
            Field("最多等几秒", typing, "看到你正在输入就再等等，免得两条回复撞在一起"),
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["merge"] = new JsonObject
                    {
                        ["waitSec"] = DblOf(wait.Text, 2.5),
                        ["waitTypingSec"] = DblOf(typing.Text, 5),
                    },
                };
                if (await PatchConfigAsync(patch)) await BuildReplyAsync();
            }, "primary"));
    }

    private async Task BuildHistoryAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var h = Sub(cfg, "history");
        var c = Sub(cfg, "chat");
        var keep = Input(L(h["keepDays"], 30).ToString(), 110);
        var win = Input(L(c["contextWindow"], 0).ToString(), 110);

        AddCard("聊天记录",
            Field("聊天记录保留天数", keep, "只删除聊天原文，不影响记忆（记忆事实永久保留）"),
            Field("上下文窗口（tokens）", win, "0 = 自动读取 DSH 平台的实际窗口。填 1000000 相当于 1M，按 85% 预处理"),
            Text("聊完（空闲 2 分钟）后按每 100 条自动切分为一个文件，一个文件即界面的一页；翻到顶部可点「查看更早的记录」加载上一页。图片和语音单独存放，过期后服务器与本地缓存一起清理。", dim: true, size: 11),
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["history"] = new JsonObject { ["keepDays"] = Math.Max(1, IntOf(keep.Text, 30)) },
                    ["chat"] = new JsonObject { ["contextWindow"] = Math.Max(0, IntOf(win.Text, 0)) },
                };
                if (await PatchConfigAsync(patch)) await BuildHistoryAsync();
            }, "primary"));
    }

    private async Task BuildLogAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var l = Sub(cfg, "logs");
        var mb = Input(L(l["maxMB"], 2).ToString(), 110);

        AddCard("日志",
            Field("占用空间（MB）", mb, "日志仅存于内存，不落盘；超过该大小后丢弃最旧的"),
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["logs"] = new JsonObject { ["maxMB"] = Math.Clamp(IntOf(mb.Text, 2), 1, 64) },
                };
                if (await PatchConfigAsync(patch)) await BuildLogAsync();
            }, "primary"));
    }

    private async Task BuildWebAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var w = Sub(cfg, "web");
        var host = Input(S(w["host"], "127.0.0.1"), 220);
        var port = Input(L(w["port"], 1708).ToString(), 110);

        AddCard("网页入口",
            Field("监听端口", port),
            Field("监听地址", host, "127.0.0.1 仅本机可访问；0.0.0.0 局域网内可连接"),
            Btn("保存", async () =>
            {
                var p = IntOf(port.Text, 1708);
                if (p < 1 || p > 65535) { Bad("端口必须在 1 到 65535 之间。"); return; }
                var patch = new JsonObject
                {
                    ["web"] = new JsonObject { ["host"] = host.Text.Trim(), ["port"] = p },
                };
                if (await PatchConfigAsync(patch, "已保存（重启服务端后生效）")) await BuildWebAsync();
            }, "primary"));
    }

    // 云公告：拉取与去重都在服务端，这里只改设置 + 手动触发一次检查。
    private async Task BuildAnnouncementAsync()
    {
        ResetBody();
        var cfg = await LoadConfigAsync();
        if (cfg is null) return;
        var a = Sub(cfg, "announcement");
        var enabled = Chk("启用云公告", B(a["enabled"], true));
        var mirror = Input(S(a["mirror"], "https://ghp.kokona.org"), 320);

        AddCard("云公告",
            Switched(enabled, "关闭后插件不再请求任何公告源，三端也不弹窗。"),
            Field("镜像站", mirror, "GitHub 访问不便时的加速地址；留空 = 直连。保存后下一次拉取生效"),
            Text("公告由服务端统一拉取并按版本号去重：任一端看过一次，其它端就不再弹。", dim: true, size: 11),
            Btn("立即检查", async () =>
            {
                Say("正在检查…");
                var r = await _api.Post("api/announcement/check");
                if (!Ok(r)) { Bad(Reason(r, "检查失败")); return; }
                if (r["current"] is not JsonObject cur) { Say("没有公告"); return; }
                if (cur["announcement"] is not JsonObject ann)
                {
                    Say(cur["error"] is JsonValue ev && ev.TryGetValue<string>(out var err) && err.Length > 0
                        ? "拉取失败：" + err
                        : "没有公告");
                    return;
                }
                var ver = ann["version"]?.GetValue<int>() ?? 0;
                Say($"最新公告 v{ver}（{S(ann["date"], "")}）：{S(ann["title"], "公告")}" +
                    (B(cur["fresh"]) ? "（还没看过）" : "（已看过）"));
            }),
            Btn("再次查看当前公告", async () =>
            {
                var r = await _api.Get("api/announcement");
                if (!Ok(r)) { Bad(Reason(r, "获取失败")); return; }
                if (r["announcement"] is not JsonObject ann) { Say("现在没有公告"); return; }
                var date = S(ann["date"], "");
                var body = S(ann["body"], "") + (date.Length > 0 ? "\n\n" + date : "");
                if (string.IsNullOrWhiteSpace(body)) { Say("现在没有公告"); return; }
                var ver2 = ann["version"]?.GetValue<int>() ?? 0;
                MessageBox.Show(this, body, $"公告 v{ver2} · {S(ann["title"], "公告")}", MessageBoxButton.OK, MessageBoxImage.Information);
            }),
            Btn("保存", async () =>
            {
                var patch = new JsonObject
                {
                    ["announcement"] = new JsonObject
                    {
                        ["enabled"] = enabled.IsChecked == true,
                        ["mirror"] = mirror.Text.Trim(),
                    },
                };
                if (await PatchConfigAsync(patch)) await BuildAnnouncementAsync();
            }, "primary"));
    }

    private static JsonArray ToArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var s in items) arr.Add(s);
        return arr;
    }

    private static IEnumerable<string> SplitTags(string text) =>
        text.Split(new[] { '，', ',', '、', ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct();

    private async Task<bool> UploadImage(string path, string api, string? name = null)
    {
        try
        {
            var (b64, mime) = await Task.Run(() => ImageUtil.Prepare(path));
            var body = new JsonObject { ["data"] = b64, ["mime"] = mime };
            if (name is not null) body["name"] = name;
            var r = await _api.Post(api, body);
            if (Ok(r)) return true;
            Bad(Reason(r, "上传失败"));
            return false;
        }
        catch (Exception ex)
        {
            Bad("图片读取失败：" + ex.Message);
            return false;
        }
    }

    // 空 data = 清头像回默认图标
    private async Task<bool> UploadTransparent(string api, string okText)
    {
        try
        {
            var r = await _api.Post(api, new JsonObject { ["data"] = "", ["mime"] = "" });
            if (Ok(r)) { Say(okText); return true; }
            Bad(Reason(r, "清除失败"));
            return false;
        }
        catch (Exception ex)
        {
            Bad("操作失败：" + ex.Message);
            return false;
        }
    }

    private async Task LoadPreview(Image img, string? path)
    {
        try
        {
            var bytes = path is null ? null : await Task.Run(() => File.ReadAllBytes(path));
            Dispatcher.Invoke(() => img.Source = bytes is null ? null : ImageUtil.ToImage(bytes));
        }
        catch { }
    }

    private static bool IsFail(JsonObject? r) => r is not null && !Ok(r);
}
