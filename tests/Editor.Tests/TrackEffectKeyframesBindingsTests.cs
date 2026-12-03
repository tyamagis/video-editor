// トラックエフェクトのキーフレーム＋音連動バインドのテスト。
// 担保：評価順序はクリップ側と同一（キーフレーム → バインド合成（バインドごとの
// Combine を一覧順）→ 種類の範囲へ丸める）、キーフレーム位置はタイムライン絶対
// フレーム、キーフレームもバインドも無ければ従来とピクセル一致、保存往復。
// 音声は IAudioBandEnergyProvider のスタブで差し替え、実ファイルには依存しない。

using Editor.Core;
using Editor.Render;
using SkiaSharp;
using Xunit;

namespace Editor.Tests;

/// <summary>トラックエフェクトのキーフレーム／音連動バインド（Track.KeyframeTracks / Track.AudioBindings と TimelineEvaluator.EvaluateTrackEffects）のテスト。</summary>
public sealed class TrackEffectKeyframesBindingsTests
{
    private const int Width = 160;
    private const int Height = 90;
    private const int Fps = 30;

    /// <summary>固定の帯域エネルギーを返し、呼び出し引数を記録するテスト用スタブ。</summary>
    private sealed class FixedEnergyProvider : IAudioBandEnergyProvider
    {
        private readonly double _energy;

        public List<(string ClipId, double TimeSeconds, double LowHz, double HighHz)> Calls { get; } = new();

        public FixedEnergyProvider(double energy) => _energy = energy;

        public void Precompute(string clipId, string sourcePath, double frameRate)
        {
            // テストでは事前解析は不要。
        }

        public double GetBandEnergy(string clipId, double timeSeconds, double lowHz, double highHz)
        {
            Calls.Add((clipId, timeSeconds, lowHz, highHz));
            return _energy;
        }
    }

    private sealed class NullFrameSource : IVideoFrameSource
    {
        public Task<byte[]?> GetFramePngAsync(string sourcePath, double timeSeconds, int maxWidth,
            CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    private static string Param(EffectKind kind, string field) => ClipEffect.KeyframeParameterName(kind, field);

    private static Track TrackWith(params ClipEffect[] effects)
    {
        var track = new Track { Kind = TrackKind.Video };
        track.Effects.AddRange(effects);
        return track;
    }

    private static void AddKeyframes(Track track, string parameter, params Keyframe[] keyframes)
    {
        var keyframeTrack = track.EnsureKeyframeTrack(parameter);
        foreach (var keyframe in keyframes)
            keyframeTrack.AddKeyframe(keyframe);
    }

    private static IReadOnlyList<ClipEffect> Evaluate(
        Track track, double frame, EditorProject? project = null, IAudioBandEnergyProvider? audio = null)
        => TimelineEvaluator.EvaluateTrackEffects(track, frame, project, audio, Fps);

    /// <summary>バインドの音源クリップと、対象トラックを持つプロジェクトを作る。</summary>
    private static (EditorProject Project, Track Target) BindingSetup(
        Track target, Action<Clip>? configureSource = null)
    {
        var project = new EditorProject { FrameRate = Fps };
        var source = new Clip
        {
            Id = "src",
            Kind = ClipKind.Audio,
            SourcePath = "C:\\music.mp3",
            StartFrame = 0,
            DurationFrames = 300
        };
        configureSource?.Invoke(source);
        var audioTrack = new Track { Kind = TrackKind.Audio, Clips = { source } };
        project.Tracks.Add(audioTrack);
        project.Tracks.Add(target);
        return (project, target);
    }

    private static AudioBinding Binding(
        string parameter, AudioBindCombine combine = AudioBindCombine.Add,
        double min = 0.0, double max = 1.0, string sourceId = "src", bool enabled = true)
        => new()
        {
            ParameterName = parameter,
            SourceClipId = sourceId,
            LowHz = 20,
            HighHz = 80,
            MinValue = min,
            MaxValue = max,
            Combine = combine,
            Enabled = enabled
        };

    // ---- キーフレームもバインドも無い場合（従来一致の担保） ----

    [Fact]
    public void NoKeyframesNoBindings_ReturnsTheSameListInstance()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        var result = Evaluate(track, 42);
        Assert.Same(track.Effects, result);
        Assert.Same(track.Effects[0], result[0]);
    }

