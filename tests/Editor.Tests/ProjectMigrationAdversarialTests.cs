// プロジェクト保存形式 v1（秒）→ v2（フレーム）移行の敵対的テスト。
// 丸め方向・境界の前後・冪等性を正確なフレーム番号で assert する。
// 「開けること」だけでなく「狙ったフレームに落ちること」を検証する。

using System.IO;
using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>v1 → v2 移行（ProjectStore.LoadFromJson）の丸めと冪等性。</summary>
public sealed class ProjectMigrationAdversarialTests
{
    /// <summary>最小の v1 プロジェクト JSON。クリップ1つの位置項目を差し替えて使う。</summary>
    private static string V1Json(string clipFields, int fps = 30, string extraRoot = "")
        => $$"""
            {"Version":1,"Name":"old","Width":1920,"Height":1080,"FrameRate":{{fps}},
             {{extraRoot}}
             "Tracks":[{"Id":"t1","Name":"V1","Kind":0,"IsVisible":true,"IsMuted":false,
             "Clips":[{"Id":"c1","Name":"clip","Kind":0,"SourcePath":"a.mp4",
             {{clipFields}}}]}]}
            """;

    private static Clip LoadSingleClip(string json)
        => ProjectStore.LoadFromJson(json).Tracks[0].Clips[0];

