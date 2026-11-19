using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AuraLife.Windows;

public partial class SettingsWindow
{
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

        var pick = Btn("选张背景图", async () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
                Title = "选一张背景图",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                await Task.Run(() => File.Copy(dlg.FileName, WallpaperPath, overwrite: true));
            }
            catch (Exception ex)
            {
                Bad("背景图存不下来：" + ex.Message);
                return;
            }
            Say("背景图换好了");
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
            Say("主题换好了");
        };

        AddCard("外观",
            Field("主题", themeSel, "主题只存本机，不跟服务端同步，选了就生效"),
            Text("仅 亚克力 / 毛玻璃 支持背景图。", dim: true),
            Wrap(pick, clear),
            Text("背景图尺寸大一点会见效慢一些；亚克力会做模糊，毛玻璃更淡。", dim: true, size: 11));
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
            Field("模型", modelSel, "不指定就用 DSH 那边的默认模型"),
            Field("思考强度", effortSel, "越高想得越久，也越费 token"),
            Field("自定义强度（按平台文档填）", effortCustom),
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

        // 连发合并服务端恒开，这里只留两个等待时间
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
            Field("聊天记录保留天数", keep, "只删聊天原文，不影响记忆（记忆事实永久保留）"),
            Field("上下文窗口（tokens）", win, "0 = 自动读 DSH 平台的实际窗口。填 1000000 相当于 1M，按照 85% 预处理"),
            Text("聊完（空闲 2 分钟）后按每 100 条自动切成一个文件，一个文件就是界面的一页；翻到顶可以点「查看更早的记录」取上一页。图片和语音单独存放，过期后服务器和浏览器缓存一起清。", dim: true, size: 11),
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
            Field("占用空间（MB）", mb, "日志只放在内存里，不落盘；超过这个大小就丢掉最旧的"),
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
            Field("监听地址", host, "127.0.0.1 只有本机能打开；0.0.0.0 局域网也能连"),
            Btn("保存", async () =>
            {
                var p = IntOf(port.Text, 1708);
                if (p < 1 || p > 65535) { Bad("端口得在 1 到 65535 之间。"); return; }
                var patch = new JsonObject
                {
                    ["web"] = new JsonObject { ["host"] = host.Text.Trim(), ["port"] = p },
                };
                if (await PatchConfigAsync(patch, "存好了（重启服务端才生效）")) await BuildWebAsync();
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
            Bad(Reason(r, "没传上去"));
            return false;
        }
        catch (Exception ex)
        {
            Bad("图片读不出来：" + ex.Message);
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
            Bad(Reason(r, "没清掉"));
            return false;
        }
        catch (Exception ex)
        {
            Bad("出错了：" + ex.Message);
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
