// 波形バケット写像のテスト（WaveformMapping）。
// 実機確認の指摘「音声クリップの波形表示と再生される音が明らかに合っていない」の回帰。
// 波形データは素材ファイル全体のバケット列なので、クリップの表示位置からは
// 使用範囲（イン点・長さ・速度・逆再生）を経由してバケットを引かなければ、
// トリミングしたクリップで波形と実際に鳴る音が食い違う。
// 検証は実デコード（WaveformReader）＋実素材時刻写像（GetSourceTimeSeconds）で通す：
// 4 秒の WAV の 3.0〜3.2 秒にだけバーストを置き、「その位置で鳴る音」の
// バケットにバーストが来ることを、範囲の切り方ごとに確認する。

using Editor.Audio;
using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>波形バケット写像（WaveformMapping）のテスト。</summary>
public sealed class WaveformMappingTests
{
    private const int Fps = 30;
    private const int BucketCount = 2000;
    private const double FileSeconds = 4.0;
    private const long FileFrames = 120; // 4 秒 × 30fps。

    /// <summary>4 秒・ステレオ・44100Hz の WAV。3.0〜3.2 秒だけ 440Hz のバースト、他は無音。</summary>
    private static void WriteBurstWav(string path)
    {
        const int sampleRate = 44100;
        const int channels = 2;
        var totalFrames = sampleRate * 4;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF".ToCharArray());
        writer.Write(36 + totalFrames * channels * 2);
        writer.Write("WAVE".ToCharArray());
        writer.Write("fmt ".ToCharArray());
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data".ToCharArray());
        writer.Write(totalFrames * channels * 2);
        for (var i = 0; i < totalFrames; i++)
        {
            var t = (double)i / sampleRate;
            var v = t >= 3.0 && t < 3.2
                ? (short)(0.9 * short.MaxValue * Math.Sin(2 * Math.PI * 440 * i / sampleRate))
                : (short)0;
            for (var c = 0; c < channels; c++)
                writer.Write(v);
        }
    }

    private static Clip MakeClip(
        long startFrame = 0, long durationFrames = FileFrames, long inPointFrames = 0,
        bool isReversed = false, double speed = 1.0)
        => new()
        {
            Kind = ClipKind.Audio,
            SourcePath = "dummy.wav",
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            InPointFrames = inPointFrames,
            IsReversed = isReversed,
            Speed = speed
        };

    private static int BucketAt(Clip clip, double fraction, WaveformData data)
        => WaveformMapping.BucketIndexAt(clip, fraction, data.DurationSeconds, Fps, data.BucketCount);

    /// <summary>バースト（3.0 秒）のバケット。4 秒で 2000 バケットなら 1500 付近。</summary>
    private static void AssertBurstBucket(int bucket)
        => Assert.InRange(bucket, 1475, 1525);

    /// <summary>素材時刻 2.0 秒のバケット（1000 付近）。</summary>
    private static void AssertTwoSecondBucket(int bucket)
        => Assert.InRange(bucket, 975, 1025);

    [Fact]
    public void Reader_PlacesBurstAtThreeSeconds()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);

        var data = new WaveformReader().Read(path, BucketCount);

        Assert.Equal(FileSeconds, data.DurationSeconds, 3);
        var burstBucket = Array.IndexOf(data.MaxPeaks, data.MaxPeaks.Max());
        AssertBurstBucket(burstBucket);
    }

    [Fact]
    public void FullRangeClip_MapsFractionToSamePositionInFile()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);
        var data = new WaveformReader().Read(path, BucketCount);
        var clip = MakeClip(); // ファイル全体を使う。

        Assert.Equal(0, BucketAt(clip, 0.0, data));
        AssertTwoSecondBucket(BucketAt(clip, 0.5, data));
        AssertBurstBucket(BucketAt(clip, 0.75, data));
    }

    [Fact]
    public void FirstHalfClip_NeverReachesBurstBucket()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);
        var data = new WaveformReader().Read(path, BucketCount);
        // 使用範囲はファイル前半（0〜2 秒）。バースト（3 秒）は鳴らないので、
        // 波形のどこにもバーストのバケット（1500 付近）が出てはいけない。
        var clip = MakeClip(durationFrames: FileFrames / 2);

        for (var f = 0.0; f <= 1.0001; f += 0.05)
            Assert.InRange(BucketAt(clip, Math.Min(f, 1.0), data), 0, 1025);
        AssertTwoSecondBucket(BucketAt(clip, 1.0, data)); // 右端＝素材 2.0 秒。
    }

    [Fact]
    public void SecondHalfClip_StartsAtTwoSeconds_AndBurstIsInTheMiddle()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);
        var data = new WaveformReader().Read(path, BucketCount);
        // 使用範囲はファイル後半（2〜4 秒）。バースト（3 秒）はクリップの真ん中で鳴る。
        var clip = MakeClip(durationFrames: FileFrames / 2, inPointFrames: FileFrames / 2);

        AssertTwoSecondBucket(BucketAt(clip, 0.0, data)); // 左端＝素材 2.0 秒。
        AssertBurstBucket(BucketAt(clip, 0.5, data));     // 真ん中＝素材 3.0 秒。
    }

    [Fact]
    public void ReversedSecondHalfClip_FlipsWithinUsedRange()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);
        var data = new WaveformReader().Read(path, BucketCount);
        // 逆再生：左端では素材の末尾（4 秒）、右端では使用範囲の先頭（2 秒）が鳴る。
        // 反転は使用範囲の中で起きる（ファイル全体の反転ではない）。
        var clip = MakeClip(durationFrames: FileFrames / 2, inPointFrames: FileFrames / 2, isReversed: true);

        Assert.InRange(BucketAt(clip, 0.0, data), 1975, BucketCount - 1);
        AssertBurstBucket(BucketAt(clip, 0.5, data));
        AssertTwoSecondBucket(BucketAt(clip, 1.0, data));
    }

    [Fact]
    public void Speed2Clip_UsesTwiceTheSourceRange()
    {
        using var temp = new TempDirectory();
        var path = temp.File("burst.wav");
        WriteBurstWav(path);
        var data = new WaveformReader().Read(path, BucketCount);
        // 2 倍速：タイムライン 1 秒（30 フレーム）で素材 2 秒分進む。
        var clip = MakeClip(durationFrames: 30, speed: 2.0);

        AssertTwoSecondBucket(BucketAt(clip, 1.0, data)); // 右端＝素材 2.0 秒。
        Assert.InRange(BucketAt(clip, 0.5, data), 475, 525); // 真ん中＝素材 1.0 秒。
    }

    [Fact]
    public void BucketIndex_GuardsInvalidInputs()
    {
        Assert.Equal(0, WaveformMapping.BucketIndex(1.0, 0, BucketCount));
        Assert.Equal(0, WaveformMapping.BucketIndex(1.0, -1, BucketCount));
        Assert.Equal(0, WaveformMapping.BucketIndex(double.NaN, FileSeconds, BucketCount));
        Assert.Equal(0, WaveformMapping.BucketIndex(-0.5, FileSeconds, BucketCount));
        Assert.Equal(BucketCount - 1, WaveformMapping.BucketIndex(99.0, FileSeconds, BucketCount));
        Assert.Equal(0, WaveformMapping.BucketIndex(1.0, FileSeconds, 0));
    }
}
