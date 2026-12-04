// クリップ両端ドラッグ（ClipTrimming）の検証。
// 従来の TrimClipStart / TrimClipEnd は縮小のみで延長は例外だった。
// 延長は「順再生の先頭＝イン点を戻す」「順再生の末尾＝素材の総長まで」
// 「逆再生では先頭と末尾の役割が入れ替わる」という規則で丸める。
// 縮小方向は従来の TrimClip* と結果が一致することも合わせて固定する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class ClipTrimmingTests
{
    private static Clip MediaClip(
        long start = 100, long duration = 100, long inPoint = 0,
        double speed = 1.0, bool reversed = false, long? sourceLength = null)
        => new()
        {
            Kind = ClipKind.Video,
            StartFrame = start,
            DurationFrames = duration,
            InPointFrames = inPoint,
            Speed = speed,
            IsReversed = reversed,
            SourceLengthFrames = sourceLength
        };

    // ---- 端の当たり判定 ----

    [Fact]
    public void EdgeAt_HitsBothEdgesWithinGrabWidth()
    {
        // 矩形 [100, 300]、掴み幅 6px。
        Assert.Equal(ClipEdge.Start, ClipTrimming.EdgeAt(100, 100, 200));
        Assert.Equal(ClipEdge.Start, ClipTrimming.EdgeAt(106, 100, 200)); // ちょうど 6px は当たる。
        Assert.Equal(ClipEdge.End, ClipTrimming.EdgeAt(300, 100, 200));
        Assert.Equal(ClipEdge.End, ClipTrimming.EdgeAt(294, 100, 200));
    }

    [Fact]
    public void EdgeAt_MissesMiddleAndOutside()
    {
        Assert.Equal(ClipEdge.None, ClipTrimming.EdgeAt(107, 100, 200));
        Assert.Equal(ClipEdge.None, ClipTrimming.EdgeAt(200, 100, 200));
        Assert.Equal(ClipEdge.None, ClipTrimming.EdgeAt(293, 100, 200));
        Assert.Equal(ClipEdge.None, ClipTrimming.EdgeAt(400, 100, 200));
    }

    [Fact]
    public void EdgeAt_NarrowClip_OnlyRightEdgeGrabs()
    {
        // 幅 10px（掴み幅の2倍以下）では左端は掴めず、右端が優先される
        // （従来の TimelineControl の当たり判定と同じ規則）。
        Assert.Equal(ClipEdge.None, ClipTrimming.EdgeAt(102, 100, 10));
        Assert.Equal(ClipEdge.End, ClipTrimming.EdgeAt(105, 100, 10));
        Assert.Equal(ClipEdge.End, ClipTrimming.EdgeAt(110, 100, 10));
    }

    // ---- 末尾ドラッグ：順再生 ----

    [Fact]
    public void TrimEnd_ForwardShrink_KeepsInPoint()
    {
        var clip = MediaClip(inPoint: 50);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 150);
        Assert.Equal(150, end);
        Assert.Equal(50, inPoint);
        Assert.Equal(50, duration);
    }

    [Fact]
    public void TrimEnd_ForwardExtend_WithoutSourceLength_IsFree()
    {
        var clip = MediaClip(inPoint: 50);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 500);
        Assert.Equal(500, end);
        Assert.Equal(50, inPoint);
        Assert.Equal(400, duration);
    }

    [Fact]
    public void TrimEnd_ForwardExtend_StopsAtSourceLength()
    {
        // 使用範囲 [100, 200]、素材総長 1000 → 長さは最大 900。
        var clip = MediaClip(inPoint: 100, sourceLength: 1000);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 2100);
        Assert.Equal(900, duration);
        Assert.Equal(1000, end);
        Assert.Equal(100, inPoint);
        // 使用範囲の末尾がちょうど素材の総長に一致する。
        Assert.Equal(1000, inPoint + duration);
    }

    [Fact]
    public void TrimEnd_ForwardExtend_SpeedScalesSourceConsumption()
    {
        // 2倍速ではタイムライン 1 フレームで素材を 2 フレーム使う。
        // 使用範囲 [100, 300]（長さ100×速度2）、総長 1000 → 長さ最大 450。
        var clip = MediaClip(inPoint: 100, speed: 2.0, sourceLength: 1000);
        var (_, _, duration) = ClipTrimming.ClampTrimEnd(clip, 100000);
        Assert.Equal(450, duration);
        Assert.Equal(1000, 100 + duration * 2);
    }

    [Fact]
    public void TrimEnd_ForwardExtend_AlreadyAtSourceEnd_DoesNotExtend()
    {
        // 使用範囲の末尾が既に素材の総長（900 + 100 = 1000）。
        var clip = MediaClip(inPoint: 900, sourceLength: 1000);
        var (end, _, duration) = ClipTrimming.ClampTrimEnd(clip, 250);
        Assert.Equal(200, end);
        Assert.Equal(100, duration);
    }

    [Fact]
    public void TrimEnd_MinDurationIsOneFrame()
    {
        var clip = MediaClip(inPoint: 50);
        var (end, _, duration) = ClipTrimming.ClampTrimEnd(clip, 100); // 開始ちょうど
        Assert.Equal(101, end);
        Assert.Equal(1, duration);
        var (end2, _, duration2) = ClipTrimming.ClampTrimEnd(clip, -500); // 開始より前
        Assert.Equal(101, end2);
        Assert.Equal(1, duration2);
    }

    // ---- 末尾ドラッグ：逆再生 ----

    [Fact]
    public void TrimEnd_ReversedShrink_MovesInPoint()
    {
        // 逆再生の末尾は素材の先頭側。50 フレーム削るとイン点が 50 進む
        // （従来の TrimClipEnd と同じ）。
        var clip = MediaClip(inPoint: 300, reversed: true);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 150);
        Assert.Equal(150, end);
        Assert.Equal(350, inPoint);
        Assert.Equal(50, duration);
    }

    [Fact]
    public void TrimEnd_ReversedExtend_ConsumesInPoint()
    {
        // 逆再生の末尾を伸ばすと、素材の先頭側を取り戻す（イン点が戻る）。
        var clip = MediaClip(inPoint: 300, reversed: true);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 250);
        Assert.Equal(250, end);
        Assert.Equal(250, inPoint);
        Assert.Equal(150, duration);
    }

    [Fact]
    public void TrimEnd_ReversedExtend_StopsAtInPointZero()
    {
        var clip = MediaClip(inPoint: 300, reversed: true);
        var (end, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 100000);
        Assert.Equal(0, inPoint);
        Assert.Equal(400, duration);
        Assert.Equal(500, end);
    }

    [Fact]
    public void TrimEnd_ReversedExtend_Speed2_NeverMakesInPointNegative()
    {
        // イン点 301・2倍速：延長上限は floor(301/2) = 150 フレーム。
        var clip = MediaClip(inPoint: 301, speed: 2.0, reversed: true);
        var (_, inPoint, duration) = ClipTrimming.ClampTrimEnd(clip, 100000);
        Assert.Equal(150 + 100, duration);
        Assert.Equal(1, inPoint); // 301 − round(150×2) = 1。負にはならない。
    }

    // ---- 先頭ドラッグ：順再生 ----

    [Fact]
    public void TrimStart_ForwardShrink_MovesInPoint()
    {
        var clip = MediaClip(inPoint: 50);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 130);
        Assert.Equal(130, start);
        Assert.Equal(80, inPoint);
        Assert.Equal(70, duration);
    }

    [Fact]
    public void TrimStart_ForwardShrink_MinDurationAndInPoint()
    {
        var clip = MediaClip(inPoint: 50);
        // 終了−1 まで削れる（最小長1）。それ以上は丸める。
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 500);
        Assert.Equal(199, start);
        Assert.Equal(149, inPoint);
        Assert.Equal(1, duration);
    }

    [Fact]
    public void TrimStart_ForwardExtend_RestoresInPoint()
    {
        var clip = MediaClip(start: 500, inPoint: 100);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 450);
        Assert.Equal(450, start);
        Assert.Equal(50, inPoint);
        Assert.Equal(150, duration);
    }

    [Fact]
    public void TrimStart_ForwardExtend_StopsAtInPointZero()
    {
        var clip = MediaClip(start: 500, inPoint: 100);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 0);
        Assert.Equal(400, start);
        Assert.Equal(0, inPoint);
        Assert.Equal(200, duration);
    }

    [Fact]
    public void TrimStart_ForwardExtend_NeverGoesBeforeZero()
    {
        var clip = MediaClip(start: 100, inPoint: 1000);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, -50);
        Assert.Equal(0, start);
        Assert.Equal(900, inPoint);
        Assert.Equal(200, duration);
    }

    [Fact]
    public void TrimStart_ForwardExtend_Speed2_ConsumesDoubleInPoint()
    {
        // 2倍速：先頭を 50 フレーム戻すとイン点は 100 戻る。それが上限。
        var clip = MediaClip(start: 500, inPoint: 100, speed: 2.0);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 400);
        Assert.Equal(450, start);
        Assert.Equal(0, inPoint);
        Assert.Equal(150, duration);
    }

    // ---- 先頭ドラッグ：逆再生 ----

    [Fact]
    public void TrimStart_ReversedShrink_KeepsInPoint()
    {
        // 逆再生の先頭は素材の末尾側。削ってもイン点は動かない
        // （従来の TrimClipStart と同じ）。
        var clip = MediaClip(inPoint: 300, reversed: true);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 130);
        Assert.Equal(130, start);
        Assert.Equal(300, inPoint);
        Assert.Equal(70, duration);
    }

    [Fact]
    public void TrimStart_ReversedExtend_GrowsSourceTail()
    {
        // 逆再生の先頭を伸ばすと使用範囲が素材の末尾方向へ伸びる。
        // イン点は動かない。使用範囲 [100, 200]、総長 1000 → 延長最大 800。
        var clip = MediaClip(start: 500, inPoint: 100, reversed: true, sourceLength: 1000);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 0);
        Assert.Equal(0, start);
        Assert.Equal(100, inPoint);
        Assert.Equal(600, duration);
    }

    [Fact]
    public void TrimStart_ReversedExtend_StopsAtSourceLength()
    {
        var clip = MediaClip(start: 1000, inPoint: 100, reversed: true, sourceLength: 1000);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 0);
        Assert.Equal(200, start);
        Assert.Equal(100, inPoint);
        Assert.Equal(900, duration);
        // 使用範囲の末尾がちょうど素材の総長に一致する。
        Assert.Equal(1000, inPoint + duration);
    }

    [Fact]
    public void TrimStart_ReversedExtend_WithoutSourceLength_IsFree()
    {
        var clip = MediaClip(start: 500, inPoint: 100, reversed: true);
        var (start, inPoint, duration) = ClipTrimming.ClampTrimStart(clip, 0);
        Assert.Equal(0, start);
        Assert.Equal(100, inPoint);
        Assert.Equal(600, duration);
    }

    // ---- 適用（Apply）と純粋性 ----

    [Fact]
    public void Clamp_DoesNotMutateClip()
    {
        var clip = MediaClip(inPoint: 100, sourceLength: 1000);
        _ = ClipTrimming.ClampTrimStart(clip, 0);
        _ = ClipTrimming.ClampTrimEnd(clip, 100000);
        Assert.Equal(100, clip.StartFrame);
        Assert.Equal(100, clip.DurationFrames);
        Assert.Equal(100, clip.InPointFrames);
    }

    [Fact]
    public void Apply_RoundTripsExactlyAtSpeed1()
    {
        var clip = MediaClip(start: 500, inPoint: 100);
        ClipTrimming.ApplyTrimStart(clip, 450);
        Assert.Equal(450, clip.StartFrame);
        Assert.Equal(50, clip.InPointFrames);
        Assert.Equal(150, clip.DurationFrames);
        ClipTrimming.ApplyTrimStart(clip, 500);
        Assert.Equal(500, clip.StartFrame);
        Assert.Equal(100, clip.InPointFrames);
        Assert.Equal(100, clip.DurationFrames);

        ClipTrimming.ApplyTrimEnd(clip, 700);
        Assert.Equal(200, clip.DurationFrames);
        Assert.Equal(100, clip.InPointFrames);
        ClipTrimming.ApplyTrimEnd(clip, 600);
        Assert.Equal(100, clip.DurationFrames);
    }

    [Fact]
    public void NewClip_HasNoSourceLengthConstraint()
    {
        Assert.Null(new Clip().SourceLengthFrames);
    }
}
