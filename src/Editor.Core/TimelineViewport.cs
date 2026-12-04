// タイムライン表示のズーム・横スクロール・再生ヘッド追従の純粋計算。
// 描画と操作は Editor.App の TimelineControl が担うが、「どれだけズームアウト
// できるか」「スクロール範囲はどこまでか」「再生ヘッドを見える位置へ寄せるには
// オフセットをいくつにするか」という計算はここに寄せてテストで担保する。
// 位置はすべてプロジェクトフレーム。スクロールオフセットだけは、ズームに
// 依存しない滑らかなスクロールのためフレームの実数で持つ。

namespace Editor.Core;

/// <summary>タイムラインの表示範囲（ズームと横スクロール）に関する純粋計算。</summary>
public static class TimelineViewport
{
    /// <summary>
    /// ズームの下限（px／フレーム）。5分42秒・30fps（10260フレーム）の曲でも
    /// 10260 × 0.02 ≒ 205px に収まる値。従来の下限 0.5 では同じ曲が 5130px に
    /// なり、ズーム最小でも全体が画面に収まらなかった。
    /// </summary>
    public const double MinPixelsPerFrame = 0.02;

    /// <summary>ズームの上限（px／フレーム）。従来のスライダー上限と同じ。</summary>
    public const double MaxPixelsPerFrame = 16.0;

    /// <summary>ズームの既定値（px／フレーム）。従来のスライダー初期値と同じ。</summary>
    public const double DefaultPixelsPerFrame = 3.0;

    /// <summary>ズームを [下限, 上限] へ丸める。非有限値は既定値に戻す（スライダー等の入力が壊れても表示が壊れないように）。</summary>
    public static double ClampPixelsPerFrame(double pixelsPerFrame)
        => double.IsFinite(pixelsPerFrame)
            ? Math.Clamp(pixelsPerFrame, MinPixelsPerFrame, MaxPixelsPerFrame)
            : DefaultPixelsPerFrame;

    /// <summary>
    /// ズームスライダーの位置（0〜1）からズームへ変換する。ズーム範囲が
    /// 0.02〜16 と広いため、線形では小さい側の調整が効かない。対数スケールで
    /// 「スライダーの移動量＝ズームの倍率」を一定にする。
    /// </summary>
    public static double PixelsPerFrameFromSliderValue(double sliderValue)
    {
        var t = double.IsFinite(sliderValue) ? Math.Clamp(sliderValue, 0, 1) : 0;
        return MinPixelsPerFrame * Math.Pow(MaxPixelsPerFrame / MinPixelsPerFrame, t);
    }

    /// <summary>ズームからスライダーの位置（0〜1）へ戻す（PixelsPerFrameFromSliderValue の逆変換）。</summary>
    public static double SliderValueFromPixelsPerFrame(double pixelsPerFrame)
    {
        var clamped = ClampPixelsPerFrame(pixelsPerFrame);
        return Math.Log(clamped / MinPixelsPerFrame) / Math.Log(MaxPixelsPerFrame / MinPixelsPerFrame);
    }

    /// <summary>
    /// 「全体を表示」のズーム。内容全体が表示幅にちょうど収まる px／フレームを
    /// [下限, 上限] へ丸めて返す。内容が無い（0フレーム以下）ときは上限
    /// （拡大側）にする。表示幅が取れない（0以下）ときは下限にする
    /// （幅が分からない以上、全体が見える側に倒す）。
    /// </summary>
    public static double FitPixelsPerFrame(long contentFrames, double viewportWidthPx)
    {
        if (contentFrames <= 0)
            return MaxPixelsPerFrame;
        if (!double.IsFinite(viewportWidthPx) || viewportWidthPx <= 0)
            return MinPixelsPerFrame;
        return ClampPixelsPerFrame(viewportWidthPx / contentFrames);
    }

