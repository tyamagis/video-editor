// 段階D・D1（パーティクル）のテスト。
// 決定性が要：同じフレームは描く順序・回数に依らず同一ピクセルになること、
// シードで模様が変わること、寿命を越えた粒子が残らないこと、保存往復。
// テスト方針：合格するためのテストではなく不具合を洗い出すため、
// 境界（発生直後・寿命ちょうど・範囲外）を厳密な値で assert する。

using System.Text.Json.Nodes;
using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>パーティクル（ParticleModel / VisualizationKind.Particles）のテスト。</summary>
public sealed class ParticleTests
{
    private const int Width = 160;
    private const int Height = 90;

    private static VisualizationSettings Settings(Action<VisualizationSettings>? tweak = null)
    {
        var settings = new VisualizationSettings
        {
            Kind = VisualizationKind.Particles,
            SourceClipId = string.Empty,
            ColorHex = "#FF0000"
        };
        tweak?.Invoke(settings);
        return settings;
    }

    // ---- モデル：決定性と不変条件 ----

    [Fact]
    public void Compute_SameInputs_Twice_ExactlyEqual()
    {
        var settings = Settings();
        var first = ParticleModel.Compute(settings, 1.234, Width, Height, 0.3);
        var second = ParticleModel.Compute(settings, 1.234, Width, Height, 0.3);
        Assert.NotEmpty(first);
        Assert.Equal(first, second); // record struct の値一致（全フィールド完全一致）。
    }

    [Fact]
    public void Compute_AtTimeZero_OnlyParticleZeroWithZeroAlpha()
    {
        var particles = ParticleModel.Compute(Settings(), 0.0, Width, Height, 0);
        var only = Assert.Single(particles);
        Assert.Equal(0, only.Index);
        Assert.Equal(0.0, only.BirthSeconds);
        Assert.Equal(0.0, only.AgeSeconds);
        Assert.Equal(0.0, only.Alpha); // 生まれた瞬間は透明（サインカーブの始点）。
        Assert.Equal(Height / 2.0, only.Y); // 発生源は下端中央。
        Assert.Equal(0.0, only.X);
    }

    [Fact]
    public void Compute_NegativeTime_IsEmpty()
        => Assert.Empty(ParticleModel.Compute(Settings(), -0.001, Width, Height, 0));

    [Fact]
    public void Compute_NaNTime_IsEmpty()
        => Assert.Empty(ParticleModel.Compute(Settings(), double.NaN, Width, Height, 0));

    [Fact]
    public void Compute_AllParticles_SatisfyInvariants()
    {
        var settings = Settings(s => { s.ParticleRate = 120; s.ParticleLifetimeSeconds = 2.0; });
        var particles = ParticleModel.Compute(settings, 7.77, Width, Height, 0.5);
        Assert.NotEmpty(particles);
        long previousIndex = -1;
        foreach (var p in particles)
        {
            Assert.True(p.Index > previousIndex, "番号は昇順");
            previousIndex = p.Index;
            // 発生時刻は番号 ÷ 発生量ちょうど（解析モデルの定義）。
            Assert.Equal(p.Index / 120.0, p.BirthSeconds, 12);
            Assert.Equal(7.77 - p.BirthSeconds, p.AgeSeconds, 12);
            // 寿命内であること（越えた粒子は残らない）。
            Assert.InRange(p.AgeSeconds, 0, p.LifetimeSeconds);
            Assert.True(p.AgeSeconds < p.LifetimeSeconds);
            // 個体寿命は基本寿命 × [0.7, 1.3]。
            Assert.InRange(p.LifetimeSeconds, 2.0 * 0.7 - 1e-12, 2.0 * 1.3 + 1e-12);
            Assert.InRange(p.Alpha, 0, 1);
            Assert.True(p.Radius > 0);
        }
    }

    [Fact]
    public void Compute_LongAfterStart_NoParticleOlderThanMaxLifetime()
    {
        var settings = Settings(s => s.ParticleLifetimeSeconds = 1.5);
        var particles = ParticleModel.Compute(settings, 100.0, Width, Height, 0);
        Assert.NotEmpty(particles);
        foreach (var p in particles)
        {
            Assert.True(p.AgeSeconds < 1.5 * 1.3, $"age {p.AgeSeconds}");
            Assert.True(p.BirthSeconds > 100.0 - 1.5 * 1.3);
        }
    }

    [Fact]
    public void Compute_SteadyState_CountNearRateTimesMeanLifetime()
    {
        // 定常状態の生存数は 発生量 × 平均寿命（= 基本寿命）≈ 90 × 1.5 = 135 の近傍。
        var particles = ParticleModel.Compute(Settings(), 10.0, Width, Height, 0);
        Assert.InRange(particles.Count, 100, 170);
    }

