// フレーム描画（設計プラン 5章）。
// フレーム位置のフレームを SkiaSharp で描く関数を1つだけ作る。
// プレビューと書き出しは同じ描画コードを使うため、表示の一致が保たれる。
// 位置はフレームで受け取り、素材時刻（秒）への変換は GetSourceTimeSeconds の
// メディア境界でのみ行う。
// 映像フレームは Editor.Core の口（IVideoFrameSource / IStreamingFrameSource）経由で取得する。テキストはエフェクト無しなら直接描き、
// エフェクト付きならフルフレームの透明オフスクリーンに描いてから
// 映像クリップと同じエフェクト適用経路（DrawBitmapWithTransform）に通す。

using System.IO;
using System.Runtime.InteropServices;
using Editor.Core;
using SkiaSharp;

namespace Editor.Render;

/// <summary>フレーム位置のフレームを描く口。</summary>
public interface IFrameRenderer
{
    Task<SKBitmap> RenderFrameAsync(
        EditorProject project, double timelineFrame, int width, int height,
        CancellationToken ct = default);
}

/// <summary>タイムラインの評価結果を1フレームに描く。bandProvider があれば周波数帯駆動バインドも評価する（プレビュー・書き出し共通）。visualizationProvider があれば可視化クリップも描く。</summary>
public sealed class TimelineFrameRenderer : IFrameRenderer
{
    private readonly IVideoFrameSource _frameSource;
    private readonly IStreamingFrameSource? _streamingSource;
    private readonly IAudioBandEnergyProvider? _bandProvider;
    private readonly IAudioVisualizationProvider? _visualizationProvider;
    private readonly IMediaProbe? _mediaProbe;

    /// <summary>素材パスごとの公称の長さ（秒）のキャッシュ。調べられなければ null（上限なし扱い）。</summary>
    private readonly Dictionary<string, double?> _sourceDurationCache = new();

    /// <summary>エコー（残像）用の過去フレーム履歴。ClipCompositor と共有する。</summary>
    private readonly EchoHistory _echoHistory;

    /// <summary>クリップ画像の変形・合成（エフェクト適用）を担う。</summary>
    private readonly ClipCompositor _compositor;

    public TimelineFrameRenderer(
        IVideoFrameSource frameSource, IStreamingFrameSource? streamingSource = null,
        IAudioBandEnergyProvider? bandProvider = null,
        IAudioVisualizationProvider? visualizationProvider = null,
        IMediaProbe? mediaProbe = null)
    {
        _frameSource = frameSource;
        _streamingSource = streamingSource;
        _bandProvider = bandProvider;
        _visualizationProvider = visualizationProvider;
        _mediaProbe = mediaProbe;
        _echoHistory = new EchoHistory();
        _compositor = new ClipCompositor(_echoHistory);
    }

    /// <summary>
    /// 素材の映像の公称の長さ（秒）。プローブが無い・失敗した場合は null（＝上限を設けない）。
    /// クリップの使用範囲が映像の公称長を超えている場合、その超過分は「素材が無い」
    /// 区間であり、終端保持で最終フレームを引き延ばして見せるべきではない。
    /// 終端保持は公称長の中で実フレームが少し足りないドリフト専用で、公称長を
    /// 超えた要求は素材の外なので描かない（背景になる）。
    /// 基準は映像ストリーム自身の公称長（MediaInfo.VideoDuration）であり、
    /// コンテナ長（Duration）ではない。コンテナ長は音声など他のストリームで
    /// 水増しされることがあり（例：映像 3.8 秒・音声 4.0 秒では 4.0 秒になる）、
    /// それを基準にすると、映像が実際に終わっている区間まで描画を許可して
    /// しまい、単調駆動（書き出し）では終端保持の最終フレームが残り続ける。
    /// 一方その位置への単発シーク（プレビュー）ではフレームが取れず背景に
    /// なるため、プレビューと書き出しで結果が食い違った（実機確認で判明）。
    /// 映像ストリームの長さが取れない素材だけ、従来どおりコンテナ長で代用する。
    /// </summary>
    private async Task<double?> GetSourceDurationSecondsAsync(string sourcePath, CancellationToken ct)
    {
        if (_mediaProbe is null)
            return null;
        if (_sourceDurationCache.TryGetValue(sourcePath, out var cached))
            return cached;
        double? duration = null;
        try
        {
            var info = await _mediaProbe.ProbeAsync(sourcePath, ct).ConfigureAwait(false);
            if (info.HasVideo)
            {
                var effective = info.VideoDuration is { } videoDuration && videoDuration > TimeSpan.Zero
                    ? videoDuration
                    : info.Duration;
                if (effective > TimeSpan.Zero)
                    duration = effective.TotalSeconds;
            }
        }
        catch
        {
            // 調べられない素材は従来どおり上限なしで描く。
        }
        _sourceDurationCache[sourcePath] = duration;
        return duration;
    }

