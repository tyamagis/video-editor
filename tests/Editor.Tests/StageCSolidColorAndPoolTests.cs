// 段階C・C2（単色背景クリップ）と C3（素材プールの永続化）のテスト。
// C2：全面が指定色で塗られること、不透明度・色アルファ・変換・エフェクトの反映、
// 前景クリップとの合成順序、JSON 往復と旧プロジェクト互換。
// C3：保存→読込でプール項目が完全一致すること、空プール、旧形式（プール無し）、
// 存在しないファイルの素材、重複パスの扱い、相対パス化、テンプレートに含めないこと。

using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>単色背景クリップ（ClipKind.SolidColor）の描画・保存テスト。</summary>
public sealed class StageCSolidColorTests
{
    private const int W = 64;
    private const int H = 48;

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int maxWidth,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    private static Clip MakeSolid(string fillColorHex, long start = 0, long duration = 300)
        => new()
        {
            Kind = ClipKind.SolidColor,
            Name = "背景（単色）",
            FillColorHex = fillColorHex,
            StartFrame = start,
            DurationFrames = duration
        };

    private static async Task<SKBitmap> RenderAsync(EditorProject project, double frame = 0)
    {
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        return await renderer.RenderFrameAsync(project, frame, W, H);
    }

    private static EditorProject ProjectWith(params Clip[] clips)
    {
        var project = new EditorProject { Width = W, Height = H, FrameRate = 30 };
        var track = project.AddTrack(TrackKind.Video, "V1");
        track.Clips.AddRange(clips);
        return project;
    }

    [Fact]
    public async Task Render_FillsEntireFrameWithExactColor()
    {
        var project = ProjectWith(MakeSolid("#FF336699"));
        using var bitmap = await RenderAsync(project);

        var expected = new SKColor(0x33, 0x66, 0x99, 0xFF);
        Assert.Equal(expected, bitmap.GetPixel(0, 0));
        Assert.Equal(expected, bitmap.GetPixel(W - 1, 0));
        Assert.Equal(expected, bitmap.GetPixel(0, H - 1));
        Assert.Equal(expected, bitmap.GetPixel(W - 1, H - 1));
        Assert.Equal(expected, bitmap.GetPixel(W / 2, H / 2));
        // 全画素が指定色（全面を覆う）。
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
                Assert.Equal(expected, bitmap.GetPixel(x, y));
    }

    [Fact]
    public async Task Render_FollowsProjectResolution()
    {
        // 描画サイズ（＝プロジェクト解像度）が変わっても全面が塗られる。
        var project = ProjectWith(MakeSolid("#FF102030"));
        var renderer = new TimelineFrameRenderer(new NullFrameSource());
        using var bitmap = await renderer.RenderFrameAsync(project, 0, 100, 30);
        var expected = new SKColor(0x10, 0x20, 0x30, 0xFF);
        Assert.Equal(expected, bitmap.GetPixel(99, 29));
        Assert.Equal(expected, bitmap.GetPixel(50, 15));
    }

