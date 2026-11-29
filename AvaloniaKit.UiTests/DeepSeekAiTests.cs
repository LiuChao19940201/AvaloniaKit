using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using AvaloniaKit.Services;
using AvaloniaKit.ViewModels.UserControls.Ai;
using AvaloniaKit.ViewModels.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AvaloniaKit.UiTests;

public class DeepSeekAiTests
{
    [Fact]
    public void SettingsSerialization_RoundTrip_PreservesKeysAndVoice()
    {
        var state = DeepSeekSettingsState.CreateDefault();
        state.Keys.Add(new DeepSeekApiKeyItem
        {
            Id = "custom-1",
            Name = "工作 Key",
            ApiKey = "sk-test-1234567890"
        });
        state.SelectedKeyId = "custom-1";
        state.SelectedVoiceId = "MSTTS_V110_zhCN_KangkangM";
        state.AutoSpeak = true;

        var json = state.ToJson();
        var restored = DeepSeekSettingsState.FromJson(json);

        Assert.Equal("custom-1", restored.SelectedKeyId);
        Assert.Equal("MSTTS_V110_zhCN_KangkangM", restored.SelectedVoiceId);
        Assert.True(restored.AutoSpeak);
        Assert.Equal(2, restored.Keys.Count);
        Assert.Equal(DeepSeekSettingsState.DefaultApiKey, restored.Keys[0].ApiKey);
        Assert.Equal("sk-test-1234567890", restored.Keys[1].ApiKey);
    }

    [Fact]
    public void SseLineParser_ParsesReasoningAndContentDeltas()
    {
        var reasoningLine = """data: {"choices":[{"delta":{"reasoning_content":"先分析问题"}}]}""";
        var cont1 = DeepSeekApiService.ParseSseDataLine(reasoningLine, out var r1, out var c1);
        Assert.True(cont1);
        Assert.Equal("先分析问题", r1);
        Assert.Null(c1);

        var contentLine = """data: {"choices":[{"delta":{"content":"你好，我是 DeepSeek"}}]}""";
        var cont2 = DeepSeekApiService.ParseSseDataLine(contentLine, out var r2, out var c2);
        Assert.True(cont2);
        Assert.Null(r2);
        Assert.Equal("你好，我是 DeepSeek", c2);

        var doneLine = "data: [DONE]";
        var cont3 = DeepSeekApiService.ParseSseDataLine(doneLine, out _, out _);
        Assert.False(cont3);
    }

    [Fact]
    public void SpeechTextSanitizer_StripsMarkdownSyntax()
    {
        var raw = "## 标题\n这是 **重点** 和 `inline` 代码。\n```csharp\nvar x = 1;\n```\n详情见 [文档](https://example.com)。";
        var clean = AiSpeechTextSanitizer.Sanitize(raw);

        Assert.DoesNotContain("##", clean);
        Assert.DoesNotContain("**", clean);
        Assert.DoesNotContain("```", clean);
        Assert.DoesNotContain("https://example.com", clean);
        Assert.Contains("重点", clean);
        Assert.Contains("文档", clean);
    }

    [Fact]
    public void AiHubViewModel_HasDeepSeekFirst_AndNavigates()
    {
        var services = new ServiceCollection().AddAvaloniaKitCore().BuildServiceProvider();
        var mainVm = services.GetRequiredService<MainWindowViewModel>();
        var aiHub = services.GetRequiredService<AiHubViewModel>();
        var deepSeek = services.GetRequiredService<DeepSeekViewModel>();

        Assert.NotEmpty(aiHub.Providers);
        Assert.Equal(AiProviderKind.DeepSeek, aiHub.Providers[0].Kind);
        Assert.True(aiHub.Providers[0].IsAvailable);

        mainVm.SwitchToAiCommand.Execute(null);
        Assert.Same(aiHub, mainVm.CurrentPage);
        Assert.True(mainVm.IsAiActive);

        aiHub.OpenProviderCommand.Execute(aiHub.Providers[0]);
        Assert.Same(deepSeek, mainVm.CurrentPage);

        deepSeek.GoBackCommand.Execute(null);
        Assert.Same(aiHub, mainVm.CurrentPage);
    }

