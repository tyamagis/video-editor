// プレビュー用フレームのストリーミング取得。
// 従来は1フレームごとに ffmpeg プロセスを起動していたため、
// 30fps 再生で毎秒30回プロセスを立ち上げて重かった。
// ここでは ffmpeg を常駐させ、rawvideo をパイプで
// 連続デコードして必要な時刻のフレームを渡す。シーク時のみ張り直す。
// トランジション区間では2つの素材を交互に読むため、セッションは
// 素材ごとに最大2つまで保持する（3つめが要るときは最も古く使ったものを捨てる）。
// 取得に失敗した場合は呼び出し側が単発抽出（ThumbnailService）に
// フォールバックするので、プレビューが真っ黒になることはない。
//
// 逆再生対策：逆再生では素材時刻が毎フレーム少しずつ後退するため、常駐セッションは
// 毎回「巻き戻し」になって張り直し（＝単発抽出並みに遅い）だった。そこで、後退する
// 要求が検出されたら、要求時刻を含む一定区間（チャンク）を1回の ffmpeg 起動で
// まとめてデコードしてメモリにキャッシュし、以後は区間内をキャッシュから返す。
// 大きく後退するスクラブ（1ステップが上限超）でも、後退が続いていると分かった時点で
// チャンク読み込みに切り替える（単発の大きなシークでは読み込まない。ShouldLoadChunk 参照）。
// VFR 素材では「フレーム番号 = 時刻 × fps」の等間隔前提が成り立たないため、
// チャンクの組み立て方を変える：デコードに -fps_mode passthrough を付けて
// 素材フレームを間引き・複製なしでそのまま出し、同じデコード実行の showinfo
// ログから各フレームの PTS を拾って索引にする（showinfo の pts_time は
// シーク起点からの相対値なので、-ss の値を足して素材時刻に戻す）。要求への
// 応答は「実効シーク時刻以上の最初の PTS のフレーム」で、直接シークの意味論と
// 一致する。チャンクの範囲は CFR と同じ発想で「窓」に揃える：窓幅は
// バイト上限ぶんのフレーム数を平均フレームレートで割った時間で、逆再生は
// 窓の上端から入って下端へ進むため、窓内は1回のデコードで賄える。
// 要求位置からアドホックに読み始めると、デコード開始の半フレーム手前まで
// しか戻れないチャンクをステップごとに読み直すことになり、毎回シークする
// 従来経路より遅くなる（実測で確認した）。
// CFR のチャンクはフレーム番号で揃え（開始フレーム番号はチャンク長の倍数）、
// デコード開始は半フレーム分だけ手前にずらす。これにより、チャンク内フレームの
// 画素は「その時刻へ直接シークして最初に返るフレーム」と一致する（テストで担保する）。
// キャッシュは素材の身元（SourceIdentity）で照合し、上限（バイト数）を超えたら
// 最も古く使ったチャンクから捨てる。
//
// 終端の保持：素材の公称の長さ・fps に対して実際のフレーム供給がわずかに
// 足りない素材（生成動画など）では、末尾の要求が実フレームの終端を超える。
// 従来はそこで null（＝黒フレーム）を返し、終わったセッションを捨てて
// 張り直すため、黒フレームと巻き戻ったフレームが交互に出た。そこで、
// 1フレームでもデコードできたセッションが終端に達したら、最終フレームを
// 保持して終端以降の要求に返し続ける（張り直しもしない）。チャンクキャッシュ
// 側でも、終端まで読んだチャンクは同じく最終フレームを保持して返す。
// 保持の判定は「最終フレームのラベル時刻」だけでは不十分で、要求レートが
// 素材 fps より高い場合（例：24fps 素材を 30fps で書き出す）、フレームが
// 実時刻より先行して消費され、要求時刻がラベル時刻に届く前に終端に達する。
// その場合にラベル時刻で判定すると保持が外れ、張り直し→再生し直しの
// 巻き戻りリピートになる。そこで「終端を発見した要求時刻」も保持の
// 基準に加える（それ以降の前進要求は終端以降とみなす。終端より前への
// 巻き戻し要求はどちらの基準にも届かないため、従来どおり張り直す）。
// また、ffmpeg は全フレームを書き切ってから終了するので、最終フレームを
// 返した直後にプロセス終了が観測されることがある。その時点でセッションを
// 捨てると、まだ読み切っていない終端保持が失われて張り直し→巻き戻りに
// なるため、1フレームでも返したセッションはプロセス終了だけを理由に
// 捨てず、既存ストリームを EOF まで読んでから保持に入る（CanServe 参照）。

using System.Diagnostics;
using Editor.Core;

namespace Editor.Media;

/// <summary>ffmpeg を常駐させて rawvideo を連続で読むフレーム取得。</summary>
public sealed class StreamingFrameSource : IStreamingFrameSource, IDisposable
{
    private readonly FfmpegSettings _settings;
    private readonly MediaProbe _probe;
    private readonly Dictionary<string, (MediaInfo Info, SourceIdentity Identity)> _probeCache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>同時に保持する ffmpeg セッションの上限。トランジションで2素材を交互に読むため 2。</summary>
    private const int MaxSessions = 2;

