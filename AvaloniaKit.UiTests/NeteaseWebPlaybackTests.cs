using AvaloniaKit.Api;
using AvaloniaKit.Resources;
using AvaloniaKit.Services;
using AvaloniaKit.ViewModels.UserControls.Tools;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AvaloniaKit.UiTests;

public class NeteaseWebPlaybackTests
{
    [Fact]
    public void NormalizeHttpsUrl_UpgradesNeteaseHttpOnly()
    {
        Assert.Equal(
            "https://m701.music.126.net/a/b.mp3",
            NeteaseApi.NormalizeHttpsUrl("http://m701.music.126.net/a/b.mp3"));
        Assert.Equal(
            "https://p1.music.126.net/cover.jpg",
            NeteaseApi.NormalizeHttpsUrl("http://p1.music.126.net/cover.jpg"));
        Assert.Equal(
            "https://music.163.com/song/media/outer/url?id=123.mp3",
            NeteaseApi.NormalizeHttpsUrl("http://music.163.com/song/media/outer/url?id=123.mp3"));
        Assert.Equal(
            "https://m801.music.126.net/already.mp3",
            NeteaseApi.NormalizeHttpsUrl("https://m801.music.126.net/already.mp3"));
        Assert.Equal(
            "http://example.com/other.mp3",
            NeteaseApi.NormalizeHttpsUrl("http://example.com/other.mp3"));
        Assert.Equal("", NeteaseApi.NormalizeHttpsUrl(""));
    }

    [Fact]
    public void TryExtractSongIdFromUrl_ExtractsIdFromMetingUrl()
    {
        Assert.Equal(
            1973665667L,
            NeteaseApi.TryExtractSongIdFromUrl("https://api.injahow.cn/meting/?server=netease&type=url&id=1973665667"));
        Assert.Equal(
            287398L,
            NeteaseApi.TryExtractSongIdFromUrl("https://api.qijieya.cn/meting/?id=287398&type=url"));
        Assert.Equal(0L, NeteaseApi.TryExtractSongIdFromUrl("https://example.com/no-id"));
        Assert.Equal(0L, NeteaseApi.TryExtractSongIdFromUrl(null));
    }

    [Fact]
    public void CandidateEndpoints_ContainMetingAndMirrorFallbacks()
    {
        var metingUrls = NeteaseApi.MetingSongAudioUrls(1973665667L);
        Assert.True(metingUrls.Count >= 2);
        Assert.Contains(metingUrls, u => u.Contains("api.injahow.cn/meting/", StringComparison.Ordinal) && u.Contains("id=1973665667", StringComparison.Ordinal));
        Assert.Contains(metingUrls, u => u.Contains("api.qijieya.cn/meting/", StringComparison.Ordinal));

        var mirrorUrls = NeteaseApi.SongUrlMirrorEndpoints(1973665667L);
        Assert.True(mirrorUrls.Count >= 4);
        Assert.Contains(mirrorUrls, u => u.Contains("/song/url/v1?id=1973665667&level=standard", StringComparison.Ordinal));
        Assert.Contains(mirrorUrls, u => u.Contains("/song/url?id=1973665667", StringComparison.Ordinal));

        var playlistUrls = NeteaseApi.MetingPlaylistUrls(3778678L);
        Assert.True(playlistUrls.Count >= 2);
        Assert.StartsWith("https://api.injahow.cn/meting/", playlistUrls[0], StringComparison.Ordinal);
        Assert.StartsWith("https://api.injahow.cn/meting/", metingUrls[0], StringComparison.Ordinal);
    }

    [Fact]
    public void NeteaseSongItem_SettingCoverUrl_DefersLoadingUntilVisible()
    {
        var item = new NeteaseSongItem
        {
            Id = 1973665667L,
            Name = "海屿你",
            Artist = "马也_Crabbit",
            CoverUrl = "http://invalid-host.local/test-cover.jpg",
        };

        Assert.True(item.HasCover);
        Assert.Equal("http://invalid-host.local/test-cover.jpg", item.CoverUrl);
    }

    [Fact]
    public void DouyinHtml_Build_IncludesAuthorCoverBannerAndFallback()
    {
        var html = DouyinHtml.Build(1, "[]");

        Assert.Contains("id=\"pCoverImg\"", html, StringComparison.Ordinal);
        Assert.Contains(".p-cover img", html, StringComparison.Ordinal);
        Assert.Contains("highResAvatar", html, StringComparison.Ordinal);
        Assert.Contains("naturalWidth < 200", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryPlayCandidatesAsync_FallsBackOnMediaError_AndSucceedsOnNextCandidate()
    {
        var stubAudio = new StubAudioService(url =>
        {
            if (url.Contains("fail-first", StringComparison.Ordinal))
                throw new Exception("MediaError code=4");
        });
        var vm = new NeteasePlayerViewModel(stubAudio);

        var ok = await vm.TryPlayCandidatesAsync(
            ToAsyncEnumerable([
                "http://m701.music.126.net/fail-first.mp3",
                "https://api.injahow.cn/meting/?server=netease&type=url&id=1973665667",
            ]),
            TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.True(vm.IsPlaying);
        Assert.Equal("", vm.StatusText);
        Assert.Equal(2, stubAudio.TriedUrls.Count);
        Assert.Equal("https://m701.music.126.net/fail-first.mp3", stubAudio.TriedUrls[0]);
        Assert.Equal("https://api.injahow.cn/meting/?server=netease&type=url&id=1973665667", stubAudio.TriedUrls[1]);
    }

    [Fact]
    public async Task TryPlayCandidatesAsync_StopsAndPromptsUser_WhenAutoplayBlocked()
    {
        var stubAudio = new StubAudioService(_ =>
            throw new Exception("AUTOPLAY_BLOCKED: play() failed because the user didn't interact with the document first."));
        var vm = new NeteasePlayerViewModel(stubAudio);

        var ok = await vm.TryPlayCandidatesAsync(
            ToAsyncEnumerable([
                "https://api.injahow.cn/meting/?server=netease&type=url&id=1973665667",
                "https://api.qijieya.cn/meting/?server=netease&type=url&id=1973665667",
            ]),
            TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.False(vm.IsPlaying);
        Assert.Single(stubAudio.TriedUrls);
        Assert.Contains("自动播放", vm.StatusText);
    }

    private static async IAsyncEnumerable<string> ToAsyncEnumerable(IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    private sealed class StubAudioService(Action<string> playHook) : IAudioService
    {
        public List<string> TriedUrls { get; } = [];
        public bool IsPlaying { get; private set; }
        public long CurrentMs { get; private set; }
        public long DurationMs { get; private set; }
        public double Volume { get; set; } = 1.0;

        public event EventHandler<AudioProgressEventArgs>? ProgressChanged;
        public event EventHandler? PlaybackEnded;
        public event EventHandler<string>? PlaybackError;

        public Task PlayAsync(string url)
        {
            TriedUrls.Add(url);
            playHook(url);
            IsPlaying = true;
            DurationMs = 215_000;
            return Task.CompletedTask;
        }

        public void Pause() => IsPlaying = false;
        public void Resume() => IsPlaying = true;
        public void Stop() => IsPlaying = false;
        public void SeekTo(long ms) => CurrentMs = ms;
        public void Dispose() { }

        public void SuppressEventWarnings()
        {
            ProgressChanged?.Invoke(this, new AudioProgressEventArgs());
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
            PlaybackError?.Invoke(this, "");
        }
    }
}
