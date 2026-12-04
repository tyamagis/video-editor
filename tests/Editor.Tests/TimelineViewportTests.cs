// タイムライン表示範囲（ズーム・横スクロール・再生ヘッド追従）の純粋計算の検証。
// 実機確認の指摘「ズーム最小でも曲全体が収まらない」「横スクロールできない」
// 「再生ヘッド追従が欲しい」への対策の中核を、境界値で攻める。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class TimelineViewportTests
{
    // 5分42秒・30fps の曲（実機確認で使われた曲と同じ長さ）。
    private const long SongFrames = 10260;

    // ---- ズームのクランプ ----

    [Fact]
    public void ClampPixelsPerFrame_KeepsRange()
    {
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(0.001));
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(0));
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(100));
        Assert.Equal(3.0, TimelineViewport.ClampPixelsPerFrame(3.0));
        Assert.Equal(0.02, TimelineViewport.ClampPixelsPerFrame(0.02));
        Assert.Equal(16.0, TimelineViewport.ClampPixelsPerFrame(16.0));
    }

    [Fact]
    public void ClampPixelsPerFrame_NonFinite_ReturnsDefault()
    {
        Assert.Equal(TimelineViewport.DefaultPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(double.NaN));
        Assert.Equal(TimelineViewport.DefaultPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(double.PositiveInfinity));
        Assert.Equal(TimelineViewport.DefaultPixelsPerFrame, TimelineViewport.ClampPixelsPerFrame(double.NegativeInfinity));
    }

    [Fact]
    public void MinZoom_FitsTheWholeSongOnScreen()
    {
        // 下限ズームでは、5分42秒の曲全体が一般的な画面幅に収まらなければならない。
        Assert.True(TimelineViewport.MinPixelsPerFrame * SongFrames <= 1500,
            $"下限ズームでも曲全体が 1500px に収まりません：{TimelineViewport.MinPixelsPerFrame * SongFrames}px");
    }

    // ---- スライダー（対数スケール）の変換 ----

    [Fact]
    public void SliderConversion_EndpointsAreExactRangeEnds()
    {
        Assert.Equal(TimelineViewport.MinPixelsPerFrame,
            TimelineViewport.PixelsPerFrameFromSliderValue(0), 1e-12);
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame,
            TimelineViewport.PixelsPerFrameFromSliderValue(1), 1e-9);
        Assert.Equal(0.0, TimelineViewport.SliderValueFromPixelsPerFrame(TimelineViewport.MinPixelsPerFrame), 1e-12);
        Assert.Equal(1.0, TimelineViewport.SliderValueFromPixelsPerFrame(TimelineViewport.MaxPixelsPerFrame), 1e-12);
    }

    [Theory]
    [InlineData(0.02)]
    [InlineData(0.05)]
    [InlineData(0.1462)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(3.0)]
    [InlineData(8.0)]
    [InlineData(16.0)]
    public void SliderConversion_RoundTrips(double pixelsPerFrame)
    {
        var roundTripped = TimelineViewport.PixelsPerFrameFromSliderValue(
            TimelineViewport.SliderValueFromPixelsPerFrame(pixelsPerFrame));
        Assert.True(Math.Abs(roundTripped - pixelsPerFrame) / pixelsPerFrame < 1e-9,
            $"{pixelsPerFrame} → {roundTripped} に化けました。");
    }

    [Fact]
    public void SliderConversion_IsStrictlyIncreasing()
    {
        var previous = double.NegativeInfinity;
        for (var i = 0; i <= 20; i++)
        {
            var value = TimelineViewport.PixelsPerFrameFromSliderValue(i / 20.0);
            Assert.True(value > previous, $"スライダー位置 {i / 20.0} でズームが増えていません。");
            previous = value;
        }
    }

    [Fact]
    public void SliderConversion_OutOfRangeInputIsClamped()
    {
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.PixelsPerFrameFromSliderValue(-1), 1e-12);
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame, TimelineViewport.PixelsPerFrameFromSliderValue(2), 1e-9);
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.PixelsPerFrameFromSliderValue(double.NaN), 1e-12);
    }

    // ---- 全体表示（フィット） ----

    [Fact]
    public void Fit_SongFitsExactlyIntoViewport()
    {
        var fit = TimelineViewport.FitPixelsPerFrame(SongFrames, 1500);
        Assert.Equal(1500.0 / SongFrames, fit, 1e-12);
        Assert.True(fit * SongFrames <= 1500 + 1e-6);
    }

    [Fact]
    public void Fit_ShortContentClampsToMaxZoom()
    {
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame, TimelineViewport.FitPixelsPerFrame(10, 1500));
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame, TimelineViewport.FitPixelsPerFrame(0, 1500));
        Assert.Equal(TimelineViewport.MaxPixelsPerFrame, TimelineViewport.FitPixelsPerFrame(-100, 1500));
    }

    [Fact]
    public void Fit_TooNarrowViewportFallsBackToMinZoom()
    {
        // 100px では曲は収まらないが、下限より小さくはしない（これ以上は
        // スクロールで見る領域）。
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.FitPixelsPerFrame(SongFrames, 100));
        Assert.Equal(TimelineViewport.MinPixelsPerFrame, TimelineViewport.FitPixelsPerFrame(SongFrames, 0));
    }

    // ---- 表示フレーム数とスクロール範囲 ----

    [Fact]
    public void VisibleFrames_BasicAndGuards()
    {
        Assert.Equal(500.0, TimelineViewport.VisibleFrames(1500, 3));
        Assert.Equal(0.0, TimelineViewport.VisibleFrames(1500, 0));
        Assert.Equal(0.0, TimelineViewport.VisibleFrames(0, 3));
        Assert.Equal(0.0, TimelineViewport.VisibleFrames(1500, double.NaN));
    }

    [Fact]
    public void MaxScrollOffset_IsContentMinusVisible()
    {
        Assert.Equal(9760.0, TimelineViewport.MaxScrollOffsetFrames(SongFrames, 1500, 3));
        // 内容が表示に収まるときはスクロールできない。
        Assert.Equal(0.0, TimelineViewport.MaxScrollOffsetFrames(400, 1500, 3));
        Assert.Equal(0.0, TimelineViewport.MaxScrollOffsetFrames(0, 1500, 3));
        // 全体表示ズームではちょうど 0（はみ出さない）。
        var fit = TimelineViewport.FitPixelsPerFrame(SongFrames, 1500);
        Assert.Equal(0.0, TimelineViewport.MaxScrollOffsetFrames(SongFrames, 1500, fit), 1e-6);
    }

    [Fact]
    public void ClampScrollOffset_ClampsBothEnds()
    {
        Assert.Equal(0.0, TimelineViewport.ClampScrollOffsetFrames(-10, SongFrames, 1500, 3));
        Assert.Equal(9760.0, TimelineViewport.ClampScrollOffsetFrames(99999, SongFrames, 1500, 3));
        Assert.Equal(100.0, TimelineViewport.ClampScrollOffsetFrames(100, SongFrames, 1500, 3));
        Assert.Equal(0.0, TimelineViewport.ClampScrollOffsetFrames(double.NaN, SongFrames, 1500, 3));
    }

    // ---- 再生ヘッド追従（見えている間は動かさない） ----

    // オフセット 1000、表示 500 フレーム（1500px @ 3px/f）の前提。
    private static double Ensure(long frame)
        => TimelineViewport.EnsureFrameVisible(1000, frame, 1500, 3);

    [Fact]
    public void EnsureVisible_InsideView_DoesNotMove()
    {
        Assert.Equal(1000.0, Ensure(1000)); // 左端ちょうどは見えている。
        Assert.Equal(1000.0, Ensure(1200));
        Assert.Equal(1000.0, Ensure(1499)); // 最後に見えるフレーム。
    }

    [Fact]
    public void EnsureVisible_RightEdge_IsOutsideAndScrollsByOne()
    {
        // 右端ちょうど（オフセット＋表示数）は次の画面の先頭＝見えていない。
        Assert.Equal(1001.0, Ensure(1500));
        Assert.Equal(1501.0, Ensure(2000));
    }

    [Fact]
    public void EnsureVisible_LeftOfView_JumpsToFrame()
    {
        Assert.Equal(500.0, Ensure(500));
        Assert.Equal(0.0, Ensure(0));
    }

    // ---- カーソル位置を固定するズーム ----

    [Fact]
    public void ZoomAtPoint_KeepsFrameUnderCursor()
    {
        // オフセット100・3px/f で X=300 の下はフレーム 200。6px/f にしても
        // フレーム 200 が X=300 に来るオフセットは 200 − 300/6 = 150。
        Assert.Equal(150.0, TimelineViewport.ZoomAtPoint(3, 6, 100, 300), 1e-9);
        // 左端（X=0）ではオフセットは動かない。
        Assert.Equal(100.0, TimelineViewport.ZoomAtPoint(3, 6, 100, 0), 1e-9);
        // ズームアウトで負になる場合は 0 に丸める。
        Assert.Equal(0.0, TimelineViewport.ZoomAtPoint(3, 0.5, 10, 600), 1e-9);
    }

    // ---- ホイールスクロール ----

    [Fact]
    public void WheelScroll_MovesByEighthOfViewPerNotch()
    {
        // 表示 500 フレーム → 1ノッチ 62.5 フレーム。下方向（delta 負）で先へ。
        Assert.Equal(1062.5, TimelineViewport.WheelScrollOffsetFrames(1000, -120, SongFrames, 1500, 3));
        Assert.Equal(937.5, TimelineViewport.WheelScrollOffsetFrames(1000, 120, SongFrames, 1500, 3));
    }

    [Fact]
    public void WheelScroll_ClampsAtBothEnds()
    {
        Assert.Equal(0.0, TimelineViewport.WheelScrollOffsetFrames(30, 120, SongFrames, 1500, 3));
        Assert.Equal(9760.0, TimelineViewport.WheelScrollOffsetFrames(9700, -120 * 100, SongFrames, 1500, 3));
    }
}
