// 段階D・D2（トラック単位エフェクト）のテスト。
// 担保：トラックエフェクト無し＝従来とピクセル一致、有り＝トラック内クリップの
// 合成結果へ一括で掛かる、適用順序はクリップ→トラック、保存往復、
// 空トラック・クリップ無し・音声トラックでの安全性。
// 素材は単色クリップ（SolidColor）を使い、FFmpeg・実ファイルに依存しない。

using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>トラック単位エフェクト（Track.Effects / TimelineFrameRenderer のトラック合成）のテスト。</summary>
public sealed class TrackEffectsTests
{
    private const int Width = 160;
    private const int Height = 90;

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int maxWidth,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    private static Clip Solid(string hex, long start = 0, long duration = 300, double positionX = 0)
    {
        var clip = new Clip
        {
            Kind = ClipKind.SolidColor,
            FillColorHex = hex,
            StartFrame = start,
            DurationFrames = duration
        };
        if (positionX != 0)
        {
            clip.KeyframeTracks.Add(new KeyframeTrack
            {
                ParameterName = "PositionX",
                Keyframes = new List<Keyframe> { new(0, positionX) }
            });
        }
        return clip;
    }

    private static EditorProject ProjectWith(params Track[] tracks)
    {
        var project = new EditorProject { Width = Width, Height = Height, FrameRate = 30 };
        foreach (var track in tracks)
            project.Tracks.Add(track);
        return project;
    }

    private static async Task<SKBitmap> RenderAsync(EditorProject project, double frame = 15)
        => await new TimelineFrameRenderer(new NullFrameSource())
            .RenderFrameAsync(project, frame, Width, Height);

    private static void AssertPixelNear(SKBitmap bitmap, int x, int y, int r, int g, int b, int tolerance = 2)
    {
        var p = bitmap.GetPixel(x, y);
        Assert.True(
            Math.Abs(p.Red - r) <= tolerance && Math.Abs(p.Green - g) <= tolerance && Math.Abs(p.Blue - b) <= tolerance,
            $"pixel ({x},{y}) = ({p.Red},{p.Green},{p.Blue}), expected near ({r},{g},{b})");
    }

    // ---- 無し＝従来一致 ----

