// プローブ結果。素材の基本情報。
// 純粋なデータで ffmpeg 依存はないため Core に置く
// （以前は Editor.Media.MediaProbe.cs にあったものを移動。型名・メンバーは不変）。

namespace Editor.Core;

/// <summary>プローブ結果。素材の基本情報。</summary>
/// <param name="FrameRate">平均フレームレート（avg_frame_rate）。VFR 素材では最大レート
/// （r_frame_rate）ではなくこちらが実フレーム密度に近い。</param>
/// <param name="IsVariableFrameRate">平均レートと最大レートが食い違う VFR 素材か。
/// フレーム番号 = 時刻 × fps の等間隔前提が成り立たないため、逆再生プレビューの
/// チャンクキャッシュはこの素材には使わない（StreamingFrameSource 参照）。</param>
/// <param name="VideoDuration">映像ストリーム自身の公称長。コンテナ長（Duration）は
/// 音声など他のストリームで水増しされることがあり（例：映像 3.8 秒・音声 4.0 秒の
/// ファイルでは Duration = 4.0 秒になる）、映像の終端判定にコンテナ長を使うと
/// 映像が実際に終わっている区間まで「素材の範囲内」と誤判定する。映像の終端は
/// こちらを基準にする。取れない素材では null（Duration で代用する）。</param>
public sealed record MediaInfo(
    string Path,
    TimeSpan Duration,
    int Width,
    int Height,
    double FrameRate,
    bool HasVideo,
    bool HasAudio,
    string? VideoCodec,
    string? AudioCodec,
    bool IsVariableFrameRate = false,
    TimeSpan? VideoDuration = null);
