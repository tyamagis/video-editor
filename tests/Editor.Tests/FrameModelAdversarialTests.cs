// フレームベース位置モデルの敵対的テスト。
// 「合格するためのテスト」ではなく、不具合を洗い出すためのテスト群：
// 境界値・オフバイワン・移行の丸め・fps 不一致・拍の累積誤差・書き出し範囲・
// 往復と不変条件・過去の不具合の回帰を、正確なフレーム番号で assert する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>フレームモデル（v2）の境界・不変条件・移行を攻めるテスト。</summary>
public sealed class FrameModelAdversarialTests
{
    private static EditorProject Project(int fps = 30)
        => new() { Name = "敵対", FrameRate = fps };

    private static Clip VideoClip(long start, long duration, long inPoint = 0)
        => new()
        {
            Name = "c",
            Kind = ClipKind.Video,
            SourcePath = "a.mp4",
            StartFrame = start,
            DurationFrames = duration,
            InPointFrames = inPoint
        };

    // ---- 1. 境界値とオフバイワン：IsActiveAt は [Start, End) ----

    [Fact]
    public void IsActiveAt_HalfOpenInterval_ExactBoundaries()
    {
        var clip = VideoClip(30, 60); // [30, 90)
        Assert.False(clip.IsActiveAt(29L));
        Assert.True(clip.IsActiveAt(30L));
        Assert.True(clip.IsActiveAt(89L));
        Assert.False(clip.IsActiveAt(90L)); // 終端フレームはこのクリップに属さない
        Assert.False(clip.IsActiveAt(91L));
    }

    [Fact]
    public void IsActiveAt_ZeroLengthClip_NeverActive()
    {
        var clip = VideoClip(50, 0);
        Assert.False(clip.IsActiveAt(49L));
        Assert.False(clip.IsActiveAt(50L));
        Assert.False(clip.IsActiveAt(51L));
    }

    [Fact]
    public void IsActiveAt_FrameZero()
    {
        var clip = VideoClip(0, 30);
        Assert.True(clip.IsActiveAt(0L));
        Assert.False(clip.IsActiveAt(-1L));
    }

    [Fact]
    public void NegativePositions_ClampToZero()
    {
        var clip = VideoClip(-10, 30);
        Assert.Equal(0, clip.StartFrame);
        clip.DurationFrames = -5;
        Assert.Equal(0, clip.DurationFrames);
        clip.InPointFrames = -1;
        Assert.Equal(0, clip.InPointFrames);
    }

    [Fact]
    public void AdjacentClips_NoGapNoOverlap_AtSharedFrame()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        var a = VideoClip(0, 60);
        var b = VideoClip(60, 60);
        track.Clips.Add(a);
        track.Clips.Add(b);

