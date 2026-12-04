// プレビュー音声の長さ制限のテスト（実機確認の残件・事象2の回帰）。
// 旧方式は AudioFileReader をクリップ終端で止める仕組みが無く、素材ファイルの
// 末尾まで鳴り続けた（前方クリップの音がギャップでも流れ続ける）。
// キューは「タイムライン上で鳴ってよい長さ」だけを上限として持ち、
// 出力は上限フレーム数で必ず終わる。本テストはその制限プロバイダと、
// プレーヤーが実際に組み立てる出力チェーン（WAV 実ファイル）を検証する。

using Editor.Audio;
using NAudio.Wave;
using Xunit;

namespace Editor.Tests;

public sealed class PreviewAudioLimitTests
{
    /// <summary>無限に同じ値を返すスタブ（モノラル）。</summary>
    private sealed class InfiniteProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(8000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
                buffer[offset + i] = 0.25f;
            return count;
        }
    }

    private static int ReadAll(ISampleProvider provider, int chunk = 4096)
    {
        var buffer = new float[chunk];
        var total = 0;
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
            total += read;
        return total;
    }

    [Fact]
    public void Limited_StopsExactlyAtMaxFrames()
    {
        var limited = new LimitedSampleProvider(new InfiniteProvider(), maxFrames: 100);
        Assert.Equal(100, ReadAll(limited, chunk: 30));
        Assert.Equal(0, limited.Read(new float[16], 0, 16));
    }

    [Fact]
    public void Limited_ZeroMaxFrames_ReturnsNothing()
    {
        var limited = new LimitedSampleProvider(new InfiniteProvider(), maxFrames: 0);
        Assert.Equal(0, limited.Read(new float[16], 0, 16));
    }

    [Fact]
    public void Limited_ShorterThanSource_PassesThroughUntilSourceEnds()
    {
        var finite = new FiniteProvider(samples: 50);
        var limited = new LimitedSampleProvider(finite, maxFrames: 100);
        Assert.Equal(50, ReadAll(limited));
    }

    private sealed class FiniteProvider : ISampleProvider
    {
        private int _remaining;
        public FiniteProvider(int samples) => _remaining = samples;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(8000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, _remaining);
            for (var i = 0; i < n; i++)
                buffer[offset + i] = 0.5f;
            _remaining -= n;
            return n;
        }
    }

    /// <summary>PCM16 モノラル WAV（サンプル値 = フレーム番号のランプ）。</summary>
    private static void WritePcm16Wav(string path, int sampleRate, short[] samples)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        var dataBytes = samples.Length * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write(sample);
    }

    private static List<float> ReadAllFloats(IWaveProvider provider)
    {
        var values = new List<float>();
        var chunk = new byte[4 * 1024];
        int n;
        while ((n = provider.Read(chunk, 0, chunk.Length)) > 0)
            for (var i = 0; i + 4 <= n; i += 4)
                values.Add(BitConverter.ToSingle(chunk, i));
        return values;
    }

    [Fact]
    public void CueProvider_Forward_StopsAtCueDuration_NotFileEnd()
    {
        using var temp = new TempDirectory();
        var path = temp.File("ramp.wav");
        // 1秒（8000サンプル）の素材。0.25秒から 0.5 秒ぶんだけ鳴らす。
        WritePcm16Wav(path, 8000, Enumerable.Range(0, 8000).Select(i => (short)i).ToArray());

        var source = new AudioPreviewSource(path, 0.25, MaxDurationSeconds: 0.5);
        var (provider, resource) = AudioPreviewPlayer.CreateCueProvider(source);
        using var _ = resource;

        var values = ReadAllFloats(provider);
        // ファイル末尾（残り0.75秒=6000）まで流れず、上限の 4000 フレームで終わる。
        Assert.Equal(4000, values.Count);
        Assert.Equal(2000 / 32768f, values[0], precision: 4);
        Assert.Equal(5999 / 32768f, values[^1], precision: 4);
    }

    [Fact]
    public void CueProvider_Forward_WithoutDuration_RunsToFileEnd()
    {
        using var temp = new TempDirectory();
        var path = temp.File("ramp.wav");
        WritePcm16Wav(path, 8000, Enumerable.Range(0, 8000).Select(i => (short)i).ToArray());

        var source = new AudioPreviewSource(path, 0.25);
        var (provider, resource) = AudioPreviewPlayer.CreateCueProvider(source);
        using var _ = resource;

        var values = ReadAllFloats(provider);
        Assert.Equal(6000, values.Count);
    }

    [Fact]
    public void CueProvider_Speed_StopsAtTimelineDuration()
    {
        using var temp = new TempDirectory();
        var path = temp.File("ramp.wav");
        WritePcm16Wav(path, 8000, Enumerable.Range(0, 8000).Select(i => (short)i).ToArray());

        // 2倍速でタイムライン 0.25 秒ぶん → 出力 2000 フレーム、素材は 4000 フレーム進む。
        var source = new AudioPreviewSource(path, 0, Speed: 2.0, MaxDurationSeconds: 0.25);
        var (provider, resource) = AudioPreviewPlayer.CreateCueProvider(source);
        using var _ = resource;

        var values = ReadAllFloats(provider);
        Assert.Equal(2000, values.Count);
        Assert.Equal(3998 / 32768f, values[^1], precision: 3);
    }
}
