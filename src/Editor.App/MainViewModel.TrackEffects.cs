// MainViewModel の分割ファイル（partial）。トラック単位エフェクト（段階D・D2）の編集。
// トラックの選択は「選択中クリップが属するトラック」で行う（タイムラインでクリップを
// 選ぶと、そのトラックのエフェクトをここで操作できる）。行はクリップエフェクトと
// 同じ EffectRow を使う（Amount / Radius / Midtones の編集・範囲クランプは共通）。
// トラックエフェクトのキーフレーム（位置はタイムライン絶対フレーム）と
// 音連動バインドの編集もここで行う（モデルは Track.KeyframeTracks / Track.AudioBindings、
// 評価順序・合成規則はクリップ側と同一）。

using System.Collections.ObjectModel;
using Editor.Core;

namespace Editor.App;

public sealed partial class MainViewModel
{
    /// <summary>選択中クリップが属するトラック（トラックエフェクトの操作対象）。クリップ未選択なら null。</summary>
    public Track? SelectedClipTrack
        => SelectedClip is null
            ? null
            : Project.Tracks.FirstOrDefault(t => t.Clips.Contains(SelectedClip));

    /// <summary>トラックエフェクト欄を表示するか（クリップが選択され、そのトラックが音声トラックでないとき）。</summary>
    public bool HasSelectedTrackForEffects
        => SelectedClipTrack is not null && SelectedClipTrack.Kind != TrackKind.Audio;

    /// <summary>操作対象トラックの表示名（「（トラック名）」の見出し用）。</summary>
    public string SelectedTrackEffectTargetName
        => SelectedClipTrack is null ? string.Empty : $"対象トラック：{SelectedClipTrack.Name}";

    /// <summary>選択中クリップの属するトラックのエフェクト行。</summary>
    public ObservableCollection<EffectRow> TrackEffectRows { get; } = new();

    private EffectKind _newTrackEffectKind = EffectKind.Blur;

    /// <summary>「トラックエフェクトを追加」で選んでいる種類（既定はブラー）。</summary>
    public EffectKind NewTrackEffectKind
    {
        get => _newTrackEffectKind;
        set
        {
            if (_newTrackEffectKind == value)
                return;
            _newTrackEffectKind = value;
            OnPropertyChanged();
        }
    }

    /// <summary>操作対象トラックのエフェクト行を作り直す（追加した順）。キーフレーム行・バインド行も連れて作り直す。</summary>
    public void RefreshTrackEffectRows()
    {
        TrackEffectRows.Clear();
        OnPropertyChanged(nameof(SelectedClipTrack));
        OnPropertyChanged(nameof(HasSelectedTrackForEffects));
        OnPropertyChanged(nameof(SelectedTrackEffectTargetName));
        var track = SelectedClipTrack;
        if (track is not null)
        {
            foreach (var effect in track.Effects)
                TrackEffectRows.Add(new EffectRow(this, effect));
        }
        RefreshTrackKeyframeRows();
        RefreshTrackAudioBindingRows();
    }

    /// <summary>
    /// 操作対象トラックにエフェクトを追加する。同じ種類が既にあれば何もしない
    /// （クリップエフェクトと同じ規則：描画側は同種を1つしか使わないため）。
    /// </summary>
    public void AddTrackEffect(EffectKind kind)
    {
        var track = SelectedClipTrack;
        if (track is null || track.Kind == TrackKind.Audio)
            return;
        if (track.Effects.Any(e => e.Kind == kind))
        {
            StatusMessage = "そのトラックエフェクトは既に付いています。";
            return;
        }

        BeginEdit();
        track.Effects.Add(CreateEffect(kind));
        RefreshTrackEffectRows();
        NotifyTimelineChanged();
        StatusMessage = $"トラックエフェクトを追加しました：{track.Name} に {EffectDisplayName(kind)}";
    }

    /// <summary>トラックエフェクトを削除する。</summary>
    public void DeleteTrackEffect(EffectRow row)
    {
        var track = SelectedClipTrack;
        if (track is null || !track.Effects.Contains(row.Effect))
            return;
        BeginEdit();
        track.Effects.Remove(row.Effect);
        RefreshTrackEffectRows();
        NotifyTimelineChanged();
    }

