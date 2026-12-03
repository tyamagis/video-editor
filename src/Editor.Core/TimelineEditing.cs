// タイムライン編集操作（設計プラン 2章・7章：カット、トリミング、分割、移動、リップル削除）。
// 操作はドメインモデルだけを触る。Undo/Redoはこれらの操作を
// コマンドとして記録する形で後段に組み込む（フェーズ1では操作自体を用意）。
// 位置はすべてプロジェクトフレーム（整数）で扱う。

namespace Editor.Core;

/// <summary>
/// リップル編集の対象範囲。
/// SameTrack（既定）：削除・長さ変更の影響は同じトラック内だけに閉じる（従来の RippleDeleteClip の意味論）。
/// AllTracks：他のトラックでも、基準位置より後ろのクリップが同じ量だけ詰まる／広がる。
/// どちらの範囲でもマーカーは動かさない（マーカーは曲の構造＝絶対位置への印であり、
/// クリップの詰めに連動させるとサビ・ドロップ位置の印が壊れるため。意図した規則）。
/// </summary>
public enum RippleScope
{
    SameTrack,
    AllTracks
}

/// <summary>トラックに対する編集操作の集まり。</summary>
public static class TimelineEditor
{
    /// <summary>
    /// クリップを再生ヘッド位置（フレーム）で分割する。分割後の後半クリップを返す。
    /// 分割位置がクリップ範囲外（先頭・末尾ちょうども含む）の場合は null を返す。
    /// キーフレームは分割位置で分けられ、後半は相対フレームが振り直される。
    /// 2片の長さの和は元の長さと一致する（フレームは整数のため端数は出ない）。
    /// </summary>
    public static Clip? SplitClip(Track track, Clip clip, long frame)
    {
        if (!track.Clips.Contains(clip))
            throw new ArgumentException("指定されたクリップはこのトラックにありません。", nameof(clip));
        if (frame <= clip.StartFrame || frame >= clip.EndFrame)
            return null;

        var offset = frame - clip.StartFrame;
        // 分割位置の素材側オフセット（タイムラインの経過フレーム × 速度、プロジェクトフレーム換算）。
        var sourceOffset = offset * clip.Speed;
        var second = clip.Clone();
        second.StartFrame = frame;
        if (clip.IsReversed)
        {
            // 逆再生：タイムラインの後半は素材の手前側になる。
            // 後半の素材範囲は [InPoint, InPoint+使用範囲-sourceOffset]（イン点は変わらない）。
            // 前半の素材範囲は [InPoint+使用範囲-sourceOffset, InPoint+使用範囲] になるので、
            // 前半のイン点を後ろへずらす（後半の素材の長さ分だけ前半の末尾が前に来る）。
            second.InPointFrames = clip.InPointFrames;
            clip.InPointFrames = clip.InPointFrames
                + (long)Math.Round(clip.SourceDurationFramesExact - sourceOffset, MidpointRounding.AwayFromZero);
        }
        else
        {
            second.InPointFrames = clip.InPointFrames
                + (long)Math.Round(sourceOffset, MidpointRounding.AwayFromZero);
        }
        second.DurationFrames = clip.EndFrame - frame;

        // 分割で生まれる後半は元のクリップの途中からの続き。
        // 開始側トランジションは元の境界に付くものなので、後半には付けない。
        second.TransitionKind = TransitionKind.None;
        second.TransitionDurationFrames = 30;

        // 後半クリップのキーフレームは分割位置を0として振り直す。
        foreach (var kt in second.KeyframeTracks)
        {
            kt.Keyframes = kt.Keyframes
                .Where(k => k.TimeFrames > offset)
                .Select(k => new Keyframe(k.TimeFrames - offset, k.Value, k.Interpolation))
                .ToList();
        }

        // 前半クリップは分割位置より後のキーフレームを捨てる。
        foreach (var kt in clip.KeyframeTracks)
            kt.Keyframes = kt.Keyframes.Where(k => k.TimeFrames <= offset).ToList();

        clip.DurationFrames = offset;
        track.Clips.Insert(track.Clips.IndexOf(clip) + 1, second);
        return second;
    }

