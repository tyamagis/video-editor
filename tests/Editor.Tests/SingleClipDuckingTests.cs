// 単一クリップ書き出しのダッキング（トリガークリップ指定方式）のテスト。
// 設計：トリガーの鳴っている区間（素材相対秒）は Core の
// MapTriggerSegmentsToClipLocal で対象クリップのローカル時刻へ写され、
// Media の ExportService.BuildEnvelope がフェードと合成した1本の包絡
// （AudioGainEnvelope.BuildBreakpoints）として掛ける。パラメータと計算は
// 全体ミックスと共有し、二重実装しないことを一致テストで担保する。
// テスト方針：合格させるためでなく不具合を洗い出すため。フレーム境界の
// 一致、範囲外トリガーのアタック／リリースの裾、自己トリガーの除外、
// 無音トリガー、フェードとの積、ミュート優先を厳密に検証する。

using Editor.Core;
using Editor.Media;
using Xunit;

namespace Editor.Tests;

/// <summary>単一クリップ書き出しダッキングのテスト。</summary>
public sealed class SingleClipDuckingTests
{
    private const int Fps = 10; // 1フレーム = 0.1秒で計算しやすいグリッド。

    private static Clip MakeTarget(long startFrame = 50, long durationFrames = 100)
    {
        var clip = new Clip
        {
            Kind = ClipKind.Audio,
            SourcePath = "target.wav",
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            DuckingRole = DuckingRole.Target,
        };
        clip.DuckingAmountDb = 12;
        clip.DuckingAttackSeconds = 0.5;
        clip.DuckingReleaseSeconds = 1.0;
        return clip;
    }

    private static Clip MakeTrigger(long startFrame = 30, long durationFrames = 200,
        long inPointFrames = 0, double speed = 1.0, bool reversed = false)
        => new()
        {
            Kind = ClipKind.Audio,
            SourcePath = "trigger.wav",
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            InPointFrames = inPointFrames,
            Speed = speed,
            IsReversed = reversed,
            DuckingRole = DuckingRole.Trigger,
        };

    // ---- ローカル時刻への写像（フレーム境界の一致） ----

    [Fact]
    public void MapToLocal_ShiftsByTargetStart_OnFrameBoundaries()
    {
        var target = MakeTarget();           // 開始 5.0 秒。
        var trigger = MakeTrigger();         // 開始 3.0 秒・イン点 0。
        var segments = new[] { new AudioSegment(3.0, 4.5), new AudioSegment(7.0, 7.1) };

        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(target, trigger, segments, Fps);

        // タイムライン (6.0, 7.5) と (10.0, 10.1) → ローカルは開始 5.0 を引く。
        Assert.Equal(new[] { new AudioSegment(1.0, 2.5), new AudioSegment(5.0, 5.1) }, local);
    }

