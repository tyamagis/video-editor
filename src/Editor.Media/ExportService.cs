// MP4 書き出し（設計プラン 5章）。
// 形式は MP4 / H.264（音声 AAC）、1080p・4K、30fps・60fps。
// フェーズ1の土台として、まず単一クリップの区間書き出しを実装する。
// タイムライン全体の書き出しは Editor.Render の FrameSequenceExporter が
// フレームを順に描いて ffmpeg にパイプする（同じ ExportSettings を使う）。

using System.IO;
using Editor.Core;

namespace Editor.Media;

/// <summary>単一素材の区間を MP4 に書き出す。</summary>
public sealed class ExportService
{
    private readonly FfmpegSettings _settings;

    public ExportService(FfmpegSettings settings)
    {
        _settings = settings;
    }

    /// <summary>
    /// 素材の inPoint から duration 秒分（素材側の長さ）を切り出して MP4 化する。
    /// タイムライン編集の結果を1本の動画として確認する、最初の経路。
    /// reverse が true のとき、切り出した区間を映像・音声とも逆向きにする
    /// （-vf reverse / -af areverse。音声の無い素材でも -af areverse は無視され、失敗しない）。
    /// speed が 1.0 以外のとき、映像は setpts、音声は atempo（ピッチ保持）で速度を変え、
    /// 出力の長さは duration ÷ speed になる（タイムライン書き出しと同じ結果）。
    /// audioFadeInSeconds / audioFadeOutSeconds（タイムライン秒、クリップのフェード設定）
    /// が正のとき、音声フェードを適用する。包絡はタイムライン書き出しと同じ
    /// Core の AudioGainEnvelope のブレークポイント列から同じ volume フィルタを
    /// 組むため、プレビュー・タイムライン書き出し・単一クリップ書き出しで
    /// フェードの効き方が一致する。muted が true のときは音声を一切出力しない
    /// （-an。クリップのミュート設定を通すためのもの。ダッキングより優先する）。
    /// ducking が非 null のときはダッキングも適用する。この経路はプロジェクトを
    /// 受け取らないため、トリガーの解析とローカル時刻への写像は呼び出し側
    /// （App の MainViewModel）が済ませ、トリガー区間は対象クリップのローカル
    /// タイムライン秒で渡される。フェードとダッキングは同じ合成包絡
    /// （フェード×ダッキング）として掛かるため、全体ミックスと効き方が一致する。
    /// </summary>
    public async Task ExportSingleClipAsync(
        string sourcePath,
        double inPointSeconds,
        double durationSeconds,
        string outputPath,
        ExportSettings settings,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        bool reverse = false,
        double speed = 1.0,
        double audioFadeInSeconds = 0,
        double audioFadeOutSeconds = 0,
        bool muted = false,
        SingleClipDucking? ducking = null)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("素材ファイルが見つかりません。", sourcePath);
        settings.Validate();

        var clampedSpeed = Clip.ClampSpeed(speed);
        var outputDuration = durationSeconds / clampedSpeed;
        var envelope = BuildEnvelope(audioFadeInSeconds, audioFadeOutSeconds, ducking, outputDuration);
        var filters = BuildFilterArguments(reverse, clampedSpeed, envelope, muted);
        // ミュート時は音声ストリーム自体を出力しない（-an）。音声フィルタは
        // BuildFilterArguments 側でも付けない（-an と -af は併用できない）。
        var audioArgs = muted
            ? "-an"
            : FormattableString.Invariant($"-c:a aac -b:a {settings.AudioBitrateKbps}k");
        var args = FormattableString.Invariant($"-y -ss {inPointSeconds:F3} -i \"{sourcePath}\" -t {outputDuration:F3}") +
                   $"{filters} " +
                   $"-c:v libx264 -preset {settings.Preset} -crf {settings.Crf} " +
                   $"-pix_fmt yuv420p -r {settings.FrameRate} -s {settings.Width}x{settings.Height} " +
                   $"{audioArgs} -movflags +faststart \"{outputPath}\"";

        var exitCode = await FfmpegProcess.RunWithProgressAsync(
            _settings.FfmpegExePath, args, outputDuration, progress, ct).ConfigureAwait(false);

