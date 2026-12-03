// キーボード処理とドロップ配線の監査テスト（run 4 実機確認の指摘4件の回帰）。
// Editor.App は WPF（net8.0-windows）のためテストプロジェクトから参照できない。
// MenuWiringAuditTests と同じく、XAML とコードビハインドをソースとして読み、
// 実機でしか再現しない配線ミスを構造として検出する：
//  - トランスポートキーがバブル段階（KeyDown）に残っていると、Slider の
//    CommandBinding 経由の値変更と二重に効く（項目72の実体）
//  - グリッド選択後にフォーカスがコンボへ残ると Space が効かない（項目71）
//  - グリッド選択肢に「フレーム」が残っていないか（項目69の注記）
//  - 素材プールへのドロップ配線と、読み込みの再利用（項目73の要望）

using Xunit;

namespace Editor.Tests;

public sealed class KeyboardAndDropAuditTests
{
    private static bool IsRepoRoot(string path)
        => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));

    private static string RepoRoot()
    {
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(KeyboardAndDropAuditTests).Assembly.Location),
            AppContext.BaseDirectory,
            Environment.CurrentDirectory
        };
        foreach (var start in starts)
        {
            if (string.IsNullOrEmpty(start))
                continue;
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
            {
                if (IsRepoRoot(dir.FullName))
                    return dir.FullName;
                var nested = Path.Combine(dir.FullName, "workspace", "video-editor");
                if (IsRepoRoot(nested))
                    return nested;
            }
        }
        throw new InvalidOperationException("リポジトリルート（src/Editor.App/MainWindow.xaml）が見つかりません。");
    }

    private static string ReadRepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    /// <summary>
    /// メソッド名から本体（{ … }）を波括弧の対応で切り出す。呼び出し箇所ではなく
    /// 宣言行（修飾子で始まり、最初の "(" の直前の識別子がメソッド名と一致する行）
    /// から探す。呼び出しが宣言より前に現れるファイルでも誤爆しないため。
    /// </summary>
    private static string MethodBody(string source, string methodName)
    {
        var charIndex = 0;
        foreach (var rawLine in source.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.TrimStart();
            var paren = line.IndexOf('(');
            if (paren > 0
                && (trimmed.StartsWith("private ", StringComparison.Ordinal)
                    || trimmed.StartsWith("public ", StringComparison.Ordinal)
                    || trimmed.StartsWith("protected ", StringComparison.Ordinal)
                    || trimmed.StartsWith("internal ", StringComparison.Ordinal)))
            {
                var before = line[..paren].TrimEnd();
                var tokenStart = before.Length;
                while (tokenStart > 0 && (char.IsLetterOrDigit(before[tokenStart - 1]) || before[tokenStart - 1] == '_'))
                    tokenStart--;
                if (before[tokenStart..] == methodName)
                {
                    var open = source.IndexOf('{', charIndex);
                    Assert.True(open >= 0, $"メソッド {methodName} の本体が見つかりません。");
                    var depth = 0;
                    for (var i = open; i < source.Length; i++)
                    {
                        if (source[i] == '{')
                            depth++;
                        else if (source[i] == '}' && --depth == 0)
                            return source.Substring(open, i - open + 1);
                    }
                    throw new InvalidOperationException($"メソッド {methodName} の本体が閉じていません。");
                }
            }
            charIndex += rawLine.Length + 1;
        }
        throw new InvalidOperationException($"メソッド {methodName} の宣言が見つかりません。");
    }

    // ---- 項目72：トランスポートキーは PreviewKeyDown の一元判定だけが担う ----

    [Fact]
    public void KeyDownHandler_DoesNotStepFramesAnymore()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");
        var body = MethodBody(code, "MainWindow_KeyDown");
        Assert.DoesNotContain("StepFrame(", body);
        Assert.DoesNotContain("GoToStart(", body);
        Assert.DoesNotContain("GoToEnd(", body);
    }

    [Fact]
    public void PreviewKeyDownHandler_DecidesTransportKeysViaPolicy()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");
        var body = MethodBody(code, "MainWindow_PreviewKeyDown");
        Assert.Contains("TransportKeyPolicy.Decide", body);
        Assert.Contains("TransportKeyAction.StepBackward", body);
        Assert.Contains("TransportKeyAction.StepForward", body);
        Assert.Contains("TransportKeyAction.GoToStart", body);
        Assert.Contains("TransportKeyAction.GoToEnd", body);
        Assert.Contains("TransportKeyAction.TogglePlayPause", body);
        // 処理したキーは後段へ渡さない（Handled）ことも構造として固定する。
        Assert.Contains("e.Handled = true", body);
    }

    // ---- 項目71：グリッド選択後にフォーカスをタイムラインへ戻す ----

    [Fact]
    public void GridModeBox_ReturnsFocusToTimelineAfterUse()
    {
        var xaml = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml");
        Assert.Contains("DropDownClosed=\"GridModeBox_DropDownClosed\"", xaml);
        // フォーカスの戻し先（タイムライン本体）がフォーカス可能であること。
        Assert.Contains("Focusable=\"True\"", xaml);

        var code = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml.cs");
        var selectionBody = MethodBody(code, "GridModeBox_SelectionChanged");
        Assert.Contains("ReturnFocusToTimeline", selectionBody);
        var returnBody = MethodBody(code, "ReturnFocusToTimeline");
        Assert.Contains("IsKeyboardFocusWithin", returnBody);
        Assert.Contains("TimelineElement", returnBody);
        Assert.Contains(".Focus()", returnBody);
    }

    [Fact]
    public void GridModeSetter_SyncsComboByDisplayTagWithReentrancyGuard()
    {
        var code = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml.cs");
        // setter は選択肢の Tag と表示寄せ（フレーム→秒）で同期し、再入ガードを立てる。
        Assert.Contains("GridModeSelection.ForDisplay(value)", code);
        Assert.Contains("_syncingGridModeBox = true", code);
        Assert.Contains("_syncingGridModeBox = false", code);
        // SelectionChanged 側はガード中ならイベントもフォーカス移動も起こさない。
        var selectionBody = MethodBody(code, "GridModeBox_SelectionChanged");
        Assert.Contains("_syncingGridModeBox", selectionBody);
    }

    // ---- 項目69：グリッド選択肢から「フレーム」を外す（コンボ・メニューの両方） ----

    [Fact]
    public void GridChoices_DoNotOfferFrame_InComboAndMenu()
    {
        var timelineXaml = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml");
        Assert.DoesNotContain("Tag=\"Frame\"", timelineXaml);
        Assert.Contains("Tag=\"Second\"", timelineXaml);
        Assert.Contains("Tag=\"Beat\"", timelineXaml);

        var mainXaml = ReadRepoFile("src", "Editor.App", "MainWindow.xaml");
        Assert.DoesNotContain("Tag=\"Frame\"", mainXaml);
        // メニュー側チェックの表示寄せ（フレーム→秒）も配線されていること。
        var mainCode = ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");
        var refreshBody = MethodBody(mainCode, "RefreshGridModeChecks");
        Assert.Contains("GridModeSelection.ForDisplay", refreshBody);
    }

    // ---- 項目73：素材プールへの直接ドロップ（読み込みのみ・既存経路の再利用） ----

    [Fact]
    public void MediaPool_AcceptsExplorerFileDrop()
    {
        var mainXaml = ReadRepoFile("src", "Editor.App", "MainWindow.xaml");
        Assert.Contains("AllowDrop=\"True\"", mainXaml);
        Assert.Contains("DragOver=\"MediaPool_DragOver\"", mainXaml);
        Assert.Contains("Drop=\"MediaPool_Drop\"", mainXaml);

        var mainCode = ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");
        var dragOverBody = MethodBody(mainCode, "MediaPool_DragOver");
        Assert.Contains("DataFormats.FileDrop", dragOverBody);
        var dropBody = MethodBody(mainCode, "MediaPool_Drop");
        Assert.Contains("DataFormats.FileDrop", dropBody);
        Assert.Contains("ImportDroppedFilesToPoolAsync", dropBody);
    }

    [Fact]
    public void PoolImport_ReusesAddMediaAsyncAndNamesFailures()
    {
        var mediaCode = ReadRepoFile("src", "Editor.App", "MainViewModel.Media.cs");
        var body = MethodBody(mediaCode, "ImportDroppedFilesToPoolAsync");
        // 読み込みは既存経路の再利用（二重実装しない）。
        Assert.Contains("AddMediaAsync", body);
        // 配置はしない（プール専用）。
        Assert.DoesNotContain("AddMediaToTimeline", body);
        // 対応外・失敗はファイル名を挙げてステータスで知らせる流儀に合わせる。
        Assert.Contains("MediaFileClassification.IsSupported", body);
        Assert.Contains("StatusMessage", body);
        Assert.Contains("Path.GetFileName", body);
    }
}
