// 評価エンジン（設計プラン 5章）。
// フレーム位置における各クリップの確定値を計算する。
// プレビュー描画と書き出しは同じ評価結果を使うため、
// ここが両者の表示一致の要になる。位置はフレームで扱い、
// 秒への変換はメディア境界（素材時刻の取得など）でのみ行う。

namespace Editor.Core;

/// <summary>あるフレーム位置におけるクリップ1つの確定状態。</summary>
public sealed class EvaluatedClipState
{
    public required Clip Clip { get; init; }

    /// <summary>評価したフレーム位置（書き出しサンプリングでは非整数にもなる）。</summary>
    public double Frame { get; init; }

    /// <summary>評価した時刻（秒）＝ Frame ÷ フレームレート。スライス・ワープなど時刻依存のエフェクトの乱数種に使う。</summary>
    public double TimeSeconds { get; init; }
    public double Opacity { get; init; } = 1.0;
    public double Scale { get; init; } = 1.0;
    public double RotationDegrees { get; init; }
    public double PositionX { get; init; }
    public double PositionY { get; init; }
    public double Brightness { get; init; }
    public double Contrast { get; init; } = 1.0;

    /// <summary>ブレンドモード（クリップの固定値）。</summary>
    public BlendMode BlendMode { get; init; } = BlendMode.Normal;

    /// <summary>クリップに付いているエフェクト（その位置で評価済みの値の一覧。キーフレームが無ければ固定値のまま）。</summary>
    public IReadOnlyList<ClipEffect> Effects { get; init; } = Array.Empty<ClipEffect>();

    /// <summary>可視化クリップの設定（その位置で評価済み。可視化クリップでなければ null）。</summary>
    public VisualizationSettings? Visualization { get; init; }

    /// <summary>テキストアニメーションの確定状態（テキストクリップのみ評価。テキスト以外は Identity）。</summary>
    public TextAnimationState TextAnimation { get; init; } = TextAnimationState.Identity;

    /// <summary>
    /// このクリップが属するトラック（段階D・D2）。EvaluateProject が設定する
    /// （EvaluateClip 単体では null）。描画側がトラック単位でグループ化し、
    /// トラックエフェクトを合成結果へ一括適用するために使う。
    /// </summary>
    public Track? Track { get; init; }
}

/// <summary>キーフレームと固定プロパティからフレーム位置の状態を計算する。</summary>
public static class TimelineEvaluator
{
    /// <summary>クリップ1つの、フレーム位置における状態を計算する。transitionOpacity はトランジションによる不透明度の倍率（1.0 が通常）。audio があれば周波数帯駆動バインドも適用する。frameRate は秒換算（テキストアニメーション・素材時刻）が必要な境界でのみ使う。</summary>
    public static EvaluatedClipState EvaluateClip(
        Clip clip, double timelineFrame, double transitionOpacity = 1.0,
        EditorProject? project = null, IAudioBandEnergyProvider? audio = null,
        int frameRate = FrameTime.FallbackFrameRate, Track? track = null)
    {
        var fps = FrameTime.EffectiveFrameRate(frameRate);
        var local = timelineFrame - clip.StartFrame;
        var opacity = EvaluateBoundParameter(project, clip, "Opacity", timelineFrame, 1.0, audio, frameRate) * transitionOpacity;
        return new EvaluatedClipState
        {
            Clip = clip,
            Frame = timelineFrame,
            TimeSeconds = timelineFrame / fps,
            Opacity = Math.Clamp(opacity, 0, 1.0),
            Scale = EvaluateBoundParameter(project, clip, "Scale", timelineFrame, 1.0, audio, frameRate),
            RotationDegrees = EvaluateBoundParameter(project, clip, "Rotation", timelineFrame, 0.0, audio, frameRate),
            PositionX = EvaluateBoundParameter(project, clip, "PositionX", timelineFrame, 0.0, audio, frameRate),
            PositionY = EvaluateBoundParameter(project, clip, "PositionY", timelineFrame, 0.0, audio, frameRate),
            Brightness = clip.Brightness,
            Contrast = clip.Contrast,
            BlendMode = clip.BlendMode,
            Effects = EvaluateEffects(clip, timelineFrame, project, audio, frameRate),
            Visualization = EvaluateVisualization(clip, local),
            // テキストクリップだけアニメーションを評価する。文字数は
            // StringInfo のテキスト要素数（LengthInTextElements）で数える。
            // レンダラー側も同じ数え方をするため、ここで数え方を統一する。
            // テキストアニメーション自体は秒ベースのパラメータなので、境界で秒へ換算する。
            TextAnimation = clip.Kind == ClipKind.Text
                ? TextAnimation.Evaluate(
                    clip.AnimationIn, clip.AnimationOut, local / fps, clip.DurationFrames / (double)fps,
                    new System.Globalization.StringInfo(clip.Text ?? string.Empty).LengthInTextElements)
                : TextAnimationState.Identity,
            Track = track
        };
    }

