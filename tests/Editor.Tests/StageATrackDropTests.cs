// 段階A（A1 トラック追加・トラック間移動／A2 ドロップ判定）の Core テスト。
// 合格するためのテストではなく境界・不変条件を厳密値で洗い出す。
// 種別不一致の拒否は「例外＋プロジェクト無変更」まで確認する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>段階A：トラック追加・クリップのトラック間移動・ドロップ先解決のテスト。</summary>
public sealed class StageATrackDropTests
{
    private static Clip MakeClip(ClipKind kind, long start = 10, long duration = 30, long inPoint = 5)
        => new()
        {
            Name = kind.ToString(),
            Kind = kind,
            StartFrame = start,
            DurationFrames = duration,
            InPointFrames = inPoint,
            SourcePath = kind is ClipKind.Text or ClipKind.Visualization ? string.Empty : "media.bin"
        };

    private static (EditorProject Project, Track Video1, Track Video2, Track Audio1, Track Text1) MakeProject()
    {
        var project = new EditorProject();
        var v1 = project.AddTrack(TrackKind.Video, "ビデオ 1");
        var v2 = project.AddTrack(TrackKind.Video, "ビデオ 2");
        var a1 = project.AddTrack(TrackKind.Audio, "オーディオ 1");
        var t1 = project.AddTrack(TrackKind.Text, "テキスト 1");
        return (project, v1, v2, a1, t1);
    }

    // ---- トラック追加 ----

