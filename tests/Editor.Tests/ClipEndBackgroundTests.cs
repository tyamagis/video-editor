// 件1（クリップ範囲・素材範囲を超えたら背景）の回帰テスト。
// 区別すべき2つの終端:
//  (A) クリップの有効範囲内なのに素材の実フレームが公称長より少し足りない
//      （ドリフト）→ 終端保持で最終フレームを出すのが正しい。
//  (B) クリップの out 点を過ぎた／クリップの使用範囲が素材の公称長を超えた
//      → 素材が無い区間なので背景になるのが正しい。
// (B) は TimelineFrameRenderer が素材の公称長を超えたソース時刻を描かない
// ことで担保する（StreamingFrameSource の終端保持自体は (A) のため不変）。
// 公称長は映像ストリーム自身の長さであり、コンテナ長ではない。コンテナ長は
// 音声など他のストリームで水増しされるため、それを基準にすると映像が実際に
// 終わっている区間まで (A) と誤判定し、書き出し（単調駆動）だけ最終フレームが
// 残ってプレビュー（シーク）と食い違う（ExportClipEndTests 参照）。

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

    /// <summary>固定の長さを返すフェイクプローブ。videoDurationSeconds を渡すと、コンテナ長と映像ストリームの長さが食い違う素材を模せる。</summary>
    private sealed class FixedProbe : IMediaProbe
    {
        private readonly double _durationSeconds;
        private readonly double? _videoDurationSeconds;
        public FixedProbe(double durationSeconds, double? videoDurationSeconds = null)
        {
            _durationSeconds = durationSeconds;
            _videoDurationSeconds = videoDurationSeconds;
        }

        public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new MediaInfo(
                path, TimeSpan.FromSeconds(_durationSeconds), Width, Height, 24,
                HasVideo: true, HasAudio: false, "h264", null,
                VideoDuration: _videoDurationSeconds is { } v ? TimeSpan.FromSeconds(v) : null));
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
            StartFrame = 0,
            DurationFrames = 120,
        });

        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), new AlwaysFrameSource(), mediaProbe: new FixedProbe(2.0));

        using var inside = await renderer.RenderFrameAsync(project, 30, Width, Height);
        Assert.False(IsAllBlack(inside), "公称長内 (フレーム30 = 1.0s) は描かれるはず");

        using var beyond = await renderer.RenderFrameAsync(project, 90, Width, Height);
        Assert.True(IsAllBlack(beyond), "公称長を超えた (フレーム90 = 3.0s) は背景のはず");
    }

    [Fact]
    public async Task Guard_UsesVideoStreamDuration_NotContainerDuration()
    {
        // コンテナ長 4.0 秒・映像ストリーム 3.8 秒（音声で水増しされた素材）。
        // 終端判定の基準は映像ストリームの長さであり、3.9 秒は映像の外。
        // 無制限に保持するフェイク源でも、3.9 秒は描かれてはいけない
        // （以前はコンテナ長を基準にしていたため、書き出しで最終フレームが
        // 残り続け、プレビュー（シークでは背景）と食い違った）。
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = "video.mp4",
            StartFrame = 0,
            DurationFrames = 120,
        });

        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), new AlwaysFrameSource(), mediaProbe: new FixedProbe(4.0, 3.8));

        using var inside = await renderer.RenderFrameAsync(project, 111, Width, Height);
        Assert.False(IsAllBlack(inside), "映像内 (フレーム111 = 3.7s) は描かれるはず");

        using var beyond = await renderer.RenderFrameAsync(project, 117, Width, Height);
        Assert.True(IsAllBlack(beyond), "映像ストリームを超えた (フレーム117 = 3.9s) は背景のはず");
    }

    [Fact]
    public async Task Guard_WithinVideoStreamDuration_DoesNotBlockHoldingSource()
    {
        // 映像ストリームの公称長の中では、ガードは描画を止めない。
        // 実フレームが公称長より少し足りないドリフトでは、フレーム源側の
        // 終端保持（最終フレーム）がそのまま見えることが従来どおりの規則。
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = "video.mp4",
            StartFrame = 0,
            DurationFrames = 120,
        });

        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), new AlwaysFrameSource(), mediaProbe: new FixedProbe(4.0, 4.0));

        using var inside = await renderer.RenderFrameAsync(project, 117, Width, Height);
        Assert.False(IsAllBlack(inside), "映像の公称長内 (フレーム117 = 3.9s) は保持フレームが描かれるはず");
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
            StartFrame = 51,
            DurationFrames = 300,
        });
        var atrack = project.AddTrack(TrackKind.Audio, "A1");
        atrack.Clips.Add(new Clip
        {
            Kind = ClipKind.Audio,
            SourcePath = sourcePath,
            StartFrame = 51,
            DurationFrames = 408,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        // 書き出しと同じ単調駆動（30fps、範囲はプロジェクト全体）。
        var totalFrames = (int)project.DurationFrames;
        var wanted = new Dictionary<double, SKBitmap>();
        for (var i = 0; i < totalFrames; i++)
        {
            var frame = await renderer.RenderFrameAsync(project, i, Width, Height);
            if (i is 330 or 360 or 420)
                wanted[i] = frame;
            else
                frame.Dispose();
        }

        Assert.False(IsAllBlack(wanted[330]), "クリップ内 (フレーム330 = 11.0s) は映像があるはず");
        Assert.True(IsAllBlack(wanted[360]), "クリップ終了後 (フレーム360 = 12.0s) は背景のはず");
        Assert.True(IsAllBlack(wanted[420]), "クリップ終了後 (フレーム420 = 14.0s) は背景のはず");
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
            StartFrame = 0,
            DurationFrames = 390,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        var wanted = new Dictionary<double, SKBitmap>();
        for (var i = 0; i <= 13 * 30; i++)
        {
            var frame = await renderer.RenderFrameAsync(project, i, Width, Height);
            if (i is 270 or 330 or 375)
                wanted[i] = frame;
            else
                frame.Dispose();
        }

        Assert.False(IsAllBlack(wanted[270]), "素材内 (フレーム270 = 9.0s) は映像があるはず");
        Assert.True(IsAllBlack(wanted[330]), "素材の公称長を超えた (フレーム330 = 11.0s) は背景のはず");
        Assert.True(IsAllBlack(wanted[375]), "素材の公称長を超えた (フレーム375 = 12.5s) は背景のはず");
        foreach (var frame in wanted.Values)
            frame.Dispose();
    }

    [Fact]
    public async Task ContainerDurationInflatedByAudio_DoesNotExtendVideoEnd()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("drift.mp4");
        // 映像は 3.8 秒しかないのにコンテナは 4.0 秒（音声が映像より長い素材）。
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
            StartFrame = 0,
            DurationFrames = 120,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        // 書き出しと同じ単調駆動。以前はこの条件で「コンテナ長 4.0 秒の内側だから
        // ドリフトとして最終フレームを保持する」が正とされていたが、それは
        // コンテナ長を映像の公称長と取り違えたもので、実機では書き出しだけ
        // 最終フレームが残り、プレビュー（シークでは背景）と食い違った。
        // 映像の公称長は映像ストリームの 3.8 秒であり、3.9 秒は素材の外。
        var wanted = new Dictionary<int, SKBitmap>();
        for (var i = 0; i < 120; i++)
        {
            var frame = await renderer.RenderFrameAsync(project, i, Width, Height);
            if (i is 111 or 117)
                wanted[i] = frame;
            else
                frame.Dispose();
        }

        Assert.False(IsAllBlack(wanted[111]), "映像内 (フレーム111 = 3.7s) は映像があるはず");
        Assert.True(IsAllBlack(wanted[117]), "映像の公称長を超えた (フレーム117 = 3.9s) は単調駆動でも背景のはず");
        foreach (var frame in wanted.Values)
            frame.Dispose();
    }

    [Fact]
    public async Task LastFrameInterval_WithinVideoDuration_StillHeld()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("src24.mp4");
        await MakeVideoAsync(sourcePath,
            $"-y -f lavfi -i testsrc=duration=10:size=160x120:rate=24 -c:v libx264 -pix_fmt yuv420p -g 24 \"{sourcePath}\"");

        // 24fps 素材を 30fps プロジェクトで使う。最終フレームの PTS は 9.9583 秒
        // だが、その表示区間は映像の公称長 10.0 秒まで届く。プロジェクトの
        // フレーム 299（素材時刻 9.9667 秒）は最終フレームの表示区間内であり、
        // 公称長の内側なので、単調駆動では終端保持の最終フレームが見えるのが
        // 従来どおりの規則（ドリフト保護は映像の公称長の中で生きている）。
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = sourcePath,
            StartFrame = 0,
            DurationFrames = 300,
        });

        var settings = new FfmpegSettings();
        using var streaming = new StreamingFrameSource(settings, new MediaProbe(settings));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), streaming, mediaProbe: new MediaProbe(settings));

        SKBitmap? tail = null;
        for (var i = 0; i < 300; i++)
        {
            var frame = await renderer.RenderFrameAsync(project, i, Width, Height);
            if (i == 299)
                tail = frame;
            else
                frame.Dispose();
        }

        Assert.NotNull(tail);
        Assert.False(IsAllBlack(tail!), "最終フレームの表示区間内 (フレーム299 = 9.9667s) は最終フレームが保持されるはず");
        tail!.Dispose();
    }
}
