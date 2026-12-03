// 書き出し経路の終端回帰テスト（実機確認 run 4・項目63で判明した不具合）。
// 症状：映像ストリーム（3.8 秒）よりコンテナ（4.0 秒）が長い素材では、
// プレビュー（その位置へのシーク）では映像終了後が背景になるのに、
// 書き出すと最終フレームが残り続けた。
// 原因：終端ガードがコンテナ長を映像の公称長として使っていたため、
// 映像が実際に終わっている区間（3.8〜4.0 秒）でも描画が許可され、
// 単調駆動（書き出し）では StreamingFrameSource の終端保持が最終フレームを
// 返し続けた。シークではフレームが取れないため背景になり、食い違った。
// 修正後は、書き出しでも映像の公称長を超えた区間は背景になる。
// レンダラー側の規則そのものは ClipEndBackgroundTests が担保する。

using Editor.Core;
using Editor.Media;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

public sealed class ExportClipEndTests
{
    private const int Width = 160;
    private const int Height = 120;

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int width,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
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

    /// <summary>映像 3.8 秒・コンテナ 4.0 秒（音声が映像より長い）素材を作る。</summary>
    private static async Task<string> MakeAudioInflatedSourceAsync(TempDirectory temp)
    {
        var sourcePath = temp.File("drift.mp4");
        await MakeVideoAsync(sourcePath,
            "-y -f lavfi -i testsrc=duration=3.8:size=160x120:rate=10 " +
            "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=44100 " +
            $"-t 4.0 -c:v libx264 -pix_fmt yuv420p -g 10 -c:a aac \"{sourcePath}\"");
        return sourcePath;
    }

    /// <summary>クリップがコンテナ長（4.0 秒）まで届くプロジェクト。</summary>
    private static EditorProject MakeProject(string sourcePath)
    {
        var project = new EditorProject { Width = Width, Height = Height };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = sourcePath,
            StartFrame = 0,
            DurationFrames = 120,
        });
        return project;
    }

    private static async Task<SKBitmap?> ExtractFrameAsync(TempDirectory temp, string videoPath, double timeSeconds, string name)
    {
        var pngPath = temp.File(name);
        var result = await FfmpegProcess.RunAsync("ffmpeg",
            FormattableString.Invariant($"-y -ss {timeSeconds:F2} -i \"{videoPath}\" -frames:v 1 \"{pngPath}\""));
        if (result.ExitCode != 0 || !File.Exists(pngPath))
            return null;
        return SKBitmap.Decode(pngPath);
    }

    [Fact]
    public async Task Export_VideoEndsBeforeContainerDuration_TailIsBackground()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = await MakeAudioInflatedSourceAsync(temp);
        var project = MakeProject(sourcePath);

        var settings = new FfmpegSettings();
        var probe = new MediaProbe(settings);
        using var streaming = new StreamingFrameSource(settings, probe);
        var renderer = new TimelineFrameRenderer(new NullFrameSource(), streaming, mediaProbe: probe);
        var exporter = new FrameSequenceExporter(renderer, settings, probe);
        var outputPath = temp.File("out.mp4");
        await exporter.ExportAsync(project, outputPath, new ExportSettings(Width, Height, 30));

        using var inside = await ExtractFrameAsync(temp, outputPath, 3.5, "in.png");
        Assert.NotNull(inside);
        Assert.False(IsAllBlack(inside!), "映像内 (t=3.5) の書き出しフレームには映像があるはず");

        using var beyond = await ExtractFrameAsync(temp, outputPath, 3.9, "out.png");
        Assert.NotNull(beyond);
        Assert.True(IsAllBlack(beyond!), "映像の公称長を超えた (t=3.9) 書き出しフレームは背景のはず");
    }

    [Fact]
    public async Task Export_MatchesPreview_PastVideoEnd()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = await MakeAudioInflatedSourceAsync(temp);

        var settings = new FfmpegSettings();
        var probe = new MediaProbe(settings);

        // プレビュー相当：その位置へ直接シークする単発描画（新規セッション）。
        using var previewStreaming = new StreamingFrameSource(settings, probe);
        var previewRenderer = new TimelineFrameRenderer(
            new NullFrameSource(), previewStreaming, mediaProbe: probe);
        using var preview = await previewRenderer.RenderFrameAsync(MakeProject(sourcePath), 117, Width, Height);
        Assert.True(IsAllBlack(preview), "プレビュー (フレーム117 = 3.9s) は背景のはず");

        // 書き出し：同じ位置のフレームがプレビューと一致すること。
        using var streaming = new StreamingFrameSource(settings, probe);
        var renderer = new TimelineFrameRenderer(new NullFrameSource(), streaming, mediaProbe: probe);
        var exporter = new FrameSequenceExporter(renderer, settings, probe);
        var outputPath = temp.File("out.mp4");
        await exporter.ExportAsync(MakeProject(sourcePath), outputPath, new ExportSettings(Width, Height, 30));

        using var exported = await ExtractFrameAsync(temp, outputPath, 3.9, "out.png");
        Assert.NotNull(exported);
        Assert.True(IsAllBlack(exported!), "書き出し (t=3.9) もプレビューと同じく背景のはず");
    }
}
