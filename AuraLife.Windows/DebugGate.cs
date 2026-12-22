using System.IO;

namespace AuraLife.Windows;

// 调试台开关：聊天页连点头像 5+1 下切换，本地文件持久化（对齐 web 的 localStorage 标记）。
// exe 旁的 debug.flag 优先（便携语义）；目录只读（如装进 Program Files）时退到
// %LOCALAPPDATA%\AuraLife\debug.flag，两处均有效——任一处写不进也不能让开关静默失效。
public static class DebugGate
{
    private static string FlagPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "debug.flag");

    private static string FallbackPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraLife", "debug.flag");

    private static bool? _enabled;

    public static bool Enabled
    {
        get
        {
            try
            {
                _enabled ??= File.Exists(FlagPath) || File.Exists(FallbackPath);
            }
            catch { _enabled ??= false; }
            return _enabled.Value;
        }
        set
        {
            _enabled = value;
            var wrote = false;
            try { WriteAt(FlagPath, value); wrote = true; } catch { }
            // 两处同步写：开启时两处均写入，关闭时两处均清除，任何一侧的旧残留都不会让开关读错
            try
            {
                if (!wrote) Directory.CreateDirectory(Path.GetDirectoryName(FallbackPath)!);
                WriteAt(FallbackPath, value);
            }
            catch { }
        }
    }

    private static void WriteAt(string path, bool value)
    {
        if (value) File.WriteAllText(path, "1");
        else if (File.Exists(path)) File.Delete(path);
    }
}
