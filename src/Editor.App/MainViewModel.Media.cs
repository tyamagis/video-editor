// MainViewModel の分割ファイル（partial）。素材の読み込み、タイムラインへの配置、テキストクリップ追加、歌詞インポート。

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using Editor.Audio;
using Editor.Core;
using Editor.Media;
using Editor.Render;
using SkiaSharp;

namespace Editor.App;

public sealed partial class MainViewModel
{
    /// <summary>素材を読み込み、プールに追加する。音声つき素材は波形も作る。</summary>
    public async Task AddMediaAsync(string path)
    {
        var info = await _mediaProbe.ProbeAsync(path).ConfigureAwait(true);
        var item = new MediaItem { SourcePath = path, Info = info };
        // 同じパスの再読み込みは二重登録せず、新しいプローブ結果で置き換える
        // （プロジェクト側のプール保存も同じ規則：EditorProject.ReplaceMediaPool）。
        var existingIndex = -1;
        for (var i = 0; i < MediaItems.Count; i++)
        {
            if (TimelineDropTarget.IsSamePath(MediaItems[i].SourcePath, path))
            {
                existingIndex = i;
                break;
            }
        }
        if (existingIndex >= 0)
            MediaItems[existingIndex] = item;
        else
            MediaItems.Add(item);
        SyncMediaPoolFromItems();

        if (info.HasAudio)
        {
            // 波形もキャッシュ対象。プロジェクトのキャッシュフォルダが決まっていれば
            // ディスクキャッシュを使い、無ければ読み直す（2回目の読み込みが速くなる）。
            var waveform = await Task.Run(() => _waveformCache.GetOrRead(path)).ConfigureAwait(true);
            Waveforms[path] = waveform;
        }

        StatusMessage = $"読み込みました：{item.Name}";
    }

    /// <summary>
    /// 素材プールの現在内容をプロジェクトへ写す（段階C・C3。保存時に永続化される）。
    /// プールの変更はプロジェクトの編集として扱わない（アンドゥ対象にしない）ため
    /// BeginEdit は呼ばない。保存・自動保存のシリアライズにそのまま含まれる。
    /// </summary>
    public void SyncMediaPoolFromItems()
        => Project.ReplaceMediaPool(MediaItems.Select(m => MediaPoolItem.FromMediaInfo(m.Info)));

    /// <summary>
    /// プロジェクトの素材プール保存からプール表示を再構築する（プロジェクトが
    /// 差し替わったときに Project の setter から呼ぶ）。再プローブはしない
    /// （保存済みのプローブ情報を使う）。実ファイルが無い素材も項目として残し、
    /// MediaItem.IsMissing で「見つかりません」と表示する。波形キャッシュは
    /// 従来どおり配置・再生時に必要になってから作る。
    /// </summary>
    public void RebuildMediaItemsFromPool()
    {
        MediaItems.Clear();
        foreach (var poolItem in Project.MediaPool)
            MediaItems.Add(new MediaItem { SourcePath = poolItem.SourcePath, Info = poolItem.ToMediaInfo() });
        SelectedMediaItem = null;
        OnPropertyChanged(nameof(MediaItems));
    }

    /// <summary>
    /// 単色背景クリップを再生ヘッド位置に追加する（段階C・C2。「背景を作る」入口）。
    /// 背景はプロジェクト全体を覆うのが基本のため、配置先は映像トラックのうち
    /// 最も下（先頭）のトラックとし、長さはプロジェクト全体（最低5秒）。
    /// 色は既定で黒。以後はインスペクタで色を変え、通常クリップと同じ変換・
    /// エフェクトを付けられる。プロジェクト解像度が変われば描画も追従する。
    /// </summary>
    public void AddSolidColorClip()
    {
        BeginEdit();
        var track = Project.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video)
            ?? Project.AddTrack(TrackKind.Video, "ビデオ 1");

