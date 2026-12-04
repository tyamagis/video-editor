// クリップ両端ドラッグの当たり判定と、トリミング量のクランプ計算。
// 従来の TimelineEditor.TrimClipStart / TrimClipEnd は「現在の範囲内への
// 縮小」だけを扱い、延長は例外だった（素材の総長をモデルが知らなかったため）。
// ここでは Clip.SourceLengthFrames を前提に、ドラッグの要求位置を
// 「素材の範囲内・最小長1フレーム・タイムライン先頭より前へ出ない」へ
// 丸めてから適用する。丸めの計算は純粋関数（Clamp*）に寄せ、
// 適用（Apply*）はその結果を書き込むだけにする。
// 縮小方向の素材時刻の動きは、従来の TrimClipStart / TrimClipEnd と
// まったく同じ規則（順再生の先頭削りはイン点が進む、逆再生の末尾削りは
// イン点が進む、等）にそろえてある。

namespace Editor.Core;

/// <summary>クリップの端のうち掴んでいる側。</summary>
public enum ClipEdge
{
    None,
    Start,
    End
}

/// <summary>両端ドラッグによるトリミングの計算と適用。</summary>
public static class ClipTrimming
{
    /// <summary>端を掴める幅（px）。TimelineControl の従来の当たり判定と同じ。</summary>
    public const double EdgeGrabPixels = 6.0;

    /// <summary>
    /// X座標がクリップ矩形のどちらの端に当たるか。右端を優先し（従来の
    /// 当たり判定と同じ）、左端は矩形が掴み幅の2倍より広いときだけ当たる
    /// （狭いクリップで左右を取り違えないため）。thresholdPx は掴み幅。
    /// </summary>
    public static ClipEdge EdgeAt(double x, double rectLeft, double rectWidth, double thresholdPx = EdgeGrabPixels)
    {
        if (Math.Abs(x - (rectLeft + rectWidth)) <= thresholdPx)
            return ClipEdge.End;
        if (rectWidth > thresholdPx * 2 && Math.Abs(x - rectLeft) <= thresholdPx)
            return ClipEdge.Start;
        return ClipEdge.None;
    }

    /// <summary>素材時刻換算の丸め（TimelineEditor のトリミングと同じ AwayFromZero）。</summary>
    private static long RoundSourceFrames(double value)
        => (long)Math.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>
    /// 先頭側へ延長できる上限（タイムラインフレーム）。イン点を 0 まで
    /// 使い切る延長で、round(e × 速度) ≤ イン点 を満たす最大の e。
    /// 丸めの関係で最大1フレーム保守的になることがあるが、イン点が
    /// 負になることは決してない。
    /// </summary>
    private static long MaxHeadExtensionFrames(Clip clip)
        => (long)Math.Floor(clip.InPointFrames / clip.Speed);

    /// <summary>
    /// 末尾側へ延長できる上限（タイムラインフレーム）。素材の総長
    /// （SourceLengthFrames）まで使い切る延長。総長が不明（null）なら無制限。
    /// 既に総長へ達している・超えている場合は 0。
    /// </summary>
    private static long MaxTailExtensionFrames(Clip clip)
    {
        if (clip.SourceLengthFrames is not { } sourceLength)
            return long.MaxValue;
        var max = (long)Math.Floor((sourceLength - clip.InPointFrames) / clip.Speed - clip.DurationFrames);
        return Math.Max(0, max);
    }

