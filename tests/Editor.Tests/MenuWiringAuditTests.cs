// メニューバー配線の監査テスト（Phase 1 UI改善「全機能をメニューにも載せる」の回帰）。
// Editor.App は WPF（net8.0-windows）のためテストプロジェクトから参照できない。
// そこで XAML とコードビハインドをソースとして読み、配線ミスを検出する：
//  - Click / SubmenuOpened ハンドラ名がコードビハインドに実在するか
//    （XAML コンパイルでも検出できるが、監査として固定する）
//  - Command バインディングが ViewModel の実在コマンドを指すか
//  - コマンドが「期待と違うメソッド」に繋がっていないか（例：コマ戻しが StepFrame(1)）
//  - IsEnabled / IsChecked のバインディングパスが ViewModel に実在するか
//    （WPF バインディングはパスが間違っていても無言で失敗するため、ここが本命）
//  - 主要機能のメニュー項目が、期待する配線先とセットで存在するか

using System.Text.RegularExpressions;
using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>メニューバーの配線ミス（誤配線・無効状態の伝播漏れ・バインディングパスの打ち間違い）を洗い出す監査。</summary>
public sealed class MenuWiringAuditTests
{
    private static bool IsRepoRoot(string path)
        => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));

    private static string RepoRoot()
    {
        // 起点は複数用意する：通常の dotnet test ではテストDLLの場所から遡れば届くが、
        // この VM のリフレクションランナーは自前 bin にコピーされた DLL を読むため、
        // 実行ディレクトリ側からの遡及とホーム配下の既知レイアウトも候補にする。
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(MenuWiringAuditTests).Assembly.Location),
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

    /// <summary>MainWindow.xaml のメニューバー部分（最初の &lt;Menu&gt; ～ &lt;/Menu&gt;）だけを切り出す。</summary>
    private static string MenuSection()
    {
        var xaml = ReadRepoFile("src", "Editor.App", "MainWindow.xaml");
        var start = xaml.IndexOf("<Menu ", StringComparison.Ordinal);
        var end = xaml.IndexOf("</Menu>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "MainWindow.xaml にメニューバーが見つかりません。");
        return xaml[start..(end + "</Menu>".Length)];
    }

    private static string CodeBehind()
        => ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");

    private static string ViewModelSources()
        => string.Join("\n", Directory
            .GetFiles(Path.Combine(RepoRoot(), "src", "Editor.App"), "MainViewModel*.cs")
            .Select(File.ReadAllText));

    private static IEnumerable<string> Matches(string text, string pattern)
        => Regex.Matches(text, pattern).Select(m => m.Groups[1].Value);

    // ---- ハンドラの実在 ----

    [Fact]
    public void MenuEventHandlers_AllExistInCodeBehind()
    {
        var menu = MenuSection();
        var code = CodeBehind();
        var handlers = Matches(menu, "(?:Click|SubmenuOpened)=\"([A-Za-z_][A-Za-z0-9_]*)\"")
            .Distinct().ToList();
        Assert.NotEmpty(handlers);
        foreach (var handler in handlers)
        {
            Assert.True(Regex.IsMatch(code, $@"\bvoid\s+{handler}\s*\("),
                $"メニューのハンドラ {handler} が MainWindow.xaml.cs に存在しません。");
        }
    }

    // ---- コマンドバインディングの実在と誤配線 ----

    [Fact]
    public void MenuCommandBindings_AllResolveToViewModelCommands()
    {
        var menu = MenuSection();
        var vm = ViewModelSources();
        var commands = Matches(menu, """Command="\{Binding ([A-Za-z][A-Za-z0-9_]*)\}""")
            .Distinct().ToList();
        Assert.NotEmpty(commands);
        foreach (var command in commands)
        {
            Assert.True(Regex.IsMatch(vm, $@"public\s+ICommand\s+{command}\s*\{{"),
                $"メニューの Command バインディング {command} が ViewModel に存在しません。");
        }
    }

    [Theory]
    [InlineData("PlayPauseCommand", "IsPlaying = !IsPlaying")]
    [InlineData("GoToStartCommand", "GoToStart()")]
    [InlineData("GoToEndCommand", "GoToEnd()")]
    [InlineData("StepBackwardCommand", "StepFrame(-1)")]
    [InlineData("StepForwardCommand", "StepFrame(1)")]
    [InlineData("AddTextClipCommand", "AddTextClip(")]
    [InlineData("SplitCommand", "SplitAtPlayhead()")]
    [InlineData("DeleteClipCommand", "DeleteSelectedClip()")]
    public void TransportAndClipCommands_WireToExpectedMethods(string command, string expectedCall)
    {
        var vm = ViewModelSources();
        var assignment = Regex.Match(vm, $@"{command}\s*=\s*new RelayCommand\(([^;]+)\);");
        Assert.True(assignment.Success, $"{command} の RelayCommand 代入が見つかりません。");
        Assert.Contains(expectedCall, assignment.Groups[1].Value);
    }

    // ---- バインディングパスの実在（無言で失敗する WPF バインディングの検出） ----

    [Fact]
    public void MenuBindingPaths_AllExistAsViewModelProperties()
    {
        var menu = MenuSection();
        var vm = ViewModelSources();
        var paths = Matches(menu, """\{Binding ([A-Za-z][A-Za-z0-9_]*)""")
            .Distinct().ToList();
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            Assert.True(Regex.IsMatch(vm, $@"public\s+\S+\s+{path}\s*(\{{|=>)"),
                $"メニューのバインディングパス {path} が ViewModel のプロパティとして存在しません（WPF では無言で無効化されます）。");
        }
    }

    // ---- 主要項目の存在と配線先 ----

    [Theory]
    // 既存項目（壊していないことの固定）
    [InlineData("プロジェクトを保存 (Ctrl+S)", "SaveMenu_Click")]
    [InlineData("MP4で書き出す", "ExportMenu_Click")]
    [InlineData("再生ヘッドで分割 (S)", "SplitMenu_Click")]
    // Phase 1 で追加した項目
    [InlineData("選択中の素材をタイムラインに追加", "AddToTimelineButton_Click")]
    [InlineData("選択中のマーカーを削除", "DeleteSelectedMarkerMenu_Click")]
    [InlineData("再生／一時停止 (Space)", "PlayPauseCommand")]
    [InlineData("先頭へ (Home)", "GoToStartCommand")]
    [InlineData("コマ戻し (←)", "StepBackwardCommand")]
    [InlineData("コマ送り (→)", "StepForwardCommand")]
    [InlineData("末尾へ (End)", "GoToEndCommand")]
    [InlineData("テキスト追加", "AddTextClipCommand")]
    [InlineData("キーフレームを再生ヘッド位置に追加", "AddKeyframeButton_Click")]
    [InlineData("音連動バインドを追加", "AddAudioBindingButton_Click")]
    [InlineData("無音区間を検出", "DetectSilenceButton_Click")]
    [InlineData("無音カットを適用", "ApplySilenceCutButton_Click")]
    [InlineData("BPMを検出", "DetectBpmButton_Click")]
    [InlineData("検出したBPMを適用", "ApplyDetectedBpmButton_Click")]
    [InlineData("映像トラックを追加", "AddVideoTrackMenu_Click")]
    [InlineData("音声トラックを追加", "AddAudioTrackMenu_Click")]
    [InlineData("テキストトラックを追加", "AddTextTrackMenu_Click")]
    public void MenuItem_ExistsWithExpectedWiring(string header, string expectedWiring)
    {
        var menu = MenuSection();
        var item = Regex.Match(menu, $@"<MenuItem[^>]*Header=""{Regex.Escape(header)}""[^>]*>");
        Assert.True(item.Success, $"メニュー項目「{header}」が見つかりません。");
        Assert.Contains(expectedWiring, item.Value);
    }

    [Fact]
    public void VisualizationMenu_CoversEveryKind()
    {
        var menu = MenuSection();
        foreach (var kind in Enum.GetNames<VisualizationKind>())
        {
            Assert.Contains($"VisualizationKind.{kind}", menu);
        }
        // ハンドラ側が Tag の種類をそのまま AddVisualizationClip へ渡していること。
        var code = CodeBehind();
        var handler = code[code.IndexOf("AddVisualizationMenuItem_Click", StringComparison.Ordinal)..];
        Assert.Contains("AddVisualizationClip(kind)", handler);
    }

    [Fact]
    public void GridModeMenu_OffersExactlyTheSelectableModes()
    {
        var menu = MenuSection();
        // 選択肢は GridModeSelection.Options（秒・拍）ちょうど。フレームは出さない
        // （run 4 実機確認の指示：フレームと秒は表示・挙動が同一のため不要）。
        foreach (var mode in GridModeSelection.Options)
        {
            Assert.Contains($"Tag=\"{mode}\"", menu);
        }
        Assert.DoesNotContain($"Tag=\"{GridMode.Frame}\"", menu);
        var code = CodeBehind();
        Assert.Contains("_viewModel.GridMode = mode", code);
    }

    // ---- 動的サブメニュー（コード生成）の配線 ----

    [Fact]
    public void EffectMenus_AreBuiltFromDefinitionsAndCallAddMethods()
    {
        var code = CodeBehind();
        Assert.Contains("BuildEffectMenus();", code); // OnLoaded から呼ばれること
        var body = code[code.IndexOf("private void BuildEffectMenus()", StringComparison.Ordinal)..];
        Assert.Contains("EffectDefinitions.AllDefinitions", body);
        Assert.Contains("AddEffect(definition.Kind)", body);
        Assert.Contains("AddTrackEffect(definition.Kind)", body);
        Assert.Contains("AddEffectMenu.Items.Add", body);
        Assert.Contains("AddTrackEffectMenu.Items.Add", body);
    }

    [Fact]
    public void EffectDefinitions_HaveUniqueDisplayNamesForMenus()
    {
        var definitions = EffectDefinitions.AllDefinitions;
        Assert.Equal(definitions.Count, definitions.Select(d => d.DisplayName).Distinct().Count());
        Assert.Equal(definitions.Count, definitions.Select(d => d.Kind).Distinct().Count());
    }

    [Fact]
    public void MoveClipToTrackMenu_UsesCompatibilityCheckAndViewModelMethod()
    {
        var code = CodeBehind();
        var start = code.IndexOf("MoveClipToTrackMenu_SubmenuOpened", StringComparison.Ordinal);
        var end = code.IndexOf("private void BuildEffectMenus()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var body = code[start..end];
        Assert.Contains("ClipTrackCompatibility.CanPlace", body);
        Assert.Contains("MoveSelectedClipToTrack", body);
        Assert.Contains("Project.Tracks", body);
    }

    // ---- 表示同期（バインディングだけでは届かない経路の固定） ----

    [Fact]
    public void ShowWaveform_IsSyncedFromViewModelToTimelineControl()
    {
        // 波形表示メニューは ViewModel の ShowWaveform にバインドされる。
        // タイムライン側へ PropertyChanged 経由で同期する分岐が無いと、
        // メニューのチェックを切り替えても描画が変わらない（無言の不発になる）。
        var code = CodeBehind();
        Assert.Contains("TimelineControl.ShowWaveform = _viewModel.ShowWaveform", code);
    }

    [Fact]
    public void Snap_IsExposedOnTimelineControlForMenuWiring()
    {
        var control = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml.cs");
        Assert.Contains("public bool SnapEnabled", control);
        var code = CodeBehind();
        Assert.Contains("TimelineControl.SnapEnabled", code);
    }
}
