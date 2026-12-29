using System.Collections.Concurrent;
using System.Threading.Channels;
using CanStudio.Drivers;
using CanStudio.Models;

namespace CanStudio.Services;

public sealed class CanSessionService : IAsyncDisposable
{
    private const int MaxRecentFrames = 10_000;
    private readonly IReadOnlyDictionary<string, Func<ICanDriver>> _driverFactories;
    private readonly CanFrame[] _frames = new CanFrame[MaxRecentFrames];
    private readonly object _framesLock = new();
    private readonly ConcurrentDictionary<Guid, Channel<CanFrame>> _subscribers = new();
    private ICanDriver? _driver;
    private CanConnectionSettings? _settings;
    private int _frameHead;
    private int _frameCount;
    private long _received;
    private long _sent;
    private long _sequence;
    private bool _running;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    // 同时拦住桌面与本机 API 发起的连接，直到安装失败或程序退出。
    public bool TryReserveUpdate()
    {
        if (!_connectionGate.Wait(0)) return false;
        if (_driver is null && !_running) return true;
        _connectionGate.Release();
        return false;
    }

    public void CancelUpdateReservation() => _connectionGate.Release();
    private string? _error;

    public event EventHandler<CanFrame>? FrameReceived;
    public event EventHandler<IReadOnlyList<CanFrame>>? FramesReceived;
    public event EventHandler<SessionStatus>? StatusChanged;