    /// <summary>
    /// トラックエフェクトのフレーム位置における確定値（段階D・D2＋キーフレーム／バインド対応）。
    /// キーフレームの位置はタイムラインの絶対フレーム（トラックには開始位置が無いため）。
    /// 評価順序はクリップ側と同一：キーフレームで基本値を求め、そのパラメータの有効な
    /// バインドがあれば帯域エネルギーで動かし（合成はバインドごとの Combine、
    /// 一覧の順に適用）、最後に種類の範囲へ丸める。
    /// キーフレーム列もバインドも無いトラックは固定値のリストそのものを返す
    /// （従来描画とピクセル単位で同一になることの担保）。値が変わったエフェクト
    /// だけコピーを作り、変わらないものは元のインスタンスを返す（クリップ側と同じ）。
    /// 適用順序はクリップエフェクト → トラックエフェクトで固定。
    /// </summary>
    public static IReadOnlyList<ClipEffect> EvaluateTrackEffects(
        Track track, double timelineFrame = 0, EditorProject? project = null,
        IAudioBandEnergyProvider? audio = null,
        int frameRate = FrameTime.FallbackFrameRate)
    {
        if (track.KeyframeTracks.Count == 0 && track.AudioBindings.Count == 0)
            return track.Effects;

        var result = new List<ClipEffect>(track.Effects.Count);
        foreach (var effect in track.Effects)
        {
            var amountParameter = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: true);
            var amount = track.EvaluateParameter(amountParameter, timelineFrame, effect.Amount);
            amount = ApplyBindings(project, track.AudioBindings, amountParameter, timelineFrame, amount, audio, frameRate);
            var radiusParameter = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: false);
            var radius = track.EvaluateParameter(radiusParameter, timelineFrame, effect.Radius);
            radius = ApplyBindings(project, track.AudioBindings, radiusParameter, timelineFrame, radius, audio, frameRate);
            var midtones = effect.Midtones;
            if (ClipEffect.UsesThird(effect.Kind))
            {
                var midtonesParameter = ClipEffect.KeyframeParameterName(effect.Kind, "Midtones");
                midtones = track.EvaluateParameter(midtonesParameter, timelineFrame, effect.Midtones);
                midtones = ApplyBindings(project, track.AudioBindings, midtonesParameter, timelineFrame, midtones, audio, frameRate);
            }
            if (Math.Abs(amount - effect.Amount) < 1e-9 && Math.Abs(radius - effect.Radius) < 1e-9
                && Math.Abs(midtones - effect.Midtones) < 1e-9)
            {
                result.Add(effect);
                continue;
            }