    [Fact]
    public async Task NoTrackEffects_RendersClipColorsExactly()
    {
        var project = ProjectWith(new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } });
        using var frame = await RenderAsync(project);
        AssertPixelNear(frame, 80, 45, 255, 0, 0, 0);
        AssertPixelNear(frame, 0, 0, 255, 0, 0, 0);
    }

    [Fact]
    public async Task InactiveTrackEffect_AmountZero_PixelIdenticalToNoEffect()
    {
        // 量 0 で実質無効なエフェクトでもオフスクリーン経由になるが、
        // 不透明な合成結果のピクセルは従来と完全一致するはず。
        var plain = ProjectWith(new Track { Kind = TrackKind.Video, Clips = { Solid("#FFC82828") } });
        var withNoop = ProjectWith(new Track { Kind = TrackKind.Video, Clips = { Solid("#FFC82828") } });
        withNoop.Tracks[0].Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0 });
        using var a = await RenderAsync(plain);
        using var b = await RenderAsync(withNoop);
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
    }

    // ---- 有り＝合成結果へ一括で掛かる ----

    [Fact]
    public async Task TrackMonochrome_AppliesToCompositeOfTwoClipsInTrack()
    {
        // 同一トラックに赤（左寄せ）と青（右寄せ）の2クリップ。トラックの
        // モノクロは「合成後」に掛かるため、両方ともグレーになる。
        var track = new Track
        {
            Kind = TrackKind.Video,
            Clips = { Solid("#FFFF0000", positionX: -80), Solid("#FF0000FF", positionX: 80) }
        };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 1 });
        using var frame = await RenderAsync(ProjectWith(track));
        // モノクロの輝度：赤 = 0.213*255 ≈ 54、青 = 0.072*255 ≈ 18。
        AssertPixelNear(frame, 10, 45, 54, 54, 54, 3);
        AssertPixelNear(frame, 150, 45, 18, 18, 18, 3);
    }

    [Fact]
    public async Task TrackMonochrome_WithoutTrackEffect_ClipsKeepTheirColors()
    {
        var track = new Track
        {
            Kind = TrackKind.Video,
            Clips = { Solid("#FFFF0000", positionX: -80), Solid("#FF0000FF", positionX: 80) }
        };
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 10, 45, 255, 0, 0, 0);
        AssertPixelNear(frame, 150, 45, 0, 0, 255, 0);
    }

    [Fact]
    public async Task TrackEffect_DoesNotLeakIntoOtherTracks()
    {
        // 下のトラックの赤はモノクロにならず、上のトラックの青だけがグレーになる。
        var lower = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } };
        var upper = new Track { Kind = TrackKind.Video, Clips = { Solid("#FF0000FF", positionX: 80) } };
        upper.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 1 });
        using var frame = await RenderAsync(ProjectWith(lower, upper));
        AssertPixelNear(frame, 10, 45, 255, 0, 0, 0);   // 下トラックの赤そのまま。
        AssertPixelNear(frame, 150, 45, 18, 18, 18, 3); // 上トラックの青はモノクロ化。
    }

    [Fact]
    public async Task TrackLetterbox_DrawsBarsOverTrackComposite()
    {
        var track = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFFFFFF") } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Letterbox, Amount = 0.25 });
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 80, 2, 0, 0, 0, 0);        // 上の帯（25% = 22.5px）。
        AssertPixelNear(frame, 80, 45, 255, 255, 255, 0); // 中央は白のまま。
        AssertPixelNear(frame, 80, 88, 0, 0, 0, 0);       // 下の帯。
    }

    // ---- 適用順序：クリップ → トラック ----

    [Fact]
    public async Task Order_ClipEffectFirst_ThenTrackEffect()
    {
        // 色 (200,40,40)。クリップの Invert(1) → (55,215,215)。
        // 続くトラックの Solarize(0.5)（しきい値 127.5）→ 215 だけ反転して (55,40,40)。
        // 順序が逆なら (200,215,215) になるため、この値で順序を固定する。
        var clip = Solid("#FFC82828");
        clip.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 1 });
        var track = new Track { Kind = TrackKind.Video, Clips = { clip } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Solarize, Amount = 0.5 });
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 80, 45, 55, 40, 40, 2);
    }

    [Fact]
    public async Task Order_SameEffectsSwapped_GivesTheOtherResult()
    {
        // 対照：クリップに Solarize、トラックに Invert を付けると (200,215,215)。
        var clip = Solid("#FFC82828");
        clip.Effects.Add(new ClipEffect { Kind = EffectKind.Solarize, Amount = 0.5 });
        var track = new Track { Kind = TrackKind.Video, Clips = { clip } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 1 });
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 80, 45, 200, 215, 215, 2);
    }

    // ---- 安全性：空・クリップ無し・音声トラック ----

    [Fact]
    public async Task EmptyTrackWithEffects_RendersBackgroundOnly()
    {
        var track = new Track { Kind = TrackKind.Video };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Letterbox, Amount = 0.25 });
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 1 });
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 80, 45, 0, 0, 0, 0);
        AssertPixelNear(frame, 80, 2, 0, 0, 0, 0); // 帯も描かれない（描く対象が無い）。
    }

    [Fact]
    public async Task TrackWithEffects_ButNoActiveClipAtFrame_RendersBackgroundOnly()
    {
        var track = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFFFFFF", start: 100, duration: 60) } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Letterbox, Amount = 0.25 });
        using var frame = await RenderAsync(ProjectWith(track), frame: 15);
        AssertPixelNear(frame, 80, 45, 0, 0, 0, 0);
    }

    [Fact]
    public async Task AudioTrackEffects_AreIgnored()
    {
        // 音声トラックのエフェクトは映像を生まない（レターボックスが無から描かれない）。
        var audioTrack = new Track
        {
            Kind = TrackKind.Audio,
            Clips = { new Clip { Kind = ClipKind.Audio, SourcePath = "a.wav", StartFrame = 0, DurationFrames = 300 } }
        };
        audioTrack.Effects.Add(new ClipEffect { Kind = EffectKind.Letterbox, Amount = 0.25 });
        using var frame = await RenderAsync(ProjectWith(audioTrack));
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                Assert.Equal(new SKColor(0, 0, 0), frame.GetPixel(x, y));
    }

    [Fact]
    public async Task InvisibleTrackWithEffects_DrawsNothing()
    {
        var track = new Track { Kind = TrackKind.Video, IsVisible = false, Clips = { Solid("#FFFFFFFF") } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 1 });
        using var frame = await RenderAsync(ProjectWith(track));
        AssertPixelNear(frame, 80, 45, 0, 0, 0, 0);
    }

    // ---- 評価・保存 ----

    [Fact]
    public void Evaluate_StatesCarryTheirTrack()
    {
        var track = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } };
        var project = ProjectWith(track);
        var states = TimelineEvaluator.EvaluateProject(project, 15);
        var state = Assert.Single(states);
        Assert.Same(track, state.Track);
        Assert.Same(track.Effects, TimelineEvaluator.EvaluateTrackEffects(track));
    }

    [Fact]
    public void Serialize_RoundTrip_PreservesTrackEffects()
    {
        var track = new Track { Kind = TrackKind.Video, Name = "V1", Clips = { Solid("#FFFF0000") } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Blur, Amount = 12, Radius = 3 });
        track.Effects.Add(new ClipEffect { Kind = EffectKind.ToneCurve, Amount = 0.5, Radius = -0.25, Midtones = 0.75 });
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(ProjectWith(track)));
        var restoredTrack = Assert.Single(restored.Tracks);
        Assert.Equal(2, restoredTrack.Effects.Count);
        Assert.Equal(EffectKind.Blur, restoredTrack.Effects[0].Kind);
        Assert.Equal(12, restoredTrack.Effects[0].Amount);
        Assert.Equal(3, restoredTrack.Effects[0].Radius);
        Assert.Equal(EffectKind.ToneCurve, restoredTrack.Effects[1].Kind);
        Assert.Equal(0.75, restoredTrack.Effects[1].Midtones);
    }

    [Fact]
    public void Deserialize_OldProjectWithoutTrackEffects_LoadsWithEmptyEffects()
    {
        // 旧プロジェクト相当：Track に Effects 項目が無い JSON。
        var project = ProjectWith(new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } });
        var json = ProjectStore.Serialize(project);
        var root = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        root["Tracks"]![0]!.AsObject().Remove("Effects");
        var restored = ProjectStore.Deserialize(root.ToJsonString());
        Assert.Empty(Assert.Single(restored.Tracks).Effects);
    }

    [Fact]
    public void SaveLoad_TrackLutPath_IsRelativizedAndResolved()
    {
        using var dir = new TempDirectory();
        var lutPath = dir.File("grade.cube");
        File.WriteAllText(lutPath, "TITLE \"t\"\nLUT_3D_SIZE 2\n0 0 0\n1 1 1\n");
        var track = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Lut, Amount = 1, LutPath = lutPath });
        var project = ProjectWith(track);
        var projectPath = dir.File("p.veproj");
        ProjectStore.Save(projectPath, project);
        // 保存後もメモリ上のプロジェクトは絶対パスのまま（呼び出し元を変えない）。
        Assert.Equal(lutPath, project.Tracks[0].Effects[0].LutPath);
        var loaded = ProjectStore.Load(projectPath);
        Assert.Equal(lutPath, loaded.Tracks[0].Effects[0].LutPath);
    }

    [Fact]
    public void TrackClone_CopiesEffectsIndependently()
    {
        var track = new Track { Kind = TrackKind.Video, Clips = { Solid("#FFFF0000") } };
        track.Effects.Add(new ClipEffect { Kind = EffectKind.Blur, Amount = 5 });
        var clone = track.Clone();
        Assert.Single(clone.Effects);
        Assert.Equal(5, clone.Effects[0].Amount);
        clone.Effects[0].Amount = 99;
        Assert.Equal(5, track.Effects[0].Amount); // 元に影響しない。
    }
}
