// 段階A（A3 可視化クリップへのエフェクト適用）の描画テスト。
// TimelineFrameRenderer（プレビュー・書き出し共通経路）で検証する。
// ・エフェクト無しは従来の直接描画とピクセル単位で一致すること
// ・量 0 のエフェクトでもピクセルが変わらないこと
// ・代表エフェクト（反転・モノクロ・明るさ・ブラー）でピクセルが期待通り変わること
// ・エフェクト量のキーフレームが可視化でも評価されること
// ・保存→読込でエフェクト付き可視化クリップが往復すること

using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>段階A：可視化クリップ＋エフェクトの描画テスト。</summary>
public sealed class StageAVisualizationEffectTests
{
    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int width,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    private sealed class FakeVisualizationProvider : IAudioVisualizationProvider
    {
        public bool IsAnalyzed(string clipId) => true;
        public double[] GetSpectrumBands(string clipId, double timeSeconds, int bandCount,
            double lowHz, double highHz, bool logarithmic)
            => new[] { 1.0, 0.5, 0.25, 0.0 };
        public (float[] Left, float[] Right) GetStereoWindow(string clipId, double timeSeconds, double windowSeconds)
            => (Enumerable.Range(0, 200).Select(i => (float)Math.Sin(i * 0.2)).ToArray(),
                Enumerable.Range(0, 200).Select(i => (float)Math.Cos(i * 0.2)).ToArray());
    }

    private const int Size = 120;

