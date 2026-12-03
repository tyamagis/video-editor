// 再生中の再生ヘッド位置を「再生開始位置＋経過時間」から決める計算。
// タイマーの Tick 回数で数える方式（Tick ごとに +1 フレーム）は、
// Tick の到着が遅れるたびに実時間より遅れが溜まる（DispatcherTimer は
// 描画負荷で簡単に遅れる）。音声は実時間で進むため、停止→再開すると
// 「止めたとき聞いていた位置」と違う音が鳴る不具合になる。
// 位置は経過時間だけの関数にし、Tick は表示の更新契機にすぎない、
// という規則をここに集約する（丸めは FrameTime に合わせる）。

namespace Editor.Core;

/// <summary>再生ヘッドの時計。位置は経過時間から導き、Tick 回数には依存しない。</summary>
public static class PlaybackClock
{
    /// <summary>
    /// 再生を開始したフレーム（アンカー）から、経過時間ぶん進んだフレーム。
    /// 結果は [0, durationFrames] に丸める。経過時間が負・非有限なら進まない。
    /// </summary>
    public static long FrameAt(long anchorFrame, double elapsedSeconds, int frameRate, long durationFrames)
    {
        var elapsedFrames = double.IsFinite(elapsedSeconds) && elapsedSeconds > 0
            ? FrameTime.ToFrame(elapsedSeconds, frameRate)
            : 0;
        return Math.Clamp(anchorFrame + elapsedFrames, 0, Math.Max(0, durationFrames));
    }

    /// <summary>経過時間でプロジェクト末尾に到達したか（再生を止めるべきか）。</summary>
    public static bool HasEnded(long anchorFrame, double elapsedSeconds, int frameRate, long durationFrames)
    {
        if (durationFrames <= 0)
            return false;
        var elapsedFrames = double.IsFinite(elapsedSeconds) && elapsedSeconds > 0
            ? FrameTime.ToFrame(elapsedSeconds, frameRate)
            : 0;
        return anchorFrame + elapsedFrames >= durationFrames;
    }
}