    [Fact]
    public void DeepSeekViewModel_KeyAndVoiceManagement_PersistsSettings()
    {
        var store = new InMemoryLocalDataService();
        var voice = new NullAiVoiceService();
        var vm = new DeepSeekViewModel(
            new DeepSeekApiService(),
            new WebSearchService(),
            store,
            null,
            voice);

        Assert.Single(vm.ApiKeys);
        Assert.Empty(DeepSeekSettingsState.DefaultApiKey);
        Assert.Equal(DeepSeekSettingsState.DefaultApiKey, vm.EditingKeyValue);
        Assert.True(vm.IsAutoSpeakEnabled);
        Assert.True(vm.AvailableVoices.Count >= 3);

        vm.AddNewApiKeyCommand.Execute(null);
        vm.EditingKeyName = "备用 Key";
        vm.EditingKeyValue = "sk-backup-999999";
        vm.SaveCurrentApiKeyCommand.Execute(null);

        var targetVoice = vm.AvailableVoices[2];
        vm.SelectVoiceCommand.Execute(targetVoice);

        Assert.Equal(2, vm.ApiKeys.Count);
        Assert.Equal(targetVoice.Id, vm.SelectedVoiceId);
        Assert.Equal(targetVoice.Id, voice.CurrentVoiceId);

        var savedJson = store.GetSync("deepseek_settings_v2");
        Assert.False(string.IsNullOrWhiteSpace(savedJson));
        var parsed = DeepSeekSettingsState.FromJson(savedJson);
        Assert.Equal(2, parsed.Keys.Count);
        Assert.Equal("sk-backup-999999", parsed.Keys[1].ApiKey);
        Assert.Equal(targetVoice.Id, parsed.SelectedVoiceId);
        Assert.True(parsed.AutoSpeak);
    }

    [Fact]
    public async Task DeepSeekViewModel_MigratesLegacyV1Settings_AndEnablesAutoSpeak()
    {
        var store = new InMemoryLocalDataService();
        var legacy = DeepSeekSettingsState.CreateDefault();
        legacy.AutoSpeak = false;
        legacy.SelectedVoiceId = "MSTTS_V110_zhCN_KangkangM";
        await store.SaveSettingAsync("deepseek_settings_v1", legacy.ToJson());

        var vm = new DeepSeekViewModel(
            new DeepSeekApiService(),
            new WebSearchService(),
            store,
            null,
            new NullAiVoiceService());

        await Task.Delay(120, TestContext.Current.CancellationToken);

        Assert.True(vm.IsAutoSpeakEnabled);
        Assert.Equal("MSTTS_V110_zhCN_KangkangM", vm.SelectedVoiceId);
        var migratedJson = store.GetSync("deepseek_settings_v2");
        Assert.False(string.IsNullOrWhiteSpace(migratedJson));
        var migrated = DeepSeekSettingsState.FromJson(migratedJson);
        Assert.True(migrated.AutoSpeak);
        Assert.Equal("MSTTS_V110_zhCN_KangkangM", migrated.SelectedVoiceId);
    }

    [Fact]
    public void SoftKeyboardTracker_UpdatesAndNotifiesHeight()
    {
        double latest = -1;
        void Handler(object? _, double h) => latest = h;

        SoftKeyboardTracker.UpdateHeight(0);
        SoftKeyboardTracker.HeightChanged += Handler;
        try
        {
            SoftKeyboardTracker.UpdateHeight(285.6);
            Assert.Equal(285.6, SoftKeyboardTracker.CurrentHeightDip);
            Assert.Equal(285.6, latest);

            SoftKeyboardTracker.UpdateHeight(0);
            Assert.Equal(0, SoftKeyboardTracker.CurrentHeightDip);
            Assert.Equal(0, latest);
        }
        finally
        {
            SoftKeyboardTracker.HeightChanged -= Handler;
        }
    }

    [Fact]
    public void DeepSeekViewModel_ToggleToTextMode_RaisesFocusInput()
    {
        var vm = new DeepSeekViewModel();
        var focused = false;
        vm.FocusInputRequested += (_, _) => focused = true;

        Assert.True(vm.IsVoiceInputMode);
        Assert.False(vm.IsWebSearchEnabled);
        vm.ToggleInputModeCommand.Execute(null);

        Assert.False(vm.IsVoiceInputMode);
        Assert.True(focused);
    }

    [Fact]
    public void SherpaModelManager_ReturnsExpectedPaths()
    {
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ak_sherpa_test_" + System.Guid.NewGuid().ToString("N"));
        var (modelPath, tokensPath) = SherpaModelManager.GetModelPaths(tempRoot);

        Assert.EndsWith("model.int8.onnx", modelPath);
        Assert.EndsWith("tokens.txt", tokensPath);
        Assert.False(SherpaModelManager.IsModelReady(tempRoot));
    }