    public async Task<SKBitmap> RenderFrameAsync(
        EditorProject project, double timelineFrame, int width, int height,
        CancellationToken ct = default)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        var states = TimelineEvaluator.EvaluateProject(project, timelineFrame, _bandProvider);

        // トラック単位でグループ化して描く（段階D・D2）。states はトラック順に
        // 並んでいるため、同じトラックの状態は連続する。トラックエフェクトが
        // 無いトラックは従来どおり本体へ直接描く（ピクセル単位で従来と同一）。
        // トラックエフェクトがあるトラックは、トラック内のクリップをまず
        // 透明オフスクリーンへ合成し、トラックエフェクトを掛けてから本体へ
        // 合成する（適用順序：クリップエフェクト → トラックエフェクト）。
        // 音声トラックは映像を持たないため、トラックエフェクトの対象外
        // （レターボックス等が無から描かれてしまうのを防ぐ）。
        var activeEchoIds = new List<string>(states.Select(s => s.Clip.Id));
        var index = 0;
        while (index < states.Count)
        {
            ct.ThrowIfCancellationRequested();
            var track = states[index].Track;
            var end = index + 1;
            while (end < states.Count && ReferenceEquals(states[end].Track, track))
                end++;
            var group = states.GetRange(index, end - index);
            index = end;

            var trackEffects = track is not null && track.Kind != TrackKind.Audio
                ? TimelineEvaluator.EvaluateTrackEffects(track, timelineFrame, project, _bandProvider, project.FrameRate)
                : Array.Empty<ClipEffect>();
            if (track is null || trackEffects.Count == 0)
            {
                foreach (var state in group)
                    await DrawStateAsync(canvas, state, project, timelineFrame, width, height, ct).ConfigureAwait(false);
                continue;
            }

            using var offscreen = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var offCanvas = new SKCanvas(offscreen))
            {
                offCanvas.Clear(SKColors.Transparent);
                foreach (var state in group)
                    await DrawStateAsync(offCanvas, state, project, timelineFrame, width, height, ct).ConfigureAwait(false);
            }
            var timeSeconds = timelineFrame / FrameTime.EffectiveFrameRate(project.FrameRate);
            _compositor.DrawTrackComposite(canvas, offscreen, track, trackEffects, timelineFrame, timeSeconds, width, height);
            if (trackEffects.Any(e => e.Kind == EffectKind.Echo))
                activeEchoIds.Add("trackfx:" + track.Id);
        }

        // このフレームで描かれなかったクリップのエコー履歴は捨てる
        // （クリップが途切れた後の再登場で古い残像が出ないようにする）。
        if (_echoHistory.Count > 0)
            _echoHistory.PruneInactive(activeEchoIds);

        return bitmap;
    }

    /// <summary>評価済みクリップ1つをキャンバスへ描く（従来の RenderFrameAsync のクリップ単位の振り分けそのもの）。</summary>
    private async Task DrawStateAsync(
        SKCanvas canvas, EvaluatedClipState state, EditorProject project,
        double timelineFrame, int width, int height, CancellationToken ct)
    {
        var clip = state.Clip;
        switch (clip.Kind)
        {
            case ClipKind.Video:
                await DrawVideoClipAsync(canvas, clip, state, timelineFrame, project.FrameRate, width, height, ct).ConfigureAwait(false);
                break;
            case ClipKind.Image:
                DrawImageClip(canvas, clip, state, width, height);
                break;
            case ClipKind.Text:
                TextClipRenderer.Draw(canvas, clip, state, width, height, _compositor);
                break;
            case ClipKind.Visualization:
                VisualizationClipRenderer.Draw(canvas, clip, state, project, timelineFrame, width, height, _visualizationProvider, _compositor);
                break;
            case ClipKind.SolidColor:
                DrawSolidColorClip(canvas, clip, state, width, height);
                break;
            case ClipKind.Audio:
                // 音声クリップは映像を持たない。
                break;
        }
    }

    private async Task DrawVideoClipAsync(
        SKCanvas canvas, Clip clip, EvaluatedClipState state, double timelineFrame, int frameRate,
        int width, int height, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(clip.SourcePath))
            return;

        // 素材内の時刻は Clip.GetSourceTimeSeconds に統一する（速度・逆再生の両方を
        // 含む唯一の写像。プレビューと書き出しは同じここを通る）。
        // 従来の順再生はトランジション区間でクリップ範囲外の位置をフレーム取得側に
        // 任せていたが、写像側で使用範囲に丸める方が安全（範囲外の位置は端のフレームに
        // なる。ディゾルブ区間では端フレームが薄く重なるだけで、見た目の差はほぼ無い）。
        var sourceTime = clip.GetSourceTimeSeconds(timelineFrame, frameRate);

        // 素材の公称長を超えた時刻は素材の外。終端保持に最終フレームを
        // 引き延ばさせず、何も描かない（背景）。公称長の中で実フレームが
        // 足りないだけのドリフトは、この判定を通って従来どおり保持される。
        if (await GetSourceDurationSecondsAsync(clip.SourcePath, ct).ConfigureAwait(false) is { } sourceDuration
            && sourceTime > sourceDuration + 1e-6)
            return;

        // まず常駐ストリームから取る。失敗したら単発抽出にフォールバックする。
        if (_streamingSource is not null)
        {
            try
            {
                var frame = await _streamingSource.GetFrameAsync(clip.SourcePath, sourceTime, width, ct)
                    .ConfigureAwait(false);
                if (frame is not null)
                {
                    using var streamBitmap = CreateBitmapFromBgra(frame);
                    _compositor.DrawBitmapWithTransform(canvas, streamBitmap, state, width, height);
                }
                return; // フレーム無し（終端より後）は黒のまま。
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // フォールバックへ。
            }
        }

        var png = await _frameSource.GetFramePngAsync(clip.SourcePath, sourceTime, width, ct)
            .ConfigureAwait(false);
        if (png is null)
            return;

        using var frameBitmap = SKBitmap.Decode(png);
        if (frameBitmap is null)
            return;

        _compositor.DrawBitmapWithTransform(canvas, frameBitmap, state, width, height);
    }

    /// <summary>BGRA の生画素を SKBitmap にコピーする。</summary>
    private static SKBitmap CreateBitmapFromBgra(VideoFrameData frame)
    {
        var bitmap = new SKBitmap(new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(frame.Bgra, 0, bitmap.GetPixels(), frame.Bgra.Length);
        return bitmap;
    }

    /// <summary>
    /// 単色背景クリップ：プロジェクト解像度ぴったりの単色ビットマップを作り、
    /// 画像クリップと同じ合成経路（DrawBitmapWithTransform）に通す。そのため
    /// 位置・拡大率・回転・不透明度・ブレンド・色調補正・エフェクトが通常クリップと
    /// 同じく効き、ビットマップがフレームと同サイズなので fit 倍率は 1 になる
    /// （サイズはプロジェクト解像度に追従する）。色のアルファは FillColorHex が持ち、
    /// クリップの不透明度は合成側でさらに掛かる（画像クリップと同じ規則）。
    /// </summary>
    private void DrawSolidColorClip(
        SKCanvas canvas, Clip clip, EvaluatedClipState state, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        // 色のアルファも FillColorHex が持つため、RenderHelpers.ParseColor（第2引数の
        // 不透明度でアルファを上書きする、可視化用の流儀）は使わず、hex をそのまま
        // パースする。パースできない色は可視化と同じく白に倒す。
        // SKBitmap.Erase は Premul バッファ向けにプリマルチプライして書く。
        var color = SKColor.TryParse(clip.FillColorHex, out var parsed) ? parsed : SKColors.White;
        bitmap.Erase(color);
        _compositor.DrawBitmapWithTransform(canvas, bitmap, state, width, height);
    }

    private void DrawImageClip(
        SKCanvas canvas, Clip clip, EvaluatedClipState state, int width, int height)
    {
        if (string.IsNullOrEmpty(clip.SourcePath) || !File.Exists(clip.SourcePath))
            return;

        using var image = SKBitmap.Decode(clip.SourcePath);
        if (image is null)
            return;

        _compositor.DrawBitmapWithTransform(canvas, image, state, width, height);
    }
}
