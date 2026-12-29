using System.Globalization;
using CanStudio.Models;

namespace CanStudio.Services;

public readonly record struct FilterKey(bool Extended, bool Remote, uint? Id)
{
    public static bool TryParse(AdvancedFilterItem item, out FilterKey key)
    {
        key = new(item.FrameFormat == "扩展帧", item.FrameType == "远程帧", null);
        var text = item.Id.Trim();
        if (text.Length == 0) return true;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
            || id > (key.Extended ? 0x1FFFFFFFu : 0x7FFu)) return false;
        key = key with { Id = id };
        return true;
    }
}

public sealed class AdvancedFilterService
{
    private readonly HashSet<FilterKey> _rules = [];
    public int Count => _rules.Count;

    public bool Matches(CanFrame frame) =>
        _rules.Contains(new(frame.Extended, frame.Remote, frame.Id)) ||
        _rules.Contains(new(frame.Extended, frame.Remote, null));

    public void Compile(IEnumerable<AdvancedFilterItem> items)
    {
        _rules.Clear();
        foreach (var item in items)
            if (item.Enabled && FilterKey.TryParse(item, out var key)) _rules.Add(key);
    }

    // 使用未过滤的缓存，避免应用筛选后其他 ID 从候选列表消失。
    public static IEnumerable<AdvancedFilterItem> Candidates(IEnumerable<CanFrame> frames,
        IEnumerable<DbcMessage> messages, IEnumerable<AdvancedFilterItem> existing)
    {
        var keys = new HashSet<FilterKey>();
        foreach (var frame in frames) keys.Add(new(frame.Extended, frame.Remote, frame.Id));
        foreach (var message in messages) keys.Add(new(message.Extended, false, message.Id));
        foreach (var item in existing)
            if (FilterKey.TryParse(item, out var key)) keys.Remove(key);

        foreach (var key in keys.OrderBy(k => k.Id).ThenBy(k => k.Extended).ThenBy(k => k.Remote))
            yield return new AdvancedFilterItem
            {
                Enabled = false,
                FrameFormat = key.Extended ? "扩展帧" : "标准帧",
                FrameType = key.Remote ? "远程帧" : "数据帧",
                Id = key.Extended ? $"{key.Id:X8}" : $"{key.Id:X3}"
            };
    }
}
