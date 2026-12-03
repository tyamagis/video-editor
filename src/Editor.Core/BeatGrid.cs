// 拍グリッドとビートマップ（設計プラン 4章）。
// 方式A（BPM方式）はフェーズ1で実装。方式B（波形検出）と
// BPM自動検出はフェーズ2のため、ここではインターフェースと
// BPM方式からのビートマップ生成だけを用意する。

namespace Editor.Core;

/// <summary>ビートマップの由来。検出結果も最終的には同じ形で保持する。</summary>
public enum BeatMapSource
{
    ManualBpm,
    AutoDetected,
    WaveformDetected
}

/// <summary>曲中の拍時刻の列。BPM方式・波形検出のどちらで作ってもこの形になる。</summary>
public sealed class BeatMap
{
    public BeatMapSource Source { get; set; } = BeatMapSource.ManualBpm;
    public double Bpm { get; set; } = 120.0;
    public double OffsetSeconds { get; set; }
    public List<double> BeatTimes { get; set; } = new();

    /// <summary>BPMとオフセットから等間隔の拍時刻を算出する（方式A）。</summary>
    public static BeatMap FromBpm(double bpm, double offsetSeconds, double durationSeconds)
    {
        // NaN・無限大は <= 0 のチェックをすり抜ける。特に bpm=+Inf は間隔 0 になり
        // 下のループが進まなくなる（無限ループ）ため、有限でない値を弾く。
        if (!double.IsFinite(bpm) || bpm <= 0)
            throw new ArgumentOutOfRangeException(nameof(bpm), "BPMは0より大きくなければなりません。");
        if (!double.IsFinite(durationSeconds) || durationSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));

        var interval = 60.0 / bpm;
        var times = new List<double>();
        for (var t = offsetSeconds; t <= durationSeconds; t += interval)
            times.Add(t);

        return new BeatMap
        {
            Source = BeatMapSource.ManualBpm,
            Bpm = bpm,
            OffsetSeconds = offsetSeconds,
            BeatTimes = times
        };
    }
}

/// <summary>BPMから拍位置を計算する純粋関数群。単体テストの対象。</summary>
public static class BeatGridCalculator
{
    /// <summary>1拍の長さ（秒）。</summary>
    public static double BeatIntervalSeconds(double bpm)
    {
        if (!double.IsFinite(bpm) || bpm <= 0)
            throw new ArgumentOutOfRangeException(nameof(bpm), "BPMは0より大きくなければなりません。");
        return 60.0 / bpm;
    }

    /// <summary>指定区間の拍時刻を返す。</summary>
    public static List<double> GetBeatTimes(double bpm, double offsetSeconds, double durationSeconds)
        => BeatMap.FromBpm(bpm, offsetSeconds, durationSeconds).BeatTimes;

    /// <summary>時刻が属する拍の番号（0始まり）。オフセットより前は-1。</summary>
    public static int BeatIndexAt(double timeSeconds, double bpm, double offsetSeconds)
    {
        var interval = BeatIntervalSeconds(bpm);
        if (timeSeconds < offsetSeconds)
            return -1;
        return (int)Math.Floor((timeSeconds - offsetSeconds) / interval);
    }

    /// <summary>
    /// 最も近い拍時刻を返す。許容範囲（既定0.05秒）より遠ければ null。
    /// スナップ判定に使う。
    /// </summary>
    public static double? SnapToBeat(double timeSeconds, double bpm, double offsetSeconds, double toleranceSeconds = 0.05)
    {
        var interval = BeatIntervalSeconds(bpm);
        if (timeSeconds < offsetSeconds)
            return null;

        var beats = (timeSeconds - offsetSeconds) / interval;
        var nearest = Math.Round(beats) * interval + offsetSeconds;
        return Math.Abs(nearest - timeSeconds) <= toleranceSeconds ? nearest : null;
    }

    /// <summary>
    /// 検出した拍時刻の列の中で最も近いものを返す。許容範囲より遠ければ null。
    /// 検出ビートマップがあるときのスナップに使う（BPMグリッドではなく検出拍に合わせる）。
    /// </summary>
    public static double? SnapToBeatTimes(double timeSeconds, IReadOnlyList<double> beatTimes, double toleranceSeconds = 0.05)
    {
        double? best = null;
        var bestDist = double.MaxValue;
        foreach (var t in beatTimes)
        {
            var dist = Math.Abs(t - timeSeconds);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = t;
            }
        }
        return bestDist <= toleranceSeconds ? best : null;
    }

    /// <summary>小節の先頭かどうか（4拍を1小節とする）。小節線を濃く描く判定に使う。</summary>
    public static bool IsBarStart(int beatIndex) => beatIndex >= 0 && beatIndex % 4 == 0;
}

/// <summary>
/// プロジェクトの拍グリッドをフレームから導出する計算。
/// 拍はフレームに従属する表示であり、1拍 = fps × 60 / BPM フレーム（一般に非整数）。
/// 各拍の位置は「オフセット + n × 1拍フレーム」の乗算で求めるため、
/// 割り切れない BPM でも整数化・加算の累積誤差で拍位置がずれていかない。
/// 拍位置はフレーム空間の double で返す（描画・スナップ用）。
/// </summary>
public static class BeatGridFrames
{
    /// <summary>1拍の長さ（フレーム数、非整数あり得る）。</summary>
    public static double FramesPerBeat(int frameRate, double bpm)
    {
        if (!double.IsFinite(bpm) || bpm <= 0)
            throw new ArgumentOutOfRangeException(nameof(bpm), "BPMは0より大きくなければなりません。");
        return FrameTime.EffectiveFrameRate(frameRate) * 60.0 / bpm;
    }

    /// <summary>指定区間 [0, durationFrames] の拍位置（フレーム、昇順）を返す。オフセット位置が0拍目。</summary>
    public static List<double> GetBeatFrames(double bpm, long offsetFrames, long durationFrames, int frameRate)
    {
        var framesPerBeat = FramesPerBeat(frameRate, bpm);
        var times = new List<double>();
        for (var n = 0; ; n++)
        {
            var frame = offsetFrames + n * framesPerBeat;
            if (frame > durationFrames)
                break;
            times.Add(frame);
        }
        return times;
    }

    /// <summary>フレーム位置が属する拍の番号（0始まり）。オフセットより前は-1。</summary>
    public static int BeatIndexAtFrame(double frame, double bpm, long offsetFrames, int frameRate)
    {
        var framesPerBeat = FramesPerBeat(frameRate, bpm);
        if (frame < offsetFrames)
            return -1;
        return (int)Math.Floor((frame - offsetFrames) / framesPerBeat);
    }

    /// <summary>
    /// 最も近い拍位置（フレーム）を返す。許容範囲（フレーム）より遠ければ null。
    /// スナップ判定に使う。
    /// </summary>
    public static double? SnapToBeatFrame(
        double frame, double bpm, long offsetFrames, int frameRate, double toleranceFrames)
    {
        var framesPerBeat = FramesPerBeat(frameRate, bpm);
        if (frame < offsetFrames)
            return null;
        var beats = (frame - offsetFrames) / framesPerBeat;
        var nearest = Math.Round(beats) * framesPerBeat + offsetFrames;
        return Math.Abs(nearest - frame) <= toleranceFrames ? nearest : null;
    }

    /// <summary>小節の先頭かどうか（4拍を1小節とする）。</summary>
    public static bool IsBarStart(int beatIndex) => BeatGridCalculator.IsBarStart(beatIndex);
}
