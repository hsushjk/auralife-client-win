using System.Linq;
using System.Windows;

namespace AuraLife.Windows;

public partial class App : Application
{
    // --silent 不弹主窗直接缩托盘
    public static bool StartSilent { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 主题要在建窗前加载，否则闪一下默认色
        Theme.Load();
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show("出了点问题：" + args.Exception.Message, "AuraLife", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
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

        // 不用 StartupUri：silent 模式要手动控制是否 Show
        StartSilent = e.Args.Any(a => a is "--silent" or "-silent" or "/silent");
        var win = new MainWindow();
        if (!StartSilent) win.Show();
    }
}
