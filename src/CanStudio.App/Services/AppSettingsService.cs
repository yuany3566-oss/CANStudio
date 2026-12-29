using System.IO;
using System.Text.Json;
using CanStudio.Models;

namespace CanStudio.Services;

public sealed class AppSettings
{
    public double WindowWidth { get; set; } = 1440;
    public double WindowHeight { get; set; } = 900;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool IsMaximized { get; set; }
    public DateTimeOffset? LastUpToDateUtc { get; set; }
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool DarkMode { get; set; }

    // 设备连接设置
    public string? DriverTag { get; set; }
    public int? DeviceIndex { get; set; }
    public string? DeviceSerialNumber { get; set; }
    public int? Channel { get; set; }
    public int? Bitrate { get; set; }
    public bool ListenOnly { get; set; }

    // 显示与筛选设置
    public bool HideTxFrames { get; set; }
    public bool HideRxFrames { get; set; }
    public bool CurveMode { get; set; }
    public bool? CurveFollowLatest { get; set; }
    public string? CurveXAxisMode { get; set; }
    public string? SearchFilter { get; set; }
    public bool? AutoScroll { get; set; }
    public bool PauseDisplay { get; set; }

    // 基本操作发送设置
    public string? SendId { get; set; }
    public string? SendData { get; set; }
    public bool SendExtended { get; set; }
    public bool SendRemote { get; set; }
    public string? SendIntervalMs { get; set; }

    public List<AdvancedSendItem> AdvancedItems { get; set; } = [];
    public bool? AdvancedFilterEnabled { get; set; }
    public List<AdvancedFilterItem>? AdvancedFilterItems { get; set; }
    public int OperationTabIndex { get; set; }
    public string? AdvancedRepeat { get; set; }
    public string? AdvancedFrameGapMs { get; set; }
    public string? AdvancedBatchGapMs { get; set; }
    public List<CurveSeriesConfig>? CurveItems { get; set; }

    // DBC 数据库设置
    public string? DbcFilePath { get; set; }
    public bool DbcEnabled { get; set; }
}

public static class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CanStudio",
        "settings.json");

    public static AppSettings? Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = SettingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporaryPath, SettingsPath, true);
    }
}