        var at59 = TimelineEvaluator.EvaluateProject(project, 59);
        Assert.Single(at59);
        Assert.Same(a, at59[0].Clip);
        var at60 = TimelineEvaluator.EvaluateProject(project, 60);
        Assert.Single(at60);
        Assert.Same(b, at60[0].Clip); // 境界フレームは後ろのクリップだけが描く
    }

    [Fact]
    public void TransitionDuration_RequiresExactAdjacency()
    {
        var prev = VideoClip(0, 60);
        var next = VideoClip(60, 60);
        next.TransitionKind = TransitionKind.Dissolve;
        next.TransitionDurationFrames = 30;
        Assert.Equal(30, TimelineEvaluator.GetEffectiveTransitionDuration(prev, next));

        next.StartFrame = 61; // 1フレームの隙間
        Assert.Equal(0, TimelineEvaluator.GetEffectiveTransitionDuration(prev, next));
        next.StartFrame = 59; // 1フレームの重なり
        Assert.Equal(0, TimelineEvaluator.GetEffectiveTransitionDuration(prev, next));
    }

    [Fact]
    public void EvaluateProject_AtExactProjectEnd_ReturnsNothing()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(VideoClip(0, 300));
        Assert.Equal(300, project.DurationFrames);
        Assert.Single(TimelineEvaluator.EvaluateProject(project, 299));
        Assert.Empty(TimelineEvaluator.EvaluateProject(project, 300)); // 末尾ちょうどは背景
        Assert.Empty(TimelineEvaluator.EvaluateProject(project, 301));
    }

    [Fact]
    public void EmptyProject_DurationIsZero_AndNothingEvaluates()
    {
        var project = Project();
        Assert.Equal(0, project.DurationFrames);
        Assert.Empty(TimelineEvaluator.EvaluateProject(project, 0));
    }

    // ---- 2. 分割：境界ちょうど・長さの和・素材範囲の連続性 ----

    [Fact]
    public void Split_AtExactClipEdges_ReturnsNull()
    {
        var track = new Track { Kind = TrackKind.Video };
        var clip = VideoClip(30, 60);
        track.Clips.Add(clip);
        Assert.Null(TimelineEditor.SplitClip(track, clip, 30)); // 先頭ちょうど
        Assert.Null(TimelineEditor.SplitClip(track, clip, 90)); // 末尾ちょうど
        Assert.Null(TimelineEditor.SplitClip(track, clip, 29));
        Assert.Null(TimelineEditor.SplitClip(track, clip, 91));
        Assert.Equal(60, clip.DurationFrames); // 壊れていない
        Assert.Single(track.Clips);
    }

    [Fact]
    public void Split_HalvesSumExactly_AndSourceRangesAreContiguous()
    {
        var track = new Track { Kind = TrackKind.Video };
        var clip = VideoClip(30, 60, inPoint: 10);
        track.Clips.Add(clip);
        var second = TimelineEditor.SplitClip(track, clip, 55);
        Assert.NotNull(second);
        Assert.Equal(25, clip.DurationFrames);
        Assert.Equal(35, second!.DurationFrames);
        Assert.Equal(60, clip.DurationFrames + second.DurationFrames); // 和は正確に一致
        Assert.Equal(55, second.StartFrame);
        Assert.Equal(clip.EndFrame, second.StartFrame); // 隙間・重なりなし
        // 順再生・等速：素材範囲は [10,35) と [35,70) で連続する。
        Assert.Equal(10, clip.InPointFrames);
        Assert.Equal(35, second.InPointFrames);
    }

    [Fact]
    public void Split_WithSpeed_SourceBoundaryWithinOneFrame()
    {
        var track = new Track { Kind = TrackKind.Video };
        var clip = VideoClip(0, 61, inPoint: 7);
        clip.Speed = 2.0;
        track.Clips.Add(clip);
        var second = TimelineEditor.SplitClip(track, clip, 30);
        Assert.NotNull(second);
        Assert.Equal(61, clip.DurationFrames + second!.DurationFrames);
        // 理想の素材境界は 7 + 30×2 = 67。整数フレームのため正確に一致するはず。
        Assert.Equal(67, second.InPointFrames);
    }

    [Fact]
    public void Split_Reversed_SourceRangesSwapExactly()
    {
        var track = new Track { Kind = TrackKind.Video };
        var clip = VideoClip(0, 60, inPoint: 100);
        clip.IsReversed = true;
        track.Clips.Add(clip);
        var second = TimelineEditor.SplitClip(track, clip, 20);
        Assert.NotNull(second);
        // 逆再生：後半（タイムライン 20〜60）は素材の手前 [100, 140)、
        // 前半（0〜20）は素材の後ろ [140, 160)。
        Assert.Equal(100, second!.InPointFrames);
        Assert.Equal(40, second.DurationFrames);
        Assert.Equal(140, clip.InPointFrames);
        Assert.Equal(20, clip.DurationFrames);
    }

    // ---- 3. 速度変更の量子化（フレームモデルの本質） ----

    [Fact]
    public void ChangeSpeed_RoundTrip_DriftAtMostOneFrame()
    {
        var clip = VideoClip(0, 61); // 割り切れない長さ
        TimelineEditor.ChangeSpeed(clip, 2.0);
        Assert.Equal(31, clip.DurationFrames); // 61/2 = 30.5 → 31（AwayFromZero）
        TimelineEditor.ChangeSpeed(clip, 1.0);
        // 往復で最大1フレームの量子化ドリフトまでを許容する（それ以上はバグ）。
        Assert.True(Math.Abs(clip.DurationFrames - 61) <= 1,
            $"往復後の長さ {clip.DurationFrames} が 61 から1フレーム以上ずれた");
    }

    [Fact]
    public void ChangeSpeed_DivisibleCase_IsExact()
    {
        var clip = VideoClip(0, 60);
        TimelineEditor.ChangeSpeed(clip, 2.0);
        Assert.Equal(30, clip.DurationFrames);
        TimelineEditor.ChangeSpeed(clip, 1.0);
        Assert.Equal(60, clip.DurationFrames);
    }

    // ---- 4. fps 不一致：24fps 素材を 30fps プロジェクトへ ----

    [Fact]
    public void SourceMapping_24FpsSourceIn30FpsProject_NeverSkipsOrReverses()
    {
        // 素材は 24fps とする。プロジェクトフレーム f の素材時刻は f/30 秒。
        // 素材フレーム番号 floor(素材時刻×24) は、単調非減少で、増分は 0 か 1
        // （素材フレームを飛ばさない・逆行しない）でなければならない。
        var clip = VideoClip(0, 300);
        var previous = -1;
        for (var f = 0L; f < 300; f++)
        {
            var sourceTime = clip.GetSourceTimeSeconds(f, 30);
            var sourceFrame = (int)Math.Floor(sourceTime * 24);
            Assert.True(sourceFrame >= previous, $"フレーム {f} で素材フレームが逆行した");
            Assert.True(sourceFrame - previous <= 1, $"フレーム {f} で素材フレームを飛ばした");
            previous = sourceFrame;
        }
    }

    [Fact]
    public void SourceMapping_EndpointsAreExact()
    {
        var clip = VideoClip(30, 60, inPoint: 90); // 30fps プロジェクト
        Assert.Equal(3.0, clip.GetSourceTimeSeconds(30, 30), 12); // 先頭 = イン点 90/30
        Assert.Equal(5.0, clip.GetSourceTimeSeconds(90, 30), 12); // 末尾 = (90+60)/30
        var reversed = VideoClip(30, 60, inPoint: 90);
        reversed.IsReversed = true;
        Assert.Equal(5.0, reversed.GetSourceTimeSeconds(30, 30), 12); // 逆再生の先頭は素材末尾
        Assert.Equal(3.0, reversed.GetSourceTimeSeconds(90, 30), 12);
    }

    [Fact]
    public void SourceMapping_RoundTrip_ThroughTimelineFrame()
    {
        var clip = VideoClip(30, 300, inPoint: 0);
        clip.Speed = 2.0;
        for (var f = 30L; f < 330; f += 7)
        {
            var sourceTime = clip.GetSourceTimeSeconds(f, 30);
            var back = clip.GetTimelineFrame(sourceTime, 30);
            Assert.Equal(f, back); // 往復で正確に戻る
        }
    }

    // ---- 5. 拍の導出：割り切れない BPM で累積誤差が出ない ----

    [Fact]
    public void BeatFrames_NonDivisibleBpm_NoAccumulatedError()
    {
        // fps=30, BPM=128 → 1拍 = 14.0625 フレーム（非整数）。
        var beats = BeatGridFrames.GetBeatFrames(128, 0, 1_000_000, 30);
        Assert.True(beats.Count > 70_000);
        for (var n = 0; n < beats.Count; n++)
        {
            var expected = n * 14.0625; // 乗算で求めた理論値と正確に一致すること
            Assert.True(Math.Abs(beats[n] - expected) < 1e-6,
                $"拍 {n} が理論値 {expected} からずれた: {beats[n]}");
        }
        // 1000拍目ちょうどの理論位置。
        Assert.Equal(14062.5, beats[1000], 9);
    }

    [Fact]
    public void BeatIndex_ConsistentWithBeatFrames()
    {
        Assert.Equal(0, BeatGridFrames.BeatIndexAtFrame(0, 128, 0, 30));
        Assert.Equal(0, BeatGridFrames.BeatIndexAtFrame(14.0, 128, 0, 30));
        Assert.Equal(1, BeatGridFrames.BeatIndexAtFrame(14.0625, 128, 0, 30));
        Assert.Equal(-1, BeatGridFrames.BeatIndexAtFrame(10, 128, 15, 30)); // オフセット前
    }

    // ---- 6. 書き出し範囲の境界 ----

    [Fact]
    public void ExportRange_InEqualsOut_MeansToEnd()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(VideoClip(0, 300));
        project.ExportInFrame = 100;
        project.ExportOutFrame = 100; // In == Out は「末尾まで」
        Assert.Equal(100, project.EffectiveExportInFrame);
        Assert.Equal(300, project.EffectiveExportOutFrame);
    }

    [Fact]
    public void ExportRange_InAfterOut_MeansToEnd()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(VideoClip(0, 300));
        project.ExportInFrame = 200;
        project.ExportOutFrame = 150; // In > Out も「末尾まで」
        Assert.Equal(300, project.EffectiveExportOutFrame);
    }

    [Fact]
    public void ExportRange_OutBeyondProject_ClampsToDuration()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(VideoClip(0, 300));
        project.ExportInFrame = 10;
        project.ExportOutFrame = 999_999;
        Assert.Equal(300, project.EffectiveExportOutFrame);
        project.ExportInFrame = 999_999; // In が長さを超えたら両方とも末尾に丸まる
        Assert.Equal(300, project.EffectiveExportInFrame);
        Assert.Equal(300, project.EffectiveExportOutFrame);
    }

    [Fact]
    public void ExportRange_OutExactlyAtEnd_IsKept()
    {
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(VideoClip(0, 300));
        project.ExportInFrame = 0;
        project.ExportOutFrame = 300;
        Assert.Equal(0, project.EffectiveExportInFrame);
        Assert.Equal(300, project.EffectiveExportOutFrame);
    }

    // ---- 7. 往復と不変条件 ----

    [Fact]
    public void RoundTrip_AllFrameValuesExactlyEqual()
    {
        var project = Project(24);
        project.Bpm = 128;
        project.BeatOffsetFrames = 7;
        project.ExportInFrame = 13;
        project.ExportOutFrame = 999;
        var track = project.AddTrack(TrackKind.Video, "V1");
        var clip = VideoClip(11, 222, inPoint: 33);
        clip.TransitionKind = TransitionKind.Dissolve;
        clip.TransitionDurationFrames = 17;
        clip.AudioFadeInFrames = 9;
        clip.AudioFadeOutFrames = 21;
        var kt = clip.EnsureTrack("Opacity");
        kt.AddKeyframe(new Keyframe(5, 0.25));
        kt.AddKeyframe(new Keyframe(200, 0.75));
        track.Clips.Add(clip);
        project.AddMarker(123, "サビ");

        var json = ProjectStore.Serialize(project);
        var restored = ProjectStore.Deserialize(json);

        var rc = restored.Tracks[0].Clips[0];
        Assert.Equal(11, rc.StartFrame);
        Assert.Equal(222, rc.DurationFrames);
        Assert.Equal(33, rc.InPointFrames);
        Assert.Equal(17, rc.TransitionDurationFrames);
        Assert.Equal(9, rc.AudioFadeInFrames);
        Assert.Equal(21, rc.AudioFadeOutFrames);
        Assert.Equal(7, restored.BeatOffsetFrames);
        Assert.Equal(13, restored.ExportInFrame);
        Assert.Equal(999, restored.ExportOutFrame);
        Assert.Equal(123, restored.Markers[0].Frame);
        var rk = rc.KeyframeTracks[0].Keyframes;
        Assert.Equal(5, rk[0].TimeFrames);
        Assert.Equal(200, rk[1].TimeFrames);
        Assert.Equal(2, restored.Version);
    }

    [Fact]
    public void RandomEditSequence_PreservesInvariants()
    {
        // 決定的シードのランダム編集列。分割・トリミング・移動を繰り返しても
        // 不変条件（開始 ≥ 0、長さ ≥ 0、分割の和の保存）が壊れないことを見る。
        var random = new Random(20261203);
        var project = Project();
        var track = project.AddTrack(TrackKind.Video, "V1");
        var initial = VideoClip(0, 600);
        track.Clips.Add(initial);
        var totalDuration = 600L;

        for (var i = 0; i < 300; i++)
        {
            var clips = track.Clips.Where(c => c.DurationFrames > 1).ToList();
            if (clips.Count == 0)
                break;
            var clip = clips[random.Next(clips.Count)];
            switch (random.Next(3))
            {
                case 0:
                {
                    var at = clip.StartFrame + 1 + random.Next((int)clip.DurationFrames - 1);
                    var before = clip.DurationFrames;
                    var second = TimelineEditor.SplitClip(track, clip, at);
                    Assert.NotNull(second);
                    Assert.Equal(before, clip.DurationFrames + second!.DurationFrames);
                    break;
                }
                case 1:
                {
                    var newEnd = clip.StartFrame + 1 + random.Next((int)clip.DurationFrames);
                    var delta = clip.EndFrame - newEnd;
                    TimelineEditor.TrimClipEnd(clip, newEnd);
                    totalDuration -= delta;
                    break;
                }
                default:
                    TimelineEditor.MoveClip(clip, random.Next(0, 1200));
                    break;
            }
            foreach (var c in track.Clips)
            {
                Assert.True(c.StartFrame >= 0, "開始フレームが負になった");
                Assert.True(c.DurationFrames >= 0, "長さが負になった");
            }
        }
        // 分割は全体の長さを変えず、移動は長さを変えず、末尾トリミングだけが全体を縮める。
        Assert.Equal(totalDuration, track.Clips.Sum(c => c.DurationFrames));
    }

    // ---- 8. コマ送りの境界 ----

    [Fact]
    public void FrameStepping_ClampsExactlyAtBothEnds()
    {
        Assert.Equal(0, FrameStepping.StepByFrames(0, -1, 300));
        Assert.Equal(300, FrameStepping.StepByFrames(300, 1, 300)); // 末尾ちょうどに留まる
        Assert.Equal(300, FrameStepping.StepByFrames(299, 1, 300));
        Assert.Equal(0, FrameStepping.StepByFrames(0, 0, 0)); // 空プロジェクト
        var frame = 0L;
        for (var i = 0; i < 1000; i++)
            frame = FrameStepping.StepByFrames(frame, 1, 300);
        Assert.Equal(300, frame); // 繰り返しても末尾を超えない・ずれない
    }
}