    // ---- トラックエフェクトのキーフレーム ----
    // 位置はタイムラインの絶対フレーム（トラックには開始位置が無いため）。
    // パラメータ名・補間・値の丸めはクリップ側と共通（KeyframeTrack / ClampKeyframeValue）。

    private string _trackKeyframeParameter = string.Empty;

    /// <summary>トラックキーフレーム編集で選んでいるパラメータ（"Effect:{種類}.Amount" など）。一覧を作り直す際に ComboBox から null が書き戻されることがあるので、空値は無視する。</summary>
    public string TrackKeyframeParameter
    {
        get => _trackKeyframeParameter;
        set
        {
            if (string.IsNullOrEmpty(value) || _trackKeyframeParameter == value)
                return;
            _trackKeyframeParameter = value;
            OnPropertyChanged();
            RefreshTrackKeyframeRows();
        }
    }

    /// <summary>トラックキーフレーム編集で選べるパラメータ（操作対象トラックのエフェクトの Amount / Radius / 第3パラメータ）。</summary>
    public ObservableCollection<KeyframeParameterOption> TrackKeyframeParameterOptions { get; } = new();

    /// <summary>操作対象トラックのキーフレーム行（選択中パラメータのもの）。</summary>
    public ObservableCollection<TrackKeyframeRow> TrackKeyframeRows { get; } = new();

    /// <summary>再生ヘッド位置にトラックキーフレームを追加できるか（操作対象トラックがあるとき）。</summary>
    public bool CanAddTrackKeyframeAtPlayhead => HasSelectedTrackForEffects;

