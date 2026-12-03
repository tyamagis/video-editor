// LRC 形式の歌詞流し込みのテスト（LrcParser / LyricsImport.PlanLrcClips /
// LyricsFileReader.ReadLrcEntries・IsLrcFile）。
// タイムスタンプ解析の表記揺れ、offset の正負、複数タグ、メタ行、無タグ行、
// 空テキスト行、逆行・重複、fps 換算の丸め境界を厳密なフレーム値で検証する。

using System.Text;
using Editor.Core;
using Xunit;

namespace Editor.Tests;

/// <summary>LRC 形式の歌詞流し込みのテスト。</summary>
public sealed class LrcImportTests
{
    static LrcImportTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static Encoding ShiftJis => Encoding.GetEncoding(932);

    private static LyricsImportOptions Options(double duration = 4) => new()
    {
        StartSeconds = 0,
        IntervalSeconds = 3,
        ClipDurationSeconds = duration
    };

    private static string WriteTextFile(TempDirectory temp, string name, string text, Encoding encoding)
    {
        var path = temp.File(name);
        File.WriteAllText(path, text, encoding);
        return path;
    }

    // ---- タイムスタンプ解析 ----

    /// <summary>基本形式 [mm:ss.xx] が秒へ変換されること。</summary>
    [Fact]
    public void Parse_BasicTimestamp()
    {
        var entries = LrcParser.Parse("[00:12.34]あいうえお");
        Assert.Single(entries);
        Assert.Equal(12.34, entries[0].TimeSeconds, precision: 10);
        Assert.Equal("あいうえお", entries[0].Text);
    }

    /// <summary>[mm:ss]（分数部なし）も受理すること。</summary>
    [Fact]
    public void Parse_NoFraction()
    {
        var entries = LrcParser.Parse("[01:05]テキスト");
        Assert.Single(entries);
        Assert.Equal(65.0, entries[0].TimeSeconds);
    }

    /// <summary>分数部は桁数で解釈すること（1桁=1/10秒、3桁=1/1000秒）。</summary>
    [Fact]
    public void Parse_FractionDigitsInterpretedByLength()
    {
        var entries = LrcParser.Parse("[00:01.5]a\n[00:02.123]b\n[00:03:25]c");
        Assert.Equal(3, entries.Count);
        Assert.Equal(1.5, entries[0].TimeSeconds, precision: 10);
        Assert.Equal(2.123, entries[1].TimeSeconds, precision: 10);
        Assert.Equal(3.25, entries[2].TimeSeconds, precision: 10); // 区切り ':' の [mm:ss:xx]
    }

    /// <summary>0:00.00 は 0 秒、大きな分も正しく変換されること。</summary>
    [Fact]
    public void Parse_ZeroAndLargeMinutes()
    {
        var entries = LrcParser.Parse("[00:00.00]zero\n[123:45.67]big");
        Assert.Equal(2, entries.Count);
        Assert.Equal(0.0, entries[0].TimeSeconds);
        Assert.Equal(123 * 60 + 45.67, entries[1].TimeSeconds, precision: 10);
    }

    /// <summary>1行に複数タイムスタンプがあれば、同じテキストが各時刻に配置されること。</summary>
    [Fact]
    public void Parse_MultipleTimestampsPerLine_DuplicatesText()
    {
        var entries = LrcParser.Parse("[00:10.00][00:40.00]同じ歌詞");
        Assert.Equal(2, entries.Count);
        Assert.Equal(new[] { 10.0, 40.0 }, entries.Select(e => e.TimeSeconds));
        Assert.All(entries, e => Assert.Equal("同じ歌詞", e.Text));
    }

