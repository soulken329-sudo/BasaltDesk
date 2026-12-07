using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;

namespace BasaltDesk;

public partial class MainWindow
{
    private string savedProxy = ReleaseUpdates.DefaultProxy;
    private bool checking;
    private UpdateItem? engineUpdate, modelUpdate;
    private ReleasePackage? installPackage;
    private bool installing;
    private Task? transferTask;
    private CancellationTokenSource? transferCancel;
    private readonly DownloadLimit speedLimit = new();

    private async Task WatchUpdatesAsync()
    {
        var ct = lifetime.Token;
        installPackage = EngineInstaller.LastDownload();
        if (installPackage != null && EngineInstaller.Tag(installPackage) == ModelConfig.EngineTag) installPackage = null;
        UpdateControls();
        try
        {
            if (File.Exists(ReleaseUpdates.SpeedFile))
                speedLimit.Set(DownloadLimit.Parse(File.ReadAllText(ReleaseUpdates.SpeedFile)));
            ShowSpeed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SpeedInput.Text = speedLimit.Display;
            SpeedFeedback.Text = "未能读取已保存的限速，当前使用 20 MB/s。";
        }
        try
        {
            if (File.Exists(ReleaseUpdates.ProxyFile)) savedProxy = File.ReadAllText(ReleaseUpdates.ProxyFile).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UpdateProxy.Text = savedProxy;
            UpdateCheckStatus.Text = "无法读取已保存的更新代理，请确认地址并点击保存。" + ex.Message;
            return;
        }
        UpdateProxy.Text = savedProxy;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await CheckUpdatesAsync(false);
                await Task.Delay(TimeSpan.FromDays(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async void CheckUpdatesClick(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(true);

    private void ShowSpeed()
    {
        SpeedInput.Text = speedLimit.Display;
        string active = speedLimit.BytesPerSecond == 0 ? "当前不限速" : $"当前上限 {speedLimit.Display} MB/s";
        SpeedFeedback.Text = $"{active}。可输入小数，0 为不限速，修改后点应用或按回车。";
    }

    private void SpeedKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplySpeedClick(sender, e);
    }

    private void ApplySpeedClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string input = SpeedInput.Text.Trim();
            long rate = DownloadLimit.Parse(input);
            Directory.CreateDirectory(Path.GetDirectoryName(ReleaseUpdates.SpeedFile)!);
            string temp = ReleaseUpdates.SpeedFile + ".tmp";
            File.WriteAllText(temp, input);
            File.Move(temp, ReleaseUpdates.SpeedFile, true);
            speedLimit.Set(rate);
            ShowSpeed();
        }
        catch (Exception ex) { SpeedFeedback.Text = ex.Message + " 当前上限仍为 " + speedLimit.Display + " MB/s。"; }
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (checking || transferCancel != null || installing || exiting) return;
        checking = true;
        var ct = lifetime.Token;
        string address = manual ? UpdateProxy.Text.Trim() : savedProxy;
        if (installPackage != null && !EngineInstaller.OnDisk(installPackage)) installPackage = null;
        engineUpdate = modelUpdate = null;
        NavUpdates.Content = "版本更新";
        UpdateControls();
        try
        {
            using var remote = new ReleaseUpdates(address);
            if (manual && address != savedProxy)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ReleaseUpdates.ProxyFile)!);
                string temp = ReleaseUpdates.ProxyFile + ".tmp";
                File.WriteAllText(temp, address);
                File.Move(temp, ReleaseUpdates.ProxyFile, true);
                savedProxy = address;
            }
            UpdateCheckStatus.Text = "正通过 " + address + " 检查更新…";
            EngineUpdateText.Text = "正在检查 GitHub 稳定版…";
            ModelUpdateText.Text = "正在检查 Hugging Face 模型包…";
            string? installed = null;
            try { installed = await ReleaseUpdates.InstalledEngineAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            ct.ThrowIfCancellationRequested();
            EngineVersionText.Text = "BASALT ENGINE  /  " + (installed ?? "版本未知");
            var engine = ReadSourceAsync(() => remote.EngineAsync(installed, ct), ct);
            var model = ReadSourceAsync(() => remote.ModelAsync(config?.ModelPath, ct), ct);
            await Task.WhenAll(engine, model);
            (engineUpdate, bool engineOk) = await engine;
            (modelUpdate, bool modelOk) = await model;
            if (engineUpdate.Download is { } local && EngineInstaller.OnDisk(local))
            {
                installPackage = local;
                EngineInstaller.Remember(local);
            }
            if (installPackage != null && Version.TryParse(installed?.TrimStart('v'), out var current)
                && Version.Parse(EngineInstaller.Tag(installPackage)[1..]) <= current) installPackage = null;
            EngineUpdateText.Text = engineUpdate.Text;
            ModelUpdateText.Text = modelUpdate.Text;
            int count = (engineUpdate.Download != null ? 1 : 0) + (modelUpdate.Download != null ? 1 : 0);
            NavUpdates.Content = count > 0 ? $"版本更新 · {count}" : "版本更新";
            string result = engineOk && modelOk ? "已完成检查" : "部分来源未能检查，请确认代理后重试";
            UpdateCheckStatus.Text = $"{DateTime.Now:MM-dd HH:mm}   {result}   ·   {address}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            EngineUpdateText.Text = ModelUpdateText.Text = "尚未取得版本信息";
            UpdateCheckStatus.Text = ex.Message;
        }
        finally { checking = false; UpdateControls(); }
    }

    private static async Task<(UpdateItem Item, bool Ok)> ReadSourceAsync(Func<Task<UpdateItem>> read, CancellationToken ct)
    {
        try { return (await read(), true); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (new UpdateItem("检查失败 · " + NetworkError(ex)), false);
        }
    }

    private static string NetworkError(Exception ex) => ex switch
    {
        OperationCanceledException => "代理连接或传输超时，请重试。",
        HttpRequestException { StatusCode: { } code } => $"远端返回 HTTP {(int)code}，请检查代理或稍后重试。",
        HttpRequestException => "无法通过指定代理连接，请检查代理地址和代理程序。",
        _ => ex.Message
    };

    private void UpdateControls()
    {
        bool idle = !checking && transferCancel == null && !installing && !exiting;
        CheckUpdatesButton.IsEnabled = UpdateProxy.IsEnabled = idle;
        SpeedInput.IsEnabled = ApplySpeed.IsEnabled = !installing;
        DownloadEngine.IsEnabled = idle && engineUpdate?.Download != null;
        DownloadModel.IsEnabled = idle && modelUpdate?.Download != null;
        DownloadEngine.Content = engineUpdate?.Download is { } e ? $"下载引擎 · {e.DisplaySize}" : "下载引擎";
        DownloadModel.Content = modelUpdate?.Download is { } m ? $"下载模型 · {m.DisplaySize}" : "下载模型";
        DownloadEngine.Visibility = installPackage != null && installPackage == engineUpdate?.Download ? Visibility.Collapsed : Visibility.Visible;
        UpdateInstallControl();
    }

    private void UpdateInstallControl()
    {
        bool available = installPackage != null;
        InstallEngine.Visibility = InstallHint.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        bool offline = job == null && checkedPort && snapshot.Phase is Phase.Offline or Phase.Failed;
        InstallEngine.Content = installing ? "正在安装…" : "安装 " + EngineInstaller.Tag(installPackage!);
        InstallEngine.IsEnabled = offline && !checking && !installing && !acting && !exiting && transferCancel == null;
        InstallHint.Text = installing ? "安装成功后，控制台和启动脚本会使用新版引擎。" :
            offline ? "安装包已就绪。安装前会重新校验文件，并保留上一版引擎。" : "安装包已就绪，请先停止模型服务再安装。";
    }

    private async void InstallEngineClick(object sender, RoutedEventArgs e)
    {
        if (installPackage is not { } package || installing || checking || transferCancel != null || acting || exiting) return;
        if (!EngineInstaller.OnDisk(package))
        {
            installPackage = null;
            TransferText.Text = "安装包已移走或大小有变化，请重新下载引擎。";
            await CheckUpdatesAsync(false);
            return;
        }
        if (job != null || Endpoint is not { } endpoint) { TransferText.Text = "请先停止模型服务，并确认配置可用。"; return; }
        void CheckIdle()
        {
            if (LocalPort.Listener(endpoint) != null) throw new IOException($"端口 {endpoint.Port} 正在使用，请先停止模型服务再安装。");
        }
        installing = true;
        UpdateControls();
        Render();
        try
        {
            var progress = new Progress<string>(s => { if (installing) TransferText.Text = s; });
            await Task.Run(() => EngineInstaller.InstallAsync(package, savedProxy, speedLimit, CheckIdle, progress, lifetime.Token));
            string version = EngineInstaller.Tag(package);
            installPackage = null;
            engineUpdate = null;
            EngineVersionText.Text = "BASALT ENGINE  /  " + version;
            TransferText.Text = $"已安装 {version}，下次启动服务即使用新版。";
            AddEvent(TransferText.Text);
        }
        catch (Exception ex) { TransferText.Text = "安装未完成 · " + ex.Message; AddEvent(TransferText.Text); }
        finally { installing = false; UpdateControls(); Render(); }
        if (installPackage == null) await CheckUpdatesAsync(false);
    }

    private async void DownloadClick(object sender, RoutedEventArgs e)
    {
        if (checking || transferCancel != null || installing || exiting) return;
        var package = (sender == DownloadEngine ? engineUpdate : modelUpdate)?.Download;
        if (package == null) return;
        if (UpdateProxy.Text.Trim() != savedProxy) { UpdateCheckStatus.Text = "代理地址已编辑，请先点击「保存并检查」。"; return; }
        transferTask = TransferAsync(package);
        await transferTask;
    }

    private async Task TransferAsync(ReleasePackage package)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        transferCancel = cancel;
        UpdateControls();
        PauseTransfer.Visibility = TransferBar.Visibility = Visibility.Visible;
        PauseTransfer.IsEnabled = true;
        TransferBar.Value = 0;
        TransferText.Text = $"正通过 {savedProxy} 下载 {package.Name}…";
        try
        {
            using var remote = new ReleaseUpdates(savedProxy);
            var progress = new Progress<TransferProgress>(p =>
            {
                if (transferCancel != cancel) return;
                TransferBar.Value = 100d * p.Bytes / p.Total;
                TransferText.Text = p.Verifying ? $"{package.Name}   ·   正在校验 SHA-256…" :
                    $"{package.Name}   ·   {TransferBar.Value:0.0}%   ·   {p.Bytes / 1048576d:N1} / {p.Total / 1048576d:N1} MiB"
                    + (p.SpeedMBps is double speed ? $"   ·   {speed:0.##} MB/s" : "");
            });
            string path = await Task.Run(() => remote.DownloadAsync(package, speedLimit, progress, cancel.Token));
            if (package == engineUpdate?.Download)
            {
                installPackage = package;
                EngineInstaller.Remember(package);
            }
            TransferText.Text = "下载完成，SHA-256 校验通过。" + Environment.NewLine + path;
            TransferBar.Value = 100;
            AddEvent("更新包已通过校验：" + package.Name);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            TransferText.Text = "下载已暂停。再次点击下载按钮可继续。";
        }
        catch (Exception ex) { TransferText.Text = "下载未完成 · " + NetworkError(ex); }
        finally
        {
            transferCancel = null;
            PauseTransfer.Visibility = Visibility.Collapsed;
            UpdateControls();
        }
    }

    private void PauseTransferClick(object sender, RoutedEventArgs e)
    {
        PauseTransfer.IsEnabled = false;
        transferCancel?.Cancel();
    }

    private void OpenUpdatesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ReleaseUpdates.DownloadRoot);
            Process.Start(new ProcessStartInfo(ReleaseUpdates.DownloadRoot) { UseShellExecute = true });
        }
        catch (Exception ex) { TransferText.Text = ex.Message; }
    }
}
