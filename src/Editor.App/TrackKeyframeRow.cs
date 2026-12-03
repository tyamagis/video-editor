// トラックエフェクト用キーフレーム1行の表示・編集用ラッパー。
// クリップ用 KeyframeRow との違いは、位置がクリップ相対ではなくタイムラインの
// 絶対フレームであること（トラックには開始位置が無いため）。範囲はプロジェクト長。

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Editor.Core;

namespace Editor.App;

/// <summary>トラックエフェクトのキーフレーム1行の表示・編集用ラッパー。モデルの Keyframe を直接書き換える。</summary>
public sealed class TrackKeyframeRow : INotifyPropertyChanged
{
    private readonly MainViewModel _owner;
    private readonly Track _track;
    private readonly string _parameter;

    public TrackKeyframeRow(MainViewModel owner, Track track, string parameter, Keyframe keyframe)
    {
        _owner = owner;
        _track = track;
        _parameter = parameter;
        Keyframe = keyframe;
    }

    public Keyframe Keyframe { get; }

    /// <summary>タイムラインの絶対フレーム。0〜プロジェクトの長さ（フレーム）に丸める。</summary>
    public long TimeFrames
    {
        get => Keyframe.TimeFrames;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, _owner.Project.DurationFrames));
            if (Keyframe.TimeFrames == clamped)
                return;
            Keyframe.TimeFrames = clamped;
            OnPropertyChanged();
            // 位置の書き換えで順序が崩れることがあるため、列を並べ替え直す
            // （KeyframeTrack はフレーム順を不変条件とし、Evaluate はそれを前提とする）。
            _track.KeyframeTracks
                .FirstOrDefault(t => t.ParameterName == _parameter)
                ?.SortKeyframes();
            _owner.NotifyTimelineChanged();
        }
    }

    /// <summary>値。エフェクトのパラメータは種類ごとの範囲に丸める（描画側でも丸めている）。</summary>
    public double Value
    {
        get => Keyframe.Value;
        set
        {
            var clamped = MainViewModel.ClampKeyframeValue(_parameter, value);
            if (Math.Abs(Keyframe.Value - clamped) < 1e-9)
                return;
            Keyframe.Value = clamped;
            OnPropertyChanged();
            _owner.NotifyTimelineChanged();
        }
    }

    /// <summary>
    /// 補間方法。離散的な変更なので、代入前にアンドゥ用スナップショットを取る。
    /// （代入の前なら Keyframe はまだ旧値なので、BeginEdit のスナップショットは正しい。）
    /// </summary>
    public Interpolation Interpolation
    {
        get => Keyframe.Interpolation;
        set
        {
            if (Keyframe.Interpolation == value)
                return;
            _owner.BeginEdit();
            Keyframe.Interpolation = value;
            OnPropertyChanged();
            _owner.NotifyTimelineChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
