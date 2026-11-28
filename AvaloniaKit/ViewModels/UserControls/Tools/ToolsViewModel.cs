using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System.Collections.Generic;

namespace AvaloniaKit.ViewModels.UserControls.Tools;

public partial class ToolsViewModel : PageViewModelBase
{
    public override string Title => "工具";

    public IReadOnlyList<ToolItem> ToolItems { get; } =
    [
        new(ToolKind.Netease, "网易云音乐", "私人漫游 · 推荐、排行、搜索"),
        new(ToolKind.Douyin, "抖音", "刷短视频 · 上下滑切换 · 双击点赞"),
        new(ToolKind.Map, "高德地图", "查路线 · 真实导航 · 语音播报"),
        new(ToolKind.Weather, "天气预报", "实时天气 · 24小时与7日预报 · 多城市"),
        new(ToolKind.FundTracker, "基金自选", "点击查看自选基金实时净值"),
    ];

    [RelayCommand]
    private void OpenTool(ToolItem? item)
    {
        var messenger = WeakReferenceMessenger.Default;
        switch (item?.Kind)
        {
            case ToolKind.FundTracker:
                messenger.Send(new NavigateToFundTrackerMessage());
                break;
            case ToolKind.Netease:
                messenger.Send(new NavigateToNeteaseMessage());
                break;
            case ToolKind.Weather:
                messenger.Send(new NavigateToWeatherMessage());
                break;
            case ToolKind.Douyin:
                messenger.Send(new NavigateToDouyinMessage());
                break;
            case ToolKind.Map:
                messenger.Send(new NavigateToMapMessage());
                break;
        }
    }
}
