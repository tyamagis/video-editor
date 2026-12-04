// プレビュー音声キューの長さ制限（NAudio）。
// プレビューはクリップ単位で鳴らすため、出力は「そのキューがタイムライン上で
// 鳴ってよい長さ」で必ず終わらなければならない。AudioFileReader は素材
// ファイルの末尾まで読み続けるので、上限フレーム数を超えたら 0 を返して
// 出力を終わらせる（旧方式はこの制限が無く、前方クリップの音がクリップ
// 終端を過ぎてもギャップ区間まで鳴り続けていた）。
// 制限は出力フレーム数で数えるため、速度変更（リサンプリング）後でも
// タイムライン上の長さと一致する。

using NAudio.Wave;

namespace Editor.Audio;

/// <summary>ISampleProvider の出力を最大フレーム数で打ち切るプロバイダ。</summary>
public sealed class LimitedSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private long _framesRemaining;

    /// <param name="source">入力。</param>
    /// <param name="maxFrames">出力してよい最大フレーム数（チャンネル単位ではない）。0以下なら無音。</param>
    public LimitedSampleProvider(ISampleProvider source, long maxFrames)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _framesRemaining = Math.Max(0, maxFrames);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        if (_framesRemaining <= 0)
            return 0;
        var framesWanted = count / _channels;
        if (framesWanted <= 0)
            return 0;
        var framesToRead = (int)Math.Min(framesWanted, _framesRemaining);
        var read = _source.Read(buffer, offset, framesToRead * _channels);
        _framesRemaining -= read / _channels;
        return read;
    }
}
