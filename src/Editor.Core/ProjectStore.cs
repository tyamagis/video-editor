// プロジェクトファイルの保存・読み込み（設計プラン 5章・8章）。
// JSON形式。素材は含めずパス参照のみ。Version番号を持ち、
// 古い版は読み込み時に移行する。
// v2：位置モデルを秒（double）からフレーム（long）へ移行。v1 以下の
// 秒ベース JSON は、デシリアライズ前に JSON ツリーの段階で各位置を
// 最も近いフレームへ丸めて項目名ごと変換する（MigrateSecondsToFrames）。

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.Core;

/// <summary>プロジェクトのJSON保存・読み込み。</summary>
public static class ProjectStore
{
    /// <summary>
    /// プロジェクトを保存する。一時ファイル経由の原子的な置換で書くため、
    /// 保存途中でクラッシュしても本ファイルが半端な内容になることはない。
    /// 呼び出し元のプロジェクトは変えない（Version の書き込みと LUT パスの相対化は
    /// シリアライズ用のコピー側で行う）。
    /// LUT ファイル（.cube）がプロジェクトファイルと同じフォルダ以下にある場合は、
    /// LutPath をプロジェクトファイルからの相対パスで保存する（プロジェクトフォルダごと
    /// 移動しても LUT を辿れるようにするため）。フォルダの外にある場合は絶対パスのまま。
    /// メモリ上のプロジェクト（と Serialize / Deserialize）は常に絶対パスで扱う。
    /// </summary>
    public static void Save(string path, EditorProject project)
    {
        // JSON 往復で深いコピーを作り、コピー側だけ LUT パスを相対化する
        // （WithVersion の浅いコピーではクリップ・エフェクトを共有してしまうため）。
        var copy = Deserialize(Serialize(project));
        RelativizeLutPaths(copy, ProjectDirectoryOf(path));
        RelativizeMediaPoolPaths(copy, ProjectDirectoryOf(path));
        var json = JsonSerializer.Serialize(
            copy.WithVersion(EditorProject.CurrentVersion), JsonDefaults.Indented);
        AtomicFile.WriteAllText(path, json);
    }

    /// <summary>
    /// プロジェクトを JSON 文字列にする（アンドゥ用スナップショット）。
    /// 読み取り専用の操作であり、呼び出し元のプロジェクトは変えない
    /// （Version の書き込みはシリアライズ用のコピー側で行う）。
    /// </summary>
    public static string Serialize(EditorProject project)
        => JsonSerializer.Serialize(
            project.WithVersion(EditorProject.CurrentVersion), JsonDefaults.Indented);

    /// <summary>JSON 文字列からプロジェクトを復元する（アンドゥ用）。同じ版で作られたものだけを扱う。</summary>
    public static EditorProject Deserialize(string json)
        => JsonSerializer.Deserialize<EditorProject>(json, JsonDefaults.Indented)
            ?? throw new InvalidDataException("プロジェクトを復元できませんでした。");

    /// <summary>
    /// プロジェクトファイルを読む。LutPath が相対パスで保存されていたら、
    /// プロジェクトファイルのあるフォルダを基準に絶対パスへ解決する
    /// （メモリ上では常に絶対パスで扱う）。絶対パスで保存された旧プロジェクトは
    /// そのまま読める。解決した先にファイルが無くても読み込みは成功し、
    /// LUT は従来通り無効化される（描画・インスペクタ側の既存の扱い）。
    /// </summary>
    public static EditorProject Load(string path)
    {
        var project = LoadFromJson(File.ReadAllText(path));
        ResolveLutPaths(project, ProjectDirectoryOf(path));
        ResolveMediaPoolPaths(project, ProjectDirectoryOf(path));
        return project;
    }