    /// <summary>メタタグ行（[ti:][ar:][al:][by:][length:] 等）は歌詞にしないこと。</summary>
    [Fact]
    public void Parse_MetadataLines_AreSkipped()
    {
        var entries = LrcParser.Parse(
            "[ti:タイトル]\n[ar:アーティスト]\n[al:アルバム]\n[by:作者]\n[length:03:30]\n[00:05.00]歌詞");
        Assert.Single(entries);
        Assert.Equal("歌詞", entries[0].Text);
        Assert.Equal(5.0, entries[0].TimeSeconds);
    }

    /// <summary>メタタグだけのファイルは歌詞 0 件になること。</summary>
    [Fact]
    public void Parse_OnlyMetadata_ReturnsEmpty()
    {
        Assert.Empty(LrcParser.Parse("[ti:タイトル]\n[ar:アーティスト]"));
    }

    /// <summary>タイムスタンプの無い通常行は LRC モードでは無視すること。</summary>
    [Fact]
    public void Parse_PlainLines_AreIgnored()
    {
        var entries = LrcParser.Parse("タグなし行\n[00:05.00]歌詞\nただのメモ");
        Assert.Single(entries);
        Assert.Equal("歌詞", entries[0].Text);
    }

    /// <summary>タイムスタンプだけでテキストが空（空白のみ含む）の行はクリップにしないこと。</summary>
    [Fact]
    public void Parse_TimestampOnlyLines_AreSkipped()
    {
        var entries = LrcParser.Parse("[00:10.00]\n[00:11.00]   \n[00:12.00]歌詞");
        Assert.Single(entries);
        Assert.Equal(12.0, entries[0].TimeSeconds);
    }

    /// <summary>時刻が逆行していても開始時刻の昇順に並ぶこと。</summary>
    [Fact]
    public void Parse_UnsortedInput_SortedByTime()
    {
        var entries = LrcParser.Parse("[00:20.00]B\n[00:05.00]A\n[00:12.00]C");
        Assert.Equal(new[] { "A", "C", "B" }, entries.Select(e => e.Text));
        Assert.Equal(new[] { 5.0, 12.0, 20.0 }, entries.Select(e => e.TimeSeconds));
    }

    /// <summary>拡張 LRC の単語タグ &lt;mm:ss.xx&gt; はテキストから取り除かれること。</summary>
    [Fact]
    public void Parse_WordTags_StrippedFromText()
    {
        var entries = LrcParser.Parse("[00:10.00]<00:10.00>あ<00:10.50>い<00:11.00>う");
        Assert.Single(entries);
        Assert.Equal("あいう", entries[0].Text);
    }

    /// <summary>ブラケットで始まってもタグでない行（[Chorus] 等）は歌詞にしないこと。</summary>
    [Fact]
    public void Parse_NonTagBracketLine_IsIgnored()
    {
        var entries = LrcParser.Parse("[Chorus]サビ\n[00:05.00]歌詞");
        Assert.Single(entries);
        Assert.Equal("歌詞", entries[0].Text);
    }

    // ---- offset ----

    /// <summary>正の offset は表示を早める（時刻から引く）こと（LRC 標準の解釈）。</summary>
    [Fact]
    public void Parse_PositiveOffset_ShiftsEarlier()
    {
        var entries = LrcParser.Parse("[offset:+500]\n[00:10.00]歌詞");
        Assert.Single(entries);
        Assert.Equal(9.5, entries[0].TimeSeconds, precision: 10);
    }

    /// <summary>負の offset は表示を遅らせる（時刻へ足される）こと。</summary>
    [Fact]
    public void Parse_NegativeOffset_ShiftsLater()
    {
        var entries = LrcParser.Parse("[offset:-500]\n[00:10.00]歌詞");
        Assert.Single(entries);
        Assert.Equal(10.5, entries[0].TimeSeconds, precision: 10);
    }

    /// <summary>符号なしの offset も受理し、正として扱うこと。</summary>
    [Fact]
    public void Parse_UnsignedOffset_TreatedAsPositive()
    {
        var entries = LrcParser.Parse("[offset:250]\n[00:10.00]歌詞");
        Assert.Equal(9.75, entries[0].TimeSeconds, precision: 10);
    }

