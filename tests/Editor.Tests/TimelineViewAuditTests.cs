// タイムライン表示・操作まわり改善（実機確認 c7ce88ad への指摘）の配線監査。
// Editor.App は WPF のためテストから参照できず、XAML とコードビハインドを
// ソースとして読んで配線ミスを検出する（MenuWiringAuditTests と同じ流儀）。
// 対象：プロジェクトFPSコンボ、ズームスライダーの対数化、横スクロールバー、
// 再生ヘッド追従（メニュー＋チェックボックス）、全体表示、両端ドラッグの
// ClipTrimming 配線とカーソルフィードバック、素材総長の記録。

using System.Text.RegularExpressions;
using Xunit;

namespace Editor.Tests;

/// <summary>タイムライン表示改善5件の UI 配線（無言で失敗する経路）を固定する監査。</summary>
public sealed class TimelineViewAuditTests
{
    private static bool IsRepoRoot(string path)
        => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));

    private static string RepoRoot()
    {
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(TimelineViewAuditTests).Assembly.Location),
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

    private static string MainWindowXaml() => ReadRepoFile("src", "Editor.App", "MainWindow.xaml");
    private static string MainWindowCode() => ReadRepoFile("src", "Editor.App", "MainWindow.xaml.cs");
    private static string TimelineXaml() => ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml");
    private static string TimelineCode() => ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml.cs");

    private static string MenuSection()
    {
        var xaml = MainWindowXaml();
        var start = xaml.IndexOf("<Menu ", StringComparison.Ordinal);
        var end = xaml.IndexOf("</Menu>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "MainWindow.xaml にメニューバーが見つかりません。");
        return xaml[start..(end + "</Menu>".Length)];
    }

    private static string ViewModelSources()
        => string.Join("\n", Directory
            .GetFiles(Path.Combine(RepoRoot(), "src", "Editor.App"), "MainViewModel*.cs")
            .Select(File.ReadAllText));

    // ---- 項目1：プロジェクト FPS を UI で変更できる ----

    [Fact]
    public void ProjectFpsCombo_Offers24_30_60_AndWritesToViewModel()
    {
        var xaml = MainWindowXaml();
        Assert.Contains("x:Name=\"ProjectFpsBox\"", xaml);
        Assert.Contains("SelectionChanged=\"ProjectFpsBox_SelectionChanged\"", xaml);
        // 書き出し FPS とは別物であることが分かるラベルが隣にあること。
        Assert.Contains("プロジェクトFPS", xaml);
        foreach (var fps in new[] { "24", "30", "60" })
            Assert.Contains($"Tag=\"{fps}\"", xaml);

        var code = MainWindowCode();
        Assert.Contains("void ProjectFpsBox_SelectionChanged(", code);
        Assert.Contains("_viewModel.ProjectFrameRate = fps", code);
        // プロジェクトを開いたときに選択を合わせ直す同期があること。
        Assert.Contains("SyncProjectFpsBox", code);

        // ViewModel 側の受け口（選択肢の検証は Core の ProjectFrameRates）。
        var vm = ViewModelSources();
        Assert.Contains("public int ProjectFrameRate", vm);
        Assert.Contains("ProjectFrameRates.IsSupported", vm);
    }

    // ---- 項目2：ズーム最小でも全体が収まる（スライダーは対数スケール） ----

    [Fact]
    public void ZoomSlider_IsLogScale_AndUsesCoreConversion()
    {
        var xaml = TimelineXaml();
        var slider = Regex.Match(xaml, "<Slider x:Name=\"ZoomSlider\"[^>]*>");
        Assert.True(slider.Success, "ZoomSlider が見つかりません。");
        // 旧仕様（線形 0.5〜16）は下限 0.5 が大きすぎて曲全体が収まらなかった。
        Assert.DoesNotContain("Minimum=\"0.5\"", slider.Value);
        Assert.Contains("Minimum=\"0\"", slider.Value);
        Assert.Contains("Maximum=\"1\"", slider.Value);

        var code = TimelineCode();
        Assert.Contains("TimelineViewport.PixelsPerFrameFromSliderValue", code);
        Assert.Contains("TimelineViewport.SliderValueFromPixelsPerFrame", code);
        Assert.Contains("TimelineViewport.FitPixelsPerFrame", code);
    }

    [Fact]
    public void FitToView_IsReachableFromButtonAndMenu()
    {
        Assert.Contains("Click=\"FitViewButton_Click\"", TimelineXaml());
        var menu = MenuSection();
        var item = Regex.Match(menu, "<MenuItem[^>]*Header=\"全体を表示\"[^>]*>");
        Assert.True(item.Success, "表示メニューに「全体を表示」が見つかりません。");
        Assert.Contains("FitTimelineMenu_Click", item.Value);
        Assert.Contains("TimelineControl.FitToView()", MainWindowCode());
    }

    // ---- 項目3：横スクロール（スクロールバー＋ホイール） ----

    [Fact]
    public void Timeline_HasHorizontalScrollBarAndWheelScroll()
    {
        var xaml = TimelineXaml();
        Assert.Contains("Orientation=\"Horizontal\"", xaml);
        Assert.Contains("Scroll=\"TimelineScrollBar_Scroll\"", xaml);
        Assert.Contains("MouseWheel=\"OnMouseWheel\"", xaml);

        var code = TimelineCode();
        Assert.Contains("TimelineViewport.ClampScrollOffsetFrames", code);
        Assert.Contains("TimelineViewport.WheelScrollOffsetFrames", code);
        Assert.Contains("TimelineViewport.ZoomAtPoint", code);
    }

    // ---- 項目4：再生ヘッド追従（ON/OFF 切り替え可能） ----

    [Fact]
    public void FollowPlayhead_IsToggleableFromCheckboxAndMenu()
    {
        var code = TimelineCode();
        Assert.Contains("public bool FollowPlayhead", code);
        Assert.Contains("TimelineViewport.EnsureFrameVisible", code);
        Assert.Contains("Checked=\"FollowBox_Changed\"", TimelineXaml());

        var menu = MenuSection();
        var item = Regex.Match(menu, "<MenuItem[^>]*Header=\"再生ヘッドに追従\"[^>]*>");
        Assert.True(item.Success, "表示メニューに「再生ヘッドに追従」が見つかりません。");
        Assert.Contains("IsCheckable=\"True\"", item.Value);
        Assert.Contains("FollowPlayheadMenuItem_Click", item.Value);

        var mainCode = MainWindowCode();
        Assert.Contains("TimelineControl.FollowPlayhead = item.IsChecked", mainCode);
        // メニューを開くたびにチェックを実状態へ合わせ直すこと。
        Assert.Contains("FollowPlayheadMenuItem.IsChecked = TimelineControl.FollowPlayhead", mainCode);
    }

    // ---- 項目5：両端ドラッグ（ClipTrimming 配線とカーソル） ----

    [Fact]
    public void TrimDrag_UsesClipTrimmingAndShowsSizeCursor()
    {
        var code = TimelineCode();
        // 当たり判定（開始・ホバー共通）と適用が Core の ClipTrimming 経由。
        Assert.Contains("ClipTrimming.EdgeAt", code);
        Assert.Contains("ClipTrimming.ApplyTrimEnd", code);
        Assert.Contains("ClipTrimming.ApplyTrimStart", code);
        // 端が掴めることのフィードバック（サイズ変更カーソル）。
        Assert.Contains("Cursors.SizeWE", code);
        Assert.Contains("UpdateHoverCursor", code);
    }

    [Fact]
    public void MediaPlacement_RecordsSourceLengthForTrimLimits()
    {
        // 配置時に素材の総長を記録しなければ、延長の上限が効かない。
        var media = ReadRepoFile("src", "Editor.App", "MainViewModel.Media.cs");
        Assert.Contains("SourceLengthFrames", media);
        Assert.Contains("MediaFileCategory.Media", media);
    }
}
