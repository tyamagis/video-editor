// プロジェクトのフレームレート選択肢（ProjectFrameRates）の検証。
// プロジェクト FPS はタイムラインのグリッドそのもので、書き出し FPS とは
// 別物。UI が提示する選択肢の単一の置き場所を固定する。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class ProjectFrameRatesTests
{
    [Fact]
    public void Options_Are24_30_60_InOrder()
    {
        Assert.Equal(new[] { 24, 30, 60 }, ProjectFrameRates.Options.ToArray());
    }

    [Fact]
    public void IsSupported_OnlyForOptions()
    {
        Assert.True(ProjectFrameRates.IsSupported(24));
        Assert.True(ProjectFrameRates.IsSupported(30));
        Assert.True(ProjectFrameRates.IsSupported(60));
        Assert.False(ProjectFrameRates.IsSupported(25));
        Assert.False(ProjectFrameRates.IsSupported(120));
        Assert.False(ProjectFrameRates.IsSupported(0));
        Assert.False(ProjectFrameRates.IsSupported(-30));
    }
}