    [Fact]
    public void AddTrack_AppendsEmptyTrackWithGivenKindAndName()
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Audio, "オーディオ 1");
        Assert.Single(project.Tracks);
        Assert.Same(track, project.Tracks[0]);
        Assert.Equal(TrackKind.Audio, track.Kind);
        Assert.Equal("オーディオ 1", track.Name);
        Assert.Empty(track.Clips);
        Assert.Equal(0, project.DurationFrames);
    }

    [Fact]
    public void AddTrack_MultipleSameKind_GetDistinctIdsAndKeepOrder()
    {
        var project = new EditorProject();
        var a = project.AddTrack(TrackKind.Video, "ビデオ 1");
        var b = project.AddTrack(TrackKind.Video, "ビデオ 2");
        var c = project.AddTrack(TrackKind.Video, "ビデオ 3");
        Assert.Equal(3, project.Tracks.Count);
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, project.Tracks.Select(t => t.Id).ToArray());
        Assert.Equal(3, project.Tracks.Select(t => t.Id).Distinct().Count());
    }

    // ---- 種別対応 ----

    [Theory]
    [InlineData(ClipKind.Video, TrackKind.Video, true)]
    [InlineData(ClipKind.Video, TrackKind.Audio, false)]
    [InlineData(ClipKind.Video, TrackKind.Text, false)]
    [InlineData(ClipKind.Image, TrackKind.Video, true)]
    [InlineData(ClipKind.Image, TrackKind.Audio, false)]
    [InlineData(ClipKind.Image, TrackKind.Text, false)]
    [InlineData(ClipKind.Audio, TrackKind.Video, false)]
    [InlineData(ClipKind.Audio, TrackKind.Audio, true)]
    [InlineData(ClipKind.Audio, TrackKind.Text, false)]
    [InlineData(ClipKind.Text, TrackKind.Video, false)]
    [InlineData(ClipKind.Text, TrackKind.Audio, false)]
    [InlineData(ClipKind.Text, TrackKind.Text, true)]
    [InlineData(ClipKind.Visualization, TrackKind.Video, true)]
    [InlineData(ClipKind.Visualization, TrackKind.Audio, false)]
    [InlineData(ClipKind.Visualization, TrackKind.Text, false)]
    public void CompatibilityMatrix(ClipKind clipKind, TrackKind trackKind, bool expected)
        => Assert.Equal(expected, ClipTrackCompatibility.CanPlace(clipKind, trackKind));

    // ---- トラック間移動 ----

    [Fact]
    public void MoveClipToTrack_MovesMembershipAndPreservesTimingAndId()
    {
        var (project, v1, v2, _, _) = MakeProject();
        var clip = MakeClip(ClipKind.Video, start: 12, duration: 34, inPoint: 7);
        v1.Clips.Add(clip);
        var id = clip.Id;

        var source = TimelineEditor.MoveClipToTrack(project, clip, v2);

        Assert.Same(v1, source);
        Assert.Empty(v1.Clips);
        Assert.Same(clip, Assert.Single(v2.Clips));
        Assert.Equal(id, clip.Id);
        Assert.Equal(12, clip.StartFrame);
        Assert.Equal(34, clip.DurationFrames);
        Assert.Equal(7, clip.InPointFrames);
    }

    [Fact]
    public void MoveClipToTrack_WithNewStart_AppliesStartAndClampsNegativeToZero()
    {
        var (project, v1, v2, _, _) = MakeProject();
        var clip = MakeClip(ClipKind.Video);
        v1.Clips.Add(clip);

        TimelineEditor.MoveClipToTrack(project, clip, v2, 99);
        Assert.Equal(99, clip.StartFrame);

        TimelineEditor.MoveClipToTrack(project, clip, v1, -5);
        Assert.Equal(0, clip.StartFrame);
        Assert.Same(clip, Assert.Single(v1.Clips));
        Assert.Empty(v2.Clips);
    }

    [Fact]
    public void MoveClipToTrack_SameTrack_OnlyChangesStart()
    {
        var (project, v1, _, _, _) = MakeProject();
        var clip = MakeClip(ClipKind.Video, start: 3, duration: 10);
        var other = MakeClip(ClipKind.Image, start: 50, duration: 10);
        v1.Clips.Add(clip);
        v1.Clips.Add(other);

        var source = TimelineEditor.MoveClipToTrack(project, clip, v1, 20);

        Assert.Same(v1, source);
        Assert.Equal(2, v1.Clips.Count);
        Assert.Equal(20, clip.StartFrame);
        Assert.Equal(50, other.StartFrame);
    }

    [Theory]
    [InlineData(ClipKind.Audio, TrackKind.Video)]
    [InlineData(ClipKind.Video, TrackKind.Audio)]
    [InlineData(ClipKind.Text, TrackKind.Video)]
    [InlineData(ClipKind.Video, TrackKind.Text)]
    [InlineData(ClipKind.Visualization, TrackKind.Audio)]
    [InlineData(ClipKind.Audio, TrackKind.Text)]
    public void MoveClipToTrack_KindMismatch_ThrowsAndChangesNothing(ClipKind clipKind, TrackKind targetKind)
    {
        var (project, v1, _, a1, t1) = MakeProject();
        var home = clipKind switch
        {
            ClipKind.Audio => a1,
            ClipKind.Text => t1,
            _ => v1
        };
        var target = targetKind switch
        {
            TrackKind.Audio => a1,
            TrackKind.Text => t1,
            _ => v1
        };
        var clip = MakeClip(clipKind, start: 11, duration: 22, inPoint: 3);
        home.Clips.Add(clip);
        var countsBefore = project.Tracks.Select(t => t.Clips.Count).ToArray();

        Assert.Throws<ArgumentException>(() => TimelineEditor.MoveClipToTrack(project, clip, target, 77));

        Assert.Equal(countsBefore, project.Tracks.Select(t => t.Clips.Count).ToArray());
        Assert.Same(clip, Assert.Single(home.Clips));
        Assert.Equal(11, clip.StartFrame);
        Assert.Equal(22, clip.DurationFrames);
        Assert.Equal(3, clip.InPointFrames);
    }

    [Fact]
    public void MoveClipToTrack_ClipNotInProject_ThrowsAndChangesNothing()
    {
        var (project, v1, v2, _, _) = MakeProject();
        var stray = MakeClip(ClipKind.Video);
        Assert.Throws<ArgumentException>(() => TimelineEditor.MoveClipToTrack(project, stray, v2));
        Assert.Empty(v1.Clips);
        Assert.Empty(v2.Clips);
    }

    [Fact]
    public void MoveClipToTrack_TargetNotInProject_Throws()
    {
        var (project, v1, _, _, _) = MakeProject();
        var clip = MakeClip(ClipKind.Video);
        v1.Clips.Add(clip);
        var foreign = new Track { Kind = TrackKind.Video, Name = "外部" };
        Assert.Throws<ArgumentException>(() => TimelineEditor.MoveClipToTrack(project, clip, foreign));
        Assert.Same(clip, Assert.Single(v1.Clips));
    }

    [Fact]
    public void TryMoveClipToTrack_Mismatch_ReturnsFalseAndChangesNothing()
    {
        var (project, v1, _, a1, _) = MakeProject();
        var clip = MakeClip(ClipKind.Audio, start: 8, duration: 9);
        a1.Clips.Add(clip);

        Assert.False(TimelineEditor.TryMoveClipToTrack(project, clip, v1, 100));
        Assert.Same(clip, Assert.Single(a1.Clips));
        Assert.Empty(v1.Clips);
        Assert.Equal(8, clip.StartFrame);
    }

    [Fact]
    public void TryMoveClipToTrack_Valid_ReturnsTrueAndMoves()
    {
        var (project, _, v2, a1, _) = MakeProject();
        var clip = MakeClip(ClipKind.Audio, start: 8, duration: 9);
        // 音声クリップは映像トラックへは行けないが、2本目の音声トラックへは行ける。
        var a2 = project.AddTrack(TrackKind.Audio, "オーディオ 2");
        a1.Clips.Add(clip);

        Assert.True(TimelineEditor.TryMoveClipToTrack(project, clip, a2, 40));
        Assert.Empty(a1.Clips);
        Assert.Same(clip, Assert.Single(a2.Clips));
        Assert.Equal(40, clip.StartFrame);
        Assert.Empty(v2.Clips);
    }

    [Fact]
    public void RoundTrip_MultipleTracksAndClipOwnership_PreservedExactly()
    {
        var (project, v1, v2, a1, t1) = MakeProject();
        var c1 = MakeClip(ClipKind.Video, start: 0, duration: 10);
        var c2 = MakeClip(ClipKind.Image, start: 20, duration: 10);
        var c3 = MakeClip(ClipKind.Audio, start: 5, duration: 40);
        var c4 = MakeClip(ClipKind.Text, start: 15, duration: 25);
        var viz = MakeClip(ClipKind.Visualization, start: 30, duration: 12);
        viz.Visualization = new VisualizationSettings { SourceClipId = c3.Id };
        v1.Clips.Add(c1);
        v2.Clips.Add(c2);
        v2.Clips.Add(viz);
        a1.Clips.Add(c3);
        t1.Clips.Add(c4);
        // 移動してから保存する（移動後の帰属が往復すること）。
        TimelineEditor.MoveClipToTrack(project, c2, v1, 60);

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));

        Assert.Equal(4, restored.Tracks.Count);
        Assert.Equal(
            new[] { TrackKind.Video, TrackKind.Video, TrackKind.Audio, TrackKind.Text },
            restored.Tracks.Select(t => t.Kind).ToArray());
        Assert.Equal(
            new[] { "ビデオ 1", "ビデオ 2", "オーディオ 1", "テキスト 1" },
            restored.Tracks.Select(t => t.Name).ToArray());
        var ownerOf = restored.Tracks
            .SelectMany(t => t.Clips.Select(c => (ClipId: c.Id, TrackName: t.Name)))
            .ToDictionary(x => x.ClipId, x => x.TrackName);
        Assert.Equal("ビデオ 1", ownerOf[c1.Id]);
        Assert.Equal("ビデオ 1", ownerOf[c2.Id]); // 移動後
        Assert.Equal("ビデオ 2", ownerOf[viz.Id]);
        Assert.Equal("オーディオ 1", ownerOf[c3.Id]);
        Assert.Equal("テキスト 1", ownerOf[c4.Id]);
        var restoredC2 = restored.Tracks.SelectMany(t => t.Clips).Single(c => c.Id == c2.Id);
        Assert.Equal(60, restoredC2.StartFrame);
        Assert.Equal(10, restoredC2.DurationFrames);
    }

    // ---- A2：拡張子分類 ----

    [Theory]
    [InlineData("movie.mp4", MediaFileCategory.Media)]
    [InlineData("movie.MP4", MediaFileCategory.Media)]
    [InlineData("clip.mov", MediaFileCategory.Media)]
    [InlineData("clip.mkv", MediaFileCategory.Media)]
    [InlineData("song.wav", MediaFileCategory.Media)]
    [InlineData("song.mp3", MediaFileCategory.Media)]
    [InlineData("song.m4a", MediaFileCategory.Media)]
    [InlineData("song.aac", MediaFileCategory.Media)]
    [InlineData("photo.png", MediaFileCategory.Image)]
    [InlineData("photo.jpg", MediaFileCategory.Image)]
    [InlineData("photo.JPEG", MediaFileCategory.Image)]
    [InlineData("notes.txt", MediaFileCategory.Unsupported)]
    [InlineData("grade.cube", MediaFileCategory.Unsupported)]
    [InlineData("project.veproj", MediaFileCategory.Unsupported)]
    [InlineData("noextension", MediaFileCategory.Unsupported)]
    [InlineData("trailingdot.", MediaFileCategory.Unsupported)]
    [InlineData("", MediaFileCategory.Unsupported)]
    [InlineData("archive.mp4.bak", MediaFileCategory.Unsupported)]
    [InlineData("dir.with.dots/file", MediaFileCategory.Unsupported)]
    public void Classify_ByExtension(string? path, MediaFileCategory expected)
        => Assert.Equal(expected, MediaFileClassification.Classify(path));

    [Fact]
    public void Classify_NullPath_IsUnsupported()
    {
        Assert.Equal(MediaFileCategory.Unsupported, MediaFileClassification.Classify(null));
        Assert.False(MediaFileClassification.IsSupported(null));
    }

    // ---- A2：ドロップ行→トラック解決 ----

    [Fact]
    public void ResolveTrack_RowOnCompatibleTrack_ReturnsThatTrack()
    {
        var (project, _, v2, a1, _) = MakeProject();
        Assert.Same(v2, TimelineDropTarget.ResolveTrack(project, ClipKind.Video, 1));
        Assert.Same(v2, TimelineDropTarget.ResolveTrack(project, ClipKind.Visualization, 1));
        Assert.Same(a1, TimelineDropTarget.ResolveTrack(project, ClipKind.Audio, 2));
    }

    [Fact]
    public void ResolveTrack_RowOnIncompatibleTrack_FallsBackToFirstCompatible()
    {
        var (project, v1, _, a1, t1) = MakeProject();
        // 音声行（index 2）に映像を落としたら最初の映像トラックへ。
        Assert.Same(v1, TimelineDropTarget.ResolveTrack(project, ClipKind.Video, 2));
        // 映像行（index 0）に音声を落としたら最初の音声トラックへ。
        Assert.Same(a1, TimelineDropTarget.ResolveTrack(project, ClipKind.Audio, 0));
        // 映像行にテキストを落としたらテキストトラックへ。
        Assert.Same(t1, TimelineDropTarget.ResolveTrack(project, ClipKind.Text, 0));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(1000)]
    public void ResolveTrack_RowUnknown_FallsBackToFirstCompatible(int? row)
    {
        var (project, v1, _, a1, _) = MakeProject();
        Assert.Same(v1, TimelineDropTarget.ResolveTrack(project, ClipKind.Image, row));
        Assert.Same(a1, TimelineDropTarget.ResolveTrack(project, ClipKind.Audio, row));
    }

    [Fact]
    public void ResolveTrack_NullRow_FallsBackToFirstCompatible()
    {
        var (project, v1, _, a1, _) = MakeProject();
        Assert.Same(v1, TimelineDropTarget.ResolveTrack(project, ClipKind.Image, null));
        Assert.Same(a1, TimelineDropTarget.ResolveTrack(project, ClipKind.Audio, null));
    }

    [Fact]
    public void ResolveTrack_NoCompatibleTrack_ReturnsNull()
    {
        var project = new EditorProject();
        project.AddTrack(TrackKind.Audio, "オーディオ 1");
        Assert.Null(TimelineDropTarget.ResolveTrack(project, ClipKind.Video, 0));
        Assert.Null(TimelineDropTarget.ResolveTrack(project, ClipKind.Text, null));
        var empty = new EditorProject();
        Assert.Null(TimelineDropTarget.ResolveTrack(empty, ClipKind.Audio, 0));
    }

    // ---- A2：Y座標→行 ----

    // ヘッダー 40、トラック高さ 64、隙間 4 で検証する（TimelineControl の定数と同じ値）。
    [Theory]
    [InlineData(0.0, null)]      // ルーラー上
    [InlineData(39.9, null)]    // ルーラー下端の直前
    [InlineData(40.0, 0)]       // 1行目の先頭ちょうど
    [InlineData(103.9, 0)]      // 1行目の末尾直前（40+64=104 が下端）
    [InlineData(104.0, 0)]      // 下端ちょうどは行内
    [InlineData(104.1, null)]   // 隙間
    [InlineData(107.9, null)]   // 隙間の末尾直前
    [InlineData(108.0, 1)]      // 2行目の先頭（40+68）
    [InlineData(172.0, 1)]      // 2行目の下端
    [InlineData(176.0, 2)]      // 3行目の先頭
    [InlineData(10000.0, null)] // トラックより下
    public void TrackIndexAtY_Boundaries(double y, int? expected)
        => Assert.Equal(expected, TimelineDropTarget.TrackIndexAtY(y, 40, 64, 4, trackCount: 3));

    [Fact]
    public void TrackIndexAtY_NoTracks_AlwaysNull()
    {
        Assert.Null(TimelineDropTarget.TrackIndexAtY(50, 40, 64, 4, 0));
        Assert.Null(TimelineDropTarget.TrackIndexAtY(50, 40, 64, 4, -1));
    }

    // ---- A2：プール登録済み判定 ----

    [Theory]
    [InlineData(@"C:\media\song.mp3", @"C:\media\song.mp3", true)]
    [InlineData(@"C:\media\song.mp3", @"c:\MEDIA\SONG.MP3", true)] // Windows パスは大小無区別
    [InlineData(@"C:\media\song.mp3", @"C:\media\song2.mp3", false)]
    [InlineData(@"C:\media\song.mp3", @"C:\media\song.mp3 ", false)] // 末尾スペースは別物として扱う
    [InlineData("", "", false)]
    public void IsSamePath_Cases(string? a, string? b, bool expected)
        => Assert.Equal(expected, TimelineDropTarget.IsSamePath(a, b));

    [Fact]
    public void IsSamePath_NullOrEmpty_NeverMatches()
    {
        Assert.False(TimelineDropTarget.IsSamePath(null, @"C:\media\song.mp3"));
        Assert.False(TimelineDropTarget.IsSamePath(@"C:\media\song.mp3", null));
        Assert.False(TimelineDropTarget.IsSamePath(null, null));
    }
}
