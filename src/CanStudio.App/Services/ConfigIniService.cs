using System.Globalization;
using System.IO;
using System.Text;
using CanStudio.Models;

namespace CanStudio.Services;

/// <summary>
/// 将 CanStudio 全部设置导出/导入为人类可读的 UTF-8 INI 文件。
/// </summary>
public static class ConfigIniService
{
    public static void Save(string path, AppSettings settings)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("; CanStudio Configuration File");
        sb.AppendLine($"[Window]");
        sb.AppendLine($"Width={settings.WindowWidth.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Height={settings.WindowHeight.ToString(CultureInfo.InvariantCulture)}");
        if (settings.WindowLeft.HasValue)
            sb.AppendLine($"Left={settings.WindowLeft.Value.ToString(CultureInfo.InvariantCulture)}");
        if (settings.WindowTop.HasValue)
            sb.AppendLine($"Top={settings.WindowTop.Value.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"IsMaximized={settings.IsMaximized}");
        sb.AppendLine($"DarkMode={settings.DarkMode}");
        sb.AppendLine();

        sb.AppendLine("[Connection]");
        sb.AppendLine($"DriverTag={Escape(settings.DriverTag)}");
        if (settings.DeviceIndex.HasValue)
            sb.AppendLine($"DeviceIndex={settings.DeviceIndex.Value.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"DeviceSerialNumber={Escape(settings.DeviceSerialNumber)}");
        if (settings.Channel.HasValue)
            sb.AppendLine($"Channel={settings.Channel.Value.ToString(CultureInfo.InvariantCulture)}");
        if (settings.Bitrate.HasValue)
            sb.AppendLine($"Bitrate={settings.Bitrate.Value.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"ListenOnly={settings.ListenOnly}");
        sb.AppendLine();

        sb.AppendLine("[Display]");
        sb.AppendLine($"HideTxFrames={settings.HideTxFrames}");
        sb.AppendLine($"HideRxFrames={settings.HideRxFrames}");
        sb.AppendLine($"CurveMode={settings.CurveMode}");
        sb.AppendLine($"CurveFollowLatest={settings.CurveFollowLatest ?? true}");
        sb.AppendLine($"CurveXAxisMode={Escape(settings.CurveXAxisMode)}");
        sb.AppendLine($"SearchFilter={Escape(settings.SearchFilter)}");
        sb.AppendLine($"AutoScroll={settings.AutoScroll ?? true}");
        sb.AppendLine($"PauseDisplay={settings.PauseDisplay}");
        sb.AppendLine();

        sb.AppendLine("[BasicSend]");
        sb.AppendLine($"Id={Escape(settings.SendId)}");
        sb.AppendLine($"Data={Escape(settings.SendData)}");
        sb.AppendLine($"Extended={settings.SendExtended}");
        sb.AppendLine($"Remote={settings.SendRemote}");
        sb.AppendLine($"IntervalMs={Escape(settings.SendIntervalMs)}");
        sb.AppendLine();

        sb.AppendLine("[AdvancedSend]");
        sb.AppendLine($"OperationTabIndex={settings.OperationTabIndex.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Repeat={Escape(settings.AdvancedRepeat)}");
        sb.AppendLine($"FrameGapMs={Escape(settings.AdvancedFrameGapMs)}");
        sb.AppendLine($"BatchGapMs={Escape(settings.AdvancedBatchGapMs)}");
        var advancedItems = settings.AdvancedItems ?? [];
        sb.AppendLine($"Count={advancedItems.Count.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine();

        for (var i = 0; i < advancedItems.Count; i++)
        {
            var item = advancedItems[i];
            sb.AppendLine($"[AdvancedItem.{i}]");
            sb.AppendLine($"Sequence={item.Sequence.ToString(CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Enabled={item.Enabled}");
            sb.AppendLine($"FrameFormat={Escape(item.FrameFormat)}");
            sb.AppendLine($"FrameType={Escape(item.FrameType)}");
            sb.AppendLine($"Id={Escape(item.Id)}");
            sb.AppendLine($"Data={Escape(item.Data)}");
            sb.AppendLine($"Note={Escape(item.Note)}");
            sb.AppendLine();
        }

        var filterItems = settings.AdvancedFilterItems ?? [];
        sb.AppendLine("[AdvancedFilter]");
        sb.AppendLine($"Enabled={settings.AdvancedFilterEnabled == true}");
        sb.AppendLine($"Count={filterItems.Count.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine();

        for (var i = 0; i < filterItems.Count; i++)
        {
            var f = filterItems[i];
            sb.AppendLine($"[AdvancedFilter.{i}]");
            sb.AppendLine($"Enabled={f.Enabled}");
            sb.AppendLine($"FrameFormat={Escape(f.FrameFormat)}");
            sb.AppendLine($"FrameType={Escape(f.FrameType)}");
            sb.AppendLine($"Id={Escape(f.Id)}");
            sb.AppendLine();
        }

        var curves = settings.CurveItems ?? [];
        sb.AppendLine("[Curves]");
        sb.AppendLine($"Count={curves.Count.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine();

        for (var i = 0; i < curves.Count; i++)
        {
            var c = curves[i];
            sb.AppendLine($"[Curve.{i}]");
            sb.AppendLine($"Key={Escape(c.Key)}");
            sb.AppendLine($"Enabled={c.Enabled}");
            sb.AppendLine($"Name={Escape(c.Name)}");
            sb.AppendLine($"IdHex={Escape(c.IdHex)}");
            sb.AppendLine($"ByteFilter={Escape(c.ByteFilter)}");
            sb.AppendLine($"ByteRange={Escape(c.ByteRange)}");
            sb.AppendLine($"DataType={Escape(c.DataType)}");
            sb.AppendLine($"ByteOrder={Escape(c.ByteOrder)}");
            sb.AppendLine($"Scale={c.Scale.ToString("0.######", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"ColorHex={Escape(c.ColorHex)}");
            sb.AppendLine();
        }

        var tempPath = path + ".tmp";
        try
        {
            File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(false));
            File.Move(tempPath, path, true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    public static AppSettings Load(string path)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;

        foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line[1..^1].Trim();
                if (!sections.TryGetValue(name, out current))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[name] = current;
                }
                continue;
            }
            if (current is null) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = Unescape(line[(eq + 1)..]);
            current[key] = value;
        }

        if (sections.Count == 0)
            throw new InvalidDataException("INI 文件中未找到有效配置节。");

        string? GetStr(string section, string key) =>
            sections.TryGetValue(section, out var dict) && dict.TryGetValue(key, out var val) ? val : null;

        bool GetBool(string section, string key, bool fallback = false)
        {
            var raw = GetStr(section, key);
            return bool.TryParse(raw, out var b) ? b : fallback;
        }

        int? GetInt(string section, string key)
        {
            var raw = GetStr(section, key);
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        }

        double? GetDouble(string section, string key)
        {
            var raw = GetStr(section, key);
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        var settings = new AppSettings
        {
            WindowWidth = GetDouble("Window", "Width") ?? 1440,
            WindowHeight = GetDouble("Window", "Height") ?? 900,
            WindowLeft = GetDouble("Window", "Left"),
            WindowTop = GetDouble("Window", "Top"),
            IsMaximized = GetBool("Window", "IsMaximized"),
            DarkMode = GetBool("Window", "DarkMode"),

            DriverTag = GetStr("Connection", "DriverTag"),
            DeviceIndex = GetInt("Connection", "DeviceIndex"),
            DeviceSerialNumber = GetStr("Connection", "DeviceSerialNumber"),
            Channel = GetInt("Connection", "Channel"),
            Bitrate = GetInt("Connection", "Bitrate"),
            ListenOnly = GetBool("Connection", "ListenOnly"),

            HideTxFrames = GetBool("Display", "HideTxFrames"),
            HideRxFrames = GetBool("Display", "HideRxFrames"),
            CurveMode = GetBool("Display", "CurveMode"),
            CurveFollowLatest = GetStr("Display", "CurveFollowLatest") is not null ? GetBool("Display", "CurveFollowLatest", true) : null,
            CurveXAxisMode = GetStr("Display", "CurveXAxisMode"),
            SearchFilter = GetStr("Display", "SearchFilter"),
            AutoScroll = GetStr("Display", "AutoScroll") is not null ? GetBool("Display", "AutoScroll", true) : null,
            PauseDisplay = GetBool("Display", "PauseDisplay"),

            SendId = GetStr("BasicSend", "Id"),
            SendData = GetStr("BasicSend", "Data"),
            SendExtended = GetBool("BasicSend", "Extended"),
            SendRemote = GetBool("BasicSend", "Remote"),
            SendIntervalMs = GetStr("BasicSend", "IntervalMs"),

            OperationTabIndex = GetInt("AdvancedSend", "OperationTabIndex") ?? 0,
            AdvancedRepeat = GetStr("AdvancedSend", "Repeat"),
            AdvancedFrameGapMs = GetStr("AdvancedSend", "FrameGapMs"),
            AdvancedBatchGapMs = GetStr("AdvancedSend", "BatchGapMs"),
            AdvancedFilterEnabled = GetStr("AdvancedFilter", "Enabled") is not null ? GetBool("AdvancedFilter", "Enabled") : null
        };

        var advCount = Math.Clamp(GetInt("AdvancedSend", "Count") ?? 0, 0, 999);
        for (var i = 0; i < advCount; i++)
        {
            var sec = $"AdvancedItem.{i}";
            if (!sections.ContainsKey(sec)) continue;
            settings.AdvancedItems.Add(new AdvancedSendItem
            {
                Sequence = GetInt(sec, "Sequence") ?? (i + 1),
                Enabled = GetBool(sec, "Enabled"),
                FrameFormat = GetStr(sec, "FrameFormat") ?? "标准帧",
                FrameType = GetStr(sec, "FrameType") ?? "数据帧",
                Id = GetStr(sec, "Id") ?? string.Empty,
                Data = GetStr(sec, "Data") ?? string.Empty,
                Note = GetStr(sec, "Note") ?? string.Empty
            });
        }

        var filterCount = Math.Clamp(GetInt("AdvancedFilter", "Count") ?? 0, 0, 999);
        var filterList = new List<AdvancedFilterItem>(filterCount);
        for (var i = 0; i < filterCount; i++)
        {
            var sec = $"AdvancedFilter.{i}";
            if (!sections.ContainsKey(sec)) continue;
            filterList.Add(new AdvancedFilterItem
            {
                Enabled = GetBool(sec, "Enabled", true),
                FrameFormat = GetStr(sec, "FrameFormat") ?? "标准帧",
                FrameType = GetStr(sec, "FrameType") ?? "数据帧",
                Id = GetStr(sec, "Id") ?? string.Empty
            });
        }
        settings.AdvancedFilterItems = filterList;

        var curveCount = Math.Clamp(GetInt("Curves", "Count") ?? 0, 0, 32);
        var curveList = new List<CurveSeriesConfig>(curveCount);
        for (var i = 0; i < curveCount; i++)
        {
            var sec = $"Curve.{i}";
            if (!sections.ContainsKey(sec)) continue;
            curveList.Add(new CurveSeriesConfig
            {
                Key = GetStr(sec, "Key") ?? Guid.NewGuid().ToString("N"),
                Enabled = GetBool(sec, "Enabled", true),
                Name = GetStr(sec, "Name") ?? string.Empty,
                IdHex = GetStr(sec, "IdHex") ?? string.Empty,
                ByteFilter = GetStr(sec, "ByteFilter") ?? string.Empty,
                ByteRange = GetStr(sec, "ByteRange") ?? "0-1",
                DataType = GetStr(sec, "DataType") ?? "无符号整型",
                ByteOrder = GetStr(sec, "ByteOrder") ?? "小端",
                Scale = GetDouble(sec, "Scale") ?? 1.0,
                ColorHex = GetStr(sec, "ColorHex") ?? CurveSeriesConfig.Palette[i % CurveSeriesConfig.Palette.Length]
            });
        }
        settings.CurveItems = curveList;

        return settings;
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\r", "\\r", StringComparison.Ordinal)
                    .Replace("\n", "\\n", StringComparison.Ordinal);
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal)) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                sb.Append(next switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    '\\' => '\\',
                    _ => next
                });
            }
            else
            {
                sb.Append(value[i]);
            }
        }
        return sb.ToString();
    }
}
