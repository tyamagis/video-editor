// 歌詞の一括流し込みの設定ダイアログ。開始位置・間隔・長さ・空行スキップを入力する。
// 検証は LyricsImportOptions.Validate と同じ条件（開始位置は 0 以上、間隔・長さは 0 より大きい）。
// 不正な入力ではエラーを出してダイアログを開いたままにする。

using System.Globalization;
using System.Windows;
using Editor.Core;

namespace Editor.App;

public partial class LyricsImportDialog : Window
{
    private readonly bool _isLrc;

    public LyricsImportDialog(string fileName, double playheadSeconds, bool isLrc = false)
    {
        InitializeComponent();
        _isLrc = isLrc;
        FileNameText.Text = $"ファイル：{fileName}";
        StartBox.Text = playheadSeconds.ToString("F2", CultureInfo.InvariantCulture);
        IntervalBox.Text = "3";
        DurationBox.Text = "3";
        SkipEmptyCheck.IsChecked = true;
        if (isLrc)
        {
            // LRC はタイムスタンプで配置するため、開始位置・間隔・空行スキップは使わない。
            // 「1クリップの長さ」だけが最終行の長さとして使われる。
            StartBox.IsEnabled = false;
            IntervalBox.IsEnabled = false;
            SkipEmptyCheck.IsEnabled = false;
            NoteText.Text = "LRC形式です。各行はタイムスタンプの時刻に配置され、長さは次の行の開始までになります。「1クリップの長さ」は最終行の長さにだけ使われます。開始位置・配置間隔は使用しません。";
        }
    }

    /// <summary>入力された設定。OK で閉じたときだけ有効。</summary>
    public LyricsImportOptions Options { get; private set; } = new();

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLrc)
        {
            // LRC では長さ（最終行用）だけを検証する。
            if (!TryParseSeconds(DurationBox.Text, out var lrcDuration))
            {
                ShowError("1クリップの長さは数値（秒）で入力してください。");
                return;
            }
            if (lrcDuration <= 0)
            {
                ShowError("1クリップの長さは 0 より大きい秒数にしてください。");
                return;
            }
            Options = new LyricsImportOptions
            {
                StartSeconds = 0,
                IntervalSeconds = 3,
                ClipDurationSeconds = lrcDuration,
                SkipEmptyLines = true
            };
            DialogResult = true;
            return;
        }

        if (!TryParseSeconds(StartBox.Text, out var start))
        {
            ShowError("開始位置は数値（秒）で入力してください。");
            return;
        }
        if (start < 0)
        {
            ShowError("開始位置は 0 以上の秒数にしてください。");
            return;
        }
        if (!TryParseSeconds(IntervalBox.Text, out var interval))
        {
            ShowError("配置間隔は数値（秒）で入力してください。");
            return;
        }
        if (interval <= 0)
        {
            ShowError("配置間隔は 0 より大きい秒数にしてください。");
            return;
        }
        if (!TryParseSeconds(DurationBox.Text, out var duration))
        {
            ShowError("1クリップの長さは数値（秒）で入力してください。");
            return;
        }
        if (duration <= 0)
        {
            ShowError("1クリップの長さは 0 より大きい秒数にしてください。");
            return;
        }

        Options = new LyricsImportOptions
        {
            StartSeconds = start,
            IntervalSeconds = interval,
            ClipDurationSeconds = duration,
            SkipEmptyLines = SkipEmptyCheck.IsChecked == true
        };
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>
    /// 秒数をパースする。小数点は「.」で入力する（"," は桁区切りと解釈されて
    /// "3,5" が 35 になるのを防ぐため、InvariantCulture だけを使う）。
    /// </summary>
    private static bool TryParseSeconds(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value); // "NaN" / "Infinity" は数値として通ってしまうため弾く（Core の Validate と同じ条件）。

    private void ShowError(string message)
        => MessageBox.Show(this, message, "入力エラー", MessageBoxButton.OK, MessageBoxImage.Error);
}
