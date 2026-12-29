using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using CanStudio.Services;

namespace CanStudio;

public partial class MainWindow
{
    private static readonly GitHubUpdateService Updates = new(new HttpClient
    {
        Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 4 * 1024 * 1024
    });
    private DateTimeOffset? _lastUpToDateUtc;
    private bool _installStarting;
    private DesktopRelease? _availableUpdate;

    private async void OnUpdateStartup()
    {
        var boot = Environment.GetEnvironmentVariable("CANSTUDIO_UPDATE_BOOT");
        Environment.SetEnvironmentVariable("CANSTUDIO_UPDATE_BOOT", null);
        if (boot is not null)
        {
            try { using var signal = EventWaitHandle.OpenExisting(boot); signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }
        UpdateButton.ToolTip = $"当前 v{GitHubUpdateService.Current} · {GitHubUpdateService.Repository} · 右键设置启动检查";
        if (Environment.GetEnvironmentVariable("CANSTUDIO_UPDATE_ERROR") is string log)
        {
            Environment.SetEnvironmentVariable("CANSTUDIO_UPDATE_ERROR", null);
            MessageBox.Show(this, $"更新失败，已重新启动原版本。\n日志：{log}", "CANStudio 更新");
            return;
        }
        if (AutoUpdateMenu.IsChecked) await CheckForUpdatesAsync(false);
    }

    private void AutoUpdateMenu_Click(object sender, RoutedEventArgs e) => ScheduleSaveSettings();

    private async void UpdateButton_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(true);

    private bool BusyForUpdate => _session.Status.Connected || _session.Status.Running ||
        _periodicTimer?.IsEnabled == true || _advancedSendCts is not null || _singleAdvancedSending;

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_closing || !UpdateButton.IsEnabled) return;
        if (!GitHubUpdateService.ShouldCheck(interactive, _lastUpToDateUtc, DateTimeOffset.UtcNow)) return;
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "检查中…";
        var token = _lifetimeCts.Token;
        string? stage = null;
        try
        {
            var release = _availableUpdate = await Updates.CheckAsync(token);
            if (_closing) return;
            _lastUpToDateUtc = release is null ? DateTimeOffset.UtcNow : null;
            if (!interactive) return;
            if (release is null)
            {
                MessageBox.Show(this, $"当前 v{GitHubUpdateService.Current}，未找到更高的正式版本。", "检查更新");
                return;
            }
            if (BusyForUpdate) throw new InvalidOperationException("请先停止发送并断开设备，再安装新版。");
            var target = new DirectoryInfo(AppContext.BaseDirectory);
            if (target.Name != "win-x86" || target.Parent is null || !File.Exists(Path.Combine(target.FullName, "coreclr.dll")))
                throw new InvalidOperationException("仅支持在发布版 win-x86 目录内升级。");
            var message = $"v{GitHubUpdateService.Current} → v{release.Version}（{release.Size / 1048576.0:F1} MB）\n" +
                $"来源：GitHub · {GitHubUpdateService.Repository}\n\n确认后下载，校验通过后自动重启。请先导出需要保留的报文记录。\n将保留原程序目录作为备份。";
            if (MessageBox.Show(this, message, "下载并安装更新？", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

            stage = Path.Combine(target.Parent.FullName, ".canstudio-" + Guid.NewGuid().ToString("N"));
            UpdateButton.Content = "下载中…";
            var progress = new Progress<int>(percent =>
            {
                if (!UpdateButton.IsEnabled) UpdateButton.Content = percent == 100 ? "校验中…" : $"下载 {percent}%";
            });
            await Updates.StageAsync(release, stage, progress, token);
            token.ThrowIfCancellationRequested();
            if (BusyForUpdate || !_session.TryReserveUpdate())
                throw new InvalidOperationException("设备状态已变化，本次安装已取消。");
            try
            {
                _installStarting = true;
                IsEnabled = false;
                AppSettingsService.Save(CaptureCurrentSettings());
                await StartInstallerAsync(target, stage);
                stage = null;
            }
            catch
            {
                _session.CancelUpdateReservation();
                IsEnabled = true;
                throw;
            }
            finally { _installStarting = false; }
            Close();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            if (!_closing && interactive)
                MessageBox.Show(this, $"更新未完成：{ex.Message}", "CANStudio 更新", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            UpdateButton.Content = _availableUpdate is null ? "检查更新" : $"更新至 v{_availableUpdate.Version}";
            UpdateButton.IsEnabled = true;
            if (stage is not null && Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task StartInstallerAsync(DirectoryInfo target, string stage)
    {
        var id = Guid.NewGuid().ToString("N");
        var readyName = @"Local\CanStudioReady" + id;
        var bootName = @"Local\CanStudioBoot" + id;
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
        using var boot = new EventWaitHandle(false, EventResetMode.ManualReset, bootName);
        using var script = new StreamReader(typeof(MainWindow).Assembly.GetManifestResourceStream(
            "CanStudio.Services.InstallUpdate.ps1") ?? throw new InvalidOperationException("缺少安装组件。"));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = target.Parent!.FullName
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script.ReadToEnd());
        start.Environment["CANSTUDIO_UPDATE_PID"] = Environment.ProcessId.ToString();
        start.Environment["CANSTUDIO_UPDATE_TARGET"] = target.FullName;
        start.Environment["CANSTUDIO_UPDATE_STAGE"] = stage;
        start.Environment["CANSTUDIO_UPDATE_READY"] = readyName;
        start.Environment["CANSTUDIO_UPDATE_BOOT"] = bootName;
        using var installer = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装组件。");
        if (!await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(10))))
            throw new InvalidOperationException("安装组件未就绪，请检查 Windows PowerShell 是否可用。");
    }
}
