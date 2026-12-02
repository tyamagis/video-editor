// 件3（書き出し範囲の薄塗りが終端より右へはみ出す）・件4（範囲ハンドルの
// 視認性とルーラードラッグ）の座標計算テスト。
// 件3の根本原因は SKCanvas.DrawRect(x, y, w, h) の第3引数（幅）に終了位置を
// 渡していたことで、塗りが [開始, 開始+終了] になっていた。変換を
// ExportRangeGeometry に分離し、幅 = 終了 − 開始 であることを担保する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class ExportRangeGeometryTests
{
    private const double Pps = 10.0; // 10 px / 秒
    private const double Header = 24.0;

    [Fact]
    public void FillRect_WidthIsEndMinusStart_NotEnd()
    {
        // 開始 1.7s・終了 11.7s（実地確認のケース）。塗りは 17px から幅 100px。
        // 旧実装は幅に 117px（終了位置）を渡し、13.4s まで塗っていた。
        var (x, width) = ExportRangeGeometry.FillRect(1.7, 11.7, Pps);

        Assert.Equal(17f, x, precision: 3);
        Assert.Equal(100f, width, precision: 3);
    }

    [Fact]
    public void FillRect_FromZero_WidthIsEnd()
    {
        var (x, width) = ExportRangeGeometry.FillRect(0, 5.0, Pps);

        Assert.Equal(0f, x);
        Assert.Equal(50f, width);
    }

    [Fact]
    public void FillRect_EmptyRange_WidthIsZero()
    {
        var (_, width) = ExportRangeGeometry.FillRect(5.0, 5.0, Pps);

        Assert.Equal(0f, width);
    }

    [Fact]
    public void TrianglePoints_PointsDownFromRulerTop()
    {
        var points = ExportRangeGeometry.TrianglePoints(100f);

        Assert.Equal(3, points.Length);
        Assert.Equal((94f, 0f), points[0]);
        Assert.Equal((106f, 0f), points[1]);
        Assert.Equal((100f, ExportRangeGeometry.HandleHeight), points[2]);
    }

    [Fact]
    public void HitTest_OnInHandle_ReturnsIn()
    {
        var handle = ExportRangeGeometry.HitTestHandle(
            posX: 17, posY: 5, startSeconds: 1.7, endSeconds: 11.7, Pps, Header);

        Assert.Equal(ExportRangeGeometry.RangeHandle.In, handle);
    }

    [Fact]
    public void HitTest_OnOutHandle_ReturnsOut()
    {
        var handle = ExportRangeGeometry.HitTestHandle(
            posX: 117, posY: 5, startSeconds: 1.7, endSeconds: 11.7, Pps, Header);

        Assert.Equal(ExportRangeGeometry.RangeHandle.Out, handle);
    }

    [Fact]
    public void HitTest_BelowRuler_ReturnsNone()
    {
        // クリップと重なる領域（ルーラーより下）では掴めない仕様。
        var handle = ExportRangeGeometry.HitTestHandle(
            posX: 17, posY: Header + 10, startSeconds: 1.7, endSeconds: 11.7, Pps, Header);

        Assert.Equal(ExportRangeGeometry.RangeHandle.None, handle);
    }

    [Fact]
    public void HitTest_FarFromHandles_ReturnsNone()
    {
        var handle = ExportRangeGeometry.HitTestHandle(
            posX: 60, posY: 5, startSeconds: 1.7, endSeconds: 11.7, Pps, Header);

        Assert.Equal(ExportRangeGeometry.RangeHandle.None, handle);
    }

    [Fact]
    public void HitTest_OverlappingHandles_NearerWins()
    {
        // 範囲が極端に狭く両ハンドルに当たる場合は中心に近い方。
        var handle = ExportRangeGeometry.HitTestHandle(
            posX: 101, posY: 5, startSeconds: 10.0, endSeconds: 10.1, Pps, Header);

        Assert.Equal(ExportRangeGeometry.RangeHandle.Out, handle);
    }
}
