using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace AuraLife.Windows;

public partial class App : Application
{
    // --silent 时不显示主窗，仅常驻托盘
    public static bool StartSilent { get; private set; }

    static App()
    {
        // WPF 默认的 Wisp 手写笔栈需 P/Invoke PenImc_cor3.dll，单文件自解压在部分触屏
        // 机器上无法解析该 DLL（dotnet/runtime#36590 一族），托盘唤起窗口即崩。切 WM_POINTER
        // 栈后 Wisp 整条不初始化，PenImc 无从加载；触摸/手写走系统指针消息，功能不受影响。
        // 必须先于任何窗口设置，故放静态构造。
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 主题需在建窗前加载，否则会先闪现默认色
        Theme.Load();
        // 全局兜底：WPF 消息泵、WinForms 消息泵（托盘 NotifyIcon 在这条路上）各接一层，
        // 异常一律写入 crash.log 后继续运行；进程级致命错误则至少留下日志再终止。
        // 已知案例：触屏机器上 WPF 手写笔栈加载 PenImc_cor3.dll 失败，托盘唤起窗口即崩。
        DispatcherUnhandledException += (_, args) =>
        {
            CrashLog(args.Exception);
            MessageBox.Show(
                "运行出了点问题，已记录到 exe 同目录的 crash.log，程序会尝试继续运行。\n\n" + args.Exception.Message,
                "AuraLife", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        WinForms.Application.SetUnhandledExceptionMode(WinForms.UnhandledExceptionMode.CatchException);
        WinForms.Application.ThreadException += (_, args) =>
        {
            CrashLog(args.Exception);
            MessageBox.Show(
                "运行出了点问题，已记录到 exe 同目录的 crash.log，程序会尝试继续运行。\n\n" + args.Exception.Message,
                "AuraLife", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            CrashLog(args.ExceptionObject as Exception
                ?? new Exception(args.ExceptionObject?.ToString() ?? "未知致命错误"));
        };
        base.OnStartup(e);

        // 无界面自检：--probe <结果.json> [--base url] [--user u] [--pass p] [--token t] [--ctl url] [--kill]
        if (e.Args.Any(a => a == "--probe"))
        {
            Task.Run(async () =>
            {
                try { await SelfTest.RunAsync(e.Args); }
                catch { }
                Dispatcher.Invoke(() => Shutdown());
            });
            return;
        }

        // 不用 StartupUri：silent 模式需手动控制是否 Show
        StartSilent = e.Args.Any(a => a is "--silent" or "-silent" or "/silent");
        var win = new MainWindow();
        if (!StartSilent) win.Show();
    }

    private static void CrashLog(Exception ex)
    {
        try
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";
            var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] v{ver}\r\n{ex}\r\n\r\n");
        }
        catch { }
    }
}