    /// <summary>offset 適用後に負になる時刻は 0 に丸めること。</summary>
    [Fact]
    public void Parse_OffsetLargerThanTime_ClampsToZero()
    {
        var entries = LrcParser.Parse("[offset:+20000]\n[00:10.00]歌詞");
        Assert.Equal(0.0, entries[0].TimeSeconds);
    }

    /// <summary>offset が歌詞行より後ろにあっても全体へ適用されること。</summary>
    [Fact]
    public void Parse_OffsetAfterLyricLines_StillApplies()
    {
        var entries = LrcParser.Parse("[00:10.00]歌詞\n[offset:+1000]");
        Assert.Equal(9.0, entries[0].TimeSeconds, precision: 10);
    }

    // ---- 配置計画（フレーム） ----

    /// <summary>
    /// 長さは「次の行の開始まで」、最終行だけ設定の長さになること。
    /// フレーム値の完全一致で検証する（往復：LRC→配置→期待フレーム列）。
    /// </summary>
    [Fact]
    public void PlanLrcClips_DurationsUntilNextLine_LastUsesOption()
    {
        var entries = LrcParser.Parse("[00:00.00]a\n[00:10.00]b\n[00:25.00]c");
        var plan = LyricsImport.PlanLrcClips(entries, Options(duration: 4), frameRate: 30);
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project, plan);