    [Fact]
    public void Compute_DifferentSeed_DifferentPattern()
    {
        var a = ParticleModel.Compute(Settings(s => s.ParticleSeed = 1), 1.0, Width, Height, 0);
        var b = ParticleModel.Compute(Settings(s => s.ParticleSeed = 2), 1.0, Width, Height, 0);
        Assert.Equal(a.Count, b.Count); // 発生の枠組みは同じ。
        Assert.NotEqual(a, b);          // 中身（軌道・大きさ）が変わる。
    }

    [Fact]
    public void Compute_ZeroSpeedZeroGravity_AllAtEmitter()
    {
        var settings = Settings(s => { s.ParticleSpeed = 0; s.ParticleGravity = 0; });
        var particles = ParticleModel.Compute(settings, 1.0, Width, Height, 0);
        Assert.NotEmpty(particles);
        foreach (var p in particles)
        {
            Assert.Equal(0.0, p.X, 12);
            Assert.Equal(Height / 2.0, p.Y, 12);
        }
    }

    [Fact]
    public void Compute_GravityChangesTrajectory_NotBirthOrLifetime()
    {
        var noGravity = ParticleModel.Compute(
            Settings(s => s.ParticleGravity = 0), 1.0, Width, Height, 0);
        var gravity = ParticleModel.Compute(
            Settings(s => s.ParticleGravity = 2000), 1.0, Width, Height, 0);
        Assert.Equal(noGravity.Count, gravity.Count);
        var differs = false;
        for (var i = 0; i < noGravity.Count; i++)
        {
            Assert.Equal(noGravity[i].Index, gravity[i].Index);
            Assert.Equal(noGravity[i].BirthSeconds, gravity[i].BirthSeconds, 12);
            Assert.Equal(noGravity[i].LifetimeSeconds, gravity[i].LifetimeSeconds, 12);
            Assert.Equal(noGravity[i].X, gravity[i].X, 12); // 横は重力に依らない。
            if (Math.Abs(noGravity[i].Y - gravity[i].Y) > 1e-9)
                differs = true;
            Assert.True(gravity[i].Y >= noGravity[i].Y); // 正の重力は下向き。
        }
        Assert.True(differs);
    }

    [Fact]
    public void Compute_EnergyScalesRadiusOnly_ByExactRatio()
    {
        var quiet = ParticleModel.Compute(Settings(), 1.0, Width, Height, 0.0);
        var loud = ParticleModel.Compute(Settings(), 1.0, Width, Height, 1.0);
        Assert.Equal(quiet.Count, loud.Count);
        for (var i = 0; i < quiet.Count; i++)
        {
            Assert.Equal(quiet[i].X, loud[i].X, 12);
            Assert.Equal(quiet[i].Y, loud[i].Y, 12);
            // 大きさ係数 (0.75 + 0.5e)：e=1 と e=0 の比は 1.25 / 0.75 ちょうど。
            Assert.Equal(quiet[i].Radius * (1.25 / 0.75), loud[i].Radius, 9);
        }
    }

    [Fact]
    public void Compute_HugeRateAndLifetime_CappedAtMaxAlive()
    {
        var settings = Settings(s => { s.ParticleRate = 1000; s.ParticleLifetimeSeconds = 10; });
        var particles = ParticleModel.Compute(settings, 50.0, Width, Height, 0);
        Assert.True(particles.Count <= ParticleModel.MaxAliveParticles,
            $"count {particles.Count}");
        Assert.True(particles.Count > 1000); // 間引きでも十分な数が残る。
    }

    [Fact]
    public void Compute_RateZero_ClampedToOnePerSecond()
    {
        // 発生量 0 はクランプで 1/秒 になる：0.5 秒時点では粒子 0 だけ。
        var particles = ParticleModel.Compute(
            Settings(s => s.ParticleRate = 0), 0.5, Width, Height, 0);
        var only = Assert.Single(particles);
        Assert.Equal(0, only.Index);
    }

    [Fact]
    public void Compute_NaNRate_FallsBackToDefault90()
    {
        var withNaN = ParticleModel.Compute(
            Settings(s => s.ParticleRate = double.NaN), 1.0, Width, Height, 0);
        var withDefault = ParticleModel.Compute(Settings(), 1.0, Width, Height, 0);
        Assert.Equal(withDefault, withNaN);
    }