    [Fact]
    public void EmptyKeyframeTrackAndNoBindings_ValuesStayFixedAndInstancesAreReused()
    {
        // 列はあるがキーフレームが1つも無い → 固定値のまま、元のインスタンスが返る。
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 };
        var track = TrackWith(effect);
        track.EnsureKeyframeTrack(Param(EffectKind.Monochrome, "Amount"));
        var result = Evaluate(track, 42);
        Assert.Same(effect, Assert.Single(result));
        Assert.Equal(0.5, result[0].Amount);
    }

    // ---- キーフレーム評価：区間の前後・ちょうど・補間 ----

    [Fact]
    public void Keyframes_BeforeFirst_ReturnsFirstValue_NotTheFixedValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.3 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(60, 0.0), new Keyframe(120, 1.0));
        Assert.Equal(0.0, Evaluate(track, 0)[0].Amount);
        Assert.Equal(0.0, Evaluate(track, 59)[0].Amount);
        Assert.Equal(0.0, Evaluate(track, -30)[0].Amount); // プロジェクト先頭より前でも最初の値。
    }

    [Fact]
    public void Keyframes_AfterLast_ReturnsLastValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.3 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(60, 0.0), new Keyframe(120, 1.0));
        Assert.Equal(1.0, Evaluate(track, 121)[0].Amount);
        Assert.Equal(1.0, Evaluate(track, 1_000_000)[0].Amount);
    }

    [Fact]
    public void Keyframes_ExactlyOnKeyframe_ReturnsThatValueExactly()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.3 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(60, 0.25), new Keyframe(120, 0.75));
        Assert.Equal(0.25, Evaluate(track, 60)[0].Amount);
        Assert.Equal(0.75, Evaluate(track, 120)[0].Amount);
    }

    [Fact]
    public void Keyframes_LinearInterpolation_IsExactAtBinaryFractions()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0), new Keyframe(100, 1.0));
        Assert.Equal(0.5, Evaluate(track, 50)[0].Amount);
        Assert.Equal(0.25, Evaluate(track, 25)[0].Amount);
        Assert.Equal(0.75, Evaluate(track, 75)[0].Amount);
        Assert.Equal(0.125, Evaluate(track, 12.5)[0].Amount); // 非整数フレーム（書き出しサンプリング）でも線形。
    }

    [Fact]
    public void Keyframes_Hold_KeepsValueUntilTheNextKeyframeFrame()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.25, Interpolation.Hold), new Keyframe(100, 0.75));
        Assert.Equal(0.25, Evaluate(track, 99)[0].Amount);
        Assert.Equal(0.25, Evaluate(track, 99.999)[0].Amount);
        Assert.Equal(0.75, Evaluate(track, 100)[0].Amount);
    }

    [Fact]
    public void Keyframes_EaseInOut_MatchesSmoothstepExactly()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0, Interpolation.EaseInOut), new Keyframe(100, 1.0));
        Assert.Equal(0.5, Evaluate(track, 50)[0].Amount);       // smoothstep(0.5) = 0.5
        Assert.Equal(0.15625, Evaluate(track, 25)[0].Amount);   // smoothstep(0.25) = 0.15625
        Assert.Equal(0.84375, Evaluate(track, 75)[0].Amount);   // smoothstep(0.75) = 0.84375
    }

    [Fact]
    public void Keyframes_DuplicateFrames_FirstWinsAtTheFrame_LastStartsTheFollowingSegment()
    {
        // 同一フレームに2つある場合の意味論を固定する（KeyframeTrack の既存仕様）：
        // そのフレームちょうどでは最初のキーフレームの値、以後の補間は最後の
        // キーフレームから始まる。
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(10, 0.0), new Keyframe(10, 0.5), new Keyframe(20, 1.0));
        Assert.Equal(0.0, Evaluate(track, 10)[0].Amount);
        Assert.Equal(0.75, Evaluate(track, 15)[0].Amount); // (10, 0.5) → (20, 1.0) の中点。
        Assert.Equal(1.0, Evaluate(track, 20)[0].Amount);
    }

    [Fact]
    public void Keyframes_AreAbsoluteTimelineFrames_NotClipRelative()
    {
        // トラックには開始位置が無い：キーフレームはプロジェクトの絶対フレームで効く。
        // クリップが 100 フレーム目から始まっても、キーフレーム 0 の値は
        // プロジェクト先頭で評価される（クリップ相対ならずれる）。
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        track.Clips.Add(new Clip
        {
            Kind = ClipKind.SolidColor,
            FillColorHex = "#FFFF0000",
            StartFrame = 100,
            DurationFrames = 300
        });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0), new Keyframe(200, 1.0));
        Assert.Equal(0.5, Evaluate(track, 100)[0].Amount);
        Assert.Equal(1.0, Evaluate(track, 200)[0].Amount);
    }

    [Fact]
    public void Keyframes_RadiusAndMidtones_AreEvaluated()
    {
        var tone = new ClipEffect { Kind = EffectKind.ToneCurve, Amount = 0, Radius = 0, Midtones = 0 };
        var glow = new ClipEffect { Kind = EffectKind.Glow, Amount = 0.5, Radius = 16 };
        var track = TrackWith(tone, glow);
        AddKeyframes(track, Param(EffectKind.ToneCurve, "Radius"),
            new Keyframe(0, -1.0), new Keyframe(100, 1.0));
        AddKeyframes(track, Param(EffectKind.ToneCurve, "Midtones"),
            new Keyframe(0, 0.5));
        AddKeyframes(track, Param(EffectKind.Glow, "Radius"),
            new Keyframe(0, 10.0), new Keyframe(100, 50.0));
        var result = Evaluate(track, 50);
        Assert.Equal(0.0, result[0].Radius);
        Assert.Equal(0.5, result[0].Midtones);
        Assert.Equal(30.0, result[1].Radius);
        Assert.Equal(0.5, result[1].Amount); // 触っていないパラメータは固定値。
    }

    [Fact]
    public void Keyframes_Midtones_AreIgnoredForKindsWithoutThirdParameter()
    {
        // Blur は第3パラメータを使わない：Midtones のキーフレーム列があっても
        // 評価には出ない（クリップ側と同じ規則）。
        var effect = new ClipEffect { Kind = EffectKind.Blur, Amount = 8, Midtones = 0.25 };
        var track = TrackWith(effect);
        AddKeyframes(track, Param(EffectKind.Blur, "Midtones"), new Keyframe(0, 0.9));
        var result = Evaluate(track, 0);
        Assert.Same(effect, Assert.Single(result));
        Assert.Equal(0.25, result[0].Midtones);
    }

    [Fact]
    public void Keyframes_ForAnEffectNotOnTheTrack_DoNotCreateEffects()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 };
        var track = TrackWith(effect);
        AddKeyframes(track, Param(EffectKind.Glow, "Amount"), new Keyframe(0, 1.0));
        var result = Evaluate(track, 0);
        Assert.Same(effect, Assert.Single(result));
    }

    [Fact]
    public void Keyframes_ValuesBeyondTheKindRange_AreClamped()
    {
        var track = TrackWith(
            new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0 },
            new ClipEffect { Kind = EffectKind.Blur, Amount = 0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, 5.0));
        AddKeyframes(track, Param(EffectKind.Blur, "Amount"), new Keyframe(0, 500.0));
        var result = Evaluate(track, 0);
        Assert.Equal(1.0, result[0].Amount);   // Monochrome は 0〜1。
        Assert.Equal(100.0, result[1].Amount); // Blur は 0〜100。
    }

    [Fact]
    public void Keyframes_NegativeValues_AreClampedToTheKindMinimum()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, -3.0));
        Assert.Equal(0.0, Evaluate(track, 0)[0].Amount);
    }

    [Fact]
    public void Keyframes_EvaluationDoesNotMutateTheFixedValues()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.125 };
        var track = TrackWith(effect);
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0), new Keyframe(100, 1.0));
        Assert.Equal(0.5, Evaluate(track, 50)[0].Amount);
        Assert.Equal(0.125, effect.Amount); // 元の固定値は評価で書き換わらない。
        Assert.NotSame(effect, Evaluate(track, 50)[0]);
    }

    [Fact]
    public void Keyframes_Removed_EvaluationFallsBackStepByStep()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.125 };
        var track = TrackWith(effect);
        var keyframeTrack = track.EnsureKeyframeTrack(Param(EffectKind.Monochrome, "Amount"));
        var first = new Keyframe(0, 0.0);
        var second = new Keyframe(100, 1.0);
        keyframeTrack.AddKeyframe(first);
        keyframeTrack.AddKeyframe(second);
        Assert.Equal(0.5, Evaluate(track, 50)[0].Amount);

        // 2つ目を消すと、残り1つの値が全体に効く。
        keyframeTrack.RemoveKeyframe(second);
        Assert.Equal(0.0, Evaluate(track, 50)[0].Amount);

        // 全部消すと固定値に戻る（列が空でも壊れない）。
        keyframeTrack.RemoveKeyframe(first);
        Assert.Equal(0.125, Evaluate(track, 50)[0].Amount);
        Assert.Same(effect, Evaluate(track, 50)[0]);

        // 列そのものを消せば、従来の「固定値リストそのまま」の経路に戻る。
        track.KeyframeTracks.Clear();
        Assert.Same(track.Effects, Evaluate(track, 50));
    }

    // ---- バインド：合成規則（キーフレーム → バインド、Combine はバインドごと・一覧順） ----

    [Fact]
    public void Binding_Add_SilenceKeepsTheKeyframeValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.25), new Keyframe(100, 0.25));
        track.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount")));
        var (project, _) = BindingSetup(track);
        var result = Evaluate(track, 50, project, new FixedEnergyProvider(0.0));
        Assert.Equal(0.25, result[0].Amount); // 無音では変化分 0 ＝ キーフレーム値のまま。
    }

    [Fact]
    public void Binding_Add_FullEnergyAddsTheFullDeltaOntoTheKeyframeValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Glow, Amount = 0.0, Radius = 16 });
        AddKeyframes(track, Param(EffectKind.Glow, "Amount"),
            new Keyframe(0, 0.25), new Keyframe(100, 0.25));
        track.AudioBindings.Add(Binding(Param(EffectKind.Glow, "Amount"), min: 0.0, max: 1.0));
        var (project, _) = BindingSetup(track);
        // エネルギー 0.5 → 写像 0.5 → 変化分 +0.5 → 0.25 + 0.5 = 0.75。
        var result = Evaluate(track, 50, project, new FixedEnergyProvider(0.5));
        Assert.Equal(0.75, result[0].Amount);
    }

    [Fact]
    public void Binding_Override_ReplacesTheKeyframeValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, 0.9));
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, min: 0.2, max: 0.6));
        var (project, _) = BindingSetup(track);
        // エネルギー 0.5 → 写像 0.4 → キーフレーム値 0.9 は置き換えられる。
        Assert.Equal(0.4, Evaluate(track, 0, project, new FixedEnergyProvider(0.5))[0].Amount, 9);
    }

    [Fact]
    public void Binding_Multiply_MultipliesTheKeyframeValue()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, 0.5));
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Multiply, min: 0.0, max: 2.0));
        var (project, _) = BindingSetup(track);
        // エネルギー 0.25 → 写像 0.5 → 0.5 × 0.5 = 0.25。
        Assert.Equal(0.25, Evaluate(track, 0, project, new FixedEnergyProvider(0.25))[0].Amount);
    }

    [Fact]
    public void Binding_MultipleBindings_ApplyInListOrder()
    {
        // Add（+1.0）と Override（0.3 固定）の順序で結果が変わることを固定する。
        var addFirst = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        addFirst.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Add, 0.0, 1.0));
        addFirst.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.3, 0.3));
        var (projectA, _) = BindingSetup(addFirst);
        // 0 → +1.0 → 上書き 0.3。
        Assert.Equal(0.3, Evaluate(addFirst, 0, projectA, new FixedEnergyProvider(1.0))[0].Amount, 9);

        var overrideFirst = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        overrideFirst.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.3, 0.3));
        overrideFirst.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Add, 0.0, 1.0));
        var (projectB, _) = BindingSetup(overrideFirst);
        // 0 → 上書き 0.3 → +1.0 ＝ 1.3 → 種類の範囲で 1.0 に丸める。
        Assert.Equal(1.0, Evaluate(overrideFirst, 0, projectB, new FixedEnergyProvider(1.0))[0].Amount);
    }

    [Fact]
    public void Binding_Disabled_IsIgnored()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 };
        var track = TrackWith(effect);
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0, enabled: false));
        var (project, _) = BindingSetup(track);
        Assert.Same(effect, Evaluate(track, 0, project, new FixedEnergyProvider(1.0))[0]);
    }

    [Fact]
    public void Binding_UnknownOrEmptySource_IsIgnored()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 };
        var track = TrackWith(effect);
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0, sourceId: "missing"));
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0, sourceId: ""));
        var (project, _) = BindingSetup(track);
        Assert.Same(effect, Evaluate(track, 0, project, new FixedEnergyProvider(1.0))[0]);
    }

    [Fact]
    public void Binding_SourceOutsideTheFrame_IsIgnored_EndFrameIsInclusive()
    {
        // 音源は [100, 160] にある。区間外ではバインドは効かない。
        // 終端フレームちょうどはクリップ側と同じく「流れていない」とみなさない
        // （ApplyBindings の共有規則：> EndFrame のときだけ無視）。
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0));
        var (project, _) = BindingSetup(track, source =>
        {
            source.StartFrame = 100;
            source.DurationFrames = 60;
        });
        var provider = new FixedEnergyProvider(1.0);
        Assert.Equal(0.0, Evaluate(track, 99, project, provider)[0].Amount);
        Assert.Equal(0.0, Evaluate(track, 161, project, provider)[0].Amount);
        Assert.Equal(1.0, Evaluate(track, 160, project, provider)[0].Amount);
        // 終端では素材の末尾時刻（60 フレーム ÷ 30fps ＝ 2.0 秒）で引かれる。
        var lastCall = provider.Calls[^1];
        Assert.Equal("src", lastCall.ClipId);
        Assert.Equal(2.0, lastCall.TimeSeconds, 9);
    }

    [Fact]
    public void Binding_SourceTime_RespectsSpeedAndInPoint()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0));
        var (project, _) = BindingSetup(track, source =>
        {
            source.StartFrame = 100;
            source.InPointFrames = 30;
            source.DurationFrames = 300;
            source.Speed = 2.0;
        });
        var provider = new FixedEnergyProvider(1.0);
        Evaluate(track, 150, project, provider);
        // 経過 50 フレーム × 速度 2 ＋ イン点 30 フレーム ＝ 130 フレーム ÷ 30fps。
        Assert.Equal(130.0 / 30.0, provider.Calls[^1].TimeSeconds, 9);
    }

    [Fact]
    public void Binding_SourceTime_RespectsReverse()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0));
        var (project, _) = BindingSetup(track, source =>
        {
            source.StartFrame = 0;
            source.DurationFrames = 300;
            source.IsReversed = true;
        });
        var provider = new FixedEnergyProvider(1.0);
        Evaluate(track, 30, project, provider);
        // 逆再生：先頭では素材の末尾、30 フレーム進むと (300-30) フレーム目 ＝ 9.0 秒。
        Assert.Equal(9.0, provider.Calls[^1].TimeSeconds, 9);
    }

    [Fact]
    public void Binding_WithoutAudioProviderOrProject_IsIgnored_ButKeyframesStillApply()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0), new Keyframe(100, 1.0));
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0));
        var (project, _) = BindingSetup(track);
        Assert.Equal(0.5, Evaluate(track, 50, project, audio: null)[0].Amount);
        Assert.Equal(0.5, Evaluate(track, 50, project: null, new FixedEnergyProvider(1.0))[0].Amount);
    }

    [Fact]
    public void Binding_ForAnEffectNotOnTheTrack_IsIgnored()
    {
        var effect = new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 };
        var track = TrackWith(effect);
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Glow, "Amount"), AudioBindCombine.Override, 0.0, 1.0));
        var (project, _) = BindingSetup(track);
        Assert.Same(effect, Evaluate(track, 0, project, new FixedEnergyProvider(1.0))[0]);
    }

    [Fact]
    public void Binding_RadiusParameter_IsDriven()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Glow, Amount = 0.5, Radius = 16 });
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Glow, "Radius"), AudioBindCombine.Add, min: 16.0, max: 100.0));
        var (project, _) = BindingSetup(track);
        // エネルギー 0.5 → 写像 58 → 変化分 +42 → 16 + 42 = 58。
        var result = Evaluate(track, 0, project, new FixedEnergyProvider(0.5));
        Assert.Equal(58.0, result[0].Radius);
        Assert.Equal(0.5, result[0].Amount);
    }

    // ---- 保存往復 ----

    private static EditorProject ProjectWith(Track track)
    {
        var project = new EditorProject { Width = Width, Height = Height, FrameRate = Fps };
        project.Tracks.Add(track);
        return project;
    }

    [Fact]
    public void Serialize_RoundTrip_PreservesTrackKeyframesAndBindings()
    {
        var track = TrackWith(
            new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 },
            new ClipEffect { Kind = EffectKind.ToneCurve, Amount = 0, Radius = 0, Midtones = 0 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0, Interpolation.Linear),
            new Keyframe(90, 1.0, Interpolation.EaseInOut),
            new Keyframe(180, 0.25, Interpolation.Hold));
        AddKeyframes(track, Param(EffectKind.ToneCurve, "Midtones"), new Keyframe(45, -0.5));
        track.AudioBindings.Add(new AudioBinding
        {
            ParameterName = Param(EffectKind.Monochrome, "Amount"),
            SourceClipId = "src",
            LowHz = 40,
            HighHz = 120,
            MinValue = 0.1,
            MaxValue = 0.9,
            Gain = 2.5,
            Threshold = 0.2,
            Invert = true,
            Combine = AudioBindCombine.Multiply,
            Enabled = false
        });

        var json = ProjectStore.Serialize(ProjectWith(track));
        Assert.Contains("\"KeyframeTracks\"", json);
        Assert.Contains("\"AudioBindings\"", json);
        Assert.Contains("\"Version\": 2", json); // 版は上げない（v2 の枠内の追加項目）。

        var restored = ProjectStore.Deserialize(json);
        var restoredTrack = Assert.Single(restored.Tracks);
        Assert.Equal(2, restoredTrack.KeyframeTracks.Count);
        var amountTrack = restoredTrack.KeyframeTracks[0];
        Assert.Equal(Param(EffectKind.Monochrome, "Amount"), amountTrack.ParameterName);
        Assert.Equal(3, amountTrack.Keyframes.Count);
        Assert.Equal(90, amountTrack.Keyframes[1].TimeFrames);
        Assert.Equal(1.0, amountTrack.Keyframes[1].Value);
        Assert.Equal(Interpolation.EaseInOut, amountTrack.Keyframes[1].Interpolation);
        Assert.Equal(Interpolation.Hold, amountTrack.Keyframes[2].Interpolation);
        var midtonesTrack = restoredTrack.KeyframeTracks[1];
        Assert.Equal(-0.5, Assert.Single(midtonesTrack.Keyframes).Value);

        var binding = Assert.Single(restoredTrack.AudioBindings);
        Assert.Equal("src", binding.SourceClipId);
        Assert.Equal(40, binding.LowHz);
        Assert.Equal(120, binding.HighHz);
        Assert.Equal(0.1, binding.MinValue);
        Assert.Equal(0.9, binding.MaxValue);
        Assert.Equal(2.5, binding.Gain);
        Assert.Equal(0.2, binding.Threshold);
        Assert.True(binding.Invert);
        Assert.Equal(AudioBindCombine.Multiply, binding.Combine);
        Assert.False(binding.Enabled);

        // 往復を繰り返しても値が動かない（移行・正規化が冪等）。
        var twice = ProjectStore.Deserialize(ProjectStore.Serialize(restored));
        var twiceTrack = Assert.Single(twice.Tracks);
        Assert.Equal(
            restoredTrack.KeyframeTracks[0].Keyframes.Select(k => (k.TimeFrames, k.Value)),
            twiceTrack.KeyframeTracks[0].Keyframes.Select(k => (k.TimeFrames, k.Value)));
    }

    [Fact]
    public void Deserialize_OldProjectWithoutTrackKeyframesOrBindings_LoadsEmpty()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, 1.0));
        track.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount")));
        var json = ProjectStore.Serialize(ProjectWith(track));
        var root = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        root["Tracks"]![0]!.AsObject().Remove("KeyframeTracks");
        root["Tracks"]![0]!.AsObject().Remove("AudioBindings");
        var restored = ProjectStore.Deserialize(root.ToJsonString());
        var restoredTrack = Assert.Single(restored.Tracks);
        Assert.Empty(restoredTrack.KeyframeTracks);
        Assert.Empty(restoredTrack.AudioBindings);
        Assert.Equal(0.5, restoredTrack.Effects[0].Amount); // 固定値はそのまま開ける。
    }

    [Fact]
    public void TrackClone_CopiesKeyframesAndBindingsIndependently()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"), new Keyframe(10, 0.75));
        track.AudioBindings.Add(Binding(Param(EffectKind.Monochrome, "Amount")));
        var clone = track.Clone();
        Assert.Equal(0.75, clone.KeyframeTracks[0].Keyframes[0].Value);
        clone.KeyframeTracks[0].Keyframes[0].Value = 0.1;
        clone.AudioBindings[0].MaxValue = 99;
        Assert.Equal(0.75, track.KeyframeTracks[0].Keyframes[0].Value); // 元に影響しない。
        Assert.Equal(1.0, track.AudioBindings[0].MaxValue);
    }

    // ---- 描画（ピクセル） ----

    private static Clip Solid(string hex, long start = 0, long duration = 300)
        => new()
        {
            Kind = ClipKind.SolidColor,
            FillColorHex = hex,
            StartFrame = start,
            DurationFrames = duration
        };

    private static async Task<SKBitmap> RenderAsync(
        EditorProject project, double frame, IAudioBandEnergyProvider? audio = null)
        => await new TimelineFrameRenderer(new NullFrameSource(), bandProvider: audio)
            .RenderFrameAsync(project, frame, Width, Height);

    private static void AssertPixelNear(SKBitmap bitmap, int x, int y, int r, int g, int b, int tolerance = 2)
    {
        var p = bitmap.GetPixel(x, y);
        Assert.True(
            Math.Abs(p.Red - r) <= tolerance && Math.Abs(p.Green - g) <= tolerance && Math.Abs(p.Blue - b) <= tolerance,
            $"pixel ({x},{y}) = ({p.Red},{p.Green},{p.Blue}), expected near ({r},{g},{b})");
    }

    private static void AssertBitmapsIdentical(SKBitmap a, SKBitmap b)
    {
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
    }

    [Fact]
    public async Task Render_KeyframedTrackEffect_ChangesOverTime()
    {
        // 赤い単色に、モノクロ量 0（フレーム0）→ 1（フレーム60）のキーフレーム。
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0 });
        track.Clips.Add(Solid("#FFFF0000"));
        AddKeyframes(track, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.0), new Keyframe(60, 1.0));
        var project = ProjectWith(track);

        using var atStart = await RenderAsync(project, 0);
        AssertPixelNear(atStart, 80, 45, 255, 0, 0, 0);

        using var atEnd = await RenderAsync(project, 60);
        AssertPixelNear(atEnd, 80, 45, 54, 54, 54, 3); // 輝度 0.213*255 ≈ 54。

        using var atMid = await RenderAsync(project, 30);
        // t=0.5：R = 0.5*255 + 0.5*54.3 ≈ 155、G/B = 0.5*54.3 ≈ 27。
        AssertPixelNear(atMid, 80, 45, 155, 27, 27, 3);
    }

    [Fact]
    public async Task Render_KeyframesEvaluatingToTheFixedValue_ArePixelIdentical()
    {
        // キーフレームがあっても、評価値が固定値と等しければ従来描画と完全一致。
        var plain = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        plain.Clips.Add(Solid("#FFC82828"));
        var keyframed = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        keyframed.Clips.Add(Solid("#FFC82828"));
        AddKeyframes(keyframed, Param(EffectKind.Monochrome, "Amount"),
            new Keyframe(0, 0.5), new Keyframe(100, 0.5), new Keyframe(200, 0.5));

        foreach (var frame in new[] { 0.0, 50.0, 100.0, 150.0 })
        {
            using var a = await RenderAsync(ProjectWith(plain), frame);
            using var b = await RenderAsync(ProjectWith(keyframed), frame);
            AssertBitmapsIdentical(a, b);
        }
    }

    [Fact]
    public async Task Render_BindingsWithoutAProvider_ArePixelIdentical()
    {
        // バインドがあっても、帯域プロバイダが無ければ（書き出し側で未解析の場合も
        // 同じ経路）従来描画と完全一致する。
        var plain = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        plain.Clips.Add(Solid("#FFC82828"));
        var bound = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0.5 });
        bound.Clips.Add(Solid("#FFC82828"));
        bound.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Override, 0.0, 1.0));

        using var a = await RenderAsync(ProjectWith(plain), 15);
        using var b = await RenderAsync(ProjectWith(bound), 15);
        AssertBitmapsIdentical(a, b);
    }

    [Fact]
    public async Task Render_BindingDrivesTheTrackEffect()
    {
        var track = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0 });
        track.Clips.Add(Solid("#FFFF0000"));
        track.AudioBindings.Add(Binding(
            Param(EffectKind.Monochrome, "Amount"), AudioBindCombine.Add, 0.0, 1.0));
        var project = ProjectWith(track);
        var source = new Clip
        {
            Id = "src",
            Kind = ClipKind.Audio,
            SourcePath = "C:\\music.mp3",
            StartFrame = 0,
            DurationFrames = 300
        };
        project.Tracks.Add(new Track { Kind = TrackKind.Audio, Clips = { source } });

        using var silent = await RenderAsync(project, 15, new FixedEnergyProvider(0.0));
        AssertPixelNear(silent, 80, 45, 255, 0, 0, 0); // 無音では変化分 0。

        using var loud = await RenderAsync(project, 15, new FixedEnergyProvider(1.0));
        AssertPixelNear(loud, 80, 45, 54, 54, 54, 3); // フルエネルギーで完全モノクロ。
    }

    [Fact]
    public async Task Render_KeyframedTrackEffect_DoesNotLeakIntoOtherTracks()
    {
        var lower = TrackWith();
        lower.Clips.Add(Solid("#FFFF0000"));
        var upper = TrackWith(new ClipEffect { Kind = EffectKind.Monochrome, Amount = 0 });
        upper.Clips.Add(new Clip
        {
            Kind = ClipKind.SolidColor,
            FillColorHex = "#FF0000FF",
            StartFrame = 0,
            DurationFrames = 300,
            KeyframeTracks =
            {
                new KeyframeTrack
                {
                    ParameterName = "PositionX",
                    Keyframes = new List<Keyframe> { new(0, 80) }
                }
            }
        });
        AddKeyframes(upper, Param(EffectKind.Monochrome, "Amount"), new Keyframe(0, 1.0));
        var project = ProjectWith(lower);
        project.Tracks.Add(upper);
        using var frame = await RenderAsync(project, 15);
        AssertPixelNear(frame, 10, 45, 255, 0, 0, 0);   // 下トラックの赤はそのまま。
        AssertPixelNear(frame, 150, 45, 18, 18, 18, 3); // 上トラックの青だけモノクロ化。
    }
}