    /// <summary>
    /// 先頭ドラッグの結果を計算する（クリップは変更しない）。
    /// 要求位置は次の範囲へ丸める：0以上、終了フレーム−1以下（最小長
    /// 1フレーム）。延長は、順再生ではイン点が 0 になるまで、逆再生では
    /// 素材の総長（使用範囲の末尾）に達するまで。
    /// </summary>
    public static (long StartFrame, long InPointFrames, long DurationFrames) ClampTrimStart(
        Clip clip, long requestedStartFrame)
    {
        var start = Math.Clamp(requestedStartFrame, 0, Math.Max(0, clip.EndFrame - 1));
        var delta = start - clip.StartFrame;
        var inPoint = clip.InPointFrames;
        if (delta > 0)
        {
            // 縮小：順再生は削った分だけイン点が進む。逆再生は先頭が素材の
            // 末尾側のため、イン点は動かない（TrimClipStart と同じ）。
            if (!clip.IsReversed)
                inPoint = clip.InPointFrames + RoundSourceFrames(delta * clip.Speed);
        }
        else if (delta < 0)
        {
            // 延長：順再生は素材の手前を取り戻す（イン点が戻る）。
            // 逆再生は先頭が素材の末尾側のため、使用範囲が末尾方向へ伸びる。
            var extension = -delta;
            if (clip.IsReversed)
            {
                var max = MaxTailExtensionFrames(clip);
                if (extension > max)
                {
                    extension = max;
                    start = clip.StartFrame - extension;
                }
            }
            else
            {
                var max = MaxHeadExtensionFrames(clip);
                if (extension > max)
                {
                    extension = max;
                    start = clip.StartFrame - extension;
                }
                inPoint = clip.InPointFrames - RoundSourceFrames(extension * clip.Speed);
            }
        }
        return (start, inPoint, clip.EndFrame - start);
    }

    /// <summary>
    /// 末尾ドラッグの結果を計算する（クリップは変更しない）。
    /// 要求位置は開始フレーム＋1以上（最小長1フレーム）へ丸める。
    /// 延長は、順再生では素材の総長に達するまで、逆再生ではイン点が
    /// 0 になるまで（逆再生の末尾は素材の先頭側を再生しているため）。
    /// </summary>
    public static (long EndFrame, long InPointFrames, long DurationFrames) ClampTrimEnd(
        Clip clip, long requestedEndFrame)
    {
        var end = Math.Max(requestedEndFrame, clip.StartFrame + 1);
        var delta = end - clip.EndFrame;
        var inPoint = clip.InPointFrames;
        if (delta < 0)
        {
            // 縮小：逆再生は末尾が素材の先頭側のため、削った分だけイン点が
            // 進む。順再生はイン点は動かない（TrimClipEnd と同じ）。
            if (clip.IsReversed)
                inPoint = clip.InPointFrames + RoundSourceFrames(-delta * clip.Speed);
        }
        else if (delta > 0)
        {
            // 延長：順再生は使用範囲が末尾方向へ伸びる。逆再生は素材の
            // 先頭側を取り戻す（イン点が戻る）。
            var extension = delta;
            if (clip.IsReversed)
            {
                var max = MaxHeadExtensionFrames(clip);
                if (extension > max)
                    extension = max;
                inPoint = clip.InPointFrames - RoundSourceFrames(extension * clip.Speed);
            }
            else
            {
                var max = MaxTailExtensionFrames(clip);
                if (extension > max)
                    extension = max;
            }
            end = clip.EndFrame + extension;
        }
        return (end, inPoint, end - clip.StartFrame);
    }

    /// <summary>先頭ドラッグを適用する。要求位置は ClampTrimStart の規則で丸めるため、範囲外でも例外は投げない。</summary>
    public static void ApplyTrimStart(Clip clip, long requestedStartFrame)
    {
        var (start, inPoint, duration) = ClampTrimStart(clip, requestedStartFrame);
        clip.InPointFrames = inPoint;
        clip.DurationFrames = duration;
        clip.StartFrame = start;
    }

    /// <summary>末尾ドラッグを適用する。要求位置は ClampTrimEnd の規則で丸めるため、範囲外でも例外は投げない。</summary>
    public static void ApplyTrimEnd(Clip clip, long requestedEndFrame)
    {
        var (_, inPoint, duration) = ClampTrimEnd(clip, requestedEndFrame);
        clip.InPointFrames = inPoint;
        clip.DurationFrames = duration;
    }
}
