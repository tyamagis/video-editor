using System.Windows;
using Editor.Core;

namespace Editor.App;

/// <summary>
/// 単一クリップ書き出しの設定ダイアログ。ダッキングのトリガークリップを
/// 選ぶ（未指定＝ダッキングなし）。解像度・fps等の書き出し設定は、この後の
/// ExportDialog（全体ミックス書き出しと共通）が担う。
/// </summary>
public partial class SingleClipExportDialog : Window
{
    /// <summary>トリガー候補の表示項目（Clip が null は「ダッキングなし」）。</summary>
    public sealed record TriggerOption(string Label, Clip? Clip);

    public SingleClipExportDialog(
        string targetClipName, IReadOnlyList<(Clip Clip, string Label)> candidates)
    {
        InitializeComponent();
        TargetClipText.Text = targetClipName;
        var options = new List<TriggerOption> { new("ダッキングなし", null) };
        options.AddRange(candidates.Select(c => new TriggerOption(c.Label, c.Clip)));
        TriggerCombo.ItemsSource = options;
        TriggerCombo.SelectedIndex = 0;
    }

    /// <summary>選択されたトリガークリップ（ダッキングなしのときは null）。</summary>
    public Clip? SelectedTrigger => (TriggerCombo.SelectedItem as TriggerOption)?.Clip;

    private void OkButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