    /// <summary>クリップの先頭側をトリミングする。イン点が後ろへずれる。</summary>
    public static void TrimClipStart(Clip clip, long newStartFrame)
    {
        if (newStartFrame < clip.StartFrame || newStartFrame >= clip.EndFrame)
            throw new ArgumentOutOfRangeException(nameof(newStartFrame), "トリミング位置がクリップ範囲外です。");

        var delta = newStartFrame - clip.StartFrame;
        if (!clip.IsReversed)
            // 順再生：先頭を削るとイン点が後ろへずれる（削ったタイムライン時間 × 速度だけ素材が進む）。
            // 逆再生：先頭は素材の末尾側を再生しているので、削ってもイン点（素材範囲の先頭）は変わらない。
            clip.InPointFrames += (long)Math.Round(delta * clip.Speed, MidpointRounding.AwayFromZero);
        clip.DurationFrames -= delta;
        clip.StartFrame = newStartFrame;
    }

    /// <summary>クリップの末尾側をトリミングする。</summary>
    public static void TrimClipEnd(Clip clip, long newEndFrame)
    {
        if (newEndFrame <= clip.StartFrame || newEndFrame > clip.EndFrame)
            throw new ArgumentOutOfRangeException(nameof(newEndFrame), "トリミング位置がクリップ範囲外です。");

        if (clip.IsReversed)
            // 逆再生：末尾は素材の先頭側を再生しているので、削った分だけイン点が後ろへずれる
            // （削ったタイムライン時間 × 速度だけ素材範囲の先頭が進む）。
            clip.InPointFrames += (long)Math.Round((clip.EndFrame - newEndFrame) * clip.Speed, MidpointRounding.AwayFromZero);
        clip.DurationFrames = newEndFrame - clip.StartFrame;
    }

    /// <summary>
    /// クリップの再生速度を変える。素材の使用範囲（イン点とその長さ）は変えず、
    /// タイムライン上の長さを「使用範囲 ÷ 新しい速度」に合わせる（開始位置は固定）。
    /// 長さは整数フレームに丸めるため、使用範囲が新しい速度で割り切れないときは
    /// 最大1フレーム未満の量子化誤差が出る（フレームモデルの本質的な性質で、
    /// 速度を変えて元に戻すと長さが最大1フレームずれることがある）。
    /// 速度は Clip.ClampSpeed で [0.1, 4.0] に丸める。
    /// </summary>
    public static void ChangeSpeed(Clip clip, double newSpeed)
    {
        var clamped = Clip.ClampSpeed(newSpeed);
        if (Math.Abs(clamped - clip.Speed) < 1e-12)
            return;
        var sourceDuration = clip.SourceDurationFramesExact;
        clip.Speed = clamped;
        clip.DurationFrames = (long)Math.Round(sourceDuration / clamped, MidpointRounding.AwayFromZero);
    }

    /// <summary>クリップを移動する。0より前には出ない。</summary>
    public static void MoveClip(Clip clip, long newStartFrame)
    {
        clip.StartFrame = Math.Max(0, newStartFrame);
    }

    /// <summary>
    /// クリップを別のトラックへ移動する（段階A・A1）。移動元のトラックを返す。
    /// newStartFrame を渡せば開始フレームも同時に変える（0未満は0に丸める）。
    /// 種別が合わないトラック（ClipTrackCompatibility）へは移せない：
    /// ArgumentException を投げ、プロジェクトは一切変更しない。
    /// 対象トラックがプロジェクトに属さない・クリップがどのトラックにも
    /// 無い場合も ArgumentException。同じトラックへの移動は開始フレームの
    /// 変更だけになる。
    /// </summary>
    public static Track MoveClipToTrack(EditorProject project, Clip clip, Track targetTrack, long? newStartFrame = null)
    {
        if (!project.Tracks.Contains(targetTrack))
            throw new ArgumentException("移動先トラックはこのプロジェクトにありません。", nameof(targetTrack));
        var sourceTrack = project.Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
        if (sourceTrack is null)
            throw new ArgumentException("指定されたクリップはこのプロジェクトのどのトラックにもありません。", nameof(clip));
        if (!ClipTrackCompatibility.CanPlace(clip, targetTrack))
            throw new ArgumentException(
                $"クリップ種別 {clip.Kind} はトラック種別 {targetTrack.Kind} に置けません。", nameof(targetTrack));

        if (!ReferenceEquals(sourceTrack, targetTrack))
        {
            sourceTrack.Clips.Remove(clip);
            targetTrack.Clips.Add(clip);
        }
        if (newStartFrame is { } start)
            MoveClip(clip, start);
        return sourceTrack;
    }

