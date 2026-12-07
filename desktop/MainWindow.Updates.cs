using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;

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
            Write(SpeedFeedback, T("SpeedReadFailed"));
        }
        try
        {
            if (File.Exists(ReleaseUpdates.ProxyFile)) savedProxy = File.ReadAllText(ReleaseUpdates.ProxyFile).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UpdateProxy.Text = savedProxy;
            Write(UpdateCheckStatus, T("ProxyReadFailed") + ex.Message);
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
        Caption active = speedLimit.BytesPerSecond == 0 ? T("Unlimited") : T("CurrentLimit", speedLimit.Display);
        Write(SpeedFeedback, T("LimitHelp", active));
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
        catch (Exception ex) { Write(SpeedFeedback, ex.Message + T("LimitUnchanged", speedLimit.Display)); }
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (checking || transferCancel != null || installing || exiting) return;
        checking = true;
        var ct = lifetime.Token;
        string address = manual ? UpdateProxy.Text.Trim() : savedProxy;
        if (installPackage != null && !EngineInstaller.OnDisk(installPackage)) installPackage = null;
        engineUpdate = modelUpdate = null;
        Write(NavUpdates, T("Updates"));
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
            Write(UpdateCheckStatus, T("CheckingVia", address));
            Write(EngineUpdateText, T("CheckingGitHub"));
            Write(ModelUpdateText, T("CheckingHF"));
            string? installed = null;
            try { installed = await ReleaseUpdates.InstalledEngineAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            ct.ThrowIfCancellationRequested();
            Write(EngineVersionText, "BASALT ENGINE  /  " + (installed is { } tag ? (Caption)tag : T("UnknownVersion")));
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
            Write(EngineUpdateText, engineUpdate.Text);
            Write(ModelUpdateText, modelUpdate.Text);
            int count = (engineUpdate.Download != null ? 1 : 0) + (modelUpdate.Download != null ? 1 : 0);
            Write(NavUpdates, count > 0 ? T("UpdateCount", count) : T("Updates"));
            Caption result = engineOk && modelOk ? T("CheckComplete") : T("CheckPartial");
            Write(UpdateCheckStatus, $"{DateTime.Now:MM-dd HH:mm}   " + result + "   ·   " + address);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Write(EngineUpdateText, T("NoReleaseInfo"));
            Write(ModelUpdateText, T("NoReleaseInfo"));
            Write(UpdateCheckStatus, ex.Message);
        }
        finally { checking = false; UpdateControls(); }
    }

    private static async Task<(UpdateItem Item, bool Ok)> ReadSourceAsync(Func<Task<UpdateItem>> read, CancellationToken ct)
    {
        try { return (await read(), true); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (new UpdateItem(T("CheckFailed") + NetworkError(ex)), false);
        }
    }

    private static Caption NetworkError(Exception ex) => ex switch
    {
        OperationCanceledException => T("ProxyTimeout"),
        HttpRequestException { StatusCode: { } code } => T("RemoteHttp", (int)code),
        HttpRequestException => T("ProxyUnreachable"),
        _ => ex.Message
    };

    private void UpdateControls()
    {
        bool idle = !checking && transferCancel == null && !installing && !exiting;
        CheckUpdatesButton.IsEnabled = UpdateProxy.IsEnabled = idle;
        SpeedInput.IsEnabled = ApplySpeed.IsEnabled = !installing;
        DownloadEngine.IsEnabled = idle && engineUpdate?.Download != null;
        DownloadModel.IsEnabled = idle && modelUpdate?.Download != null;
        Write(DownloadEngine, engineUpdate?.Download is { } e ? T("DownloadEngineSize", e.DisplaySize) : T("DownloadEngine"));
        Write(DownloadModel, modelUpdate?.Download is { } m ? T("DownloadModelSize", m.DisplaySize) : T("DownloadModel"));
        DownloadEngine.Visibility = installPackage != null && installPackage == engineUpdate?.Download ? Visibility.Collapsed : Visibility.Visible;
        UpdateInstallControl();
    }

    private void UpdateInstallControl()
    {
        bool available = installPackage != null;
        InstallEngine.Visibility = InstallHint.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        bool offline = job == null && checkedPort && snapshot.Phase is Phase.Offline or Phase.Failed;
        Write(InstallEngine, installing ? T("Installing") : T("InstallVersion") + EngineInstaller.Tag(installPackage!));
        InstallEngine.IsEnabled = offline && !checking && !installing && !acting && !exiting && transferCancel == null;
        Write(InstallHint, installing ? T("InstallerBusy") :
            offline ? T("InstallerReady") : T("StopToInstall"));
    }

    private async void InstallEngineClick(object sender, RoutedEventArgs e)
    {
        if (installPackage is not { } package || installing || checking || transferCancel != null || acting || exiting) return;
        if (!EngineInstaller.OnDisk(package))
        {
            installPackage = null;
            Write(TransferText, T("PackageMoved"));
            await CheckUpdatesAsync(false);
            return;
        }
        if (job != null || Endpoint is not { } endpoint) { Write(TransferText, T("StopAndCheckConfig")); return; }
        void CheckIdle()
        {
            if (LocalPort.Listener(endpoint) != null) throw new IOException(T("InstallPortBusy", endpoint.Port));
        }
        installing = true;
        UpdateControls();
        Render();
        try
        {
            var progress = new Progress<Caption>(s => { if (installing) Write(TransferText, s); });
            await Task.Run(() => EngineInstaller.InstallAsync(package, savedProxy, speedLimit, CheckIdle, progress, lifetime.Token));
            string version = EngineInstaller.Tag(package);
            installPackage = null;
            engineUpdate = null;
            Write(EngineVersionText, "BASALT ENGINE  /  " + version);
            var message = T("InstalledVersion", version);
            Write(TransferText, message);
            AddEvent(message);
        }
        catch (Exception ex)
        {
            var message = T("InstallFailed") + ex.Message;
            Write(TransferText, message);
            AddEvent(message);
        }
        finally { installing = false; UpdateControls(); Render(); }
        if (installPackage == null) await CheckUpdatesAsync(false);
    }

    private async void DownloadClick(object sender, RoutedEventArgs e)
    {
        if (checking || transferCancel != null || installing || exiting) return;
        var package = (sender == DownloadEngine ? engineUpdate : modelUpdate)?.Download;
        if (package == null) return;
        if (UpdateProxy.Text.Trim() != savedProxy) { Write(UpdateCheckStatus, T("UnsavedProxy")); return; }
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
        Write(TransferText, T("DownloadVia", savedProxy, package.Name));
        try
        {
            using var remote = new ReleaseUpdates(savedProxy);
            var progress = new Progress<TransferProgress>(p =>
            {
                if (transferCancel != cancel) return;
                TransferBar.Value = 100d * p.Bytes / p.Total;
                Write(TransferText, p.Verifying ? T("CheckingHash", package.Name) :
                    $"{package.Name}   ·   {TransferBar.Value:0.0}%   ·   {p.Bytes / 1048576d:N1} / {p.Total / 1048576d:N1} MiB"
                    + (p.SpeedMBps is double speed ? $"   ·   {speed:0.##} MB/s" : ""));
            });
            string path = await Task.Run(() => remote.DownloadAsync(package, speedLimit, progress, cancel.Token));
            if (package == engineUpdate?.Download)
            {
                installPackage = package;
                EngineInstaller.Remember(package);
            }
            Write(TransferText, T("DownloadVerified") + Environment.NewLine + path);
            TransferBar.Value = 100;
            AddEvent(T("VerifiedPackage") + package.Name);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Write(TransferText, T("DownloadPaused"));
        }
        catch (Exception ex) { Write(TransferText, T("DownloadFailed") + NetworkError(ex)); }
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
        catch (Exception ex) { Write(TransferText, ex.Message); }
    }
}