            var copy = effect.Clone();
            copy.Amount = ClipEffect.ClampAmount(effect.Kind, amount);
            copy.Radius = ClipEffect.ClampRadius(effect.Kind, radius);
            copy.Midtones = ClipEffect.ClampMidtones(effect.Kind, midtones);
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// 可視化設定のキーフレーム化できる項目（Gain / LineWidth / WindowSeconds / TrailSeconds）を
    /// クリップ相対フレームで評価する。キーフレームトラック "Visualization:{項目}" が無ければ
    /// 固定値のままなので、旧プロジェクトはそのまま動く。
    /// キーフレームがある場合だけコピーを作り、無いものは元のインスタンスを返す。
    /// </summary>
    private static VisualizationSettings? EvaluateVisualization(Clip clip, double localFrame)
    {
        var settings = clip.Visualization;
        if (settings is null)
            return null;

        var gain = clip.EvaluateParameter(
            VisualizationSettings.KeyframeParameterName("Gain"), localFrame, settings.Gain);
        var lineWidth = clip.EvaluateParameter(
            VisualizationSettings.KeyframeParameterName("LineWidth"), localFrame, settings.LineWidth);
        var windowSeconds = clip.EvaluateParameter(
            VisualizationSettings.KeyframeParameterName("WindowSeconds"), localFrame, settings.WindowSeconds);
        var trailSeconds = clip.EvaluateParameter(
            VisualizationSettings.KeyframeParameterName("TrailSeconds"), localFrame, settings.TrailSeconds);
        if (Math.Abs(gain - settings.Gain) < 1e-9
            && Math.Abs(lineWidth - settings.LineWidth) < 1e-9
            && Math.Abs(windowSeconds - settings.WindowSeconds) < 1e-9
            && Math.Abs(trailSeconds - settings.TrailSeconds) < 1e-9)
        {
            return settings;
        }

        var copy = settings.Clone();
        copy.Gain = VisualizationSettings.ClampGain(gain);
        copy.LineWidth = VisualizationSettings.ClampLineWidth(lineWidth);
        copy.WindowSeconds = VisualizationSettings.ClampWindowSeconds(windowSeconds);
        copy.TrailSeconds = VisualizationSettings.ClampTrailSeconds(trailSeconds);
        return copy;
    }

    /// <summary>
    /// エフェクトの Amount / Radius / 第3パラメータ（トーンカーブの中間調）をフレーム位置で評価する。
    /// まずキーフレームトラック "Effect:{種類}.Amount" / "Effect:{種類}.Radius" / "Effect:{種類}.Midtones" で基本値を求め、
    /// そのパラメータの有効なバインドがあれば帯域エネルギーで動かす（基本パラメータと
    /// 同じ合成順序：キーフレーム → バインド → 種類の範囲に丸める）。
    /// キーフレームもバインドも無ければ固定値のままなので、旧プロジェクトはそのまま動く。
    /// 値が変わったエフェクトだけコピーを作り、変わらないものは元のインスタンスを返す。
    /// </summary>
    private static IReadOnlyList<ClipEffect> EvaluateEffects(
        Clip clip, double timelineFrame, EditorProject? project, IAudioBandEnergyProvider? audio, int frameRate)
    {
        if (clip.Effects.Count == 0)
            return Array.Empty<ClipEffect>();

        var local = timelineFrame - clip.StartFrame;
        var result = new List<ClipEffect>(clip.Effects.Count);
        foreach (var effect in clip.Effects)
        {
            var amountParameter = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: true);
            var amount = clip.EvaluateParameter(amountParameter, local, effect.Amount);
            amount = ApplyAudioBindings(project, clip, amountParameter, timelineFrame, amount, audio, frameRate);
            var radiusParameter = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: false);
            var radius = clip.EvaluateParameter(radiusParameter, local, effect.Radius);
            radius = ApplyAudioBindings(project, clip, radiusParameter, timelineFrame, radius, audio, frameRate);
            var midtones = effect.Midtones;
            if (ClipEffect.UsesThird(effect.Kind))
            {
                var midtonesParameter = ClipEffect.KeyframeParameterName(effect.Kind, "Midtones");
                midtones = clip.EvaluateParameter(midtonesParameter, local, effect.Midtones);
                midtones = ApplyAudioBindings(project, clip, midtonesParameter, timelineFrame, midtones, audio, frameRate);
            }
            if (Math.Abs(amount - effect.Amount) < 1e-9 && Math.Abs(radius - effect.Radius) < 1e-9
                && Math.Abs(midtones - effect.Midtones) < 1e-9)
            {
                result.Add(effect);
                continue;
            }

