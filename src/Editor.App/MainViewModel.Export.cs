// MainViewModel の分割ファイル（partial）。書き出し範囲の設定と、タイムライン／単一クリップの書き出し呼び出し。

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using Editor.Audio;
using Editor.Core;
using Editor.Media;
using Editor.Render;
using SkiaSharp;

namespace Editor.App;

public sealed partial class MainViewModel
{
    /// <summary>書き出し範囲の開始フレーム。</summary>
    public long ExportInFrame
    {
        get => Project.ExportInFrame;
        set
        {
            Project.ExportInFrame = Math.Max(0, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExportRangeLabel));
            NotifyTimelineChanged();
        }
    }

    /// <summary>書き出し範囲の終了フレーム。0 は末尾まで。</summary>
    public long ExportOutFrame
    {
        get => Project.ExportOutFrame;
        set
        {
            Project.ExportOutFrame = Math.Max(0, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExportRangeLabel));
            NotifyTimelineChanged();
        }
    }

    /// <summary>書き出し範囲の表示（例：書き出し範囲： フレーム 60 〜 300）。</summary>
    public string ExportRangeLabel
    {
        get
        {
            var start = Project.EffectiveExportInFrame;
            var end = Project.EffectiveExportOutFrame;
            var whole = start <= 0 && end >= Project.DurationFrames;
            return whole
                ? "書き出し範囲：全体"
                : $"書き出し範囲： フレーム {start} 〜 {end}";
        }
    }

    /// <summary>書き出し範囲の開始を再生ヘッド位置にする。</summary>
    public void SetExportInAtPlayhead()
    {
        ExportInFrame = PlayheadFrame;
        StatusMessage = $"書き出し範囲の開始： フレーム {PlayheadFrame}";
    }

    /// <summary>書き出し範囲の終了を再生ヘッド位置にする。</summary>
    public void SetExportOutAtPlayhead()
    {
        ExportOutFrame = PlayheadFrame;
        StatusMessage = $"書き出し範囲の終了： フレーム {PlayheadFrame}";
    }

    /// <summary>書き出し範囲を全体に戻す。</summary>
    public void ClearExportRange()
    {
        Project.ExportInFrame = 0;
        Project.ExportOutFrame = 0;
        OnPropertyChanged(nameof(ExportInFrame));
        OnPropertyChanged(nameof(ExportOutFrame));
        OnPropertyChanged(nameof(ExportRangeLabel));
        NotifyTimelineChanged();
        StatusMessage = "書き出し範囲を全体に戻しました。";
    }

    /// <summary>直近のタイムライン書き出しの時間内訳（例：「描画 8.2s / エンコード 3.1s」）。未実施なら null。GPU 化判断用。</summary>
    public string? LastExportTimingSummary { get; private set; }

    /// <summary>タイムライン全体を MP4 に書き出す。バインドの音源解析が終わるまで待ってから描き始める。</summary>
    public async Task ExportTimelineAsync(
        string outputPath, ExportSettings settings,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await EnsureBindingAnalysesAsync().ConfigureAwait(true);
        await _timelineExporter.ExportAsync(Project, outputPath, settings, progress, ct).ConfigureAwait(true);
        if (_timelineExporter is Editor.Render.FrameSequenceExporter { LastTiming: { } timing })
        {
            LastExportTimingSummary = FormattableString.Invariant(
                $"描画 {timing.RenderTime.TotalSeconds:F1}s / エンコード {timing.EncodeTime.TotalSeconds:F1}s");
        }
    }

    /// <summary>単一クリップの区間書き出し。逆再生クリップは逆向きに、速度変更クリップは速度を変えて書き出し、音声フェードもクリップの設定通り適用する。ミュートされたクリップは音声なしで書き出す。素材側の長さ・イン点・フェードはメディア境界で秒へ換算して渡す。duckingTrigger が指定されたときは、そのクリップの鳴っている区間に合わせて書き出すクリップの音声を下げる（ダッキング）。下げる量・アタック・リリース・しきい値は書き出すクリップ自身のダッキング設定を使う（全体ミックスと同じ）。トリガーの解析に失敗した場合はダッキングなしで書き出す（全体ミックスの書き出しと同じく、解析失敗で書き出し自体は止めない）。</summary>
    public async Task ExportSingleClipAsync(
        Clip clip, string outputPath, ExportSettings settings,
        IProgress<double>? progress = null, CancellationToken ct = default,
        Clip? duckingTrigger = null)
    {
        SingleClipDucking? ducking = null;
        if (duckingTrigger is not null)
        {
            IReadOnlyList<AudioSegment> segments;
            try
            {
                segments = await _activityProvider.GetActiveSegmentsAsync(
                    duckingTrigger.SourcePath,
                    duckingTrigger.GetInPointSeconds(Project.FrameRate),
                    duckingTrigger.GetSourceDurationSeconds(Project.FrameRate),
                    clip.DuckingThresholdDb, ct).ConfigureAwait(true);
            }
            catch
            {
                segments = Array.Empty<AudioSegment>();
            }
            var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
                clip, duckingTrigger, segments, Project.FrameRate);
            if (local.Count > 0)
            {
                ducking = new SingleClipDucking(
                    clip.DuckingAmountDb, clip.DuckingAttackSeconds,
                    clip.DuckingReleaseSeconds, local);
            }
        }
        await _exportService.ExportSingleClipAsync(
            clip.SourcePath, clip.GetInPointSeconds(Project.FrameRate), clip.GetSourceDurationSeconds(Project.FrameRate),
            outputPath, settings, progress, ct, clip.IsReversed, clip.Speed,
            FrameTime.ToSeconds(clip.AudioFadeInFrames, Project.FrameRate),
            FrameTime.ToSeconds(clip.AudioFadeOutFrames, Project.FrameRate), clip.IsMuted,
            ducking).ConfigureAwait(true);
    }

    /// <summary>単独書き出しでダッキングのトリガーに指定できるクリップ。素材を持つ映像・音声クリップのうち、書き出すクリップ自身を除いたもの（自分の音で自分は下げない）。</summary>
    public IReadOnlyList<Clip> DuckingTriggerCandidates(Clip target)
        => Project.Tracks.SelectMany(t => t.Clips)
            .Where(c => c.Id != target.Id
                        && !string.IsNullOrEmpty(c.SourcePath)
                        && (c.Kind == ClipKind.Video || c.Kind == ClipKind.Audio))
            .ToList();
}