        Assert.Equal(new long[] { 0, 300, 750 }, added.Select(c => c.StartFrame));
        Assert.Equal(new long[] { 300, 450, 120 }, added.Select(c => c.DurationFrames));
        Assert.Equal(new[] { "a", "b", "c" }, added.Select(c => c.Text));
    }

    /// <summary>秒→フレームの丸めは FrameTime（AwayFromZero）に従うこと：12.35秒×30=370.5→371。</summary>
    [Fact]
    public void PlanLrcClips_RoundingFollowsFrameTime()
    {
        var entries = LrcParser.Parse("[00:12.34]a\n[00:12.35]b");
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project, LyricsImport.PlanLrcClips(entries, Options(), 30));
        Assert.Equal(370, added[0].StartFrame); // 370.2 → 370
        Assert.Equal(371, added[1].StartFrame); // 370.5 → 371（中間は0から遠い方）
    }

    /// <summary>fps が違えば同じ時刻でもフレームが変わること（24fps の丸め境界）。</summary>
    [Fact]
    public void PlanLrcClips_At24Fps()
    {
        var entries = LrcParser.Parse("[00:00.02]a\n[00:00.04]b");
        var project = new EditorProject { FrameRate = 24 };
        var added = LyricsImport.ImportInto(project, LyricsImport.PlanLrcClips(entries, Options(), 24));
        Assert.Equal(0, added[0].StartFrame); // 0.48 → 0
        Assert.Equal(1, added[1].StartFrame); // 0.96 → 1
        Assert.Equal(1, added[0].DurationFrames); // 次の開始まで = 1
    }

    /// <summary>
    /// 異なるタイムスタンプでも同じフレームに落ちたら、長さは最小1フレームになること
    /// （0以下にしない）。次の行とは1フレームだけ重なるが配置は破綻しない。
    /// </summary>
    [Fact]
    public void PlanLrcClips_SameFrame_MinDurationOneFrame()
    {
        var entries = LrcParser.Parse("[00:10.00]a\n[00:10.01]b\n[00:20.00]c");
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project, LyricsImport.PlanLrcClips(entries, Options(), 30));
        Assert.Equal(new long[] { 300, 300, 600 }, added.Select(c => c.StartFrame));
        Assert.Equal(1, added[0].DurationFrames);
        Assert.Equal(300, added[1].DurationFrames);
    }

    /// <summary>完全に同一時刻の重複行でも両方配置され、先行行の長さは1フレームになること。</summary>
    [Fact]
    public void PlanLrcClips_ExactDuplicateTimes_BothPlaced()
    {
        var entries = LrcParser.Parse("[00:05.00]a\n[00:05.00]b");
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project, LyricsImport.PlanLrcClips(entries, Options(duration: 2), 30));
        Assert.Equal(2, added.Count);
        Assert.Equal(new long[] { 150, 150 }, added.Select(c => c.StartFrame));
        Assert.Equal(new long[] { 1, 60 }, added.Select(c => c.DurationFrames));
    }

    /// <summary>PlanLrcClips に未ソートのエントリを渡しても開始フレーム順に並ぶこと。</summary>
    [Fact]
    public void PlanLrcClips_UnsortedEntries_SortedByFrame()
    {
        var entries = new[] { new LrcLyricEntry(20, "B"), new LrcLyricEntry(5, "A") };
        var plan = LyricsImport.PlanLrcClips(entries, Options(), frameRate: 30);
        Assert.Equal(new[] { "A", "B" }, plan.Select(p => p.Text));
        Assert.Equal(new[] { 5.0, 20.0 }, plan.Select(p => p.StartSeconds));
        Assert.Equal(new[] { 15.0, 4.0 }, plan.Select(p => p.DurationSeconds));
    }

    /// <summary>複数タイムスタンプ行の「次の行」は配置後の時系列順で決まること。</summary>
    [Fact]
    public void PlanLrcClips_MultiTimestamp_DurationsFollowTimelineOrder()
    {
        // 配置後は 10秒（同じ歌詞）→ 20秒（別）→ 40秒（同じ歌詞）。
        var entries = LrcParser.Parse("[00:10.00][00:40.00]同じ\n[00:20.00]別");
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project, LyricsImport.PlanLrcClips(entries, Options(duration: 3), 30));
        Assert.Equal(new long[] { 300, 600, 1200 }, added.Select(c => c.StartFrame));
        Assert.Equal(new long[] { 300, 600, 90 }, added.Select(c => c.DurationFrames));
        Assert.Equal(new[] { "同じ", "別", "同じ" }, added.Select(c => c.Text));
    }

    /// <summary>LRC プランでは StartSeconds / IntervalSeconds は使わない（IntervalSeconds=0 でもエラーにしない）。</summary>
    [Fact]
    public void PlanLrcClips_IgnoresStartAndInterval()
    {
        var options = new LyricsImportOptions { StartSeconds = 999, IntervalSeconds = 0, ClipDurationSeconds = 2 };
        var entries = LrcParser.Parse("[00:05.00]a");
        var plan = LyricsImport.PlanLrcClips(entries, options, frameRate: 30);
        Assert.Single(plan);
        Assert.Equal(5.0, plan[0].StartSeconds);
        Assert.Equal(2.0, plan[0].DurationSeconds);
    }

    /// <summary>最終行の長さが 0 以下ならエラーになること。</summary>
    [Fact]
    public void PlanLrcClips_NonPositiveDuration_Throws()
    {
        var entries = LrcParser.Parse("[00:05.00]a");
        Assert.Throws<ArgumentException>(() =>
            LyricsImport.PlanLrcClips(entries, Options(duration: 0), frameRate: 30));
    }

    /// <summary>最終行の長さが NaN ならエラーになること。</summary>
    [Fact]
    public void PlanLrcClips_NaNDuration_Throws()
    {
        var entries = LrcParser.Parse("[00:05.00]a");
        Assert.Throws<ArgumentException>(() =>
            LyricsImport.PlanLrcClips(entries, Options(duration: double.NaN), frameRate: 30));
    }

    // ---- ファイル読み込み・判定 ----

    /// <summary>Shift_JIS の LRC ファイルが読めること。</summary>
    [Fact]
    public void ReadLrcEntries_ShiftJis_ReadsEntries()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.lrc", "[00:01.00]あいうえお\n[00:04.50]かきくけこ", ShiftJis);

        var entries = LyricsFileReader.ReadLrcEntries(path);

        Assert.Equal(2, entries.Count);
        Assert.Equal("あいうえお", entries[0].Text);
        Assert.Equal(1.0, entries[0].TimeSeconds);
        Assert.Equal(4.5, entries[1].TimeSeconds, precision: 10);
    }

    /// <summary>タイムスタンプ付き歌詞が無い LRC ファイルはエラーになること（何も配置しない）。</summary>
    [Fact]
    public void ReadLrcEntries_NoTimestampedLyrics_Throws()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.lrc", "[ti:タイトル]\nただのテキスト", new UTF8Encoding(false));

        var ex = Assert.Throws<LyricsImportException>(() => LyricsFileReader.ReadLrcEntries(path));
        Assert.Contains("タイムスタンプ", ex.Message);
    }

    /// <summary>拡張子 .lrc は内容がプレーンテキストでも LRC 判定になること。</summary>
    [Fact]
    public void IsLrcFile_LrcExtension_AlwaysTrue()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.LRC", "プレーンテキスト", new UTF8Encoding(false));
        Assert.True(LyricsFileReader.IsLrcFile(path));
    }

    /// <summary>.txt でもタイムスタンプタグがあれば LRC 判定になること。</summary>
    [Fact]
    public void IsLrcFile_TxtWithTimestamps_True()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.txt", "[00:01.00]歌詞", new UTF8Encoding(false));
        Assert.True(LyricsFileReader.IsLrcFile(path));
    }

    /// <summary>.txt のプレーンテキストは LRC 判定にならないこと（従来の等間隔プランのまま）。</summary>
    [Fact]
    public void IsLrcFile_PlainTxt_False()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.txt", "あいうえお\nかきくけこ", new UTF8Encoding(false));
        Assert.False(LyricsFileReader.IsLrcFile(path));
    }

    /// <summary>存在しないファイルは LRC 判定にならないこと（読み込み本体がエラーを出す）。</summary>
    [Fact]
    public void IsLrcFile_MissingFile_False()
    {
        using var temp = new TempDirectory();
        Assert.False(LyricsFileReader.IsLrcFile(temp.File("no-such.txt")));
    }

    /// <summary>LooksLikeLrc はタグの有無を正しく判定すること。</summary>
    [Fact]
    public void LooksLikeLrc_DetectsTimestampTags()
    {
        Assert.True(LrcParser.LooksLikeLrc("[ti:x]\n[00:01.00]歌詞"));
        Assert.False(LrcParser.LooksLikeLrc("[ti:x]\n歌詞だけ"));
        Assert.False(LrcParser.LooksLikeLrc(string.Empty));
    }

    /// <summary>ファイル経由の往復：LRC ファイル→配置→期待フレーム列の完全一致。</summary>
    [Fact]
    public void LrcFile_ToClips_ExactFrames()
    {
        using var temp = new TempDirectory();
        var path = WriteTextFile(temp, "song.lrc",
            "[ti:テスト曲]\n[offset:+100]\n[00:02.00]いち\n[00:05.50]に\n[00:05.50]に（重複）\n[00:09.00]さん",
            new UTF8Encoding(false));
        var entries = LyricsFileReader.ReadLrcEntries(path);
        var project = new EditorProject { FrameRate = 30 };
        var added = LyricsImport.ImportInto(project,
            LyricsImport.PlanLrcClips(entries, Options(duration: 2), project.FrameRate));

        // offset +100ms を引く：1.9秒→57、5.4秒→162、8.9秒→267。
        Assert.Equal(new long[] { 57, 162, 162, 267 }, added.Select(c => c.StartFrame));
        Assert.Equal(new long[] { 105, 1, 105, 60 }, added.Select(c => c.DurationFrames));
    }
}
