// プレビュー音声スケジューラのテスト（実機確認の残件2件の回帰）。
// 事象2：再生開始時点でアクティブなクリップしか鳴らさない旧方式では、
//  - 前方クリップの音がクリップ終端を過ぎても鳴り続ける
//  - ギャップから再生を始めると、後方クリップに到達しても鳴り始めない
// という境界不追従が起きた。プレビュー音声はタイムライン評価に従う：
// あるフレームで「鳴るべきクリップとその素材オフセット」は純粋関数で決まり、
// 境界（クリップ開始・終了）で開始・停止が切り替わる。本テストはその
// スケジューリングロジック（Editor.Core）を直接検証する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class PreviewAudioSchedulerTests
{
    private const int Fps = 30;

    private static Clip AudioClip(string id, long start, long duration, long inPoint = 0,
        bool reversed = false, double speed = 1.0, bool muted = false)
        => new()
        {
            Id = id,
            SourcePath = $"{id}.wav",
            StartFrame = start,
            DurationFrames = duration,
            InPointFrames = inPoint,
            IsReversed = reversed,
            Speed = speed,
            IsMuted = muted,
        };

    /// <summary>前方クリップ（0–90）→ ギャップ（90–150）→ 後方クリップ（150–210、イン点30）。</summary>
    private static EditorProject TwoClipProject(bool muteSecond = false, bool muteTrack = false)
    {
        var track = new Track { IsMuted = muteTrack };
        track.Clips.Add(AudioClip("front", 0, 90));
        track.Clips.Add(AudioClip("back", 150, 60, inPoint: 30, muted: muteSecond));
        var project = new EditorProject { FrameRate = Fps };
        project.Tracks.Add(track);
        return project;
    }

    private static bool AllHaveAudio(Clip _) => true;

    [Fact]
    public void CuesAt_InsideFirstClip_StartsAtPlayheadSourceOffset()
    {
        var cues = PreviewAudioScheduler.CuesAt(TwoClipProject(), 45, Fps, AllHaveAudio);
        var cue = Assert.Single(cues);
        Assert.Equal("front", cue.ClipId);
        Assert.Equal(45, cue.StartFrame);
        Assert.Equal(90, cue.EndFrame);
        Assert.Equal(45, cue.DurationFrames);
        Assert.Equal(1.5, cue.SourceSecondsAtStart, precision: 9);
        Assert.Equal(1.5, cue.EnvelopeStartLocalSeconds, precision: 9);
    }

    [Fact]
    public void CuesAt_ClipStart_StartsAtInPoint()
    {
        var cues = PreviewAudioScheduler.CuesAt(TwoClipProject(), 150, Fps, AllHaveAudio);
        var cue = Assert.Single(cues);
        Assert.Equal("back", cue.ClipId);
        // イン点30フレーム = 素材の 1.0 秒から鳴り始める。
        Assert.Equal(1.0, cue.SourceSecondsAtStart, precision: 9);
        Assert.Equal(0.0, cue.EnvelopeStartLocalSeconds, precision: 9);
        Assert.Equal(60, cue.DurationFrames);
    }

    [Fact]
    public void CuesAt_MidSecondClip_OffsetIncludesInPoint()
    {
        var cues = PreviewAudioScheduler.CuesAt(TwoClipProject(), 180, Fps, AllHaveAudio);
        var cue = Assert.Single(cues);
        Assert.Equal("back", cue.ClipId);
        Assert.Equal(2.0, cue.SourceSecondsAtStart, precision: 9);
    }

    [Fact]
    public void CuesAt_InGap_ReturnsNoCues()
    {
        var project = TwoClipProject();
        Assert.Empty(PreviewAudioScheduler.CuesAt(project, 90, Fps, AllHaveAudio));
        Assert.Empty(PreviewAudioScheduler.CuesAt(project, 120, Fps, AllHaveAudio));
        Assert.Empty(PreviewAudioScheduler.CuesAt(project, 149, Fps, AllHaveAudio));
    }

    [Fact]
    public void CuesAt_AfterLastClip_ReturnsNoCues()
    {
        Assert.Empty(PreviewAudioScheduler.CuesAt(TwoClipProject(), 210, Fps, AllHaveAudio));
    }

    [Fact]
    public void CuesAt_MutedClipOrTrack_ReturnsNoCues()
    {
        Assert.Empty(PreviewAudioScheduler.CuesAt(TwoClipProject(muteSecond: true), 180, Fps, AllHaveAudio));
        Assert.Empty(PreviewAudioScheduler.CuesAt(TwoClipProject(muteTrack: true), 45, Fps, AllHaveAudio));
    }

    [Fact]
    public void CuesAt_WithoutAudioMedia_ReturnsNoCues()
    {
        Assert.Empty(PreviewAudioScheduler.CuesAt(TwoClipProject(), 45, Fps, _ => false));
    }

    [Fact]
    public void CuesAt_OverlappingClipsOnDifferentTracks_BothSound()
    {
        var project = TwoClipProject();
        var track2 = new Track();
        track2.Clips.Add(AudioClip("overlap", 30, 90));
        project.Tracks.Add(track2);

        var cues = PreviewAudioScheduler.CuesAt(project, 45, Fps, AllHaveAudio);
        Assert.Equal(2, cues.Count);
        Assert.Contains(cues, c => c.ClipId == "front");
        Assert.Contains(cues, c => c.ClipId == "overlap");
    }

    [Fact]
    public void CuesAt_ReversedClip_SourceTimeRunsFromRangeEnd()
    {
        var track = new Track();
        // イン点30（素材1.0秒）、使用範囲3秒 → 逆再生は素材 4.0 秒から始まる。
        track.Clips.Add(AudioClip("rev", 0, 90, inPoint: 30, reversed: true));
        var project = new EditorProject { FrameRate = Fps };
        project.Tracks.Add(track);

        var atStart = Assert.Single(PreviewAudioScheduler.CuesAt(project, 0, Fps, AllHaveAudio));
        Assert.True(atStart.IsReversed);
        Assert.Equal(4.0, atStart.SourceSecondsAtStart, precision: 9);
        Assert.Equal(1.0, atStart.SourceStartSeconds, precision: 9);
        Assert.Equal(4.0, atStart.SourceEndSeconds, precision: 9);

        var atMid = Assert.Single(PreviewAudioScheduler.CuesAt(project, 45, Fps, AllHaveAudio));
        Assert.Equal(2.5, atMid.SourceSecondsAtStart, precision: 9);
    }

    [Fact]
    public void CuesAt_SpeedClip_SourceOffsetAdvancesBySpeed()
    {
        var track = new Track();
        track.Clips.Add(AudioClip("fast", 0, 45, speed: 2.0));
        var project = new EditorProject { FrameRate = Fps };
        project.Tracks.Add(track);

        var cue = Assert.Single(PreviewAudioScheduler.CuesAt(project, 30, Fps, AllHaveAudio));
        Assert.Equal(2.0, cue.SourceSecondsAtStart, precision: 9);
        Assert.Equal(15, cue.DurationFrames);
    }

    [Fact]
    public void NextBoundary_InsideClip_IsClipEnd()
    {
        Assert.Equal(90, PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(), 0, AllHaveAudio));
        Assert.Equal(90, PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(), 45, AllHaveAudio));
    }

    [Fact]
    public void NextBoundary_InGap_IsNextClipStart()
    {
        Assert.Equal(150, PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(), 90, AllHaveAudio));
        Assert.Equal(150, PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(), 120, AllHaveAudio));
    }

    [Fact]
    public void NextBoundary_AfterLastClip_IsNull()
    {
        Assert.Null(PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(), 210, AllHaveAudio));
    }

    [Fact]
    public void NextBoundary_MutedClipCreatesNoBoundary()
    {
        // 後方クリップがミュートなら、その開始は境界にならない。
        Assert.Null(PreviewAudioScheduler.NextBoundaryFrame(TwoClipProject(muteSecond: true), 90, AllHaveAudio));
    }

    [Fact]
    public void Diff_CrossingBoundary_StopsEndedAndStartsEntered()
    {
        var project = TwoClipProject();
        var sounding = new HashSet<string> { "front" };

        // ギャップに入った：前方クリップを止めるだけ。
        var inGap = PreviewAudioScheduler.Diff(
            sounding, PreviewAudioScheduler.CuesAt(project, 90, Fps, AllHaveAudio));
        Assert.Empty(inGap.ToStart);
        Assert.Equal(new[] { "front" }, inGap.ToStop);

        // 後方クリップに入った：後方クリップを始めるだけ。
        var inBack = PreviewAudioScheduler.Diff(
            new HashSet<string>(), PreviewAudioScheduler.CuesAt(project, 150, Fps, AllHaveAudio));
        Assert.Equal(new[] { "back" }, inBack.ToStart.Select(c => c.ClipId).ToArray());
        Assert.Empty(inBack.ToStop);

        // 同じクリップが鳴り続ける間は開始も停止もしない。
        var continuing = PreviewAudioScheduler.Diff(
            sounding, PreviewAudioScheduler.CuesAt(project, 60, Fps, AllHaveAudio));
        Assert.Empty(continuing.ToStart);
        Assert.Empty(continuing.ToStop);
    }
}