            var copy = effect.Clone();
            copy.Amount = ClipEffect.ClampAmount(effect.Kind, amount);
            copy.Radius = ClipEffect.ClampRadius(effect.Kind, radius);
            copy.Midtones = ClipEffect.ClampMidtones(effect.Kind, midtones);
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// パラメータ1つのフレーム位置における値。まずキーフレームで基本値を求め、
    /// そのパラメータの有効なバインドがあれば帯域エネルギーで動かす。
    /// 音源クリップが見つからない・解析されていない・その位置に流れていない場合は
    /// バインドは無視され、キーフレーム値のままになる。
    /// </summary>
    private static double EvaluateBoundParameter(
        EditorProject? project, Clip clip, string parameterName,
        double timelineFrame, double defaultValue, IAudioBandEnergyProvider? audio, int frameRate)
    {
        var local = timelineFrame - clip.StartFrame;
        var value = clip.EvaluateParameter(parameterName, local, defaultValue);
        return ApplyAudioBindings(project, clip, parameterName, timelineFrame, value, audio, frameRate);
    }

    /// <summary>
    /// クリップのバインド一覧を指定パラメータへ適用する（ApplyBindings への委譲）。
    /// </summary>
    private static double ApplyAudioBindings(
        EditorProject? project, Clip clip, string parameterName,
        double timelineFrame, double value, IAudioBandEnergyProvider? audio, int frameRate)
        => ApplyBindings(project, clip.AudioBindings, parameterName, timelineFrame, value, audio, frameRate);

    /// <summary>
    /// 指定パラメータの有効なバインドをすべて適用する（キーフレーム値 → バインド合成値）。
    /// バインドの対象は基本パラメータ（"Opacity" など）とエフェクト量
    /// （"Effect:{種類}.Amount" / "Effect:{種類}.Radius" / "Effect:{種類}.Midtones"）のどれでもよい。
    /// クリップのバインドとトラックエフェクトのバインドで共有する（合成規則は同一：
    /// バインドごとの Combine で、一覧の順に適用する）。
    /// 音源クリップが見つからない・解析されていない・その位置に流れていないバインドは無視する。
    /// </summary>
    private static double ApplyBindings(
        EditorProject? project, IReadOnlyList<AudioBinding> bindings, string parameterName,
        double timelineFrame, double value, IAudioBandEnergyProvider? audio, int frameRate)
    {
        if (audio is null || project is null || bindings.Count == 0)
            return value;

        foreach (var binding in bindings)
        {
            if (!binding.Enabled || binding.ParameterName != parameterName)
                continue;
            if (string.IsNullOrEmpty(binding.SourceClipId))
                continue;
            var source = project.Tracks
                .SelectMany(t => t.Clips)
                .FirstOrDefault(c => c.Id == binding.SourceClipId);
            if (source is null || string.IsNullOrEmpty(source.SourcePath))
                continue;
            // フレーム位置を音源クリップの素材内時刻へ変換する
            // （逆再生の音源なら、逆向きに進む位置のエネルギーになる）。
            if (timelineFrame < source.StartFrame || timelineFrame > source.EndFrame)
                continue; // 音源がその位置に流れていない。
            var sourceTime = source.GetSourceTimeSeconds(timelineFrame, frameRate);
            var energy = audio.GetBandEnergy(source.Id, sourceTime, binding.LowHz, binding.HighHz);
            value = binding.CombineWith(value, binding.MapValue(energy));
        }
        return value;
    }

