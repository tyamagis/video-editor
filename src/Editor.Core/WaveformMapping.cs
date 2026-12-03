// 波形表示のバケット写像（タイムラインの波形描画用）。
// 波形データ（WaveformData）は素材ファイル全体を等分したバケット列だが、
// クリップが画面に表示するのは素材の使用範囲（イン点＋使用範囲の長さ）だけ。
// そのため描画位置（クリップ表示幅に対する割合）からバケットを引くときは、
// 割合をいったんタイムラインフレームへ戻し、Clip.GetSourceTimeSeconds
// （プレビュー描画・書き出し・プレビュー音声がすべて通る唯一の素材時刻写像）
// で素材内時刻へ変換してから、ファイル全体のバケットへ写す。
// ここを割合の直接写像（割合 × バケット数）にすると、トリミングした
// クリップで波形と実際に鳴る音が食い違う。

namespace Editor.Core;

/// <summary>波形バケットへの写像。変換規則はここだけが持つ。</summary>
public static class WaveformMapping
{
    /// <summary>
    /// 素材内時刻（秒）に対応するバケット番号。ファイル全体の長さに対する
    /// 割合で引く。範囲外は端のバケットに丸める。不正な入力は 0。
    /// </summary>
    public static int BucketIndex(double sourceSeconds, double fileDurationSeconds, int bucketCount)
    {
        if (bucketCount <= 0)
            return 0;
        if (!double.IsFinite(sourceSeconds) || !double.IsFinite(fileDurationSeconds)
            || fileDurationSeconds <= 0)
            return 0;
        var fraction = Math.Clamp(sourceSeconds / fileDurationSeconds, 0.0, 1.0);
        return Math.Min(bucketCount - 1, (int)(fraction * bucketCount));
    }

    /// <summary>
    /// クリップの表示幅に対する割合（0＝クリップ左端、1＝右端）に対応する
    /// バケット番号。割合→タイムラインフレーム→素材内時刻→バケット、と
    /// GetSourceTimeSeconds を経由するため、トリミング・速度変更・逆再生の
    /// すべてで「その位置で実際に鳴る音」の波形になる。
    /// </summary>
    public static int BucketIndexAt(
        Clip clip, double fraction, double fileDurationSeconds, int frameRate, int bucketCount)
    {
        if (bucketCount <= 0)
            return 0;
        var f = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        var timelineFrame = clip.StartFrame + f * clip.DurationFrames;
        var sourceSeconds = clip.GetSourceTimeSeconds(timelineFrame, frameRate);
        return BucketIndex(sourceSeconds, fileDurationSeconds, bucketCount);
    }
}
