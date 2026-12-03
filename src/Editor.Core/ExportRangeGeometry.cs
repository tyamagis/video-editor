// 書き出し範囲の表示ジオメトリ（フレーム→ピクセルの変換、範囲の薄塗り矩形、
// ルーラー上の三角ハンドルとその当たり判定）。
// 描画は Editor.App の TimelineControl が担うが、座標計算はここに寄せて
// テストで担保する。特に薄塗り矩形は SKCanvas.DrawRect(x, y, w, h) の
// 第3引数が「右端」ではなく「幅」である点を取り違えると、開始オフセットの
// 分だけ塗りが右へはみ出す（実際に起きた不具合）ため、変換を分離した。

namespace Editor.Core;

/// <summary>書き出し範囲の描画・操作に使う純粋な座標計算。</summary>
public static class ExportRangeGeometry
{
    /// <summary>三角ハンドルの半幅（px）。マーカー旗と同じ大きさ。</summary>
    public const float HandleHalfWidth = 6f;

    /// <summary>三角ハンドルの高さ（px）。マーカー旗と同じ。</summary>
    public const float HandleHeight = 11f;

    /// <summary>範囲の開始のピクセル位置。</summary>
    public static float StartX(long startFrame, double pixelsPerFrame)
        => (float)(startFrame * pixelsPerFrame);

    /// <summary>範囲の終了のピクセル位置。</summary>
    public static float EndX(long endFrame, double pixelsPerFrame)
        => (float)(endFrame * pixelsPerFrame);

    /// <summary>
    /// 範囲内の薄塗り矩形（左端 X と幅）。幅は「終了 − 開始」であって
    /// 終了位置そのものではない。負にはならないよう丸める。
    /// </summary>
    public static (float X, float Width) FillRect(
        long startFrame, long endFrame, double pixelsPerFrame)
    {
        var x0 = StartX(startFrame, pixelsPerFrame);
        var x1 = EndX(endFrame, pixelsPerFrame);
        return (x0, Math.Max(0f, x1 - x0));
    }

    /// <summary>
    /// ルーラー上端から垂れる下向き三角ハンドルの3頂点（マーカー旗と同じ形）。
    /// </summary>
    public static (float X, float Y)[] TrianglePoints(float centerX)
        => new[]
        {
            (centerX - HandleHalfWidth, 0f),
            (centerX + HandleHalfWidth, 0f),
            (centerX, HandleHeight),
        };

    /// <summary>掴める範囲ハンドル。</summary>
    public enum RangeHandle
    {
        None,
        In,
        Out,
    }

    /// <summary>
    /// ルーラー上の三角ハンドルの当たり判定。掴めるのはルーラー内
    /// （posY が headerHeight 未満）でハンドル中心から HandleHalfWidth
    /// 以内のときだけ。クリップと重なる領域（ルーラーより下）では掴めない
    /// ——クリップ操作と競合させないための仕様。In と Out の両方に当たる
    /// （範囲が極端に狭い）場合は中心に近い方を優先する。
    /// </summary>
    public static RangeHandle HitTestHandle(
        double posX, double posY,
        long startFrame, long endFrame,
        double pixelsPerFrame, double headerHeight)
    {
        if (posY < 0 || posY >= headerHeight)
            return RangeHandle.None;
        var dIn = Math.Abs(posX - startFrame * pixelsPerFrame);
        var dOut = Math.Abs(posX - endFrame * pixelsPerFrame);
        var inHit = dIn <= HandleHalfWidth;
        var outHit = dOut <= HandleHalfWidth;
        if (inHit && outHit)
            return dIn <= dOut ? RangeHandle.In : RangeHandle.Out;
        if (inHit)
            return RangeHandle.In;
        if (outHit)
            return RangeHandle.Out;
        return RangeHandle.None;
    }
}
