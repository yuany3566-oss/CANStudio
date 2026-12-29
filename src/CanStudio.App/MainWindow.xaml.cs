using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CanStudio.Collections;
using CanStudio.Models;
using CanStudio.Services;
using Microsoft.Win32;

namespace CanStudio;

public partial class MainWindow : Window
{
    private const int UiFrameLimit = 10_000;
    private const int UiTrimSlack = 500;
    private const int SmallBatchThreshold = 64;
    private const int PendingFrameLimit = 10_000;
    private readonly RingBuffer<CanFrame> _allFrames = new(UiFrameLimit);
    private readonly BatchObservableCollection<CanFrame> _visibleFrames = new();
    private readonly List<CanFrame> _drainBuffer = new(512);
    private readonly List<CanFrame> _matchedBuffer = new(512);
    private readonly CanSessionService _session = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _settingsSaveTimer;
    private readonly Queue<CanFrame> _pendingFrames = new();
    private readonly object _pendingLock = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private long _droppedPendingFrames;
    private AiApiServer? _apiServer;
    private ScrollViewer? _framesScrollViewer;
    private DispatcherTimer? _periodicTimer;
    private CancellationTokenSource? _advancedSendCts;
    private bool _singleAdvancedSending;
    private DateTime _lastCountersUpdateUtc = DateTime.MinValue;
    private DateTime _lastDropWarningUtc = DateTime.MinValue;
    private long _lastDisplayedRxCount = -1;
    private long _lastDisplayedTxCount = -1;
    private int _lastDisplayedVisibleCount = -1;
    private string _searchFilter = string.Empty;
    private readonly AdvancedFilterService _filter = new();
    private readonly List<AdvancedFilterItem> _savedFilters = [];
    private readonly HashSet<AdvancedFilterItem> _suggestedFilters = [];
    private bool _darkMode;
    private bool _advancedFilterEnabled;
    private bool _hideTxFrames;
    private bool _hideRxFrames;
    private bool _curveMode;
    private bool _curvePaused;
    private bool _curveSyncing;
    private bool _curveUsePointAxis;
    private DbcDatabase? _dbcDatabase;
    private bool _dbcEnabled;
    private string? _dbcFilePath;
    private DateTimeOffset? _curveEpoch;
    private double _curveViewStart;
    private double _curveViewEnd = Controls.CurvePlotSurface.LiveWindowSeconds;
    private bool _closing;
    private bool _restoreMaximized;
    private int? _preferredDeviceIndex;
    private string? _preferredDeviceSerial;
    private readonly List<CurveSeriesData> _curveSeriesData = [];

    public ObservableCollection<CurveSeriesConfig> CurveItems { get; } = [];
    public ObservableCollection<DbcMessage> DbcMessages { get; } = [];
    public ObservableCollection<DbcSendSignalItem> DbcSendSignals { get; } = [];

