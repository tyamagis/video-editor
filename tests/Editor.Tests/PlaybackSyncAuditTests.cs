// 再生同期の配線監査テスト（実機確認の音声指摘2件の回帰）。
// Editor.App は WPF（net8.0-windows）のためテストプロジェクトから参照できない。
// KeyboardAndDropAuditTests と同じく、コードビハインドをソースとして読み、
// 実機でしか再現しない同期ミスを構造として検出する：
//  - 再生ヘッドを Timer の Tick 数で進めると、Tick の遅れがそのまま
//    音声とのずれになる（停止→再開で違う時間が鳴る）
//  - 波形描画がクリップの割合をファイル全体のバケットへ直接写像すると、
//    トリミングしたクリップで波形と音が食い違う

using Xunit;

namespace Editor.Tests;

public sealed class PlaybackSyncAuditTests
{
    private static bool IsRepoRoot(string path)
        => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));

    private static string RepoRoot()
    {
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(PlaybackSyncAuditTests).Assembly.Location),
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
    /// から探す（KeyboardAndDropAuditTests と同じ方式）。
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

    // ---- 事象2：再生ヘッドは経過時間で進める（Tick 数えにしない） ----

    [Fact]
    public void AdvancePlayhead_AdvancesByElapsedTime_NotTickCount()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainViewModel.Playback.cs");
        var body = MethodBody(code, "AdvancePlayhead");
        // 経過時間から位置を導く（PlaybackClock）こと。
        Assert.Contains("PlaybackClock", body);
        // Tick ごとに +1 する旧方式が残っていないこと。
        Assert.DoesNotContain("PlayheadFrame + 1", body);
    }

    [Fact]
    public void Playback_AnchorsClockWithStopwatch()
    {
        var code = ReadRepoFile("src", "Editor.App", "MainViewModel.Playback.cs");
        // 再生開始位置と開始時刻をアンカーとして記録する仕組みがあること。
        Assert.Contains("Stopwatch.GetTimestamp", code);
        Assert.Contains("GetElapsedTime", code);
    }

    // ---- 事象1：波形は使用範囲を経由してバケットを引く ----

    [Fact]
    public void DrawWaveform_MapsThroughUsedSourceRange()
    {
        var code = ReadRepoFile("src", "Editor.App", "Controls", "TimelineControl.xaml.cs");
        var body = MethodBody(code, "DrawWaveform");
        // 使用範囲を経由する写像（WaveformMapping）を使うこと。
        Assert.Contains("WaveformMapping", body);
        // 割合をファイル全体のバケットへ直接写像する旧式が残っていないこと。
        Assert.DoesNotContain("/ rect.Width * data.BucketCount", body);
    }
}