    [Fact]
    public async Task Render_OutsideClipRange_StaysBlack()
    {
        var project = ProjectWith(MakeSolid("#FF336699", start: 30, duration: 30));
        using var before = await RenderAsync(project, frame: 29);
        using var atEnd = await RenderAsync(project, frame: 60); // 終端は排他
        using var inside = await RenderAsync(project, frame: 30);

        Assert.Equal(SKColors.Black, before.GetPixel(32, 24));
        Assert.Equal(SKColors.Black, atEnd.GetPixel(32, 24));
        Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0xFF), inside.GetPixel(32, 24));
    }

    [Fact]
    public async Task Render_OpacityKeyframe_HalvesContributionOverBlackCanvas()
    {
        var clip = MakeSolid("#FF336699");
        clip.KeyframeTracks.Add(new KeyframeTrack
        {
            ParameterName = "Opacity",
            Keyframes = new List<Keyframe> { new(0, 0.5), new(10, 0.5) }
        });
        var project = ProjectWith(clip);
        using var bitmap = await RenderAsync(project);

        var pixel = bitmap.GetPixel(32, 24);
        // キャンバスは不透明な黒。不透明度 50% で重ねると寄与が半分になる
        // （各チャンネルが不透明時の約半分。画像クリップと同じ合成規則）。
        Assert.Equal(255, (int)pixel.Alpha);
        Assert.InRange((int)pixel.Red, 0x33 / 2 - 2, 0x33 / 2 + 2);
        Assert.InRange((int)pixel.Green, 0x66 / 2 - 2, 0x66 / 2 + 2);
        Assert.InRange((int)pixel.Blue, 0x99 / 2 - 2, 0x99 / 2 + 2);
    }

    [Fact]
    public async Task Render_FillColorAlpha_IsRespected()
    {
        // アルファ 128 の色で塗ると、不透明な同じ色の約半分の寄与になる。
        var project = ProjectWith(MakeSolid("#80336699"));
        using var bitmap = await RenderAsync(project);

        var pixel = bitmap.GetPixel(32, 24);
        Assert.Equal(255, (int)pixel.Alpha); // 下地の黒キャンバスが不透明なため
        Assert.InRange((int)pixel.Red, 0x33 / 2 - 2, 0x33 / 2 + 2);
        Assert.InRange((int)pixel.Green, 0x66 / 2 - 2, 0x66 / 2 + 2);
        Assert.InRange((int)pixel.Blue, 0x99 / 2 - 2, 0x99 / 2 + 2);
    }

    [Fact]
    public async Task Render_ScaleKeyframe_ShrinksCoverageToCenter()
    {
        var clip = MakeSolid("#FF336699");
        clip.KeyframeTracks.Add(new KeyframeTrack
        {
            ParameterName = "Scale",
            Keyframes = new List<Keyframe> { new(0, 0.5), new(10, 0.5) }
        });
        var project = ProjectWith(clip);
        using var bitmap = await RenderAsync(project);

        // 拡大率 0.5：中央は塗られ、四隅はキャンバスの黒のまま。
        Assert.Equal(new SKColor(0x33, 0x66, 0x99, 0xFF), bitmap.GetPixel(32, 24));
        Assert.Equal(SKColors.Black, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Black, bitmap.GetPixel(W - 1, H - 1));
    }

    [Fact]
    public async Task Render_InvertEffect_AppliesLikeOtherClips()
    {
        var clip = MakeSolid("#FF336699");
        clip.Effects.Add(new ClipEffect { Kind = EffectKind.Invert, Amount = 1.0 });
        var project = ProjectWith(clip);
        using var bitmap = await RenderAsync(project);

        var pixel = bitmap.GetPixel(32, 24);
        Assert.InRange((int)pixel.Red, 255 - 0x33 - 3, 255 - 0x33 + 3);
        Assert.InRange((int)pixel.Green, 255 - 0x66 - 3, 255 - 0x66 + 3);
        Assert.InRange((int)pixel.Blue, 255 - 0x99 - 3, 255 - 0x99 + 3);
        Assert.Equal(255, (int)pixel.Alpha);
    }

    [Fact]
    public async Task Render_ForegroundTrackDrawsOverBackground()
    {
        var project = new EditorProject { Width = W, Height = H, FrameRate = 30 };
        var bgTrack = project.AddTrack(TrackKind.Video, "背景");
        bgTrack.Clips.Add(MakeSolid("#FFFF0000")); // 赤い背景
        var fgTrack = project.AddTrack(TrackKind.Video, "前景");
        var fg = MakeSolid("#FF0000FF"); // 青
        fg.KeyframeTracks.Add(new KeyframeTrack
        {
            ParameterName = "Scale",
            Keyframes = new List<Keyframe> { new(0, 0.5), new(10, 0.5) }
        });
        fgTrack.Clips.Add(fg);

        using var bitmap = await RenderAsync(project);
        // 前景（上のトラック）が中央を覆い、背景はその外側に見える。
        Assert.Equal(new SKColor(0, 0, 0xFF, 0xFF), bitmap.GetPixel(32, 24));
        Assert.Equal(new SKColor(0xFF, 0, 0, 0xFF), bitmap.GetPixel(0, 0));
        Assert.Equal(new SKColor(0xFF, 0, 0, 0xFF), bitmap.GetPixel(W - 1, H - 1));
    }

    [Fact]
    public void RoundTrip_PreservesKindAndFillColor()
    {
        var project = ProjectWith(MakeSolid("#80112233"));
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var clip = Assert.Single(Assert.Single(restored.Tracks).Clips);
        Assert.Equal(ClipKind.SolidColor, clip.Kind);
        Assert.Equal("#80112233", clip.FillColorHex);
    }

    [Fact]
    public void OldProject_WithoutFillColor_LoadsAsBlack()
    {
        // FillColorHex 項目の無い v2 JSON（項目追加前の保存形式）。
        const string json = """
        {
          "Version": 2,
          "Name": "old",
          "Width": 64,
          "Height": 48,
          "FrameRate": 30,
          "Tracks": [
            {
              "Name": "V1",
              "Kind": 0,
              "Clips": [
                { "Name": "背景", "Kind": 5, "StartFrame": 0, "DurationFrames": 300 }
              ]
            }
          ]
        }
        """;
        var project = ProjectStore.LoadFromJson(json);
        var clip = Assert.Single(Assert.Single(project.Tracks).Clips);
        Assert.Equal(ClipKind.SolidColor, clip.Kind);
        Assert.Equal("#FF000000", clip.FillColorHex);
    }

    [Fact]
    public void Compatibility_SolidColorBelongsToVideoTrack()
    {
        Assert.Equal(TrackKind.Video, ClipTrackCompatibility.RequiredTrackKind(ClipKind.SolidColor));
        Assert.True(ClipTrackCompatibility.CanPlace(ClipKind.SolidColor, TrackKind.Video));
        Assert.False(ClipTrackCompatibility.CanPlace(ClipKind.SolidColor, TrackKind.Audio));
        Assert.False(ClipTrackCompatibility.CanPlace(ClipKind.SolidColor, TrackKind.Text));
    }

    [Fact]
    public void Clone_KeepsFillColorAndKind()
    {
        var clip = MakeSolid("#FFABCDEF");
        var copy = clip.Clone();
        Assert.Equal(ClipKind.SolidColor, copy.Kind);
        Assert.Equal("#FFABCDEF", copy.FillColorHex);
        Assert.NotEqual(clip.Id, copy.Id);
    }
}

