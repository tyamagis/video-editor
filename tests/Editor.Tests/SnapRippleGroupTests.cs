// スナップ拡張・リップル編集・クリップのグループ化のテスト。
// いずれも TimelineEditing レベルの純粋ロジック（SnapCalculator / TimelineEditor / ClipGroups）と
// Clip.GroupId の JSON 往復・旧 JSON 互換を対象にする。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class SnapRippleGroupTests
{
    private static Clip MakeClip(string name, long startFrame, long durationFrames)
        => new() { Name = name, Kind = ClipKind.Video, StartFrame = startFrame, DurationFrames = durationFrames };

    /// <summary>トラック1（A:60-180, B:300-420）とトラック2（C:120-240）、マーカー 225 フレーム（30fps・秒×30）を持つプロジェクト。</summary>
    private static (EditorProject Project, Clip A, Clip B, Clip C) Sample()
    {
        var project = new EditorProject();
        var t1 = project.AddTrack(TrackKind.Video, "ビデオ 1");
        var t2 = project.AddTrack(TrackKind.Audio, "オーディオ 1");
        var a = MakeClip("A", 60, 120);
        var b = MakeClip("B", 300, 120);
        var c = MakeClip("C", 120, 120);
        c.Kind = ClipKind.Audio;
        t1.Clips.Add(a);
        t1.Clips.Add(b);
        t2.Clips.Add(c);
        project.AddMarker(225, "サビ");
        return (project, a, b, c);
    }

    // ---- スナップ候補 ----

    [Fact]
    public void CollectSnapPoints_IncludesZeroMarkersPlayheadAndClipEdges()
    {
        var (project, a, _, _) = Sample();
        var times = SnapCalculator.CollectSnapPoints(project, excludedClips: new[] { a }, playheadFrame: 97.5); // 再生ヘッド 3.25秒＝97.5フレーム
        Assert.Equal(new[] { 0.0, 97.5, 120.0, 225.0, 240.0, 300.0, 420.0 }, times);
    }

    [Fact]
    public void CollectSnapPoints_ExcludesAllGivenClips_AndPlayheadWhenNull()
    {
        var (project, a, b, c) = Sample();
        var times = SnapCalculator.CollectSnapPoints(project, new[] { a, b, c });
        Assert.Equal(new[] { 0.0, 225.0 }, times); // 先頭とマーカーだけが残る。
    }

    [Fact]
    public void SnapToNearest_WithinTolerance_ReturnsNearest()
    {
        var candidates = new List<double> { 0, 120, 225, 300 };
        Assert.Equal(225.0, SnapCalculator.SnapToNearest(223.2, candidates, 3));
        Assert.Equal(120.0, SnapCalculator.SnapToNearest(122.7, candidates, 3));
    }

    [Fact]
    public void SnapToNearest_OutsideToleranceOrEmpty_ReturnsNull()
    {
        var candidates = new List<double> { 0, 120 };
        Assert.Null(SnapCalculator.SnapToNearest(60.0, candidates, 3));
        Assert.Null(SnapCalculator.SnapToNearest(0.0, Array.Empty<double>(), 3));
    }

    [Fact]
    public void SnapMoveStart_SnapsByStartEdge()
    {
        var candidates = new List<double> { 0, 300 };
        // 開始 301.5（長さ120）→ 開始端で 300 に吸着。
        Assert.Equal(300.0, SnapCalculator.SnapMoveStart(301.5, 120, candidates, 3), 9);
    }

    [Fact]
    public void SnapMoveStart_SnapsByEndEdgeWhenCloser()
    {
        var candidates = new List<double> { 0, 300 };
        // 開始 181.2・長さ120 → 終了 301.2 が終了端候補300に近いので開始は 180 になる。
        Assert.Equal(180.0, SnapCalculator.SnapMoveStart(181.2, 120, candidates, 3), 9);
    }

    [Fact]
    public void SnapMoveStart_NoCandidateInRange_KeepsRequestedAndClampsToZero()
    {
        var candidates = new List<double> { 300 };
        Assert.Equal(90.0, SnapCalculator.SnapMoveStart(90, 120, candidates, 3), 9);
        Assert.Equal(0.0, SnapCalculator.SnapMoveStart(-60, 120, candidates, 3), 9);
    }

    [Fact]
    public void WithNearbyBeatPoints_AddsOnlyBeatsNearTarget()
    {
        var candidates = new List<double> { 0, 300 };
        var beats = BeatGridFrames.GetBeatFrames(120, 0, 600, 30); // 15フレーム刻み（0.5秒 @30fps）
        var merged = SnapCalculator.WithNearbyBeatPoints(candidates, beats, nearFrame: 150.9, toleranceFrames: 3);
        Assert.Contains(150.0, merged);
        Assert.DoesNotContain(90.0, merged);
        // 近くの拍へ吸着できる。
        Assert.Equal(150.0, SnapCalculator.SnapToNearest(150.9, merged, 3));
    }

    // ---- リップル削除 ----

    [Fact]
    public void RippleDelete_SameTrack_ShiftsOnlySameTrackFollowers()
    {
        var (project, a, b, c) = Sample();
        TimelineEditor.RippleDeleteClip(project, a, RippleScope.SameTrack);
        Assert.DoesNotContain(a, project.Tracks[0].Clips);
        Assert.Equal(180, b.StartFrame); // 300 - 120
        Assert.Equal(120, c.StartFrame); // 他トラックは動かない。
        Assert.Equal(225, project.Markers[0].Frame); // マーカーは動かさない（設計規則）。
    }

    [Fact]
    public void RippleDelete_AllTracks_ShiftsFollowersOnAllTracks()
    {
        var (project, a, b, c) = Sample();
        var d = MakeClip("D", 270, 60);
        project.Tracks[1].Clips.Add(d);
        TimelineEditor.RippleDeleteClip(project, a, RippleScope.AllTracks);
        Assert.Equal(180, b.StartFrame);
        Assert.Equal(150, d.StartFrame); // 270 - 120（削除クリップ終了 180 以降に始まる）
        Assert.Equal(120, c.StartFrame); // 終了位置より前に始まるクリップは動かない。
    }

    [Fact]
    public void RippleDelete_OverlappingClipStartingInside_IsNotShifted()
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V");
        var a = MakeClip("A", 0, 300);
        var overlap = MakeClip("X", 150, 300); // A の内側から始まる。
        var after = MakeClip("B", 300, 150);
        track.Clips.Add(a);
        track.Clips.Add(overlap);
        track.Clips.Add(after);
        TimelineEditor.RippleDeleteClip(track, a);
        Assert.Equal(150, overlap.StartFrame);
        Assert.Equal(0, after.StartFrame); // 300 - 300
    }

    // ---- リップルトリミング・移動 ----

    [Fact]
    public void RippleTrimEnd_Shorten_PullsFollowers()
    {
        var (project, a, b, _) = Sample();
        TimelineEditor.RippleTrimClipEnd(project.Tracks[0], a, 120); // 180→120、delta -60
        Assert.Equal(120, a.EndFrame);
        Assert.Equal(240, b.StartFrame);
    }

    [Fact]
    public void RippleTrimEnd_ExtendingBeyondCurrentEnd_ThrowsAndChangesNothing()
    {
        // TrimClipEnd と同じ制約：素材の総長をモデルが知らないため、現在の終了より後ろへの
        // 延長はできない（ドラッグ操作では開始時点の状態へ戻してから適用するため、
        // 「短くした分を戻す」動きは UI 側で実質的に効く）。
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V");
        var a = MakeClip("A", 0, 120);
        var b = MakeClip("B", 120, 120);
        track.Clips.Add(a);
        track.Clips.Add(b);
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineEditor.RippleTrimClipEnd(track, a, 150));
        Assert.Equal(120, a.EndFrame);
        Assert.Equal(120, b.StartFrame);
    }

    [Fact]
    public void RippleTrimEnd_PositiveDeltaFromRestoredOrigin_PushesFollowers()
    {
        // UIドラッグの流れの再現：原点（0-180、後続は180）から短縮状態（0-90、後続は90）を経て、
        // 原点へ戻してから 150 へ適用すると delta は +60 となり後続も 90→150 へ戻る方向に動く。
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V");
        var a = MakeClip("A", 0, 90);
        var b = MakeClip("B", 90, 120);
        track.Clips.Add(a);
        track.Clips.Add(b);
        a.DurationFrames = 180; // 原点復元に相当。
        b.StartFrame = 180;
        TimelineEditor.RippleTrimClipEnd(track, a, 150); // 原点の終了 180 基準では無く現在 180 から -30。
        Assert.Equal(150, a.EndFrame);
        Assert.Equal(150, b.StartFrame);
    }

    [Fact]
    public void RippleTrimStart_Shorten_PullsFollowers()
    {
        var (project, a, b, _) = Sample();
        TimelineEditor.RippleTrimClipStart(project.Tracks[0], a, 90); // 先頭 60→90、長さ -30
        Assert.Equal(90, a.StartFrame);
        Assert.Equal(90, a.DurationFrames);
        Assert.Equal(270, b.StartFrame);
    }

    [Fact]
    public void RippleTrimEnd_AllTracks_FollowersOnOtherTracksMove()
    {
        var (project, a, _, c) = Sample();
        var d = MakeClip("D", 240, 60);
        project.Tracks[1].Clips.Add(d);
        TimelineEditor.RippleTrimClipEnd(project, project.Tracks[0], a, 120, RippleScope.AllTracks);
        Assert.Equal(180, d.StartFrame); // 240 - 60
        Assert.Equal(120, c.StartFrame); // 旧終了 180 より前に始まるので動かない。
    }

    [Fact]
    public void RippleMove_MovesClipAndFollowersTogether()
    {
        var (project, a, b, _) = Sample();
        var applied = TimelineEditor.RippleMoveClip(project.Tracks[0], a, 150);
        Assert.Equal(90, applied);
        Assert.Equal(150, a.StartFrame);
        Assert.Equal(390, b.StartFrame);
    }

    [Fact]
    public void RippleMove_ClampsAtZero()
    {
        var (project, a, b, _) = Sample();
        var applied = TimelineEditor.RippleMoveClip(project.Tracks[0], a, -300);
        Assert.Equal(-60, applied); // 開始 60 が 0 になるまでだけ。
        Assert.Equal(0, a.StartFrame);
        Assert.Equal(240, b.StartFrame);
    }

    // ---- グループ化 ----

    [Fact]
    public void GroupClips_AssignsSameIdAcrossTracks()
    {
        var (project, a, _, c) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        Assert.Equal(id, a.GroupId);
        Assert.Equal(id, c.GroupId);
        Assert.Equal(2, ClipGroups.GetClips(project, id).Count);
        var bounds = ClipGroups.GetBounds(project, id);
        Assert.NotNull(bounds);
        Assert.Equal(60, bounds!.Value.StartFrame);
        Assert.Equal(240, bounds.Value.EndFrame);
    }

    [Fact]
    public void GroupClips_RequiresAtLeastTwoDistinctClips()
    {
        var (project, a, _, _) = Sample();
        Assert.Throws<ArgumentException>(() => ClipGroups.GroupClips(project, new[] { a }));
        Assert.Throws<ArgumentException>(() => ClipGroups.GroupClips(project, new[] { a, a }));
    }

    [Fact]
    public void GroupClips_RegroupingPartialOldGroup_CleansUpSingleton()
    {
        var (project, a, b, c) = Sample();
        var oldId = ClipGroups.GroupClips(project, new[] { a, b });
        var newId = ClipGroups.GroupClips(project, new[] { a, c }); // A を持っていく。
        Assert.Equal(newId, a.GroupId);
        Assert.Null(b.GroupId); // 1個だけ残った旧グループは自動解除。
        Assert.NotEqual(oldId, newId);
    }

    [Fact]
    public void Ungroup_ClearsAllMembers()
    {
        var (project, a, b, _) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, b });
        Assert.Equal(2, ClipGroups.Ungroup(project, id));
        Assert.Null(a.GroupId);
        Assert.Null(b.GroupId);
    }

    [Fact]
    public void MoveGroup_KeepsRelativePositionsAcrossTracks()
    {
        var (project, a, _, c) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        var applied = ClipGroups.MoveGroup(project, id, 90);
        Assert.Equal(90, applied);
        Assert.Equal(150, a.StartFrame);
        Assert.Equal(210, c.StartFrame);
    }

    [Fact]
    public void MoveGroup_ClampsSoEarliestClipStaysAtOrAfterZero()
    {
        var (project, a, _, c) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        var applied = ClipGroups.MoveGroup(project, id, -300);
        Assert.Equal(-60, applied);
        Assert.Equal(0, a.StartFrame);
        Assert.Equal(60, c.StartFrame);
    }

    [Fact]
    public void TrimGroupEnd_TrimsOnlyClipsTouchingRightEdge()
    {
        var (project, a, _, c) = Sample();
        // A:60-180, C:120-240 → 右端は C の終了 240。
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        ClipGroups.TrimGroupEnd(project, id, 210);
        Assert.Equal(210, c.EndFrame);
        Assert.Equal(180, a.EndFrame); // 端に接していない A は不変。
    }

    [Fact]
    public void TrimGroupStart_TrimsOnlyClipsTouchingLeftEdge()
    {
        var (project, a, _, c) = Sample();
        // 左端は A の開始 60。
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        ClipGroups.TrimGroupStart(project, id, 90);
        Assert.Equal(90, a.StartFrame);
        Assert.Equal(90, a.DurationFrames);
        Assert.Equal(120, c.StartFrame); // C は不変。
    }

    [Fact]
    public void TrimGroupEnd_OutOfRangeForOneMember_ChangesNothing()
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V");
        var a = MakeClip("A", 0, 300);
        var b = MakeClip("B", 150, 150); // A と同じ右端 300 だが、開始が 150。
        track.Clips.Add(a);
        track.Clips.Add(b);
        var id = ClipGroups.GroupClips(project, new[] { a, b });
        // 120 は B の開始 150 より前なので B をトリミングできない → 全体が失敗し A も変わらない。
        Assert.Throws<ArgumentOutOfRangeException>(() => ClipGroups.TrimGroupEnd(project, id, 120));
        Assert.Equal(300, a.EndFrame);
        Assert.Equal(300, b.EndFrame);
    }

    [Fact]
    public void SplitClip_BothHalvesStayInGroup()
    {
        var (project, a, b, _) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, b });
        var second = TimelineEditor.SplitClip(project.Tracks[0], a, 120);
        Assert.NotNull(second);
        Assert.Equal(id, a.GroupId);
        Assert.Equal(id, second!.GroupId);
        Assert.Equal(3, ClipGroups.GetClips(project, id).Count);
    }

    [Fact]
    public void CleanupSingletonGroups_AfterDelete_ClearsRemainingMember()
    {
        var (project, a, b, _) = Sample();
        ClipGroups.GroupClips(project, new[] { a, b });
        project.Tracks[0].Clips.Remove(a);
        Assert.Equal(1, ClipGroups.CleanupSingletonGroups(project));
        Assert.Null(b.GroupId);
    }

    [Fact]
    public void RippleDelete_GroupMemberOnSameTrack_ShiftsGroupedFollowerByDeletedDuration()
    {
        // リップルとグループの組み合わせ：同じトラックでグループの前半をリップル削除すると、
        // 後半（同じグループ）も後続として詰まる。相対関係はリップル規則が優先する（設計規則）。
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V");
        var a = MakeClip("A", 0, 120);
        var b = MakeClip("B", 120, 120);
        track.Clips.Add(a);
        track.Clips.Add(b);
        ClipGroups.GroupClips(project, new[] { a, b });
        TimelineEditor.RippleDeleteClip(track, a);
        Assert.Equal(0, b.StartFrame);
        ClipGroups.CleanupSingletonGroups(project);
        Assert.Null(b.GroupId);
    }

    // ---- JSON ----

    [Fact]
    public void Json_RoundTrip_PreservesGroupId()
    {
        var (project, a, _, c) = Sample();
        var id = ClipGroups.GroupClips(project, new[] { a, c });
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var restoredClips = restored.Tracks.SelectMany(t => t.Clips).ToList();
        Assert.Equal(2, restoredClips.Count(x => x.GroupId == id));
        Assert.Single(restoredClips, x => string.IsNullOrEmpty(x.GroupId));
    }

    [Fact]
    public void Json_OldProjectWithoutGroupId_LoadsAsUngrouped()
    {
        var (project, _, _, _) = Sample();
        var json = ProjectStore.Serialize(project);
        var oldJson = json.Replace("\"GroupId\": null,", string.Empty);
        Assert.DoesNotContain("GroupId", oldJson);
        var restored = ProjectStore.Deserialize(oldJson);
        Assert.All(restored.Tracks.SelectMany(t => t.Clips), clip => Assert.Null(clip.GroupId));
    }
}
