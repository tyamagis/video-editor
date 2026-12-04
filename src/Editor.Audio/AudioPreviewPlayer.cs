// プレビュー再生時の音声出力（NAudio）。
// プレビュー音声はタイムライン評価に従う（スケジューリングは Core の
// PreviewAudioScheduler）。再生側はクリップ単位のキューを開始・停止し、
// 各キューは「タイムライン上で鳴ってよい長さ」（MaxDurationSeconds）を
// 上限として持つため、クリップ終端で必ず止まり、素材ファイルの末尾まで
// 鳴り続けることはない。音声は実時間で進む。再生ヘッドも経過時間ベースの
// 時計（PlaybackClock）で実時間に追随させるため、長時間再生でも両者の
// ずれは溜まらない（旧方式は Timer の Tick 数で再生ヘッドを進めていた
// ため、Tick の遅れがそのまま音声とのずれになり、停止→再開で違う時間が
// 鳴っていた）。
// 逆再生クリップは、使う区間をデコードして逆向きに読むストリームで鳴らす
// （ReversedAudioStream。WaveOut に逆再生の仕組みは無いため）。
// 速度変更クリップは、順再生は TempoSampleProvider（リサンプリング）、
// 逆再生は ReversedAudioStream のステップ幅で速度を変えて鳴らす。
// どちらもピッチが変わる（書き出しの atempo はピッチ保持。プレビューは確認用）。

using Editor.Core;
using NAudio.Wave;

namespace Editor.Audio;

/// <summary>プレビューで鳴らす音源1つ。StartSeconds は再生ヘッド位置の素材内時刻。</summary>
/// <param name="Path">素材ファイルへのパス。</param>
/// <param name="StartSeconds">再生ヘッド位置の素材内時刻（秒）。</param>
/// <param name="IsReversed">逆再生するか。</param>
/// <param name="SourceStartSeconds">逆再生時にデコードする区間の開始（イン点、秒）。順再生では使わない。</param>
/// <param name="SourceEndSeconds">逆再生時にデコードする区間の終了（イン点＋長さ、秒）。順再生では使わない。</param>
/// <param name="Gain">ノーマライズなどで決めた線形倍率（1.0 が等倍。書き出しの ffmpeg volume フィルタと同じ倍率）。</param>
/// <param name="Speed">再生速度（倍率、1.0 が等速）。プレビューではリサンプリングで速度を変えるためピッチも変わる（書き出しは atempo でピッチ保持。プレビューは確認用で書き出しが正）。</param>
/// <param name="MaxDurationSeconds">このキューが鳴ってよい長さ（タイムライン秒）。クリップ終端までの残り長さ。無限大なら素材の終わりまで。</param>
public sealed record AudioPreviewSource(
    string Path,
    double StartSeconds,
    bool IsReversed = false,
    double SourceStartSeconds = 0,
    double SourceEndSeconds = 0,
    double Gain = 1.0,
    double Speed = 1.0,
    IReadOnlyList<GainBreakpoint>? GainEnvelope = null,
    double EnvelopeStartLocalSeconds = 0,
    double MaxDurationSeconds = double.PositiveInfinity);

/// <summary>プレビュー用の簡易オーディオプレーヤー。クリップ単位のキューを同時に鳴らす。</summary>
public sealed class AudioPreviewPlayer : IDisposable
{
    private readonly Dictionary<string, (IWavePlayer Output, IDisposable Resource)> _cues = new();

    public bool IsPlaying => _cues.Values.Any(p => p.Output.PlaybackState == PlaybackState.Playing);

    /// <summary>キー（クリップ Id）で音源を1つ鳴らし始める。同じキーが鳴っていれば鳴らし直す。読めない素材は鳴らさない。</summary>
    public void StartCue(string key, AudioPreviewSource source)
    {
        StopCue(key);

        IWaveProvider? provider;
        IDisposable? resource;
        try
        {
            (provider, resource) = CreateCueProvider(source);
        }
        catch
        {
            return; // 読めない素材は鳴らさない。
        }
        if (provider is null || resource is null)
            return;

        var output = new WaveOutEvent();
        try
        {
            output.Init(provider);
            output.Play();
            _cues[key] = (output, resource);
        }
        catch
        {
            output.Dispose();
            resource.Dispose();
        }
    }

    /// <summary>キーの音源を止める。鳴っていなければ何もしない。</summary>
    public void StopCue(string key)
    {
        if (!_cues.Remove(key, out var cue))
            return;
        try { cue.Output.Stop(); } catch { /* 終了時の状態は問わない */ }
        cue.Output.Dispose();
        cue.Resource.Dispose();
    }

    /// <summary>
    /// キュー1つ分の出力チェーンを組み立てる：素材の読み取り（開始位置への
    /// シーク、速度・包絡・ゲインの適用）に、キューの長さ上限
    /// （LimitedSampleProvider）を付けて返す。逆再生はデコード済み区間を
    /// 逆向きに読むストリーム自体が残り長さで終わるが、上限も併せて付ける。
    /// 区間が空・デコードできない場合は (null, null)。
    /// </summary>
    internal static (IWaveProvider? Provider, IDisposable? Resource) CreateCueProvider(
        AudioPreviewSource source)
    {
        ISampleProvider samples;
        IDisposable resource;
        if (source.IsReversed)
        {
            var stream = CreateReversedReader(source);
            if (stream is null)
                return (null, null);
            samples = stream.ToSampleProvider();
            resource = stream;
        }
        else if (Math.Abs(Clip.ClampSpeed(source.Speed) - 1.0) > 1e-9)
        {
            var (provider, reader) = CreateSpeededSampleProvider(source);
            samples = provider;
            resource = reader;
        }
        else
        {
            var (provider, reader) = CreateForwardSampleProvider(source);
            samples = provider;
            resource = reader;
        }

        if (double.IsFinite(source.MaxDurationSeconds))
        {
            var maxFrames = (long)Math.Round(
                Math.Max(0, source.MaxDurationSeconds) * samples.WaveFormat.SampleRate);
            samples = new LimitedSampleProvider(samples, maxFrames);
        }
        return (new FloatWaveProvider(samples), resource);
    }

