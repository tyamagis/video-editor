// トランスポートキー判定表のテスト（run 4 実機確認の指摘：スライダーに
// フォーカスした状態で矢印を押すとスライダーとフレームが両方動いた）。
// WPF の Slider は矢印を KeyDown イベントではなくクラス CommandBinding
// （キージャスチャ）で処理し KeyDown を Handled にしないため、バブル段階の
// 判定では二重に効く。判定を PreviewKeyDown へ寄せ、その純粋な判定表を
// ここで全数担保する（App 側はフォーカス要素とキーの分類への写像だけ）。

using Editor.Core;
using Xunit;

namespace Editor.Tests;

public sealed class TransportKeyPolicyTests
{
    // ---- 通常フォーカス（タイムライン等）：トランスポートキーはウィンドウ側が受ける ----

    [Theory]
    [InlineData(TransportKey.Left, TransportKeyAction.StepBackward)]
    [InlineData(TransportKey.Right, TransportKeyAction.StepForward)]
    [InlineData(TransportKey.Home, TransportKeyAction.GoToStart)]
    [InlineData(TransportKey.End, TransportKeyAction.GoToEnd)]
    [InlineData(TransportKey.Space, TransportKeyAction.TogglePlayPause)]
    [InlineData(TransportKey.Other, TransportKeyAction.Ignore)]
    public void NormalFocus_TransportKeysAct(TransportKey key, TransportKeyAction expected)
        => Assert.Equal(expected, TransportKeyPolicy.Decide(KeyFocusKind.Normal, key));

    // ---- スライダー等の入力コントロール：矢印・Home/End はコントロール側だけが受ける ----

    [Theory]
    [InlineData(TransportKey.Left)]
    [InlineData(TransportKey.Right)]
    [InlineData(TransportKey.Home)]
    [InlineData(TransportKey.End)]
    [InlineData(TransportKey.Other)]
    public void NavigationConsumerFocus_NavigationKeysAreLeftToTheControl(TransportKey key)
        => Assert.Equal(TransportKeyAction.Ignore,
            TransportKeyPolicy.Decide(KeyFocusKind.NavigationKeyConsumer, key));

    [Fact]
    public void NavigationConsumerFocus_SpaceStillTogglesPlayPause()
        => Assert.Equal(TransportKeyAction.TogglePlayPause,
            TransportKeyPolicy.Decide(KeyFocusKind.NavigationKeyConsumer, TransportKey.Space));

    // ---- テキスト入力：Space を含めすべて入力側（Space は文字入力のまま） ----

    [Theory]
    [InlineData(TransportKey.Left)]
    [InlineData(TransportKey.Right)]
    [InlineData(TransportKey.Home)]
    [InlineData(TransportKey.End)]
    [InlineData(TransportKey.Space)]
    [InlineData(TransportKey.Other)]
    public void TextInputFocus_EverythingIsIgnored(TransportKey key)
        => Assert.Equal(TransportKeyAction.Ignore,
            TransportKeyPolicy.Decide(KeyFocusKind.TextInput, key));

    // ---- コンボボックス：Space はドロップダウンを開く操作。矢印も横取りしない ----

    [Theory]
    [InlineData(TransportKey.Left)]
    [InlineData(TransportKey.Right)]
    [InlineData(TransportKey.Home)]
    [InlineData(TransportKey.End)]
    [InlineData(TransportKey.Space)]
    [InlineData(TransportKey.Other)]
    public void DropDownFocus_EverythingIsIgnored(TransportKey key)
        => Assert.Equal(TransportKeyAction.Ignore,
            TransportKeyPolicy.Decide(KeyFocusKind.DropDown, key));

    // ---- チェックボックス：Space はチェック切り替えそのもの。矢印も横取りしない ----

    [Theory]
    [InlineData(TransportKey.Left)]
    [InlineData(TransportKey.Right)]
    [InlineData(TransportKey.Home)]
    [InlineData(TransportKey.End)]
    [InlineData(TransportKey.Space)]
    [InlineData(TransportKey.Other)]
    public void ToggleSwitchFocus_EverythingIsIgnored(TransportKey key)
        => Assert.Equal(TransportKeyAction.Ignore,
            TransportKeyPolicy.Decide(KeyFocusKind.ToggleSwitch, key));

    // ---- 全数表：どの組み合わせでも「フレーム系アクション」が入力系フォーカスで出ないこと ----

    [Fact]
    public void InputFocuses_NeverProduceFrameActions()
    {
        var inputFocuses = new[]
        {
            KeyFocusKind.TextInput, KeyFocusKind.NavigationKeyConsumer,
            KeyFocusKind.DropDown, KeyFocusKind.ToggleSwitch
        };
        var frameActions = new[]
        {
            TransportKeyAction.StepBackward, TransportKeyAction.StepForward,
            TransportKeyAction.GoToStart, TransportKeyAction.GoToEnd
        };
        foreach (var focus in inputFocuses)
        foreach (var key in Enum.GetValues<TransportKey>())
            Assert.DoesNotContain(TransportKeyPolicy.Decide(focus, key), frameActions);
    }
}