    /// <summary>赤いスペクトル可視化クリップ＋音源を持つプロジェクトを作る。</summary>
    private static (EditorProject Project, Clip Viz) MakeProject(Action<Clip>? configure = null)
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "ビデオ 1");
        var source = new Clip
        {
            Id = "src1",
            Kind = ClipKind.Audio,
            SourcePath = "music.wav",
            StartFrame = 0,
            DurationFrames = 300
        };
        var viz = new Clip
        {
            Name = "スペクトル",
            Kind = ClipKind.Visualization,
            StartFrame = 0,
            DurationFrames = 300,
            Visualization = new VisualizationSettings
            {
                Kind = VisualizationKind.Spectrum,
                SourceClipId = "src1",
                ColorHex = "#FF0000"
            }
        };
        configure?.Invoke(viz);
        track.Clips.Add(source);
        track.Clips.Add(viz);
        return (project, viz);
    }

    private static async Task<SKBitmap> RenderAsync(EditorProject project, long frame = 150)
    {
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), visualizationProvider: new FakeVisualizationProvider());
        return await renderer.RenderFrameAsync(project, frame, Size, Size);
    }

    /// <summary>従来経路（VisualizationRenderer.DrawClip を黒背景へ直接）で描いた基準画像。</summary>
    private static SKBitmap RenderDirectBaseline(EditorProject project, Clip viz, long frame = 150)
    {
        var bitmap = new SKBitmap(Size, Size);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        var state = TimelineEvaluator.EvaluateProject(project, frame)
            .Single(s => s.Clip == viz);
        VisualizationRenderer.DrawClip(canvas, viz, state, project, frame, Size, Size,
            new FakeVisualizationProvider());
        canvas.Flush();
        return bitmap;
    }

    private static void AssertPixelsEqual(SKBitmap a, SKBitmap b)
    {
        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Height, b.Height);
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
                Assert.True(a.GetPixel(x, y) == b.GetPixel(x, y),
                    $"ピクセル ({x},{y}) が一致しません：{a.GetPixel(x, y)} vs {b.GetPixel(x, y)}");
    }

    private static int CountNonBlack(SKBitmap bitmap)
    {
        var count = 0;
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                var p = bitmap.GetPixel(x, y);
                if (p.Red > 0 || p.Green > 0 || p.Blue > 0)
                    count++;
            }
        return count;
    }

    // スペクトルの1本目の棒の内側（帯域値 1.0、高さ最大）。基準描画で赤になる座標。
    private static readonly (int X, int Y) BarPixel = (10, 110);

    [Fact]
    public async Task NoEffect_MatchesLegacyDirectDrawExactly()
    {
        var (project, viz) = MakeProject();
        using var rendered = await RenderAsync(project);
        using var baseline = RenderDirectBaseline(project, viz);
        Assert.True(CountNonBlack(baseline) > 0); // 基準自体が描けていること
        AssertPixelsEqual(baseline, rendered);
    }

    [Fact]
    public async Task ZeroAmountEffect_DoesNotChangePixels()
    {
        var (project, viz) = MakeProject(c =>
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 0 }));
        using var rendered = await RenderAsync(project);
        using var baseline = RenderDirectBaseline(project, viz);
        AssertPixelsEqual(baseline, rendered);
    }

    [Fact]
    public async Task InvertEffect_InvertsVisualizationColor()
    {
        var (project, _) = MakeProject(c =>
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 1 }));
        using var rendered = await RenderAsync(project);
        var p = rendered.GetPixel(BarPixel.X, BarPixel.Y);
        // 赤 (255,0,0) の反転はシアン (0,255,255)。
        Assert.Equal(0, p.Red);
        Assert.Equal(255, p.Green);
        Assert.Equal(255, p.Blue);
    }

    [Fact]
    public async Task MonochromeEffect_MakesBarGray()
    {
        var (project, _) = MakeProject(c =>
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 1 }));
        using var rendered = await RenderAsync(project);
        var p = rendered.GetPixel(BarPixel.X, BarPixel.Y);
        Assert.Equal(p.Red, p.Green);
        Assert.Equal(p.Green, p.Blue);
        // 赤の輝度は 0 でも 255 でもない中間値になる。
        Assert.InRange(p.Red, 40, 120);
    }

    [Fact]
    public async Task BrightnessCorrection_AppliesToVisualization()
    {
        var (project, _) = MakeProject(c =>
        {
            c.Visualization!.ColorHex = "#7F0000"; // 暗い赤
            c.Brightness = 0.5;
        });
        using var rendered = await RenderAsync(project);
        var p = rendered.GetPixel(BarPixel.X, BarPixel.Y);
        // 明るさは全チャンネルへの加算（映像クリップと同じ色調補正）：
        // R: 127 + 0.5*255 ≒ 254、G/B: 0 + 0.5*255 ≒ 127。
        // 補正が効いていなければ R=127・G=0 のままになる。
        Assert.True(p.Red >= 250, $"Red={p.Red}");
        Assert.InRange(p.Green, 118, 136);
        Assert.Equal(p.Green, p.Blue);
    }

    [Fact]
    public async Task BlurEffect_SpreadsBarPixels()
    {
        var (plainProject, _) = MakeProject();
        using var plain = await RenderAsync(plainProject);
        var (blurProject, _) = MakeProject(c =>
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Blur, Amount = 8 }));
        using var blurred = await RenderAsync(blurProject);
        // ぼかしで棒の外側へ色が広がるため、非黒ピクセルが増える。
        Assert.True(CountNonBlack(blurred) > CountNonBlack(plain),
            $"blur={CountNonBlack(blurred)} plain={CountNonBlack(plain)}");
    }

    [Fact]
    public async Task EffectKeyframe_IsEvaluatedForVisualization()
    {
        var (project, _) = MakeProject(c =>
        {
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 0 });
            var track = c.EnsureTrack(ClipEffect.KeyframeParameterName(EffectKind.Invert, isAmount: true));
            track.AddKeyframe(new Keyframe(0, 0));
            track.AddKeyframe(new Keyframe(300, 1));
        });
        using var rendered = await RenderAsync(project, frame: 150);
        var p = rendered.GetPixel(BarPixel.X, BarPixel.Y);
        // フレーム150はキーフレーム区間の中央 → 反転量 0.5。
        // 赤 (255,0,0) は (127,127,127) 付近になる。
        Assert.InRange(p.Red, 105, 150);
        Assert.InRange(p.Green, 105, 150);
        Assert.InRange(p.Blue, 105, 150);
    }

    [Fact]
    public async Task EchoEffect_RendersWithoutErrorAndDraws()
    {
        var (project, _) = MakeProject(c =>
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Echo, Amount = 0.6, Radius = 2 }));
        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), visualizationProvider: new FakeVisualizationProvider());
        using var first = await renderer.RenderFrameAsync(project, 150, Size, Size);
        using var second = await renderer.RenderFrameAsync(project, 151, Size, Size);
        Assert.True(CountNonBlack(first) > 0);
        Assert.True(CountNonBlack(second) > 0);
    }

    [Fact]
    public async Task WaveformVisualization_WithInvertEffect_InvertsColor()
    {
        var (project, viz) = MakeProject(c =>
        {
            c.Visualization!.Kind = VisualizationKind.Waveform;
            c.Visualization.ColorHex = "#00FF00"; // 緑の波形
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 1 });
        });
        using var rendered = await RenderAsync(project);
        // 反転で緑 (0,255,0) はマゼンタ (255,0,255) になる。波形線上のピクセルを探す。
        var found = false;
        for (var y = 0; y < Size && !found; y++)
            for (var x = 0; x < Size; x++)
            {
                var p = rendered.GetPixel(x, y);
                if (p.Red > 200 && p.Green < 60 && p.Blue > 200)
                {
                    found = true;
                    break;
                }
            }
        Assert.True(found, "反転後のマゼンタの波形ピクセルが見つかりません");
        Assert.NotNull(viz);
    }

    [Fact]
    public void RoundTrip_VisualizationClipWithEffect_PreservedExactly()
    {
        var (project, viz) = MakeProject(c =>
        {
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.75, Radius = 3 });
            c.Effects.Add(new ClipEffect { Kind = EffectKind.Blur, Amount = 12 });
            var track = c.EnsureTrack(ClipEffect.KeyframeParameterName(EffectKind.Monochrome, isAmount: true));
            track.AddKeyframe(new Keyframe(10, 0.25));
            track.AddKeyframe(new Keyframe(90, 1.0));
        });

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var restoredClip = Assert.Single(Assert.Single(restored.Tracks).Clips, c => c.Kind == ClipKind.Visualization);

        Assert.Equal(viz.Id, restoredClip.Id);
        Assert.NotNull(restoredClip.Visualization);
        Assert.Equal(VisualizationKind.Spectrum, restoredClip.Visualization!.Kind);
        Assert.Equal(2, restoredClip.Effects.Count);
        Assert.Equal(EffectKind.Monochrome, restoredClip.Effects[0].Kind);
        Assert.Equal(0.75, restoredClip.Effects[0].Amount);
        Assert.Equal(3, restoredClip.Effects[0].Radius);
        Assert.Equal(EffectKind.Blur, restoredClip.Effects[1].Kind);
        Assert.Equal(12, restoredClip.Effects[1].Amount);
        var kf = Assert.Single(restoredClip.KeyframeTracks,
            t => t.ParameterName == "Effect:Monochrome.Amount");
        Assert.Equal(2, kf.Keyframes.Count);
        Assert.Equal(10, kf.Keyframes[0].TimeFrames);
        Assert.Equal(0.25, kf.Keyframes[0].Value);
        Assert.Equal(90, kf.Keyframes[1].TimeFrames);
        Assert.Equal(1.0, kf.Keyframes[1].Value);
    }
}
