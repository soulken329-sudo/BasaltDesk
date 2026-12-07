using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace BasaltDesk;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly BasaltApi api = new();
    private readonly Hardware hardware = new();
    private readonly Dictionary<string, TextBox> inputs = new();
    private readonly List<string> log = [];
    private ModelConfig? config;
    private ServiceJob? job;
    private Uri? runningEndpoint;
    private Uri? Endpoint => runningEndpoint ?? config?.Endpoint;
    private Snapshot snapshot = new(Phase.Offline);
    private bool acting, exiting, allowClose, filling, dirty, checkedPort, ownedListener;
    private bool canRetryLowMemory, lowMemoryRun;
    private int revision;
    private long logCursor;
    private long? lastServer;
    private string page = "overview", operation = "", fault = "", note = "";
    private DateTime noteUntil;

    public MainWindow()
    {
        InitializeComponent();
        var screen = SystemParameters.WorkArea;
        Width = Math.Min(Width, screen.Width);
        Height = Math.Min(Height, screen.Height);
        for (int i = 0; i < ModelConfig.Fields.Length; i++)
        {
            var field = ModelConfig.Fields[i];
            var parent = i < 3 ? GenerationFields : MemoryFields;
            var label = new TextBlock { Text = field.Label, Margin = new Thickness(0, 8, 0, 4) };
            parent.Children.Add(label);
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            var input = new TextBox { MinHeight = 32, ToolTip = field.Key, FontSize = 15 };
            AutomationProperties.SetName(input, field.Label);
            AutomationProperties.SetAutomationId(input, field.Key);
            input.TextChanged += SettingsEdited;
            inputs[field.Key] = input;
            row.Children.Add(input);
            var unit = new TextBlock { Text = field.Unit, Style = (Style)FindResource("Sub"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(unit, 1);
            row.Children.Add(unit);
            parent.Children.Add(row);
        }
        ConfigFile.Text = ModelConfig.ConfigPath;
        ShowPage("overview");
    }

    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        int dark = 1, color = 0x181615;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref color, sizeof(int));
    }
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ReloadConfig();
        AddEvent("控制台已打开。");
        _ = WatchServiceAsync();
        _ = WatchHardwareAsync();
        _ = WatchUpdatesAsync();
    }

    private void ReloadConfig()
    {
        try
        {
            var read = ModelConfig.Read();
            config = read;
            filling = true;
            foreach (var field in ModelConfig.Fields) inputs[field.Key].Text = read.Value(field.Key);
            FitTokens.IsChecked = read.Fit;
            dirty = false;
            SettingsFeedback.Text = "";
            if (job == null) { fault = ""; canRetryLowMemory = false; }
            EngineFeatures.Text = string.Join("  /  ", new[] { read.Value("kv"), read.Value("drafter") }
                .Where(x => x.Length > 0)).ToUpperInvariant();
        }
        catch (Exception ex)
        {
            config = null;
            fault = "读取配置失败：" + ex.Message;
            SettingsFeedback.Text = fault;
            AddEvent(fault);
        }
        finally { filling = false; }
        revision++;
        Render();
    }
    private void ReloadClick(object sender, RoutedEventArgs e)
    {
        if (dirty && MessageBox.Show(this, "重新读取将放弃当前未保存的编辑，继续吗？", "重新读取参数",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        ReloadConfig();
        if (config != null) SettingsFeedback.Text = "已读取磁盘上的参数。";
    }
    private void SettingsEdited(object sender, RoutedEventArgs e)
    {
        if (filling || config == null) return;
        dirty = ModelConfig.Fields.Any(f => inputs[f.Key].Text.Trim() != config.Value(f.Key))
            || (FitTokens.IsChecked == true) != config.Fit;
        SettingsFeedback.Text = dirty ? "有未保存的修改。" : "";
        SaveButton.IsEnabled = dirty;
    }
    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (config == null) return;
        try
        {
            bool changed = config.Save(inputs.ToDictionary(p => p.Key, p => p.Value.Text), FitTokens.IsChecked == true);
            if (changed) AddEvent("参数已保存，下次启动服务时生效。");
            ReloadConfig();
            SettingsFeedback.Text = changed ? "已保存，下次启动服务时生效。" : "当前参数已与配置文件一致。";
        }
        catch (Exception ex) { SettingsFeedback.Text = ex.Message; }
    }

    private void Navigate(object sender, RoutedEventArgs e) => ShowPage((string)((Button)sender).Tag);
    private void ShowPage(string target)
    {
        page = target;
        OverviewPage.Visibility = target == "overview" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = target == "settings" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = target == "logs" ? Visibility.Visible : Visibility.Collapsed;
        UpdatesPage.Visibility = target == "updates" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { NavOverview, NavSettings, NavLogs, NavUpdates })
        {
            bool selected = (string)button.Tag == target;
            button.Background = selected ? (Brush)FindResource("Panel") : Brushes.Transparent;
            button.BorderBrush = selected ? (Brush)FindResource("Line") : Brushes.Transparent;
            button.Foreground = (Brush)FindResource(selected ? "Amber" : "Soft");
        }
        if (target == "logs") DrawLogs();
    }

    private async Task WatchServiceAsync()
    {
        var ct = lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollAsync(ct);
                await Task.Delay(1500, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                snapshot = new(Phase.Unreachable, Detail: ex.Message);
                Render();
                try { await Task.Delay(2200, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        if (Endpoint is not { } url) return;
        int version = revision;
        if (!acting && job is { Alive: false })
        {
            job.Dispose();
            job = null;
            runningEndpoint = null;
            fault = "引擎进程已退出。请查看运行日志。";
            AddEvent(fault);
            ReadBootTail();
        }
        int? listener = LocalPort.Listener(url);
        bool ours = listener is int pid && job?.Contains(pid) == true;
        var next = listener == null ? new Snapshot(job != null ? Phase.Opening : fault.Length > 0 ? Phase.Failed : Phase.Offline)
            : await api.ReadAsync(url, ours, ct);
        if (version != revision || ct.IsCancellationRequested) return;
        // Basalt restores its API's "started" timestamp from lifetime token totals across restarts.
        if (next.Identified && listener is int serverPid)
        {
            try
            {
                using var server = Process.GetProcessById(serverPid);
                next = next with { Started = new DateTimeOffset(server.StartTime).ToUnixTimeSeconds() };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        ownedListener = ours;
        checkedPort = true;
        snapshot = next;
        if (next.Started != null && next.Started != lastServer) { logCursor = 0; lastServer = next.Started; }
        if (listener == null) { logCursor = 0; lastServer = null; }
        Render();
        if (next.Identified && (page == "logs" || page == "overview"))
        {
            try
            {
                var batch = await api.LogsAsync(url, logCursor, ct);
                if (version != revision || ct.IsCancellationRequested) return;
                logCursor = batch.Cursor;
                if (batch.Lines.Count != 0) AppendLog(batch.Lines);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
        }
    }

    private async void PowerClick(object sender, RoutedEventArgs e)
    {
        if (acting || exiting || installing) return;
        if (job != null) { await StopManagedAsync(); return; }
        Begin("正在启动服务…");
        try
        {
            bool lowMemory = sender == LowMemoryButton && canRetryLowMemory;
            var read = ModelConfig.Read();
            if (LocalPort.Listener(read.Endpoint) != null) throw new IOException($"端口 {read.Endpoint.Port} 已被占用。");
            if (!dirty) ReloadConfig();
            job = ServiceJob.Start(read, lowMemory);
            lowMemoryRun = lowMemory;
            canRetryLowMemory = false;
            runningEndpoint = read.Endpoint;
            fault = "";
            logCursor = 0;
            snapshot = new(Phase.Opening);
            AddEvent($"启动 {ModelConfig.Alias}，端口 {read.Endpoint.Port}。" +
                (lowMemory ? "本次按可用内存自动分配专家驻留预算。" : ""));
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { End(); }
    }

    private async Task<bool> StopManagedAsync()
    {
        if (job is not { } selected || Endpoint is not { } url) return true;
        Begin("正在停止服务并释放资源…");
        try
        {
            var pid = LocalPort.Listener(url);
            if (pid.HasValue && selected.Contains(pid.Value))
            {
                var now = await api.ReadAsync(url, true, lifetime.Token);
                if (now.Phase == Phase.Working || now.Active > 0 || now.Queued > 0)
                    throw new InvalidOperationException("有请求正在执行或排队。服务继续运行，请在请求结束后再停止。");
                if (now.Identified && now.Phase is Phase.Ready or Phase.Sleeping or Phase.Unloaded)
                    await api.ChangeLoadAsync(url, false, lifetime.Token);
                else if (now.Phase != Phase.Failed && MessageBox.Show(this,
                    "引擎尚未就绪或状态接口暂时无法响应。现在停止可能中断已经提交的请求。继续停止吗？",
                    "停止本应用启动的服务", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return false;
            }
            await selected.StopAsync();
            selected.Dispose();
            job = null;
            runningEndpoint = null;
            ownedListener = false;
            snapshot = new(Phase.Offline);
            checkedPort = false;
            fault = "";
            canRetryLowMemory = lowMemoryRun = false;
            AddEvent("本应用启动的服务及其子进程已退出。");
            Inform("服务已停止。");
            return true;
        }
        catch (Exception ex) { Report(ex.Message); return false; }
        finally { End(); }
    }

    private async void LoadClick(object sender, RoutedEventArgs e)
    {
        if (acting || exiting || job == null || Endpoint is not { } url) return;
        bool load = snapshot.Phase == Phase.Unloaded;
        Begin(load ? "正在加载模型…" : "正在释放模型，保留 API 监听…");
        try
        {
            if (LocalPort.Listener(url) is not int pid || !job.Contains(pid))
                throw new IOException("该端口不属于本应用启动的服务。");
            await api.ChangeLoadAsync(url, load, lifetime.Token);
            AddEvent(load ? "模型已载入。" : "模型已卸载，API 继续监听。");
            await PollAsync(lifetime.Token);
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { End(); }
    }

    private void Begin(string action) { acting = true; revision++; operation = action; Render(); }
    private void End() { revision++; acting = false; operation = ""; Render(); }
    private void CopyApi(object sender, RoutedEventArgs e)
    {
        if (Endpoint == null) return;
        try { Clipboard.SetText(new Uri(Endpoint, "v1").AbsoluteUri); Inform("API 地址已复制。"); }
        catch (ExternalException) { Inform("剪贴板被占用，请稍后再试。"); }
    }
    private void Report(string text) { AddEvent(text); Inform(text); }
    private void Inform(string text) { note = text; noteUntil = DateTime.Now.AddSeconds(12); Render(); }

    private void Render()
    {
        var s = snapshot;
        var phase = s.Phase;
        string state = phase switch {
            Phase.Offline => "未启动", Phase.Opening => "启动中", Phase.Loading => s.Percent is double p ? $"加载 {p:0}%" : "加载中",
            Phase.Ready => "就绪", Phase.Working => "推理中", Phase.Unloaded => "已卸载", Phase.Sleeping => "休眠中",
            Phase.Conflict => "端口占用", Phase.Failed => "启动异常", _ => "状态未知" };
        if (config == null && job == null) state = "配置异常";
        bool online = phase is Phase.Ready or Phase.Working;
        PhaseText.Text = state;
        PhaseDot.Fill = PhaseText.Foreground = (Brush)FindResource(online ? "Mint" :
            phase is Phase.Loading or Phase.Opening or Phase.Failed or Phase.Conflict or Phase.Unreachable ? "Amber" : "Soft");
        ServiceOwner.Text = job != null ? (lowMemoryRun ? "本次低内存启动 · 自动分配专家驻留内存" : "由本应用管理") : s.Identified ? "外部服务 · 只读监测" :
            phase == Phase.Conflict ? "监听端口已被占用" : "本机服务";
        PowerButton.Content = job != null ? "停止服务" : s.Identified ? "外部服务运行中" : "启动服务";
        PowerButton.IsEnabled = !acting && !exiting && !installing && (job != null ||
            (config != null && checkedPort && !s.Identified && phase is Phase.Offline or Phase.Failed));
        LowMemoryButton.Visibility = job == null && phase == Phase.Failed && canRetryLowMemory ? Visibility.Visible : Visibility.Collapsed;
        LowMemoryButton.IsEnabled = PowerButton.IsEnabled;
        FailureText.Text = s.Detail ?? fault;
        FailureBanner.Visibility = phase == Phase.Failed && FailureText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadButton.Visibility = job != null && ownedListener && s.Identified &&
            phase is Phase.Ready or Phase.Working or Phase.Unloaded or Phase.Sleeping ? Visibility.Visible : Visibility.Collapsed;
        LoadButton.IsEnabled = !acting && !exiting && phase != Phase.Working;
        LoadButton.Content = phase == Phase.Unloaded ? "载入模型" : "卸载模型";
        CopyEndpoint.IsEnabled = Endpoint != null;
        ApiAddress.Text = Endpoint == null ? "" : new Uri(Endpoint, "v1").AbsoluteUri;
        SaveButton.IsEnabled = config != null && dirty;
        ContextLabel.Text = s.Context > 0 && online ? "实际上下文 · tokens" : "配置上下文 · tokens";
        int.TryParse(config?.Value("max-context"), out int configured);
        int context = s.Context is > 0 ? s.Context.Value : configured;
        ContextValue.Text = context > 0 ? context.ToString("N0") : "—";
        ConcurrencyValue.Text = s.Active is int a && s.Queued is int q ? $"{a} / {q}" : "—";
        SpeedValue.Text = s.LastSpeed is > 0 ? s.LastSpeed.Value.ToString("0.#") : "—";
        var elapsed = TimeSpan.FromSeconds(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (s.Started ?? 0)));
        UptimeValue.Text = s.Started == null ? "—" : elapsed.ToString(elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss");
        string hint = phase switch {
            Phase.Offline => "启动后，OpenCode 即可通过本机 API 使用模型。",
            Phase.Opening or Phase.Loading => "引擎正在准备模型，加载进度取自本机服务。",
            Phase.Ready => "服务就绪，等待客户端请求。", Phase.Working => "模型正在处理客户端请求。",
            Phase.Unloaded => "模型已释放，API 继续监听。下次请求会重新加载。",
            Phase.Sleeping => "模型已休眠。",
            Phase.Conflict => "端口已被其他服务占用。", Phase.Failed => fault.Length > 0 ? fault : "请在运行日志中查看引擎错误。",
            _ => "暂时无法读取服务状态。" };
        StatusMessage.Text = acting ? operation : DateTime.Now < noteUntil ? note : config == null && fault.Length > 0 ? fault : s.Detail ?? hint;
        StatusMessage.ToolTip = StatusMessage.Text;
        UpdateInstallControl();
    }

    private async Task WatchHardwareAsync()
    {
        var ct = lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var sample = await hardware.SampleAsync(ct);
                if (ct.IsCancellationRequested) return;
                var gpu = sample.Gpu;
                HardwareTime.Text = $"采样于 {DateTime.Now:HH:mm:ss}";
                GpuName.Text = gpu?.Name ?? "未取得 NVIDIA 显卡读数";
                ShowUsage(VramNumbers, VramPct, VramBar, gpu?.Used, gpu?.Total);
                ShowUsage(RamNumbers, RamPct, RamBar, sample.RamTotal - sample.RamAvailable, sample.RamTotal);
                GpuDetails.Text = $"负载 {Display(gpu?.Util, "%")}     温度 {Display(gpu?.Temp, " °C")}     功耗 {Display(gpu?.Power, " W")}";
                RamDetails.Text = $"可用 {Display(sample.RamAvailable, " GiB", "0.0")}     CPU {Display(sample.Cpu, "%")}";
                if (double.TryParse(config?.Value("ram-reserve-mib"), out var reserve) && sample.RamAvailable * 1024 < reserve)
                { RamDetails.Text += "     低于内存预留"; RamDetails.Foreground = (Brush)FindResource("Amber"); }
                else RamDetails.Foreground = (Brush)FindResource("Muted");
                await Task.Delay(3000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                HardwareTime.Text = "采样失败 · " + ex.Message;
                try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static string Display(double? value, string unit, string format = "0") =>
        value is double n ? n.ToString(format, CultureInfo.InvariantCulture) + unit : "—";
    private static void ShowUsage(TextBlock numbers, TextBlock percent, ProgressBar bar, double? used, double? total)
    {
        numbers.Text = used.HasValue && total > 0 ? $"{used:0.0} / {total:0.0} GiB" : "—";
        double? ratio = total > 0 ? used / total * 100 : null;
        percent.Text = Display(ratio, "%"); bar.Value = ratio ?? 0;
    }

    private void AddEvent(string message) => AppendLog([$"{DateTime.Now:HH:mm:ss}   控制台   {message}"]);
    private void AppendLog(IEnumerable<string> lines)
    {
        log.AddRange(lines);
        if (log.Count > 400) log.RemoveRange(0, log.Count - 400);
        if (page == "logs") DrawLogs();
    }
    private void DrawLogs()
    {
        if (FollowLog.IsChecked == false && LogBox.IsKeyboardFocusWithin) return;
        double offset = LogBox.VerticalOffset;
        LogBox.Text = string.Join(Environment.NewLine, log);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (page != "logs") return;
            if (FollowLog.IsChecked == true) LogBox.ScrollToEnd(); else LogBox.ScrollToVerticalOffset(offset);
        }, DispatcherPriority.Loaded);
    }
    private void ReadBootTail()
    {
        try
        {
            using var file = new FileStream(ModelConfig.BootLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(Math.Max(0, file.Length - 12000), SeekOrigin.Begin);
            using var reader = new StreamReader(file, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.TrimEnd()).ToArray();
            AppendLog(lines.TakeLast(35));
            var errors = lines.Where(s => s.Contains("error:", StringComparison.OrdinalIgnoreCase)).ToArray();
            var error = errors.LastOrDefault(s => !s.Contains("no model passed its checks")) ?? errors.LastOrDefault();
            if (error == null) return;
            var budget = Regex.Match(error, @"--resident-budget-gib ([\d.]+) too high: ([\d.]+) GiB free, .*?max ([\d.]+)");
            if (budget.Success)
            {
                canRetryLowMemory = !lowMemoryRun;
                fault = $"加载时可用内存 {budget.Groups[2].Value} GiB，当前可给专家的上限为 {budget.Groups[3].Value} GiB，设置值为 {budget.Groups[1].Value} GiB。";
                if (canRetryLowMemory) fault += " 可释放内存后重试，或仅本次按可用内存自动分配。";
            }
            else fault = error;
        }
        catch (IOException) { }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (exiting || acting || installing) { Inform("当前操作正在进行，请完成后再关闭。"); return; }
        if (dirty && MessageBox.Show(this, "有未保存的参数，放弃编辑并关闭吗？", "关闭控制台",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        exiting = true;
        bool stopped = job == null || await StopManagedAsync();
        if (!stopped) { exiting = false; Render(); return; }
        transferCancel?.Cancel();
        if (transferTask != null) await transferTask;
        allowClose = true;
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }
    private void OnClosed(object? sender, EventArgs e)
    {
        lifetime.Cancel();
        job?.Dispose();
        api.Dispose();
    }
}
