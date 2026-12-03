// クリップ種別とトラック種別の対応（段階A・A1）。
// 配置規則の正本はここだけが持つ：映像・画像・可視化・単色背景は映像トラック、
// 音声は音声トラック、テキストはテキストトラック。
// 既存の配置コード（素材追加は映像／音声トラック、可視化追加は映像トラック、
// テキスト追加・歌詞流し込みはテキストトラック）と一致する。

namespace Editor.Core;

/// <summary>クリップ種別 → 置けるトラック種別の対応。</summary>
public static class ClipTrackCompatibility
{
    /// <summary>クリップ種別が属するトラック種別。</summary>
    public static TrackKind RequiredTrackKind(ClipKind clipKind) => clipKind switch
    {
        ClipKind.Video or ClipKind.Image or ClipKind.Visualization or ClipKind.SolidColor => TrackKind.Video,
        ClipKind.Audio => TrackKind.Audio,
        ClipKind.Text => TrackKind.Text,
        _ => throw new ArgumentOutOfRangeException(nameof(clipKind), clipKind, "未知のクリップ種別です。")
    };

    /// <summary>そのクリップ種別をそのトラック種別に置けるか。</summary>
    public static bool CanPlace(ClipKind clipKind, TrackKind trackKind)
        => RequiredTrackKind(clipKind) == trackKind;

    /// <summary>そのクリップをそのトラックに置けるか。</summary>
    public static bool CanPlace(Clip clip, Track track)
        => CanPlace(clip.Kind, track.Kind);
}