    /// <summary>
    /// クリップを別のトラックへ移動する（失敗しても例外を投げない版）。
    /// 種別不一致・クリップ不在・トラック不在では false を返し、何も変更しない。
    /// </summary>
    public static bool TryMoveClipToTrack(EditorProject project, Clip clip, Track targetTrack, long? newStartFrame = null)
    {
        if (!project.Tracks.Contains(targetTrack))
            return false;
        var sourceTrack = project.Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
        if (sourceTrack is null || !ClipTrackCompatibility.CanPlace(clip, targetTrack))
            return false;
        MoveClipToTrack(project, clip, targetTrack, newStartFrame);
        return true;
    }

    /// <summary>
    /// クリップ内の無音区間（タイムラインフレーム）を切り取り、後ろを詰める。
    /// 無音区間ごとに前後で分割し、無音部分を削除して後ろのクリップを前に詰める（リップル削除）。
    /// segments はタイムラインフレームで、昇順の想定。範囲外・空の区間は無視する。
    /// 後ろの区間から処理するため、前の区間の位置はずれない。
    /// 戻り値は切り取った区間の数。
    /// </summary>
    public static int CutSilenceRanges(
        Track track, Clip clip, IReadOnlyList<(long StartFrame, long EndFrame)> segments)
    {
        if (!track.Clips.Contains(clip))
            throw new ArgumentException("指定されたクリップはこのトラックにありません。", nameof(clip));

        var removed = 0;
        foreach (var (start, end) in segments.OrderByDescending(s => s.StartFrame))
        {
            // クリップ自体が先の処理で消えていたら（先頭からの無音区間の切り取り）、終わり。
            if (!track.Clips.Contains(clip))
                break;
            if (end <= clip.StartFrame || start >= clip.EndFrame || end - start < 1)
                continue;
            var cutStart = Math.Max(start, clip.StartFrame);
            var cutEnd = Math.Min(end, clip.EndFrame);
            if (cutEnd - cutStart < 1)
                continue;

            Clip silencePiece;
            if (cutEnd < clip.EndFrame)
            {
                // 無音区間の終わりで分割する。後半は無音区間の後ろの残り。
                // （SplitClip は clip を左側に短くする。）
                SplitClip(track, clip, cutEnd);
            }
            if (cutStart > clip.StartFrame)
            {
                // 無音区間の始まりで分割する。返された後半が無音部分。
                var middle = SplitClip(track, clip, cutStart);
                if (middle is null)
                    continue;
                silencePiece = middle;
            }
            else
            {
                // 無音区間がクリップ先頭から始まる。clip 自身が無音部分。
                silencePiece = clip;
            }

            RippleDeleteClip(track, silencePiece);
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// クリップを削除し、同じトラック上で後ろにあるクリップを前に詰める（リップル削除）。
    /// 「後ろ」の判定は従来どおり、削除クリップの終了位置ちょうど以降に開始するクリップ。
    /// 削除クリップと重なって始まるクリップは動かさない（重なりは利用者が意図して置いたものとみなす）。
    /// </summary>
    public static void RippleDeleteClip(Track track, Clip clip)
    {
        if (!track.Clips.Remove(clip))
            return;

        var end = clip.EndFrame;
        var duration = clip.DurationFrames;
        foreach (var other in track.Clips.Where(c => c.StartFrame >= end))
            other.StartFrame -= duration;
    }

    /// <summary>
    /// プロジェクト単位のリップル削除。scope が AllTracks のときは、他のトラックでも
    /// 削除クリップの終了位置以降に始まるクリップが同じ長さだけ前に詰まる。
    /// クリップがどのトラックにも無ければ何もしない。
    /// </summary>
    public static void RippleDeleteClip(EditorProject project, Clip clip, RippleScope scope)
    {
        var track = project.Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
        if (track is null)
            return;
        if (scope == RippleScope.SameTrack)
        {
            RippleDeleteClip(track, clip);
            return;
        }

        var end = clip.EndFrame;
        var duration = clip.DurationFrames;
        track.Clips.Remove(clip);
        foreach (var t in project.Tracks)
        {
            foreach (var other in t.Clips.Where(c => c.StartFrame >= end))
                other.StartFrame -= duration;
        }
    }

    /// <summary>後続クリップ（基準位置以降に始まるもの）を delta フレームだけずらす。delta が負なら前に詰まる。0未満にはしない。</summary>
    private static void ShiftFollowers(Track track, Clip except, long fromEndFrame, long deltaFrames)
    {
        if (deltaFrames == 0)
            return;
        foreach (var other in track.Clips)
        {
            if (ReferenceEquals(other, except))
                continue;
            if (other.StartFrame >= fromEndFrame)
                other.StartFrame = Math.Max(0, other.StartFrame + deltaFrames);
        }
    }

    /// <summary>プロジェクト内の全トラックで後続クリップをずらす（AllTracks 用）。</summary>
    private static void ShiftFollowers(EditorProject project, Clip except, long fromEndFrame, long deltaFrames)
    {
        foreach (var track in project.Tracks)
            ShiftFollowers(track, except, fromEndFrame, deltaFrames);
    }

    /// <summary>
    /// リップル末尾トリミング。末尾を動かした量（delta）だけ、同じトラックの後続クリップが追随する。
    /// 短くすれば後続は前に詰まる。延長の可否は TrimClipEnd と同じ（現在の終了より後ろへは伸ばせない。
    /// ドラッグ操作では開始時点の状態へ戻してから適用するため、「短くした分を戻す」動きは実質的に効く）。
    /// </summary>
    public static void RippleTrimClipEnd(Track track, Clip clip, long newEndFrame)
    {
        var oldEnd = clip.EndFrame;
        TrimClipEnd(clip, newEndFrame);
        ShiftFollowers(track, clip, oldEnd, newEndFrame - oldEnd);
    }

    /// <summary>プロジェクト単位のリップル末尾トリミング。AllTracks では他トラックの後続も追随する。</summary>
    public static void RippleTrimClipEnd(EditorProject project, Track track, Clip clip, long newEndFrame, RippleScope scope)
    {
        if (scope == RippleScope.SameTrack)
        {
            RippleTrimClipEnd(track, clip, newEndFrame);
            return;
        }
        var oldEnd = clip.EndFrame;
        TrimClipEnd(clip, newEndFrame);
        ShiftFollowers(project, clip, oldEnd, newEndFrame - oldEnd);
    }

    /// <summary>
    /// リップル先頭トリミング。先頭を後ろへ削ると長さが縮んだ分だけ後続が前に詰まり、
    /// 先頭を前へ伸ばす（TrimClipStart の範囲内では起きない）場合も同じ規則で追随する。
    /// </summary>
    public static void RippleTrimClipStart(Track track, Clip clip, long newStartFrame)
    {
        var oldEnd = clip.EndFrame;
        var oldStart = clip.StartFrame;
        TrimClipStart(clip, newStartFrame);
        ShiftFollowers(track, clip, oldEnd, -(newStartFrame - oldStart));
    }

    /// <summary>プロジェクト単位のリップル先頭トリミング。AllTracks では他トラックの後続も追随する。</summary>
    public static void RippleTrimClipStart(EditorProject project, Track track, Clip clip, long newStartFrame, RippleScope scope)
    {
        if (scope == RippleScope.SameTrack)
        {
            RippleTrimClipStart(track, clip, newStartFrame);
            return;
        }
        var oldEnd = clip.EndFrame;
        var oldStart = clip.StartFrame;
        TrimClipStart(clip, newStartFrame);
        ShiftFollowers(project, clip, oldEnd, -(newStartFrame - oldStart));
    }

    /// <summary>
    /// リップル移動。クリップと、その終了位置以降に始まる後続クリップをまとめて同じ量だけ動かす。
    /// クリップが0より前に出ないよう、delta はクリップの開始位置で頭打ちにする。
    /// 実際に適用した delta を返す。
    /// </summary>
    public static long RippleMoveClip(Track track, Clip clip, long newStartFrame)
    {
        var delta = Math.Max(0, newStartFrame) - clip.StartFrame;
        if (delta == 0)
            return 0;
        var oldEnd = clip.EndFrame;
        clip.StartFrame += delta;
        ShiftFollowers(track, clip, oldEnd, delta);
        return delta;
    }
}
