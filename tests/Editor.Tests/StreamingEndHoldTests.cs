// ストリーミング取得の終端保持（StreamingFrameSource）のテスト。
// 素材の公称の長さに対して実際のフレーム供給がわずかに足りない場合、
// 末尾の要求が実フレームの終端を超える。従来はそこで null（＝黒フレーム）を
// 返し、終わったセッションを張り直して巻き戻ったフレームを返すことがあった。
// ここでは、終端以降の要求には最終フレームを保持して返し、黒にならないこと、
// および終端より前への巻き戻しは従来どおりシークし直すことを担保する。
// 素材は ffmpeg の testsrc で決定的に生成する。ffmpeg が無い環境では対象外。

using Editor.Core;
using Editor.Media;
using Xunit;

namespace Editor.Tests;

/// <summary>終端保持（EOF で最終フレームを返す）のテスト。</summary>
public sealed class StreamingEndHoldTests
{
    private const int Fps = 10;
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

    /// <summary>フレームごとに模様が変わる動画（testsrc、160x120、10fps、4秒＝40フレーム）を作る。</summary>
    private static async Task MakePatternVideoAsync(string path)
    {
        var args = $"-y -f lavfi -i testsrc=duration=4:size=160x120:rate={Fps} -c:v libx264 -pix_fmt yuv420p -g 10 \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>
    /// 映像は 3.8 秒（38フレーム）しかないのに、音声が 4.0 秒あってコンテナの
    /// 長さが 4.0 秒になる動画を作る。公称の長さ × fps（= 40フレーム）に対して
    /// 実際の映像フレーム供給が 38 フレームしかない、生成動画でありがちな
    /// 末尾の不足を再現する。
    /// </summary>
    private static async Task MakeShortVideoLongContainerAsync(string path)
    {
        var args = "-y -f lavfi -i testsrc=duration=3.8:size=160x120:rate=10 " +
                   "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=44100 " +
                   $"-t 4.0 -c:v libx264 -pix_fmt yuv420p -g 10 -c:a aac \"{path}\"";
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

    [Fact]
    public async Task ForwardPastEnd_HoldsLastFrameInsteadOfNull()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("clip.mp4");
        await MakePatternVideoAsync(sourcePath);

        var lastExpected = await DirectSeekFrameAsync(sourcePath, 3.9);
        Assert.NotNull(lastExpected);

        using var source = NewSource();
        // 終端（3.9 が最終フレーム）まで順方向に読み進める。
        for (var i = 0; i <= 39; i++)
        {
            var frame = await source.GetFrameAsync(sourcePath, i / (double)Fps, Width);
            Assert.NotNull(frame);
        }

        // 終端を超えた要求は null（黒）ではなく最終フレームが保持される。
        foreach (var t in new[] { 4.0, 4.1, 4.2 })
        {
            var frame = await source.GetFrameAsync(sourcePath, t, Width);
            Assert.NotNull(frame);
            Assert.Equal(lastExpected!.Bgra, frame!.Bgra);
        }
    }

    [Fact]
    public async Task PastEndHold_RewindBeforeEnd_StillSeeksBack()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("clip.mp4");
        await MakePatternVideoAsync(sourcePath);

        using var source = NewSource();
        for (var i = 0; i <= 39; i++)
            await source.GetFrameAsync(sourcePath, i / (double)Fps, Width);
        var held = await source.GetFrameAsync(sourcePath, 4.0, Width);
        Assert.NotNull(held);

        // 終端より前への要求は保持フレームではなく、正しいフレームへ張り直す。
        var rewound = await source.GetFrameAsync(sourcePath, 2.0, Width);
        var expected = await DirectSeekFrameAsync(sourcePath, 2.0);
        Assert.NotNull(rewound);
        Assert.NotNull(expected);
        Assert.Equal(expected!.Bgra, rewound!.Bgra);
        Assert.NotEqual(held!.Bgra, rewound.Bgra);
    }

