// スナップ先の計算（クリップの移動・トリミング時の吸着）。
// UI（TimelineControl）はピクセル閾値をフレームへ換算して渡し、ここはフレームだけを扱う純粋ロジックにする
// （テスト可能にするため。閾値の換算は UI 側：SnapThresholdPixels / PixelsPerFrame）。
//
// スナップ先（候補）の内訳：
//   - タイムライン先頭（フレーム0）
//   - マーカー位置（プロジェクトの全マーカー）
//   - 再生ヘッド位置（呼び出し側が渡したとき）
//   - 他クリップの開始・終了（全トラック。ドラッグ中のクリップと、そのグループの
//     クリップは除外する＝自分自身の端には吸着しない）
//   - 拍グリッド（GridMode=Beat のときだけ、呼び出し側が拍位置を候補に足す。
//     検出ビートマップがあればその時刻をフレームへ写したもの、BPM グリッドなら BeatGridFrames）

namespace Editor.Core;

/// <summary>スナップ候補の収集と吸着計算。</summary>
public static class SnapCalculator
{
    /// <summary>
    /// スナップ候補のフレーム位置を集める（昇順・重複なし）。
    /// excludedClips に入れたクリップ（ドラッグ中のクリップとそのグループ全員）の端は含めない。
    /// playheadFrame が null でなければ再生ヘッド位置も候補に入れる。
    /// 候補はフレーム位置（double。マーカー・クリップ端は整数フレーム、再生ヘッドも整数フレーム）。
    /// </summary>
    public static List<double> CollectSnapPoints(
        EditorProject project,
        IEnumerable<Clip>? excludedClips = null,
        double? playheadFrame = null)
    {
        var excludedIds = excludedClips is null
            ? new HashSet<string>()
            : new HashSet<string>(excludedClips.Select(c => c.Id));
        var points = new SortedSet<double> { 0.0 };
        foreach (var marker in project.Markers)
            points.Add(marker.Frame);
        if (playheadFrame is { } playhead && playhead >= 0)
            points.Add(playhead);
        foreach (var track in project.Tracks)
        {
            foreach (var clip in track.Clips)
            {
                if (excludedIds.Contains(clip.Id))
                    continue;
                points.Add(clip.StartFrame);
                points.Add(clip.EndFrame);
            }
        }
        return points.ToList();
    }

    /// <summary>
    /// 拍位置を候補へ足す（GridMode=Beat のときの UI 用。重複は除き、昇順を保つ）。
    /// 拍はプロジェクト全体に生成すると本数が膨らむため、対象位置の前後
    /// toleranceFrames 以内にある拍だけを足せば十分（吸着はその範囲でしか起きない）。
    /// </summary>
    public static List<double> WithNearbyBeatPoints(
        IReadOnlyList<double> candidates, IEnumerable<double> beatFrames, double nearFrame, double toleranceFrames)
    {
        var merged = new SortedSet<double>(candidates);
        foreach (var beat in beatFrames)
        {
            if (Math.Abs(beat - nearFrame) <= toleranceFrames)
                merged.Add(beat);
        }
        return merged.ToList();
    }

    /// <summary>最も近い候補へ吸着する。許容範囲（toleranceFrames）より遠ければ null。</summary>
    public static double? SnapToNearest(double frame, IReadOnlyList<double> candidates, double toleranceFrames)
    {
        if (toleranceFrames < 0)
            throw new ArgumentOutOfRangeException(nameof(toleranceFrames), "スナップ許容範囲は0以上でなければなりません。");
        double? best = null;
        var bestDist = double.MaxValue;
        foreach (var candidate in candidates)
        {
            var dist = Math.Abs(candidate - frame);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = candidate;
            }
        }
        return bestDist <= toleranceFrames ? best : null;
    }

    /// <summary>
    /// クリップ移動のスナップ。開始端と終了端の両方を候補と比べ、
    /// 補正量が小さい方の端で吸着した開始フレームを返す。どちらも範囲外なら要求どおりの開始フレーム。
    /// 同点の場合は開始端を優先する（開始位置を決める操作のため）。
    /// 結果は0未満にはしない（MoveClip と同じ規則）。
    /// </summary>
    public static double SnapMoveStart(
        double requestedStartFrame, long durationFrames, IReadOnlyList<double> candidates, double toleranceFrames)
    {
        var snappedStart = SnapToNearest(requestedStartFrame, candidates, toleranceFrames);
        var snappedEnd = SnapToNearest(requestedStartFrame + durationFrames, candidates, toleranceFrames);

        var startCorrection = snappedStart is { } s ? Math.Abs(s - requestedStartFrame) : double.MaxValue;
        var endCorrection = snappedEnd is { } e ? Math.Abs(e - (requestedStartFrame + durationFrames)) : double.MaxValue;

        double result;
        if (startCorrection == double.MaxValue && endCorrection == double.MaxValue)
            result = requestedStartFrame;
        else if (startCorrection <= endCorrection)
            result = snappedStart!.Value;
        else
            result = snappedEnd!.Value - durationFrames;
        return Math.Max(0, result);
    }
}