    public CanSessionService()
    {
        _driverFactories = new Dictionary<string, Func<ICanDriver>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Simulation"] = () => new SimulationDriver(),
            ["Ginkgo"] = () => new GinkgoProcessDriver()
        };
    }

    public IReadOnlyCollection<string> DriverNames => _driverFactories.Keys.ToArray();
    public SessionStatus Status => new(
        _driver?.IsOpen == true, _running, DisplayDriverName(_settings?.Driver),
        _settings?.DeviceIndex ?? 0, _settings?.Channel ?? 0, _settings?.Bitrate ?? 0,
        Interlocked.Read(ref _received), Interlocked.Read(ref _sent), _error);

    public async Task<IReadOnlyList<CanDevice>> ScanAsync(string driver, CancellationToken cancellationToken = default)
    {
        await using var instance = CreateDriver(driver);
        return await instance.ScanAsync(cancellationToken);
    }

    public async Task ConnectAsync(CanConnectionSettings settings, CancellationToken cancellationToken = default)
    {
        if (!_connectionGate.Wait(0)) throw new InvalidOperationException("正在连接设备或安装更新。");
        try { await ConnectCoreAsync(settings, cancellationToken); }
        finally { _connectionGate.Release(); }
    }

    private async Task ConnectCoreAsync(CanConnectionSettings settings, CancellationToken cancellationToken)
    {
        await DisconnectAsync(cancellationToken);
        ResetCapture();
        _error = null;
        _settings = settings;
        _driver = CreateDriver(settings.Driver);
        try
        {
            await _driver.OpenAsync(settings, cancellationToken);
            RaiseStatus();
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            await _driver.DisposeAsync();
            _driver = null;
            RaiseStatus();
            throw;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_driver?.IsOpen != true) throw new InvalidOperationException("请先连接 CAN 设备。");
        if (_running) return;
        _error = null;
        if (_driver is IBatchedCanDriver batchedDriver)
            await batchedDriver.StartBatchedAsync(OnFramesAsync, OnDriverErrorAsync, cancellationToken);
        else
            await _driver.StartAsync(OnFrameAsync, OnDriverErrorAsync, cancellationToken);
        _running = true;
        RaiseStatus();
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_driver is not null && _running) await _driver.StopAsync(cancellationToken);
        _running = false;
        RaiseStatus();
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_driver is not null)
        {
            await _driver.CloseAsync(cancellationToken);
            await _driver.DisposeAsync();
            _driver = null;
        }
        _running = false;
        RaiseStatus();
    }

    public async Task SendAsync(SendFrameRequest request, CancellationToken cancellationToken = default)
    {
        ValidateFrame(request);
        if (_driver?.IsOpen != true) throw new InvalidOperationException("CAN 设备未连接。");
        await _driver.SendAsync(request, cancellationToken);
        Interlocked.Increment(ref _sent);
        if (_driver is not SimulationDriver)
        {
            await OnFrameAsync(new CanFrame
            {
                Sequence = 0,
                Direction = FrameDirection.Tx,
                Id = request.Id,
                Extended = request.Extended,
                Remote = request.Remote,
                Data = request.Data
            });
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        ResetCapture();
        if (_driver?.IsOpen == true) await _driver.ClearAsync(cancellationToken);
        RaiseStatus();
    }

    public IReadOnlyList<CanFrame> GetFrames(int count = 200)
    {
        var clamped = Math.Clamp(count, 1, 5000);
        lock (_framesLock)
        {
            var take = Math.Min(clamped, _frameCount);
            if (take == 0) return [];
            var result = new CanFrame[take];
            var start = (_frameHead + (_frameCount - take)) % MaxRecentFrames;
            var firstPart = Math.Min(take, MaxRecentFrames - start);
            Array.Copy(_frames, start, result, 0, firstPart);
            if (firstPart < take)
                Array.Copy(_frames, 0, result, firstPart, take - firstPart);
            return result;
        }
    }

    public async IAsyncEnumerable<CanFrame> StreamFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<CanFrame>(new BoundedChannelOptions(2_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken)) yield return frame;
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }
    }

    private ValueTask OnFrameAsync(CanFrame frame) => OnFramesAsync([frame]);

    private ValueTask OnFramesAsync(IReadOnlyList<CanFrame> frames)
    {
        if (frames.Count == 0) return ValueTask.CompletedTask;
        var assigned = new CanFrame[frames.Count];
        long rxCount = 0;
        lock (_framesLock)
        {
            for (var i = 0; i < frames.Count; i++)
            {
                var frame = frames[i] with { Sequence = ++_sequence };
                assigned[i] = frame;
                if (_frameCount < MaxRecentFrames)
                {
                    var tail = (_frameHead + _frameCount) % MaxRecentFrames;
                    _frames[tail] = frame;
                    _frameCount++;
                }
                else
                {
                    _frames[_frameHead] = frame;
                    _frameHead = (_frameHead + 1) % MaxRecentFrames;
                }
                if (frame.Direction == FrameDirection.Rx) rxCount++;
            }
        }
        if (rxCount > 0) Interlocked.Add(ref _received, rxCount);
        if (!_subscribers.IsEmpty)
        {
            foreach (var subscriber in _subscribers.Values)
            {
                for (var i = 0; i < assigned.Length; i++) subscriber.Writer.TryWrite(assigned[i]);
            }
        }
        FramesReceived?.Invoke(this, assigned);
        var singleHandler = FrameReceived;
        if (singleHandler is not null)
        {
            for (var i = 0; i < assigned.Length; i++) singleHandler.Invoke(this, assigned[i]);
        }
        return ValueTask.CompletedTask;
    }

    private ValueTask OnDriverErrorAsync(Exception exception)
    {
        _running = false;
        _error = $"CAN 接收已自动停止：{exception.Message}";
        RaiseStatus();
        return ValueTask.CompletedTask;
    }

    private ICanDriver CreateDriver(string name) => _driverFactories.TryGetValue(name, out var factory)
        ? factory()
        : throw new ArgumentException($"未知驱动：{name}");

    private static string DisplayDriverName(string? name) => name switch
    {
        "Simulation" => "仿真设备", "Ginkgo" => "Ginkgo USB-CAN", null => "未连接", _ => name
    };

    private static void ValidateFrame(SendFrameRequest request)
    {
        var maxId = request.Extended ? 0x1FFFFFFFu : 0x7FFu;
        if (request.Id > maxId) throw new ArgumentOutOfRangeException(nameof(request.Id), $"帧 ID 超出{(request.Extended ? "扩展" : "标准")}帧范围。");
        if (request.Data.Length > 8) throw new ArgumentOutOfRangeException(nameof(request.Data), "经典 CAN 数据最多 8 字节。");
    }

    private void ResetCapture()
    {
        lock (_framesLock)
        {
            Array.Clear(_frames, 0, _frames.Length);
            _frameHead = 0;
            _frameCount = 0;
            _sequence = 0;
        }
        Interlocked.Exchange(ref _received, 0);
        Interlocked.Exchange(ref _sent, 0);
    }

    private void RaiseStatus() => StatusChanged?.Invoke(this, Status);

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        foreach (var channel in _subscribers.Values) channel.Writer.TryComplete();
        _subscribers.Clear();
    }
}
