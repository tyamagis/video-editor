// VFR 素材の PTS 索引チャンクキャッシュ（StreamingFrameSource）のテスト。
// 従来 VFR はチャンクを使わず毎回シークしていた（正確だが遅い）。PTS 索引に
// なっても、各時刻のフレームが「その時刻へ直接シークしたフレーム」と画素
// 完全一致することを、疎な間隔・密なクラスタ・長尺素材で担保する。
// 照合の意味論は直接シークと同じ「実効時刻以上の最初の PTS のフレーム」。
// ただし PTS 復元誤差を吸収する許容（1.5ms）があり、フレーム時刻の直後
// 1.5ms 以内の要求では直前のフレームが返りうる（VfrFrameIndexForTime の
// 純粋テストで仕様として固定する）。画素照合の要求時刻はこの帯域を避ける。

using Editor.Core;
using Editor.Media;
using Xunit;

namespace Editor.Tests;

/// <summary>VFR の PTS 照合（純粋ロジック）の境界テスト。ffmpeg 不要。</summary>
public sealed class VfrFrameIndexTests
{
    private static readonly double[] Pts = { 0.0, 0.033, 0.067, 1.0, 1.033, 3.0 };

    [Theory]
    [InlineData(0.0, 0)]     // 先頭フレームちょうど。
    [InlineData(0.033, 1)]   // フレーム時刻ちょうど。
    [InlineData(0.032, 1)]   // フレーム時刻の直前はそのフレーム。
    [InlineData(0.034, 1)]   // 許容帯域（+1.5ms）内は直前のフレーム（仕様として固定）。
    [InlineData(0.036, 2)]   // 許容帯域を超えたら次のフレーム。
    [InlineData(0.5, 3)]     // 間隔の途中は次の実フレーム（1.0）。
    [InlineData(1.0, 3)]
    [InlineData(1.001, 3)]   // 許容帯域内。
    [InlineData(1.002, 4)]   // 許容帯域を超えたら次（1.033）。
    [InlineData(2.999, 5)]
    [InlineData(3.0, 5)]     // 最終フレームちょうど。
    [InlineData(3.5, 6)]     // 最終フレームより後は Length（保持は呼び出し側の判断）。
    public void IndexForTime_Cases(double timeSeconds, int expected)
        => Assert.Equal(expected, StreamingFrameSource.VfrFrameIndexForTime(Pts, timeSeconds));

    [Fact]
    public void IndexForTime_EmptyPts_ReturnsZero()
        => Assert.Equal(0, StreamingFrameSource.VfrFrameIndexForTime(Array.Empty<double>(), 1.0));

    [Fact]
    public void IndexForTime_DuplicatePts_ReturnsFirst()
    {
        // 重複 PTS（異常系）では最初の一致を返す（二分探索の決定性）。
        var pts = new[] { 0.5, 0.5, 0.5, 1.0 };
        Assert.Equal(0, StreamingFrameSource.VfrFrameIndexForTime(pts, 0.5));
        Assert.Equal(3, StreamingFrameSource.VfrFrameIndexForTime(pts, 0.6));
    }
}

/// <summary>VFR PTS チャンクの実 ffmpeg 統合テスト。ffmpeg が無い環境では対象外。</summary>
public sealed class VfrPtsChunkTests
{
    private const int Width = 160;

    private static StreamingFrameSource NewSource()
        => new(new FfmpegSettings(), new MediaProbe(new FfmpegSettings()));