    // ---- 描画：TimelineFrameRenderer 経由（プレビュー・書き出し共通経路） ----

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int maxWidth,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    private static EditorProject ParticleProject(Action<VisualizationSettings>? tweak = null, long start = 30, long duration = 300)
    {
        var project = new EditorProject { Width = Width, Height = Height, FrameRate = 30 };
        var settings = Settings(tweak);
        var clip = new Clip
        {
            Kind = ClipKind.Visualization,
            StartFrame = start,
            DurationFrames = duration,
            Visualization = settings
        };
        project.Tracks.Add(new Track { Kind = TrackKind.Video, Clips = { clip } });
        return project;
    }

    private static bool BitmapsIdentical(SKBitmap a, SKBitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            return false;
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                    return false;
        return true;
    }

    private static int NonBlackPixels(SKBitmap bitmap)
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

    [Fact]
    public async Task Render_WithoutAudioSource_DrawsParticles()
    {
        // 音源なし・解析プロバイダなしでも描ける（音は大きさの駆動だけ）。
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        using var frame = await renderer.RenderFrameAsync(ParticleProject(), 75, Width, Height);
        Assert.True(NonBlackPixels(frame) > 20, $"pixels {NonBlackPixels(frame)}");
    }

    [Fact]
    public async Task Render_SameFrameTwice_PixelIdentical_AndAfterSeekingAwayAndBack()
    {
        var project = ParticleProject();
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        using var first = await renderer.RenderFrameAsync(project, 75, Width, Height);
        using var other = await renderer.RenderFrameAsync(project, 200, Width, Height);
        using var second = await renderer.RenderFrameAsync(project, 75, Width, Height);
        using var freshRendererFrame = await new TimelineFrameRenderer(new NullFrameSource())
            .RenderFrameAsync(project, 75, Width, Height);
        Assert.True(BitmapsIdentical(first, second), "同じフレームの再描画が一致しない");
        Assert.True(BitmapsIdentical(first, freshRendererFrame), "別インスタンスでも一致しない");
        Assert.False(BitmapsIdentical(first, other), "別フレームは違う絵のはず");
    }

    [Fact]
    public async Task Render_DifferentSeed_DifferentPixels()
    {
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        using var a = await renderer.RenderFrameAsync(
            ParticleProject(s => s.ParticleSeed = 1), 75, Width, Height);
        using var b = await renderer.RenderFrameAsync(
            ParticleProject(s => s.ParticleSeed = 999), 75, Width, Height);
        Assert.False(BitmapsIdentical(a, b));
    }

    [Fact]
    public async Task Render_OutsideClipRange_DrawsNothing()
    {
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        var project = ParticleProject(); // 30〜330 フレーム。
        using var before = await renderer.RenderFrameAsync(project, 0, Width, Height);
        using var after = await renderer.RenderFrameAsync(project, 400, Width, Height);
        Assert.Equal(0, NonBlackPixels(before));
        Assert.Equal(0, NonBlackPixels(after));
    }

    [Fact]
    public async Task Render_AfterAllParticlesDied_DrawsNothing_ThenNextBirthDraws()
    {
        // 発生 1/秒・寿命 0.1 秒：発生から 0.5 秒経った時点では全粒子が寿命切れ。
        var project = ParticleProject(s =>
        {
            s.ParticleRate = 1;
            s.ParticleLifetimeSeconds = 0.1;
            s.ParticleSpeed = 300;
            s.ParticleSize = 10;
        }, start: 0);
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        // ローカル 5.5 秒（フレーム 165）：直近の発生は 5.0 秒で age=0.5 > 寿命最大 0.13。
        using var dead = await renderer.RenderFrameAsync(project, 165, Width, Height);
        Assert.Equal(0, NonBlackPixels(dead));
        // ローカル 5.05 秒相当はフレーム非整数になるため DrawClip 経由で確認する代わりに
        // モデルで生存を確認する（age 0.05 < 寿命最小 0.07 が保証される）。
        var alive = ParticleModel.Compute(project.Tracks[0].Clips[0].Visualization!, 5.05, Width, Height, 0);
        Assert.NotEmpty(alive);
    }

