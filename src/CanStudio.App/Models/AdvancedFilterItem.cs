namespace CanStudio.Models;

public sealed class AdvancedFilterItem
{
    public bool Enabled { get; set; } = true;
    public string FrameFormat { get; set; } = "标准帧";
    public string FrameType { get; set; } = "数据帧";
    public string Id { get; set; } = string.Empty;
}