    private static async Task<bool> IsFfmpegAvailableAsync()
    {
        try
        {
            var result = await FfmpegProcess.RunAsync("ffmpeg", "-version");
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 疎な VFR 素材。30fps の testsrc から不規則に間引き、実フレームは
    /// 0, 1/30, 2/30, 1.0, 1.033, 1.067, 3.0, 3.833〜3.967 秒だけ
    /// （avg_frame_rate=3、r_frame_rate=30）。
    /// </summary>
    private static async Task MakeSparseVfrVideoAsync(string path)
    {
        var args = "-y -f lavfi -i testsrc=duration=4:size=160x120:rate=30 " +
                   "-vf \"select='lt(n\\,3)+between(n\\,30\\,32)+eq(n\\,90)+between(n\\,115\\,119)'\" " +
                   $"-fps_mode vfr -c:v libx264 -pix_fmt yuv420p \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>
    /// 間隔の伸縮が激しい VFR 素材。60fps の testsrc から、密なクラスタ
    /// （0〜0.083、2.0〜2.083、5.9〜5.983）と単発（4.0）だけを残す。
    /// 実フレームは 19 枚で平均は約 3.17fps、r_frame_rate は 60。
    /// </summary>
    private static async Task MakeClusteredVfrVideoAsync(string path)
    {
        var args = "-y -f lavfi -i testsrc=duration=6:size=160x120:rate=60 " +
                   "-vf \"select='lt(n\\,6)+between(n\\,120\\,125)+eq(n\\,240)+between(n\\,354\\,359)'\" " +
                   $"-fps_mode vfr -c:v libx264 -pix_fmt yuv420p \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>
    /// 長尺の VFR 素材。30fps・30秒の testsrc から「11フレーム中3フレーム」を
    /// 残し、間隔が 1/30 と 9/30 の間で揺れるようにする（実フレーム約245枚、
    /// 平均約 8.2fps、r_frame_rate は 30）。一様な間引きだと実質 CFR になり
    /// 平均 fps のグリッドと実時刻がずれるため、必ず不規則な間隔にする。
    /// </summary>
    private static async Task MakeLongVfrVideoAsync(string path)
    {
        var args = "-y -f lavfi -i testsrc=duration=30:size=160x120:rate=30 " +
                   "-vf \"select='lt(mod(n\\,11)\\,3)'\" " +
                   $"-fps_mode vfr -c:v libx264 -pix_fmt yuv420p \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>単色の動画（差し替え用）を作る。</summary>
    private static async Task MakeColorVideoAsync(string path, string color)
    {
        var args = $"-y -f lavfi -i color=c={color}:s=160x120:r=10:d=4 -c:v libx264 -pix_fmt yuv420p -g 10 \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>その時刻へ直接シークしたフレーム（従来挙動の参照）を返す。</summary>
    private static async Task<VideoFrameData?> DirectSeekFrameAsync(string path, double timeSeconds)
    {
        using var source = NewSource();
        return await source.GetFrameAsync(path, timeSeconds, Width);
    }

    private static async Task AssertMatchesDirectSeekAsync(
        StreamingFrameSource source, string path, double timeSeconds)
    {
        var actual = await source.GetFrameAsync(path, timeSeconds, Width);
        var expected = await DirectSeekFrameAsync(path, timeSeconds);
        Assert.NotNull(actual);
        Assert.NotNull(expected);
        Assert.Equal(expected!.Bgra, actual!.Bgra);
    }

    [Fact]
    public async Task ReverseAcrossSparseGaps_MatchesDirectSeek()
    {
        // 疎な VFR：フレームの無い区間（1.067〜3.0 等）を逆向きに横切っても、
        // 各時刻で「その時刻以上の最初のフレーム」が返る（直接シークと一致）。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        using var source = NewSource();
        foreach (var t in new[] { 3.95, 3.5, 3.0, 2.5, 2.0, 1.5, 1.1, 1.05, 1.0, 0.9, 0.5, 0.1, 0.03, 0.0 })
            await AssertMatchesDirectSeekAsync(source, sourcePath, t);
        Assert.True(source.ChunkCacheStats.Count >= 1);

        // 間隔区間の要求（2.0）は 3.0 のフレームそのもので、1.0667 のフレームとは違う。
        // 参照時刻はミリ秒に切り下げて使う（1.067 と書くと -ss のミリ秒丸めで
        // 1.0667 のフレームを通り過ぎてしまうため）。
        var gap = await source.GetFrameAsync(sourcePath, 2.0, Width);
        var at30 = await DirectSeekFrameAsync(sourcePath, 3.0);
        var at1066 = await DirectSeekFrameAsync(sourcePath, 1.066);
        Assert.NotNull(gap);
        Assert.Equal(at30!.Bgra, gap!.Bgra);
        Assert.NotEqual(at1066!.Bgra, gap.Bgra);
    }

    [Fact]
    public async Task RequestsAtFrameBoundaries_MatchDirectSeek()
    {
        // フレーム時刻ちょうど、およびその前後 4ms（許容帯域 1.5ms の外側）の
        // 要求が直接シークと一致すること。要求は降順に並べ、逆再生の流れで
        // PTS チャンクが読み込まれるようにする。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        // フレーム時刻はミリ秒切り下げで表す（1/30=0.0333… をそのまま渡すと
        // -ss のミリ秒丸め（0.033→0.033、2/30→0.067 等）でフレームとの対応が
        // ずれるため。メディア境界の実効時刻はミリ秒グリッドが前提）。
        var frameTimes = new[] { 0.0, 0.033, 0.066, 1.0, 1.033, 1.066, 3.0, 3.833, 3.966 };
        var requests = new SortedSet<double>();
        foreach (var p in frameTimes)
        {
            requests.Add(p);
            if (p > 0.01)
                requests.Add(p - 0.004);
            if (p < 3.966 - 0.01)
                requests.Add(p + 0.004); // 最終フレームの直後は保持意味論になるため除く。
        }

        using var source = NewSource();
        foreach (var t in requests.Reverse())
            await AssertMatchesDirectSeekAsync(source, sourcePath, t);
        Assert.True(source.ChunkCacheStats.Count >= 1);
    }

    [Fact]
    public async Task BeyondEnd_HoldsLastFrame()
    {
        // 終端まで読んだ PTS チャンクでは、最終フレームより後の要求に最終
        // フレームを保持して返す（黒フレームにしない。直接シークの冷えた
        // ソースは null を返すが、保持は終端保持の仕様として別に固定する）。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        using var source = NewSource();
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.9);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.5); // ここで終端までのチャンクが読まれる。

        var last = await DirectSeekFrameAsync(sourcePath, 3.966);
        Assert.NotNull(last);
        foreach (var t in new[] { 3.966, 4.2, 5.0 })
        {
            var actual = await source.GetFrameAsync(sourcePath, t, Width);
            Assert.NotNull(actual);
            Assert.Equal(last!.Bgra, actual!.Bgra);
        }
    }

    [Fact]
    public async Task RequestsBelowLoadPoint_ServedFromSameWindowChunk()
    {
        // チャンクは窓（この素材では平均 3fps・上限120フレームで窓幅40秒＝
        // ファイル全体が1窓）に揃えて読まれるため、読み込み位置より前の
        // 要求も同じチャンクから返る。チャンクは素材ごとに1件だけ保たれる。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        using var source = NewSource();
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.9);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.0); // ここで窓チャンクが読まれる。
        Assert.Equal(1, source.ChunkCacheStats.Count);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 2.9);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 2.8);
        Assert.Equal(1, source.ChunkCacheStats.Count);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 1.05);
        Assert.Equal(1, source.ChunkCacheStats.Count);
    }

    [Fact]
    public async Task ForwardRequestInsideChunk_ServedWithPtsLabel()
    {
        // チャンク範囲内への前進要求もチャンクから返り、返却フレームの時刻
        // ラベルは要求時刻ではなくフレーム実 PTS になる（セッション経路は
        // 要求時刻をラベルにするため、ラベルで経路を区別できる）。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        using var source = NewSource();
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.9);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 3.0); // チャンク読み込み。

        var actual = await source.GetFrameAsync(sourcePath, 3.87, Width);
        var expected = await DirectSeekFrameAsync(sourcePath, 3.87);
        Assert.NotNull(actual);
        Assert.NotNull(expected);
        Assert.Equal(expected!.Bgra, actual!.Bgra);
        // 3.87 以上の最初のフレームは 3.9 のフレーム。ラベルはその PTS。
        Assert.Equal(3.9, actual.TimeSeconds, 3);
    }

    [Fact]
    public async Task DenseClusters_MatchesDirectSeek()
    {
        // 間隔の伸縮が激しい VFR（60fps の密クラスタ＋大きな間隔）でも、
        // クラスタ内外の要求が直接シークと一致すること。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeClusteredVfrVideoAsync(sourcePath);

        var info = await new MediaProbe(new FfmpegSettings()).ProbeAsync(sourcePath);
        Assert.True(info.IsVariableFrameRate);

        using var source = NewSource();
        foreach (var t in new[] { 5.98, 5.95, 5.5, 4.2, 4.0, 3.0, 2.06, 2.01, 2.0, 1.5, 0.07, 0.05, 0.02, 0.0 })
            await AssertMatchesDirectSeekAsync(source, sourcePath, t);
        Assert.True(source.ChunkCacheStats.Count >= 1);
    }

    [Fact]
    public async Task LongVfr_Reverse_MatchesDirectSeekAndPtsLabels()
    {
        // 長尺 VFR（30秒・間隔 1/30〜9/30）で逆向きに降りていき、画素の一致と
        // PTS ラベルの正確さ（索引が長距離でもずれないこと）を担保する。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeLongVfrVideoAsync(sourcePath);

        var info = await new MediaProbe(new FfmpegSettings()).ProbeAsync(sourcePath);
        Assert.True(info.IsVariableFrameRate);

        using var source = NewSource();
        for (var t = 25.0; t >= 15.0; t -= 0.7)
            await AssertMatchesDirectSeekAsync(source, sourcePath, t);
        Assert.Equal(1, source.ChunkCacheStats.Count);

        // 前進要求（24.0）は読み直されたチャンクの範囲内。返るフレームは
        // 24.0 以上の最初の実フレーム（11フレーム周期の塊 → 726/30 = 24.2）。
        var actual = await source.GetFrameAsync(sourcePath, 24.0, Width);
        var expected = await DirectSeekFrameAsync(sourcePath, 24.0);
        Assert.NotNull(actual);
        Assert.NotNull(expected);
        Assert.Equal(expected!.Bgra, actual!.Bgra);
        Assert.Equal(24.2, actual.TimeSeconds, 2);

        // 末尾付近へ移動して終端までのチャンクを読ませてから、最終フレーム
        // （893/30=29.7667）より後の要求で最終フレームが保持されることを見る。
        // （終端保持は「終端まで読んだ」経路の仕様で、冷えたソースへの終端超え
        // 要求は従来どおり null。途中のチャンクは120フレーム上限で終端に
        // 届かないため、末尾で読み直しが要る。）
        await AssertMatchesDirectSeekAsync(source, sourcePath, 29.7);
        await AssertMatchesDirectSeekAsync(source, sourcePath, 29.6);
        var beyond = await source.GetFrameAsync(sourcePath, 29.95, Width);
        var last = await DirectSeekFrameAsync(sourcePath, 29.766);
        Assert.NotNull(beyond);
        Assert.NotNull(last);
        Assert.Equal(last!.Bgra, beyond!.Bgra);
    }

    [Fact]
    public async Task VfrChunk_SourceReplaced_DoesNotServeStaleFrames()
    {
        // 素材差し替え後に古い PTS チャンクのフレームを返さないこと
        // （身元照合は CFR チャンクと同じ経路）。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("vfr.mp4");
        await MakeSparseVfrVideoAsync(sourcePath);

        using var source = NewSource();
        foreach (var t in new[] { 2.0, 1.9, 1.8 })
            await source.GetFrameAsync(sourcePath, t, Width);
        Assert.True(source.ChunkCacheStats.Count >= 1);
        var staleReference = await DirectSeekFrameAsync(sourcePath, 1.7);

        await MakeColorVideoAsync(sourcePath, "blue");

        var actual = await source.GetFrameAsync(sourcePath, 1.7, Width);
        var expected = await DirectSeekFrameAsync(sourcePath, 1.7);
        Assert.NotNull(actual);
        Assert.NotNull(expected);
        Assert.Equal(expected!.Bgra, actual!.Bgra);
        Assert.NotEqual(staleReference!.Bgra, actual.Bgra);
    }
}
