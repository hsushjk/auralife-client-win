using System.IO;

namespace AuraLife.Windows;

// 调试台开关：聊天页连点头像 5+1 下切换，本地文件持久化（对齐 web 的 localStorage 标记）。
public static class DebugGate
{
    private static string FlagPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "debug.flag");

    private static bool? _enabled;

    public static bool Enabled
    {
        get
        {
            try
            {
                _enabled ??= File.Exists(FlagPath);
            }
            catch { _enabled ??= false; }
            return _enabled.Value;
        }
        set
        {
            _enabled = value;
            try
            {
                if (value) File.WriteAllText(FlagPath, "1");
                else if (File.Exists(FlagPath)) File.Delete(FlagPath);
            }
            catch { }
        }
    }
}