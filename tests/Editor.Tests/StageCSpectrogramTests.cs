// 段階C・C1：スペクトログラムのテスト。
// 時間サンプリング方式（表示時点を右端とする過去 SpectrogramSeconds 分を
// 30列/秒で等間隔に刻み、各列の中心時刻のスペクトルを並べる）が決定的であること、
// エネルギーのある周波数帯の行にだけピクセルが立つこと、時間とともに周波数が
// 変わる信号で模様が移動すること、クリップ開始直後・終了位置の境界を検証する。
// 実プロバイダ（AudioBandEnergyProvider）＋合成サイン波 WAV の実経路テストも含む。

using System.Text;
using Editor.Audio;
using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>スペクトログラム（VisualizationKind.Spectrogram / VisualizationRenderer.BuildSpectrogramBitmap）のテスト。</summary>
public sealed class StageCSpectrogramTests
{
    private const int Fps = 30;

    /// <summary>時刻で決まる帯域列を返す偽プロバイダ。スペクトログラムの列サンプリングだけを検証する。</summary>
    private sealed class SyntheticProvider : IAudioVisualizationProvider
    {
        public bool Analyzed { get; set; } = true;
        public required Func<double, int, double[]> BandsFor { get; init; }

        public bool IsAnalyzed(string clipId) => Analyzed;

        public double[] GetSpectrumBands(string clipId, double timeSeconds, int bandCount,
            double lowHz, double highHz, bool logarithmic)
            => BandsFor(timeSeconds, bandCount);

        public (float[] Left, float[] Right) GetStereoWindow(string clipId, double timeSeconds, double windowSeconds)
            => (Array.Empty<float>(), Array.Empty<float>());
    }

    private static Clip MakeSource(long durationFrames = 900)
        => new()
        {
            Id = "src1",
            Kind = ClipKind.Audio,
            SourcePath = "music.wav",
            StartFrame = 0,
            DurationFrames = durationFrames
        };

    private static VisualizationSettings MakeSettings(double spectrogramSeconds = 2.0, int bandCount = 8)
        => new()
        {
            Kind = VisualizationKind.Spectrogram,
            SourceClipId = "src1",
            ColorHex = "#FF0000",
            BandCount = bandCount,
            SpectrogramSeconds = spectrogramSeconds,
            Gain = 1.0
        };