    /// <summary>
    /// JSON 文字列からプロジェクトを復元する（テンプレート内のプロジェクト読み込み用）。
    /// Load と同じ版チェック・移行を行う。壊れた JSON は InvalidDataException になる。
    /// </summary>
    public static EditorProject LoadFromJson(string json)
    {
        int version;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("Version", out var versionElement)
                || !versionElement.TryGetInt32(out version))
            {
                version = 0; // Versionを持たない古い形式は v0 扱い
            }
        }
        catch (JsonException ex)
        {
            // 壊れた JSON は InvalidDataException に統一する（このメソッドの契約）。
            throw new InvalidDataException("プロジェクトファイルが壊れています。", ex);
        }

        if (version > EditorProject.CurrentVersion)
            throw new InvalidDataException(
                $"プロジェクトファイルの版 ({version}) がこのソフトの対応版 ({EditorProject.CurrentVersion}) より新しいです。");

        // v1 以下は秒ベース。デシリアライズ前にフレーム形式へ変換する
        // （変換後の JSON は現行版として読める）。
        if (version <= 1)
            json = MigrateSecondsToFrames(json);

        EditorProject project;
        try
        {
            project = JsonSerializer.Deserialize<EditorProject>(json, JsonDefaults.Indented)
                ?? throw new InvalidDataException("プロジェクトファイルを読み込めませんでした。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("プロジェクトファイルが壊れています。", ex);
        }

        if (version < EditorProject.CurrentVersion)
            Migrate(project, version);

        project.Version = EditorProject.CurrentVersion;
        return project;
    }

    /// <summary>プロジェクトファイルのあるフォルダの絶対パス（保存・読み込みの相対基準）。</summary>
    private static string ProjectDirectoryOf(string projectPath)
        => Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? string.Empty;

    /// <summary>LUTエフェクトをすべて列挙する（トラックエフェクト→クリップ→エフェクトの順。段階D・D2 でトラックエフェクトも対象に含めた）。</summary>
    private static IEnumerable<ClipEffect> LutEffects(EditorProject project)
        => project.Tracks
            .SelectMany(track => track.Effects
                .Concat(track.Clips.SelectMany(clip => clip.Effects)))
            .Where(effect => effect.Kind == EffectKind.Lut);

    /// <summary>保存用：プロジェクトフォルダ以下にある LUT のパスを相対パスに書き換える。</summary>
    private static void RelativizeLutPaths(EditorProject project, string projectDirectory)
    {
        foreach (var effect in LutEffects(project))
            effect.LutPath = ToProjectRelativePath(projectDirectory, effect.LutPath);
    }

    /// <summary>読み込み用：相対パスの LUT をプロジェクトフォルダ基準の絶対パスに解決する。</summary>
    private static void ResolveLutPaths(EditorProject project, string projectDirectory)
    {
        foreach (var effect in LutEffects(project))
            effect.LutPath = ToProjectAbsolutePath(projectDirectory, effect.LutPath);
    }

    /// <summary>
    /// 保存用：プロジェクトフォルダ以下にある素材プール項目のパスを相対パスに書き換える
    /// （LUT と同じ規則。フォルダの外の素材は絶対パスのまま）。
    /// 素材プールは Version 2 の枠内への追加項目（MediaPool）として保存するため、
    /// 版は上げない：旧プロジェクト（項目無し）は空プールとして開け、
    /// プール項目を知らない読み手は未知の項目として無視できる（System.Text.Json の既定動作）。
    /// </summary>
    private static void RelativizeMediaPoolPaths(EditorProject project, string projectDirectory)
    {
        foreach (var item in project.MediaPool)
            item.SourcePath = ToProjectRelativePath(projectDirectory, item.SourcePath);
    }

    /// <summary>読み込み用：相対パスで保存された素材プール項目をプロジェクトフォルダ基準の絶対パスに解決する。ファイルの有無は見ない（見つからない素材はプール側で表示する）。</summary>
    private static void ResolveMediaPoolPaths(EditorProject project, string projectDirectory)
    {
        foreach (var item in project.MediaPool)
            item.SourcePath = ToProjectAbsolutePath(projectDirectory, item.SourcePath);
    }

    /// <summary>
    /// LUT の絶対パスを、プロジェクトフォルダからの相対パスにする。
    /// 対象外（未指定・既に相対・フォルダの外・別ドライブ等で共通の基準が無い）は
    /// そのまま返す。相対化に失敗しても保存自体は止めない（絶対パスのまま保存する）。
    /// </summary>
    private static string ToProjectRelativePath(string projectDirectory, string lutPath)
    {
        if (string.IsNullOrWhiteSpace(lutPath) || !Path.IsPathFullyQualified(lutPath))
            return lutPath;
        string relative;
        try
        {
            relative = Path.GetRelativePath(projectDirectory, lutPath);
        }
        catch (Exception)
        {
            return lutPath;
        }
        // フォルダの外（".." で始まる）・共通の基準が無く絶対のまま返ってきた場合は相対化しない。
        if (Path.IsPathFullyQualified(relative))
            return lutPath;
        var firstSegment = relative
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar)[0];
        return firstSegment == ".." ? lutPath : relative;
    }

    /// <summary>
    /// LUT の相対パスを、プロジェクトフォルダを基準にした絶対パスに解決する。
    /// 未指定・既に絶対の場合はそのまま返す。ファイルの有無は見ない
    /// （無い場合の無効化は描画・インスペクタ側の既存の扱いに任せる）。
    /// </summary>
    private static string ToProjectAbsolutePath(string projectDirectory, string lutPath)
    {
        if (string.IsNullOrWhiteSpace(lutPath) || Path.IsPathFullyQualified(lutPath))
            return lutPath;
        return Path.GetFullPath(Path.Combine(projectDirectory, lutPath));
    }

    /// <summary>
    /// 古い版から現行版への移行。位置の変換（v1 → v2）はデシリアライズ前に
    /// MigrateSecondsToFrames で済んでいるため、ここでは既定値の補完だけを行う。
    /// 将来の版追加時はここに case を足す。
    /// </summary>
    private static void Migrate(EditorProject project, int fromVersion)
    {
        switch (fromVersion)
        {
            case 0:
            case 1:
                if (project.Bpm <= 0)
                    project.Bpm = 120.0;
                if (project.FrameRate <= 0)
                    project.FrameRate = 30;
                if (project.Width <= 0)
                    project.Width = 1920;
                if (project.Height <= 0)
                    project.Height = 1080;
                break;
            default:
                throw new InvalidDataException($"未対応のプロジェクト版です: {fromVersion}");
        }
    }

    /// <summary>
    /// v1 以下の秒ベース JSON を v2 のフレーム形式へ変換する。
    /// 各位置（秒）はプロジェクトのフレームレートで最も近いフレームへ丸める
    /// （FrameTime.ToFrame：中間は 0 から遠い方）。変換は項目名ごとに行い、
    /// 位置でない項目（速度・不透明度など）はそのまま残す。
    /// 変換後の保存→再読み込みではフレーム値がそのまま往復するため、
    /// 移行は冪等である（フレームが二度と動かない）。
    /// </summary>
    private static string MigrateSecondsToFrames(string json)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("プロジェクトファイルが壊れています。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("プロジェクトファイルが壊れています。", ex);
        }

        var fps = FrameTime.FallbackFrameRate;
        if (root["FrameRate"] is JsonValue frameRateValue
            && frameRateValue.TryGetValue<double>(out var frameRate)
            && frameRate > 0)
        {
            fps = (int)Math.Round(frameRate);
        }

        long ToFrame(JsonNode? node)
            => node is JsonValue value && value.TryGetValue<double>(out var seconds)
                ? FrameTime.ToFrame(seconds, fps)
                : 0;

        void RenameToFrame(JsonObject obj, string secondsName, string frameName)
        {
            if (obj[secondsName] is { } node)
            {
                obj.Remove(secondsName);
                obj[frameName] = ToFrame(node);
            }
        }

        RenameToFrame(root, "ExportInSeconds", "ExportInFrame");
        RenameToFrame(root, "ExportOutSeconds", "ExportOutFrame");
        RenameToFrame(root, "BeatOffsetSeconds", "BeatOffsetFrames");

        if (root["Markers"] is JsonArray markers)
        {
            foreach (var marker in markers)
            {
                if (marker is JsonObject markerObject)
                    RenameToFrame(markerObject, "TimeSeconds", "Frame");
            }
        }

        if (root["Tracks"] is JsonArray tracks)
        {
            foreach (var track in tracks)
            {
                if (track is not JsonObject trackObject)
                    continue;
                if (trackObject["Clips"] is not JsonArray clips)
                    continue;
                foreach (var clip in clips)
                {
                    if (clip is not JsonObject clipObject)
                        continue;
                    RenameToFrame(clipObject, "StartSeconds", "StartFrame");
                    RenameToFrame(clipObject, "DurationSeconds", "DurationFrames");
                    RenameToFrame(clipObject, "InPointSeconds", "InPointFrames");
                    RenameToFrame(clipObject, "TransitionDurationSeconds", "TransitionDurationFrames");
                    RenameToFrame(clipObject, "AudioFadeInSeconds", "AudioFadeInFrames");
                    RenameToFrame(clipObject, "AudioFadeOutSeconds", "AudioFadeOutFrames");
                    if (clipObject["KeyframeTracks"] is JsonArray keyframeTracks)
                    {
                        foreach (var keyframeTrack in keyframeTracks)
                        {
                            if (keyframeTrack is not JsonObject keyframeTrackObject)
                                continue;
                            if (keyframeTrackObject["Keyframes"] is not JsonArray keyframes)
                                continue;
                            foreach (var keyframe in keyframes)
                            {
                                if (keyframe is JsonObject keyframeObject)
                                    RenameToFrame(keyframeObject, "TimeSeconds", "TimeFrames");
                            }
                        }
                    }
                }
            }
        }

        root["Version"] = EditorProject.CurrentVersion;
        return root.ToJsonString();
    }
}
