// MainViewModel の分割ファイル（partial）。再生ヘッド・再生状態と、プレビュー音声再生の制御。
// 再生ヘッド位置はプロジェクトフレーム（long）が正。秒は音声・メディア境界でのみ使う。

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
    /// <summary>再生ヘッド位置（プロジェクトフレーム）。</summary>
    public long PlayheadFrame
    {
        get => _playheadFrame;
        set
        {
            _playheadFrame = Math.Clamp(value, 0, Math.Max(0, Project.DurationFrames));
            // 再生中の外部シーク（ルーラーのドラッグ等）は、再生時計の
            // アンカーを新しい位置へ付け替える。時計が古いアンカーから
            // 進み続けると、ドラッグした位置へ再生ヘッドが引き戻される。
            // タイマー自身の更新（AdvancePlayhead）は付け替えの対象外。
            if (_isPlaying && !_advancingPlayhead)
                AnchorPlaybackClock();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayheadPositionText));
            OnPropertyChanged(nameof(CanAddKeyframeAtPlayhead));
            PreviewInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>再生位置の表示（フレーム主軸＋時間の併記）。例：「フレーム 123 / 4.10s」。</summary>
    public string PlayheadPositionText
        => FormattableString.Invariant(
            $"フレーム {PlayheadFrame} / {FrameTime.ToSeconds(PlayheadFrame, Project.FrameRate):F2}s");

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            _isPlaying = value;
            if (value)
            {
                // タイマー間隔はプロジェクトのフレームレートに合わせる
                // （位置の正確さは間隔ではなく経過時間の時計が担う）。
                _playTimer.Interval = TimeSpan.FromSeconds(
                    FrameTime.FrameDurationSeconds(Project.FrameRate));
                AnchorPlaybackClock();
                _playTimer.Start();
                StartAudioAtPlayhead();
                // バインドの音源解析を裏で走らせる（終わるまでバインドは無音扱い）。
                _ = EnsureBindingAnalysesAsync();
            }
            else
            {
                _playTimer.Stop();
                _audioPlayer.Stop();
                _soundingClipIds.Clear();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayPauseLabel));
        }
    }

    public string PlayPauseLabel => IsPlaying ? "停止" : "再生";

    /// <summary>再生ヘッドをプロジェクト先頭（フレーム0）へ移動する。再生中なら止めてから動かす。</summary>
    public void GoToStart()
    {
        IsPlaying = false;
        PlayheadFrame = 0;
    }

    /// <summary>再生ヘッドをプロジェクト末尾へ移動する。再生中なら止めてから動かす。</summary>
    public void GoToEnd()
    {
        IsPlaying = false;
        PlayheadFrame = Project.DurationFrames;
    }

    /// <summary>
    /// 再生ヘッドをフレーム単位で前後に動かす（コマ送り／コマ戻し）。
    /// 位置そのものがフレームなので、移動はフレーム ±N そのものになる。
    /// 再生中なら止めてから動かし、音は鳴らさない（プレビューのフレーム表示だけが更新される）。
    /// </summary>
    public void StepFrame(int frames)
    {
        IsPlaying = false;
        PlayheadFrame = FrameStepping.StepByFrames(
            PlayheadFrame, frames, Project.DurationFrames);
    }

    /// <summary>
    /// 再生時計のアンカー（開始フレームと開始時刻）を今の再生ヘッド位置に
    /// 合わせ直す。再生開始・再生中のシーク・鳴らし直しのたびに呼ぶ。
    /// </summary>
    private void AnchorPlaybackClock()
    {
        _playAnchorFrame = PlayheadFrame;
        _playAnchorTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// タイマーの Tick で再生ヘッドを進める。進める量は Tick の回数ではなく
    /// アンカーからの経過時間で決める（PlaybackClock）。Tick が描画負荷で
    /// 遅れても、実時間で進む音声とのずれが溜まらない。Tick は表示を
    /// 更新する契機にすぎない。
    /// </summary>
    private void AdvancePlayhead()
    {
        var durationFrames = Project.DurationFrames;
        var elapsedSeconds = Stopwatch.GetElapsedTime(_playAnchorTimestamp).TotalSeconds;
        _advancingPlayhead = true;
        try
        {
            if (PlaybackClock.HasEnded(_playAnchorFrame, elapsedSeconds, Project.FrameRate, durationFrames))
            {
                PlayheadFrame = durationFrames;
                IsPlaying = false;
                return;
            }
            var frame = PlaybackClock.FrameAt(
                _playAnchorFrame, elapsedSeconds, Project.FrameRate, durationFrames);
            if (frame != PlayheadFrame)
                PlayheadFrame = frame;
        }
        finally
        {
            _advancingPlayhead = false;
        }
        // クリップ境界（開始・終了・ギャップ）をまたいだら、鳴るべき音を
        // 再生ヘッド位置に合わせて開始・停止する。
        if (_isPlaying)
            SyncAudioCuesToPlayhead();
    }

    /// <summary>再生開始の準備をして、再生ヘッド位置の音を鳴らす。準備は「鳴らせるクリップ全て」（再生開始位置でアクティブなものだけでなく、再生中に境界をまたいで鳴り始める後方のクリップも含む）について行い、実際の開始・停止は SyncAudioCuesToPlayhead がタイムライン評価（PreviewAudioScheduler）に従って行う。逆再生クリップは逆向きに鳴らす。速度変更クリップはリサンプリングで速度を変えて鳴らす（ピッチも変わる。書き出しは atempo でピッチ保持のため、プレビューと書き出しでピッチだけが違う）。ノーマライズが有効なクリップはピークから計算したゲインを掛ける（書き出しと同じ計算・同じ提供口）。ピーク解析が終わるまで再生開始が少し遅れることがある（2回目以降はキャッシュ済み）。解析に失敗したクリップは元の音量で鳴らす。</summary>
    public async void StartAudioAtPlayhead()
    {
        var generation = ++_audioPlayGeneration;
        var fps = Project.FrameRate;
        // 再生を押したフレームを先に確定させる。素材オフセットはこのフレーム
        // からだけ決める（解析の後に再生ヘッドを読み直すと、その間に時計で
        // 進んだ分だけ鳴る位置がずれる）。
        var startFrame = PlayheadFrame;
        // ミュートされたクリップ（クリップ単位・トラック単位のどちらか）は鳴らさない。
        var audible = Project.Tracks
            .SelectMany(t => t.Clips.Select(c => (Track: t, Clip: c)))
            .Where(x => !x.Clip.IsMuted && !x.Track.IsMuted
                        && !string.IsNullOrEmpty(x.Clip.SourcePath))
            .Select(x => (Clip: x.Clip, Media: MediaItems.FirstOrDefault(m => m.SourcePath == x.Clip.SourcePath)))
            .Where(x => x.Media is not null && x.Media.Info.HasAudio)
            .ToList();

        _audioPlayer.Stop();
        _soundingClipIds.Clear();
        _preparedAudio.Clear();
        _previewAudibleClipIds = new HashSet<string>(audible.Select(x => x.Clip.Id));

        if (audible.Count == 0)
            return;

        // ノーマライズのゲインを全クリップ分まとめて測る（並列）。測れなければ等倍。
        var gains = await Task.WhenAll(audible.Select(async x =>
        {
            if (!x.Clip.NormalizeAudioEnabled)
                return 1.0;
            try
            {
                var peak = await _peakProvider.GetPeakAsync(
                    x.Clip.SourcePath, x.Clip.GetInPointSeconds(fps), x.Clip.GetSourceDurationSeconds(fps))
                    .ConfigureAwait(false);
                return peak.Available
                    ? AudioNormalizer.ComputeGain(peak.PeakLinear, x.Clip.NormalizeTargetDb)
                    : 1.0;
            }
            catch
            {
                return 1.0; // 解析に失敗しても再生は止めない（元の音量で鳴らす）。
            }
        })).ConfigureAwait(true);

        // フェード／ダッキング包絡も全クリップ分まとめて作る（書き出しと同じ
        // Core 計算・同じトリガー区間提供口）。ダッキング対象はトリガーの
        // 鳴っている区間を解析する。測れなければフェードだけが効く。
        var envelopes = await Task.WhenAll(audible.Select(async x =>
        {
            var needsDucking = x.Clip.DuckingRole == DuckingRole.Target;
            if (!needsDucking && x.Clip.AudioFadeInFrames <= 0 && x.Clip.AudioFadeOutFrames <= 0)
                return null;
            var triggerIntervals = needsDucking
                ? await CollectPreviewTriggerIntervalsAsync(x.Clip).ConfigureAwait(false)
                : (IReadOnlyList<AudioSegment>)Array.Empty<AudioSegment>();
            return AudioGainEnvelope.HasEnvelope(x.Clip, triggerIntervals, fps)
                ? AudioGainEnvelope.BuildBreakpoints(x.Clip, triggerIntervals, fps)
                : null;
        })).ConfigureAwait(true);

        // 解析を待っている間に停止されたり鳴らし直されたりしたら、古い再生は捨てる。
        if (!IsPlaying || generation != _audioPlayGeneration)
            return;

        for (var i = 0; i < audible.Count; i++)
            _preparedAudio[audible[i].Clip.Id] = (gains[i], envelopes[i]);

        // 解析に時間がかかった場合、その間に再生ヘッドは時計で進んでいる。
        // 音は「再生を押したフレーム」から鳴るのが正しいので、再生ヘッドを
        // startFrame にそろえてから鳴らす（セッターが再生中のアンカーを
        // このフレーム・現在時刻に付け替えるため、音と再生ヘッドは同じ
        // 位置から一緒に進み始める）。
        PlayheadFrame = startFrame;
        SyncAudioCuesToPlayhead();
    }

    /// <summary>準備済みの音声パラメータ（クリップ Id → ゲインと包絡）。StartAudioAtPlayhead が用意する。</summary>
    private readonly Dictionary<string, (double Gain, IReadOnlyList<GainBreakpoint>? Envelope)> _preparedAudio = new();

    /// <summary>現在鳴らしているクリップの Id 集合。</summary>
    private readonly HashSet<string> _soundingClipIds = new();

    /// <summary>準備時点で「鳴らせる」と判定したクリップの Id 集合（スケジューラへの音声有無の判定として渡す）。</summary>
    private HashSet<string> _previewAudibleClipIds = new();

    /// <summary>
    /// 再生ヘッド位置で鳴るべき音（PreviewAudioScheduler のタイムライン評価）と
    /// 現在鳴っている音の差分を取り、クリップ境界で開始・停止する。
    /// 再生開始時と、再生中の毎 Tick（AdvancePlayhead）から呼ぶ。
    /// 開始するキューは、そのフレームに対応する素材オフセットから鳴り、
    /// クリップ終端までの残り長さを上限として持つ（終端で必ず止まる）。
    /// </summary>
    private void SyncAudioCuesToPlayhead()
    {
        if (!IsPlaying)
            return;
        var fps = Project.FrameRate;
        var cues = PreviewAudioScheduler.CuesAt(
            Project, PlayheadFrame, fps, clip => _previewAudibleClipIds.Contains(clip.Id));
        var (toStart, toStop) = PreviewAudioScheduler.Diff(_soundingClipIds, cues);

        foreach (var clipId in toStop)
        {
            _audioPlayer.StopCue(clipId);
            _soundingClipIds.Remove(clipId);
        }
        foreach (var cue in toStart)
        {
            var prepared = _preparedAudio.TryGetValue(cue.ClipId, out var p) ? p : (1.0, null);
            var source = new AudioPreviewSource(
                cue.SourcePath,
                cue.SourceSecondsAtStart,
                cue.IsReversed,
                cue.SourceStartSeconds,
                cue.SourceEndSeconds,
                prepared.Item1,
                cue.Speed,
                prepared.Item2,
                cue.EnvelopeStartLocalSeconds,
                FrameTime.ToSeconds(cue.DurationFrames, fps));
            try
            {
                _audioPlayer.StartCue(cue.ClipId, source);
                _soundingClipIds.Add(cue.ClipId);
            }
            catch (Exception ex)
            {
                StatusMessage = $"音声の再生に失敗しました：{ex.Message}";
            }
        }
    }

    /// <summary>
    /// プレビュー用：対象クリップに効くトリガー区間（タイムライン絶対秒）を集める。
    /// 書き出し（AudioExportPlanner）と同じ提供口・同じ Core 収集関数を使う。
    /// 解析に失敗したトリガーは区間なしとして扱い、再生は止めない。
    /// </summary>
    private async Task<List<AudioSegment>> CollectPreviewTriggerIntervalsAsync(Clip target)
    {
        var fps = Project.FrameRate;
        var segmentsByTrigger = new Dictionary<string, IReadOnlyList<AudioSegment>>();
        foreach (var trigger in Project.Tracks.SelectMany(t => t.Clips)
                     .Where(c => c.DuckingRole == DuckingRole.Trigger && c.Id != target.Id
                                 && !string.IsNullOrEmpty(c.SourcePath)))
        {
            try
            {
                segmentsByTrigger[trigger.Id] = await _activityProvider
                    .GetActiveSegmentsAsync(trigger.SourcePath, trigger.GetInPointSeconds(fps),
                        trigger.GetSourceDurationSeconds(fps), target.DuckingThresholdDb)
                    .ConfigureAwait(false);
            }
            catch
            {
                segmentsByTrigger[trigger.Id] = Array.Empty<AudioSegment>();
            }
        }
        return AudioGainEnvelope.CollectTriggerIntervals(
            Project, target,
            trigger => segmentsByTrigger.TryGetValue(trigger.Id, out var s) ? s : Array.Empty<AudioSegment>(),
            fps);
    }

    /// <summary>再生中なら音声を再生ヘッド位置から鳴らし直す（シーク後に呼ぶ）。</summary>
    public void RestartAudioIfPlaying()
    {
        if (IsPlaying)
        {
            AnchorPlaybackClock();
            StartAudioAtPlayhead();
        }
    }
}