    /// <summary>フレーム位置で有効な全クリップの状態を返す。下のトラックから順に並ぶ。audio があればバインドも評価する。</summary>
    public static List<EvaluatedClipState> EvaluateProject(
        EditorProject project, double timelineFrame, IAudioBandEnergyProvider? audio = null)
    {
        var result = new List<EvaluatedClipState>();
        foreach (var track in project.Tracks)
        {
            if (!track.IsVisible)
                continue;
            var clips = track.Clips.OrderBy(c => c.StartFrame).ToList();
            for (var i = 0; i < clips.Count; i++)
            {
                var clip = clips[i];
                var factor = GetTransitionFactor(clips, i, timelineFrame);
                // クリップが有効な位置か、トランジション区間に入っているときだけ描く。
                // （factor は区間外では 1.0 になるので、factor > 0 では全クリップが
                // 常に含まれてしまい、範囲外のクリップまで描かれてしまう。）
                if (clip.IsActiveAt(timelineFrame) || IsInTransitionZone(clips, i, timelineFrame))
                    result.Add(EvaluateClip(clip, timelineFrame, factor, project, audio, project.FrameRate, track));
            }
        }
        return result;
    }

    /// <summary>
    /// クリップの開始側ディゾルブの区間（境界を中心に前後 D/2 フレームずつ）。
    /// ディゾルブがない・隣り合っていない・長さが 0 の場合は null。
    /// GetTransitionFactor と IsInTransitionZone の共通定義（区間の定義はここだけ）。
    /// </summary>
    private static (double Start, double End)? GetDissolveZone(IReadOnlyList<Clip> clips, int index)
    {
        if (index <= 0 || clips[index].TransitionKind != TransitionKind.Dissolve)
            return null;
        var duration = GetEffectiveTransitionDuration(clips[index - 1], clips[index]);
        if (duration <= 0)
            return null;
        var start = clips[index].StartFrame - duration / 2.0;
        return (start, start + duration);
    }

    /// <summary>
    /// クリップのトランジションによる不透明度の倍率を返す（1.0 が通常）。
    /// 開始側にディゾルブがあるクリップは、境界を中心に前後 D/2 フレームずつの区間でフェードインする。
    /// 前のクリップは減光しない：不透明度で重ねる描画では、前のクリップを薄くすると
    /// 2枚の合成が暗く沈むため、前のクリップはそのまま描き、後のクリップが上から
    /// かぶさっていく形でクロスフェードにする。
    /// </summary>
    private static double GetTransitionFactor(IReadOnlyList<Clip> clips, int index, double timelineFrame)
    {
        var zone = GetDissolveZone(clips, index);
        if (zone is null)
            return 1.0;
        if (timelineFrame >= zone.Value.Start && timelineFrame <= zone.Value.End)
            return Math.Clamp((timelineFrame - zone.Value.Start) / (zone.Value.End - zone.Value.Start), 0, 1);
        return 1.0;
    }

    /// <summary>クリップがトランジション区間に入っているか（開始側のフェードイン区間、または次のクリップへのフェードアウト区間）。</summary>
    private static bool IsInTransitionZone(IReadOnlyList<Clip> clips, int index, double timelineFrame)
    {
        var zone = GetDissolveZone(clips, index);
        if (zone is not null && timelineFrame >= zone.Value.Start && timelineFrame <= zone.Value.End)
            return true;
        if (index + 1 < clips.Count)
        {
            var nextZone = GetDissolveZone(clips, index + 1);
            if (nextZone is not null && timelineFrame >= nextZone.Value.Start && timelineFrame <= nextZone.Value.End)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 隣り合う2クリップ間のトランジションの実効長さ（フレーム）。
    /// 隣り合っていない（隙間がある・重なっている）場合は 0。隣接判定はフレームの完全一致。
    /// 区間がクリップからはみ出さないよう、両クリップの長さの2倍までに丸める。
    /// </summary>
    public static long GetEffectiveTransitionDuration(Clip prev, Clip next)
    {
        if (prev.EndFrame != next.StartFrame)
            return 0; // 隣り合っていない。
        var duration = next.TransitionDurationFrames;
        if (duration <= 0)
            return 0;
        return Math.Min(duration, Math.Min(prev.DurationFrames, next.DurationFrames) * 2);
    }
}
