// 件1（クリップ範囲・素材範囲を超えたら背景）の回帰テスト。
// 区別すべき2つの終端:
//  (A) クリップの有効範囲内なのに素材の実フレームが公称長より少し足りない
//      （ドリフト）→ 終端保持で最終フレームを出すのが正しい。
//  (B) クリップの out 点を過ぎた／クリップの使用範囲が素材の公称長を超えた
//      → 素材が無い区間なので背景になるのが正しい。
// (B) は TimelineFrameRenderer が素材の公称長を超えたソース時刻を描かない
// ことで担保する（StreamingFrameSource の終端保持自体は (A) のため不変）。

using Editor.Core;
using Editor.Media;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

public sealed class ClipEndBackgroundTests
{
    private const int Width = 160;
    private const int Height = 120;

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int width,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    /// <summary>どんな時刻にも単色フレームを返すフェイク（無制限の終端保持の模倣）。</summary>
    private sealed class AlwaysFrameSource : IStreamingFrameSource
    {
        public Task<VideoFrameData?> GetFrameAsync(string sourcePath, double timeSeconds, int maxWidth,
            CancellationToken ct = default)
        {
            var height = Height * maxWidth / Width;
            var bgra = new byte[maxWidth * height * 4];
            for (var i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = 0; bgra[i + 1] = 0; bgra[i + 2] = 255; bgra[i + 3] = 255; // 赤 (BGRA)
            }
            return Task.FromResult<VideoFrameData?>(new VideoFrameData(bgra, maxWidth, height, timeSeconds));
        }
    }

    /// <summary>固定の長さを返すフェイクプローブ。</summary>
    private sealed class FixedProbe : IMediaProbe
    {
        private readonly double _durationSeconds;
        public FixedProbe(double durationSeconds) => _durationSeconds = durationSeconds;

        public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new MediaInfo(
                path, TimeSpan.FromSeconds(_durationSeconds), Width, Height, 24,
                HasVideo: true, HasAudio: false, "h264", null));
    }

    private static async Task<bool> IsFfmpegAvailableAsync()
    {
        try
        {
            var result = await FfmpegProcess.RunAsync("ffmpeg", "-version");
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAllBlack(SKBitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.Red > 8 || c.Green > 8 || c.Blue > 8)
                return false;
        }
        return true;
    }

    private static async Task MakeVideoAsync(string path, string args)
    {
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    [Fact]
    public async Task SourceTimeBeyondDeclaredDuration_IsNotDrawn()
    {
        // フェイクのフレーム源は無制限に最終フレームを返し続けるが、
        // 素材の公称長（2秒）を超えたソース時刻は描かれてはいけない。
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = "video.mp4",
            StartSeconds = 0,
            DurationSeconds = 4.0,
        });

        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), new AlwaysFrameSource(), mediaProbe: new FixedProbe(2.0));

        using var inside = await renderer.RenderFrameAsync(project, 1.0, Width, Height);
        Assert.False(IsAllBlack(inside), "公称長内 (t=1.0) は描かれるはず");

        using var beyond = await renderer.RenderFrameAsync(project, 3.0, Width, Height);
        Assert.True(IsAllBlack(beyond), "公称長を超えた (t=3.0) は背景のはず");
    }

    [Fact]
    public async Task AfterClipEnd_RendersBackground()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("src24.mp4");
        await MakeVideoAsync(sourcePath,
            $"-y -f lavfi -i testsrc=duration=10:size=160x120:rate=24 -c:v libx264 -pix_fmt yuv420p -g 24 \"{sourcePath}\"");

        var project = new EditorProject { Width = Width, Height = Height };
        var vtrack = project.AddTrack(TrackKind.Video, "V1");
        vtrack.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = sourcePath,
            StartSeconds = 1.7,
            DurationSeconds = 10.0,
        });
        var atrack = project.AddTrack(TrackKind.Audio, "A1");
        atrack.Clips.Add(new Clip
        {
            Kind = ClipKind.Audio,
            SourcePath = sourcePath,
            StartSeconds = 1.7,
            DurationSeconds = 13.6,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        // 書き出しと同じ単調駆動（30fps、範囲はプロジェクト全体）。
        var duration = project.DurationSeconds;
        var totalFrames = (int)Math.Ceiling(duration * 30);
        var wanted = new Dictionary<double, SKBitmap>();
        for (var i = 0; i < totalFrames; i++)
        {
            var t = i / 30.0;
            var frame = await renderer.RenderFrameAsync(project, t, Width, Height);
            if (t is 11.0 or 12.0 or 14.0)
                wanted[t] = frame;
            else
                frame.Dispose();
        }

        Assert.False(IsAllBlack(wanted[11.0]), "クリップ内 (t=11.0) は映像があるはず");
        Assert.True(IsAllBlack(wanted[12.0]), "クリップ終了後 (t=12.0) は背景のはず");
        Assert.True(IsAllBlack(wanted[14.0]), "クリップ終了後 (t=14.0) は背景のはず");
        foreach (var frame in wanted.Values)
            frame.Dispose();
    }

    [Fact]
    public async Task ClipRangeBeyondSourceDuration_RendersBackgroundPastSourceEnd()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("src24.mp4");
        await MakeVideoAsync(sourcePath,
            $"-y -f lavfi -i testsrc=duration=10:size=160x120:rate=24 -c:v libx264 -pix_fmt yuv420p -g 24 \"{sourcePath}\"");

        // クリップの使用範囲（13秒）が素材の公称長（10秒）を超えている。
        // 10秒より後は素材が無い区間なので、クリップがアクティブでも背景になる。
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = sourcePath,
            StartSeconds = 0,
            DurationSeconds = 13.0,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        var wanted = new Dictionary<double, SKBitmap>();
        for (var i = 0; i <= 13 * 30; i++)
        {
            var t = i / 30.0;
            var frame = await renderer.RenderFrameAsync(project, t, Width, Height);
            if (t is 9.0 or 11.0 or 12.5)
                wanted[t] = frame;
            else
                frame.Dispose();
        }

        Assert.False(IsAllBlack(wanted[9.0]), "素材内 (t=9.0) は映像があるはず");
        Assert.True(IsAllBlack(wanted[11.0]), "素材の公称長を超えた (t=11.0) は背景のはず");
        Assert.True(IsAllBlack(wanted[12.5]), "素材の公称長を超えた (t=12.5) は背景のはず");
        foreach (var frame in wanted.Values)
            frame.Dispose();
    }

    [Fact]
    public async Task DriftWithinDeclaredDuration_StillHoldsLastFrame()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("drift.mp4");
        // 映像は 3.8 秒しかないのにコンテナは 4.0 秒（ドリフトの再現）。
        await MakeVideoAsync(sourcePath,
            "-y -f lavfi -i testsrc=duration=3.8:size=160x120:rate=10 " +
            "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=44100 " +
            $"-t 4.0 -c:v libx264 -pix_fmt yuv420p -g 10 -c:a aac \"{sourcePath}\"");

        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = sourcePath,
            StartSeconds = 0,
            DurationSeconds = 4.0,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        // 順方向に駆動して終端保持に入れる。
        SKBitmap? tail = null;
        for (var i = 0; i <= 39; i++)
        {
            var t = i / 10.0;
            var frame = await renderer.RenderFrameAsync(project, t, Width, Height);
            if (i == 39)
                tail = frame;
            else
                frame.Dispose();
        }

        Assert.NotNull(tail);
        Assert.False(IsAllBlack(tail!), "公称長内のドリフト (t=3.9) は最終フレーム保持のはず");
        tail!.Dispose();
    }
}