    public sealed class DbcSendSignalItem : INotifyPropertyChanged
    {
        private string _valueText = "0";
        public required DbcSignal Signal { get; init; }
        public string Name => Signal.Name;
        public string Unit => Signal.Unit;
        public string RangeText => Signal.RangeText;
        public string FormatInfo => $"{Signal.DataTypeText} · {(Signal.IsLittleEndian ? "Intel" : "Motorola")}";
        public string Hint => !string.IsNullOrWhiteSpace(Signal.ValueTableSummary) ? Signal.ValueTableSummary : Signal.Comment;
        public string ValueText
        {
            get => _valueText;
            set { if (_valueText != value) { _valueText = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ValueText))); } }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public ObservableCollection<AdvancedSendItem> AdvancedItems { get; } =
    [
        new() { Sequence = 1, Enabled = true, FrameFormat = "标准帧", FrameType = "数据帧", Id = "123", Data = "00 01 02 03 04 05 06 07", Note = "示例标准帧" },
        new() { Sequence = 2, Enabled = false, FrameFormat = "扩展帧", FrameType = "数据帧", Id = "0CFF2711", Data = "11 12 13 14 15 16 17 18", Note = "示例扩展帧" }
    ];
    public IReadOnlyList<string> FrameFormats { get; } = ["标准帧", "扩展帧"];
    public IReadOnlyList<string> FrameTypes { get; } = ["数据帧", "远程帧"];
    public ObservableCollection<AdvancedFilterItem> AdvancedFilterItems { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        DriverCombo.SelectedIndex = 0;
        ChannelCombo.SelectedIndex = 0;
        foreach (var bitrate in new[] { 1_000_000, 800_000, 666_000, 500_000, 400_000, 250_000, 200_000, 125_000, 100_000, 80_000, 50_000, 40_000, 20_000, 10_000, 5_000 })
            BitrateCombo.Items.Add(new ComboBoxItem { Content = $"{bitrate / 1000} kbit/s", Tag = bitrate });
        BitrateCombo.SelectedIndex = 7;
        CurvePlot.ViewRangeChangedManually += CurvePlot_ViewRangeChangedManually;
        CurveTimeline.RegionChanged += CurveTimeline_RegionChanged;
        LoadApplicationSettings();
        ChannelCombo.SelectionChanged += (_, _) => ScheduleSaveSettings();
        BitrateCombo.SelectionChanged += (_, _) => ScheduleSaveSettings();
        DeviceCombo.SelectionChanged += (_, _) => ScheduleSaveSettings();
        ListenOnlyCheck.Checked += (_, _) => ScheduleSaveSettings();
        ListenOnlyCheck.Unchecked += (_, _) => ScheduleSaveSettings();
        AutoScrollCheck.Checked += (_, _) => ScheduleSaveSettings();
        AutoScrollCheck.Unchecked += (_, _) => ScheduleSaveSettings();
        PauseDisplayCheck.Checked += (_, _) => ScheduleSaveSettings();
        PauseDisplayCheck.Unchecked += (_, _) => ScheduleSaveSettings();

        FramesGrid.ItemsSource = _visibleFrames;
        _session.FramesReceived += Session_FramesReceived;
        _session.StatusChanged += Session_StatusChanged;
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, UiTimer_Tick, Dispatcher);
        _settingsSaveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, SettingsSaveTimer_Tick, Dispatcher);
        Loaded += MainWindow_Loaded;
        ContentRendered += MainWindow_ContentRendered;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var dbcCallbacks = new DbcApiCallbacks(
                GetState: () => (_dbcDatabase, _dbcEnabled),
                Load: (path, enable) => Dispatcher.Invoke(() =>
                {
                    var db = DbcService.LoadFile(path);
                    ApplyLoadedDbc(db, path, enable, notify: true);
                    ScheduleSaveSettings();
                    return (db, _dbcEnabled);
                }),
                SetEnabled: enabled => Dispatcher.Invoke(() =>
                {
                    _dbcEnabled = enabled && _dbcDatabase is not null;
                    UpdateDbcUiState();
                    RecomputeAllFramesDbc();
                    ScheduleSaveSettings();
                    return (_dbcDatabase, _dbcEnabled);
                }),
                Clear: () => Dispatcher.Invoke(() => ClearDbcButton_Click(this, new RoutedEventArgs())));
            _apiServer = new AiApiServer(_session, dbcCallbacks: dbcCallbacks);
            await _apiServer.StartAsync(_lifetimeCts.Token);
            SetStatus("AI API 已启动，Codex 可实时访问 CAN 数据");
            await ScanSelectedDriverAsync();
        }
        catch (Exception ex) { SetStatus($"启动提示：{ex.Message}", true); }
    }

    private void MainWindow_ContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= MainWindow_ContentRendered;
        OnUpdateStartup();
        if (_restoreMaximized) WindowState = WindowState.Maximized;
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_installStarting) { e.Cancel = true; return; }
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _settingsSaveTimer.Stop();
        SaveApplicationSettings();
        _lifetimeCts.Cancel();
        _uiTimer.Stop();
        _periodicTimer?.Stop();
        _advancedSendCts?.Cancel();
        try
        {
            if (_apiServer is not null) await _apiServer.DisposeAsync();
            await _session.DisposeAsync();
        }
        catch { }
        finally { Close(); }
    }

    private void Session_FramesReceived(object? sender, IReadOnlyList<CanFrame> frames)
    {
        if (frames.Count == 0) return;
        lock (_pendingLock)
        {
            if (frames.Count >= PendingFrameLimit)
            {
                _droppedPendingFrames += _pendingFrames.Count + (frames.Count - PendingFrameLimit);
                _pendingFrames.Clear();
                for (var i = frames.Count - PendingFrameLimit; i < frames.Count; i++)
                    _pendingFrames.Enqueue(frames[i]);
                return;
            }
            var overflow = _pendingFrames.Count + frames.Count - PendingFrameLimit;
            if (overflow > 0)
            {
                for (var i = 0; i < overflow; i++) _pendingFrames.Dequeue();
                _droppedPendingFrames += overflow;
            }
            for (var i = 0; i < frames.Count; i++)
                _pendingFrames.Enqueue(frames[i]);
        }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        UpdateBusCounters();
        if (PauseDisplayCheck.IsChecked == true) return;

        _drainBuffer.Clear();
        long droppedFrames;
        lock (_pendingLock)
        {
            while (_pendingFrames.Count > 0) _drainBuffer.Add(_pendingFrames.Dequeue());
            droppedFrames = _droppedPendingFrames;
            _droppedPendingFrames = 0;
        }
        if (droppedFrames > 0)
        {
            var now = DateTime.UtcNow;
            if (now - _lastDropWarningUtc >= TimeSpan.FromMilliseconds(500))
            {
                _lastDropWarningUtc = now;
                SetStatus($"待显示队列已满，已丢弃 {droppedFrames:N0} 条最旧帧；CAN 接收未中断。", true);
            }
        }
        if (_drainBuffer.Count == 0) return;

        var hasFilter = HasActiveFilter;
        _matchedBuffer.Clear();
        var curveUpdated = false;
        for (var i = 0; i < _drainBuffer.Count; i++)
        {
            var frame = _drainBuffer[i];
            if (_dbcEnabled && _dbcDatabase is not null)
                ApplyDbcDecode(frame);
            _allFrames.Add(frame);
            if (!hasFilter || FilterFrame(frame)) _matchedBuffer.Add(frame);
            if (!_curvePaused && ProcessFrameForCurves(frame)) curveUpdated = true;
        }
        _drainBuffer.Clear();
        if (_curveMode && curveUpdated) RefreshCurveView();
        if (_matchedBuffer.Count == 0) return;

        var autoScroll = AutoScrollCheck.IsChecked == true;
        if (_matchedBuffer.Count <= SmallBatchThreshold &&
            _visibleFrames.Count + _matchedBuffer.Count <= UiFrameLimit + UiTrimSlack)
        {
            for (var i = 0; i < _matchedBuffer.Count; i++)
                _visibleFrames.Add(_matchedBuffer[i]);
        }
        else
        {
            var scrollViewer = autoScroll ? null : GetFramesScrollViewer();
            var savedOffset = scrollViewer?.VerticalOffset ?? 0;
            var removedCount = _visibleFrames.AppendAndTrim(_matchedBuffer, UiFrameLimit);
            if (!autoScroll && scrollViewer is not null && removedCount > 0)
            {
                var targetOffset = Math.Max(0, savedOffset - removedCount);
                Dispatcher.InvokeAsync(() => scrollViewer.ScrollToVerticalOffset(targetOffset), DispatcherPriority.Loaded);
            }
        }
        _matchedBuffer.Clear();

        UpdateVisibleCount();
        if (autoScroll && _visibleFrames.Count > 0)
            FramesGrid.ScrollIntoView(_visibleFrames[^1]);
    }

    private void Session_StatusChanged(object? sender, SessionStatus status) => Dispatcher.InvokeAsync(() => UpdateStatus(status));

    private void UpdateBusCounters(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastCountersUpdateUtc < TimeSpan.FromMilliseconds(100)) return;
        _lastCountersUpdateUtc = now;
        var status = _session.Status;
        if (status.Received != _lastDisplayedRxCount)
        {
            _lastDisplayedRxCount = status.Received;
            RxCountText.Text = status.Received.ToString("N0");
        }
        if (status.Sent != _lastDisplayedTxCount)
        {
            _lastDisplayedTxCount = status.Sent;
            TxCountText.Text = status.Sent.ToString("N0");
        }
    }

    private void UpdateStatus(SessionStatus status)
    {
        ConnectionDot.Background = status.Connected ? FindBrush("SuccessBrush") : FindBrush("TextMutedBrush");
        ConnectionSummary.Text = status.Connected ? $"{status.Driver} · 设备 {status.DeviceIndex} · CAN {status.Channel + 1} · {status.Bitrate / 1000} kbit/s" : "未连接设备";
        _lastDisplayedRxCount = status.Received;
        _lastDisplayedTxCount = status.Sent;
        RxCountText.Text = status.Received.ToString("N0");
        TxCountText.Text = status.Sent.ToString("N0");
        ConnectButton.Content = status.Connected ? "断开设备" : "连接设备";
        ConnectButton.Background = status.Connected ? FindBrush("DangerBrush") : FindBrush("AccentBrush");
        CurveConnectButton.Content = ConnectButton.Content;
        CurveConnectButton.Background = ConnectButton.Background;
        CurveConnectButton.BorderBrush = ConnectButton.Background;
        StartButton.IsEnabled = status.Connected && !status.Running;
        StopButton.IsEnabled = status.Running;
        SendButton.IsEnabled = status.Connected;
        PeriodicButton.IsEnabled = status.Connected;
        AdvancedSendButton.IsEnabled = status.Connected && _advancedSendCts is null;
        DbcSendButton.IsEnabled = status.Connected && DbcMessageCombo.SelectedItem is DbcMessage;
        ScanButton.IsEnabled = !status.Connected;
        if (!status.Connected)
        {
            _periodicTimer?.Stop();
            _advancedSendCts?.Cancel();
        }
        if (!string.IsNullOrWhiteSpace(status.Error)) SetStatus(status.Error, true);
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e) => await ScanSelectedDriverAsync();
    private async void DriverCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) await ScanSelectedDriverAsync();
    }

    private async Task ScanSelectedDriverAsync()
    {
        try
        {
            ScanButton.IsEnabled = false;
            SetStatus("正在扫描设备…");
            var devices = await _session.ScanAsync(SelectedDriver(), _lifetimeCts.Token);
            DeviceCombo.ItemsSource = devices;
            var matchIndex = -1;
            if (!string.IsNullOrEmpty(_preferredDeviceSerial))
                matchIndex = devices.ToList().FindIndex(d => string.Equals(d.SerialNumber, _preferredDeviceSerial, StringComparison.OrdinalIgnoreCase));
            if (matchIndex < 0 && _preferredDeviceIndex.HasValue)
                matchIndex = devices.ToList().FindIndex(d => d.Index == _preferredDeviceIndex.Value);
            DeviceCombo.SelectedIndex = matchIndex >= 0 ? matchIndex : (devices.Count > 0 ? 0 : -1);
            SetStatus(devices.Count > 0 ? $"找到 {devices.Count} 个设备" : "未发现设备");
        }
        catch (Exception ex)
        {
            DeviceCombo.ItemsSource = Array.Empty<CanDevice>();
            SetStatus(ex.Message, true);
        }
        finally { ScanButton.IsEnabled = true; }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ConnectButton.IsEnabled = false;
            CurveConnectButton.IsEnabled = false;
            if (_session.Status.Connected)
            {
                await _session.DisconnectAsync(_lifetimeCts.Token);
                SetStatus("设备已断开");
                return;
            }
            var deviceIndex = DeviceCombo.SelectedItem is CanDevice device ? device.Index : 0;
            var channel = Convert.ToInt32(((ComboBoxItem)ChannelCombo.SelectedItem).Tag, CultureInfo.InvariantCulture);
            var bitrate = Convert.ToInt32(((ComboBoxItem)BitrateCombo.SelectedItem).Tag, CultureInfo.InvariantCulture);
            await _session.ConnectAsync(new CanConnectionSettings(SelectedDriver(), deviceIndex, channel, bitrate, ListenOnlyCheck.IsChecked == true), _lifetimeCts.Token);
            await _session.StartAsync(_lifetimeCts.Token);
            SetStatus("设备已连接，正在接收 CAN 数据");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        finally { ConnectButton.IsEnabled = true; CurveConnectButton.IsEnabled = true; }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        try { await _session.StartAsync(_lifetimeCts.Token); SetStatus("CAN 接收已开始"); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        try { await _session.StopAsync(_lifetimeCts.Token); SetStatus("CAN 接收已停止"); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private async void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        await _session.ClearAsync(_lifetimeCts.Token);
        _allFrames.Clear();
        _visibleFrames.Clear();
        ClearAllCurveSamples();
        lock (_pendingLock)
        {
            _pendingFrames.Clear();
            _droppedPendingFrames = 0;
        }
        UpdateVisibleCount();
        SetStatus("帧列表和计数器已清空");
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "CSV 日志 (*.csv)|*.csv", FileName = $"CAN_{DateTime.Now:yyyyMMdd_HHmmss}.csv" };
        if (dialog.ShowDialog(this) != true) return;
        var snapshot = _allFrames.ToArray();
        try { await CsvLogService.SaveAsync(dialog.FileName, snapshot, _lifetimeCts.Token); SetStatus($"已保存 {snapshot.Length:N0} 帧到 {dialog.FileName}"); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendCurrentFrameAsync();

    private async Task SendCurrentFrameAsync()
    {
        try
        {
            var request = ParseSendRequest();
            await _session.SendAsync(request, _lifetimeCts.Token);
            SetStatus($"已发送 {FormatId(request.Id, request.Extended)}  [{request.Data.Length}]  {string.Join(" ", request.Data.Select(x => x.ToString("X2")))}");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void PeriodicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_periodicTimer?.IsEnabled == true)
        {
            _periodicTimer.Stop();
            PeriodicButton.Content = "周期发送";
            PeriodicButton.Background = FindBrush("SurfaceAltBrush");
            SetStatus("周期发送已停止");
            return;
        }
        if (!int.TryParse(IntervalTextBox.Text, out var interval) || interval < 10)
        {
            SetStatus("周期发送间隔不能小于 10 ms。", true);
            return;
        }
        try { _ = ParseSendRequest(); }
        catch (Exception ex) { SetStatus(ex.Message, true); return; }
        _periodicTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(interval) };
        _periodicTimer.Tick += async (_, _) => await SendCurrentFrameAsync();
        _periodicTimer.Start();
        PeriodicButton.Content = "停止周期";
        PeriodicButton.Background = FindBrush("DangerBrush");
        SetStatus($"周期发送已启动，间隔 {interval} ms");
    }

    private SendFrameRequest ParseSendRequest()
    {
        return ParseFrame(SendIdTextBox.Text, SendDataTextBox.Text, ExtendedCheck.IsChecked == true, RemoteCheck.IsChecked == true);
    }

    private static SendFrameRequest ParseFrame(string idValue, string dataValue, bool extended, bool remote)
    {
        var idText = idValue.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(idText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) throw new FormatException("帧 ID 不是有效的十六进制数。");
        var bytes = dataValue.Split([' ', ',', '-', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => byte.Parse(value.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        if (bytes.Length > 8) throw new FormatException("经典 CAN 每帧最多包含 8 个数据字节。");
        return new SendFrameRequest(id, bytes, extended, remote);
    }

    private void AddAdvancedRow_Click(object sender, RoutedEventArgs e)
    {
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (AdvancedGrid.SelectedItem is not AdvancedSendItem selectedItem) return;
        if (AdvancedItems.Count >= 999)
        {
            SetStatus("高级发送列表最多支持 999 行。", true);
            return;
        }

        var selectedIndex = AdvancedItems.IndexOf(selectedItem);
        var copy = new AdvancedSendItem
        {
            Enabled = selectedItem.Enabled,
            FrameFormat = selectedItem.FrameFormat,
            FrameType = selectedItem.FrameType,
            Id = selectedItem.Id,
            Data = selectedItem.Data,
            Note = selectedItem.Note
        };
        AdvancedItems.Insert(selectedIndex + 1, copy);
        RenumberAdvancedItems();
        AdvancedGrid.SelectedItem = copy;
        AdvancedGrid.ScrollIntoView(copy);
    }

    private void RemoveAdvancedRow_Click(object sender, RoutedEventArgs e)
    {
        if (AdvancedGrid.SelectedItem is not AdvancedSendItem selectedItem) return;
        var selectedIndex = AdvancedItems.IndexOf(selectedItem);
        AdvancedItems.Remove(selectedItem);
        RenumberAdvancedItems();
        if (AdvancedItems.Count > 0)
        {
            var nextSelection = AdvancedItems[Math.Min(selectedIndex, AdvancedItems.Count - 1)];
            AdvancedGrid.SelectedItem = nextSelection;
            AdvancedGrid.ScrollIntoView(nextSelection);
        }
    }

    private async void AdvancedSequenceSend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AdvancedSendItem item }) return;

        AdvancedGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Row, true);
        await Dispatcher.Yield(DispatcherPriority.DataBind);

        AdvancedGrid.SelectedItem = item;

        if (!_session.Status.Connected)
        {
            SetStatus("请先连接 CAN 设备。", true);
            return;
        }
        if (_advancedSendCts is not null || _singleAdvancedSending)
        {
            SetStatus("发送正在进行，请在发送结束后重试。", true);
            return;
        }

        SendFrameRequest request;
        try
        {
            request = ParseFrame(item.Id, item.Data, item.FrameFormat == "扩展帧", item.FrameType == "远程帧");
        }
        catch (Exception ex)
        {
            SetStatus($"第 {item.Sequence} 行发送失败：{ex.Message}", true);
            return;
        }

        _singleAdvancedSending = true;
        try
        {
            await _session.SendAsync(request, _lifetimeCts.Token);
            SetStatus($"已发送第 {item.Sequence} 行：{FormatId(request.Id, request.Extended)}  [{request.Data.Length}]  {string.Join(" ", request.Data.Select(x => x.ToString("X2")))}");
        }
        catch (Exception ex)
        {
            SetStatus($"第 {item.Sequence} 行发送失败：{ex.Message}", true);
        }
        finally
        {
            _singleAdvancedSending = false;
        }
    }

    private void RenumberAdvancedItems()
    {
        for (var index = 0; index < AdvancedItems.Count; index++) AdvancedItems[index].Sequence = index + 1;
        AdvancedGrid.Items.Refresh();
    }

    private void LoadApplicationSettings()
    {
        var settings = AppSettingsService.Load();
        if (settings is null) return;
        ApplyApplicationSettings(settings, restoreWindowGeometry: true);
    }

    private void ApplyApplicationSettings(AppSettings settings, bool restoreWindowGeometry)
    {
        if (restoreWindowGeometry)
        {
            AutoUpdateMenu.IsChecked = settings.CheckForUpdatesOnStartup;
            _lastUpToDateUtc = settings.LastUpToDateUtc;
            if (double.IsFinite(settings.WindowWidth) && settings.WindowWidth >= MinWidth) Width = settings.WindowWidth;
            if (double.IsFinite(settings.WindowHeight) && settings.WindowHeight >= MinHeight) Height = settings.WindowHeight;
            if (settings.WindowLeft.HasValue && settings.WindowTop.HasValue &&
                double.IsFinite(settings.WindowLeft.Value) && double.IsFinite(settings.WindowTop.Value))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = settings.WindowLeft.Value;
                Top = settings.WindowTop.Value;
            }
            _restoreMaximized = settings.IsMaximized;
        }

        // 恢复设备连接设置
        if (!string.IsNullOrWhiteSpace(settings.DriverTag))
        {
            for (var i = 0; i < DriverCombo.Items.Count; i++)
            {
                if (DriverCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), settings.DriverTag, StringComparison.OrdinalIgnoreCase))
                {
                    DriverCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        _preferredDeviceIndex = settings.DeviceIndex;
        _preferredDeviceSerial = settings.DeviceSerialNumber;
        if (settings.Channel.HasValue)
        {
            for (var i = 0; i < ChannelCombo.Items.Count; i++)
            {
                if (ChannelCombo.Items[i] is ComboBoxItem item &&
                    int.TryParse(item.Tag?.ToString(), out var ch) && ch == settings.Channel.Value)
                {
                    ChannelCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        if (settings.Bitrate.HasValue)
        {
            for (var i = 0; i < BitrateCombo.Items.Count; i++)
            {
                if (BitrateCombo.Items[i] is ComboBoxItem item &&
                    item.Tag is int br && br == settings.Bitrate.Value)
                {
                    BitrateCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        ListenOnlyCheck.IsChecked = settings.ListenOnly;

        // 恢复显示与筛选设置
        _hideTxFrames = settings.HideTxFrames;
        _hideRxFrames = settings.HideRxFrames;
        SetToggleStyle(HideTxButton, _hideTxFrames);
        SetToggleStyle(HideRxButton, _hideRxFrames);
        if (settings.SearchFilter is not null)
        {
            FilterTextBox.Text = settings.SearchFilter;
            _searchFilter = settings.SearchFilter.Trim();
        }
        if (settings.AutoScroll.HasValue) AutoScrollCheck.IsChecked = settings.AutoScroll.Value;
        PauseDisplayCheck.IsChecked = settings.PauseDisplay;
        if (settings.CurveFollowLatest.HasValue)
        {
            _curveSyncing = true;
            CurveFollowCheck.IsChecked = settings.CurveFollowLatest.Value;
            _curveSyncing = false;
        }
        _curveUsePointAxis = string.Equals(settings.CurveXAxisMode, "Points", StringComparison.OrdinalIgnoreCase);
        _curveSyncing = true;
        CurveXAxisCombo.SelectedIndex = _curveUsePointAxis ? 1 : 0;
        _curveSyncing = false;

        // 恢复基本操作发送设置
        if (settings.SendId is not null) SendIdTextBox.Text = settings.SendId;
        if (settings.SendData is not null) SendDataTextBox.Text = settings.SendData;
        ExtendedCheck.IsChecked = settings.SendExtended;
        RemoteCheck.IsChecked = settings.SendRemote;
        if (settings.SendIntervalMs is not null) IntervalTextBox.Text = settings.SendIntervalMs;

        AdvancedItems.Clear();
        foreach (var item in (settings.AdvancedItems ?? []).Take(999)) AdvancedItems.Add(item);
        RenumberAdvancedItems();
        _savedFilters.Clear();
        foreach (var item in (settings.AdvancedFilterItems ?? []).OfType<AdvancedFilterItem>().Take(999))
        {
            _savedFilters.Add(new AdvancedFilterItem
            {
                Enabled = settings.AdvancedFilterEnabled == true && item.Enabled,
                FrameFormat = item.FrameFormat == "扩展帧" ? "扩展帧" : "标准帧",
                FrameType = item.FrameType == "远程帧" ? "远程帧" : "数据帧",
                Id = item.Id ?? string.Empty
            });
        }
        _filter.Compile(_savedFilters);
        _advancedFilterEnabled = _filter.Count > 0;
        SetToggleStyle(AdvancedFilterButton, _advancedFilterEnabled);
        OperationTabControl.SelectedIndex = settings.OperationTabIndex is 0 or 1 or 2 ? settings.OperationTabIndex : 0;
        if (!string.IsNullOrWhiteSpace(settings.DbcFilePath) && File.Exists(settings.DbcFilePath))
        {
            TryLoadDbcFile(settings.DbcFilePath, enable: settings.DbcEnabled, notify: false);
        }
        if (settings.AdvancedRepeat is not null) AdvancedRepeatTextBox.Text = settings.AdvancedRepeat;
        if (settings.AdvancedFrameGapMs is not null) AdvancedFrameGapTextBox.Text = settings.AdvancedFrameGapMs;
        if (settings.AdvancedBatchGapMs is not null) AdvancedBatchGapTextBox.Text = settings.AdvancedBatchGapMs;
        CurveItems.Clear();
        _curveSeriesData.Clear();
        if (settings.CurveItems is not null)
        {
            foreach (var item in settings.CurveItems.OfType<CurveSeriesConfig>().Take(32))
            {
                if (string.IsNullOrWhiteSpace(item.ColorHex))
                    item.ColorHex = CurveSeriesConfig.Palette[CurveItems.Count % CurveSeriesConfig.Palette.Length];
                item.LatestValueText = "—";
                CurveItems.Add(item);
                _curveSeriesData.Add(CompileCurveSeries(item));
            }
        }
        _curveMode = settings.CurveMode;
        ApplyCurveModeLayout();
        if (_darkMode != settings.DarkMode)
        {
            _darkMode = !settings.DarkMode;
            ThemeButton_Click(this, new RoutedEventArgs());
        }
    }

    private AppSettings CaptureCurrentSettings()
    {
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Row, true);
        AdvancedFilterGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedFilterGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        var selectedDevice = DeviceCombo.SelectedItem as CanDevice;
        var selectedChannel = ChannelCombo.SelectedItem is ComboBoxItem chItem && int.TryParse(chItem.Tag?.ToString(), out var ch) ? ch : 0;
        var selectedBitrate = BitrateCombo.SelectedItem is ComboBoxItem brItem && brItem.Tag is int br ? br : 500_000;
        return new AppSettings
        {
            WindowWidth = Math.Max(MinWidth, bounds.Width),
            WindowHeight = Math.Max(MinHeight, bounds.Height),
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : null,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : null,
            IsMaximized = WindowState == WindowState.Maximized,
            CheckForUpdatesOnStartup = AutoUpdateMenu.IsChecked,
            LastUpToDateUtc = _lastUpToDateUtc,
            DarkMode = _darkMode,
            DriverTag = SelectedDriver(),
            DeviceIndex = selectedDevice?.Index ?? _preferredDeviceIndex,
            DeviceSerialNumber = selectedDevice?.SerialNumber ?? _preferredDeviceSerial,
            Channel = selectedChannel,
            Bitrate = selectedBitrate,
            ListenOnly = ListenOnlyCheck.IsChecked == true,
            HideTxFrames = _hideTxFrames,
            HideRxFrames = _hideRxFrames,
            CurveMode = _curveMode,
            CurveFollowLatest = CurveFollowCheck.IsChecked == true,
            CurveXAxisMode = _curveUsePointAxis ? "Points" : "Time",
            SearchFilter = FilterTextBox.Text,
            AutoScroll = AutoScrollCheck.IsChecked == true,
            PauseDisplay = PauseDisplayCheck.IsChecked == true,
            SendId = SendIdTextBox.Text,
            SendData = SendDataTextBox.Text,
            SendExtended = ExtendedCheck.IsChecked == true,
            SendRemote = RemoteCheck.IsChecked == true,
            SendIntervalMs = IntervalTextBox.Text,
            AdvancedItems = AdvancedItems.Select(item => new AdvancedSendItem
            {
                Sequence = item.Sequence,
                Enabled = item.Enabled,
                FrameFormat = item.FrameFormat,
                FrameType = item.FrameType,
                Id = item.Id,
                Data = item.Data,
                Note = item.Note
            }).ToList(),
            AdvancedFilterEnabled = _advancedFilterEnabled,
            AdvancedFilterItems = _savedFilters.Select(CloneFilter).ToList(),
            OperationTabIndex = OperationTabControl.SelectedIndex is 0 or 1 or 2 ? OperationTabControl.SelectedIndex : 0,
            DbcFilePath = _dbcFilePath,
            DbcEnabled = _dbcEnabled,
            AdvancedRepeat = AdvancedRepeatTextBox.Text,
            AdvancedFrameGapMs = AdvancedFrameGapTextBox.Text,
            AdvancedBatchGapMs = AdvancedBatchGapTextBox.Text,
            CurveItems = CurveItems.Select(item => new CurveSeriesConfig
            {
                Key = item.Key,
                Enabled = item.Enabled,
                Name = item.Name,
                IdHex = item.IdHex,
                ByteFilter = item.ByteFilter,
                ByteRange = item.ByteRange,
                DataType = item.DataType,
                ByteOrder = item.ByteOrder,
                Scale = item.Scale,
                ColorHex = item.ColorHex
            }).ToList()
        };
    }

    private void SaveApplicationSettings()
    {
        try
        {
            AppSettingsService.Save(CaptureCurrentSettings());
        }
        catch (Exception ex)
        {
            SetStatus($"保存窗口、发送列表和高级筛选设置失败：{ex.Message}", true);
        }
    }

    private void ExportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "INI 配置文件 (*.ini)|*.ini",
            DefaultExt = ".ini",
            AddExtension = true,
            FileName = $"CanStudio_{DateTime.Now:yyyyMMdd_HHmmss}.ini"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ConfigIniService.Save(dialog.FileName, CaptureCurrentSettings());
            SetStatus($"已导出全部配置到 {dialog.FileName}");
        }
        catch (Exception ex)
        {
            SetStatus($"导出配置失败：{ex.Message}", true);
        }
    }

    private void ImportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "INI 配置文件 (*.ini)|*.ini|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var settings = ConfigIniService.Load(dialog.FileName);
            ApplyApplicationSettings(settings, restoreWindowGeometry: false);
            for (var i = 0; i < _curveSeriesData.Count; i++)
                BackfillCurveSeries(_curveSeriesData[i]);
            RebuildVisibleFrames();
            RefreshCurveView();
            SaveApplicationSettings();
            SetStatus($"已从 {dialog.FileName} 导入全部配置（{CurveItems.Count} 条曲线，{AdvancedItems.Count} 条发送列表）");
        }
        catch (Exception ex)
        {
            SetStatus($"导入配置失败：{ex.Message}", true);
        }
    }

    private void SelectAllAdvanced_Checked(object sender, RoutedEventArgs e) => SetAllAdvancedRows(true);
    private void SelectAllAdvanced_Unchecked(object sender, RoutedEventArgs e) => SetAllAdvancedRows(false);

    private void SetAllAdvancedRows(bool enabled)
    {
        foreach (var item in AdvancedItems) item.Enabled = enabled;
        AdvancedGrid.Items.Refresh();
    }

    private void AdvancedItemEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: AdvancedSendItem item } checkBox)
            item.Enabled = checkBox.IsChecked == true;
    }

    private async void AdvancedSendButton_Click(object sender, RoutedEventArgs e)
    {
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Row, true);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        if (!int.TryParse(AdvancedRepeatTextBox.Text, out var repeat) || repeat is < 1 or > 100_000)
        {
            SetStatus("发送次数必须在 1 到 100000 之间。", true);
            return;
        }
        if (!int.TryParse(AdvancedFrameGapTextBox.Text, out var frameGap) || frameGap < 0 ||
            !int.TryParse(AdvancedBatchGapTextBox.Text, out var batchGap) || batchGap < 0)
        {
            SetStatus("帧间隔和批次间隔必须是大于或等于 0 的整数。", true);
            return;
        }

        SendFrameRequest[] frames;
        try
        {
            frames = AdvancedItems.Where(item => item.Enabled).Select(item =>
                ParseFrame(item.Id, item.Data, item.FrameFormat == "扩展帧", item.FrameType == "远程帧")).ToArray();
            if (frames.Length == 0) throw new InvalidOperationException("请至少启用一条发送帧。");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); return; }

        _advancedSendCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        AdvancedSendButton.IsEnabled = false;
        AdvancedStopButton.IsEnabled = true;
        try
        {
            var sent = 0L;
            for (var batch = 0; batch < repeat; batch++)
            {
                foreach (var frame in frames)
                {
                    _advancedSendCts.Token.ThrowIfCancellationRequested();
                    await _session.SendAsync(frame, _advancedSendCts.Token);
                    sent++;
                    if (frameGap > 0) await Task.Delay(frameGap, _advancedSendCts.Token);
                }
                if (batchGap > 0 && batch + 1 < repeat) await Task.Delay(batchGap, _advancedSendCts.Token);
            }
            SetStatus($"高级列表发送完成，共发送 {sent:N0} 帧");
        }
        catch (OperationCanceledException) { SetStatus("高级列表发送已停止"); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        finally
        {
            _advancedSendCts.Dispose();
            _advancedSendCts = null;
            AdvancedSendButton.IsEnabled = _session.Status.Connected;
            AdvancedStopButton.IsEnabled = false;
        }
    }

    private void AdvancedStopButton_Click(object sender, RoutedEventArgs e) => _advancedSendCts?.Cancel();

    private async void ExportAdvancedList_Click(object sender, RoutedEventArgs e)
    {
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var dialog = new SaveFileDialog
        {
            Filter = "CAN 发送列表 (*.txt)|*.txt",
            DefaultExt = ".txt",
            AddExtension = true,
            InitialDirectory = DefaultDataDirectory(),
            FileName = $"CAN发送列表_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await AdvancedListTextService.SaveAsync(dialog.FileName, AdvancedItems, _lifetimeCts.Token);
            SetStatus($"已导出 {AdvancedItems.Count} 条发送列表到 {dialog.FileName}");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private async void ImportAdvancedList_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "CAN 发送列表 (*.txt)|*.txt|所有文件 (*.*)|*.*", InitialDirectory = DefaultDataDirectory() };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var items = await AdvancedListTextService.LoadAsync(dialog.FileName, _lifetimeCts.Token);
            if (items.Count > 999) throw new InvalidDataException("高级发送列表最多支持 999 行。");
            AdvancedItems.Clear();
            foreach (var item in items) AdvancedItems.Add(item);
            RenumberAdvancedItems();
            SetStatus($"已从 {dialog.FileName} 导入 {items.Count} 条发送帧");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private bool HasActiveFilter =>
        _hideTxFrames || _hideRxFrames || _advancedFilterEnabled || _searchFilter.Length > 0;

    private void FilterTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var nextFilter = FilterTextBox?.Text.Trim() ?? string.Empty;
        if (string.Equals(nextFilter, _searchFilter, StringComparison.Ordinal)) return;
        _searchFilter = nextFilter;
        RebuildVisibleFrames();
        ScheduleSaveSettings();
    }

    private bool FilterFrame(CanFrame frame)
    {
        if (_hideTxFrames && frame.Direction == FrameDirection.Tx) return false;
        if (_hideRxFrames && frame.Direction == FrameDirection.Rx) return false;
        if (_advancedFilterEnabled && !_filter.Matches(frame)) return false;
        if (_searchFilter.Length == 0) return true;
        return frame.IdText.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
               frame.DataText.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
               frame.DirectionText.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
               (_dbcEnabled && frame.DbcText.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase));
    }

    private void RebuildVisibleFrames()
    {
        _allFrames.CopyMatching(HasActiveFilter ? FilterFrame : null, _matchedBuffer);
        _visibleFrames.ReplaceAll(_matchedBuffer);
        _matchedBuffer.Clear();
        UpdateVisibleCount();
        if (AutoScrollCheck.IsChecked == true && _visibleFrames.Count > 0)
            FramesGrid.ScrollIntoView(_visibleFrames[^1]);
    }

    private static AdvancedFilterItem CloneFilter(AdvancedFilterItem item) => new()
    {
        Enabled = item.Enabled, FrameFormat = item.FrameFormat, FrameType = item.FrameType, Id = item.Id
    };

    private void AdvancedFilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (AdvancedFilterPopup.IsOpen)
        {
            AdvancedFilterPopup.IsOpen = false;
            return;
        }

        AdvancedFilterItems.Clear();
        _suggestedFilters.Clear();
        foreach (var item in _savedFilters) AdvancedFilterItems.Add(CloneFilter(item));
        foreach (var item in AdvancedFilterService.Candidates(_allFrames.ToArray(), DbcMessages, _savedFilters))
        {
            _suggestedFilters.Add(item);
            AdvancedFilterItems.Add(item);
        }
        FilterError.Text = string.Empty;
        AdvancedFilterPopup.IsOpen = true;
        if (AdvancedFilterItems.Count > 0) AdvancedFilterGrid.ScrollIntoView(AdvancedFilterItems[0]);
    }

    private void HideTxButton_Click(object sender, RoutedEventArgs e)
    {
        _hideTxFrames = !_hideTxFrames;
        SetToggleStyle(HideTxButton, _hideTxFrames);
        RebuildVisibleFrames();
        ScheduleSaveSettings();
        SetStatus(_hideTxFrames ? "已隐藏发送帧" : "已恢复显示发送帧");
    }

    private void HideRxButton_Click(object sender, RoutedEventArgs e)
    {
        _hideRxFrames = !_hideRxFrames;
        SetToggleStyle(HideRxButton, _hideRxFrames);
        RebuildVisibleFrames();
        ScheduleSaveSettings();
        SetStatus(_hideRxFrames ? "已隐藏接收帧" : "已恢复显示接收帧");
    }

    private void AddFilterRow_Click(object sender, RoutedEventArgs e)
    {
        var item = new AdvancedFilterItem();
        AdvancedFilterItems.Insert(0, item);
        AdvancedFilterGrid.SelectedItem = item;
        AdvancedFilterGrid.ScrollIntoView(item);
    }

    private void RemoveFilterRow_Click(object sender, RoutedEventArgs e)
    {
        if (AdvancedFilterGrid.SelectedItem is AdvancedFilterItem item) AdvancedFilterItems.Remove(item);
    }

    private void SelectFilters_Click(object sender, RoutedEventArgs e)
    {
        AdvancedFilterGrid.CommitEdit(DataGridEditingUnit.Row, true);
        foreach (var item in AdvancedFilterItems)
            item.Enabled = sender == SelectFilterIds && !string.IsNullOrWhiteSpace(item.Id);
        AdvancedFilterGrid.Items.Refresh();
        FilterError.Text = string.Empty;
    }

    private void ApplyAdvancedFilter_Click(object sender, RoutedEventArgs e)
    {
        AdvancedFilterGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AdvancedFilterGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var invalid = AdvancedFilterItems.FirstOrDefault(i => i.Enabled && !FilterKey.TryParse(i, out _));
        if (invalid is not null)
        {
            FilterError.Text = $"请检查{invalid.FrameFormat} ID（十六进制）";
            AdvancedFilterGrid.SelectedItem = invalid;
            AdvancedFilterGrid.ScrollIntoView(invalid);
            return;
        }
        var items = AdvancedFilterItems.Where(i => i.Enabled || !_suggestedFilters.Contains(i)).ToList();
        if (items.Count > 999)
        {
            FilterError.Text = "最多保存 999 条条件，请减少勾选或删除多余条件";
            return;
        }
        _savedFilters.Clear();
        _savedFilters.AddRange(items.Select(CloneFilter));
        _filter.Compile(_savedFilters);
        _advancedFilterEnabled = _filter.Count > 0;
        SetToggleStyle(AdvancedFilterButton, _advancedFilterEnabled);
        AdvancedFilterPopup.IsOpen = false;
        RebuildVisibleFrames();
        ScheduleSaveSettings();
        SetStatus(_advancedFilterEnabled ? $"高级筛选已应用，共 {_filter.Count} 条条件" : "高级筛选无条件，已关闭");
    }

    private void ClearAdvancedFilter_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _savedFilters) item.Enabled = false;
        _filter.Compile(_savedFilters);
        _advancedFilterEnabled = false;
        SetToggleStyle(AdvancedFilterButton, false);
        AdvancedFilterPopup.IsOpen = false;
        RebuildVisibleFrames();
        ScheduleSaveSettings();
        SetStatus("高级筛选已清除");
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        _darkMode = !_darkMode;
        var colors = _darkMode
            ? new Dictionary<string, string> { ["WindowBrush"] = "#0C1016", ["SurfaceBrush"] = "#141A23", ["SurfaceAltBrush"] = "#202938", ["BorderBrush"] = "#354156", ["TextBrush"] = "#F2F5FA", ["TextMutedBrush"] = "#AAB5C6", ["GridRowBrush"] = "#111720", ["GridAltRowBrush"] = "#202A38", ["GridLineBrush"] = "#3A465A", ["GridHoverBrush"] = "#293A55", ["GridSelectionBrush"] = "#31518A", ["SequenceLinkBrush"] = "#6B9BFF" }
            : new Dictionary<string, string> { ["WindowBrush"] = "#F3F5F9", ["SurfaceBrush"] = "#FFFFFF", ["SurfaceAltBrush"] = "#F7F8FB", ["BorderBrush"] = "#E1E5EC", ["TextBrush"] = "#172033", ["TextMutedBrush"] = "#697386", ["GridRowBrush"] = "#FFFFFF", ["GridAltRowBrush"] = "#F0F3F8", ["GridLineBrush"] = "#D3D9E3", ["GridHoverBrush"] = "#E7EDFF", ["GridSelectionBrush"] = "#C9D7FF", ["SequenceLinkBrush"] = "#2855BD" };
        foreach (var pair in colors) Application.Current.Resources[pair.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pair.Value));
        Application.Current.Resources[SystemColors.WindowBrushKey] = FindBrush("SurfaceBrush");
        Application.Current.Resources[SystemColors.ControlBrushKey] = FindBrush("SurfaceAltBrush");
        Application.Current.Resources[SystemColors.ControlTextBrushKey] = FindBrush("TextBrush");
        Application.Current.Resources[SystemColors.GrayTextBrushKey] = FindBrush("TextMutedBrush");
        Application.Current.Resources[SystemColors.HighlightBrushKey] = FindBrush("GridSelectionBrush");
        Application.Current.Resources[SystemColors.HighlightTextBrushKey] = _darkMode ? Brushes.White : FindBrush("TextBrush");
        ThemeIcon.Text = _darkMode ? "☀" : "☾";
        SetToggleStyle(AdvancedFilterButton, _advancedFilterEnabled);
        SetToggleStyle(HideTxButton, _hideTxFrames);
        SetToggleStyle(HideRxButton, _hideRxFrames);
        SetToggleStyle(CurveModeButton, _curveMode);
        SetToggleStyle(DbcButton, _dbcEnabled && _dbcDatabase is not null);
        CurvePlot.SetTheme(_darkMode);
        CurveTimeline.SetTheme(_darkMode);
        ScheduleSaveSettings();
    }

    private void SettingsSaveTimer_Tick(object? sender, EventArgs e)
    {
        _settingsSaveTimer.Stop();
        if (!_closing) SaveApplicationSettings();
    }

    private void ScheduleSaveSettings()
    {
        if (!IsLoaded || _closing) return;
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void CurveModeButton_Click(object sender, RoutedEventArgs e)
    {
        _curveMode = !_curveMode;
        ApplyCurveModeLayout();
        SaveApplicationSettings();
        if (_curveMode)
        {
            RefreshCurveView();
            SetStatus("已切换到曲线显示模式");
        }
        else
        {
            SetStatus("已返回帧列表显示模式");
        }
    }

    private void ApplyCurveModeLayout()
    {
        SetToggleStyle(CurveModeButton, _curveMode);
        FramesGrid.Visibility = _curveMode ? Visibility.Collapsed : Visibility.Visible;
        CurveModePanel.Visibility = _curveMode ? Visibility.Visible : Visibility.Collapsed;
        LeftCardsScroll.Visibility = _curveMode ? Visibility.Collapsed : Visibility.Visible;
        CurveListCard.Visibility = _curveMode ? Visibility.Visible : Visibility.Collapsed;
        CurveConnectButton.Visibility = _curveMode ? Visibility.Visible : Visibility.Collapsed;
        OperationCard.Visibility = _curveMode ? Visibility.Collapsed : Visibility.Visible;
        RightGapRow.Height = _curveMode ? new GridLength(0) : new GridLength(14);
        OperationRow.Height = _curveMode ? new GridLength(0) : new GridLength(300);
    }

    private void CurvePauseButton_Click(object sender, RoutedEventArgs e)
    {
        _curvePaused = !_curvePaused;
        CurvePauseButton.Content = _curvePaused ? "▶  继续" : "Ⅱ  暂停曲线";
        SetStatus(_curvePaused ? "曲线刷新已暂停 · CAN 接收继续" : "曲线刷新已恢复");
    }

    private void CurveResetView_Click(object sender, RoutedEventArgs e)
    {
        _curveSyncing = true;
        CurveFollowCheck.IsChecked = true;
        _curveSyncing = false;
        CurvePlot.ResetYRange();
        RefreshCurveView();
    }

    private void CurveClearSamples_Click(object sender, RoutedEventArgs e)
    {
        ClearAllCurveSamples();
        SetStatus("已清空曲线采样点（保留曲线配置）");
    }

    private void CurveFollowCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_curveSyncing || !IsLoaded) return;
        if (CurveFollowCheck.IsChecked == true)
            RefreshCurveView();
    }

    private void CurveXAxisCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_curveSyncing || !IsLoaded) return;
        var nextByPoints = (CurveXAxisCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Points";
        if (nextByPoints == _curveUsePointAxis) return;
        _curveUsePointAxis = nextByPoints;
        _curveSyncing = true;
        CurveFollowCheck.IsChecked = true;
        _curveSyncing = false;
        RefreshCurveView();
        SaveApplicationSettings();
        SetStatus(_curveUsePointAxis ? "曲线横轴已切换为点数轴" : "曲线横轴已切换为时间轴");
    }

    private void CurvePlot_ViewRangeChangedManually(double xMin, double xMax)
    {
        if (_curveSyncing) return;
        _curveSyncing = true;
        _curveViewStart = Math.Max(0, xMin);
        _curveViewEnd = Math.Max(_curveViewStart + 0.05, xMax);
        CurveFollowCheck.IsChecked = false;
        _curveSyncing = false;
        UpdateCurveTimeline();
    }

    private void CurveTimeline_RegionChanged(double regionStart, double regionEnd)
    {
        if (_curveSyncing) return;
        _curveSyncing = true;
        _curveViewStart = Math.Max(0, regionStart);
        _curveViewEnd = Math.Max(_curveViewStart + 0.05, regionEnd);
        CurveFollowCheck.IsChecked = false;
        _curveSyncing = false;
        CurvePlot.SetData(_curveSeriesData, _curveViewStart, _curveViewEnd, _curveUsePointAxis);
    }

    private void AddCurveButton_Click(object sender, RoutedEventArgs e)
    {
        if (CurveItems.Count >= 32)
        {
            SetStatus("最多支持同时配置 32 条曲线。", true);
            return;
        }
        var recentIds = _allFrames.ToArray().Select(f => f.IdText).Distinct(StringComparer.OrdinalIgnoreCase).Take(64);
        var dialog = new Controls.AddCurveDialog(recentIds, PickNextCurveColor(), _darkMode) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultConfig is null) return;

        var config = dialog.ResultConfig;
        var data = new CurveSeriesData(config) { Rule = dialog.ResultRule, IsValid = true };
        CurveItems.Add(config);
        _curveSeriesData.Add(data);
        BackfillCurveSeries(data);
        RefreshCurveView();
        SaveApplicationSettings();
        SetStatus($"已添加曲线：{config.Name} ({config.IdHex}, 字节 {config.ByteRange}, {config.DataType})，回溯 {data.Count} 点");
    }

    private void CurveListGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CurveListGrid.SelectedItem is not CurveSeriesConfig config) return;
        if (e.OriginalSource is DependencyObject dep)
        {
            var cur = dep;
            while (cur is not null && cur is not ListBoxItem)
            {
                if (cur is Button or CheckBox) return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }

        var recentIds = _allFrames.ToArray().Select(f => f.IdText).Distinct(StringComparer.OrdinalIgnoreCase).Take(64);
        var dialog = new Controls.AddCurveDialog(recentIds, config.ColorHex, _darkMode, config) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultConfig is null) return;

        var updated = dialog.ResultConfig;
        var series = _curveSeriesData.FirstOrDefault(s => ReferenceEquals(s.Config, config));
        var ruleChanged = series is null || !series.IsValid || series.Rule != dialog.ResultRule;

        config.Name = updated.Name;
        config.IdHex = updated.IdHex;
        config.ByteFilter = updated.ByteFilter;
        config.ByteRange = updated.ByteRange;
        config.DataType = updated.DataType;
        config.ByteOrder = updated.ByteOrder;
        config.Scale = updated.Scale;
        config.ColorHex = updated.ColorHex;

        if (series is not null)
        {
            series.Rule = dialog.ResultRule;
            series.IsValid = true;
            series.ErrorMessage = null;
            if (ruleChanged)
            {
                series.ClearSamples();
                BackfillCurveSeries(series);
            }
        }

        RefreshCurveView();
        SaveApplicationSettings();
        SetStatus($"已更新曲线：{config.Name} ({config.IdHex}, 字节 {config.ByteRange}, {config.DataType}, {config.ByteOrder})");
    }

    private async void ExportDataButton_Click(object sender, RoutedEventArgs e) => await ExportDataInteractiveAsync(_curveMode);
    private async void CurveExportButton_Click(object sender, RoutedEventArgs e) => await ExportDataInteractiveAsync(true);

    private async Task ExportDataInteractiveAsync(bool defaultToCurves)
    {
        var allSnapshot = _allFrames.ToArray();
        var totalCurvePoints = _curveSeriesData.Sum(s => s.Count);
        var dialog = new Controls.ExportDataDialog(
            defaultToCurves,
            _curveSeriesData.Count > 0,
            _curveViewStart,
            _curveViewEnd,
            allSnapshot.Length,
            totalCurvePoints,
            _curveUsePointAxis)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true || dialog.ResultOptions is null) return;

        var opt = dialog.ResultOptions;
        var isXlsx = opt.Format == Controls.ExportFileFormat.Xlsx;
        var ext = isXlsx ? ".xlsx" : ".csv";
        var prefix = opt.Mode == Controls.ExportDataMode.CurveSamples ? "CanStudio_Curve" : "CanStudio_CAN";
        var saveDialog = new SaveFileDialog
        {
            Filter = isXlsx ? "Excel 工作簿 (*.xlsx)|*.xlsx" : "CSV 表格 (*.csv)|*.csv",
            DefaultExt = ext,
            AddExtension = true,
            FileName = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}"
        };
        if (saveDialog.ShowDialog(this) != true) return;

        try
        {
            if (opt.Mode == Controls.ExportDataMode.RawCanFrames)
            {
                IReadOnlyList<CanFrame> framesToExport = allSnapshot;
                if (opt.Scope == Controls.ExportTimeScope.CurrentCurveRange && _curveEpoch.HasValue)
                {
                    framesToExport = allSnapshot.Where(f =>
                    {
                        var t = (f.Timestamp - _curveEpoch.Value).TotalSeconds;
                        return t >= _curveViewStart && t <= _curveViewEnd;
                    }).ToArray();
                }
                if (framesToExport.Count == 0)
                {
                    SetStatus("所选范围内没有 CAN 帧数据。", true);
                    return;
                }
                if (isXlsx)
                {
                    var count = await DataExportService.ExportRawFramesXlsxAsync(saveDialog.FileName, framesToExport, _lifetimeCts.Token);
                    SetStatus($"已导出 {count:N0} 帧原始 CAN 数据到 {saveDialog.FileName}");
                }
                else
                {
                    await CsvLogService.SaveAsync(saveDialog.FileName, framesToExport, _lifetimeCts.Token);
                    SetStatus($"已导出 {framesToExport.Count:N0} 帧原始 CAN 数据到 {saveDialog.FileName}");
                }
            }
            else
            {
                var exportSeries = new List<CurveExportSeries>(_curveSeriesData.Count);
                foreach (var s in _curveSeriesData)
                {
                    if (!s.IsValid || s.Count == 0) continue;
                    var filterAxis = s.GetXAxis(_curveUsePointAxis);
                    var exportXAxis = s.GetXAxis(opt.UsePointAxis);
                    var pts = new List<(double, double)>(s.Count);
                    for (var i = 0; i < s.Count; i++)
                    {
                        var filterX = filterAxis[i];
                        if (opt.Scope == Controls.ExportTimeScope.CurrentCurveRange &&
                            (filterX < _curveViewStart || filterX > _curveViewEnd))
                            continue;
                        pts.Add((exportXAxis[i], s.Values[i]));
                    }
                    if (pts.Count > 0)
                        exportSeries.Add(new CurveExportSeries(s.Config.Name, pts, s.Config.Scale, s.Config.ColorHex, opt.UsePointAxis));
                }

                var count = isXlsx
                    ? await DataExportService.ExportCurvesXlsxAsync(saveDialog.FileName, exportSeries, _lifetimeCts.Token)
                    : await DataExportService.ExportCurvesCsvAsync(saveDialog.FileName, exportSeries, _lifetimeCts.Token);
                SetStatus($"已导出 {count:N0} 条曲线采样数据（{exportSeries.Count} 条曲线）到 {saveDialog.FileName}");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"导出数据失败：{ex.Message}", true);
        }
    }

    private void RemoveCurveRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CurveSeriesConfig config }) return;
        CurveItems.Remove(config);
        _curveSeriesData.RemoveAll(s => ReferenceEquals(s.Config, config));
        RefreshCurveView();
        SaveApplicationSettings();
        SetStatus($"已删除曲线：{config.Name}");
    }

    private void CurveItemEnabled_Click(object sender, RoutedEventArgs e)
    {
        RefreshCurveView();
        SaveApplicationSettings();
    }

    private string PickNextCurveColor()
    {
        var used = CurveItems.Select(c => c.ColorHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var color in CurveSeriesConfig.Palette)
            if (!used.Contains(color)) return color;
        return CurveSeriesConfig.Palette[CurveItems.Count % CurveSeriesConfig.Palette.Length];
    }

    private static CurveSeriesData CompileCurveSeries(CurveSeriesConfig config)
    {
        var data = new CurveSeriesData(config);
        if (CurveParserService.TryCompile(config.IdHex, config.ByteRange, config.DataType, config.ByteOrder, out var rule, out var error, config.ByteFilter, config.Scale))
        {
            data.Rule = rule;
            data.IsValid = true;
        }
        else
        {
            data.IsValid = false;
            data.ErrorMessage = error;
        }
        return data;
    }

    private double ToCurveTime(DateTimeOffset timestamp)
    {
        _curveEpoch ??= timestamp;
        return Math.Max(0, (timestamp - _curveEpoch.Value).TotalSeconds);
    }

    private bool ProcessFrameForCurves(CanFrame frame)
    {
        if (_curveSeriesData.Count == 0) return false;
        var updated = false;
        for (var i = 0; i < _curveSeriesData.Count; i++)
        {
            var s = _curveSeriesData[i];
            if (!s.IsValid) continue;
            if (CurveParserService.TryDecode(s.Rule, frame, out var value))
            {
                s.AddSample(ToCurveTime(frame.Timestamp), value);
                s.Config.LatestValueText = CurveParserService.FormatValue(value, s.Rule.IsFloat);
                updated = true;
            }
        }
        return updated;
    }

    private void BackfillCurveSeries(CurveSeriesData series)
    {
        if (!series.IsValid) return;
        var snapshot = _allFrames.ToArray();
        for (var i = 0; i < snapshot.Length; i++)
        {
            var frame = snapshot[i];
            if (CurveParserService.TryDecode(series.Rule, frame, out var value))
            {
                series.AddSample(ToCurveTime(frame.Timestamp), value);
                series.Config.LatestValueText = CurveParserService.FormatValue(value, series.Rule.IsFloat);
            }
        }
    }

    private void ClearAllCurveSamples()
    {
        _curveEpoch = null;
        for (var i = 0; i < _curveSeriesData.Count; i++)
            _curveSeriesData[i].ClearSamples();
        _curveViewStart = 0;
        _curveViewEnd = Controls.CurvePlotSurface.LiveWindowSeconds;
        RefreshCurveView();
    }

    private void RefreshCurveView()
    {
        if (CurvePlot is null || CurveTimeline is null) return;
        var (totalStart, totalEnd, latest) = GetCurveTimeBounds();
        var liveWindow = _curveUsePointAxis ? Controls.CurvePlotSurface.LiveWindowPoints : Controls.CurvePlotSurface.LiveWindowSeconds;
        if (CurveFollowCheck.IsChecked == true)
        {
            _curveViewEnd = Math.Max(liveWindow, latest);
            _curveViewStart = Math.Max(0, _curveViewEnd - liveWindow);
        }
        CurvePlot.SetData(_curveSeriesData, _curveViewStart, _curveViewEnd, _curveUsePointAxis);
        CurveTimeline.SetState(_curveSeriesData, totalStart, totalEnd, _curveViewStart, _curveViewEnd, _curveUsePointAxis);
        var totalPoints = _curveSeriesData.Sum(s => s.Count);
        CurveSampleSummaryText.Text = $"{_curveSeriesData.Count} 条曲线 · 共 {totalPoints:N0} 点";
    }

    private void UpdateCurveTimeline()
    {
        var (totalStart, totalEnd, _) = GetCurveTimeBounds();
        CurveTimeline.SetState(_curveSeriesData, totalStart, totalEnd, _curveViewStart, _curveViewEnd, _curveUsePointAxis);
    }

    private (double Start, double End, double Latest) GetCurveTimeBounds()
    {
        var liveWindow = _curveUsePointAxis ? Controls.CurvePlotSurface.LiveWindowPoints : Controls.CurvePlotSurface.LiveWindowSeconds;
        var latest = 0.0;
        var first = double.PositiveInfinity;
        for (var i = 0; i < _curveSeriesData.Count; i++)
        {
            var s = _curveSeriesData[i];
            if (!s.Config.Enabled || !s.IsValid || s.Count == 0) continue;
            var xData = s.GetXAxis(_curveUsePointAxis);
            if (xData[0] < first) first = xData[0];
            if (xData[^1] > latest) latest = xData[^1];
        }
        var start = double.IsFinite(first) ? Math.Min(0, first) : 0;
        var end = CurveFollowCheck.IsChecked == true
            ? Math.Max(liveWindow, latest)
            : Math.Max(liveWindow, Math.Max(latest, _curveViewEnd));
        return (start, end, latest);
    }

    private void ApiButton_Click(object sender, RoutedEventArgs e)
    {
        if (_apiServer is null) { SetStatus("AI API 尚未启动。", true); return; }
        Clipboard.SetText($"Base URL: {_apiServer.BaseUrl}\nToken: {_apiServer.Token}\n实时流: {_apiServer.BaseUrl}/api/frames/stream\nCLI: canstudio-cli watch");
        SetStatus("AI API 连接信息已复制；令牌每次启动自动更新");
    }

    private ScrollViewer? GetFramesScrollViewer()
    {
        if (_framesScrollViewer is not null) return _framesScrollViewer;
        _framesScrollViewer = FindVisualChild<ScrollViewer>(FramesGrid);
        return _framesScrollViewer;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private string SelectedDriver() => (DriverCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ginkgo";
    private static string DefaultDataDirectory() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
    private void UpdateVisibleCount()
    {
        var count = _visibleFrames.Count;
        if (count == _lastDisplayedVisibleCount) return;
        _lastDisplayedVisibleCount = count;
        VisibleCountText.Text = $"{count:N0} 条";
    }
    private void SetToggleStyle(Button button, bool active)
    {
        button.Background = FindBrush(active ? "AccentBrush" : "SurfaceAltBrush");
        button.BorderBrush = FindBrush(active ? "AccentBrush" : "BorderBrush");
        button.Foreground = active ? Brushes.White : FindBrush("TextBrush");
    }
    private Brush FindBrush(string key) => (Brush)FindResource(key);
    private void SetStatus(string text, bool error = false) { StatusText.Text = text; StatusText.Foreground = error ? FindBrush("DangerBrush") : FindBrush("TextMutedBrush"); }
    private static string FormatId(uint id, bool extended) => extended ? $"0x{id:X8}" : $"0x{id:X3}";

    private void DbcButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dbcDatabase is null)
        {
            LoadDbcInteractive();
            return;
        }
        _dbcEnabled = !_dbcEnabled;
        UpdateDbcUiState();
        RecomputeAllFramesDbc();
        ScheduleSaveSettings();
        SetStatus(_dbcEnabled
            ? $"已开启 DBC 解析：{_dbcDatabase.FileName}（{_dbcDatabase.Messages.Count} 条报文）"
            : "已隐藏 DBC 解析列");
    }

    private void LoadDbcButton_Click(object sender, RoutedEventArgs e) => LoadDbcInteractive();

    private void LoadDbcInteractive()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "DBC 协议文件 (*.dbc)|*.dbc|所有文件 (*.*)|*.*",
            Title = "选择 DBC 文件"
        };
        if (dialog.ShowDialog(this) != true) return;
        TryLoadDbcFile(dialog.FileName, enable: true, notify: true);
        ScheduleSaveSettings();
    }

    private void TryLoadDbcFile(string path, bool enable, bool notify)
    {
        try
        {
            var db = DbcService.LoadFile(path);
            ApplyLoadedDbc(db, path, enable, notify);
        }
        catch (Exception ex)
        {
            if (notify) SetStatus($"加载 DBC 失败：{ex.Message}", true);
        }
    }

    private void ApplyLoadedDbc(DbcDatabase db, string path, bool enable, bool notify)
    {
        _dbcDatabase = db;
        _dbcFilePath = path;
        _dbcEnabled = enable;

        DbcMessages.Clear();
        foreach (var msg in db.Messages) DbcMessages.Add(msg);
        if (DbcMessages.Count > 0) DbcMessageCombo.SelectedIndex = 0;

        UpdateDbcUiState();
        RecomputeAllFramesDbc();
        if (notify)
            SetStatus($"已加载 DBC：{db.FileName}（{db.Messages.Count} 条报文，{db.SignalCount} 个信号）");
    }

    private void ClearDbcButton_Click(object sender, RoutedEventArgs e)
    {
        _dbcDatabase = null;
        _dbcFilePath = null;
        _dbcEnabled = false;
        DbcMessages.Clear();
        DbcSendSignals.Clear();
        DbcPreviewText.Text = string.Empty;
        UpdateDbcUiState();
        RecomputeAllFramesDbc();
        ScheduleSaveSettings();
        SetStatus("已卸载 DBC 文件");
    }

    private void ViewDbcDictButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dbcDatabase is null) return;
        var dialog = new Controls.DbcViewerDialog(_dbcDatabase, _darkMode) { Owner = this };
        dialog.ShowDialog();
    }

    private void UpdateDbcUiState()
    {
        var hasDb = _dbcDatabase is not null;
        var showDbc = hasDb && _dbcEnabled;
        SetToggleStyle(DbcButton, showDbc);
        if (showDbc)
        {
            SeqColumn.Width = new DataGridLength(72);
            DirColumn.Width = new DataGridLength(68);
            TimeColumn.Width = new DataGridLength(104);
            IdColumn.Width = new DataGridLength(104);
            FormatColumn.Width = new DataGridLength(82);
            TypeColumn.Width = new DataGridLength(78);
            LenColumn.Width = new DataGridLength(60);
            DataColumn.Width = new DataGridLength(205);
            DbcColumn.Visibility = Visibility.Visible;
            DbcColumn.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        }
        else
        {
            DbcColumn.Visibility = Visibility.Collapsed;
            SeqColumn.Width = new DataGridLength(0.85, DataGridLengthUnitType.Star);
            DirColumn.Width = new DataGridLength(0.8, DataGridLengthUnitType.Star);
            TimeColumn.Width = new DataGridLength(1.25, DataGridLengthUnitType.Star);
            IdColumn.Width = new DataGridLength(1.2, DataGridLengthUnitType.Star);
            FormatColumn.Width = new DataGridLength(0.95, DataGridLengthUnitType.Star);
            TypeColumn.Width = new DataGridLength(0.95, DataGridLengthUnitType.Star);
            LenColumn.Width = new DataGridLength(0.75, DataGridLengthUnitType.Star);
            DataColumn.Width = new DataGridLength(2.6, DataGridLengthUnitType.Star);
        }
        DbcViewDictButton.IsEnabled = hasDb;
        DbcClearButton.IsEnabled = hasDb;
        DbcMessageCombo.IsEnabled = hasDb && DbcMessages.Count > 0;
        DbcToBasicButton.IsEnabled = hasDb && DbcMessageCombo.SelectedItem is DbcMessage;
        DbcSendButton.IsEnabled = _session.Status.Connected && hasDb && DbcMessageCombo.SelectedItem is DbcMessage;
        DbcFileStatusText.Text = hasDb
            ? $"{_dbcDatabase!.FileName} ({_dbcDatabase.Messages.Count} 条报文 / {_dbcDatabase.SignalCount} 个信号)"
            : "未加载 DBC 文件";
        UpdateDbcPreview();
    }

    private void ApplyDbcDecode(CanFrame frame)
    {
        if (_dbcDatabase is null)
        {
            frame.DbcText = string.Empty;
            return;
        }
        var decoded = DbcService.DecodeFrame(_dbcDatabase, frame);
        frame.DbcText = decoded?.SummaryText ?? string.Empty;
    }

    private void RecomputeAllFramesDbc()
    {
        var snapshot = _allFrames.ToArray();
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (_dbcEnabled && _dbcDatabase is not null)
                ApplyDbcDecode(snapshot[i]);
            else
                snapshot[i].DbcText = string.Empty;
        }
        FramesGrid.Items.Refresh();
        if (_searchFilter.Length > 0) RebuildVisibleFrames();
    }

    private void DbcMessageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DbcSendSignals.Clear();
        if (DbcMessageCombo.SelectedItem is DbcMessage msg)
        {
            foreach (var sig in msg.Signals)
            {
                var initVal = sig.Minimum <= 0 && sig.Maximum >= 0 ? 0 : sig.Minimum;
                DbcSendSignals.Add(new DbcSendSignalItem
                {
                    Signal = sig,
                    ValueText = initVal.ToString("G6", CultureInfo.InvariantCulture)
                });
            }
        }
        DbcToBasicButton.IsEnabled = DbcMessageCombo.SelectedItem is DbcMessage;
        DbcSendButton.IsEnabled = _session.Status.Connected && DbcMessageCombo.SelectedItem is DbcMessage;
        UpdateDbcPreview();
    }

    private void DbcSignalsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.InvokeAsync(UpdateDbcPreview, DispatcherPriority.Background);
    }

    private bool TryBuildDbcSendRequest(out SendFrameRequest request, out string error)
    {
        request = default!;
        error = string.Empty;
        if (DbcMessageCombo.SelectedItem is not DbcMessage msg)
        {
            error = "请先选择一条 DBC 报文。";
            return false;
        }
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var item in DbcSendSignals)
        {
            if (!double.TryParse(item.ValueText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num))
            {
                error = $"信号 {item.Name} 的物理值 “{item.ValueText}” 无效。";
                return false;
            }
            values[item.Name] = num;
        }
        var bytes = DbcService.EncodeMessage(msg, values);
        request = new SendFrameRequest(msg.Id, bytes, msg.Extended, false);
        return true;
    }

    private void UpdateDbcPreview()
    {
        if (DbcPreviewText is null) return;
        if (DbcMessageCombo.SelectedItem is not DbcMessage msg)
        {
            DbcPreviewText.Text = string.Empty;
            return;
        }
        if (TryBuildDbcSendRequest(out var req, out var err))
        {
            var hex = string.Join(" ", req.Data.Select(b => b.ToString("X2")));
            DbcPreviewText.Text = $"{FormatId(req.Id, req.Extended)}  [{req.Data.Length}]  {hex}";
            DbcPreviewText.Foreground = FindBrush("AccentBrush");
        }
        else
        {
            DbcPreviewText.Text = err;
            DbcPreviewText.Foreground = FindBrush("DangerBrush");
        }
    }

    private void DbcToBasicButton_Click(object sender, RoutedEventArgs e)
    {
        DbcSignalsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        DbcSignalsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!TryBuildDbcSendRequest(out var req, out var err))
        {
            SetStatus(err, true);
            return;
        }
        SendIdTextBox.Text = req.Extended ? $"{req.Id:X8}" : $"{req.Id:X3}";
        SendDataTextBox.Text = string.Join(" ", req.Data.Select(b => b.ToString("X2")));
        ExtendedCheck.IsChecked = req.Extended;
        RemoteCheck.IsChecked = false;
        OperationTabControl.SelectedIndex = 0;
        SetStatus($"已将 DBC 报文填入基本发送：{FormatId(req.Id, req.Extended)}");
    }

    private async void DbcSendButton_Click(object sender, RoutedEventArgs e)
    {
        DbcSignalsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        DbcSignalsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!TryBuildDbcSendRequest(out var req, out var err))
        {
            SetStatus(err, true);
            return;
        }
        try
        {
            await _session.SendAsync(req, _lifetimeCts.Token);
            UpdateDbcPreview();
            SetStatus($"已发送 DBC 帧 {FormatId(req.Id, req.Extended)}  [{req.Data.Length}]  {string.Join(" ", req.Data.Select(b => b.ToString("X2")))}");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
    }
}