    /// <summary>
    /// 速度変更ありの順再生用プロバイダ。AudioFileReader を TempoSampleProvider
    /// （線形補間のリサンプリング。ピッチも変わる）で包んで返す。
    /// ゲインはプロバイダ側で掛ける（書き出しの volume フィルタと同じ倍率）。
    /// </summary>
    internal static (ISampleProvider Provider, AudioFileReader Reader) CreateSpeededSampleProvider(
        AudioPreviewSource source)
    {
        var reader = new AudioFileReader(source.Path);
        var clamped = Math.Clamp(source.StartSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05));
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        var provider = new TempoSampleProvider(
            reader.ToSampleProvider(), Clip.ClampSpeed(source.Speed), source.Gain,
            source.GainEnvelope, source.EnvelopeStartLocalSeconds);
        return (provider, reader);
    }

    /// <summary>速度変更ありの順再生用リーダー（IWaveProvider 形）。</summary>
    internal static (IWaveProvider Provider, AudioFileReader Reader) CreateSpeededReader(
        AudioPreviewSource source)
    {
        var (provider, reader) = CreateSpeededSampleProvider(source);
        return (new FloatWaveProvider(provider), reader);
    }

    /// <summary>
    /// 順再生（等速）用プロバイダ。包絡があれば EnvelopeSampleProvider で
    /// 時刻変化するゲインを掛け（静的ゲインも合成）、無ければ静的ゲインを
    /// AudioFileReader.Volume で掛ける。
    /// </summary>
    internal static (ISampleProvider Provider, AudioFileReader Reader) CreateForwardSampleProvider(
        AudioPreviewSource source)
    {
        var reader = new AudioFileReader(source.Path);
        var clamped = Math.Clamp(source.StartSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05));
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        if (source.GainEnvelope is not null)
        {
            var provider = new EnvelopeSampleProvider(
                reader.ToSampleProvider(), source.GainEnvelope, source.EnvelopeStartLocalSeconds, source.Gain);
            return (provider, reader);
        }
        // ゲインは AudioNormalizer の上限（+40 dB = 100倍）までに丸める。
        reader.Volume = (float)Math.Clamp(source.Gain, 0, AudioNormalizer.MaxGainLinear);
        return (reader.ToSampleProvider(), reader);
    }

    /// <summary>
    /// 包絡ありの等速順再生用リーダー（IWaveProvider 形）。AudioFileReader.Volume
    /// （静的）ではなく EnvelopeSampleProvider で時刻変化するゲインを掛ける。
    /// </summary>
    internal static (IWaveProvider Provider, AudioFileReader Reader) CreateEnvelopedReader(
        AudioPreviewSource source)
    {
        var reader = new AudioFileReader(source.Path);
        var clamped = Math.Clamp(source.StartSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05));
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        var provider = new EnvelopeSampleProvider(
            reader.ToSampleProvider(), source.GainEnvelope!, source.EnvelopeStartLocalSeconds, source.Gain);
        return (new FloatWaveProvider(provider), reader);
    }

    /// <summary>
    /// 逆再生用のリーダー。クリップの使用区間だけデコードし、
    /// 再生ヘッド位置の素材時刻から逆向きに読むストリームを作る。
    /// ゲインはデコード済みのサンプルに直接掛ける（DecodeRange は毎回
    /// 新規の配列を返すため、書き換えても他の再生には影響しない）。
    /// 区間が空・デコードできない場合は null（そのクリップは鳴らさない）。
    /// </summary>
    internal static WaveStream? CreateReversedReader(AudioPreviewSource source)
    {
        var (format, samples) = ReversedAudioDecoder.DecodeRange(
            source.Path, source.SourceStartSeconds, source.SourceEndSeconds);
        if (samples.Length == 0)
            return null;
        var gain = Math.Clamp(source.Gain, 0, AudioNormalizer.MaxGainLinear);
        if (Math.Abs(gain - 1.0) > 1e-6)
        {
            var g = (float)gain;
            for (var i = 0; i < samples.Length; i++)
                samples[i] *= g;
        }
        var startFrame = (int)Math.Round(
            (source.StartSeconds - source.SourceStartSeconds) * format.SampleRate);
        // 速度変更はステップ幅で対応する（素材フレームを速度分だけ飛ばし／重ねて読む）。
        // 包絡はストリーム側で出力フレーム位置（タイムライン時刻）ごとに掛ける。
        return new ReversedAudioStream(format, samples, startFrame, Clip.ClampSpeed(source.Speed),
            source.GainEnvelope, source.EnvelopeStartLocalSeconds);
    }

    /// <summary>鳴っているキューを全て止める。</summary>
    public void Stop()
    {
        foreach (var key in _cues.Keys.ToList())
            StopCue(key);
    }

    public void Dispose() => Stop();
}
