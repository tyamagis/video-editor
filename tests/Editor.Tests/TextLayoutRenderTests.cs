// テキストクリップの整列・複数行・縁取り・背景ボックスのテスト（段階B2）。
// モデルの既定値とクランプ、JSON Version 2 の保存往復（旧プロジェクト互換）、
// TimelineFrameRenderer 経由の描画（ピクセル分布）を対象とする。
// 既定値では従来描画と変わらないことも、中央揃え・1行の幾何で担保する。

using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>テキストの整列・複数行・縁取り・背景ボックスのテスト。</summary>
public sealed class TextLayoutRenderTests
{
    private const int Width = 320;
    private const int Height = 180;

    private sealed class WhiteFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int maxWidth, CancellationToken ct = default)
        {
            using var bitmap = new SKBitmap(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult<byte[]?>(data.ToArray());
        }
    }

    private static Clip MakeTextClip(string text = "A", double fontSize = 48)
        => new()
        {
            Kind = ClipKind.Text,
            StartFrame = 0,
            DurationFrames = 300,
            Text = text,
            FontFamily = string.Empty,
            FontSize = fontSize,
            FontColorHex = "#FFFFFFFF"
        };

    private static async Task<SKBitmap> RenderTextAsync(Clip clip, double timeSeconds = 0.5)
    {
        var project = new EditorProject { Width = Width, Height = Height, FrameRate = 30 };
        project.Tracks.Add(new Track { Clips = { clip } });
        var renderer = new TimelineFrameRenderer(new WhiteFrameSource());
        return await renderer.RenderFrameAsync(project, timeSeconds * 30, Width, Height);
    }

    private static bool PixelsEqual(SKBitmap a, SKBitmap b)
    {
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                    return false;
        return true;
    }

    /// <summary>文字の画素（R &gt; 10）の外接矩形。範囲 [y0, y1) の行だけを見る。無ければ null。</summary>
    private static (int MinX, int MinY, int MaxX, int MaxY)? GlyphBounds(SKBitmap bitmap, int y0 = 0, int y1 = Height)
    {
        int? minX = null, minY = null, maxX = null, maxY = null;
        for (var y = y0; y < y1; y++)
            for (var x = 0; x < Width; x++)
            {
                if (bitmap.GetPixel(x, y).Red <= 10)
                    continue;
                minX = minX is null ? x : Math.Min(minX.Value, x);
                minY = minY is null ? y : Math.Min(minY.Value, y);
                maxX = maxX is null ? x : Math.Max(maxX.Value, x);
                maxY = maxY is null ? y : Math.Max(maxY.Value, y);
            }
        if (minX is null || minY is null || maxX is null || maxY is null)
            return null;
        return (minX.Value, minY.Value, maxX.Value, maxY.Value);
    }

    // ---- モデル：既定値とクランプ ----

    /// <summary>新規クリップの B2 プロパティは既定値（中央・行間1.2・縁取りなし・背景なし）になること。</summary>
    [Fact]
    public void Defaults_AreCenterNoOutlineNoBackground()
    {
        var clip = new Clip();
        Assert.Equal(TextAlignment.Center, clip.TextAlignment);
        Assert.Equal(1.2, clip.TextLineHeight);
        Assert.Equal(0, clip.TextOutlineWidth);
        Assert.Equal("#FF000000", clip.TextOutlineColorHex);
        Assert.Equal(0, clip.TextBackgroundOpacity);
        Assert.Equal("#FF000000", clip.TextBackgroundColorHex);
    }

    /// <summary>縁取りの太さは [0, 100] に丸められ、非有限値は 0 に戻ること。</summary>
    [Fact]
    public void OutlineWidth_Clamped()
    {
        var clip = new Clip();
        clip.TextOutlineWidth = -5;
        Assert.Equal(0, clip.TextOutlineWidth);
        clip.TextOutlineWidth = 1e9;
        Assert.Equal(100, clip.TextOutlineWidth);
        clip.TextOutlineWidth = double.NaN;
        Assert.Equal(0, clip.TextOutlineWidth);
        clip.TextOutlineWidth = double.PositiveInfinity;
        Assert.Equal(0, clip.TextOutlineWidth);
        clip.TextOutlineWidth = 3.5;
        Assert.Equal(3.5, clip.TextOutlineWidth);
    }

    /// <summary>背景の不透明度は [0, 1] に丸められ、非有限値は 0 に戻ること。</summary>
    [Fact]
    public void BackgroundOpacity_Clamped()
    {
        var clip = new Clip();
        clip.TextBackgroundOpacity = 2;
        Assert.Equal(1, clip.TextBackgroundOpacity);
        clip.TextBackgroundOpacity = -0.5;
        Assert.Equal(0, clip.TextBackgroundOpacity);
        clip.TextBackgroundOpacity = double.NaN;
        Assert.Equal(0, clip.TextBackgroundOpacity);
    }

    /// <summary>行間は [0.5, 3.0] に丸められ、非有限値は既定 1.2 に戻ること。</summary>
    [Fact]
    public void LineHeight_Clamped()
    {
        var clip = new Clip();
        clip.TextLineHeight = 0;
        Assert.Equal(0.5, clip.TextLineHeight);
        clip.TextLineHeight = 10;
        Assert.Equal(3.0, clip.TextLineHeight);
        clip.TextLineHeight = double.NaN;
        Assert.Equal(1.2, clip.TextLineHeight);
    }

    // ---- 保存往復 ----

    private static EditorProject ProjectWith(Clip clip)
    {
        var project = new EditorProject { Name = "テスト" };
        var track = project.AddTrack(TrackKind.Text, "テキスト 1");
        track.Clips.Add(clip);
        return project;
    }

    /// <summary>B2 プロパティが JSON 保存→読込で往復すること。</summary>
    [Fact]
    public void Serialize_RoundTrip_PreservesLayoutProperties()
    {
        var clip = MakeTextClip("あ\nい");
        clip.TextAlignment = TextAlignment.Right;
        clip.TextLineHeight = 1.75;
        clip.TextOutlineColorHex = "#FF112233";
        clip.TextOutlineWidth = 4.5;
        clip.TextBackgroundColorHex = "#FF445566";
        clip.TextBackgroundOpacity = 0.6;

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(ProjectWith(clip)));
        var restoredClip = restored.Tracks[0].Clips[0];

        Assert.Equal(TextAlignment.Right, restoredClip.TextAlignment);
        Assert.Equal(1.75, restoredClip.TextLineHeight);
        Assert.Equal("#FF112233", restoredClip.TextOutlineColorHex);
        Assert.Equal(4.5, restoredClip.TextOutlineWidth);
        Assert.Equal("#FF445566", restoredClip.TextBackgroundColorHex);
        Assert.Equal(0.6, restoredClip.TextBackgroundOpacity);
        Assert.Equal("あ\nい", restoredClip.Text);
    }

    /// <summary>Clone（分割用複製）でも B2 プロパティが引き継がれること。</summary>
    [Fact]
    public void Clone_PreservesLayoutProperties()
    {
        var clip = MakeTextClip("x");
        clip.TextAlignment = TextAlignment.Left;
        clip.TextLineHeight = 2.0;
        clip.TextOutlineWidth = 7;
        clip.TextBackgroundOpacity = 0.25;

        var copy = clip.Clone();

        Assert.Equal(TextAlignment.Left, copy.TextAlignment);
        Assert.Equal(2.0, copy.TextLineHeight);
        Assert.Equal(7, copy.TextOutlineWidth);
        Assert.Equal(0.25, copy.TextBackgroundOpacity);
    }

    /// <summary>
    /// 旧プロジェクト（B2 プロパティが JSON に無い）は既定値で開けること
    /// （Version 2 のまま、新プロパティ欠落は System.Text.Json が既定値で補う）。
    /// </summary>
    [Fact]
    public void Load_OldProjectWithoutLayoutProperties_UsesDefaults()
    {
        const string json = """
            {"Version":2,"Name":"old","Width":320,"Height":180,"FrameRate":30,
             "Tracks":[{"Id":"t1","Name":"T","Kind":2,"IsVisible":true,"IsMuted":false,
             "Clips":[{"Id":"c1","Name":"clip","Kind":3,"SourcePath":"",
             "StartFrame":0,"DurationFrames":90,"InPointFrames":0,"Text":"あ"}]}]}
            """;
        var clip = ProjectStore.LoadFromJson(json).Tracks[0].Clips[0];
        Assert.Equal(TextAlignment.Center, clip.TextAlignment);
        Assert.Equal(1.2, clip.TextLineHeight);
        Assert.Equal(0, clip.TextOutlineWidth);
        Assert.Equal(0, clip.TextBackgroundOpacity);
    }

    // ---- 描画：整列 ----

    /// <summary>既定（中央・1行）の幾何は従来どおり：文字は画面中央にあること。</summary>
    [Fact]
    public async Task Default_SingleLine_Centered()
    {
        using var bitmap = await RenderTextAsync(MakeTextClip("A"));
        var bounds = GlyphBounds(bitmap);
        Assert.NotNull(bounds);
        var centerX = (bounds!.Value.MinX + bounds.Value.MaxX) / 2.0;
        var centerY = (bounds.Value.MinY + bounds.Value.MaxY) / 2.0;
        Assert.InRange(Math.Abs(centerX - Width / 2.0), 0, 3);
        Assert.InRange(Math.Abs(centerY - Height / 2.0), 0, 12);
    }

    /// <summary>左揃え：短い2行目の左端が、長い1行目の左端（ブロック左端）に一致すること。</summary>
    [Fact]
    public async Task LeftAlign_ShortLineStartsAtBlockLeft()
    {
        var clip = MakeTextClip("AAAA\nA", fontSize: 40);
        clip.TextAlignment = TextAlignment.Left;
        using var bitmap = await RenderTextAsync(clip);
        var line1 = GlyphBounds(bitmap, 0, Height / 2);
        var line2 = GlyphBounds(bitmap, Height / 2, Height);
        Assert.NotNull(line1);
        Assert.NotNull(line2);
        Assert.InRange(Math.Abs(line2!.Value.MinX - line1!.Value.MinX), 0, 1);
        // ブロック自体は中央に置かれるため、左端は画面左端ではない。
        Assert.True(line1.Value.MinX > 20);
    }

    /// <summary>右揃え：短い2行目の右端が、長い1行目の右端（ブロック右端）に一致すること。</summary>
    [Fact]
    public async Task RightAlign_ShortLineEndsAtBlockRight()
    {
        var clip = MakeTextClip("AAAA\nA", fontSize: 40);
        clip.TextAlignment = TextAlignment.Right;
        using var bitmap = await RenderTextAsync(clip);
        var line1 = GlyphBounds(bitmap, 0, Height / 2);
        var line2 = GlyphBounds(bitmap, Height / 2, Height);
        Assert.NotNull(line1);
        Assert.NotNull(line2);
        Assert.InRange(Math.Abs(line2!.Value.MaxX - line1!.Value.MaxX), 0, 1);
        Assert.True(line2.Value.MinX > line1.Value.MinX); // 短い行は右に寄る。
    }

    /// <summary>中央揃え：短い2行目はブロック中央に寄る（左端も右端もブロック端に一致しない）。</summary>
    [Fact]
    public async Task CenterAlign_ShortLineCenteredInBlock()
    {
        var clip = MakeTextClip("AAAA\nA", fontSize: 40);
        using var bitmap = await RenderTextAsync(clip);
        var line1 = GlyphBounds(bitmap, 0, Height / 2);
        var line2 = GlyphBounds(bitmap, Height / 2, Height);
        Assert.NotNull(line1);
        Assert.NotNull(line2);
        Assert.True(line2!.Value.MinX > line1!.Value.MinX + 5);
        Assert.True(line2.Value.MaxX < line1.Value.MaxX - 5);
        var blockCenter = (line1.Value.MinX + line1.Value.MaxX) / 2.0;
        var line2Center = (line2.Value.MinX + line2.Value.MaxX) / 2.0;
        Assert.InRange(Math.Abs(line2Center - blockCenter), 0, 3);
    }

    // ---- 描画：複数行 ----

    /// <summary>2行テキストは1行より縦に広く描かれ、上下両半分に文字があること。</summary>
    [Fact]
    public async Task TwoLines_OccupyBothHalvesAndMoreHeight()
    {
        using var single = await RenderTextAsync(MakeTextClip("A", fontSize: 40));
        using var two = await RenderTextAsync(MakeTextClip("A\nA", fontSize: 40));
        var singleBounds = GlyphBounds(single);
        var twoBounds = GlyphBounds(two);
        Assert.NotNull(singleBounds);
        Assert.NotNull(twoBounds);
        Assert.NotNull(GlyphBounds(two, 0, Height / 2));
        Assert.NotNull(GlyphBounds(two, Height / 2, Height));
        var singleHeight = singleBounds!.Value.MaxY - singleBounds.Value.MinY;
        var twoHeight = twoBounds!.Value.MaxY - twoBounds.Value.MinY;
        // 行送りは 40*1.2 = 48px。グリフ高が同じなら全体は約48px縦に広がる。
        Assert.InRange(twoHeight - singleHeight, 36, 60);
    }

    /// <summary>行間を広げると2行の間隔も広がること。</summary>
    [Fact]
    public async Task LineHeight_WidensLineSpacing()
    {
        var narrow = MakeTextClip("A\nA", fontSize: 40);
        narrow.TextLineHeight = 1.0;
        var wide = MakeTextClip("A\nA", fontSize: 40);
        wide.TextLineHeight = 2.0;
        using var narrowBitmap = await RenderTextAsync(narrow);
        using var wideBitmap = await RenderTextAsync(wide);
        var narrowBounds = GlyphBounds(narrowBitmap);
        var wideBounds = GlyphBounds(wideBitmap);
        Assert.NotNull(narrowBounds);
        Assert.NotNull(wideBounds);
        var narrowHeight = narrowBounds!.Value.MaxY - narrowBounds.Value.MinY;
        var wideHeight = wideBounds!.Value.MaxY - wideBounds.Value.MinY;
        // 行送りの差は 40*(2.0-1.0) = 40px。
        Assert.InRange(wideHeight - narrowHeight, 28, 52);
    }

    /// <summary>空行を含む3行（"A\n\nA"）でも上下の行が描かれ、間隔が2行ぶんになること。</summary>
    [Fact]
    public async Task EmptyMiddleLine_StillTakesVerticalSpace()
    {
        using var two = await RenderTextAsync(MakeTextClip("A\nA", fontSize: 40));
        using var three = await RenderTextAsync(MakeTextClip("A\n\nA", fontSize: 40));
        var twoBounds = GlyphBounds(two);
        var threeBounds = GlyphBounds(three);
        Assert.NotNull(twoBounds);
        Assert.NotNull(threeBounds);
        var diff = (threeBounds!.Value.MaxY - threeBounds.Value.MinY)
            - (twoBounds!.Value.MaxY - twoBounds.Value.MinY);
        Assert.InRange(diff, 36, 60); // 空行ぶんの行送り 48px。
    }

    /// <summary>CRLF の改行も2行として描かれること。</summary>
    [Fact]
    public async Task CrLf_TreatedAsNewLine()
    {
        using var lf = await RenderTextAsync(MakeTextClip("A\nA", fontSize: 40));
        using var crlf = await RenderTextAsync(MakeTextClip("A\r\nA", fontSize: 40));
        Assert.True(PixelsEqual(lf, crlf));
    }

    // ---- 描画：縁取り ----

    /// <summary>縁取り：文字の周囲に縁取り色のピクセルが現れ、外接矩形が太さぶん広がること。</summary>
    [Fact]
    public async Task Outline_DrawsColorAroundGlyphs()
    {
        using var plain = await RenderTextAsync(MakeTextClip("A"));
        var plainBounds = GlyphBounds(plain);
        Assert.NotNull(plainBounds);

        var clip = MakeTextClip("A");
        clip.TextOutlineColorHex = "#FFFF0000";
        clip.TextOutlineWidth = 6;
        using var outlined = await RenderTextAsync(clip);

        var redPixels = 0;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var p = outlined.GetPixel(x, y);
                if (p.Red > 100 && p.Green < 80 && p.Blue < 80)
                    redPixels++;
            }
        Assert.True(redPixels > 20, $"縁取り色のピクセルが少なすぎます: {redPixels}");
        // 白い塗りの外接矩形（R>10 では赤も拾うため、ここでは outlined 側の
        // 非黒ピクセル全体）と比較せず、赤ピクセルが plain のグリフ外側にもあることを見る。
        var redOutside = 0;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                if (x >= plainBounds!.Value.MinX && x <= plainBounds.Value.MaxX
                    && y >= plainBounds.Value.MinY && y <= plainBounds.Value.MaxY)
                    continue;
                var p = outlined.GetPixel(x, y);
                if (p.Red > 100 && p.Green < 80 && p.Blue < 80)
                    redOutside++;
            }
        Assert.True(redOutside > 0, "縁取りがグリフの外側に描かれていません");
    }

    /// <summary>縁取りの太さ 0 では、色を設定しても従来描画とピクセル一致すること。</summary>
    [Fact]
    public async Task OutlineWidthZero_PixelIdenticalToPlain()
    {
        using var plain = await RenderTextAsync(MakeTextClip("A"));
        var clip = MakeTextClip("A");
        clip.TextOutlineColorHex = "#FFFF0000";
        clip.TextOutlineWidth = 0;
        using var colored = await RenderTextAsync(clip);
        Assert.True(PixelsEqual(plain, colored));
    }

    // ---- 描画：背景ボックス ----

    /// <summary>背景ボックス：テキストの背後とパディング部分にボックス色が現れること。</summary>
    [Fact]
    public async Task BackgroundBox_DrawsBehindTextWithPadding()
    {
        using var plain = await RenderTextAsync(MakeTextClip("A"));
        var plainBounds = GlyphBounds(plain);
        Assert.NotNull(plainBounds);

        var clip = MakeTextClip("A");
        clip.TextBackgroundColorHex = "#FF0000FF";
        clip.TextBackgroundOpacity = 1.0;
        using var boxed = await RenderTextAsync(clip);

        var bluePixels = 0;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var p = boxed.GetPixel(x, y);
                if (p.Blue > 100 && p.Red < 80 && p.Green < 80)
                    bluePixels++;
            }
        Assert.True(bluePixels > 200, $"ボックス色のピクセルが少なすぎます: {bluePixels}");

        // パディング部：グリフ左端より少し左（従来は黒）はボックス色になる。
        var centerY = (plainBounds!.Value.MinY + plainBounds.Value.MaxY) / 2;
        var padPixel = boxed.GetPixel(plainBounds.Value.MinX - 5, centerY);
        Assert.True(padPixel.Blue > 100 && padPixel.Red < 80,
            $"パディング部がボックス色ではありません: {padPixel}");
        Assert.Equal(SKColors.Black, plain.GetPixel(plainBounds.Value.MinX - 5, centerY));
        // 文字そのものはボックスの上に白く残る：無地描画で最も明るいグリフ画素の
        // 座標は、ボックス描画でも同じく明るいままであること。
        (int X, int Y)? brightest = null;
        var best = -1;
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var v = plain.GetPixel(x, y).Red;
                if (v > best)
                {
                    best = v;
                    brightest = (x, y);
                }
            }
        Assert.NotNull(brightest);
        Assert.True(boxed.GetPixel(brightest!.Value.X, brightest.Value.Y).Red > 200,
            "グリフがボックスに埋もれています");
    }

    /// <summary>背景の不透明度 0.5 ではボックス色が半分だけ合成されること。</summary>
    [Fact]
    public async Task BackgroundBox_HalfOpacity_BlendsHalfway()
    {
        using var plain = await RenderTextAsync(MakeTextClip("A"));
        var plainBounds = GlyphBounds(plain);
        Assert.NotNull(plainBounds);
        var centerY = (plainBounds!.Value.MinY + plainBounds.Value.MaxY) / 2;

        var clip = MakeTextClip("A");
        clip.TextBackgroundColorHex = "#FF0000FF";
        clip.TextBackgroundOpacity = 0.5;
        using var boxed = await RenderTextAsync(clip);
        var padPixel = boxed.GetPixel(plainBounds.Value.MinX - 5, centerY);
        Assert.InRange(padPixel.Blue, 100, 155); // 0.5*255 ≒ 127。
        Assert.Equal(0, padPixel.Red);
    }

    /// <summary>背景の不透明度 0 では、色を設定しても従来描画とピクセル一致すること。</summary>
    [Fact]
    public async Task BackgroundOpacityZero_PixelIdenticalToPlain()
    {
        using var plain = await RenderTextAsync(MakeTextClip("A"));
        var clip = MakeTextClip("A");
        clip.TextBackgroundColorHex = "#FF0000FF";
        clip.TextBackgroundOpacity = 0;
        using var colored = await RenderTextAsync(clip);
        Assert.True(PixelsEqual(plain, colored));
    }

    /// <summary>背景ボックスは複数行ではテキスト塊全体（両行）を覆うこと。</summary>
    [Fact]
    public async Task BackgroundBox_CoversAllLines()
    {
        var clip = MakeTextClip("A\nA", fontSize: 40);
        clip.TextBackgroundColorHex = "#FF0000FF";
        clip.TextBackgroundOpacity = 1.0;
        using var boxed = await RenderTextAsync(clip);
        // 上半分・下半分のどちらにもボックス色がある。
        Assert.True(HasBlue(boxed, 0, Height / 2));
        Assert.True(HasBlue(boxed, Height / 2, Height));

        static bool HasBlue(SKBitmap bitmap, int y0, int y1)
        {
            for (var y = y0; y < y1; y++)
                for (var x = 0; x < Width; x++)
                {
                    var p = bitmap.GetPixel(x, y);
                    if (p.Blue > 100 && p.Red < 80 && p.Green < 80)
                        return true;
                }
            return false;
        }
    }

    // ---- アニメーションとの整合 ----

    /// <summary>
    /// タイプライター＋複数行：表示文字数は改行も1要素として数え、
    /// 2文字表示時点では1行目だけ、4文字表示時点では2行目の1文字目も出ること。
    /// テキスト要素は A,B，改行，C,D の5つ。Duration 5秒。
    /// </summary>
    [Fact]
    public async Task Typewriter_MultiLine_ProgressesAcrossLines()
    {
        var clip = MakeTextClip("AB\nCD", fontSize: 40);
        clip.AnimationIn = new TextAnimation
        {
            Kind = TextAnimationKind.Typewriter,
            DurationSeconds = 5
        };
        // t=2.0: p=0.4 → 表示 floor(0.4*5)=2 → "AB" のみ。
        using var at2 = await RenderTextAsync(clip, timeSeconds: 2.0);
        Assert.NotNull(GlyphBounds(at2, 0, Height / 2));
        Assert.Null(GlyphBounds(at2, Height / 2, Height));
        // t=3.0: p=0.6 → 表示 3 → 改行まで（2行目はまだ出ない）。
        using var at3 = await RenderTextAsync(clip, timeSeconds: 3.0);
        Assert.Null(GlyphBounds(at3, Height / 2, Height));
        // t=4.0: p=0.8 → 表示 4 → "C" が2行目に出る。
        using var at4 = await RenderTextAsync(clip, timeSeconds: 4.0);
        Assert.NotNull(GlyphBounds(at4, Height / 2, Height));
    }

    /// <summary>
    /// カラオケ＋複数行：ハイライトが1行目から2行目へ進むこと。
    /// ハイライト色（黄）が上下両半分に現れる時点があること。
    /// </summary>
    [Fact]
    public async Task Karaoke_MultiLine_HighlightCrossesLines()
    {
        var clip = MakeTextClip("AB\nCD", fontSize: 40);
        clip.AnimationIn = new TextAnimation
        {
            Kind = TextAnimationKind.Karaoke,
            DurationSeconds = 5,
            HighlightColorHex = "#FFFF00"
        };
        // t=1.0: p=0.2 → ハイライト floor(0.2*5)=1 → 1行目の "A" だけ黄。
        using var at1 = await RenderTextAsync(clip, timeSeconds: 1.0);
        Assert.True(HasYellow(at1, 0, Height / 2));
        Assert.False(HasYellow(at1, Height / 2, Height));
        // t=4.0: p=0.8 → ハイライト 4 → "AB"+改行+"C" まで黄（両行に黄がある）。
        using var at4 = await RenderTextAsync(clip, timeSeconds: 4.0);
        Assert.True(HasYellow(at4, 0, Height / 2));
        Assert.True(HasYellow(at4, Height / 2, Height));

        static bool HasYellow(SKBitmap bitmap, int y0, int y1)
        {
            for (var y = y0; y < y1; y++)
                for (var x = 0; x < Width; x++)
                {
                    var p = bitmap.GetPixel(x, y);
                    if (p.Red > 150 && p.Green > 150 && p.Blue < 100)
                        return true;
                }
            return false;
        }
    }
}
