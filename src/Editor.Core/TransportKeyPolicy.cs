// トランスポートキー（コマ送り・先頭/末尾・Space 再生切替）の振り分け判定。
// WPF の Slider は矢印キーを KeyDown イベントではなくクラス CommandBinding
// （キージャスチャ）で処理するため、KeyDown は Handled にならずウィンドウまで
// バブルする。バブル段階で判定すると「スライダーもフレームも動く」事故になる
// ので、判定は PreviewKeyDown（トンネル段階）で一元化し、その純粋な判定表を
// ここに切り出してテストで担保する。App 側はフォーカス要素とキーをこの分類へ
// 写すだけの薄い変換を担う。

namespace Editor.Core;

/// <summary>キーを受けた時点で、フォーカスがどの種類の要素にあるか。</summary>
public enum KeyFocusKind
{
    /// <summary>通常の場所（タイムライン・プレビュー・ボタン等）。トランスポートキーはウィンドウ側が受ける。</summary>
    Normal,

    /// <summary>テキスト入力欄。キー入力はすべて入力側に渡す（Space は文字入力）。</summary>
    TextInput,

    /// <summary>矢印・Home/End を自前で値変更に使うコントロール（Slider・ListBox 等）。そのコントロールだけがキーを受け、フレームは動かさない。</summary>
    NavigationKeyConsumer,

    /// <summary>ドロップダウン選択コントロール（ComboBox）。Space はドロップダウンを開く操作に使うため横取りしない。</summary>
    DropDown,

    /// <summary>Space で自らを切り替えるコントロール（CheckBox 等）。Space も矢印も横取りしない。</summary>
    ToggleSwitch
}

/// <summary>トランスポート判定の対象キー。</summary>
public enum TransportKey
{
    Left,
    Right,
    Home,
    End,
    Space,
    Other
}

/// <summary>トランスポートキーの判定結果（ウィンドウ側が取る行動）。</summary>
public enum TransportKeyAction
{
    /// <summary>ウィンドウ側では何もしない（フォーカス側のコントロールに任せる）。</summary>
    Ignore,
    StepBackward,
    StepForward,
    GoToStart,
    GoToEnd,
    TogglePlayPause
}

/// <summary>フォーカス種別 × キー → ウィンドウ側の行動の判定表。</summary>
public static class TransportKeyPolicy
{
    public static TransportKeyAction Decide(KeyFocusKind focus, TransportKey key)
    {
        switch (focus)
        {
            // 入力系コントロールにフォーカスがある間は、対象キーすべてを
            // コントロール側に渡す（横取りしない）。
            case KeyFocusKind.TextInput:
            case KeyFocusKind.DropDown:
            case KeyFocusKind.ToggleSwitch:
                return TransportKeyAction.Ignore;

            case KeyFocusKind.NavigationKeyConsumer:
                // 矢印・Home/End はコントロールの値変更に使うので渡す。
                // Space は従来どおり再生切替（スライダーは Space を使わない）。
                return key == TransportKey.Space
                    ? TransportKeyAction.TogglePlayPause
                    : TransportKeyAction.Ignore;

            default: // KeyFocusKind.Normal
                return key switch
                {
                    TransportKey.Left => TransportKeyAction.StepBackward,
                    TransportKey.Right => TransportKeyAction.StepForward,
                    TransportKey.Home => TransportKeyAction.GoToStart,
                    TransportKey.End => TransportKeyAction.GoToEnd,
                    TransportKey.Space => TransportKeyAction.TogglePlayPause,
                    _ => TransportKeyAction.Ignore
                };
        }
    }
}

/// <summary>
/// グリッド表示モードの「選択肢」としての扱い。ルーラー下段はフレーム／秒の
/// どちらのモードでも時間を表示し、スナップの拍候補は拍モードだけが使うため、
/// フレームと秒は表示・挙動が同一である。選択肢にフレームは出さず、保存値が
/// フレームのプロジェクトは「秒」が選ばれているものとして表示する。
/// 列挙型 GridMode 自体と保存形式は変えない（旧プロジェクト互換のため）。
/// </summary>
public static class GridModeSelection
{
    /// <summary>選択肢として提示するモード（この順で並べる）。</summary>
    public static IReadOnlyList<GridMode> Options { get; } =
        Array.AsReadOnly(new[] { GridMode.Second, GridMode.Beat });

    /// <summary>保存されているモードを、選択肢上の表示モードへ寄せる（フレーム→秒、それ以外はそのまま）。</summary>
    public static GridMode ForDisplay(GridMode mode)
        => mode == GridMode.Frame ? GridMode.Second : mode;
}
