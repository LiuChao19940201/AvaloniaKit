namespace AvaloniaKit.Models;

public enum ToolKind
{
    FundTracker,
    Netease,
    Weather,
    Douyin,
    Map
}

public sealed record ToolItem(ToolKind Kind, string Name, string Description)
{
    public bool IsFundTracker => Kind == ToolKind.FundTracker;
    public bool IsNetease => Kind == ToolKind.Netease;
    public bool IsWeather => Kind == ToolKind.Weather;
    public bool IsDouyin => Kind == ToolKind.Douyin;
    public bool IsMap => Kind == ToolKind.Map;
}
