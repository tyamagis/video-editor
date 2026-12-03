// 歌詞ファイルの一括流し込み（Editor.Core）。
// テキストファイル（1行1フレーズ）から歌詞を読み、テキストクリップの
// 配置計画を作り、プロジェクトへ追加する。UI・WPF には依存しないため
// xUnit で直接テストできる。ファイル選択・設定ダイアログは Editor.App 側、
// 配置の Undo は MainViewModel.BeginEdit（スナップショット方式）が担う。

using System.Text;

namespace Editor.Core;

/// <summary>歌詞ファイルの読み込み・配置で起きた、ユーザーへ見せる失敗（ファイルが無い・空・文字コード不明など）。</summary>
public sealed class LyricsImportException : Exception
{
    public LyricsImportException(string message) : base(message) { }

    public LyricsImportException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>歌詞の一括流し込みの設定。</summary>
public sealed class LyricsImportOptions
{
    /// <summary>最初のクリップの開始時刻（秒）。負は 0 に丸める。</summary>
    public double StartSeconds { get; set; }

    /// <summary>次のクリップの開始までの間隔（秒）。0 より大きくなければならない。</summary>
    public double IntervalSeconds { get; set; } = 3.0;

    /// <summary>1クリップの長さ（秒）。0 より大きくなければならない。</summary>
    public double ClipDurationSeconds { get; set; } = 3.0;

    /// <summary>空行（空白だけの行を含む）を飛ばすか。既定は飛ばす。</summary>
    public bool SkipEmptyLines { get; set; } = true;

