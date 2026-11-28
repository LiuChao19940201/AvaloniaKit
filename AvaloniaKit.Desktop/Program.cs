using Avalonia;
using Avalonia.Media;
using AvaloniaKit.Desktop.Services;
using AvaloniaKit.Services;
using AvaloniaKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;

namespace AvaloniaKit.Desktop;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // ═══ 组合根：必须在 App 启动前完成服务注册 ═══
        var appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AvaloniaKit");
        Directory.CreateDirectory(appDataPath);

        // ★ 启动日志（exe 同级 Logs 目录）：自动判定并记录 JIT / AOT 编译模式
        LoggerHelper.Instance.WriteStartup("Desktop");

        var services = new ServiceCollection();
        services.AddSingleton<ILocalDataService>(
            new FileLocalDataService(appDataPath));
        services.AddSingleton<IImagePickerService, DesktopImagePickerService>();
        services.AddSingleton<IAudioService, DesktopAudioService>();
        services.AddSingleton<IDouyinService, DesktopDouyinService>();
        services.AddSingleton<IMapService, DesktopMapService>();
        services.AddSingleton<IAiVoiceService, DesktopAiVoiceService>();
        // 设备反馈（游戏音效/震动三端一致）
        services.AddSingleton<IDeviceService, DesktopDeviceService>();
        App.Services = services.AddAvaloniaKitCore().BuildServiceProvider();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
                FontFallbacks =
                [
                    new FontFallback { FontFamily = new FontFamily("Segoe UI Emoji") },
                    new FontFallback { FontFamily = new FontFamily("Microsoft YaHei") }
                ]
            })
            .LogToTrace();
}
