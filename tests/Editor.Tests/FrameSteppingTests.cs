// トランスポート追加（先頭へ／末尾へ／コマ送り／コマ戻し）の計算テスト。
// フレーム移動の計算は Editor.Core の FrameStepping に分離し、
// fps からのフレーム長・両端クランプ・末尾の扱いを担保する。
// ViewModel 側（MainViewModel.StepFrame）はこの結果を PlayheadFrame に
// 流し込むだけで、WPF のためここでは直接テストしない（既存テストの方針）。
// 秒→フレーム移行：位置は整数フレーム（30fps・長さ10秒＝300フレーム）で表す。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class FrameSteppingTests
{
    private const long DurationFrames = 300; // 10秒 @30fps

    [Fact]
    public void FrameDuration_IsOneOverFrameRate()
    {
        Assert.Equal(1.0 / 30, FrameStepping.FrameDurationSeconds(30), precision: 12);
        Assert.Equal(1.0 / 60, FrameStepping.FrameDurationSeconds(60), precision: 12);
        Assert.Equal(1.0 / 24, FrameStepping.FrameDurationSeconds(24), precision: 12);
    }

    [Fact]
    public void FrameDuration_InvalidRate_FallsBackTo30()
    {
        Assert.Equal(1.0 / 30, FrameStepping.FrameDurationSeconds(0), precision: 12);
        Assert.Equal(1.0 / 30, FrameStepping.FrameDurationSeconds(-24), precision: 12);
    }

    [Fact]
    public void StepForward_FromStart_MovesOneFrame()
    {
        var f = FrameStepping.StepByFrames(0, 1, DurationFrames);

        Assert.Equal(1, f);
    }

    [Fact]
    public void StepBackward_FromStart_ClampsToZero()
    {
        var f = FrameStepping.StepByFrames(0, -1, DurationFrames);

        Assert.Equal(0, f);
    }

    [Fact]
    public void StepForward_AtEnd_StaysAtEnd()
    {
        var f = FrameStepping.StepByFrames(DurationFrames, 1, DurationFrames);

        Assert.Equal(DurationFrames, f);
    }

    [Fact]
    public void StepForward_NearEnd_ClampsToDurationExactly()
    {
        // 末尾の1フレーム前から2フレーム進もうとしても、末尾ちょうどにクランプされる。
        var f = FrameStepping.StepByFrames(DurationFrames - 1, 2, DurationFrames);

        Assert.Equal(DurationFrames, f);
    }

    [Fact]
    public void StepBackward_FromEnd_MovesOneFrameBack()
    {
        var f = FrameStepping.StepByFrames(DurationFrames, -1, DurationFrames);

        Assert.Equal(DurationFrames - 1, f);
    }

    [Fact]
    public void StepBackward_FromEnd_LandsOnPreviousFrame()
    {
        // 末尾（301フレーム＝10.0333秒 @30fps）からのコマ戻しは
        // 直前のフレーム境界（300フレーム＝10.0秒）に止まる。
        var f = FrameStepping.StepByFrames(301, -1, 301);

        Assert.Equal(300, f);
    }

    [Fact]
    public void Step_FromFramePosition_MovesExactlyOneFrame()
    {
        // フレームベースでは位置は常に対象フレームそのもの（旧：1.03秒≒30.9フレーム→
        // 最も近いフレーム31）なので、そこから数えて1フレーム動く。
        Assert.Equal(32, FrameStepping.StepByFrames(31, 1, DurationFrames));
        Assert.Equal(30, FrameStepping.StepByFrames(31, -1, DurationFrames));
    }

    [Fact]
    public void Step_MultipleFrames_MovesAllAtOnce()
    {
        var f = FrameStepping.StepByFrames(0, 5, DurationFrames);

        Assert.Equal(5, f);
    }

    [Fact]
    public void Step_Repeated_DoesNotDrift()
    {
        // 30回押したらちょうど30フレーム（1秒）。整数フレームなので誤差は溜まらない。
        var f = 0L;
        for (var i = 0; i < 30; i++)
            f = FrameStepping.StepByFrames(f, 1, DurationFrames);

        Assert.Equal(30, f);
    }

    [Fact]
    public void Step_ZeroDuration_AlwaysZero()
    {
        Assert.Equal(0, FrameStepping.StepByFrames(0, 1, 0));
        Assert.Equal(0, FrameStepping.StepByFrames(0, -1, 0));
    }

    [Fact]
    public void Step_At24FpsDuration_MovesOneFrame()
    {
        // 24fps・10秒なら長さは240フレーム。1フレーム移動はフレーム数で1。
        var f = FrameStepping.StepByFrames(0, 1, 240);

        Assert.Equal(1, f);
    }
}
