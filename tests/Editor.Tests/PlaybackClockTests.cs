// 再生ヘッドの時計（PlaybackClock）のテスト。
// 実機確認の指摘「しばらく再生→停止→その場所から再生すると、停止したのと
// 違う時間の音声が再生される」の回帰。
// 旧方式（DispatcherTimer の Tick ごとに +1 フレーム）は、Tick が遅れるたびに
// 再生ヘッドが実時間から遅れ、実時間で進む音声とずれる。位置は経過時間だけの
// 関数でなければならない（Tick 回数・タイマー間隔に依存しない）。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>再生ヘッドの時計（PlaybackClock）のテスト。</summary>
public sealed class PlaybackClockTests
{
    [Fact]
    public void FrameAt_ZeroElapsed_StaysAtAnchor()
    {
        Assert.Equal(100, PlaybackClock.FrameAt(100, 0, 30, 9000));
    }

    [Fact]
    public void FrameAt_OneSecond_AdvancesByFrameRate()
    {
        Assert.Equal(130, PlaybackClock.FrameAt(100, 1.0, 30, 9000));
        Assert.Equal(124, PlaybackClock.FrameAt(100, 1.0, 24, 9000));
        // 60fps でも 1 秒で 60 フレーム進む（タイマー間隔が 1/30 固定でも
        // 位置はフレームレートで決まる。Tick 数えでは 30 しか進まない）。
        Assert.Equal(160, PlaybackClock.FrameAt(100, 1.0, 60, 9000));
    }

    [Fact]
    public void FrameAt_TracksElapsedTime_NotTickCount()
    {
        // 不規則な Tick 到着（合計 10 秒・200 回）を模す。Tick 数え方式なら
        // 200 フレーム（6.67 秒）までしか進まず、実時間より 100 フレーム遅れる。
        // 経過時間方式は到着間隔に依らず 10 秒＝300 フレームに一致する。
        var random = new Random(42);
        var weights = Enumerable.Range(0, 200).Select(_ => random.NextDouble() + 0.1).ToArray();
        var total = weights.Sum();
        var elapsed = 0.0;
        var previous = 0L;
        foreach (var w in weights)
        {
            elapsed += w / total * 10.0;
            var frame = PlaybackClock.FrameAt(0, elapsed, 30, 100_000);
            Assert.Equal(FrameTime.ToFrame(elapsed, 30), frame);
            Assert.True(frame >= previous, "再生ヘッドが逆行しています。");
            previous = frame;
        }
        Assert.Equal(300, PlaybackClock.FrameAt(0, 10.0, 30, 100_000));
        Assert.NotEqual(200, PlaybackClock.FrameAt(0, 10.0, 30, 100_000)); // Tick 数えの値。
    }

    [Fact]
    public void FrameAt_RoundingMatchesFrameTime()
    {
        // 半フレームは FrameTime と同じく 0 から遠い方へ（AwayFromZero）。
        Assert.Equal(1, PlaybackClock.FrameAt(0, 1.0 / 60, 30, 9000));
        Assert.Equal(0, PlaybackClock.FrameAt(0, 1.0 / 90, 30, 9000));
    }

    [Fact]
    public void FrameAt_ClampsToDuration()
    {
        Assert.Equal(900, PlaybackClock.FrameAt(890, 1.0, 30, 900));
        Assert.Equal(900, PlaybackClock.FrameAt(0, 3600.0, 30, 900));
    }

    [Fact]
    public void FrameAt_NegativeOrInvalidElapsed_DoesNotAdvance()
    {
        Assert.Equal(100, PlaybackClock.FrameAt(100, -1.0, 30, 9000));
        Assert.Equal(100, PlaybackClock.FrameAt(100, double.NaN, 30, 9000));
        Assert.Equal(100, PlaybackClock.FrameAt(100, double.PositiveInfinity, 30, 9000));
    }

    [Fact]
    public void HasEnded_OnlyAtDuration()
    {
        Assert.False(PlaybackClock.HasEnded(0, 1.0, 30, 900));
        Assert.False(PlaybackClock.HasEnded(899, 0, 30, 900));
        Assert.True(PlaybackClock.HasEnded(890, 1.0, 30, 900));
        Assert.True(PlaybackClock.HasEnded(900, 0, 30, 900)); // 末尾から再生したら即終了。
        Assert.False(PlaybackClock.HasEnded(0, 1.0, 30, 0));  // 長さ 0 は終了扱いにしない。
    }
}