/// <summary>素材プールの永続化（EditorProject.MediaPool / ProjectStore / TemplateStore）のテスト。</summary>
public sealed class StageCMediaPoolTests
{
    private static MediaPoolItem Item(string path, int width = 1920, int height = 1080)
        => new()
        {
            SourcePath = path,
            Duration = TimeSpan.FromSeconds(12.5),
            Width = width,
            Height = height,
            FrameRate = 29.97,
            HasVideo = true,
            HasAudio = true,
            VideoCodec = "h264",
            AudioCodec = "aac",
            IsVariableFrameRate = true
        };

    private static void AssertItemEquals(MediaPoolItem expected, MediaPoolItem actual)
    {
        Assert.Equal(expected.SourcePath, actual.SourcePath);
        Assert.Equal(expected.Duration, actual.Duration);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.FrameRate, actual.FrameRate);
        Assert.Equal(expected.HasVideo, actual.HasVideo);
        Assert.Equal(expected.HasAudio, actual.HasAudio);
        Assert.Equal(expected.VideoCodec, actual.VideoCodec);
        Assert.Equal(expected.AudioCodec, actual.AudioCodec);
        Assert.Equal(expected.IsVariableFrameRate, actual.IsVariableFrameRate);
    }

    [Fact]
    public void RoundTrip_PoolItemsMatchExactly()
    {
        var project = new EditorProject();
        project.MediaPool.Add(Item(@"C:\media\a.mp4"));
        project.MediaPool.Add(Item(@"C:\media\b.wav", 0, 0));
        project.MediaPool.Add(new MediaPoolItem
        {
            SourcePath = @"C:\media\c.png",
            Duration = TimeSpan.Zero,
            Width = 800,
            Height = 600,
            FrameRate = 0,
            HasVideo = true,
            HasAudio = false,
            VideoCodec = null,
            AudioCodec = null
        });

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));

        Assert.Equal(3, restored.MediaPool.Count);
        for (var i = 0; i < 3; i++)
            AssertItemEquals(project.MediaPool[i], restored.MediaPool[i]);
        // MediaInfo への復元も一致する（プール再構築の経路）。
        Assert.Equal(project.MediaPool[0].ToMediaInfo(), restored.MediaPool[0].ToMediaInfo());
    }

    [Fact]
    public void RoundTrip_EmptyPool_StaysEmpty()
    {
        var project = new EditorProject();
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        Assert.Empty(restored.MediaPool);
        // 空プールでも Version は現行の 2 のまま（版を上げていない）。
        Assert.Equal(2, restored.Version);
        Assert.Contains("\"Version\": 2", ProjectStore.Serialize(project));
    }

    [Fact]
    public void OldProject_WithoutPool_LoadsWithEmptyPool()
    {
        const string json = """
        {
          "Version": 2,
          "Name": "old",
          "Width": 1920,
          "Height": 1080,
          "FrameRate": 30,
          "Tracks": []
        }
        """;
        var project = ProjectStore.LoadFromJson(json);
        Assert.Empty(project.MediaPool);
    }

    [Fact]
    public void LoadFromJson_NullPool_LoadsAsEmpty()
    {
        const string json = """
        { "Version": 2, "Name": "x", "Width": 1920, "Height": 1080, "FrameRate": 30,
          "Tracks": [], "MediaPool": null }
        """;
        var project = ProjectStore.LoadFromJson(json);
        Assert.NotNull(project.MediaPool);
        Assert.Empty(project.MediaPool);
    }

    [Fact]
    public void SaveLoad_MissingFileItem_LoadsWithoutException_AndKeepsStoredInfo()
    {
        using var temp = new TempDirectory();
        var projectPath = temp.File("project.veproj");
        var missingPath = temp.File("gone.mp4"); // 実ファイルは作らない。
        var project = new EditorProject();
        project.MediaPool.Add(Item(missingPath));

        ProjectStore.Save(projectPath, project);
        var loaded = ProjectStore.Load(projectPath); // 例外で落ちない。

        var item = Assert.Single(loaded.MediaPool);
        Assert.Equal(missingPath, item.SourcePath);
        Assert.False(File.Exists(item.SourcePath)); // 見つからないことは呼び出し側が判定できる。
        Assert.Equal(1920, item.Width); // 保存済みプローブ情報は残る（表示に使える）。
        Assert.Equal(TimeSpan.FromSeconds(12.5), item.Duration);
    }

    [Fact]
    public void SaveLoad_PathUnderProjectFolder_IsStoredRelative_AndResolvedBack()
    {
        using var temp = new TempDirectory();
        var projectPath = temp.File("project.veproj");
        var mediaPath = temp.File("clip.mp4");
        File.WriteAllBytes(mediaPath, new byte[4]);
        var project = new EditorProject();
        project.MediaPool.Add(Item(mediaPath));

        ProjectStore.Save(projectPath, project);

        // ファイル上は相対パスで書かれ、メモリ上のプロジェクトは絶対パスのまま。
        var json = File.ReadAllText(projectPath);
        Assert.Contains("\"SourcePath\": \"clip.mp4\"", json);
        Assert.Equal(mediaPath, project.MediaPool[0].SourcePath);

        var loaded = ProjectStore.Load(projectPath);
        Assert.Equal(mediaPath, Assert.Single(loaded.MediaPool).SourcePath);
    }

    [Fact]
    public void SaveLoad_PathOutsideProjectFolder_StaysAbsolute()
    {
        using var temp = new TempDirectory();
        using var other = new TempDirectory();
        var projectPath = temp.File("project.veproj");
        var mediaPath = other.File("outside.mp4");
        var project = new EditorProject();
        project.MediaPool.Add(Item(mediaPath));

        ProjectStore.Save(projectPath, project);
        var loaded = ProjectStore.Load(projectPath);
        Assert.Equal(mediaPath, Assert.Single(loaded.MediaPool).SourcePath);
    }

    [Fact]
    public void ReplaceMediaPool_DuplicatesKeepFirstPositionAndLatestInfo()
    {
        var project = new EditorProject();
        project.ReplaceMediaPool(new[]
        {
            Item(@"C:\media\a.mp4", 640, 360),
            Item(@"C:\media\b.mp4"),
            Item(@"c:\MEDIA\A.MP4", 1920, 1080) // 大文字小文字違いの同じパス
        });

        Assert.Equal(2, project.MediaPool.Count);
        Assert.Equal(@"c:\MEDIA\A.MP4", project.MediaPool[0].SourcePath); // 位置は最初、内容は後勝ち
        Assert.Equal(1920, project.MediaPool[0].Width);
        Assert.Equal(@"C:\media\b.mp4", project.MediaPool[1].SourcePath);
    }

    [Fact]
    public void ReplaceMediaPool_SkipsEmptyPaths_AndClonesItems()
    {
        var project = new EditorProject();
        var item = Item(@"C:\media\a.mp4");
        project.ReplaceMediaPool(new[] { item, Item(""), Item("   ") });

        var stored = Assert.Single(project.MediaPool);
        Assert.NotSame(item, stored); // 複製して持つ
        item.Width = 1; // 呼び出し側を変えてもプロジェクトは変わらない。
        Assert.Equal(1920, stored.Width);
    }

    [Fact]
    public void MediaPoolSetter_DeduplicatesOnAssignment()
    {
        var project = new EditorProject
        {
            MediaPool = new List<MediaPoolItem>
            {
                Item(@"C:\media\a.mp4", 640, 360),
                Item(@"C:\media\a.mp4", 320, 240)
            }
        };
        var stored = Assert.Single(project.MediaPool);
        Assert.Equal(320, stored.Width); // 後勝ち
    }

    [Fact]
    public void MediaPoolItem_FromMediaInfo_RoundTripsThroughMediaInfo()
    {
        var info = new MediaInfo(
            @"C:\media\x.mkv", TimeSpan.FromSeconds(3.25), 1280, 720, 59.94,
            HasVideo: true, HasAudio: false, VideoCodec: "hevc", AudioCodec: null,
            IsVariableFrameRate: true);
        var item = MediaPoolItem.FromMediaInfo(info);
        Assert.Equal(info, item.ToMediaInfo());
        Assert.Equal(info.Path, item.SourcePath);
    }

    [Fact]
    public void Template_SaveExcludesPool_AndOriginalKeepsPool()
    {
        using var temp = new TempDirectory();
        var project = new EditorProject { Name = "プール付き" };
        project.MediaPool.Add(Item(@"C:\media\a.mp4"));

        var result = TemplateStore.Save("プール無しひな形", project, temp.Dir);
        Assert.Equal(SaveTemplateResult.Saved, result);
        Assert.Single(project.MediaPool); // 呼び出し元のプロジェクトは変えない。

        var path = Path.Combine(temp.Dir, "プール無しひな形" + TemplateStore.Extension);
        var created = TemplateStore.CreateProject(path);
        Assert.Empty(created.Project.MediaPool);
        // テンプレートファイル自体にもプール項目が残っていない。
        Assert.DoesNotContain("a.mp4", File.ReadAllText(path));
    }

    [Fact]
    public void Template_LoadFromJson_StripsPoolFromHandCraftedTemplate()
    {
        // プールを含むテンプレート JSON（将来版や手書き）を読み込んでも持ち込まない。
        var project = new EditorProject();
        project.MediaPool.Add(Item(@"C:\media\a.mp4"));
        var templateJson = $$"""
        {
          "Version": 1,
          "Name": "手書き",
          "CreatedAtUtc": "2026-01-01T00:00:00Z",
          "Project": {{ProjectStore.Serialize(project)}}
        }
        """;
        var loaded = TemplateStore.LoadFromJson(templateJson);
        Assert.Empty(loaded.MediaPool);
    }
}