    /// <summary>
    /// 24fps 素材を 30fps 書き出しの要求レートで駆動した場合の末尾。
    /// 要求レートが素材 fps より高いとフレームが実時刻より先行して消費され、
    /// 要求時刻が最終フレームのラベル時刻（≒素材の長さ）に届く前に終端に
    /// 達する。終端保持がラベル時刻だけで判定されると保持が外れ、セッションの
    /// 張り直しで末尾が巻き戻って繰り返された（実地確認で報告された症状）。
    /// 終端到達後は最終フレームに張り付き、巻き戻らないこと。
    /// </summary>
    [Fact]
    public async Task ExportRateAboveSourceFps_TailHoldsLastFrameWithoutRewind()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("fps24.mp4");
        // 映像は 24fps で 239 フレーム（≒9.958秒）、音声でコンテナは 10.0 秒。
        var args = "-y -f lavfi -i testsrc=duration=9.9583:size=160x120:rate=24 " +
                   "-f lavfi -i anullsrc=channel_layout=stereo:sample_rate=44100 " +
                   $"-t 10.0 -c:v libx264 -pix_fmt yuv420p -g 250 -c:a aac \"{sourcePath}\"";
        var gen = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (gen.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {gen.StandardError}");

        var info = await new MediaProbe(new FfmpegSettings()).ProbeAsync(sourcePath);
        Assert.Equal(24.0, info.FrameRate, 3);

        // 参照：1回のデコードで全フレームを順に読み、ハッシュ→実フレーム番号。
        var reference = new Dictionary<string, int>();
        {
            var outHeight = Math.Max(2, (int)Math.Round(info.Height * (double)Width / info.Width));
            var frameBytes = Width * outHeight * 4;
            var startInfo = FfmpegProcess.CreateStartInfo(new FfmpegSettings().FfmpegExePath,
                $"-nostdin -loglevel error -i \"{sourcePath}\" -an -vf scale={Width}:{outHeight} -pix_fmt bgra -f rawvideo -");
            using var process = new System.Diagnostics.Process { StartInfo = startInfo };
            process.Start();
            _ = process.StandardError.ReadToEndAsync();
            var stream = process.StandardOutput.BaseStream;
            var buffer = new byte[frameBytes];
            var index = 0;
            while (true)
            {
                var read = 0;
                while (read < frameBytes)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read));
                    if (n == 0)
                        break;
                    read += n;
                }
                if (read < frameBytes)
                    break;
                reference[Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer))] = index++;
            }
            await process.WaitForExitAsync();
            Assert.Equal(239, index);
        }
        var lastIndex = reference.Count - 1;

        // 書き出しと同じ駆動：t_i = i/30 を単調に要求する。
        using var source = NewSource();
        var totalFrames = (int)Math.Ceiling(info.Duration.TotalSeconds * 30);
        var indices = new List<int>(totalFrames);
        for (var i = 0; i < totalFrames; i++)
        {
            var frame = await source.GetFrameAsync(sourcePath, i / 30.0, Width);
            Assert.NotNull(frame);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frame!.Bgra));
            Assert.True(reference.TryGetValue(hash, out var idx), $"i={i}: 参照に無いフレームが返った");
            indices.Add(idx);
        }

        // 巻き戻らない（単調非減少）こと、最後は最終フレームに張り付くこと。
        for (var i = 1; i < indices.Count; i++)
            Assert.True(indices[i] >= indices[i - 1],
                $"i={i}: {indices[i - 1]} -> {indices[i]} へ巻き戻った");
        Assert.Equal(lastIndex, indices[^1]);
        var firstLast = indices.IndexOf(lastIndex);
        Assert.True(indices.Skip(firstLast).All(x => x == lastIndex),
            "最終フレーム到達後に別のフレームが混ざった");
    }

    [Fact]
    public async Task DeclaredLengthExceedsFrameSupply_TailIsLastFrameNotNull()
    {
        // 公称の長さ（4.0秒）× fps からは 40 フレームあるはずが、映像の実供給は
        // 38 フレーム（〜3.7秒）までしかないドリフト状況。書き出しのように
        // 公称の長さいっぱいまで順方向に要求しても、末尾が null（黒）にならず、
        // 最終フレーム（37番）で保持されること。
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var sourcePath = temp.File("drift.mp4");
        await MakeShortVideoLongContainerAsync(sourcePath);

        var info = await new MediaProbe(new FfmpegSettings()).ProbeAsync(sourcePath);
        Assert.True(info.Duration.TotalSeconds > 3.9,
            $"コンテナの長さが映像供給（3.8秒）を超えている前提が崩れました: {info.Duration}");
        Assert.False(info.IsVariableFrameRate);

        var lastExpected = await DirectSeekFrameAsync(sourcePath, 3.7);
        Assert.NotNull(lastExpected);

        using var source = NewSource();
        for (var i = 0; i <= 40; i++)
        {
            var frame = await source.GetFrameAsync(sourcePath, i / (double)Fps, Width);
            Assert.NotNull(frame);
            // 37番（最終フレーム）以降はすべて最終フレームで保持される。
            if (i >= 37)
                Assert.Equal(lastExpected!.Bgra, frame!.Bgra);
        }

        // 終端後の再要求（前後どちらからでも）も最終フレームで保持される。
        var at38 = await source.GetFrameAsync(sourcePath, 3.8, Width);
        var at40 = await source.GetFrameAsync(sourcePath, 4.0, Width);
        Assert.NotNull(at38);
        Assert.NotNull(at40);
        Assert.Equal(lastExpected.Bgra, at38!.Bgra);
        Assert.Equal(lastExpected.Bgra, at40!.Bgra);
    }
}