        var durationFrames = Math.Max(
            Project.DurationFrames - PlayheadFrame,
            5L * FrameTime.EffectiveFrameRate(Project.FrameRate));
        var clip = new Clip
        {
            Name = "背景（単色）",
            Kind = ClipKind.SolidColor,
            FillColorHex = "#FF000000",
            StartFrame = PlayheadFrame,
            DurationFrames = durationFrames
        };
        track.Clips.Add(clip);
        SelectedClip = clip;
        NotifyTimelineChanged();
        StatusMessage = "背景クリップを追加しました：背景（単色）。色はインスペクタで変更できます。";
    }

    /// <summary>選択中の素材をタイムラインに配置する。開始フレームを省略すると末尾に置く。</summary>
    public void AddMediaToTimeline(MediaItem item) => AddMediaToTimeline(item, null);

    public void AddMediaToTimeline(MediaItem item, long? startFrame) => AddMediaToTimeline(item, startFrame, null);

    /// <summary>
    /// 素材をタイムラインに配置する。dropRowIndex（ドロップした行）があれば、
    /// その行のトラックが種別と合うときにそこへ置く（段階A・A2）。
    /// 行が特定できない・種別が合わない場合は種別の最初のトラック（従来挙動）。
    /// </summary>
    public void AddMediaToTimeline(MediaItem item, long? startFrame, int? dropRowIndex)
    {
        BeginEdit();
        var kind = item.Info.HasVideo ? TrackKind.Video : TrackKind.Audio;
        var clipKind = item.Info.HasVideo ? ClipKind.Video : ClipKind.Audio;
        var track = TimelineDropTarget.ResolveTrack(Project, clipKind, dropRowIndex)
            ?? Project.AddTrack(kind, kind == TrackKind.Video ? "ビデオ 1" : "オーディオ 1");

        // 素材の長さはメディア境界の情報（秒）。配置の境界でフレームへ変換する。
        var durationSeconds = item.Info.Duration.TotalSeconds;
        if (durationSeconds <= 0)
            durationSeconds = 5; // 長さが取れなかった素材は5秒で置く（幅0で見えなくなるのを防ぐ）

        var clip = new Clip
        {
            Name = item.Name,
            Kind = item.Info.HasVideo ? ClipKind.Video : ClipKind.Audio,
            SourcePath = item.SourcePath,
            StartFrame = startFrame ?? track.Clips.Select(c => c.EndFrame).DefaultIfEmpty(0).Max(),
            DurationFrames = FrameTime.ToFrame(durationSeconds, Project.FrameRate),
            InPointFrames = 0,
            // 映像・音声（時間を持つメディア）で総長が取れているものは、両端
            // ドラッグで素材を超えて伸ばせないよう総長を記録する。画像と
            // 長さ不明の素材は null のまま（制約なし）にする。
            SourceLengthFrames = MediaFileClassification.Classify(item.SourcePath) == MediaFileCategory.Media
                && item.Info.Duration.TotalSeconds > 0
                ? FrameTime.ToFrame(item.Info.Duration.TotalSeconds, Project.FrameRate)
                : null
        };
        track.Clips.Add(clip);
        SelectedClip = clip;
        NotifyTimelineChanged();
        StatusMessage = $"タイムラインに追加しました：{item.Name}";
    }

    /// <summary>
    /// Explorer からドロップされたファイルをタイムラインへ配置する（段階A・A2）。
    /// プール登録済みのファイルは二重登録せずそのまま配置し、未登録ファイルは
    /// 既存の読み込み経路（AddMediaAsync：プローブ＋波形キャッシュ）を通してから
    /// ドロップ位置（フレーム・行）に配置する。対応種別でない拡張子と
    /// 読み込みに失敗したファイルは無言で無視せず、ファイル名を挙げて
    /// ステータス表示で知らせる（配置できた分の StatusMessage より後に上書きする）。
    /// </summary>
    /// <returns>配置したクリップの数。</returns>
    public async Task<int> HandleDroppedFilesAsync(IReadOnlyList<string> paths, long frame, int? dropRowIndex)
    {
        var placed = 0;
        var failed = new List<string>();
        foreach (var path in paths)
        {
            if (!MediaFileClassification.IsSupported(path))
            {
                failed.Add(Path.GetFileName(path));
                continue;
            }
            var item = MediaItems.FirstOrDefault(m => TimelineDropTarget.IsSamePath(m.SourcePath, path));
            if (item is null)
            {
                try
                {
                    await AddMediaAsync(path).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    failed.Add(Path.GetFileName(path));
                    continue;
                }
                item = MediaItems.FirstOrDefault(m => TimelineDropTarget.IsSamePath(m.SourcePath, path));
                if (item is null)
                {
                    failed.Add(Path.GetFileName(path));
                    continue;
                }
            }
            AddMediaToTimeline(item, frame, dropRowIndex);
            placed++;
        }

        if (failed.Count > 0)
        {
            StatusMessage = placed > 0
                ? $"ドロップした {placed} 件を配置しました。読み込めなかったファイル：{string.Join("、", failed)}"
                : $"読み込めなかったファイル：{string.Join("、", failed)}";
        }
        return placed;
    }

    /// <summary>
    /// Explorer から素材プールへドロップされたファイルを、配置せず読み込みだけ
    /// 行う（タイムラインへのドロップ HandleDroppedFilesAsync のプール版）。
    /// 読み込みは既存の AddMediaAsync（プローブ＋波形キャッシュ＋プール同期）を
    /// そのまま使う。登録済みのパスは AddMediaAsync 側の規則で置き換えになる。
    /// 対応種別でない拡張子と読み込みに失敗したファイルは、ファイル名を挙げて
    /// ステータス表示で知らせる（成功分の StatusMessage より後に上書きする）。
    /// </summary>
    /// <returns>読み込んだファイルの数。</returns>
    public async Task<int> ImportDroppedFilesToPoolAsync(IReadOnlyList<string> paths)
    {
        var imported = 0;
        var failed = new List<string>();
        foreach (var path in paths)
        {
            if (!MediaFileClassification.IsSupported(path))
            {
                failed.Add(Path.GetFileName(path));
                continue;
            }
            try
            {
                await AddMediaAsync(path).ConfigureAwait(true);
                imported++;
            }
            catch (Exception)
            {
                failed.Add(Path.GetFileName(path));
            }
        }

        if (failed.Count > 0)
        {
            StatusMessage = imported > 0
                ? $"素材プールに {imported} 件を読み込みました。読み込めなかったファイル：{string.Join("、", failed)}"
                : $"読み込めなかったファイル：{string.Join("、", failed)}";
        }
        return imported;
    }

    /// <summary>テキストクリップを再生ヘッド位置に追加する。</summary>
    public void AddTextClip(string text)
    {
        BeginEdit();
        var track = Project.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Text)
            ?? Project.AddTrack(TrackKind.Text, "テキスト 1");

        var clip = new Clip
        {
            Name = text,
            Kind = ClipKind.Text,
            Text = text,
            StartFrame = PlayheadFrame,
            DurationFrames = 5L * FrameTime.EffectiveFrameRate(Project.FrameRate)
        };
        track.Clips.Add(clip);
        SelectedClip = clip;
        NotifyTimelineChanged();
    }

    /// <summary>
    /// 歌詞ファイル（1行1フレーズ）を読み、テキストクリップとして一括で配置する。
    /// 読み込みに失敗した場合は LyricsImportException（何も配置しない）。
    /// 配置は1回の操作としてアンドゥできる（BeginEdit を一度だけ呼ぶ）。
    /// 追加するクリップは手動のテキスト追加と同じ既定値（フォント・サイズ・色）になる。
    /// </summary>
    /// <returns>配置したクリップの数。</returns>
    public int ImportLyrics(string path, LyricsImportOptions options)
    {
        // 読み込み・検証を先に済ませる。失敗したときはスナップショットを積まない。
        // LRC（拡張子 .lrc、または内容にタイムスタンプタグがあるファイル）は
        // タイムスタンプどおりに配置し、それ以外は従来の等間隔プランで配置する。
        IReadOnlyList<PlannedLyricClip> plan;
        if (LyricsFileReader.IsLrcFile(path))
        {
            var entries = LyricsFileReader.ReadLrcEntries(path);
            plan = LyricsImport.PlanLrcClips(entries, options, Project.FrameRate);
        }
        else
        {
            var phrases = LyricsFileReader.ReadPhrases(path, options);
            plan = LyricsImport.PlanClips(phrases, options);
        }

        BeginEdit();
        var added = LyricsImport.ImportInto(Project, plan);
        SelectedClip = added.FirstOrDefault();
        NotifyTimelineChanged();
        StatusMessage = $"歌詞を {added.Count} 行流し込みました：{Path.GetFileName(path)}";
        return added.Count;
    }
}