    [Fact]
    public void MapToLocal_TriggerBeforeTarget_KeepsNegativeStart()
    {
        var target = MakeTarget();
        var trigger = MakeTrigger();
        // 素材相対 (1.0, 2.0) → タイムライン (4.0, 5.0) → ローカル (-1.0, 0.0)。
        // 対象の先頭ちょうどで鳴り終わる区間は、切り取らず負の開始を保つ
        // （リリースの裾が対象の先頭に効くため）。
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
            target, trigger, new[] { new AudioSegment(1.0, 2.0) }, Fps);
        Assert.Equal(new[] { new AudioSegment(-1.0, 0.0) }, local);
    }

    [Fact]
    public void MapToLocal_SelfTrigger_ReturnsEmpty()
    {
        var clip = MakeTarget();
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
            clip, clip, new[] { new AudioSegment(0.0, 3.0) }, Fps);
        Assert.Empty(local);
    }

    [Fact]
    public void MapToLocal_SilentTrigger_ReturnsEmpty()
    {
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
            MakeTarget(), MakeTrigger(), Array.Empty<AudioSegment>(), Fps);
        Assert.Empty(local);
    }

    [Fact]
    public void MapToLocal_MatchesTimelinePathShifted()
    {
        // 全体ミックスの CollectTriggerIntervals（タイムライン絶対）から対象の
        // 開始を引いたものと完全一致すること＝二つの経路で効き方がずれない。
        var target = MakeTarget();
        var trigger = MakeTrigger();
        var segments = new[] { new AudioSegment(0.3, 1.7), new AudioSegment(4.0, 9.0) };

        var project = new EditorProject();
        var track = project.AddTrack(TrackKind.Audio, "A1");
        track.Clips.Add(target);
        track.Clips.Add(trigger);
        var timeline = AudioGainEnvelope.CollectTriggerIntervals(
            project, target, _ => segments, Fps);
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(target, trigger, segments, Fps);

        Assert.Equal(
            timeline.Select(s => new AudioSegment(s.StartSeconds - 5.0, s.EndSeconds - 5.0)),
            local);
    }

    [Fact]
    public void MapToLocal_TriggerSpeed2_CompressesIntervals()
    {
        var target = MakeTarget();
        var trigger = MakeTrigger(inPointFrames: 10, speed: 2.0); // イン点 1.0 秒。
        // 素材相対 (2.0, 4.0)：素材オフセット (3.0, 5.0) → イン点を引いて速度で
        // 割ると (1.0, 2.0) → タイムライン (4.0, 5.0) → ローカル (-1.0, 0.0)。
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
            target, trigger, new[] { new AudioSegment(2.0, 4.0) }, Fps);
        Assert.Equal(new[] { new AudioSegment(-1.0, 0.0) }, local);
    }

    [Fact]
    public void MapToLocal_ReversedTrigger_MirrorsIntervals()
    {
        var target = MakeTarget();
        var trigger = MakeTrigger(reversed: true); // 長さ 20 秒・イン点 0。
        // 逆再生：素材相対 (2.0, 4.0) は素材末尾側から (16.0, 18.0) に写る
        // → タイムライン (19.0, 21.0) → ローカル (14.0, 16.0)。
        var local = AudioGainEnvelope.MapTriggerSegmentsToClipLocal(
            target, trigger, new[] { new AudioSegment(2.0, 4.0) }, Fps);
        Assert.Equal(new[] { new AudioSegment(14.0, 16.0) }, local);
    }

    // ---- 範囲外トリガーの裾（アタック／リリース）が対象の端に効くこと ----
    // DuckGainAt は生パラメータ版（時刻・区間・量・アタック・リリース）で評価する。
    // 台形は線形ゲイン域で補間される：中点は (1 + duck) / 2。

    private static double DuckAt(double t, params AudioSegment[] intervals)
        => AudioGainEnvelope.DuckGainAt(t, intervals, amountDb: 12, attackSeconds: 0.5, releaseSeconds: 1.0);

    [Fact]
    public void DuckGain_IntervalEndingAtTargetStart_FullDuckThenRelease()
    {
        var intervals = new[] { new AudioSegment(-1.0, 0.0) };
        var floor = Math.Pow(10, -12.0 / 20);
        var mid = (1.0 + floor) / 2;

        // 先頭ちょうど：区間の終端＝まだ全下げ。
        Assert.Equal(floor, DuckAt(0.0, intervals), 10);
        // リリース半ば（0.5 秒後）：線形補間の中点。
        Assert.Equal(mid, DuckAt(0.5, intervals), 10);
        // リリース完了（1.0 秒後）：元通り。
        Assert.Equal(1.0, DuckAt(1.0, intervals), 10);
    }

    [Fact]
    public void DuckGain_IntervalEndingBeforeStart_TailFullyDecayedAtStart()
    {
        var intervals = new[] { new AudioSegment(-2.0, -1.0) }; // リリース 1.0 秒。
        var floor = Math.Pow(10, -12.0 / 20);
        // 終了からちょうどリリース長だけ経った先頭では、裾は消えている。
        Assert.Equal(1.0, DuckAt(0.0, intervals), 10);
        // 終了の 0.5 秒後（＝開始の 0.5 秒前）ではまだ中点まで下がっている。
        Assert.Equal((1.0 + floor) / 2, DuckAt(-0.5, intervals), 10);
    }

    [Fact]
    public void DuckGain_IntervalInside_AttackAndReleaseCorners()
    {
        var intervals = new[] { new AudioSegment(1.0, 2.5) };
        var floor = Math.Pow(10, -12.0 / 20);
        var mid = (1.0 + floor) / 2;

        Assert.Equal(1.0, DuckAt(1.0, intervals), 10);   // アタック開始点。
        Assert.Equal(mid, DuckAt(1.25, intervals), 10);  // アタック半ば。
        Assert.Equal(floor, DuckAt(1.5, intervals), 10); // 下げ切り。
        Assert.Equal(floor, DuckAt(2.0, intervals), 10); // 区間内。
        Assert.Equal(mid, DuckAt(3.0, intervals), 10);   // リリース半ば。
        Assert.Equal(1.0, DuckAt(3.5, intervals), 10);   // リリース完了。
    }

    // ---- Media の合成包絡（フェード×ダッキング） ----

    private static SingleClipDucking Ducking(params AudioSegment[] intervals)
        => new(12, 0.1, 0.3, intervals);

    [Fact]
    public void BuildEnvelope_DuckingOnly_EqualsCoreBreakpoints()
    {
        var intervals = new[] { new AudioSegment(1.0, 2.0) };
        var actual = ExportService.BuildEnvelope(0, 0, Ducking(intervals), timelineDurationSeconds: 4);
        Assert.NotNull(actual);

        // 1000fps グリッドの等価クリップで Core が作る点列と完全一致する。
        var reference = new Clip
        {
            StartFrame = 0,
            DurationFrames = 4000,
            DuckingRole = DuckingRole.Target,
        };
        reference.DuckingAmountDb = 12;
        reference.DuckingAttackSeconds = 0.1;
        reference.DuckingReleaseSeconds = 0.3;
        var expected = AudioGainEnvelope.BuildBreakpoints(reference, intervals, 1000);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildEnvelope_NoEffectiveDucking_ReturnsNull()
    {
        // 区間なし（無音トリガー）・量 0dB は、フェードが無ければ包絡なし。
        Assert.Null(ExportService.BuildEnvelope(0, 0, Ducking(), timelineDurationSeconds: 4));
        Assert.Null(ExportService.BuildEnvelope(0, 0,
            new SingleClipDucking(0, 0.1, 0.3, new[] { new AudioSegment(1, 2) }),
            timelineDurationSeconds: 4));
        Assert.Null(ExportService.BuildEnvelope(0, 0, null, timelineDurationSeconds: 4));
    }

    /// <summary>ブレークポイント列を線形補間で評価する（volume フィルタの効き方）。</summary>
    private static double Evaluate(IReadOnlyList<GainBreakpoint> points, double t)
    {
        if (t <= points[0].TimeSeconds)
            return points[0].Gain;
        for (var i = 1; i < points.Count; i++)
        {
            if (t > points[i].TimeSeconds)
                continue;
            var (t0, g0) = (points[i - 1].TimeSeconds, points[i - 1].Gain);
            var (t1, g1) = (points[i].TimeSeconds, points[i].Gain);
            return t1 <= t0 ? g1 : g0 + (g1 - g0) * (t - t0) / (t1 - t0);
        }
        return points[^1].Gain;
    }

    [Fact]
    public void BuildEnvelope_FadeTimesDuck_IsProduct()
    {
        // フェードイン 2 秒 × ダッキング（区間 1〜3 秒・アタック／リリース 0.2 秒）。
        var envelope = ExportService.BuildEnvelope(2.0, 0,
            new SingleClipDucking(12, 0.2, 0.2, new[] { new AudioSegment(1.0, 3.0) }),
            timelineDurationSeconds: 4);
        Assert.NotNull(envelope);
        var floor = Math.Pow(10, -12.0 / 20);

        // t=1.5：フェード 0.75 × ダッキング全下げ。
        Assert.Equal(0.75 * floor, Evaluate(envelope!, 1.5), 6);
        // t=0.5：フェード 0.25、ダッキングなし。
        Assert.Equal(0.25, Evaluate(envelope!, 0.5), 6);
        // t=3.5：フェード完了 1.0、リリース完了でダッキングなし。
        Assert.Equal(1.0, Evaluate(envelope!, 3.5), 6);
    }

    [Fact]
    public void BuildEnvelope_DuckingOutsideRange_NoVolumeFilter()
    {
        // 対象の範囲と全く重ならない（裾も届かない）トリガー区間では、点列は
        // 作られてもゲインは終始 1 で、フィルタ文字列は空になる。
        var envelope = ExportService.BuildEnvelope(0, 0,
            Ducking(new AudioSegment(-30.0, -20.0)), timelineDurationSeconds: 4);
        Assert.NotNull(envelope);
        Assert.All(envelope!, p => Assert.Equal(1.0, p.Gain));
        Assert.Equal("", AudioGainEnvelope.BuildVolumeFilter(envelope!));
    }

    // ---- UI 配線のソース監査 ----

    [Fact]
    public void SingleClipExport_IsWiredThroughDialogAndViewModel()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src/Editor.App/MainWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(root, "src/Editor.App/MainWindow.xaml.cs"));
        var vm = File.ReadAllText(Path.Combine(root, "src/Editor.App/MainViewModel.Export.cs"));
        var media = File.ReadAllText(Path.Combine(root, "src/Editor.Media/ExportService.cs"));

        // メニュー入口（ファイル／クリップの両方）が同じハンドラに配線される。
        Assert.Contains("Header=\"選択クリップを単独で書き出す…\" Click=\"ExportSingleClipMenu_Click\"", xaml);
        Assert.Contains("Header=\"単独で書き出す…\" Click=\"ExportSingleClipMenu_Click\"", xaml);
        // ハンドラはトリガー指定ダイアログを経て VM を呼ぶ。
        Assert.Contains("SingleClipExportDialog", code);
        Assert.Contains("ExportSingleClipAsync(", code);
        Assert.Contains("duckingTrigger: triggerDialog.SelectedTrigger", code);
        // VM は解析→ローカル写像→ SingleClipDucking で Media へ渡す。
        Assert.Contains("MapTriggerSegmentsToClipLocal", vm);
        Assert.Contains("new SingleClipDucking(", vm);
        Assert.Contains("DuckingTriggerCandidates", vm);
        // Media は合成包絡（BuildEnvelope）で受ける。
        Assert.Contains("SingleClipDucking? ducking = null", media);
        Assert.Contains("BuildEnvelope(audioFadeInSeconds, audioFadeOutSeconds, ducking, outputDuration)", media);
        // ダイアログ実体（トリガー候補コンボ＋「ダッキングなし」）。
        var dialogXaml = File.ReadAllText(Path.Combine(root, "src/Editor.App/SingleClipExportDialog.xaml"));
        var dialogCode = File.ReadAllText(Path.Combine(root, "src/Editor.App/SingleClipExportDialog.xaml.cs"));
        Assert.Contains("TriggerCombo", dialogXaml);
        Assert.Contains("ダッキングなし", dialogCode);
        Assert.Contains("SelectedTrigger", dialogCode);
    }

    private static string FindRepoRoot()
    {
        // MenuWiringAuditTests と同じ起点候補（リフレクションランナー経由でも届く）。
        static bool IsRepoRoot(string path)
            => File.Exists(Path.Combine(path, "src", "Editor.App", "MainWindow.xaml"));
        var starts = new[]
        {
            Path.GetDirectoryName(typeof(SingleClipDuckingTests).Assembly.Location),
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
        throw new InvalidOperationException("リポジトリルートが見つかりません。");
    }

    // ---- 実経路（実 ffmpeg） ----

    private static async Task<bool> IsFfmpegAvailableAsync()
    {
        try
        {
            var result = await FfmpegProcess.RunAsync("ffmpeg", "-version");
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task MakeToneVideoAsync(string path, double seconds)
    {
        var args = $"-y -f lavfi -i color=c=blue:s=64x64:r=10:d={seconds} " +
                   $"-f lavfi -i sine=frequency=440:duration={seconds} " +
                   $"-c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"{path}\"";
        var result = await FfmpegProcess.RunAsync("ffmpeg", args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"テスト動画の生成に失敗しました: {result.StandardError}");
    }

    /// <summary>mp4 の音声を指定区間 [start, end) の RMS で測る（8000Hz モノラル展開）。</summary>
    private static async Task<double> MeasureRmsAsync(string mp4Path, string pcmPath, double start, double end)
    {
        var result = await FfmpegProcess.RunAsync("ffmpeg",
            $"-y -v error -i \"{mp4Path}\" -vn -ac 1 -ar 8000 -f f32le \"{pcmPath}\"");
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"PCM 展開に失敗しました: {result.StandardError}");
        var bytes = await File.ReadAllBytesAsync(pcmPath);
        var samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
        var from = Math.Clamp((int)(8000 * start), 0, samples.Length);
        var to = Math.Clamp((int)(8000 * end), from, samples.Length);
        double sum = 0;
        for (var i = from; i < to; i++)
            sum += (double)samples[i] * samples[i];
        return to - from == 0 ? 0 : Math.Sqrt(sum / (to - from));
    }

    [Fact]
    public async Task ExportSingleClip_WithDucking_DucksOnlyInsideTriggerWindow()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var source = temp.File("src.mp4");
        await MakeToneVideoAsync(source, 4.0);
        var service = new ExportService(new FfmpegSettings());

        var plain = temp.File("plain.mp4");
        await service.ExportSingleClipAsync(source, 0, 4.0, plain, new ExportSettings());
        var plainIn = await MeasureRmsAsync(plain, temp.File("plain.pcm"), 1.3, 1.7);
        Assert.True(plainIn > 0.05, $"対照の音量が小さすぎます: {plainIn}");

        // トリガー区間（ローカル 1〜2 秒）だけ 12dB 下がるはず。
        var ducked = temp.File("ducked.mp4");
        await service.ExportSingleClipAsync(source, 0, 4.0, ducked, new ExportSettings(),
            ducking: new SingleClipDucking(12, 0.05, 0.05, new[] { new AudioSegment(1.0, 2.0) }));

        var before = await MeasureRmsAsync(ducked, temp.File("b.pcm"), 0.3, 0.7);
        var inside = await MeasureRmsAsync(ducked, temp.File("i.pcm"), 1.3, 1.7);
        var after = await MeasureRmsAsync(ducked, temp.File("a.pcm"), 2.5, 2.9);
        Assert.True(before > 0.8 * plainIn, $"区間前が下がっています: before={before}, plain={plainIn}");
        Assert.True(inside < 0.4 * plainIn, $"区間内が下がっていません: inside={inside}, plain={plainIn}");
        Assert.True(inside > 0.1 * plainIn, $"区間内が下がりすぎです（無音化？）: inside={inside}, plain={plainIn}");
        Assert.True(after > 0.8 * plainIn, $"区間後が戻っていません: after={after}, plain={plainIn}");
    }

    [Fact]
    public async Task ExportSingleClip_SilentTrigger_DoesNotDuck()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var source = temp.File("src.mp4");
        await MakeToneVideoAsync(source, 4.0);
        var service = new ExportService(new FfmpegSettings());

        var plain = temp.File("plain.mp4");
        await service.ExportSingleClipAsync(source, 0, 4.0, plain, new ExportSettings());
        var plainIn = await MeasureRmsAsync(plain, temp.File("plain.pcm"), 1.3, 1.7);

        // 無音トリガー＝区間なしの指定は、従来の書き出しと変わらない。
        var silent = temp.File("silent.mp4");
        await service.ExportSingleClipAsync(source, 0, 4.0, silent, new ExportSettings(),
            ducking: new SingleClipDucking(12, 0.05, 0.05, Array.Empty<AudioSegment>()));
        var silentIn = await MeasureRmsAsync(silent, temp.File("silent.pcm"), 1.3, 1.7);
        Assert.True(silentIn > 0.9 * plainIn,
            $"無音トリガーで下がっています: silent={silentIn}, plain={plainIn}");
    }

    [Fact]
    public async Task ExportSingleClip_DuckingWithMute_ExportsSilence()
    {
        if (!await IsFfmpegAvailableAsync())
            return;

        using var temp = new TempDirectory();
        var source = temp.File("src.mp4");
        await MakeToneVideoAsync(source, 2.0);
        var service = new ExportService(new FfmpegSettings());

        // ミュートがダッキングより優先する：音声ストリーム自体が無いことを
        // 確認する（音声が無い mp4 は PCM 展開が失敗するか無音になる）。
        var muted = temp.File("muted.mp4");
        await service.ExportSingleClipAsync(source, 0, 2.0, muted, new ExportSettings(),
            muted: true,
            ducking: new SingleClipDucking(12, 0.05, 0.05, new[] { new AudioSegment(0.0, 2.0) }));
        double rms;
        try
        {
            rms = await MeasureRmsAsync(muted, temp.File("muted.pcm"), 0.0, 2.0);
        }
        catch (InvalidOperationException)
        {
            rms = 0; // 音声ストリームが無いため展開できない＝無音。
        }
        Assert.True(rms < 0.001, $"ミュートなのに音が残っています: rms={rms}");
    }
}