        if (exitCode != 0)
            throw new InvalidOperationException($"書き出しに失敗しました（ffmpeg 終了コード {exitCode}）。");
    }

    /// <summary>フェードだけの包絡（BuildEnvelope のフェード専用ラッパー）。</summary>
    internal static IReadOnlyList<GainBreakpoint>? BuildFadeEnvelope(
        double fadeInSeconds, double fadeOutSeconds, double timelineDurationSeconds)
        => BuildEnvelope(fadeInSeconds, fadeOutSeconds, null, timelineDurationSeconds);

    /// <summary>
    /// フェード設定（タイムライン秒）・ダッキング指定と出力の長さ（タイムライン秒）
    /// から、音声包絡（フェード×ダッキングの合成）のブレークポイント列を作る。
    /// タイムライン書き出しと全く同じ Core の計算
    /// （AudioGainEnvelope.BuildBreakpoints）を使うため、同じ設定では同じ点列に
    /// なる。フェードが両方とも 0（NaN は 0 として丸める）で、実効的な
    /// ダッキング（区間あり・下げる量 0dB 超）も無いとき、または長さが正の
    /// 有限値でないときは null（包絡なし＝従来通り volume フィルタを付けない）。
    /// フェードがクリップ長を超える・両フェードが重なる場合の丸めは Core 側
    /// （フェード長をクリップ長へ丸め、重なりは積）が担う。ダッキングの
    /// パラメータは合成クリップのセッタを通るため、対象クリップと同じクランプ
    /// （量 0〜30dB・アタック 0〜2秒・リリース 0〜5秒）が効く。
    /// この経路はプロジェクトを持たないメディア境界のため、Core のフレーム
    /// モデルに合わせる合成クリップは 1000fps の細かいグリッドで作る
    /// （ミリ秒精度の入力では従来の秒計算と一致する）。
    /// </summary>
    internal static IReadOnlyList<GainBreakpoint>? BuildEnvelope(
        double fadeInSeconds, double fadeOutSeconds, SingleClipDucking? ducking,
        double timelineDurationSeconds)
    {
        var fadeIn = AudioGainEnvelope.ClampFadeSeconds(fadeInSeconds);
        var fadeOut = AudioGainEnvelope.ClampFadeSeconds(fadeOutSeconds);
        var hasDucking = ducking is { TriggerIntervalsLocalSeconds.Count: > 0 }
            && AudioGainEnvelope.ClampDuckAmountDb(ducking.AmountDb) > 0;
        if (fadeIn <= 0 && fadeOut <= 0 && !hasDucking)
            return null;
        if (!double.IsFinite(timelineDurationSeconds) || timelineDurationSeconds <= 0)
            return null;

        const int gridFps = 1000;
        var clip = new Clip
        {
            StartFrame = 0,
            DurationFrames = FrameTime.ToFrame(timelineDurationSeconds, gridFps),
            AudioFadeInFrames = FrameTime.ToFrame(fadeIn, gridFps),
            AudioFadeOutFrames = FrameTime.ToFrame(fadeOut, gridFps),
        };
        IReadOnlyList<AudioSegment> intervals = Array.Empty<AudioSegment>();
        if (hasDucking)
        {
            clip.DuckingRole = DuckingRole.Target;
            clip.DuckingAmountDb = ducking!.AmountDb;
            clip.DuckingAttackSeconds = ducking.AttackSeconds;
            clip.DuckingReleaseSeconds = ducking.ReleaseSeconds;
            intervals = ducking.TriggerIntervalsLocalSeconds;
        }
        return AudioGainEnvelope.BuildBreakpoints(clip, intervals, gridFps);
    }

    /// <summary>
    /// 逆再生・速度変更・フェードの ffmpeg フィルタ引数（" -vf ... -af ..."、先頭に空白）。
    /// どれも無ければ空文字。映像の速度変更は setpts=PTS/速度（フレームの時刻を
    /// 割り、出力フレームレートで再サンプルされる）。音声はタイムライン書き出しと
    /// 同じ atempo 連鎖（ピッチ保持）を使うため、AudioExportPlanner と同じ規則で組む。
    /// 逆再生と速度変更の順序は、映像は reverse → setpts、音声は areverse → atempo
    /// （逆向きにした後で長さを変える。タイムライン書き出しのフィルタ順序と一致）。
    /// フェード包絡（envelope、クリップ相対・タイムライン秒のブレークポイント列）は
    /// 音声チェーンの最後に掛ける。areverse / atempo を通った後のストリーム時刻は
    /// 出力先頭からタイムライン方向に進むため、ブレークポイントの時刻とそのまま
    /// 一致する（タイムライン書き出しが asetpts の直後に掛けるのと同じ考え方）。
    /// 映像フィルタが無い場合は -vf 自体を付けない。
    /// </summary>
    internal static string BuildFilterArguments(
        bool reverse, double speed, IReadOnlyList<GainBreakpoint>? envelope = null,
        bool muted = false)
    {
        var clamped = Clip.ClampSpeed(speed);
        var hasSpeed = Math.Abs(clamped - 1.0) > 1e-9;

        var video = new List<string>();
        if (reverse)
            video.Add("reverse");
        if (hasSpeed)
            video.Add(FormattableString.Invariant($"setpts=PTS/{clamped:F3}"));

        var audio = new List<string>();
        if (!muted)
        {
            if (reverse)
                audio.Add("areverse");
            if (hasSpeed)
                audio.Add(AtempoChain(clamped));
            var envelopeFilter = AudioGainEnvelope.BuildVolumeFilter(envelope);
            if (envelopeFilter.Length > 0)
                audio.Add(envelopeFilter);
        }

        var parts = new List<string>();
        if (video.Count > 0)
            parts.Add($"-vf {string.Join(",", video)}");
        if (audio.Count > 0)
            parts.Add($"-af {string.Join(",", audio)}");
        return parts.Count == 0 ? string.Empty : " " + string.Join(" ", parts);
    }

    /// <summary>
    /// 速度（倍率）を ffmpeg の atempo の連鎖にする（カンマ区切り、末尾カンマなし）。
    /// atempo 1つは 0.5〜2.0 の範囲しか受け付けないため、範囲外は 2.0 / 0.5 を
    /// 先に掛けて残りを最後に掛ける。規則は AudioExportPlanner.AtempoChain と同じ。
    /// </summary>
    internal static string AtempoChain(double speed)
    {
        var clamped = Clip.ClampSpeed(speed);
        var parts = new List<string>();
        var remaining = clamped;
        while (remaining > 2.0)
        {
            parts.Add("atempo=2.000");
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            parts.Add("atempo=0.500");
            remaining /= 0.5;
        }
        parts.Add(FormattableString.Invariant($"atempo={remaining:F3}"));
        return string.Join(",", parts);
    }
}