    [Fact]
    public void Migration_ExactFrameBoundary_ConvertsExactly()
    {
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":0.1,\"DurationSeconds\":10.0,\"InPointSeconds\":1.0"));
        Assert.Equal(3, clip.StartFrame);       // 0.1s × 30 = 3 ちょうど
        Assert.Equal(300, clip.DurationFrames); // 10s × 30
        Assert.Equal(30, clip.InPointFrames);
    }

    [Fact]
    public void Migration_Midpoint_RoundsAwayFromZero()
    {
        // 0.05s × 30 = 1.5 フレーム（ちょうど中間）→ 0 から遠い方 = 2。
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":0.05,\"DurationSeconds\":0.05,\"InPointSeconds\":0"));
        Assert.Equal(2, clip.StartFrame);
        Assert.Equal(2, clip.DurationFrames);
    }

    [Fact]
    public void Migration_JustBelowAndAboveMidpoint()
    {
        var below = LoadSingleClip(V1Json(
            "\"StartSeconds\":0.049,\"DurationSeconds\":1,\"InPointSeconds\":0"));
        Assert.Equal(1, below.StartFrame); // 1.47 → 1
        var above = LoadSingleClip(V1Json(
            "\"StartSeconds\":0.051,\"DurationSeconds\":1,\"InPointSeconds\":0"));
        Assert.Equal(2, above.StartFrame); // 1.53 → 2
    }

    [Fact]
    public void Migration_Midpoint_At24Fps()
    {
        // 1/48 秒 = 24fps で 0.5 フレーム（ちょうど中間）→ 1。
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":0.020833333333333332,\"DurationSeconds\":1,\"InPointSeconds\":0", fps: 24));
        Assert.Equal(1, clip.StartFrame);
        Assert.Equal(24, clip.DurationFrames);
    }

    [Fact]
    public void Migration_ZeroStaysZero()
    {
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":0,\"DurationSeconds\":0,\"InPointSeconds\":0"));
        Assert.Equal(0, clip.StartFrame);
        Assert.Equal(0, clip.DurationFrames);
        Assert.Equal(0, clip.InPointFrames);
    }

    [Fact]
    public void Migration_VeryLongProject()
    {
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":3600.0,\"DurationSeconds\":36000.0,\"InPointSeconds\":0"));
        Assert.Equal(108_000, clip.StartFrame);      // 1時間
        Assert.Equal(1_080_000, clip.DurationFrames); // 10時間
    }

    [Fact]
    public void Migration_NegativeStart_ClampsToZero()
    {
        // 旧形式では負の開始も保存され得た。新モデルでは 0 に丸める（仕様として固定する）。
        var clip = LoadSingleClip(V1Json(
            "\"StartSeconds\":-0.5,\"DurationSeconds\":5,\"InPointSeconds\":0"));
        Assert.Equal(0, clip.StartFrame);
        Assert.Equal(150, clip.DurationFrames);
    }

    [Fact]
    public void Migration_AllPositionFields()
    {
        var json = V1Json(
            "\"StartSeconds\":1.5,\"DurationSeconds\":10.0,\"InPointSeconds\":0.5,"
            + "\"TransitionKind\":1,\"TransitionDurationSeconds\":0.5,"
            + "\"AudioFadeInSeconds\":0.25,\"AudioFadeOutSeconds\":1.0,"
            + "\"KeyframeTracks\":[{\"ParameterName\":\"Opacity\",\"Keyframes\":["
            + "{\"TimeSeconds\":0.5,\"Value\":0.5,\"Interpolation\":1},"
            + "{\"TimeSeconds\":9.0,\"Value\":1.0,\"Interpolation\":0}]}]",
            extraRoot: "\"ExportInSeconds\":2.0,\"ExportOutSeconds\":8.0,\"BeatOffsetSeconds\":0.1,"
                       + "\"Markers\":[{\"TimeSeconds\":2.5,\"Name\":\"サビ\"}],");
        var project = ProjectStore.LoadFromJson(json);
        var clip = project.Tracks[0].Clips[0];
        Assert.Equal(45, clip.StartFrame);
        Assert.Equal(300, clip.DurationFrames);
        Assert.Equal(15, clip.InPointFrames);
        Assert.Equal(15, clip.TransitionDurationFrames);
        Assert.Equal(8, clip.AudioFadeInFrames);   // 0.25×30 = 7.5 → 8（中間は AwayFromZero）
        Assert.Equal(30, clip.AudioFadeOutFrames);
        Assert.Equal(60, project.ExportInFrame);
        Assert.Equal(240, project.ExportOutFrame);
        Assert.Equal(3, project.BeatOffsetFrames);
        Assert.Equal(75, project.Markers[0].Frame);
        Assert.Equal("サビ", project.Markers[0].Name);
        var keyframes = clip.KeyframeTracks[0].Keyframes;
        Assert.Equal(15, keyframes[0].TimeFrames);
        Assert.Equal(270, keyframes[1].TimeFrames);
        Assert.Equal(2, project.Version);
    }

    [Fact]
    public void Migration_IsIdempotent_FramesNeverMoveAgain()
    {
        var json = V1Json(
            "\"StartSeconds\":0.05,\"DurationSeconds\":10.03,\"InPointSeconds\":1.005,"
            + "\"AudioFadeInSeconds\":0.333,\"AudioFadeOutSeconds\":0.666,"
            + "\"KeyframeTracks\":[{\"ParameterName\":\"Opacity\",\"Keyframes\":["
            + "{\"TimeSeconds\":0.017,\"Value\":0.5,\"Interpolation\":1}]}]",
            extraRoot: "\"ExportInSeconds\":0.017,\"ExportOutSeconds\":9.983,\"BeatOffsetSeconds\":0.049,"
                       + "\"Markers\":[{\"TimeSeconds\":0.051,\"Name\":\"m\"}],");
        var first = ProjectStore.LoadFromJson(json);

        // 移行 → 保存（v2）→ 再読み込みを2回繰り返してもフレームは一切動かない。
        var savedOnce = ProjectStore.Serialize(first);
        Assert.Contains("\"Version\": 2", savedOnce);
        Assert.Contains("\"StartFrame\"", savedOnce);
        var second = ProjectStore.LoadFromJson(savedOnce);
        var third = ProjectStore.LoadFromJson(ProjectStore.Serialize(second));

        foreach (var restored in new[] { second, third })
        {
            var a = first.Tracks[0].Clips[0];
            var b = restored.Tracks[0].Clips[0];
            Assert.Equal(a.StartFrame, b.StartFrame);
            Assert.Equal(a.DurationFrames, b.DurationFrames);
            Assert.Equal(a.InPointFrames, b.InPointFrames);
            Assert.Equal(a.AudioFadeInFrames, b.AudioFadeInFrames);
            Assert.Equal(a.AudioFadeOutFrames, b.AudioFadeOutFrames);
            Assert.Equal(a.KeyframeTracks[0].Keyframes[0].TimeFrames,
                b.KeyframeTracks[0].Keyframes[0].TimeFrames);
            Assert.Equal(first.ExportInFrame, restored.ExportInFrame);
            Assert.Equal(first.ExportOutFrame, restored.ExportOutFrame);
            Assert.Equal(first.BeatOffsetFrames, restored.BeatOffsetFrames);
            Assert.Equal(first.Markers[0].Frame, restored.Markers[0].Frame);
        }
    }

    [Fact]
    public void Migration_V0JsonWithoutVersion_AlsoConverts()
    {
        // Version 項目自体が無い最古の形式も秒ベースとして変換される。
        var json = """
            {"Name":"v0","Width":1920,"Height":1080,"FrameRate":30,
             "Tracks":[{"Id":"t1","Name":"V1","Kind":0,"IsVisible":true,"IsMuted":false,
             "Clips":[{"Id":"c1","Name":"clip","Kind":0,"SourcePath":"a.mp4",
             "StartSeconds":1.5,"DurationSeconds":5,"InPointSeconds":0}]}]}
            """;
        var clip = LoadSingleClip(json);
        Assert.Equal(45, clip.StartFrame);
        Assert.Equal(150, clip.DurationFrames);
    }

    [Fact]
    public void Migration_MissingFrameRate_FallsBackTo30()
    {
        var json = """
            {"Version":1,"Name":"old","Width":1920,"Height":1080,
             "Tracks":[{"Id":"t1","Name":"V1","Kind":0,"IsVisible":true,"IsMuted":false,
             "Clips":[{"Id":"c1","Name":"clip","Kind":0,"SourcePath":"a.mp4",
             "StartSeconds":1.5,"DurationSeconds":5,"InPointSeconds":0}]}]}
            """;
        var clip = LoadSingleClip(json);
        Assert.Equal(45, clip.StartFrame); // 30fps 前提で変換される
    }

    [Fact]
    public void NewerVersion_StillRejected()
    {
        var json = V1Json("\"StartSeconds\":0,\"DurationSeconds\":1,\"InPointSeconds\":0")
            .Replace("\"Version\":1", "\"Version\":3");
        Assert.Throws<InvalidDataException>(() => ProjectStore.LoadFromJson(json));
    }
}