    /// <summary>設定が有効かを確認する。間隔・長さが 0 以下のときは ArgumentException。</summary>
    public void Validate()
    {
        // NaN・無限大は <= 0 のチェックをすり抜け、NaN の開始時刻や
        // 無限大の長さを持つクリップができてしまうため、有限でない値を弾く。
        if (!double.IsFinite(StartSeconds))
            throw new ArgumentException("開始時刻は有限の秒数にしてください。", nameof(StartSeconds));
        if (!double.IsFinite(IntervalSeconds) || IntervalSeconds <= 0)
            throw new ArgumentException("配置間隔は 0 より大きい秒数にしてください。", nameof(IntervalSeconds));
        if (!double.IsFinite(ClipDurationSeconds) || ClipDurationSeconds <= 0)
            throw new ArgumentException("1クリップの長さは 0 より大きい秒数にしてください。", nameof(ClipDurationSeconds));
    }
}

/// <summary>配置が決まった歌詞1行（テキスト・開始時刻・長さ）。</summary>
public sealed record PlannedLyricClip(string Text, double StartSeconds, double DurationSeconds);

/// <summary>歌詞ファイルの読み込み。</summary>
public static class LyricsFileReader
{
    /// <summary>UTF-8 の厳密なデコーダ（読めないバイトがあれば例外。BOM は Decode 側で先に除く）。</summary>
    private static readonly Encoding StrictUtf8 =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Shift_JIS の厳密なデコーダ（読めないバイトがあれば例外）。
    /// 遅延して作る：static フィールドの初期化順でプロバイダ登録より先に
    /// GetEncoding(932) が走ると、コードページが見つからず失敗するため。
    /// </summary>
    private static readonly Lazy<Encoding> StrictShiftJis = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    });

    /// <summary>
    /// 歌詞ファイルを読み、有効な行の一覧を返す（各行は前後の空白を除いたもの）。
    /// 空行は SkipEmptyLines に従って飛ばす。有効な行が0行のとき、
    /// ファイルが無い・開けないとき、文字コードが判別できないときは
    /// LyricsImportException（何も配置しないのが呼び出し側の約束）。
    /// </summary>
    public static IReadOnlyList<string> ReadPhrases(string path, LyricsImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var text = ReadText(path);

        var phrases = new List<string>();
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var phrase = line.Trim();
            if (options.SkipEmptyLines && phrase.Length == 0)
                continue;
            phrases.Add(phrase);
        }

        if (phrases.Count == 0)
            throw new LyricsImportException("歌詞の行がありません。空のファイルか、空行だけのファイルです。");

        return phrases;
    }

    /// <summary>
    /// ファイルを読み、デコード済みの文字列を返す。ファイルが無い・開けないとき、
    /// 文字コードが判別できないときは LyricsImportException。
    /// </summary>
    private static string ReadText(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new LyricsImportException(
                $"歌詞ファイルを開けませんでした：{Path.GetFileName(path)}（{ex.Message}）", ex);
        }

        try
        {
            return Decode(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new LyricsImportException(
                "歌詞ファイルの文字コードが判別できませんでした。UTF-8 または Shift_JIS で保存し直してください。", ex);
        }
    }

    /// <summary>
    /// そのファイルを LRC として扱うべきか。拡張子が .lrc なら無条件に LRC。
    /// それ以外は内容を見て、タイムスタンプタグ付きの行が1行でもあれば LRC と判定する
    /// （.txt に保存された LRC も拾う）。読めないファイルは false（読み込み本体が
    /// しかるべきエラーを出すため、ここでは握りつぶす）。
    /// </summary>
    public static bool IsLrcFile(string path)
    {
        if (string.Equals(Path.GetExtension(path), ".lrc", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            return LrcParser.LooksLikeLrc(Decode(File.ReadAllBytes(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// LRC ファイルを読み、タイムスタンプ付き歌詞の一覧を返す（[offset:] 反映済み、
    /// 開始時刻の昇順）。タイムスタンプ付きの歌詞が0件のとき、ファイルが無い・
    /// 開けないとき、文字コードが判別できないときは LyricsImportException
    /// （何も配置しないのが呼び出し側の約束）。
    /// </summary>
    public static IReadOnlyList<LrcLyricEntry> ReadLrcEntries(string path)
    {
        var entries = LrcParser.Parse(ReadText(path));
        if (entries.Count == 0)
            throw new LyricsImportException(
                "LRC のタイムスタンプ付き歌詞がありません。[mm:ss.xx] 形式のタグ付きの行が必要です。");
        return entries;
    }

    /// <summary>
    /// バイト列を文字列に直す。BOM があればそれに従い（UTF-8 / UTF-16 LE / UTF-16 BE）、
    /// 無ければ UTF-8 として厳密に読み、読めなければ Shift_JIS として厳密に読む。
    /// どちらでも読めなければ DecoderFallbackException。
    /// </summary>
    internal static string Decode(byte[] bytes)
    {
        // UTF-8 の BOM（EF BB BF）。UTF8Encoding は BOM を除かないため、先に除く。
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return StrictUtf8.GetString(bytes, 3, bytes.Length - 3);
        // UTF-16 LE / BE の BOM（Windows のメモ帳などが書く形式。おまけ対応）。
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // UTF-8 として読めないバイト列は Shift_JIS として読む。
            // こちらも厳密に読み、読めなければ例外をそのまま投げる。
            return StrictShiftJis.Value.GetString(bytes);
        }
    }
}

/// <summary>歌詞の行からテキストクリップの配置計画を作り、プロジェクトへ追加する。</summary>
public static class LyricsImport
{
    /// <summary>
    /// 各行の開始時刻を決める。開始時刻は StartSeconds から IntervalSeconds ずつ進む
    /// （間隔は「次のクリップの開始までの秒数」。長さより短い間隔だとクリップが重なるが、
    /// それはユーザーの指定どおりとする）。長さは全行 ClipDurationSeconds。
    /// 開始位置の負は 0 に丸める（マーカーと同じ流儀）。
    /// </summary>
    public static IReadOnlyList<PlannedLyricClip> PlanClips(
        IReadOnlyList<string> phrases, LyricsImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(phrases);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var start = Math.Max(0, options.StartSeconds);
        var plan = new List<PlannedLyricClip>(phrases.Count);
        for (var i = 0; i < phrases.Count; i++)
        {
            plan.Add(new PlannedLyricClip(
                phrases[i],
                start + i * options.IntervalSeconds,
                options.ClipDurationSeconds));
        }
        return plan;
    }

    /// <summary>
    /// LRC のエントリから配置計画を作る。長さは原則「次の行の開始まで」で、
    /// 最終行だけ設定の ClipDurationSeconds を使う。「次」は配置後の時系列順
    /// （開始フレーム昇順、同フレームは入力順を保つ安定ソート）で決める。
    /// 秒→フレーム変換は FrameTime（プロジェクト fps、AwayFromZero）に合わせ、
    /// 長さの計算もフレームで行うため、隣り合うクリップは隙間なく・重ならずに並ぶ。
    /// 同一フレームに重なる行は長さが 0 以下になるため、最小 1 フレームに丸める
    /// （その分だけ次の行と重なるが、配置自体は破綻しない）。
    /// StartSeconds / IntervalSeconds は LRC では使わない（検証もしない）。
    /// </summary>
    public static IReadOnlyList<PlannedLyricClip> PlanLrcClips(
        IReadOnlyList<LrcLyricEntry> entries, LyricsImportOptions options, int frameRate)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.ClipDurationSeconds) || options.ClipDurationSeconds <= 0)
            throw new ArgumentException("1クリップの長さは 0 より大きい秒数にしてください。", nameof(options));

        var fps = FrameTime.EffectiveFrameRate(frameRate);
        var lastDurationFrames = Math.Max(1, FrameTime.ToFrame(options.ClipDurationSeconds, fps));

        // 開始フレームで安定ソートする（時刻の逆行・重複があっても時系列に並ぶ）。
        var sorted = entries
            .Select(e => (e.Text, Frame: Math.Max(0, FrameTime.ToFrame(e.TimeSeconds, fps))))
            .OrderBy(e => e.Frame)
            .ToList();

        var plan = new List<PlannedLyricClip>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var durationFrames = i + 1 < sorted.Count
                ? Math.Max(1, sorted[i + 1].Frame - sorted[i].Frame)
                : lastDurationFrames;
            plan.Add(new PlannedLyricClip(
                sorted[i].Text,
                FrameTime.ToSeconds(sorted[i].Frame, fps),
                FrameTime.ToSeconds(durationFrames, fps)));
        }
        return plan;
    }

    /// <summary>
    /// 配置計画どおりにテキストクリップをプロジェクトへ追加する。
    /// テキストトラックが無ければ作る（名前は手動追加と同じ「テキスト 1」）。
    /// クリップは手動のテキスト追加と同じ既定値（フォント・サイズ・色は Clip の既定値）になる。
    /// 追加したクリップを返す。
    /// 配置計画は LRC ファイルのタイムスタンプ由来の秒で持つため、クリップ化の
    /// 境界でプロジェクトのフレームへ丸めて変換する。
    /// </summary>
    public static IReadOnlyList<Clip> ImportInto(EditorProject project, IReadOnlyList<PlannedLyricClip> plan)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(plan);

        var track = project.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Text)
            ?? project.AddTrack(TrackKind.Text, "テキスト 1");

        var added = new List<Clip>(plan.Count);
        foreach (var item in plan)
        {
            var clip = new Clip
            {
                Name = item.Text,
                Kind = ClipKind.Text,
                Text = item.Text,
                StartFrame = FrameTime.ToFrame(item.StartSeconds, project.FrameRate),
                DurationFrames = FrameTime.ToFrame(item.DurationSeconds, project.FrameRate)
            };
            track.Clips.Add(clip);
            added.Add(clip);
        }
        return added;
    }
}