    /// <summary>素材（パス＋横幅）ごとの常駐セッション。</summary>
    private readonly Dictionary<(string SourcePath, int MaxWidth), Session> _sessions = new();

    /// <summary>セッションの使用順（末尾が直近で使ったもの）。3つめが要るとき先頭を捨てる。</summary>
    private readonly List<(string SourcePath, int MaxWidth)> _sessionOrder = new();
    private bool _disposed;

    // ---- 逆再生用チャンクキャッシュ ----

    /// <summary>1チャンクの目標サイズ（バイト）。フレーム数 = この値 ÷ 1フレームのバイト数（下限・上限あり）。</summary>
    private const long ChunkTargetBytes = 48L * 1024 * 1024;

    /// <summary>チャンクキャッシュ全体の上限（バイト）。超えたら古いチャンクから捨てる（最新は残す）。</summary>
    private const long MaxChunkCacheBytes = 128L * 1024 * 1024;

    /// <summary>同時に保持するチャンク数の上限。</summary>
    private const int MaxChunks = 4;

    /// <summary>1チャンクのフレーム数の下限・上限。</summary>
    private const int MinChunkFrames = 4;
    private const int MaxChunkFrames = 120;

    /// <summary>即チャンク読み込みの対象とする最大のステップ幅（秒）。これより大きな後退は、続いている場合のみ対象になる（ShouldLoadChunk 参照）。</summary>
    private const double MaxReverseStepSeconds = 1.5;

    /// <summary>
    /// VFR チャンクの PTS 照合の許容誤差（秒）。デコード開始時刻をミリ秒グリッドに
    /// 揃えるため、PTS の復元誤差は時刻ベース量子化（µs〜サブms 級）と showinfo の
    /// 表示精度（µs 級）の合計以下に収まる。この誤差より大きく、実在するフレーム
    /// 間隔（240fps でも約 4ms）より小さい値にする。
    /// </summary>
    private const double PtsMatchEpsilonSeconds = 0.0015;

    /// <summary>
    /// 大きな後退ステップでもチャンク読み込みに切り替える、連続後退の回数。
    /// スクラブでは1ステップが MaxReverseStepSeconds を超え続けるが、後退が
    /// この回数続いたら「逆方向への移動中」とみなしてチャンクを読み込む。
    /// 単発の大きなシーク（後退が続かない）では読み込まないので、通常シークの
    /// 応答は従来どおり。
    /// </summary>
    private const int SustainedBackwardStreak = 3;

    /// <summary>チャンクキャッシュ（キー：素材パス＋横幅）。</summary>
    private readonly Dictionary<(string SourcePath, int MaxWidth), Chunk> _chunks = new();

    /// <summary>チャンクの使用順（末尾が直近）。上限超過時に先頭から捨てる。</summary>
    private readonly List<(string SourcePath, int MaxWidth)> _chunkOrder = new();

    /// <summary>キーごとの直近の要求時刻。後退ステップの検出に使う。</summary>
    private readonly Dictionary<(string SourcePath, int MaxWidth), double> _lastRequested = new();

    /// <summary>キーごとの連続後退回数（前進・静止で 0 に戻る）。大きな後退スクラブの検出に使う。</summary>
    private readonly Dictionary<(string SourcePath, int MaxWidth), int> _backwardStreak = new();

    /// <summary>テスト用：現在のチャンクキャッシュの件数と総バイト数。</summary>
    internal (int Count, long Bytes) ChunkCacheStats
        => (_chunks.Count, _chunks.Values.Sum(c => c.Bytes));

    /// <summary>ハードウェアデコードが使えない環境と分かったら true（以後ソフトウェアで動く）。</summary>
    private bool _hwaccelDisabled;

    public StreamingFrameSource(FfmpegSettings settings, MediaProbe probe)
    {
        _settings = settings;
        _probe = probe;
    }

