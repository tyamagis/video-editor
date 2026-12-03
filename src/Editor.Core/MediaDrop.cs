// Explorer からタイムラインへの直接ドロップ（段階A・A2）の判定ロジック。
// WPF のドラッグ＆ドロップ自体は UI 側（TimelineControl）が担い、ここは
// 「拡張子→対応種別」「ドロップ行→トラック解決」「プール登録済み判定」という
// 切り出せる判定だけを持つ（単体テストで担保する）。

using System.IO;

namespace Editor.Core;

/// <summary>ドロップされたファイルの拡張子から分かる分類。</summary>
public enum MediaFileCategory
{
    /// <summary>動画・音声ファイル（プローブで映像／音声を判定する）。</summary>
    Media,
    /// <summary>画像ファイル。</summary>
    Image,
    /// <summary>メディアとして読み込めない拡張子。</summary>
    Unsupported
}

/// <summary>ファイルパスの拡張子によるメディア分類。対応拡張子は読み込みダイアログのフィルタと揃える。</summary>
public static class MediaFileClassification
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".wav", ".mp3", ".m4a", ".aac"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg"
    };

    /// <summary>パスを拡張子で分類する。null・空・拡張子なしは Unsupported。</summary>
    public static MediaFileCategory Classify(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return MediaFileCategory.Unsupported;
        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension))
            return MediaFileCategory.Unsupported;
        if (MediaExtensions.Contains(extension))
            return MediaFileCategory.Media;
        if (ImageExtensions.Contains(extension))
            return MediaFileCategory.Image;
        return MediaFileCategory.Unsupported;
    }

    /// <summary>メディアとして読み込みを試みてよい拡張子か。</summary>
    public static bool IsSupported(string? path) => Classify(path) != MediaFileCategory.Unsupported;
}

/// <summary>ドロップ先（行・トラック）の解決と、プール登録済み判定。</summary>
public static class TimelineDropTarget
{
    /// <summary>
    /// ドロップ行（トラックのインデックス）から配置先トラックを決める。
    /// 行のトラックがクリップ種別と合えばそのトラック、合わなければ種別の
    /// 最初のトラック（従来挙動のフォールバック）。行が特定できない
    /// （null・範囲外）場合も最初のトラック。合うトラックが無ければ null
    /// （呼び出し側が新規作成する）。
    /// </summary>
    public static Track? ResolveTrack(EditorProject project, ClipKind clipKind, int? rowIndex)
    {
        if (rowIndex is { } index && index >= 0 && index < project.Tracks.Count)
        {
            var rowTrack = project.Tracks[index];
            if (ClipTrackCompatibility.CanPlace(clipKind, rowTrack.Kind))
                return rowTrack;
        }
        var required = ClipTrackCompatibility.RequiredTrackKind(clipKind);
        return project.Tracks.FirstOrDefault(t => t.Kind == required);
    }

    /// <summary>
    /// Y座標（タイムライン描画座標）からトラックのインデックスを求める。
    /// ルーラー（headerHeight）より上、トラック間の隙間（trackGap）、
    /// 最終トラックより下は null（行を特定できない）。
    /// </summary>
    public static int? TrackIndexAtY(double y, double headerHeight, double trackHeight, double trackGap, int trackCount)
    {
        if (trackCount <= 0 || y < headerHeight)
            return null;
        var pitch = trackHeight + trackGap;
        if (pitch <= 0)
            return null;
        var relative = y - headerHeight;
        var index = (int)Math.Floor(relative / pitch);
        if (index < 0 || index >= trackCount)
            return null;
        var offsetInRow = relative - index * pitch;
        return offsetInRow <= trackHeight ? index : null;
    }

    /// <summary>
    /// プール登録済みのパスとドロップされたパスが同じファイルか。
    /// Windows パスの流儀で大文字小文字を区別しない。null・空は一致しない。
    /// </summary>
    public static bool IsSamePath(string? poolPath, string? droppedPath)
    {
        if (string.IsNullOrEmpty(poolPath) || string.IsNullOrEmpty(droppedPath))
            return false;
        return string.Equals(poolPath, droppedPath, StringComparison.OrdinalIgnoreCase);
    }
}
