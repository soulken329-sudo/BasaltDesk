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
    private readonly List<Caption> log = [];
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
    private string page = "overview";
    private Caption operation = "", fault = "", note = "";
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
            var label = new TextBlock { Margin = new Thickness(0, 8, 0, 4) };
            Write(label, field.Label);
            parent.Children.Add(label);
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            var input = new TextBox { MinHeight = 32, ToolTip = field.Key, FontSize = 15 };
            SetCaption(input, AutomationProperties.NameProperty, field.Label);
            AutomationProperties.SetAutomationId(input, field.Key);
            input.TextChanged += SettingsEdited;
            inputs[field.Key] = input;
            row.Children.Add(input);
            var unit = new TextBlock { Style = (Style)FindResource("Sub"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Write(unit, field.Unit);
            Grid.SetColumn(unit, 1);
            row.Children.Add(unit);
            parent.Children.Add(row);
        }
        ConfigFile.Text = ModelConfig.ConfigPath;
        ShowPage("overview");
        RefreshLanguage();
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
        AddEvent(T("Opened"));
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
            Write(SettingsFeedback, "");
            if (job == null) { fault = ""; canRetryLowMemory = false; }
            EngineFeatures.Text = string.Join("  /  ", new[] { read.Value("kv"), read.Value("drafter") }
                .Where(x => x.Length > 0)).ToUpperInvariant();
        }
        catch (Exception ex)
        {
            config = null;
            fault = T("ReadConfigFailed") + ex.Message;
            Write(SettingsFeedback, fault);
            AddEvent(fault);
        }
        finally { filling = false; }
        revision++;
        Render();
    }
    private void ReloadClick(object sender, RoutedEventArgs e)
    {
        if (dirty && MessageBox.Show(this, T("DiscardReload"), T("ReloadTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        ReloadConfig();
        if (config != null) Write(SettingsFeedback, T("Reloaded"));
    }
    private void SettingsEdited(object sender, RoutedEventArgs e)
    {
        if (filling || config == null) return;
        dirty = ModelConfig.Fields.Any(f => inputs[f.Key].Text.Trim() != config.Value(f.Key))
            || (FitTokens.IsChecked == true) != config.Fit;
        Write(SettingsFeedback, dirty ? T("Unsaved") : "");
        SaveButton.IsEnabled = dirty;
    }
    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (config == null) return;
        try
        {
            bool changed = config.Save(inputs.ToDictionary(p => p.Key, p => p.Value.Text), FitTokens.IsChecked == true);
            if (changed) AddEvent(T("SavedEvent"));
            ReloadConfig();
            Write(SettingsFeedback, changed ? T("Saved") : T("NoChanges"));
        }
        catch (Exception ex) { Write(SettingsFeedback, ex.Message); }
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
            fault = T("ExitedUnexpectedly");
            AddEvent(fault);
            ReadBootTail();
        }
        int? listener = LocalPort.Listener(url);
        bool ours = listener is int pid && job?.Contains(pid) == true;
        var next = listener == null ? new Snapshot(job != null ? Phase.Opening : fault.En.Length > 0 ? Phase.Failed : Phase.Offline)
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
                if (batch.Lines.Count != 0) AppendLog(batch.Lines.Select(line => (Caption)line));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
        }
    }

    private async void PowerClick(object sender, RoutedEventArgs e)
    {
        if (acting || exiting || installing) return;
        if (job != null) { await StopManagedAsync(); return; }
        Begin(T("StartingService"));
        try
        {
            bool lowMemory = sender == LowMemoryButton && canRetryLowMemory;
            var read = ModelConfig.Read();
            if (LocalPort.Listener(read.Endpoint) != null) throw new IOException(T("PortUsed", read.Endpoint.Port));
            if (!dirty) ReloadConfig();
            job = ServiceJob.Start(read, lowMemory);
            lowMemoryRun = lowMemory;
            canRetryLowMemory = false;
            runningEndpoint = read.Endpoint;
            fault = "";
            logCursor = 0;
            snapshot = new(Phase.Opening);
            AddEvent(T("StartingModel", ModelConfig.Alias, read.Endpoint.Port) +
                (lowMemory ? T("AdaptiveBudget") : (Caption)""));
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { End(); }
    }

    private async Task<bool> StopManagedAsync()
    {
        if (job is not { } selected || Endpoint is not { } url) return true;
        Begin(T("Stopping"));
        try
        {
            var pid = LocalPort.Listener(url);
            if (pid.HasValue && selected.Contains(pid.Value))
            {
                var now = await api.ReadAsync(url, true, lifetime.Token);
                if (now.Phase == Phase.Working || now.Active > 0 || now.Queued > 0)
                    throw new InvalidOperationException(T("RequestsActive"));
                if (now.Identified && now.Phase is Phase.Ready or Phase.Sleeping or Phase.Unloaded)
                    await api.ChangeLoadAsync(url, false, lifetime.Token);
                else if (now.Phase != Phase.Failed && MessageBox.Show(this,
                    T("ConfirmStop"),
                    T("StopTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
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
            AddEvent(T("StoppedChildren"));
            Inform(T("Stopped"));
            return true;
        }
        catch (Exception ex) { Report(ex.Message); return false; }
        finally { End(); }
    }

    private async void LoadClick(object sender, RoutedEventArgs e)
    {
        if (acting || exiting || job == null || Endpoint is not { } url) return;
        bool load = snapshot.Phase == Phase.Unloaded;
        Begin(load ? T("LoadingModel") : T("UnloadingModel"));
        try
        {
            if (LocalPort.Listener(url) is not int pid || !job.Contains(pid))
                throw new IOException(T("ExternalPort"));
            await api.ChangeLoadAsync(url, load, lifetime.Token);
            AddEvent(load ? T("Loaded") : T("UnloadedEvent"));
            await PollAsync(lifetime.Token);
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { End(); }
    }

    private void Begin(Caption action) { acting = true; revision++; operation = action; Render(); }
    private void End() { revision++; acting = false; operation = ""; Render(); }
    private void CopyApi(object sender, RoutedEventArgs e)
    {
        if (Endpoint == null) return;
        try { Clipboard.SetText(new Uri(Endpoint, "v1").AbsoluteUri); Inform(T("Copied")); }
        catch (ExternalException) { Inform(T("ClipboardBusy")); }
    }
    private void Report(Caption text) { AddEvent(text); Inform(text); }
    private void Inform(Caption text) { note = text; noteUntil = DateTime.Now.AddSeconds(12); Render(); }

    private void Render()
    {
        var s = snapshot;
        var phase = s.Phase;
        Caption state = phase switch {
            Phase.Offline => T("Offline"), Phase.Opening => T("Starting"), Phase.Loading => s.Percent is double p ? T("LoadingPercent", p) : T("Loading"),
            Phase.Ready => T("Ready"), Phase.Working => T("Working"), Phase.Unloaded => T("Unloaded"), Phase.Sleeping => T("Sleeping"),
            Phase.Conflict => T("PortConflict"), Phase.Failed => T("StartupError"), _ => T("UnknownStatus") };
        if (config == null && job == null) state = T("InvalidConfig");
        bool online = phase is Phase.Ready or Phase.Working;
        PhaseText.Text = state;
        PhaseDot.Fill = PhaseText.Foreground = (Brush)FindResource(online ? "Mint" :
            phase is Phase.Loading or Phase.Opening or Phase.Failed or Phase.Conflict or Phase.Unreachable ? "Amber" : "Soft");
        ServiceOwner.Text = job != null ? (lowMemoryRun ? T("AdaptiveOwner") : T("Managed")) : s.Identified ? T("External") :
            phase == Phase.Conflict ? T("PortOccupied") : T("LocalService");
        PowerButton.Content = job != null ? T("StopService") : s.Identified ? T("ExternalRunning") : T("StartService");
        PowerButton.IsEnabled = !acting && !exiting && !installing && (job != null ||
            (config != null && checkedPort && !s.Identified && phase is Phase.Offline or Phase.Failed));
        LowMemoryButton.Visibility = job == null && phase == Phase.Failed && canRetryLowMemory ? Visibility.Visible : Visibility.Collapsed;
        LowMemoryButton.IsEnabled = PowerButton.IsEnabled;
        FailureText.Text = s.Detail ?? fault;
        FailureBanner.Visibility = phase == Phase.Failed && FailureText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadButton.Visibility = job != null && ownedListener && s.Identified &&
            phase is Phase.Ready or Phase.Working or Phase.Unloaded or Phase.Sleeping ? Visibility.Visible : Visibility.Collapsed;
        LoadButton.IsEnabled = !acting && !exiting && phase != Phase.Working;
        LoadButton.Content = phase == Phase.Unloaded ? T("LoadModel") : T("UnloadModel");
        CopyEndpoint.IsEnabled = Endpoint != null;
        ApiAddress.Text = Endpoint == null ? "" : new Uri(Endpoint, "v1").AbsoluteUri;
        SaveButton.IsEnabled = config != null && dirty;
        ContextLabel.Text = s.Context > 0 && online ? T("LiveContext") : T("ConfiguredContext");
        int.TryParse(config?.Value("max-context"), out int configured);
        int context = s.Context is > 0 ? s.Context.Value : configured;
        ContextValue.Text = context > 0 ? context.ToString("N0") : "—";
        ConcurrencyValue.Text = s.Active is int a && s.Queued is int q ? $"{a} / {q}" : "—";
        SpeedValue.Text = s.LastSpeed is > 0 ? s.LastSpeed.Value.ToString("0.#") : "—";
        var elapsed = TimeSpan.FromSeconds(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (s.Started ?? 0)));
        UptimeValue.Text = s.Started == null ? "—" : elapsed.ToString(elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss");
        Caption hint = phase switch {
            Phase.Offline => T("OfflineHint"),
            Phase.Opening or Phase.Loading => T("LoadingHint"),
            Phase.Ready => T("ReadyHint"), Phase.Working => T("WorkingHint"),
            Phase.Unloaded => T("UnloadedHint"),
            Phase.Sleeping => T("SleepingHint"),
            Phase.Conflict => T("ConflictHint"), Phase.Failed => fault.En.Length > 0 ? fault : T("FailureHint"),
            _ => T("UnknownHint") };
        StatusMessage.Text = acting ? operation : DateTime.Now < noteUntil ? note : config == null && fault.En.Length > 0 ? fault : s.Detail ?? hint;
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
                Write(HardwareTime, T("SampleTime", DateTime.Now));
                Write(GpuName, gpu?.Name ?? T("NoGpuMetrics"));
                ShowUsage(VramNumbers, VramPct, VramBar, gpu?.Used, gpu?.Total);
                ShowUsage(RamNumbers, RamPct, RamBar, sample.RamTotal - sample.RamAvailable, sample.RamTotal);
                Write(GpuDetails, T("GpuMetrics", Display(gpu?.Util, "%"), Display(gpu?.Temp, " °C"), Display(gpu?.Power, " W")));
                var ramDetails = T("RamMetrics", Display(sample.RamAvailable, " GiB", "0.0"), Display(sample.Cpu, "%"));
                if (double.TryParse(config?.Value("ram-reserve-mib"), out var reserve) && sample.RamAvailable * 1024 < reserve)
                { ramDetails += T("BelowReserve"); RamDetails.Foreground = (Brush)FindResource("Amber"); }
                else RamDetails.Foreground = (Brush)FindResource("Muted");
                Write(RamDetails, ramDetails);
                await Task.Delay(3000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Write(HardwareTime, T("SampleFailed") + ex.Message);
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

    private void AddEvent(Caption message) => AppendLog([T("ConsoleEvent", DateTime.Now, message)]);
    private void AppendLog(IEnumerable<Caption> lines)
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
            AppendLog(lines.TakeLast(35).Select(line => (Caption)line));
            var errors = lines.Where(s => s.Contains("error:", StringComparison.OrdinalIgnoreCase)).ToArray();
            var error = errors.LastOrDefault(s => !s.Contains("no model passed its checks")) ?? errors.LastOrDefault();
            if (error == null) return;
            var budget = Regex.Match(error, @"--resident-budget-gib ([\d.]+) too high: ([\d.]+) GiB free, .*?max ([\d.]+)");
            if (budget.Success)
            {
                canRetryLowMemory = !lowMemoryRun;
                fault = T("BudgetExceeded", budget.Groups[2].Value, budget.Groups[3].Value, budget.Groups[1].Value);
                if (canRetryLowMemory) fault += T("BudgetRetry");
            }
            else fault = error;
        }
        catch (IOException) { }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (exiting || acting || installing) { Inform(T("OperationActive")); return; }
        if (dirty && MessageBox.Show(this, T("DiscardClose"), T("CloseTitle"),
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