    [Fact]
    public async Task Render_WithAudioEnergy_ParticlesGrow()
    {
        // 音源あり（解析済み・全帯域エネルギー 1）では energy=0 のときより
        // 描画ピクセルが増える（粒子が大きくなる）。
        var withAudio = ParticleProject();
        var source = new Clip
        {
            Id = "src1",
            Kind = ClipKind.Audio,
            SourcePath = "music.wav",
            StartFrame = 0,
            DurationFrames = 600
        };
        withAudio.Tracks[0].Clips[0].Visualization!.SourceClipId = "src1";
        withAudio.Tracks.Add(new Track { Kind = TrackKind.Audio, Clips = { source } });

        var renderer = new TimelineFrameRenderer(
            new NullFrameSource(), visualizationProvider: new FakeVisualizationProvider());
        using var loud = await renderer.RenderFrameAsync(withAudio, 75, Width, Height);
        var silentRenderer = new TimelineFrameRenderer(new NullFrameSource());
        using var silent = await silentRenderer.RenderFrameAsync(ParticleProject(), 75, Width, Height);
        Assert.True(NonBlackPixels(loud) > NonBlackPixels(silent),
            $"loud {NonBlackPixels(loud)} <= silent {NonBlackPixels(silent)}");
    }

    private sealed class FakeVisualizationProvider : IAudioVisualizationProvider
    {
        public bool IsAnalyzed(string clipId) => true;
        public double[] GetSpectrumBands(string clipId, double timeSeconds, int bandCount,
            double lowHz, double highHz, bool logarithmic)
            => Enumerable.Repeat(1.0, bandCount).ToArray();
        public (float[] Left, float[] Right) GetStereoWindow(
            string clipId, double timeSeconds, double windowSeconds)
            => (Array.Empty<float>(), Array.Empty<float>());
    }

    // ---- 保存往復 ----

    [Fact]
    public void Serialize_RoundTrip_PreservesParticleSettings()
    {
        var project = ParticleProject(s =>
        {
            s.ParticleSeed = 777;
            s.ParticleRate = 42;
            s.ParticleLifetimeSeconds = 2.5;
            s.ParticleSpeed = 333;
            s.ParticleGravity = -120;
            s.ParticleSize = 9;
        });
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var viz = Assert.Single(Assert.Single(restored.Tracks).Clips).Visualization!;
        Assert.Equal(VisualizationKind.Particles, viz.Kind);
        Assert.Equal(777, viz.ParticleSeed);
        Assert.Equal(42, viz.ParticleRate);
        Assert.Equal(2.5, viz.ParticleLifetimeSeconds);
        Assert.Equal(333, viz.ParticleSpeed);
        Assert.Equal(-120, viz.ParticleGravity);
        Assert.Equal(9, viz.ParticleSize);
    }

    [Fact]
    public void Deserialize_WithoutParticleFields_UsesDefaults()
    {
        // 旧プロジェクト相当：JSON からパーティクル項目を取り除いても既定値で開ける。
        var json = ProjectStore.Serialize(ParticleProject(s => s.ParticleSeed = 555));
        var root = JsonNode.Parse(json)!.AsObject();
        var viz = root["Tracks"]![0]!["Clips"]![0]!["Visualization"]!.AsObject();
        foreach (var key in viz.Select(p => p.Key).Where(k => k.StartsWith("Particle")).ToList())
            viz.Remove(key);
        var restored = ProjectStore.Deserialize(root.ToJsonString());
        var restoredViz = Assert.Single(Assert.Single(restored.Tracks).Clips).Visualization!;
        var defaults = new VisualizationSettings();
        Assert.Equal(defaults.ParticleSeed, restoredViz.ParticleSeed);
        Assert.Equal(defaults.ParticleRate, restoredViz.ParticleRate);
        Assert.Equal(defaults.ParticleLifetimeSeconds, restoredViz.ParticleLifetimeSeconds);
        Assert.Equal(defaults.ParticleSpeed, restoredViz.ParticleSpeed);
        Assert.Equal(defaults.ParticleGravity, restoredViz.ParticleGravity);
        Assert.Equal(defaults.ParticleSize, restoredViz.ParticleSize);
    }

    [Fact]
    public void Clamps_ParticleParameters()
    {
        Assert.Equal(1, VisualizationSettings.ClampParticleRate(0));
        Assert.Equal(1000, VisualizationSettings.ClampParticleRate(1e9));
        Assert.Equal(90, VisualizationSettings.ClampParticleRate(double.NaN));
        Assert.Equal(0.1, VisualizationSettings.ClampParticleLifetimeSeconds(0));
        Assert.Equal(10, VisualizationSettings.ClampParticleLifetimeSeconds(99));
        Assert.Equal(0, VisualizationSettings.ClampParticleSpeed(-5));
        Assert.Equal(1000, VisualizationSettings.ClampParticleSpeed(2000));
        Assert.Equal(-2000, VisualizationSettings.ClampParticleGravity(-9999));
        Assert.Equal(2000, VisualizationSettings.ClampParticleGravity(9999));
        Assert.Equal(0.5, VisualizationSettings.ClampParticleSize(0));
        Assert.Equal(40, VisualizationSettings.ClampParticleSize(100));
    }
}