    private static SKBitmap Build(
        VisualizationSettings settings, IAudioVisualizationProvider provider,
        Clip source, double sourceTime)
    {
        var bitmap = VisualizationRenderer.BuildSpectrogramBitmap(
            settings, provider, source, sourceTime, new SKColor(255, 0, 0, 255), Fps);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    // ---- 基本：エネルギー帯の行にだけ立つ ----

    [Fact]
    public void SingleBand_OnlyThatRowIsDrawn_InEveryColumn()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) =>
            {
                var bands = new double[count];
                bands[2] = 1.0; // 下から3番目の帯域だけにエネルギー。
                return bands;
            }
        };
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 10.0);

        Assert.Equal(60, bitmap.Width);  // 2秒 × 30列/秒
        Assert.Equal(8, bitmap.Height);  // BandCount 行
        var rowOfBand2 = 8 - 1 - 2;
        for (var c = 0; c < bitmap.Width; c++)
        {
            Assert.Equal(255, (int)bitmap.GetPixel(c, rowOfBand2).Alpha);
            Assert.Equal(255, (int)bitmap.GetPixel(c, rowOfBand2).Red);
            Assert.Equal(0, (int)bitmap.GetPixel(c, 0).Alpha); // 最高帯域の行は透明
            Assert.Equal(0, (int)bitmap.GetPixel(c, 7).Alpha); // 最低帯域の行は透明
        }
    }

    [Fact]
    public void ZeroEnergy_DrawsNothingButColumnsExist()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider { BandsFor = (_, count) => new double[count] };
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 10.0);

        // 列は取得できている（ビットマップは返る）が、全セル透明。
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
                Assert.Equal(0, (int)bitmap.GetPixel(x, y).Alpha);
    }

    [Fact]
    public void EmptyBandsEverywhere_ReturnsNull()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider { BandsFor = (_, _) => Array.Empty<double>() };
        var bitmap = VisualizationRenderer.BuildSpectrogramBitmap(
            settings, provider, MakeSource(), 10.0, new SKColor(255, 0, 0, 255), Fps);
        Assert.Null(bitmap);
    }

    // ---- 時間方向：周波数が変わると模様が移動する ----

    [Fact]
    public void Chirp_PeakRowMovesUpWithTime()
    {
        var settings = MakeSettings();
        // 時刻 8〜10 秒でピーク帯域が 0 → 7 へ単調に上がるチャープ状の信号。
        var provider = new SyntheticProvider
        {
            BandsFor = (t, count) =>
            {
                var bands = new double[count];
                var peak = Math.Clamp((int)((t - 8.0) * 4), 0, count - 1);
                bands[peak] = 1.0;
                return bands;
            }
        };
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 10.0);

        for (var c = 0; c < bitmap.Width; c++)
        {
            var columnTime = 8.0 + (c + 0.5) / 30.0;
            var peak = Math.Clamp((int)((columnTime - 8.0) * 4), 0, 7);
            var row = 7 - peak;
            Assert.Equal(255, (int)bitmap.GetPixel(c, row).Alpha);
            var otherRow = 7 - (peak + 3) % 8;
            Assert.Equal(0, (int)bitmap.GetPixel(c, otherRow).Alpha);
        }
        // 左端は最低帯域（最下行）、右端は最高帯域（最上行）にピークがある。
        Assert.Equal(255, (int)bitmap.GetPixel(0, 7).Alpha);
        Assert.Equal(255, (int)bitmap.GetPixel(59, 0).Alpha);
    }

    // ---- 境界：開始直後（過去区間が足りない）・終了位置 ----

    [Fact]
    public void NearSourceStart_ColumnsBeforeStartStayTransparent()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        // 素材内時刻 0.5 秒時点：窓は [-1.5, 0.5]。中心時刻が 0 未満の列は描かない。
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 0.5);

        // 列44の中心 = -1.5 + 44.5/30 = -0.0167（範囲外）、列45の中心 = 0.0167（範囲内）。
        for (var y = 0; y < bitmap.Height; y++)
        {
            Assert.Equal(0, (int)bitmap.GetPixel(0, y).Alpha);
            Assert.Equal(0, (int)bitmap.GetPixel(44, y).Alpha);
            Assert.Equal(255, (int)bitmap.GetPixel(45, y).Alpha);
            Assert.Equal(255, (int)bitmap.GetPixel(59, y).Alpha);
        }
    }

    [Fact]
    public void PastSourceEnd_ColumnsAfterEndStayTransparent()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        // 素材は 30 秒まで。素材内時刻 31 秒時点（範囲外の列が右側に出るケース）。
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 31.0);

        // 列29の中心 = 29 + 29.5/30 = 29.983（範囲内）、列30の中心 = 30.017（範囲外）。
        for (var y = 0; y < bitmap.Height; y++)
        {
            Assert.Equal(255, (int)bitmap.GetPixel(29, y).Alpha);
            Assert.Equal(0, (int)bitmap.GetPixel(30, y).Alpha);
            Assert.Equal(0, (int)bitmap.GetPixel(59, y).Alpha);
        }
    }

    [Fact]
    public void InPoint_ColumnsBeforeInPointStayTransparent()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        var source = MakeSource();
        source.InPointFrames = 60; // 素材内 2 秒から使用開始。
        // 素材内時刻 2.5 秒時点：窓は [0.5, 2.5]。中心時刻 2 未満の列は使用範囲外。
        using var bitmap = Build(settings, provider, source, sourceTime: 2.5);

        // 列44の中心 = 0.5 + 44.5/30 = 1.983（範囲外）、列45の中心 = 2.017（範囲内）。
        Assert.Equal(0, (int)bitmap.GetPixel(44, 0).Alpha);
        Assert.Equal(255, (int)bitmap.GetPixel(45, 0).Alpha);
    }

    // ---- 決定性・クランプ・ゲイン ----

    [Fact]
    public void Deterministic_SameFrameBuildsIdenticalBitmap()
    {
        var settings = MakeSettings();
        var provider = new SyntheticProvider
        {
            BandsFor = (t, count) => Enumerable.Range(0, count)
                .Select(b => Math.Abs(Math.Sin(t * 3 + b))).ToArray()
        };
        using var a = Build(settings, provider, MakeSource(), sourceTime: 7.25);
        using var b = Build(settings, provider, MakeSource(), sourceTime: 7.25);

        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Height, b.Height);
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
                Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
    }

    [Fact]
    public void Gain_ScalesAlpha()
    {
        var settings = MakeSettings();
        settings.Gain = 0.5;
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        using var bitmap = Build(settings, provider, MakeSource(), sourceTime: 10.0);
        // 255 × 0.5 = 127.5 → 128（四捨五入）。
        Assert.Equal(128, (int)bitmap.GetPixel(30, 0).Alpha);
    }

    [Theory]
    [InlineData(0.5, 15)]   // 下限 0.5 秒に丸める → 15列
    [InlineData(0.1, 15)]   // 範囲外（小）も下限へ
    [InlineData(2.0, 60)]
    [InlineData(30.0, 900)] // 上限 30 秒 → 900列
    [InlineData(100.0, 900)]
    public void SpectrogramSeconds_ClampedToColumnCount(double seconds, int expectedColumns)
    {
        var settings = MakeSettings(spectrogramSeconds: seconds);
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        using var bitmap = Build(settings, provider, MakeSource(3600), sourceTime: 60.0);
        Assert.Equal(expectedColumns, bitmap.Width);
    }

    [Fact]
    public void ClampSpectrogramSeconds_NaNAndBounds()
    {
        Assert.Equal(4.0, VisualizationSettings.ClampSpectrogramSeconds(double.NaN));
        Assert.Equal(0.5, VisualizationSettings.ClampSpectrogramSeconds(0));
        Assert.Equal(30.0, VisualizationSettings.ClampSpectrogramSeconds(31));
        Assert.Equal(4.0, VisualizationSettings.ClampSpectrogramSeconds(4.0));
        // セッターも非有限値を既定値に戻す。
        var settings = new VisualizationSettings { SpectrogramSeconds = double.PositiveInfinity };
        Assert.Equal(4.0, settings.SpectrogramSeconds);
    }

    [Fact]
    public void Settings_RoundTrip_PreservesSpectrogram()
    {
        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Video, "V1");
        var clip = new Clip
        {
            Kind = ClipKind.Visualization,
            StartFrame = 0,
            DurationFrames = 300,
            Visualization = new VisualizationSettings
            {
                Kind = VisualizationKind.Spectrogram,
                SourceClipId = "src1",
                SpectrogramSeconds = 7.5,
                BandCount = 48,
                Logarithmic = false
            }
        };
        track.Clips.Add(clip);

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var restoredClip = Assert.Single(Assert.Single(restored.Tracks).Clips);
        Assert.Equal(VisualizationKind.Spectrogram, restoredClip.Visualization!.Kind);
        Assert.Equal(7.5, restoredClip.Visualization.SpectrogramSeconds);
        Assert.Equal(48, restoredClip.Visualization.BandCount);
        Assert.False(restoredClip.Visualization.Logarithmic);
    }

    // ---- DrawClip 経由の描画 ----

    private static (EditorProject Project, Clip Viz) MakeDrawSetup(VisualizationSettings settings)
    {
        var project = new EditorProject { FrameRate = Fps };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.Add(MakeSource());
        var viz = new Clip
        {
            Kind = ClipKind.Visualization,
            StartFrame = 0,
            DurationFrames = 900,
            Visualization = settings
        };
        track.Clips.Add(viz);
        return (project, viz);
    }

    [Fact]
    public void DrawClip_Spectrogram_DrawsOnlyEnergyRowBand()
    {
        var settings = MakeSettings();
        var (project, viz) = MakeDrawSetup(settings);
        var provider = new SyntheticProvider
        {
            BandsFor = (_, count) =>
            {
                var bands = new double[count];
                bands[2] = 1.0;
                return bands;
            }
        };
        using var bitmap = new SKBitmap(120, 80);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var state = new EvaluatedClipState { Clip = viz, TimeSeconds = 10.0, Visualization = settings };

        VisualizationRenderer.DrawClip(canvas, viz, state, project, 300, 120, 80, provider);
        canvas.Flush();

        // 帯域2の行は画像行 5（上から）→ キャンバスでは y 50〜59 の帯。中央 x=60 で立つ。
        Assert.True(bitmap.GetPixel(60, 55).Alpha > 0);
        Assert.True(bitmap.GetPixel(60, 55).Red > 200);
        // 最高帯域の行（y 0〜9）と最低帯域の行（y 70〜79）は透明のまま。
        Assert.Equal(0, (int)bitmap.GetPixel(60, 5).Alpha);
        Assert.Equal(0, (int)bitmap.GetPixel(60, 75).Alpha);
    }

    [Fact]
    public void DrawClip_Spectrogram_NotAnalyzed_DrawsNothing()
    {
        var settings = MakeSettings();
        var (project, viz) = MakeDrawSetup(settings);
        var provider = new SyntheticProvider
        {
            Analyzed = false,
            BandsFor = (_, count) => Enumerable.Repeat(1.0, count).ToArray()
        };
        using var bitmap = new SKBitmap(120, 80);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var state = new EvaluatedClipState { Clip = viz, TimeSeconds = 10.0, Visualization = settings };

        VisualizationRenderer.DrawClip(canvas, viz, state, project, 300, 120, 80, provider);
        canvas.Flush();

        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
                Assert.Equal(0, (int)bitmap.GetPixel(x, y).Alpha);
    }

    // ---- 実プロバイダ＋合成信号（サイン波 WAV）の実経路 ----

    /// <summary>PCM16 モノラル WAV を書く。前半と後半で周波数を切り替える。</summary>
    private static string WriteTwoToneWav(string path, int sampleRate, double secondsPerTone,
        double firstHz, double secondHz)
    {
        var totalSamples = (int)(sampleRate * secondsPerTone * 2);
        var dataBytes = totalSamples * 2;
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // モノラル
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        var switchSample = (int)(sampleRate * secondsPerTone);
        for (var i = 0; i < totalSamples; i++)
        {
            var hz = i < switchSample ? firstHz : secondHz;
            var sample = (short)(Math.Sin(2 * Math.PI * hz * i / sampleRate) * 0.8 * short.MaxValue);
            writer.Write(sample);
        }
        return path;
    }

    [Fact]
    public void RealProvider_TwoToneSignal_PeakRowMovesWithTime()
    {
        using var temp = new TempDirectory();
        // 8000Hz サンプリング。前半 1.5 秒は 440Hz、後半 1.5 秒は 2000Hz。
        var path = WriteTwoToneWav(temp.File("twotone.wav"), 8000, 1.5, 440, 2000);

        var provider = new AudioBandEnergyProvider();
        provider.Precompute("src1", path, Fps);
        Assert.True(provider.IsAnalyzed("src1"));

        var source = new Clip
        {
            Id = "src1",
            Kind = ClipKind.Audio,
            SourcePath = path,
            StartFrame = 0,
            DurationFrames = 90 // 3 秒
        };
        var settings = new VisualizationSettings
        {
            Kind = VisualizationKind.Spectrogram,
            SourceClipId = "src1",
            ColorHex = "#FF0000",
            LowHz = 100,
            HighHz = 4000,
            BandCount = 8,
            Logarithmic = false, // 線形：帯域幅 487.5Hz。440Hz は帯域0、2000Hz は帯域3。
            SpectrogramSeconds = 2.0,
            Gain = 1.0
        };
        using var bitmap = Build(settings, provider, source, sourceTime: 2.5);

        var rowBand0 = 7; // 最低帯域は最下行
        var rowBand3 = 7 - 3;
        // 列10の中心時刻 = 0.5 + 10.5/30 = 0.85 秒（440Hz 区間）。
        Assert.True(bitmap.GetPixel(10, rowBand0).Alpha > 192,
            $"440Hz 区間で最低帯域の行に立つはず（実際 {bitmap.GetPixel(10, rowBand0).Alpha}）");
        Assert.True(bitmap.GetPixel(10, rowBand3).Alpha < 64,
            $"440Hz 区間で帯域3の行は立たないはず（実際 {bitmap.GetPixel(10, rowBand3).Alpha}）");
        // 列50の中心時刻 = 0.5 + 50.5/30 = 2.18 秒（2000Hz 区間）。
        Assert.True(bitmap.GetPixel(50, rowBand3).Alpha > 192,
            $"2000Hz 区間で帯域3の行に立つはず（実際 {bitmap.GetPixel(50, rowBand3).Alpha}）");
        Assert.True(bitmap.GetPixel(50, rowBand0).Alpha < 64,
            $"2000Hz 区間で最低帯域の行は立たないはず（実際 {bitmap.GetPixel(50, rowBand0).Alpha}）");
    }
}
