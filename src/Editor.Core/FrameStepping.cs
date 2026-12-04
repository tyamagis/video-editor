// フレーム⇔秒の変換と、フレーム単位の再生ヘッド移動（コマ送り／コマ戻し）の計算。
// 位置モデルはフレーム（プロジェクトのフレームレートがグリッド）が正であり、
// 秒はメディア境界（ffmpeg・音声処理）でのみ現れる。変換はここに寄せて
// テストで担保し、各層が勝手な換算をしないようにする。

namespace Editor.Core;

/// <summary>フレームと秒の変換。変換の丸め規則はここだけが持つ。</summary>
public static class FrameTime
{
    /// <summary>フレームレートが不正（0以下）のときに使う代替値。ProjectStore の読み込み時クランプと同じ 30。</summary>
    public const int FallbackFrameRate = 30;

    /// <summary>有効なフレームレート。不正値は代替値に丸める。</summary>
    public static int EffectiveFrameRate(int frameRate)
        => frameRate > 0 ? frameRate : FallbackFrameRate;

    /// <summary>1フレームの長さ（秒）＝ 1 / フレームレート。</summary>
    public static double FrameDurationSeconds(int frameRate)
        => 1.0 / EffectiveFrameRate(frameRate);

    /// <summary>フレーム位置を秒にする（メディア境界用）。</summary>
    public static double ToSeconds(long frame, int frameRate)
        => frame / (double)EffectiveFrameRate(frameRate);

    /// <summary>フレーム位置（非整数）を秒にする（書き出しサンプリング用）。</summary>
    public static double ToSeconds(double frame, int frameRate)
        => frame / EffectiveFrameRate(frameRate);

    /// <summary>
    /// 秒を最も近いフレームにする。ちょうど中間（0.5フレーム）の場合は
    /// 0から遠い方へ丸める（AwayFromZero）。非有限値は 0、負値はそのまま
    /// （クランプは呼び出し側の責務）。
    /// </summary>
    public static long ToFrame(double seconds, int frameRate)
    {
        if (!double.IsFinite(seconds))
            return 0;
        return (long)Math.Round(seconds * EffectiveFrameRate(frameRate), MidpointRounding.AwayFromZero);
    }
}

/// <summary>フレーム単位のシークに使う純粋な計算。</summary>
public static class FrameStepping
{
    /// <summary>フレームレートが不正（0以下）のときに使う代替値。FrameTime と同じ 30。</summary>
    public const int FallbackFrameRate = FrameTime.FallbackFrameRate;

    /// <summary>有効なフレームレート。不正値は代替値に丸める。</summary>
    public static int EffectiveFrameRate(int frameRate)
        => FrameTime.EffectiveFrameRate(frameRate);

    /// <summary>1フレームの長さ（秒）＝ 1 / フレームレート。</summary>
    public static double FrameDurationSeconds(int frameRate)
        => FrameTime.FrameDurationSeconds(frameRate);

    /// <summary>
    /// 現在フレームから指定フレーム数だけ前後に移動したフレーム。
    /// 位置はもともと整数フレームなので誤差は溜まらない。結果は
    /// [0, durationFrames] にクランプし、末尾ちょうどにも到達できる。
    /// </summary>
    public static long StepByFrames(long currentFrame, int frames, long durationFrames)
        => Math.Clamp(currentFrame + frames, 0, Math.Max(0, durationFrames));
}

/// <summary>
/// プロジェクトのフレームレートとして UI が提示する選択肢。
/// プロジェクトのフレームレートはタイムラインのグリッドそのもの
/// （書き出しダイアログのフレームレートとは別物）。選択肢の単一の
/// 置き場所としてここに持つ（GridModeSelection と同じ流儀）。
/// </summary>
public static class ProjectFrameRates
{
    /// <summary>選択肢として提示するフレームレート（この順で並べる）。</summary>
    public static IReadOnlyList<int> Options { get; } =
        Array.AsReadOnly(new[] { 24, 30, 60 });

    /// <summary>選択肢にあるフレームレートか（UI からの設定はこの範囲に限る）。</summary>
    public static bool IsSupported(int frameRate) => Options.Contains(frameRate);
}
