// MainViewModel の分割ファイル（partial）。トラック追加（段階A・A1）。

using Editor.Core;

namespace Editor.App;

public sealed partial class MainViewModel
{
    /// <summary>
    /// トラックを1本追加する（段階A・A1）。名前は種別ごとの連番
    /// （「ビデオ 2」など。既存の自動生成名「ビデオ 1」と同じ流儀で、
    /// 同名があれば空いている番号まで進める）。追加は1回の編集として
    /// Undo できる（BeginEdit のスナップショットに載る）。
    /// </summary>
    public Track AddTrack(TrackKind kind)
    {
        BeginEdit();
        var baseName = kind switch
        {
            TrackKind.Video => "ビデオ",
            TrackKind.Audio => "オーディオ",
            TrackKind.Text => "テキスト",
            _ => "トラック"
        };
        var number = Project.Tracks.Count(t => t.Kind == kind) + 1;
        string name;
        do
        {
            name = $"{baseName} {number}";
            number++;
        }
        while (Project.Tracks.Any(t => t.Name == name));

        var track = Project.AddTrack(kind, name);
        NotifyTimelineChanged();
        StatusMessage = $"トラックを追加しました：{name}";
        return track;
    }

    /// <summary>
    /// 選択中クリップを別のトラックへ移動する（段階A・A1。Core の
    /// MoveClipToTrack に載せ、種別が合わなければステータスで知らせる）。
    /// タイムライン上の縦ドラッグでも同じ Core 操作を使う。
    /// </summary>
    public bool MoveSelectedClipToTrack(Track targetTrack)
    {
        var clip = SelectedClip;
        if (clip is null)
            return false;
        if (!ClipTrackCompatibility.CanPlace(clip, targetTrack))
        {
            StatusMessage = $"「{clip.Name}」は{targetTrack.Name}（{targetTrack.Kind}）には置けません。";
            return false;
        }
        BeginEdit();
        TimelineEditor.MoveClipToTrack(Project, clip, targetTrack);
        NotifyTimelineChanged();
        StatusMessage = $"クリップを移動しました：{clip.Name} → {targetTrack.Name}";
        return true;
    }
}
