using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace AuraLife.Windows;

public enum AppTheme
{
    Follow,
    Light,
    Dark,
    Acrylic,
    Frosted,
}

// 背景图填充方式（客户端独立外观，横竖屏/窗口尺寸变化时按此适配）
public enum BackdropFit
{
    Crop,   // 铺满裁切
    Fit,    // 完整显示（模糊底 + 完整图）
    Soft,   // 柔焦铺底
}

// 玻璃主题不动 WindowStyle/AllowsTransparency（重建 HWND 会破坏托盘/通知），改垫背景图+半透明面板
public static class Theme
{
    public static string UiPath => Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath)!, "ui.json");

    public static AppTheme Mode { get; private set; } = AppTheme.Dark;

    public static BackdropFit Fit { get; private set; } = BackdropFit.Crop;

    // 遮罩深浅 0~100：越大越遮、正文越清晰
    public static int Shade { get; private set; } = 60;

    public static bool IsDark { get; private set; } = true;

    public static bool IsGlass => Mode is AppTheme.Acrylic or AppTheme.Frosted;

    // 颜色资源已换（主窗重排气泡/背景）
    public static event Action? Changed;

    // 模式切换，背景图显隐单独通知
    public static event Action? BackdropChanged;

    public static string ModeLabel(AppTheme m) => m switch
    {
        AppTheme.Follow => "跟随系统",
        AppTheme.Light => "浅色",
        AppTheme.Dark => "深色",
        AppTheme.Acrylic => "亚克力",
        AppTheme.Frosted => "毛玻璃",
        _ => "深色",
    };

    private static readonly string[] Keys =
    {
        "Bg", "Panel", "PanelSolid", "Line", "Fg", "Dim", "Accent", "MineBg", "TaBg", "Hover", "Pressed", "GlassOverlay",
    };

    // 深色配色沿用老版，避免改动老用户习惯
    private static readonly Dictionary<string, Color> DarkPalette = new()
    {
        ["Bg"] = C("#101215"),
        ["Panel"] = C("#171A1F"),
        ["Line"] = C("#262B33"),
        ["Fg"] = C("#E7EAF0"),
        ["Dim"] = C("#8A93A3"),
        ["Accent"] = C("#3B82F6"),
        ["MineBg"] = C("#1E3A8A"),
        ["TaBg"] = C("#1F242B"),
        ["Hover"] = C("#1F2530"),
        ["Pressed"] = C("#2A3240"),
        ["GlassOverlay"] = C("#1A0E1116"),
    };

    private static readonly Dictionary<string, Color> LightPalette = new()
    {
        ["Bg"] = C("#F4F6FA"),
        ["Panel"] = C("#FFFFFF"),
        ["Line"] = C("#DCE3ED"),
        ["Fg"] = C("#1B2130"),
        ["Dim"] = C("#6A7488"),
        ["Accent"] = C("#2563EB"),
        ["MineBg"] = C("#C9DCFB"),
        ["TaBg"] = C("#EDF1F7"),
        ["Hover"] = C("#E9EFF8"),
        ["Pressed"] = C("#D9E3F1"),
        ["GlassOverlay"] = C("#33F7FAFF"),
    };

    // 玻璃主题面板带 alpha 透背景图
    private static readonly Dictionary<string, Color> DarkGlassPalette = new()
    {
        ["Bg"] = C("#0E1116"),
        ["Panel"] = A("#B316191F"),
        ["Line"] = A("#59606470"),
        ["Fg"] = C("#E7EAF0"),
        ["Dim"] = C("#AFB8C6"),
        ["Accent"] = C("#5B9CF8"),
        ["MineBg"] = A("#C71E3A8A"),
        ["TaBg"] = A("#A81F242B"),
        ["Hover"] = A("#26FFFFFF"),
        ["Pressed"] = A("#40FFFFFF"),
        ["GlassOverlay"] = C("#33000000"),
    };

    private static readonly Dictionary<string, Color> LightGlassPalette = new()
    {
        ["Bg"] = C("#E7ECF5"),
        ["Panel"] = A("#B3FFFFFF"),
        ["Line"] = A("#59607080"),
        ["Fg"] = C("#1B2130"),
        ["Dim"] = C("#57617A"),
        ["Accent"] = C("#2563EB"),
        ["MineBg"] = A("#C7C9DCFB"),
        ["TaBg"] = A("#B3EDF1F7"),
        ["Hover"] = A("#1A1B2130"),
        ["Pressed"] = A("#2E1B2130"),
        ["GlassOverlay"] = C("#4DFFFFFF"),
    };

    private static Dictionary<string, Color> _current = DarkPalette;
    private static readonly Dictionary<string, Brush> Cache = new();

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static Color A(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    // 可能早于 App 初始化被静态字段调用，不可访问 Application.Current
    public static Brush Brush(string key)
    {
        if (Cache.TryGetValue(key, out var hit)) return hit;
        // PanelSolid = Panel 去 alpha，用作下拉菜单等弹层的底色
        System.Windows.Media.Color color;
        if (key == "PanelSolid")
        {
            var pc = _current.TryGetValue("Panel", out var p) ? p : Colors.Transparent;
            color = System.Windows.Media.Color.FromArgb(0xFF, pc.R, pc.G, pc.B);
        }
        else
        {
            color = _current.TryGetValue(key, out var c) ? c : Colors.Transparent;
        }
        var b = new SolidColorBrush(color);
        b.Freeze();
        Cache[key] = b;
        return b;
    }

    public static Color Color(string key) => _current.TryGetValue(key, out var c) ? c : Colors.Transparent;

    public static void Load()
    {
        try
        {
            if (File.Exists(UiPath))
            {
                var j = JsonNode.Parse(File.ReadAllText(UiPath)) as JsonObject;
                var s = j?["mode"]?.GetValue<string>() ?? "";
                Mode = s switch
                {
                    "follow" => AppTheme.Follow,
                    "light" => AppTheme.Light,
                    "dark" => AppTheme.Dark,
                    "acrylic" => AppTheme.Acrylic,
                    "frosted" => AppTheme.Frosted,
                    _ => AppTheme.Dark,
                };
                Fit = j?["fit"]?.GetValue<string>() switch
                {
                    "fit" => BackdropFit.Fit,
                    "soft" => BackdropFit.Soft,
                    _ => BackdropFit.Crop,
                };
                Shade = j?["shade"] is JsonValue sv && sv.TryGetValue<int>(out var sh) ? Math.Clamp(sh, 0, 100) : 60;
            }
        }
        catch { }
        Apply(save: false);
    }

    public static void Set(AppTheme mode)
    {
        Mode = mode;
        Apply(save: true);
    }

    public static void SetBackdrop(BackdropFit fit, int shade)
    {
        Fit = fit;
        Shade = Math.Clamp(shade, 0, 100);
        Apply(save: true);
    }

    // 把本地背景图与遮罩画到指定窗口的 BackdropLayer 上（主窗与设置窗共用）
    public static void PaintBackdrop(Grid? layer, Image? under, Image? image, Border? tint, System.Windows.Media.ImageSource? wallpaper)
    {
        if (layer is null || under is null || image is null || tint is null) return;
        layer.Visibility = IsGlass ? Visibility.Visible : Visibility.Collapsed;
        var baseRadius = Mode switch
        {
            AppTheme.Frosted => 26d,
            AppTheme.Acrylic => 42d,
            _ => 0d,
        };
        var fit = wallpaper is null ? BackdropFit.Crop : Fit;
        under.Source = fit == BackdropFit.Fit ? wallpaper : null;
        under.Visibility = fit == BackdropFit.Fit ? Visibility.Visible : Visibility.Collapsed;
        under.Stretch = Stretch.UniformToFill;
        under.Effect = new BlurEffect { Radius = baseRadius + 12d };
        image.Source = wallpaper;
        image.Stretch = fit == BackdropFit.Fit ? Stretch.Uniform : Stretch.UniformToFill;
        image.Effect = fit == BackdropFit.Fit
            ? new BlurEffect { Radius = Mode == AppTheme.Frosted ? 12d : 4d }
            : baseRadius > 0 || fit == BackdropFit.Soft
                ? new BlurEffect { Radius = fit == BackdropFit.Soft ? baseRadius + 18d : baseRadius }
                : null;
        tint.Background = IsGlass ? Brush("GlassOverlay") : Brushes.Transparent;
        if (IsGlass && wallpaper is null)
        {
            layer.Background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#1B2436"),
                (Color)ColorConverter.ConvertFromString("#101318"),
                new Point(0, 0),
                new Point(0.35, 1));
            tint.Opacity = Mode == AppTheme.Frosted ? 0.34 : 0.48;
        }
        else
        {
            layer.Background = Brushes.Transparent;
            tint.Opacity = wallpaper is null ? 0.96 : (Shade / 100d) * 0.85d;
        }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UiPath)!);
            var s = Mode switch
            {
                AppTheme.Follow => "follow",
                AppTheme.Light => "light",
                AppTheme.Dark => "dark",
                AppTheme.Acrylic => "acrylic",
                AppTheme.Frosted => "frosted",
                _ => "dark",
            };
            var f = Fit switch
            {
                BackdropFit.Fit => "fit",
                BackdropFit.Soft => "soft",
                _ => "crop",
            };
            File.WriteAllText(UiPath, new JsonObject
            {
                ["mode"] = s,
                ["fit"] = f,
                ["shade"] = Shade,
            }.ToJsonString());
        }
        catch { }
    }

    private static bool SystemPrefersLight()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (k?.GetValue("AppsUseLightTheme") is int v) return v != 0;
        }
        catch { }
        return false;
    }

    public static void Apply(bool save = true)
    {
        if (save) Save();
        var light = Mode switch
        {
            AppTheme.Light => true,
            AppTheme.Dark => false,
            // 玻璃固定深色底，随系统浅色会泛白
            AppTheme.Acrylic => false,
            AppTheme.Frosted => false,
            AppTheme.Follow => SystemPrefersLight(),
            _ => false,
        };
        IsDark = !light;
        _current = Mode switch
        {
            AppTheme.Acrylic or AppTheme.Frosted => light ? LightGlassPalette : DarkGlassPalette,
            _ => light ? LightPalette : DarkPalette,
        };
        Cache.Clear();
        var app = Application.Current;
        if (app is not null)
        {
            foreach (var key in Keys)
                app.Resources[key] = Brush(key);
        }
        BackdropChanged?.Invoke();
        Changed?.Invoke();
    }
}
