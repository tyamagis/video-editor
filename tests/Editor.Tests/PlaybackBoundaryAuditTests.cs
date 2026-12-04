// 再生境界追従の配線監査テスト（実機確認の残件2件の回帰）。
// Editor.App は WPF のためテストから参照できない。PlaybackSyncAuditTests と
// 同じくソースを読み、実機でしか再現しない同期ミスを構造として検出する：
//  - 再生開始時の素材オフセットは「再生を押したフレーム」から一度だけ決める。
//    解析（await）の後に再生ヘッドを読み直すと、その間に進んだ分だけ
//    鳴る位置がずれる（任意位置から再生開始すると位置がおかしい事象1）
//  - 再生中は毎 Tick、再生ヘッド位置で鳴るべきクリップとの差分を取り、
//    クリップ境界で開始・停止する（境界をまたぐ再生が壊れる事象2）
//  - プレーヤーはクリップ単位で開始・停止でき、キューは長さ上限を持つ

using Xunit;

namespace Editor.Tests;

public sealed class PlaybackBoundaryAuditTests
{
    private static bool IsRepoRoot(string path)
        => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));

    private static string RepoRoot()
    {
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(PlaybackBoundaryAuditTests).Assembly.Location),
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

    // ---- 事象1：開始オフセットは押したフレームで原子的（atomically）に決める ----

    [Fact]
    public void StartAudioAtPlayhead_CapturesStartFrameBeforeAnalysis()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainViewModel.Playback.cs");
        var body = MethodBody(code, "StartAudioAtPlayhead");
        // 再生を押したフレームを先に確定させること。
        Assert.Contains("var startFrame = PlayheadFrame", body);
        // 解析の後に再生ヘッドを読み直してオフセットを決める旧式が残っていないこと。
        Assert.DoesNotContain("GetSourceTimeSeconds(PlayheadFrame", body);
        Assert.DoesNotContain("IsActiveAt(PlayheadFrame)", body);
    }

    // ---- 事象2：再生中は境界に追従して開始・停止する ----

    [Fact]
    public void AdvancePlayhead_SyncsAudioCuesToPlayhead()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainViewModel.Playback.cs");
        var body = MethodBody(code, "AdvancePlayhead");
        Assert.Contains("SyncAudioCuesToPlayhead", body);
    }

    [Fact]
    public void Playback_UsesSchedulerForCues()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainViewModel.Playback.cs");
        Assert.Contains("PreviewAudioScheduler", code);
    }

    [Fact]
    public void Player_SupportsPerCueStartStopWithDurationLimit()
    {
        var code = ReadRepoFile("src", "Editor.Audio", "AudioPreviewPlayer.cs");
        Assert.Contains("StartCue", code);
        Assert.Contains("StopCue", code);
        Assert.Contains("LimitedSampleProvider", code);
        Assert.Contains("MaxDurationSeconds", code);
    }
}
