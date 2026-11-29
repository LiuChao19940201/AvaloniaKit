using AvaloniaKit.Models;
using AvaloniaKit.Resources;
using AvaloniaKit.Services;
using AvaloniaKit.ViewModels.UserControls.Tools;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace AvaloniaKit.UiTests;

public class MapSettingsTests
{
    [Fact]
    public void MapSettingsState_DefaultIsEmpty_AndRoundTripsJson()
    {
        var def = MapSettingsState.CreateDefault();
        Assert.Empty(def.Keys);
        Assert.Equal("", def.SelectedKeyId);

        def.Keys.Add(new MapApiKeyItem
        {
            Id = "map-1",
            Name = "我的高德 Key",
            ApiKey = "abcdef1234567890abcdef1234567890",
            SecurityJsCode = "0987654321fedcba0987654321fedcba",
        });
        def.SelectedKeyId = "map-1";

        var json = def.ToJson();
        var restored = MapSettingsState.FromJson(json);

        Assert.Equal("map-1", restored.SelectedKeyId);
        Assert.Single(restored.Keys);
        Assert.Equal("我的高德 Key", restored.Keys[0].Name);
        Assert.Equal("abcdef1234567890abcdef1234567890", restored.Keys[0].ApiKey);
        Assert.Equal("0987654321fedcba0987654321fedcba", restored.Keys[0].SecurityJsCode);
        Assert.Equal("abcd...7890", restored.Keys[0].MaskedKey);
        Assert.Equal("0987...dcba", restored.Keys[0].MaskedSecurity);
    }

    [Fact]
    public void MapHtml_Build_InjectsUserProvidedCredentials_WithoutHardcodedLegacyKeys()
    {
        var html = MapHtml.Build("lively", "test_key_123", "test_sec_456");

        Assert.Contains("key=test_key_123", html, StringComparison.Ordinal);
        Assert.Contains("securityJsCode: 'test_sec_456'", html, StringComparison.Ordinal);
        Assert.Contains("var voiceId = 'lively';", html, StringComparison.Ordinal);
        Assert.DoesNotContain("4b91b6eb", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("94f892d9", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MapViewModel_KeyLifecycle_ControlsOverlayAndPersistence()
    {
        var mapService = new StubMapService();
        var store = new InMemoryLocalDataService();
        var vm = new MapViewModel(mapService, store);

        vm.OnNavigatedTo();
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(vm.HasService);
        Assert.False(vm.HasConfiguredKey);
        Assert.True(vm.NeedsKeySetup);
        Assert.Equal(0, mapService.ShowCount);

        vm.OpenSettingsDrawerCommand.Execute(null);
        Assert.True(vm.IsSettingsDrawerOpen);

        vm.EditingKeyName = "测试地图 Key";
        vm.EditingKeyValue = "11112222333344445555666677778888";
        vm.EditingSecurityValue = "aaaa2222bbbb4444cccc6666dddd8888";
        await vm.SaveCurrentApiKeyCommand.ExecuteAsync(null);

        Assert.True(vm.HasConfiguredKey);
        Assert.False(vm.NeedsKeySetup);
        Assert.Single(vm.ApiKeys);
        var savedJson = store.GetSync(MapSettingsState.StorageKey);
        Assert.False(string.IsNullOrWhiteSpace(savedJson));
        Assert.Contains("11112222333344445555666677778888", savedJson, StringComparison.Ordinal);

        vm.CloseSettingsDrawerCommand.Execute(null);
        Assert.False(vm.IsSettingsDrawerOpen);
        Assert.Equal(1, mapService.ShowCount);
        Assert.Contains("11112222333344445555666677778888", mapService.LastHtml, StringComparison.Ordinal);
        Assert.Contains("aaaa2222bbbb4444cccc6666dddd8888", mapService.LastHtml, StringComparison.Ordinal);

        int hideBeforeOpen = mapService.HideCount;
        vm.OpenSettingsDrawerCommand.Execute(null);
        Assert.True(mapService.HideCount > hideBeforeOpen);

        await vm.DeleteApiKeyCommand.ExecuteAsync(null);
        Assert.Empty(vm.ApiKeys);
        Assert.False(vm.HasConfiguredKey);
        Assert.True(vm.NeedsKeySetup);
    }

    private sealed class StubMapService : IMapService
    {
        public int ShowCount { get; private set; }
        public int HideCount { get; private set; }
        public string LastHtml { get; private set; } = "";

        public event EventHandler? ExitRequested;
        public event EventHandler<string>? MessageReceived;

        public void Show(string html, double topOffsetDip)
        {
            ShowCount++;
            LastHtml = html;
        }

        public void Hide() => HideCount++;

        public void SuppressWarnings()
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            MessageReceived?.Invoke(this, "");
        }
    }

    private sealed class InMemoryLocalDataService : ILocalDataService
    {
        private readonly Dictionary<string, string> _settings = new();
        private byte[]? _avatar;

        public Task SaveAvatarAsync(byte[] imageData)
        {
            _avatar = imageData;
            return Task.CompletedTask;
        }

        public Task<byte[]?> LoadAvatarAsync() => Task.FromResult(_avatar);

        public Task SaveSettingAsync(string key, string value)
        {
            _settings[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSettingAsync(string key) =>
            Task.FromResult(_settings.TryGetValue(key, out var val) ? val : null);

        public string? GetSync(string key) =>
            _settings.TryGetValue(key, out var val) ? val : null;
    }
}
