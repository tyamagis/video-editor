// プレビュー音声のスケジューリング（純粋ロジック）。
// プレビュー音声はタイムライン評価に従う、という規則をここに集約する：
// あるタイムラインフレームで「鳴るべき音」は、そのフレームでアクティブな
// 音声つきクリップ（クリップ・トラックのミュートを除く）だけで決まり、
// 各クリップは再生・書き出しと共有の素材時刻写像（Clip.GetSourceTimeSeconds）
// で決まる素材オフセットから鳴る。クリップ終端では止まり、ギャップでは
// 無音になり、次のクリップ開始で鳴り始める。
// 旧方式は「再生開始時点でアクティブなクリップだけを集めて鳴らしっぱなし」
// だったため、クリップ終端を過ぎても素材末尾まで鳴り続け、ギャップから
// 再生を始めると後方のクリップに到達しても鳴り始めなかった。
// 再生側は毎 Tick、CuesAt の結果と現在鳴っている集合の差分（Diff）を取って
// 開始・停止する。境界フレーム（NextBoundaryFrame）は、その差分が変わり
// うる最も近い未来のフレーム。

namespace Editor.Core;

/// <summary>あるフレームから鳴り始めるプレビュー音声キュー1つ。</summary>
/// <param name="ClipId">対象クリップの Id（開始・停止の対応付けに使う）。</param>
/// <param name="SourcePath">素材ファイルへのパス。</param>
/// <param name="StartFrame">鳴り始めるタイムラインフレーム（問い合わせフレーム。クリップ開始以降であることが保証される）。</param>
/// <param name="EndFrame">クリップの終了フレーム（排他）。このフレーム以降は鳴らない。</param>
/// <param name="SourceSecondsAtStart">StartFrame に対応する素材内時刻（秒）。GetSourceTimeSeconds で決まる。</param>
/// <param name="IsReversed">逆再生か。</param>
/// <param name="Speed">再生速度（倍率）。</param>
/// <param name="SourceStartSeconds">素材の使用区間の開始（イン点、秒）。逆再生のデコード区間に使う。</param>
/// <param name="SourceEndSeconds">素材の使用区間の終了（イン点＋使用範囲、秒）。逆再生のデコード区間に使う。</param>
/// <param name="EnvelopeStartLocalSeconds">StartFrame のクリップ相対時刻（秒）。フェード／ダッキング包絡の評価開始位置。</param>
public sealed record PreviewAudioCue(
    string ClipId,
    string SourcePath,
    long StartFrame,
    long EndFrame,
    double SourceSecondsAtStart,
    bool IsReversed,
    double Speed,
    double SourceStartSeconds,
    double SourceEndSeconds,
    double EnvelopeStartLocalSeconds)
{
    /// <summary>このキューが鳴ってよい長さ（タイムラインフレーム数）。</summary>
    public long DurationFrames => Math.Max(0, EndFrame - StartFrame);
}

/// <summary>プレビュー音声のスケジューリング。プロジェクトとフレームから、鳴るべきキューの集合を決める。</summary>
public static class PreviewAudioScheduler
{
    /// <summary>
    /// そのクリップがプレビューで鳴らせるか（ミュートでなく、素材パスがあり、
    /// 素材に音声がある）。hasAudio は素材情報を持つ呼び出し側が渡す判定
    /// （Core はメディア情報を知らないため）。
    /// </summary>
    private static bool IsAudible(Clip clip, Track track, Func<Clip, bool> hasAudio)
        => !clip.IsMuted && !track.IsMuted
           && !string.IsNullOrEmpty(clip.SourcePath)
           && hasAudio(clip);

    /// <summary>フレーム位置で鳴るべきキューの一覧（そのフレームでアクティブな音声つきクリップ全て）。</summary>
    public static IReadOnlyList<PreviewAudioCue> CuesAt(
        EditorProject project, long frame, int frameRate, Func<Clip, bool> hasAudio)
    {
        var cues = new List<PreviewAudioCue>();
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!clip.IsActiveAt(frame) || !IsAudible(clip, track, hasAudio))
                    continue;
                cues.Add(new PreviewAudioCue(
                    clip.Id,
                    clip.SourcePath,
                    frame,
                    clip.EndFrame,
                    clip.GetSourceTimeSeconds(frame, frameRate),
                    clip.IsReversed,
                    clip.Speed,
                    clip.GetInPointSeconds(frameRate),
                    clip.GetInPointSeconds(frameRate) + clip.GetSourceDurationSeconds(frameRate),
                    FrameTime.ToSeconds(frame - clip.StartFrame, frameRate)));
            }
        }
        return cues;
    }

    /// <summary>
    /// frame より後で、鳴るべき集合が変わりうる最も近いフレーム
    /// （音声つきクリップの開始・終了のうち最小のもの）。無ければ null。
    /// </summary>
    public static long? NextBoundaryFrame(
        EditorProject project, long frame, Func<Clip, bool> hasAudio)
    {
        long? next = null;
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (!IsAudible(clip, track, hasAudio))
                    continue;
                if (clip.StartFrame > frame)
                    next = next is null ? clip.StartFrame : Math.Min(next.Value, clip.StartFrame);
                if (clip.EndFrame > frame)
                    next = next is null ? clip.EndFrame : Math.Min(next.Value, clip.EndFrame);
            }
        }
        return next;
    }

    /// <summary>
    /// 現在鳴っているクリップ集合と、あるフレームで鳴るべきキューの差分。
    /// ToStart は新たに鳴らし始めるキュー、ToStop は止めるクリップ Id。
    /// 鳴り続けるクリップはどちらにも入らない（鳴らし直さない）。
    /// </summary>
    public static (IReadOnlyList<PreviewAudioCue> ToStart, IReadOnlyList<string> ToStop) Diff(
        IReadOnlyCollection<string> soundingClipIds, IReadOnlyList<PreviewAudioCue> desired)
    {
        var desiredIds = new HashSet<string>(desired.Select(c => c.ClipId));
        var toStart = desired.Where(c => !soundingClipIds.Contains(c.ClipId)).ToList();
        var toStop = soundingClipIds.Where(id => !desiredIds.Contains(id)).ToList();
        return (toStart, toStop);
    }
}
