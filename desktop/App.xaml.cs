using System.Windows;

namespace BasaltDesk;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(false, @"Local\Qwen4-Basalt-Desktop-8094", out bool first);
        if (!first)
        {
            MessageBox.Show("本地模型控制台已打开，请在任务栏切换到 Basalt。", "Basalt");
            Shutdown();
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
