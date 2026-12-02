// 件2（クリップ単位ミュート）のテスト。
// モデル（Clip.IsMuted の JSON 往復・旧 JSON 互換）、書き出し音声計画
// （AudioExportPlanner がミュートを除外）、単一クリップ書き出しの
// フィルタ引数（ExportService が音声フィルタを付けない）を担保する。
// プレビュー再生（MainViewModel.StartAudioAtPlayhead）の除外は WPF 側の
// ため、ここでは計画側と同条件のフィルタであることを計画テストで担保する。

using System.Text.Json.Nodes;
using Editor.Core;
using Editor.Media;
using Editor.Render;
using Xunit;

namespace Editor.Tests;

public sealed class ClipMuteTests
{
    /// <summary>全素材に音声ありを返すフェイクプローブ。</summary>
    private sealed class AudioProbe : IMediaProbe
    {
        public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new MediaInfo(
                path, TimeSpan.FromSeconds(10), 160, 120, 24,
                HasVideo: true, HasAudio: true, "h264", "aac"));
    }

    private static EditorProject ProjectWith(
        bool clipMuted, bool trackMuted, out Clip clip)
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.IsMuted = trackMuted;
        clip = new Clip
        {
            Kind = ClipKind.Video,
            SourcePath = "video.mp4",
            StartSeconds = 0,
            DurationSeconds = 2.0,
            IsMuted = clipMuted,
        };
        track.Clips.Add(clip);
        return project;
    }

    [Fact]
    public async Task Planner_UnmutedClip_IsIncluded()
    {
        var project = ProjectWith(clipMuted: false, trackMuted: false, out _);
        var planner = new AudioExportPlanner(new AudioProbe());

        var (inputs, mapLabel) = await planner.BuildAudioPlanAsync(project, 0, 2.0, CancellationToken.None);

        Assert.Single(inputs);
        Assert.Equal("a1", mapLabel);
    }

    [Fact]
    public async Task Planner_ClipMuted_IsExcluded()
    {
        var project = ProjectWith(clipMuted: true, trackMuted: false, out _);
        var planner = new AudioExportPlanner(new AudioProbe());

        var (inputs, mapLabel) = await planner.BuildAudioPlanAsync(project, 0, 2.0, CancellationToken.None);

        Assert.Empty(inputs);
        Assert.Null(mapLabel);
    }

    [Fact]
    public async Task Planner_TrackMuted_IsExcluded()
    {
        var project = ProjectWith(clipMuted: false, trackMuted: true, out _);
        var planner = new AudioExportPlanner(new AudioProbe());

        var (inputs, mapLabel) = await planner.BuildAudioPlanAsync(project, 0, 2.0, CancellationToken.None);

        Assert.Empty(inputs);
        Assert.Null(mapLabel);
    }

    [Fact]
    public async Task Planner_MutedClipExcluded_ButOtherClipIncluded()
    {
        var project = ProjectWith(clipMuted: true, trackMuted: false, out _);
        var track2 = project.AddTrack(TrackKind.Audio, "A1");
        track2.Clips.Add(new Clip
        {
            Kind = ClipKind.Audio,
            SourcePath = "audio.wav",
            StartSeconds = 0,
            DurationSeconds = 2.0,
        });
        var planner = new AudioExportPlanner(new AudioProbe());

        var (inputs, _) = await planner.BuildAudioPlanAsync(project, 0, 2.0, CancellationToken.None);

        Assert.Single(inputs);
        Assert.Equal("audio.wav", inputs[0].Path);
    }

    [Fact]
    public void ProjectStore_RoundTrip_PreservesClipMute()
    {
        var project = ProjectWith(clipMuted: true, trackMuted: false, out _);

        var loaded = ProjectStore.Deserialize(ProjectStore.Serialize(project));

        Assert.True(loaded.Tracks[0].Clips[0].IsMuted);
    }

    [Fact]
    public void ProjectStore_OldJsonWithoutMute_OpensAsUnmuted()
    {
        var project = ProjectWith(clipMuted: true, trackMuted: false, out _);

        // 旧プロジェクト相当の JSON：ミュートの項目を落とす。
        var node = JsonNode.Parse(ProjectStore.Serialize(project))!.AsObject();
        var clipNode = node["Tracks"]![0]!["Clips"]![0]!.AsObject();
        Assert.True(clipNode.Remove("IsMuted"));

        var loaded = ProjectStore.LoadFromJson(node.ToJsonString());

        Assert.False(loaded.Tracks[0].Clips[0].IsMuted);
    }

    [Fact]
    public void SingleClipFilters_Muted_HasNoAudioFilters()
    {
        var muted = ExportService.BuildFilterArguments(
            reverse: true, speed: 2.0, envelope: null, muted: true);
        var unmuted = ExportService.BuildFilterArguments(
            reverse: true, speed: 2.0, envelope: null, muted: false);

        // ミュート時は映像フィルタ（reverse / setpts）だけが残り、音声フィルタは付かない。
        Assert.Contains("-vf reverse,setpts=PTS/2.000", muted);
        Assert.DoesNotContain("-af", muted);
        Assert.DoesNotContain("areverse", muted);
        Assert.Contains("-af areverse,atempo=2.000", unmuted);
    }
}
