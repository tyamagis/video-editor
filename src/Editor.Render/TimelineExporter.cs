// タイムライン全体の書き出し（設計プラン 5章）。
// プレビューと同じ TimelineFrameRenderer で全フレームを描き、
// 生フレーム（BGRA）を ffmpeg の標準入力にパイプして H.264 にする。
// 描画とエンコードが分離されているため、プレビュー通りの結果になる。
// 音声は書き出し範囲に入る音声つきクリップを全て集め、ffmpeg の
// フィルタ（atrim / adelay / amix）で1本にミックスして AAC で入れる。

using System.Diagnostics;
using System.Runtime.InteropServices;
using Editor.Core;

namespace Editor.Render;

/// <summary>タイムライン全体を MP4 に書き出す口。</summary>
public interface ITimelineExporter
{
    Task ExportAsync(
        EditorProject project, string outputPath, ExportSettings settings,
        IProgress<double>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// 直近の書き出しにかかった時間の内訳。描画（フレーム評価＋描画）と
/// エンコード（ffmpeg へのパイプ書き込みの待ち＋終了待ち）を分けて持ち、
/// GPU 化の判断（描画とエンコードのどちらが支配的か）に使う。
/// </summary>
public sealed record ExportTiming(TimeSpan RenderTime, TimeSpan EncodeTime, int FrameCount);

/// <summary>フレームを順に描いて ffmpeg に流し込む書き出し。</summary>
public sealed class FrameSequenceExporter : ITimelineExporter
{
    private readonly IFrameRenderer _renderer;
    private readonly IFfmpegConfiguration _ffmpeg;
    private readonly AudioExportPlanner _audioPlanner;

    /// <summary>直近の書き出しの時間内訳。未実施なら null。</summary>
    public ExportTiming? LastTiming { get; private set; }

    public FrameSequenceExporter(IFrameRenderer renderer, IFfmpegConfiguration ffmpeg, IMediaProbe probe,
        IAudioPeakProvider? peakProvider = null, IAudioActivityProvider? activityProvider = null)
    {
        _renderer = renderer;
        _ffmpeg = ffmpeg;
        _audioPlanner = new AudioExportPlanner(probe, peakProvider, activityProvider);
    }

    public async Task ExportAsync(
        EditorProject project, string outputPath, ExportSettings settings,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        settings.Validate();
        var startFrame = project.EffectiveExportInFrame;
        var endFrame = project.EffectiveExportOutFrame;
        var projectFps = FrameTime.EffectiveFrameRate(project.FrameRate);
        // 出力フレーム数：範囲のプロジェクトフレーム数を出力 fps へ換算する。
        var totalFrames = Math.Max(1, (int)Math.Ceiling(
            (endFrame - startFrame) * (double)settings.FrameRate / projectFps));

        var audioPlan = await _audioPlanner.BuildAudioPlanAsync(project, startFrame, endFrame, ct)
            .ConfigureAwait(false);

        string args;
        if (audioPlan.MapLabel is null)
        {
            args = $"-y -f rawvideo -pix_fmt bgra -s {settings.Width}x{settings.Height} " +
                   $"-r {settings.FrameRate} -i - -an " +
                   $"-c:v libx264 -preset {settings.Preset} -crf {settings.Crf} " +
                   $"-pix_fmt yuv420p -movflags +faststart \"{outputPath}\"";
        }
        else
        {
            // 音声入力（0 は映像パイプ、1〜 が音声ファイル）とフィルタを組み立てる。
            var audioInputs = string.Concat(audioPlan.Inputs.Select(i => $" -i \"{i.Path}\""));
            var graph = string.Join(";", audioPlan.Inputs.Select(i => i.Filter));
            if (audioPlan.Inputs.Count > 1)
            {
                var labels = string.Concat(audioPlan.Inputs.Select(i => $"[{i.Label}]"));
                graph += $";{labels}amix=inputs={audioPlan.Inputs.Count}:normalize=0[aout]";
            }
            var duration = (endFrame - startFrame) / (double)projectFps;
            args = $"-y -f rawvideo -pix_fmt bgra -s {settings.Width}x{settings.Height} " +
                   $"-r {settings.FrameRate} -i -{audioInputs} " +
                   $"-filter_complex \"{graph}\" -map 0:v -map \"[{audioPlan.MapLabel}]\" " +
                   $"-c:v libx264 -preset {settings.Preset} -crf {settings.Crf} " +
                   FormattableString.Invariant($"-pix_fmt yuv420p -c:a aac -b:a {settings.AudioBitrateKbps}k -r {settings.FrameRate} -t {duration:F3} ") +
                   $"-movflags +faststart \"{outputPath}\"";
        }

        // 標準入力へ生フレームを送るため RedirectStandardInput を有効にする。
        var startInfo = ProcessStartInfoFactory.CreateStartInfo(_ffmpeg.FfmpegExePath, args, redirectStandardInput: true);

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);

        // 描画とエンコードの時間内訳を測る（GPU 化判断用）。パイプへの書き込みは
        // ffmpeg の処理が追いつかなければブロックするので、その待ち時間が
        // 実質のエンコード側の時間になる。終了待ち（フラッシュ＋多重化）も
        // エンコード側に含める。
        var renderTime = TimeSpan.Zero;
        var encodeTime = TimeSpan.Zero;
        var stopwatch = new Stopwatch();
        try
        {
            var buffer = new byte[settings.Width * settings.Height * 4];
            for (var i = 0; i < totalFrames; i++)
            {
                ct.ThrowIfCancellationRequested();
                // 出力フレーム i はプロジェクトフレーム startFrame + i×(プロジェクトfps/出力fps) に対応する。
                var timelineFrame = startFrame + (double)i * projectFps / settings.FrameRate;

                stopwatch.Restart();
                using var frame = await _renderer
                    .RenderFrameAsync(project, timelineFrame, settings.Width, settings.Height, ct)
                    .ConfigureAwait(false);
                renderTime += stopwatch.Elapsed;

                // SKBitmap（Bgra8888）の画素をそのまま ffmpeg へ送る。
                Marshal.Copy(frame.GetPixels(), buffer, 0, buffer.Length);
                stopwatch.Restart();
                await process.StandardInput.BaseStream
                    .WriteAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                encodeTime += stopwatch.Elapsed;

                progress?.Report((double)(i + 1) / totalFrames);
            }
        }
        finally
        {
            process.StandardInput.Close();
        }

        stopwatch.Restart();
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        encodeTime += stopwatch.Elapsed;
        LastTiming = new ExportTiming(renderTime, encodeTime, totalFrames);
        await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"タイムライン書き出しに失敗しました: {stderr}");
    }

}