    public async Task<VideoFrameData?> GetFrameAsync(
        string sourcePath, double timeSeconds, int maxWidth,
        CancellationToken ct = default)
    {
        if (timeSeconds < 0)
            timeSeconds = 0;

        var key = (sourcePath, maxWidth);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var info = await GetInfoAsync(sourcePath, ct).ConfigureAwait(false);
            if (info is null || !info.HasVideo || info.Width <= 0 || info.Height <= 0)
                throw new InvalidOperationException("映像情報が取れませんでした。");

            var fps = info.FrameRate > 0 ? info.FrameRate : 30.0;
            var outHeight = Math.Max(2, (int)Math.Round(info.Height * (double)maxWidth / info.Width));
            var frameBytes = maxWidth * outHeight * 4;

            // チャンクキャッシュは CFR / VFR 両対応（VFR は PTS 索引で引く。
            // TryServeFromChunk / LoadChunkAsync 参照）。
            var isVfr = info.IsVariableFrameRate;

            // 逆再生用チャンクキャッシュ：区間内なら即返す。
            // チャンクから返すときは、その素材の常駐セッションを捨てる。セッションの
            // 読み進み位置は現在の要求時刻と無関係になっているため、残しておくと
            // 次の順方向要求で古い位置のフレームを返しかねない。
            if (TryServeFromChunk(key, timeSeconds, fps, out var chunkFrame))
            {
                DisposeSession(key);
                NoteRequest(key, timeSeconds);
                return chunkFrame;
            }

            // 後退ステップ（逆再生の連続要求）を検出したら、区間をまとめて読み込む。
            // 大きな後退でも、後退が続いている（スクラブ中）なら読み込む。
            var stepBack = NoteRequest(key, timeSeconds);
            var isReverseStep = stepBack is { } back && ShouldLoadChunk(back, _backwardStreak[key]);
            if (isReverseStep
                && await LoadChunkAsync(sourcePath, key, timeSeconds, maxWidth, outHeight, frameBytes, fps, isVfr, ct)
                    .ConfigureAwait(false)
                && TryServeFromChunk(key, timeSeconds, fps, out chunkFrame))
            {
                DisposeSession(key); // 上のチャンク返却と同じ理由でセッションを捨てる。
                return chunkFrame;
            }

            // 終端まで読み切ったセッションが最終フレームを保持していて、要求が
            // その時刻以降なら、張り直さずに最終フレームを返す。終端より前への
            // 要求は従来どおり張り直す（下の CanServe が Ended を弾いて進む）。
            // 保持の基準は最終フレームのラベル時刻と、終端を発見した要求時刻の
            // 両方（どちらか届けば保持）。要求レートが素材 fps より高いと
            // フレームが先行消費され、ラベル時刻より手前で終端に達するため、
            // ラベル時刻だけでは保持が外れて巻き戻りリピートになる。
            if (_sessions.TryGetValue(key, out var endedSession)
                && endedSession.Ended
                && endedSession.LastFrame is not null
                && (timeSeconds >= endedSession.LastFrameTime - 1e-6
                    || timeSeconds >= endedSession.EndedAtRequestTime - 1e-6))
            {
                TouchSession(key);
                return new VideoFrameData(
                    endedSession.LastFrame, endedSession.Width, endedSession.Height, timeSeconds);
            }

            if (!_sessions.TryGetValue(key, out var session) || !CanServe(session, timeSeconds))
                session = await StartSessionAsync(sourcePath, timeSeconds, maxWidth, outHeight, frameBytes, ct)
                    .ConfigureAwait(false);
            else
                TouchSession(key); // 使えたので直近使用として記録する。

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var frame = await ReadFrameAsync(session, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    // 1フレームも読めずに終わった場合、ハードウェアデコードが
                    // 原因かもしれないので、1回だけソフトウェアで張り直す。
                    if (session.NextIndex == 0 && session.Hwaccel && !_hwaccelDisabled)
                    {
                        _hwaccelDisabled = true;
                        session = await StartSessionAsync(sourcePath, timeSeconds, maxWidth, outHeight, frameBytes, ct)
                            .ConfigureAwait(false);
                        continue;
                    }
                    session.Ended = true;
                    session.EndedAtRequestTime = timeSeconds;
                    // 終端まで読んだ。1フレームでも読めていれば、終端を超えた
                    // 要求には最終フレームを保持して返す（黒フレームにしない）。
                    // 1フレームも読めなかった場合だけ従来どおり null。
                    return session.LastFrame is not null
                        ? new VideoFrameData(session.LastFrame, session.Width, session.Height, timeSeconds)
                        : null;
                }

                var frameTime = session.StartSeconds + session.NextIndex / fps;
                session.NextIndex++;
                session.LastTime = frameTime;
                session.LastFrame = frame;
                session.LastFrameTime = frameTime;
                if (frameTime >= timeSeconds - 1e-6)
                    return new VideoFrameData(frame, session.Width, session.Height, frameTime);
                // 要求時刻より前なら読み捨てて次へ。
            }
        }
        catch (OperationCanceledException)
        {
            // 途中キャンセルはフレーム境界が崩れるのでその素材のセッションを捨てる。
            DisposeSession(key);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>そのセッションで timeSeconds を出せるか。</summary>
    private bool CanServe(Session s, double timeSeconds)
    {
        if (s.Ended)
            return false;
        // プロセスが終了していても、1フレームでも返したセッションは捨てない。
        // ffmpeg は全フレームを書き切ってから終了するため、終了の時点では
        // パイプに未読フレームが残っていることがあり、そのまま読み進めれば
        // EOF を発見して終端保持に入れる。終了だけを理由に捨てると保持状態が
        // 失われ、張り直したセッションが末尾を巻き戻して返す（要求側からは
        // レースに見える）。1フレームも返していないセッションは、起動失敗や
        // ハードウェアデコード不可の可能性があるため従来どおり捨てる
        // （読み側で null になった場合の張り直しに任せる）。
        if (s.NextIndex == 0 && HasExitedQuietly(s.Process))
            return false;
        if (timeSeconds < s.StartSeconds - 1e-6)
            return false; // 巻き戻しは張り直す。
        if (s.NextIndex > 0 && timeSeconds > s.LastTime + 2.0)
            return false; // 大きく先へ飛ぶときも張り直す方が速い。
        return true;
    }

    /// <summary>そのキーを直近で使ったものとして記録する（古い順の先頭から捨てるため）。</summary>
    private void TouchSession((string SourcePath, int MaxWidth) key)
    {
        _sessionOrder.Remove(key);
        _sessionOrder.Add(key);
    }

    private async Task<Session> StartSessionAsync(
        string sourcePath, double startSeconds, int maxWidth, int outHeight, int frameBytes,
        CancellationToken ct)
    {
        var key = (sourcePath, maxWidth);

        // 同じ素材の古いセッションがあれば捨てる。
        DisposeSession(key);

        // 上限を超えるときは最も古く使ったセッションを捨てる。
        while (_sessions.Count >= MaxSessions)
            DisposeSession(_sessionOrder[0]);

        // ハードウェアデコード（GPU）が使えればデコードを GPU に逃がす。
        // 使えない環境では起動直後にフレームが出ないので、呼び出し側で
        // ソフトウェアに切り替えて張り直す（GetFrameAsync 参照）。
        var hwaccel = _hwaccelDisabled ? string.Empty : "-hwaccel auto ";
        var args = FormattableString.Invariant($"-nostdin -loglevel error {hwaccel}-ss {startSeconds:F3} -i \"{sourcePath}\" ") +
                   $"-an -vf scale={maxWidth}:{outHeight} -pix_fmt bgra -f rawvideo -";
        var startInfo = FfmpegProcess.CreateStartInfo(_settings.FfmpegExePath, args);

        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new InvalidOperationException($"ffmpeg の起動に失敗しました: {ex.Message}", ex);
        }

        // stderr を読み捨てないとパイプが詰まって ffmpeg が止まる。失敗は無視する。
        _ = DrainStderrAsync(process.StandardError);

        var session = new Session
        {
            SourcePath = sourcePath,
            MaxWidth = maxWidth,
            Width = maxWidth,
            Height = outHeight,
            FrameBytes = frameBytes,
            StartSeconds = startSeconds,
            Hwaccel = !_hwaccelDisabled,
            Process = process,
            Stream = process.StandardOutput.BaseStream,
            LastTime = startSeconds
        };
        _sessions[key] = session;
        _sessionOrder.Add(key);
        await Task.CompletedTask.ConfigureAwait(false);
        return session;
    }

    /// <summary>ストリームから1フレーム分だけ読む。終端なら null。</summary>
    private static async Task<byte[]?> ReadFrameAsync(Session session, CancellationToken ct)
    {
        var buffer = new byte[session.FrameBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await session.Stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
                return null;
            read += n;
        }
        return buffer;
    }

    /// <summary>
    /// 要求時刻に対して「直接シークした場合に最初に返るフレーム」の番号。
    /// 直接シークは -ss が小数第3位までしか渡らないため、実効シーク時刻は
    /// Round(t, 3) になる。その時刻以降で最初のフレーム（pts が実効時刻以上で最小）を返す。
    /// </summary>
    private static long TargetFrameIndex(double timeSeconds, double fps)
    {
        var effective = Math.Round(timeSeconds, 3);
        return Math.Max(0, (long)Math.Ceiling((effective - 1e-9) * fps));
    }

    /// <summary>
    /// 要求を記録し、直前の要求からの後退幅（秒）を返す（初回は null）。
    /// 連続後退回数（_backwardStreak）もここで更新する：後退で +1、前進・静止で 0。
    /// </summary>
    private double? NoteRequest((string SourcePath, int MaxWidth) key, double timeSeconds)
    {
        double? stepBack = null;
        if (_lastRequested.TryGetValue(key, out var prevRequested))
        {
            stepBack = prevRequested - timeSeconds;
            _backwardStreak[key] = stepBack > 1e-6
                ? (_backwardStreak.TryGetValue(key, out var streak) ? streak : 0) + 1
                : 0;
        }
        else
        {
            _backwardStreak[key] = 0;
        }
        _lastRequested[key] = timeSeconds;
        return stepBack;
    }

    /// <summary>
    /// 後退幅と連続後退回数から、チャンク読み込みを始めるべきか判定する。
    /// 小さな後退（逆再生の通常ステップ）は即読み込む。大きな後退は、単発なら
    /// 通常シークの方が速いので読み込まず、後退が続いている（スクラブ中）と
    /// 分かった時点で読み込む。
    /// </summary>
    internal static bool ShouldLoadChunk(double stepBackSeconds, int backwardStreak)
    {
        if (!double.IsFinite(stepBackSeconds) || stepBackSeconds <= 1e-6)
            return false;
        return stepBackSeconds <= MaxReverseStepSeconds || backwardStreak >= SustainedBackwardStreak;
    }

    /// <summary>チャンクキャッシュから返せれば true（終端より後は最終フレームを保持して返す）。</summary>
    private bool TryServeFromChunk(
        (string SourcePath, int MaxWidth) key, double timeSeconds, double fps,
        out VideoFrameData? frame)
    {
        frame = null;
        if (!_chunks.TryGetValue(key, out var chunk))
            return false;

        // 素材が差し替えられていたら古いチャンクは捨てる。
        if (chunk.Identity is not { } identity
            || !SourceIdentity.TryCapture(key.SourcePath, out var current)
            || !identity.Matches(current))
        {
            DropChunk(key);
            return false;
        }

        if (chunk.FramePts is { } pts)
            return TryServeFromVfrChunk(key, chunk, pts, timeSeconds, out frame);

        var target = TargetFrameIndex(timeSeconds, fps);
        var local = target - chunk.StartFrameIndex;
        if (local < 0)
            return false; // チャンクより前は対象外（呼び出し側が必要なら読み直す）。
        if (local >= chunk.Frames.Count)
        {
            // 終端まで読んだチャンクなら、終端より後の要求には最終フレームを
            // 保持して返す（null＝黒フレームにしない。常駐セッション側の
            // 終端保持と同じ扱い）。終端まで読んでいないチャンクは対象外。
            if (!chunk.ReachedEnd || chunk.Frames.Count == 0)
                return false;
            TouchChunk(key);
            frame = new VideoFrameData(
                chunk.Frames[^1], chunk.Width, chunk.Height, target / fps);
            return true;
        }

        TouchChunk(key);
        frame = new VideoFrameData(
            chunk.Frames[(int)local], chunk.Width, chunk.Height, target / fps);
        return true;
    }

    /// <summary>
    /// VFR チャンク（PTS 索引）から返す。意味論は直接シークと同じで、実効シーク
    /// 時刻（ミリ秒丸め）以上の最初の PTS のフレームを返す。チャンクのデコード
    /// 開始時刻より前の要求は、開始より前に実在するフレームを取りこぼすため
    /// 対象外（呼び出し側が読み直す）。終端まで読んだチャンクでは、最終フレーム
    /// より後の要求に最終フレームを保持して返す（CFR チャンク・常駐セッションの
    /// 終端保持と同じ扱い）。
    /// </summary>
    private bool TryServeFromVfrChunk(
        (string SourcePath, int MaxWidth) key, Chunk chunk, double[] pts,
        double timeSeconds, out VideoFrameData? frame)
    {
        frame = null;
        var effective = Math.Round(timeSeconds, 3);
        if (effective < chunk.EarliestTimeSeconds - 1e-6)
            return false; // チャンクのデコード開始より前は対象外。

        var index = VfrFrameIndexForTime(pts, timeSeconds);
        if (index >= pts.Length)
        {
            // チャンクの最終フレームより後。終端まで読んだチャンクなら最終
            // フレームを保持して返し、まだ先があるチャンクは対象外。
            if (!chunk.ReachedEnd || chunk.Frames.Count == 0)
                return false;
            TouchChunk(key);
            frame = new VideoFrameData(chunk.Frames[^1], chunk.Width, chunk.Height, pts[^1]);
            return true;
        }

        TouchChunk(key);
        frame = new VideoFrameData(chunk.Frames[index], chunk.Width, chunk.Height, pts[index]);
        return true;
    }

    /// <summary>
    /// VFR チャンクの PTS 列から、要求時刻に対して返すフレームの位置を返す。
    /// 意味論は直接シークと同じ：実効シーク時刻（ミリ秒丸め）以上の最初の PTS。
    /// 復元誤差を吸収するため照合には PtsMatchEpsilonSeconds の余裕を持たせる。
    /// 最終フレームより後は pts.Length を返す（保持するかは呼び出し側が
    /// ReachedEnd で判断する）。前提：timeSeconds はチャンクのデコード開始
    /// （EarliestTimeSeconds）以降であること（未満の扱いは呼び出し側の責務）。
    /// </summary>
    internal static int VfrFrameIndexForTime(double[] pts, double timeSeconds)
    {
        var effective = Math.Round(timeSeconds, 3);
        var index = Array.BinarySearch(pts, effective - PtsMatchEpsilonSeconds);
        return index < 0 ? ~index : index;
    }

    /// <summary>
    /// 要求時刻を含むチャンクを1回の ffmpeg 起動でまとめてデコードしてキャッシュする。
    /// 成功したら true。1フレームも読めなければ false（呼び出し側は従来経路に進む）。
    /// </summary>
    private async Task<bool> LoadChunkAsync(
        string sourcePath, (string SourcePath, int MaxWidth) key, double timeSeconds,
        int maxWidth, int outHeight, int frameBytes, double fps, bool isVfr, CancellationToken ct)
    {
        var framesPerChunk = (int)Math.Clamp(ChunkTargetBytes / Math.Max(1, frameBytes), MinChunkFrames, MaxChunkFrames);

        Chunk chunk;
        if (isVfr)
        {
            // VFR：窓（時間幅）に揃えて、素材フレームをそのまま（passthrough）
            // デコードし、同一実行の showinfo から PTS を拾う。窓幅はバイト
            // 上限ぶんのフレーム数を平均レートで割った時間。逆再生は窓の
            // 上端から入って下端へ進むため、窓内は1回のデコードで賄え、
            // 窓をまたぐときだけ読み直す。
            var windowSeconds = framesPerChunk / fps;
            var windowStart = Math.Round(Math.Floor(timeSeconds / windowSeconds) * windowSeconds, 3);
            // 同じ窓の未カバー部分（密度が高く、上限フレーム数で窓の途中まで
            // しか読めなかった領域）は、読み直しても同じ所までしか届かない
            // ため、再デコードせず従来経路（毎回シーク）に任せる。
            if (_chunks.TryGetValue(key, out var existing)
                && existing.FramePts is { } existingPts
                && Math.Abs(existing.WindowStartSeconds - windowStart) < 1e-6
                && !existing.ReachedEnd
                && existingPts.Length > 0
                && timeSeconds > existingPts[^1])
                return false;
            // デコード開始は窓の開始の半フレーム手前。開始時刻はミリ秒
            // グリッドに揃える（-ss の F3 書式が無損失になり、PTS 復元の
            // 誤差が時刻ベース量子化だけに収まる）。
            var seekStart = Math.Max(0, Math.Round(windowStart - 0.5 / fps, 3));
            var (vfrFrames, streamPts, vfrReachedEnd) = await DecodeChunkAsync(
                sourcePath, seekStart, maxWidth, outHeight, frameBytes, framesPerChunk,
                capturePts: true, ct).ConfigureAwait(false);
            // PTS がフレーム数に満たなければ対応付けを信頼できないため、
            // チャンク化を諦めて従来経路（毎回シーク）に任せる。
            if (vfrFrames.Count == 0 || streamPts is null || streamPts.Length < vfrFrames.Count)
                return false;
            // showinfo の pts_time はシーク起点からの相対値。-ss に渡した値を
            // 足して素材時刻に戻す。余分に届いた PTS（パイプの先行分）は
            // 読んだフレーム数だけ使う。
            var pts = new double[vfrFrames.Count];
            for (var i = 0; i < pts.Length; i++)
                pts[i] = seekStart + streamPts[i];
            chunk = new Chunk
            {
                StartFrameIndex = 0,
                EarliestTimeSeconds = seekStart,
                WindowStartSeconds = windowStart,
                FramePts = pts,
                Frames = vfrFrames,
                ReachedEnd = vfrReachedEnd,
                Width = maxWidth,
                Height = outHeight,
                Bytes = (long)vfrFrames.Count * frameBytes,
                Identity = SourceIdentity.TryCapture(sourcePath, out var vfrIdentity) ? vfrIdentity : null
            };
        }
        else
        {
            var target = TargetFrameIndex(timeSeconds, fps);
            var startIndex = target / framesPerChunk * framesPerChunk;
            var labelStart = startIndex / fps;
            // デコード開始は半フレーム分だけ手前にずらす。-ss の小数第3位への丸めで
            // 開始フレームが落ちるのを防ぎ、最初に読めるフレームが開始フレームと一致するようにする。
            var seekStart = Math.Max(0, labelStart - 0.5 / fps);

            var (frames, _, reachedEnd) = await DecodeChunkAsync(
                sourcePath, seekStart, maxWidth, outHeight, frameBytes, framesPerChunk,
                capturePts: false, ct).ConfigureAwait(false);
            if (frames.Count == 0)
                return false;
            chunk = new Chunk
            {
                StartFrameIndex = startIndex,
                EarliestTimeSeconds = 0,
                WindowStartSeconds = 0,
                FramePts = null,
                Frames = frames,
                ReachedEnd = reachedEnd,
                Width = maxWidth,
                Height = outHeight,
                Bytes = (long)frames.Count * frameBytes,
                Identity = SourceIdentity.TryCapture(sourcePath, out var identity) ? identity : null
            };
        }

        DropChunk(key);
        _chunks[key] = chunk;
        _chunkOrder.Add(key);

        // 上限を超えたら最も古く使ったチャンクから捨てる（残り1つは上限超えでも残す）。
        while (_chunkOrder.Count > 1
            && (_chunks.Count > MaxChunks || _chunks.Values.Sum(c => c.Bytes) > MaxChunkCacheBytes))
            DropChunk(_chunkOrder[0]);
        return true;
    }

    /// <summary>showinfo ログの pts_time（シーク起点からの相対秒）を拾う正規表現。</summary>
    private static readonly System.Text.RegularExpressions.Regex PtsTimeRegex = new(
        @"pts_time:(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)",
        System.Text.RegularExpressions.RegexOptions.Compiled
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// ffmpeg を1回起動して最大 count フレームを連続デコードする（セッションには登録しない）。
    /// capturePts のときは VFR 用に、素材フレームをそのまま出し（-fps_mode passthrough：
    /// 付けないと ffmpeg が代表レートへ複製・間引きしてフレーム対応が壊れる）、
    /// showinfo の pts_time 列（シーク起点からの相対秒、出力順）も併せて返す。
    /// ReachedEnd は EOF を実際に読んで確認できた場合にだけ true
    /// （VFR ではフレーム密度が一様でないため、読めた数からの推定はできない）。
    /// count ちょうどで止まった場合も、最終フレームがちょうど上限と重なると
    /// 「まだ先がある」ように見えてしまうため、1フレームだけ余分に読んで
    /// EOF かどうかを確定させる（読めたフレームは捨てる。チャンクの範囲は
    /// 保存したフレームまでで、その先の要求は読み直しになる）。
    /// </summary>
    private async Task<(List<byte[]> Frames, double[]? StreamPts, bool ReachedEnd)> DecodeChunkAsync(
        string sourcePath, double seekStartSeconds, int maxWidth, int outHeight,
        int frameBytes, int count, bool capturePts, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var hwaccel = _hwaccelDisabled ? string.Empty : "-hwaccel auto ";
            // showinfo は info レベルのログなので、PTS を取る実行だけ loglevel を info にする。
            var logLevel = capturePts ? "info" : "error";
            var videoFilter = capturePts
                ? $"scale={maxWidth}:{outHeight},showinfo"
                : $"scale={maxWidth}:{outHeight}";
            var fpsMode = capturePts ? " -fps_mode passthrough" : string.Empty;
            var args = FormattableString.Invariant($"-nostdin -loglevel {logLevel} {hwaccel}-ss {seekStartSeconds:F3} -i \"{sourcePath}\" ") +
                       $"-an -vf {videoFilter} -pix_fmt bgra -f rawvideo{fpsMode} -";
            var startInfo = FfmpegProcess.CreateStartInfo(_settings.FfmpegExePath, args);
            var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (Exception)
            {
                process.Dispose();
                return (new List<byte[]>(), null, false); // 起動できない場合は従来経路に任せる。
            }
            var stderrText = capturePts ? CaptureStderrAsync(process.StandardError) : null;
            if (stderrText is null)
                _ = DrainStderrAsync(process.StandardError);

            var session = new Session
            {
                SourcePath = sourcePath,
                MaxWidth = maxWidth,
                Width = maxWidth,
                Height = outHeight,
                FrameBytes = frameBytes,
                StartSeconds = seekStartSeconds,
                Hwaccel = !_hwaccelDisabled,
                Process = process,
                Stream = process.StandardOutput.BaseStream,
                LastTime = seekStartSeconds
            };
            var frames = new List<byte[]>(count);
            var reachedEnd = false;
            try
            {
                while (frames.Count < count)
                {
                    ct.ThrowIfCancellationRequested();
                    var frame = await ReadFrameAsync(session, ct).ConfigureAwait(false);
                    if (frame is null)
                    {
                        reachedEnd = true;
                        break;
                    }
                    frames.Add(frame);
                }
                if (!reachedEnd && frames.Count == count)
                {
                    // 上限ちょうどで止まった場合は EOF かどうか未確定なので、
                    // 1フレームだけ余分に読んで確定させる（上のコメント参照）。
                    ct.ThrowIfCancellationRequested();
                    reachedEnd = await ReadFrameAsync(session, ct).ConfigureAwait(false) is null;
                }
            }
            finally
            {
                KillSession(session);
            }

            // 1フレームも出なかった場合、ハードウェアデコードが原因かもしれないので
            // 1回だけソフトウェアで読み直す（常駐セッション側と同じ扱い）。
            if (frames.Count == 0 && attempt == 0 && !_hwaccelDisabled)
            {
                _hwaccelDisabled = true;
                continue;
            }

            double[]? streamPts = null;
            if (stderrText is not null)
            {
                // プロセスは終了済みなので stderr は閉じているはず。万一の
                // ハングを避けるため、待ちは短い上限付きにする。
                var completed = await Task.WhenAny(stderrText, Task.Delay(5000, ct)).ConfigureAwait(false);
                if (completed != stderrText || stderrText.Result is not { } text)
                    return (new List<byte[]>(), null, false); // PTS を確定できなければチャンク化しない。
                streamPts = PtsTimeRegex.Matches(text)
                    .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                    .ToArray();
            }
            return (frames, streamPts, reachedEnd);
        }
    }

    /// <summary>stderr を最後まで読み、文字列として返す（showinfo の PTS 抽出用）。失敗時は null。</summary>
    private static async Task<string?> CaptureStderrAsync(StreamReader reader)
    {
        try
        {
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>そのキーを直近で使ったチャンクとして記録する。</summary>
    private void TouchChunk((string SourcePath, int MaxWidth) key)
    {
        _chunkOrder.Remove(key);
        _chunkOrder.Add(key);
    }

    /// <summary>そのキーのチャンクを捨てる（無ければ何もしない）。</summary>
    private void DropChunk((string SourcePath, int MaxWidth) key)
    {
        _chunks.Remove(key);
        _chunkOrder.Remove(key);
    }

    private async Task<MediaInfo?> GetInfoAsync(string path, CancellationToken ct)
    {
        // 素材が差し替えられていないか、身元（パス＋サイズ＋更新日時）で照合する。
        // 以前はパスだけで引いていたため、差し替え後の古い映像情報が残り続けた。
        if (_probeCache.TryGetValue(path, out var cached)
            && SourceIdentity.TryCapture(path, out var current)
            && cached.Identity.Matches(current))
            return cached.Info;
        try
        {
            var info = await _probe.ProbeAsync(path, ct).ConfigureAwait(false);
            if (SourceIdentity.TryCapture(path, out var fresh))
                _probeCache[path] = (info, fresh);
            return info;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>そのキーのセッションを捨てる（無ければ何もしない）。</summary>
    private void DisposeSession((string SourcePath, int MaxWidth) key)
    {
        if (!_sessions.TryGetValue(key, out var s))
            return;
        _sessions.Remove(key);
        _sessionOrder.Remove(key);
        KillSession(s);
    }

    /// <summary>ffmpeg プロセスを終了して破棄する。</summary>
    private static void KillSession(Session s)
    {
        try
        {
            // Kill(entireProcessTree: true) は子プロセスを探すために全プロセスを
            // 列挙し、保護されたプロセスで Win32Exception を吐いて Output を
            // 埋め尽くす。ffmpeg に子プロセスはいないので単体 Kill で十分。
            if (!HasExitedQuietly(s.Process))
                s.Process.Kill();
        }
        catch
        {
            // 終了済み・権限なしなどは無視する。
        }
        try
        {
            s.Process.Dispose();
        }
        catch
        {
            // 破棄時の失敗は無視する。
        }
    }

    /// <summary>HasExited が例外を吐く場合（ハンドル無効など）は終了扱いにする。</summary>
    private static bool HasExitedQuietly(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>stderr を読み捨てる。プロセス終了時の失敗は無視する。</summary>
    private static async Task DrainStderrAsync(StreamReader reader)
    {
        try
        {
            await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch
        {
            // 無視する。
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var key in _sessionOrder.ToList())
            DisposeSession(key);
        _chunks.Clear();
        _chunkOrder.Clear();
        _lastRequested.Clear();
        _backwardStreak.Clear();
        _gate.Dispose();
    }

    /// <summary>逆再生用にまとめてデコードした区間分のフレーム。</summary>
    private sealed class Chunk
    {
        /// <summary>区間の先頭フレームの番号（素材先頭を 0 とする連番）。VFR チャンクでは使わない（0）。</summary>
        public required long StartFrameIndex { get; init; }
        /// <summary>
        /// VFR チャンクの各フレームの素材時刻（PTS、秒、Frames と同順・同数）。
        /// CFR チャンクでは null（フレーム番号＝時刻×fps の等間隔で引く）。
        /// </summary>
        public required double[]? FramePts { get; init; }
        /// <summary>
        /// VFR チャンクのデコード開始時刻（-ss の実効値）。これより前の要求は
        /// チャンクの対象外（開始より前に実在するフレームを取りこぼすため）。
        /// CFR チャンクでは使わない（0）。
        /// </summary>
        public required double EarliestTimeSeconds { get; init; }
        /// <summary>
        /// VFR チャンクの窓の開始時刻（ミリ秒グリッド）。同じ窓の読み直し
        /// 判定に使う。CFR チャンクでは使わない（0）。
        /// </summary>
        public required double WindowStartSeconds { get; init; }
        public required List<byte[]> Frames { get; init; }
        /// <summary>素材の終端まで読み切ったか（この先の時刻は null が正解）。</summary>
        public required bool ReachedEnd { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required long Bytes { get; init; }
        /// <summary>読み込み時点の素材の身元。差し替え検出用（取れなかった場合は null で、常に無効扱い）。</summary>
        public required SourceIdentity? Identity { get; init; }
    }

    private sealed class Session
    {
        public required string SourcePath { get; init; }
        public required int MaxWidth { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int FrameBytes { get; init; }
        public required double StartSeconds { get; init; }
        public required bool Hwaccel { get; init; }
        public required Process Process { get; init; }
        public required Stream Stream { get; init; }
        public int NextIndex { get; set; }
        public double LastTime { get; set; }
        public bool Ended { get; set; }
        /// <summary>終端（読み切って null が返った）を発見したときの要求時刻。終端保持の判定に使う（LastFrameTime のラベルは要求レートが素材 fps より高いと要求時刻より先に進んでしまうため）。</summary>
        public double EndedAtRequestTime { get; set; }
        /// <summary>このセッションで最後にデコードできたフレーム（終端以降の要求に保持して返す用）。</summary>
        public byte[]? LastFrame { get; set; }
        /// <summary>LastFrame に付けた素材内時刻（StartSeconds + 番号 / fps のラベル）。</summary>
        public double LastFrameTime { get; set; }
    }
}