    [Fact]
    public async Task DeepSeekViewModel_HoldVoice_UpdatesLiveTextRealtime_AndIgnoresStatusMessage()
    {
        var voice = new FakeLiveVoiceService();
        var vm = new DeepSeekViewModel(
            new DeepSeekApiService(),
            new WebSearchService(),
            new InMemoryLocalDataService(),
            null,
            voice);

        vm.BeginHoldVoice();
        Assert.True(vm.IsRecordingOverlayVisible);

        voice.EmitPartial("今天");
        Assert.Equal("今天", vm.RecordingLiveText);

        // 状态提示不得覆盖实时转写文本，也不得在无有效语音时被误发出去
        voice.EmitStatus("正在下载语音识别模型");
        Assert.Equal("今天", vm.RecordingLiveText);

        voice.EmitPartial("今天天气不错");
        Assert.Equal("今天天气不错", vm.RecordingLiveText);

        vm.UpdateHoldCancelState(true);
        await vm.EndHoldVoiceAsync();

        Assert.False(vm.IsRecordingOverlayVisible);
        Assert.Empty(vm.Messages);

        // 验证仅有 StatusMessage 而无识别文本时松手不会误发消息
        vm.BeginHoldVoice();
        voice.EmitStatus("正在准备语音引擎");
        Assert.Equal("", vm.RecordingLiveText);
        voice.CompleteListen(null);
        await vm.EndHoldVoiceAsync();

        Assert.Equal("", vm.RecordingLiveText);
        Assert.Empty(vm.Messages);
    }

    [Fact]
    public void DeepSeekViewModel_VoiceCall_UpdatesLiveTranscriptRealtime()
    {
        var voice = new FakeLiveVoiceService();
        var vm = new DeepSeekViewModel(
            new DeepSeekApiService(),
            new WebSearchService(),
            new InMemoryLocalDataService(),
            null,
            voice);

        // 未填写 Key 时禁止进入通话并弹出设置抽屉
        vm.StartVoiceCallCommand.Execute(null);
        Assert.False(vm.IsVoiceCallActive);
        Assert.True(vm.IsSettingsDrawerOpen);

        // 手动配置测试用模拟 Key 后即可开启通话
        vm.EditingKeyValue = "sk-test-voice-call";
        vm.SaveCurrentApiKeyCommand.Execute(null);
        vm.IsSettingsDrawerOpen = false;

        vm.StartVoiceCallCommand.Execute(null);
        Assert.True(vm.IsVoiceCallActive);

        voice.EmitPartial("你好助手");
        Assert.Equal("你好助手", vm.VoiceCallUserTranscript);

        voice.EmitPartial("你好助手，今天怎么样");
        Assert.Equal("你好助手，今天怎么样", vm.VoiceCallUserTranscript);

        vm.EndVoiceCallCommand.Execute(null);
        Assert.False(vm.IsVoiceCallActive);
    }

    private sealed class FakeLiveVoiceService : IAiVoiceService
    {
        private static readonly IReadOnlyList<AiVoiceOption> PresetVoices =
        [
            new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "Mock", "zh-CN"),
        ];

        private TaskCompletionSource<string?>? _listenTcs;

        public string CurrentVoiceId { get; set; } = PresetVoices[0].Id;
        public bool IsSpeaking { get; private set; }
        public bool IsListening { get; private set; }
        public bool SupportsSpeechRecognition => true;

        public event EventHandler? SpeakCompleted;
        public event EventHandler<string>? PartialSpeechRecognized;
        public event EventHandler<double>? InputLevelChanged;
        public event EventHandler<string>? SpeechError;
        public event EventHandler<string>? StatusMessage;

        public IReadOnlyList<AiVoiceOption> GetAvailableVoices() => PresetVoices;
        public void WarmUp() { }

        public Task SpeakAsync(string text, string? voiceId = null, CancellationToken ct = default)
        {
            IsSpeaking = false;
            SpeakCompleted?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public void StopSpeaking() => IsSpeaking = false;

        public Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
        {
            IsListening = true;
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _listenTcs = tcs;
            ct.Register(() => tcs.TrySetResult(null));
            return tcs.Task;
        }

        public void StopListening()
        {
            IsListening = false;
            _listenTcs?.TrySetResult(null);
        }

        public void CancelListening()
        {
            IsListening = false;
            _listenTcs?.TrySetResult(null);
        }

        public void EmitPartial(string text) => PartialSpeechRecognized?.Invoke(this, text);
        public void EmitStatus(string message) => StatusMessage?.Invoke(this, message);
        public void CompleteListen(string? text)
        {
            IsListening = false;
            _listenTcs?.TrySetResult(text);
        }

        public void RaiseUnusedWarningsSuppress()
        {
            _ = SpeechError;
            InputLevelChanged?.Invoke(this, 0);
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