    /// <summary>表示幅に見えているフレーム数。ズームが不正なら 0。</summary>
    public static double VisibleFrames(double viewportWidthPx, double pixelsPerFrame)
    {
        if (!double.IsFinite(viewportWidthPx) || viewportWidthPx <= 0)
            return 0;
        if (!double.IsFinite(pixelsPerFrame) || pixelsPerFrame <= 0)
            return 0;
        return viewportWidthPx / pixelsPerFrame;
    }

    /// <summary>スクロールオフセットの上限。内容が表示幅に収まるときは 0（スクロール不要）。</summary>
    public static double MaxScrollOffsetFrames(long contentFrames, double viewportWidthPx, double pixelsPerFrame)
    {
        if (contentFrames <= 0)
            return 0;
        return Math.Max(0, contentFrames - VisibleFrames(viewportWidthPx, pixelsPerFrame));
    }

    /// <summary>スクロールオフセットを [0, 上限] へ丸める。非有限値は 0 に戻す。</summary>
    public static double ClampScrollOffsetFrames(
        double offsetFrames, long contentFrames, double viewportWidthPx, double pixelsPerFrame)
    {
        if (!double.IsFinite(offsetFrames))
            return 0;
        return Math.Clamp(offsetFrames, 0,
            MaxScrollOffsetFrames(contentFrames, viewportWidthPx, pixelsPerFrame));
    }

    /// <summary>
    /// 指定フレームが見える範囲 [オフセット, オフセット＋表示フレーム数) に
    /// 入るようオフセットを最小限だけ動かす。範囲内ならそのまま返す
    /// （再生ヘッド追従で、見えている間は画面を一切動かさないための規則）。
    /// 右端ちょうど（オフセット＋表示フレーム数）は「次の画面」の先頭として
    /// 範囲外に扱う。結果の上限クランプは呼び出し側が
    /// ClampScrollOffsetFrames で行う。
    /// </summary>
    public static double EnsureFrameVisible(
        double offsetFrames, long frame, double viewportWidthPx, double pixelsPerFrame)
    {
        var visible = VisibleFrames(viewportWidthPx, pixelsPerFrame);
        if (visible <= 0)
            return Math.Max(0, offsetFrames);
        if (frame < offsetFrames)
            return frame;
        if (frame >= offsetFrames + visible)
            return frame - visible + 1;
        return offsetFrames;
    }

    /// <summary>
    /// カーソル位置のフレームを固定したままズームするときの新しいオフセット。
    /// カーソル下のフレーム（オフセット＋X÷旧ズーム）が、新ズームでも同じ
    /// 画面位置に来るようオフセットを解く。
    /// </summary>
    public static double ZoomAtPoint(
        double oldPixelsPerFrame, double newPixelsPerFrame, double offsetFrames, double cursorXPx)
    {
        if (!double.IsFinite(oldPixelsPerFrame) || oldPixelsPerFrame <= 0
            || !double.IsFinite(newPixelsPerFrame) || newPixelsPerFrame <= 0)
            return Math.Max(0, offsetFrames);
        var frameAtCursor = offsetFrames + cursorXPx / oldPixelsPerFrame;
        return Math.Max(0, frameAtCursor - cursorXPx / newPixelsPerFrame);
    }

    /// <summary>
    /// マウスホイール1ノッチあたり表示幅の 1/8 だけ横スクロールした
    /// オフセット。ホイール上（delta が正）で手前（小さいフレーム）へ、
    /// 下で先へ進む。結果は [0, 上限] へ丸める。
    /// </summary>
    public static double WheelScrollOffsetFrames(
        double offsetFrames, int wheelDelta, long contentFrames, double viewportWidthPx, double pixelsPerFrame)
    {
        var visible = VisibleFrames(viewportWidthPx, pixelsPerFrame);
        var stepPerNotch = Math.Max(1, visible / 8);
        var moved = offsetFrames - wheelDelta / 120.0 * stepPerNotch;
        return ClampScrollOffsetFrames(moved, contentFrames, viewportWidthPx, pixelsPerFrame);
    }
}