    /// <summary>
    /// 操作対象トラックに付いているエフェクトのパラメータ選択肢
    /// （Amount は常時、Radius・第3パラメータは使う種類だけ）。キーフレーム欄とバインド欄で共通。
    /// </summary>
    private List<KeyframeParameterOption> TrackEffectParameterOptions()
    {
        var options = new List<KeyframeParameterOption>();
        var track = SelectedClipTrack;
        if (track is null)
            return options;
        foreach (var effect in track.Effects)
        {
            var amountName = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: true);
            options.Add(new KeyframeParameterOption
            {
                Display = EffectParameterLabel(amountName)!,
                Value = amountName
            });
            if (ClipEffect.UsesRadius(effect.Kind))
            {
                var radiusName = ClipEffect.KeyframeParameterName(effect.Kind, isAmount: false);
                options.Add(new KeyframeParameterOption
                {
                    Display = EffectParameterLabel(radiusName)!,
                    Value = radiusName
                });
            }
            if (ClipEffect.UsesThird(effect.Kind))
            {
                var thirdName = ClipEffect.KeyframeParameterName(effect.Kind, "Midtones");
                options.Add(new KeyframeParameterOption
                {
                    Display = EffectParameterLabel(thirdName)!,
                    Value = thirdName
                });
            }
        }
        return options;
    }

    /// <summary>選択中パラメータのキーフレーム行を作り直す（フレーム順）。ついでに選べるパラメータ一覧も作り直す。</summary>
    public void RefreshTrackKeyframeRows()
    {
        RefreshTrackKeyframeParameterOptions();
        TrackKeyframeRows.Clear();
        OnPropertyChanged(nameof(CanAddTrackKeyframeAtPlayhead));
        var track = SelectedClipTrack;
        if (track is null)
            return;
        var keyframeTrack = track.KeyframeTracks.FirstOrDefault(t => t.ParameterName == TrackKeyframeParameter);
        if (keyframeTrack is null)
            return;
        foreach (var keyframe in keyframeTrack.Keyframes)
            TrackKeyframeRows.Add(new TrackKeyframeRow(this, track, TrackKeyframeParameter, keyframe));
    }

    /// <summary>
    /// トラックキーフレームで選べるパラメータ一覧を作り直す。今選んでいるパラメータが
    /// 一覧に無くなったら（エフェクトを消した等）、一覧の先頭に戻す（一覧が空なら空のまま）。
    /// </summary>
    private void RefreshTrackKeyframeParameterOptions()
    {
        TrackKeyframeParameterOptions.Clear();
        foreach (var option in TrackEffectParameterOptions())
            TrackKeyframeParameterOptions.Add(option);

        if (TrackKeyframeParameterOptions.All(o => o.Value != _trackKeyframeParameter))
        {
            _trackKeyframeParameter = TrackKeyframeParameterOptions.FirstOrDefault()?.Value ?? string.Empty;
            OnPropertyChanged(nameof(TrackKeyframeParameter));
        }
    }

    /// <summary>
    /// 再生ヘッド位置（タイムライン絶対フレーム）にトラックキーフレームを追加する。
    /// 値はその位置のキーフレーム評価値（キーフレームが無ければ固定値）なので、
    /// 追加してもアニメーションの形は変わらない。同じフレームが既にあれば何もしない。
    /// </summary>
    public void AddTrackKeyframeAtPlayhead()
    {
        var track = SelectedClipTrack;
        if (track is null || track.Kind == TrackKind.Audio)
            return;
        if (string.IsNullOrEmpty(TrackKeyframeParameter))
            return;
        var frame = PlayheadFrame;
        var existing = track.KeyframeTracks.FirstOrDefault(t => t.ParameterName == TrackKeyframeParameter);
        if (existing?.Keyframes.Any(k => k.TimeFrames == frame) == true)
            return; // 同じフレームのキーフレームが既にある。

        BeginEdit();
        var defaultValue = 0.0;
        if (TryParseEffectParameter(TrackKeyframeParameter, out var effectKind, out var field))
        {
            var effect = track.Effects.FirstOrDefault(e => e.Kind == effectKind);
            if (effect is not null)
            {
                defaultValue = field switch
                {
                    "Amount" => effect.Amount,
                    "Radius" => effect.Radius,
                    "Midtones" => effect.Midtones,
                    _ => defaultValue
                };
            }
        }
        var value = track.EvaluateParameter(TrackKeyframeParameter, frame, defaultValue);
        var keyframeTrack = track.EnsureKeyframeTrack(TrackKeyframeParameter);
        keyframeTrack.AddKeyframe(new Keyframe(frame, value));
        RefreshTrackKeyframeRows();
        NotifyTimelineChanged();
        StatusMessage = $"トラックキーフレームを追加しました：{TrackKeyframeParameter} フレーム {frame} = {value:F2}";
    }

    /// <summary>トラックキーフレームを削除する。</summary>
    public void DeleteTrackKeyframe(TrackKeyframeRow row)
    {
        var track = SelectedClipTrack;
        if (track is null)
            return;
        var keyframeTrack = track.KeyframeTracks.FirstOrDefault(t => t.ParameterName == TrackKeyframeParameter);
        if (keyframeTrack is null || !keyframeTrack.Keyframes.Contains(row.Keyframe))
            return;
        BeginEdit();
        keyframeTrack.RemoveKeyframe(row.Keyframe);
        RefreshTrackKeyframeRows();
        NotifyTimelineChanged();
    }

    // ---- トラックエフェクトの音連動バインド ----
    // 合成規則・既定の出力範囲はクリップ側と同一（AudioBinding / DefaultBindingRange を共有）。

    private string _newTrackAudioBindingParameter = string.Empty;

    /// <summary>トラックバインドの対象に選べるパラメータ（操作対象トラックのエフェクトの Amount / Radius / 第3パラメータ）。</summary>
    public ObservableCollection<KeyframeParameterOption> TrackAudioBindingParameterOptions { get; } = new();

    /// <summary>操作対象トラックの音連動バインド行。</summary>
    public ObservableCollection<AudioBindingRow> TrackAudioBindingRows { get; } = new();

    /// <summary>「トラック音連動バインドを追加」で選んでいるパラメータ。一覧を作り直す際に ComboBox から null が書き戻されることがあるので、空値は無視する。</summary>
    public string NewTrackAudioBindingParameter
    {
        get => _newTrackAudioBindingParameter;
        set
        {
            if (string.IsNullOrEmpty(value) || _newTrackAudioBindingParameter == value)
                return;
            _newTrackAudioBindingParameter = value;
            OnPropertyChanged();
        }
    }

    /// <summary>トラックバインド行を作り直す。ついでに対象パラメータ一覧も作り直す。</summary>
    public void RefreshTrackAudioBindingRows()
    {
        RefreshTrackAudioBindingParameterOptions();
        TrackAudioBindingRows.Clear();
        OnPropertyChanged(nameof(TrackAudioBindingHint));
        var track = SelectedClipTrack;
        if (track is null)
            return;
        foreach (var binding in track.AudioBindings)
        {
            TrackAudioBindingRows.Add(new AudioBindingRow(
                this, binding, () => TrackAudioBindingParameterOptions.ToList()));
        }
    }

    /// <summary>
    /// トラックバインドの対象パラメータ一覧を作り直す。今選んでいる追加対象が一覧に
    /// 無くなったら、一覧の先頭に戻す（一覧が空なら空のまま）。
    /// </summary>
    private void RefreshTrackAudioBindingParameterOptions()
    {
        TrackAudioBindingParameterOptions.Clear();
        foreach (var option in TrackEffectParameterOptions())
            TrackAudioBindingParameterOptions.Add(option);

        if (TrackAudioBindingParameterOptions.All(o => o.Value != _newTrackAudioBindingParameter))
        {
            _newTrackAudioBindingParameter = TrackAudioBindingParameterOptions.FirstOrDefault()?.Value ?? string.Empty;
            OnPropertyChanged(nameof(NewTrackAudioBindingParameter));
        }
    }

    /// <summary>トラックバインドの状態についての説明文（解析中・解析済み・音源なしなど）。</summary>
    public string TrackAudioBindingHint
    {
        get
        {
            var track = SelectedClipTrack;
            if (track is null)
                return string.Empty;
            if (track.AudioBindings.Count == 0)
                return "音の帯域に合わせてトラックエフェクトのパラメータを動かせます。";
            var sources = track.AudioBindings
                .Where(b => b.Enabled && !string.IsNullOrEmpty(b.SourceClipId))
                .Select(b => b.SourceClipId)
                .Distinct()
                .ToList();
            if (sources.Count == 0)
                return "バインドがありますが、音源が選ばれていません。";
            var allClips = Project.Tracks.SelectMany(t => t.Clips).ToList();
            if (sources.Any(id => allClips.All(c => c.Id != id)))
                return "音源クリップが見つかりません（削除された可能性があります）。";
            return sources.Any(id => !_bandProvider.IsAnalyzed(id))
                ? "音声を解析しています…（終わるまでバインドは動きません）。"
                : "解析済み：再生・書き出しで音に合わせて動きます。";
        }
    }

    /// <summary>操作対象トラックに音連動バインドを追加する。音声トラックには付けない。</summary>
    public void AddTrackAudioBinding()
    {
        var track = SelectedClipTrack;
        if (track is null || track.Kind == TrackKind.Audio)
            return;
        if (string.IsNullOrEmpty(NewTrackAudioBindingParameter))
            return;

        BeginEdit();
        var parameter = NewTrackAudioBindingParameter;
        var (combine, min, max) = DefaultBindingRange(parameter, track.Effects);
        var binding = new AudioBinding
        {
            ParameterName = parameter,
            SourceClipId = FindDefaultAudioSourceClip()?.Id ?? string.Empty,
            LowHz = 20,
            HighHz = 80,
            MinValue = min,
            MaxValue = max,
            Gain = 1.0,
            Threshold = 0.0,
            Combine = combine,
            Enabled = true
        };
        track.AudioBindings.Add(binding);
        RefreshTrackAudioBindingRows();
        NotifyTimelineChanged();
        RequestBindingSourceAnalysis(binding);
        StatusMessage = "トラック音連動バインドを追加しました。";
    }

    /// <summary>トラック音連動バインドを削除する。</summary>
    public void DeleteTrackAudioBinding(AudioBindingRow row)
    {
        var track = SelectedClipTrack;
        if (track is null || !track.AudioBindings.Contains(row.Binding))
            return;
        BeginEdit();
        track.AudioBindings.Remove(row.Binding);
        RefreshTrackAudioBindingRows();
        NotifyTimelineChanged();
    }
}