/// <summary>LRC の歌詞1件（タイムスタンプ時刻とテキスト）。時刻は [offset:] 反映済み・0 以上。</summary>
public sealed record LrcLyricEntry(double TimeSeconds, string Text);

/// <summary>
/// LRC 形式（[mm:ss.xx] タイムスタンプ付き歌詞）の解析。
/// 仕様判断（LyricsImport の LRC プランの前提）：
/// ・タイムスタンプは [mm:ss] / [mm:ss.x] / [mm:ss.xx] / [mm:ss.xxx] と
///   区切りが ':' の [mm:ss:xx] を受理する。分数部は桁数で解釈する
///   （1桁=1/10秒、2桁=1/100秒、3桁=1/1000秒）。
/// ・[offset:+/-ミリ秒] は LRC 標準の解釈どおり「正の offset は表示を早める」
///   ＝ 各タグ時刻から offset を引く。ファイル内のどこにあっても全体に適用する。
///   適用後に負になる時刻は 0 に丸める。
/// ・1行に複数タイムスタンプがあれば、同じテキストを各時刻に配置する。
/// ・[ti:] [ar:] 等のメタタグ行、およびタイムスタンプの無い通常行は歌詞にしない
///   （LRC モードでは無視する。通常行を拾うのはプレーンテキストの等間隔プランの役目）。
/// ・タイムスタンプだけでテキストが空の行はクリップにしない。
/// ・拡張 LRC の単語タグ &lt;mm:ss.xx&gt; はテキストから取り除く（時刻としては使わない）。
/// ・結果は開始時刻の昇順（同時刻は入力順を保つ安定ソート）。
/// </summary>
public static class LrcParser
{
    /// <summary>テキストが LRC らしいか（タイムスタンプタグ付きの行が1行でもあるか）。</summary>
    public static bool LooksLikeLrc(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var (times, _, _) = ScanLeadingTags(line);
            if (times.Count > 0)
                return true;
        }
        return false;
    }

    /// <summary>LRC テキストを解析し、歌詞エントリを開始時刻の昇順で返す。</summary>
    public static IReadOnlyList<LrcLyricEntry> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var raw = new List<(double Time, string Text)>();
        long offsetMs = 0;
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var (times, rest, lineOffsetMs) = ScanLeadingTags(line);
            if (lineOffsetMs is not null)
                offsetMs = lineOffsetMs.Value;
            if (times.Count == 0)
                continue; // メタタグ行・通常行は歌詞にしない。
            var lyric = StripWordTags(rest).Trim();
            if (lyric.Length == 0)
                continue; // タイムスタンプだけの行はクリップにしない。
            foreach (var time in times)
                raw.Add((time, lyric));
        }

        var offsetSeconds = offsetMs / 1000.0;
        return raw
            .Select(e => new LrcLyricEntry(Math.Max(0, e.Time - offsetSeconds), e.Text))
            .OrderBy(e => e.TimeSeconds)
            .ToList();
    }

    /// <summary>
    /// 行頭のブラケットタグ列を走査する。タイムスタンプの時刻（秒）一覧、タグを
    /// 除いた残りの文字列、この行に [offset:] があればその値（ミリ秒）を返す。
    /// タイムスタンプでもメタタグでもないブラケットに当たったら、そこで走査を止め、
    /// そのブラケット以降はテキストとして残す。
    /// </summary>
    private static (List<double> Times, string Remainder, long? OffsetMs) ScanLeadingTags(string line)
    {
        var times = new List<double>();
        long? offsetMs = null;
        var rest = line.TrimStart();
        while (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close < 0)
                break;
            var content = rest[1..close];
            if (TryParseTimestamp(content, out var seconds))
            {
                times.Add(seconds);
                rest = rest[(close + 1)..];
                continue;
            }
            if (TryParseMetadata(content, out var key, out var value))
            {
                if (key.Equals("offset", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    offsetMs = parsed;
                rest = rest[(close + 1)..];
                continue;
            }
            break;
        }
        return (times, rest, offsetMs);
    }

    /// <summary>
    /// タイムスタンプ文字列 [mm:ss] / [mm:ss.x] / [mm:ss.xx] / [mm:ss.xxx] /
    /// [mm:ss:xx] を秒に直す。分は1桁以上、秒は1〜2桁、分数部は1〜3桁。
    /// 形式に合わなければ false。
    /// </summary>
    internal static bool TryParseTimestamp(string content, out double seconds)
    {
        seconds = 0;
        var colon = content.IndexOf(':');
        if (colon <= 0)
            return false;
        var minutesPart = content[..colon];
        // 桁数が非常識に多い分表記は long への変換で溢れるため弾く。
        if (minutesPart.Length > 5 || !minutesPart.All(char.IsDigit))
            return false;
        var rest = content[(colon + 1)..];
        var sep = rest.IndexOfAny(new[] { '.', ':' });
        var secondsPart = sep < 0 ? rest : rest[..sep];
        var fractionPart = sep < 0 ? string.Empty : rest[(sep + 1)..];
        if (secondsPart.Length is < 1 or > 2 || !secondsPart.All(char.IsDigit))
            return false;
        if (sep >= 0 && (fractionPart.Length is < 1 or > 3 || !fractionPart.All(char.IsDigit)))
            return false;

        var fraction = fractionPart.Length == 0
            ? 0.0
            : long.Parse(fractionPart) / Math.Pow(10, fractionPart.Length);
        seconds = long.Parse(minutesPart) * 60.0 + long.Parse(secondsPart) + fraction;
        return true;
    }

    /// <summary>
    /// メタタグ [key:value] か。key は英字または '#' で始まり、英数字・'#'・'_'・'-' のみ。
    /// タイムスタンプ（先頭が数字）は TryParseTimestamp 側で先に判定される。
    /// </summary>
    private static bool TryParseMetadata(string content, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        var colon = content.IndexOf(':');
        if (colon <= 0)
            return false;
        var candidate = content[..colon];
        if (!(char.IsLetter(candidate[0]) || candidate[0] == '#'))
            return false;
        if (!candidate.All(c => char.IsLetterOrDigit(c) || c is '#' or '_' or '-'))
            return false;
        key = candidate;
        value = content[(colon + 1)..].Trim();
        return true;
    }

    /// <summary>拡張 LRC の単語タグ &lt;mm:ss.xx&gt; をテキストから取り除く。</summary>
    private static string StripWordTags(string text)
    {
        if (!text.Contains('<'))
            return text;
        var builder = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '<')
            {
                var close = text.IndexOf('>', i + 1);
                if (close > i + 1 && TryParseTimestamp(text[(i + 1)..close], out _))
                {
                    i = close + 1;
                    continue;
                }
            }
            builder.Append(text[i]);
            i++;
        }
        return builder.ToString();
    }
}
