// グリッド選択肢のテスト（run 4 実機確認の指摘：グリッドの選択に
// 「フレーム」不要）。ルーラー下段はフレーム／秒どちらのモードでも時間を
// 表示し、拍候補のスナップは拍モードだけが使うため、フレームと秒は
// 表示・挙動が同一。選択肢は秒・拍だけにし、保存値フレームは秒として表示する。
// 列挙型 GridMode と保存形式は旧プロジェクト互換のため変えない。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class GridModeSelectionTests
{
    [Fact]
    public void Options_AreSecondThenBeat_WithoutFrame()
    {
        Assert.Equal(new[] { GridMode.Second, GridMode.Beat }, GridModeSelection.Options);
        Assert.DoesNotContain(GridMode.Frame, GridModeSelection.Options);
    }

    [Theory]
    [InlineData(GridMode.Frame, GridMode.Second)] // 保存値フレームは「秒」として表示する
    [InlineData(GridMode.Second, GridMode.Second)]
    [InlineData(GridMode.Beat, GridMode.Beat)]
    public void ForDisplay_MapsFrameToSecond(GridMode stored, GridMode expected)
        => Assert.Equal(expected, GridModeSelection.ForDisplay(stored));

    [Fact]
    public void ForDisplay_ResultIsAlwaysOneOfOptions()
    {
        foreach (var mode in Enum.GetValues<GridMode>())
            Assert.Contains(GridModeSelection.ForDisplay(mode), GridModeSelection.Options);
    }
}
