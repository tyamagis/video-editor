// タイムライン表示・操作（設計プラン 6章）。
// WPF のカスタムコントロールとして自作し、描画は SkiaSharp で行う。
// グリッド（フレーム／秒／拍）、波形表示の切替、クリップの移動・
// トリミング、再生ヘッドへのシークをここで扱う。
// 位置はすべてプロジェクトフレームで扱い、ピクセル換算は PixelsPerFrame。
// ルーラーは2段：主軸は常にフレーム番号、下段に時間または拍子を表示する。

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Editor.Audio;
using Editor.Core;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace Editor.App.Controls;

public partial class TimelineControl : UserControl
{
    // ---- ダークテーマのパレット（Themes/DarkTheme.xaml と共有する値）----
    // 描画は SkiaSharp のため、テーマ辞書のブラシから色を取り出して SKColor 化し、
    // 静的フィールドに一度だけキャッシュする（毎フレームの辞書引きはしない）。
    // 辞書が無い／対象キーがブラシでない場合は16進フォールバックを使う。
    private static SKColor ThemeColor(string key, byte r, byte g, byte b)
    {
        try
        {
            if (Application.Current?.Resources[key] is SolidColorBrush brush)
            {
                var c = brush.Color;
                return new SKColor(c.R, c.G, c.B);
            }
        }
        catch
        {
            // デザイナ等、Application が無い環境ではフォールバックを使う。
        }
        return new SKColor(r, g, b);
    }

    private static readonly SKColor ColorBackground = ThemeColor("AppBackground", 0x17, 0x18, 0x1A);
    private static readonly SKColor ColorPanel = ThemeColor("PanelBackground", 0x1F, 0x20, 0x23);
    private static readonly SKColor ColorBorder = ThemeColor("ControlBorder", 0x3A, 0x3C, 0x40);
    private static readonly SKColor ColorForeground = ThemeColor("AppForeground", 0xF2, 0xF2, 0xF2);
    private static readonly SKColor ColorMuted = ThemeColor("MutedForeground", 0xB4, 0xB6, 0xB8);
    private static readonly SKColor ColorAccent = ThemeColor("AccentBrush", 0xFF, 0x2E, 0x7E);

    // 辞書にキーが無い補助色はここで一元定義する（DarkTheme.xaml のパレット値と一致させる）。
    private static readonly SKColor ColorStrongBorder = new(0x4B, 0x4D, 0x52);
    private static readonly SKColor ColorDisabledText = new(0x6E, 0x70, 0x73);
    private static readonly SKColor ColorAccentHover = new(0xFF, 0x5C, 0x99);
    private static readonly SKColor ColorSelectionFill = new(0x4E, 0x24, 0x36);
    private static readonly SKColor ColorGridMinor = new(0x2A, 0x2B, 0x2F);
    private static readonly SKColor ColorWaveform = new(0xA8, 0xC8, 0xDC);

    // クリップ種別ごとの塗り（暗背景で判別できるよう彩度を落とした暗色。同系色は従来色の色相を維持）。
    private static readonly SKColor ColorClipVideo = new(0x33, 0x56, 0x6E);
    private static readonly SKColor ColorClipAudio = new(0x2A, 0x5E, 0x4A);
    private static readonly SKColor ColorClipText = new(0x66, 0x51, 0x2A);
    private static readonly SKColor ColorClipImage = new(0x4E, 0x44, 0x70);
    private static readonly SKColor ColorClipVisualization = new(0x5E, 0x33, 0x50);
    private static readonly SKColor ColorClipSolidColor = new(0x5E, 0x5A, 0x33);
    private static readonly SKColor ColorClipOther = new(0x48, 0x48, 0x48);

    /// <summary>ルーラーの高さ。2段構成（上段：フレーム番号、下段：時間／拍子）のため 40。</summary>
    private const float HeaderHeight = 40f;

    /// <summary>ルーラー上段（フレーム番号ラベル）のベースライン Y。</summary>
    private const float RulerFrameBaseline = 15f;

    /// <summary>ルーラー下段（時間／拍子ラベル）のベースライン Y。</summary>
    private const float RulerSubBaseline = 34f;
    private const float TrackHeight = 64f;
    private const float TrackGap = 4f;

    // 日本語（「小節」など）が□で表示されないよう、日本語対応フォントを使う。
    private static readonly SKTypeface JapaneseTypeface =
        SKTypeface.FromFamilyName("Yu Gothic UI") ?? SKTypeface.Default;

    private readonly Dictionary<Clip, SKRect> _clipRects = new();

    private enum DragMode { None, Move, Trim, TrimStart, Seek, Marker, ExportIn, ExportOut }
    private DragMode _dragMode = DragMode.None;
    private Clip? _dragClip;
    private Marker? _dragMarker;
    private double _dragOffsetX;

    /// <summary>スナップ閾値（ピクセル）。フレームへの換算は SnapToleranceFrames（ズームに連動する）。</summary>
    private const double SnapThresholdPixels = 8.0;

    /// <summary>ドラッグ開始時点のクリップ状態（ドラッグ対象とそのグループ全員）。ドラッグ中はこの原点から計算し直すため、行き過ぎて戻す操作も正しく効く。</summary>
    private readonly Dictionary<Clip, (long Start, long Duration, long InPoint)> _dragOrigins = new();

    /// <summary>ドラッグ開始時点の全クリップの開始フレーム（リップルトリミングで後続を原点から計算し直すため）。</summary>
    private readonly Dictionary<Clip, long> _dragAllStarts = new();

    /// <summary>スナップ閾値（フレーム）＝ 8px ÷ ズーム。</summary>
    private double SnapToleranceFrames => SnapThresholdPixels / Math.Max(0.1, PixelsPerFrame);

    private Clip? _selectedClip;

    /// <summary>選択中クリップ（描画で強調する）。MainWindow が ViewModel と同期する。</summary>
    public Clip? SelectedClip
    {
        get => _selectedClip;
        set { _selectedClip = value; InvalidateTimeline(); }
    }

    private IReadOnlyCollection<Clip> _multiSelectedClips = Array.Empty<Clip>();

    /// <summary>複数選択中のクリップ（Ctrl+クリック。グループ化の対象）。MainWindow が ViewModel と同期する。</summary>
    public IReadOnlyCollection<Clip> MultiSelectedClips
    {
        get => _multiSelectedClips;
        set { _multiSelectedClips = value ?? Array.Empty<Clip>(); InvalidateTimeline(); }
    }

    /// <summary>このドラッグでアンドゥ用の合図を出したか（1回のドラッグで1回だけ出す）。</summary>
    private bool _editSnapshotTaken;

    private GridMode _gridMode = GridMode.Frame;
    private bool _showWaveform = true;

    private EditorProject? _project;
    private long _playheadFrame;
    private double _pixelsPerFrame = TimelineViewport.DefaultPixelsPerFrame;
    private double _scrollOffsetFrames;
    private bool _followPlayhead = true;
    private bool _syncingZoomSlider;
    private bool _syncingScrollBar;
    private bool _syncingFollowBox;

    public TimelineControl()
    {
        InitializeComponent();
        // 表示幅が変わると見えるフレーム数が変わるため、スクロール範囲を
        // 計算し直し、オフセットを範囲内へ戻す。
        TimelineElement.SizeChanged += (_, _) =>
        {
            UpdateScrollBar();
            SetScrollOffsetFrames(_scrollOffsetFrames);
        };
        // ズームスライダーの初期位置を既定ズームに正確に合わせる
        // （XAML の初期値 0.75 は概算のため）。
        _pixelsPerFrame = TimelineViewport.DefaultPixelsPerFrame;
        SyncZoomSlider();
    }

    public EditorProject? Project
    {
        get => _project;
        set
        {
            if (ReferenceEquals(_project, value))
            {
                // 同じプロジェクトの再通知（編集のたびに届く）では表示位置を
                // 動かさず、内容の長さに合わせてスクロール範囲だけ更新する。
                UpdateScrollBar();
                return;
            }
            _project = value;
            _scrollOffsetFrames = 0;
            UpdateScrollBar();
            InvalidateTimeline();
        }
    }

    /// <summary>
    /// 再生ヘッド位置（プロジェクトフレーム）。追従が有効なとき、ヘッドが
    /// 画面外へ出たら表示を寄せる（計算は Core の TimelineViewport）。
    /// </summary>
    public long PlayheadFrame
    {
        get => _playheadFrame;
        set
        {
            _playheadFrame = value;
            if (_followPlayhead)
                EnsurePlayheadVisible();
        }
    }

    /// <summary>ズーム（1フレームあたりのピクセル数）。範囲は TimelineViewport の [下限, 上限] へ丸める。</summary>
    public double PixelsPerFrame
    {
        get => _pixelsPerFrame;
        set
        {
            var clamped = TimelineViewport.ClampPixelsPerFrame(value);
            if (Math.Abs(clamped - _pixelsPerFrame) < 1e-12)
                return;
            _pixelsPerFrame = clamped;
            SyncZoomSlider();
            UpdateScrollBar();
            // ズームで表示範囲が変わるため、オフセットを範囲内へ戻す。
            SetScrollOffsetFrames(_scrollOffsetFrames);
        }
    }

    /// <summary>横スクロールのオフセット（フレーム、実数）。0 がプロジェクト先頭。</summary>
    public double ScrollOffsetFrames => _scrollOffsetFrames;

    /// <summary>
    /// 再生ヘッド追従の有効・無効。オフのときは自動スクロールを一切しない。
    /// ヘッダーのチェックボックスと表示メニューはこのプロパティを共有する。
    /// </summary>
    public bool FollowPlayhead
    {
        get => _followPlayhead;
        set
        {
            _followPlayhead = value;
            if (FollowBox is not null && FollowBox.IsChecked != value)
            {
                _syncingFollowBox = true;
                FollowBox.IsChecked = value;
                _syncingFollowBox = false;
            }
            if (value)
                EnsurePlayheadVisible();
        }
    }

    /// <summary>表示に使う内容の長さ（フレーム）。ルーラーの最小表示（10秒）と揃える。</summary>
    private long ContentFrames => Project is null
        ? 0
        : Math.Max(Project.DurationFrames, 10L * FrameTime.EffectiveFrameRate(Project.FrameRate));

    /// <summary>タイムライン本体の表示幅（px）。レイアウト前は 0。</summary>
    private double ViewportWidthPx => TimelineElement?.ActualWidth ?? 0;

    /// <summary>フレーム位置の画面 X 座標（スクロールオフセットを差し引く）。</summary>
    private float XAtFrame(double frame)
        => (float)((frame - _scrollOffsetFrames) * _pixelsPerFrame);

    /// <summary>画面 X 座標のフレーム位置（実数、スクロールオフセットを含む）。</summary>
    private double FrameAtX(double x)
        => _scrollOffsetFrames + x / Math.Max(0.1, _pixelsPerFrame);

    /// <summary>ピクセル位置を最も近いフレームにする。</summary>
    private long FrameAtPixel(double x)
        => Math.Max(0, (long)Math.Round(FrameAtX(x), MidpointRounding.AwayFromZero));

    /// <summary>スクロールオフセットを設定する（範囲への丸めは Core の TimelineViewport）。</summary>
    private void SetScrollOffsetFrames(double offsetFrames)
    {
        var clamped = TimelineViewport.ClampScrollOffsetFrames(
            offsetFrames, ContentFrames, ViewportWidthPx, _pixelsPerFrame);
        var changed = Math.Abs(clamped - _scrollOffsetFrames) > 1e-9;
        _scrollOffsetFrames = clamped;
        SyncScrollBarValue();
        if (changed)
            InvalidateTimeline();
    }

    /// <summary>スクロールバーの範囲とつまみの大きさを、今の表示範囲に合わせる。</summary>
    private void UpdateScrollBar()
    {
        if (TimelineScrollBar is null || TimelineElement is null)
            return;
        var visible = TimelineViewport.VisibleFrames(ViewportWidthPx, _pixelsPerFrame);
        var maxOffset = TimelineViewport.MaxScrollOffsetFrames(ContentFrames, ViewportWidthPx, _pixelsPerFrame);
        _syncingScrollBar = true;
        try
        {
            TimelineScrollBar.ViewportSize = visible;
            // つまみの大きさが「表示幅 ÷ 内容全体」に見えるよう、Maximum は
            // 「最大オフセット＋表示フレーム数」に置く。Value 自体は
            // SetScrollOffsetFrames が最大オフセットまでに丸める。
            TimelineScrollBar.Maximum = maxOffset + visible;
            TimelineScrollBar.LargeChange = Math.Max(1, visible);
            TimelineScrollBar.SmallChange = 1;
            TimelineScrollBar.Value = _scrollOffsetFrames;
        }
        finally
        {
            _syncingScrollBar = false;
        }
    }

    private void SyncScrollBarValue()
    {
        if (TimelineScrollBar is null)
            return;
        _syncingScrollBar = true;
        TimelineScrollBar.Value = _scrollOffsetFrames;
        _syncingScrollBar = false;
    }

    private void SyncZoomSlider()
    {
        if (ZoomSlider is null)
            return;
        _syncingZoomSlider = true;
        ZoomSlider.Value = TimelineViewport.SliderValueFromPixelsPerFrame(_pixelsPerFrame);
        _syncingZoomSlider = false;
    }

    /// <summary>再生ヘッドが見える範囲に入るよう、必要なら最小限だけスクロールする。</summary>
    private void EnsurePlayheadVisible()
    {
        if (Project is null)
            return;
        var newOffset = TimelineViewport.EnsureFrameVisible(
            _scrollOffsetFrames, _playheadFrame, ViewportWidthPx, _pixelsPerFrame);
        if (Math.Abs(newOffset - _scrollOffsetFrames) > 1e-9)
            SetScrollOffsetFrames(newOffset);
    }

    /// <summary>プロジェクト全体が画面に収まるようズームアウトし、先頭へ戻す（全体表示ボタン・表示メニュー）。</summary>
    public void FitToView()
    {
        if (Project is null)
            return;
        PixelsPerFrame = TimelineViewport.FitPixelsPerFrame(ContentFrames, ViewportWidthPx);
        SetScrollOffsetFrames(0);
        InvalidateTimeline();
    }

    private Marker? _selectedMarker;

    /// <summary>選択中のマーカー（ルーラーでクリックしたもの・一覧で選んだもの）。選択中は目立つ色で描く。</summary>
    public Marker? SelectedMarker
    {
        get => _selectedMarker;
        set
        {
            _selectedMarker = value;
            InvalidateTimeline();
        }
    }

    private BeatMap? _detectedBeatMap;

    /// <summary>
    /// 検出済みのビートマップ（BPM自動検出・波形検出の結果。タイムライン時刻）。
    /// 設定されているとき、拍グリッド表示は BPM からの算出ではなくこの拍時刻を描く。
    /// </summary>
    public BeatMap? DetectedBeatMap
    {
        get => _detectedBeatMap;
        set
        {
            _detectedBeatMap = value;
            InvalidateTimeline();
        }
    }

    /// <summary>クリップ → 波形データ。MainWindow が ViewModel 経由で渡す。</summary>
    public Func<Clip, WaveformData?>? WaveformProvider { get; set; }

    /// <summary>GridMode の setter がコンボの選択を同期している最中か（SelectionChanged の再入防止）。</summary>
    private bool _syncingGridModeBox;

    public GridMode GridMode
    {
        get => _gridMode;
        set
        {
            _gridMode = value;
            if (GridModeBox is not null)
            {
                // 選択肢にフレームは無い（秒と表示・挙動が同一のため）。保存値が
                // フレームのときは「秒」が選ばれているものとして表示する。
                var displayTag = GridModeSelection.ForDisplay(value).ToString();
                _syncingGridModeBox = true;
                try
                {
                    foreach (var obj in GridModeBox.Items)
                    {
                        if (obj is ComboBoxItem item && item.Tag?.ToString() == displayTag)
                        {
                            GridModeBox.SelectedItem = item;
                            break;
                        }
                    }
                }
                finally
                {
                    _syncingGridModeBox = false;
                }
            }
            InvalidateTimeline();
        }
    }

    public bool ShowWaveform
    {
        get => _showWaveform;
        set
        {
            _showWaveform = value;
            if (ShowWaveformBox is not null)
                ShowWaveformBox.IsChecked = value;
            InvalidateTimeline();
        }
    }

    /// <summary>
    /// スナップの有効・無効（メインメニュー等の外側から切り替えるための公開窓口）。
    /// 実体はヘッダーのスナップチェックボックスで、ドラッグ処理がその値を直接読む。
    /// </summary>
    public bool SnapEnabled
    {
        get => SnapBox?.IsChecked ?? true;
        set
        {
            if (SnapBox is not null)
                SnapBox.IsChecked = value;
        }
    }

    /// <summary>素材がタイムラインにドロップされた（パスとドロップ位置のフレーム・行）。TrackIndex はドロップした行（トラックのインデックス）。特定できなければ null。</summary>
    public sealed record MediaDropInfo(string SourcePath, long Frame, int? TrackIndex = null);

    /// <summary>素材プールから素材がドロップされた。</summary>
    public event EventHandler<MediaDropInfo>? MediaDropped;

    /// <summary>Explorer からファイルがドロップされた（段階A・A2）。</summary>
    public sealed record FileDropInfo(IReadOnlyList<string> Paths, long Frame, int? TrackIndex);

    /// <summary>Explorer からファイルがドロップされた。未登録ファイルの読み込みと配置は ViewModel 側が行う。</summary>
    public event EventHandler<FileDropInfo>? FilesDropped;

    /// <summary>トラック追加ボタンが押された（引数は追加するトラック種別）。</summary>
    public event EventHandler<TrackKind>? AddTrackRequested;

    private static SKPaint CreateTextPaint(float textSize, SKColor color) => new()
    {
        Color = color,
        TextSize = textSize,
        IsAntialias = true,
        Typeface = JapaneseTypeface
    };

    /// <summary>再生ヘッドの移動要求（フレーム）。</summary>
    public event EventHandler<long>? SeekRequested;
    /// <summary>シークのドラッグ（またはクリック）が終わった。音声の再開などに使う。</summary>
    public event EventHandler? SeekDragFinished;
    /// <summary>クリップがクリックされた。</summary>
    public event EventHandler<Clip>? ClipSelected;
    /// <summary>クリップが Ctrl+クリックされた（複数選択の切り替え。グループ化用）。</summary>
    public event EventHandler<Clip>? ClipToggleRequested;
    /// <summary>マーカーがルーラー上でクリックされた（選択する）。</summary>
    public event EventHandler<Marker>? MarkerSelected;

    /// <summary>書き出し範囲の開始ハンドル（ルーラーの三角）がドラッグされた（引数はフレーム）。</summary>
    public event EventHandler<long>? ExportInDragged;

    /// <summary>書き出し範囲の終了ハンドル（ルーラーの三角）がドラッグされた（引数はフレーム）。</summary>
    public event EventHandler<long>? ExportOutDragged;
    /// <summary>マーカー追加ボタンが押された。</summary>
    public event EventHandler? AddMarkerRequested;
    /// <summary>前のマーカーボタンが押された。</summary>
    public event EventHandler? PreviousMarkerRequested;
    /// <summary>次のマーカーボタンが押された。</summary>
    public event EventHandler? NextMarkerRequested;
    public event EventHandler? SplitRequested;
    /// <summary>ドラッグなどの編集が終わった。</summary>
    public event EventHandler? TimelineChanged;
    /// <summary>クリップの移動・トリミングが実際に始まった（ドラッグの最初の動き）。アンドゥ用スナップショットを取る合図。</summary>
    public event EventHandler? EditStarted;
    public event EventHandler? GridModeChanged;
    public event EventHandler? ShowWaveformChanged;

    /// <summary>
    /// 再描画要求。XAML読み込み中は GridModeBox 等のイベントが先に発火し、
    /// TimelineElement がまだ null の場合があるため、null 条件で呼ぶ。
    /// </summary>
    public void InvalidateTimeline() => TimelineElement?.InvalidateVisual();

    private void GridModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // setter からの同同期中は、イベントもフォーカス移動も起こさない。
        if (_syncingGridModeBox)
            return;
        if (GridModeBox.SelectedItem is ComboBoxItem item
            && Enum.TryParse<GridMode>(item.Tag?.ToString(), out var mode))
        {
            _gridMode = mode;
            GridModeChanged?.Invoke(this, EventArgs.Empty);
            InvalidateTimeline();
            ReturnFocusToTimeline();
        }
    }

    /// <summary>ドロップダウンを閉じたら（選択が変わらなくても）フォーカスをタイムラインへ戻す。</summary>
    private void GridModeBox_DropDownClosed(object? sender, EventArgs e) => ReturnFocusToTimeline();

    /// <summary>
    /// グリッド選択後、フォーカスがコンボに残ると Space（再生切替）や矢印
    /// （コマ送り）がコンボ側に取られてしまうため、コンボがキーボードフォーカスを
    /// 持っているときはタイムライン本体へ戻す。プログラムからの同期や
    /// マウス操作の途中など、コンボがフォーカスを持っていないときは何もしない。
    /// </summary>
    private void ReturnFocusToTimeline()
    {
        if (GridModeBox is not null && GridModeBox.IsKeyboardFocusWithin)
            TimelineElement?.Focus();
    }

    private void ShowWaveformBox_Changed(object sender, RoutedEventArgs e)
    {
        _showWaveform = ShowWaveformBox.IsChecked == true;
        ShowWaveformChanged?.Invoke(this, EventArgs.Empty);
        InvalidateTimeline();
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // スライダーは対数スケール（0〜1）。ズームへの変換は Core に寄せる。
        if (_syncingZoomSlider)
            return;
        PixelsPerFrame = TimelineViewport.PixelsPerFrameFromSliderValue(e.NewValue);
        InvalidateTimeline();
    }

    private void FitViewButton_Click(object sender, RoutedEventArgs e) => FitToView();

    private void FollowBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingFollowBox)
            return;
        FollowPlayhead = FollowBox.IsChecked == true;
    }

    private void TimelineScrollBar_Scroll(object sender, ScrollEventArgs e)
    {
        if (_syncingScrollBar)
            return;
        SetScrollOffsetFrames(e.NewValue);
        // スクロールが終わったらフォーカスをタイムラインへ戻す。バーに
        // フォーカスが残ると、Space（再生切替）や矢印がバー側に取られて
        // しまうため（グリッドコンボのフォーカス対策と同じ理由）。
        if (e.ScrollEventType == ScrollEventType.EndScroll)
            TimelineElement.Focus();
    }

    /// <summary>
    /// ホイールは横スクロール。Ctrl+ホイールはカーソル下のフレームを
    /// 固定したまま拡縮する（どちらも計算は Core の TimelineViewport）。
    /// </summary>
    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Project is null)
            return;
        var pos = e.GetPosition(TimelineElement);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var factor = e.Delta > 0 ? 1.2 : 1.0 / 1.2;
            var newZoom = TimelineViewport.ClampPixelsPerFrame(_pixelsPerFrame * factor);
            var newOffset = TimelineViewport.ZoomAtPoint(_pixelsPerFrame, newZoom, _scrollOffsetFrames, pos.X);
            PixelsPerFrame = newZoom;
            SetScrollOffsetFrames(newOffset);
        }
        else
        {
            SetScrollOffsetFrames(TimelineViewport.WheelScrollOffsetFrames(
                _scrollOffsetFrames, e.Delta, ContentFrames, ViewportWidthPx, _pixelsPerFrame));
        }
        e.Handled = true;
    }

    private void TimelineControl_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.StringFormat)
            || e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void TimelineControl_Drop(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(TimelineElement);
        // Explorer からのファイルドロップ（段階A・A2）。FileDrop を StringFormat より
        // 先に判定する（Explorer のドラッグはテキスト表現も持ち得るため）。
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            FilesDropped?.Invoke(this, new FileDropInfo(
                files, FrameAtPixel(pos.X), TrackIndexAtPosition(pos.Y)));
            return;
        }
        if (!e.Data.GetDataPresent(DataFormats.StringFormat))
            return;
        if (e.Data.GetData(DataFormats.StringFormat) is not string path)
            return;
        MediaDropped?.Invoke(this, new MediaDropInfo(path, FrameAtPixel(pos.X), TrackIndexAtPosition(pos.Y)));
    }

    /// <summary>Y座標からドロップ先の行（トラックのインデックス）を求める。判定は Core の TimelineDropTarget に寄せる。</summary>
    private int? TrackIndexAtPosition(double y)
        => Project is null
            ? null
            : TimelineDropTarget.TrackIndexAtY(y, HeaderHeight, TrackHeight, TrackGap, Project.Tracks.Count);

    private void AddVideoTrackButton_Click(object sender, RoutedEventArgs e)
        => AddTrackRequested?.Invoke(this, TrackKind.Video);

    private void AddAudioTrackButton_Click(object sender, RoutedEventArgs e)
        => AddTrackRequested?.Invoke(this, TrackKind.Audio);

    private void AddTextTrackButton_Click(object sender, RoutedEventArgs e)
        => AddTrackRequested?.Invoke(this, TrackKind.Text);

    private void SplitButton_Click(object sender, RoutedEventArgs e)
        => SplitRequested?.Invoke(this, EventArgs.Empty);

    private void AddMarkerButton_Click(object sender, RoutedEventArgs e)
        => AddMarkerRequested?.Invoke(this, EventArgs.Empty);

    private void PrevMarkerButton_Click(object sender, RoutedEventArgs e)
        => PreviousMarkerRequested?.Invoke(this, EventArgs.Empty);

    private void NextMarkerButton_Click(object sender, RoutedEventArgs e)
        => NextMarkerRequested?.Invoke(this, EventArgs.Empty);

    private void OnPaintSurface(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        var info = e.Info;
        canvas.Clear(ColorBackground);

        if (Project is null)
        {
            using var emptyPaint = CreateTextPaint(14, ColorMuted);
            canvas.DrawText("プロジェクトがありません", 12, 32, emptyPaint);
            return;
        }

        _clipRects.Clear();
        DrawRuler(canvas, info.Width);
        DrawTracks(canvas, info.Width);
        DrawTransitions(canvas);
        DrawExportRange(canvas, info.Width, info.Height);
        DrawMarkers(canvas, info.Width, info.Height);
        DrawPlayhead(canvas, info.Height);
    }

    /// <summary>トランジション区間を描く。境界を中心に前後 D/2 ずつの範囲を薄く色付けし、境界に線を引く。</summary>
    private void DrawTransitions(SKCanvas canvas)
    {
        if (Project is null)
            return;

        using var zonePaint = new SKPaint { Color = ColorSelectionFill.WithAlpha(70) };
        using var linePaint = new SKPaint { Color = ColorMuted, StrokeWidth = 2, IsAntialias = true };

        for (var i = 0; i < Project.Tracks.Count; i++)
        {
            var track = Project.Tracks[i];
            var y = HeaderHeight + i * (TrackHeight + TrackGap);
            var clips = track.Clips.OrderBy(c => c.StartFrame).ToList();
            for (var j = 1; j < clips.Count; j++)
            {
                var clip = clips[j];
                if (clip.TransitionKind != TransitionKind.Dissolve)
                    continue;
                var prev = clips[j - 1];
                var duration = TimelineEvaluator.GetEffectiveTransitionDuration(prev, clip);
                if (duration <= 0)
                    continue; // 隣り合っていない等、適用されない。
                var x0 = XAtFrame(clip.StartFrame - duration / 2.0);
                var x1 = XAtFrame(clip.StartFrame + duration / 2.0);
                canvas.DrawRect(new SKRect(x0, y + 4, x1, y + TrackHeight - 4), zonePaint);
                var bx = XAtFrame(clip.StartFrame);
                canvas.DrawLine(bx, y + 4, bx, y + TrackHeight - 4, linePaint);
            }
        }
    }

    /// <summary>
    /// 書き出し範囲を描く。範囲外を暗くし、範囲内を薄く染め、In/Out に線を引く。
    /// 全体のときは描かない。In/Out の線は再生ヘッド（アクセント・幅2）と
    /// 見分けられるよう細く・薄くし、ルーラーには掴める三角ハンドルを描く。
    /// </summary>
    private void DrawExportRange(SKCanvas canvas, int width, float height)
    {
        if (Project is null)
            return;
        var start = Project.EffectiveExportInFrame;
        var end = Project.EffectiveExportOutFrame;
        if (start <= 0 && end >= Project.DurationFrames)
            return; // 全体が範囲のときは描かない。
        if (end <= start)
            return;

        // ジオメトリはスクロール無しの座標系で計算し、スクロール分だけ
        // 全体を左へずらして描く（幅はオフセットに依らない）。
        var offsetPx = (float)(_scrollOffsetFrames * PixelsPerFrame);
        var x0 = ExportRangeGeometry.StartX(start, PixelsPerFrame) - offsetPx;
        var x1 = ExportRangeGeometry.EndX(end, PixelsPerFrame) - offsetPx;
        using var dimPaint = new SKPaint { Color = SKColors.Black.WithAlpha(90) };
        if (x0 > 0)
            canvas.DrawRect(0, 0, x0, height, dimPaint);
        if (x1 < width)
            canvas.DrawRect(x1, 0, width - x1, height, dimPaint);
        // 範囲内は選択色で薄く染める。矩形の第3引数は幅（右端ではない）——
        // 座標計算は ExportRangeGeometry.FillRect に寄せてテストで担保する。
        using var rangePaint = new SKPaint { Color = ColorSelectionFill.WithAlpha(64) };
        var (fillX, fillWidth) = ExportRangeGeometry.FillRect(start, end, PixelsPerFrame);
        canvas.DrawRect(fillX - offsetPx, 0, fillWidth, height, rangePaint);

        // In/Out の線は再生ヘッドより細く・薄く引く（ヘッドは幅2・不透明）。
        using var linePaint = new SKPaint
        {
            Color = ColorAccent.WithAlpha(150),
            StrokeWidth = 1,
            IsAntialias = true
        };
        canvas.DrawLine(x0, 0, x0, height, linePaint);
        canvas.DrawLine(x1, 0, x1, height, linePaint);

        // ルーラーの三角ハンドル（マーカー旗と同じ形）。ドラッグ中は濃くする。
        DrawRangeHandle(canvas, x0, _dragMode == DragMode.ExportIn);
        DrawRangeHandle(canvas, x1, _dragMode == DragMode.ExportOut);
    }

    /// <summary>書き出し範囲の三角ハンドルを1つ描く。</summary>
    private void DrawRangeHandle(SKCanvas canvas, float centerX, bool active)
    {
        using var paint = new SKPaint
        {
            Color = active ? ColorAccent : ColorAccentHover,
            IsAntialias = true
        };
        using var path = new SKPath();
        var points = ExportRangeGeometry.TrianglePoints(centerX);
        path.MoveTo(points[0].X, points[0].Y);
        path.LineTo(points[1].X, points[1].Y);
        path.LineTo(points[2].X, points[2].Y);
        path.Close();
        canvas.DrawPath(path, paint);
    }

    /// <summary>
    /// 書き出し範囲のハンドルが表示されているか（全体が範囲のときは表示されない。
    /// DrawExportRange の早期 return と同じ条件）。ドラッグの当たり判定に使う。
    /// </summary>
    private bool IsExportRangeVisible(out long start, out long end)
    {
        start = 0;
        end = 0;
        if (Project is null)
            return false;
        start = Project.EffectiveExportInFrame;
        end = Project.EffectiveExportOutFrame;
        if (start <= 0 && end >= Project.DurationFrames)
            return false;
        return end > start;
    }

    /// <summary>
    /// ルーラーを描く。2段構成：主軸（上段）は常にフレーム番号で、ズームに
    /// 応じてラベル間隔を間引く。下段は表示モードに応じて時間（フレーム／秒
    /// モード）または拍子（拍モード）を表示する。拍はフレームからの導出であり、
    /// 検出済みビートマップがあるときはその拍（秒→フレーム換算）を描く。
    /// </summary>
    private void DrawRuler(SKCanvas canvas, int width)
    {
        if (Project is null)
            return;

        var fps = FrameTime.EffectiveFrameRate(Project.FrameRate);
        var durationFrames = Math.Max(Project.DurationFrames, 10L * fps);
        using var majorPaint = new SKPaint { Color = ColorBorder, StrokeWidth = 1 };
        using var minorPaint = new SKPaint { Color = ColorGridMinor, StrokeWidth = 1 };
        using var barPaint = new SKPaint { Color = ColorStrongBorder, StrokeWidth = 1 };
        using var textPaint = CreateTextPaint(11, ColorMuted);
        using var subPaint = CreateTextPaint(10, ColorDisabledText);

        // ---- 主軸：フレーム番号（常に表示） ----
        var step = FrameLabelStep();
        var firstFrame = Math.Max(0, (long)Math.Floor(_scrollOffsetFrames / step) * step);
        for (var frame = firstFrame; frame <= durationFrames; frame += step)
        {
            var x = XAtFrame(frame);
            if (x > width)
                break;
            canvas.DrawLine(x, 0, x, RulerFrameBaseline + 4, majorPaint);
            canvas.DrawText(frame.ToString(), x + 3, RulerFrameBaseline, textPaint);
        }
        // フレーム刻みの小目盛り（十分に拡大したときだけ）。
        if (PixelsPerFrame >= 8)
        {
            var firstMinor = Math.Max(0, (long)Math.Floor(_scrollOffsetFrames));
            for (var frame = firstMinor; frame <= durationFrames; frame++)
            {
                var x = XAtFrame(frame);
                if (x > width)
                    break;
                if (frame % step == 0)
                    continue;
                canvas.DrawLine(x, RulerFrameBaseline - 2, x, RulerFrameBaseline + 4, minorPaint);
            }
        }

        // 段の区切り。
        canvas.DrawLine(0, HeaderHeight - 14, width, HeaderHeight - 14, minorPaint);

        // ---- 下段：拍子（拍モード） ----
        if (GridMode == GridMode.Beat)
        {
            var lastLabelX = -1000f;
            var framesPerBeat = BeatGridFrames.FramesPerBeat(fps, Project.Bpm);
            // 検出済みビートマップがあれば、その拍を描く（BPMグリッドの代わり）。
            // 検出拍はオンセットに寄せてあるため、わずかなテンポの揺れもそのまま表示される。
            // ビートマップは音響解析ドメインの秒で保持するため、描画の境界でフレームへ換算する。
            if (DetectedBeatMap is { BeatTimes.Count: > 0 } detected)
            {
                for (var i = 0; i < detected.BeatTimes.Count; i++)
                {
                    var frame = detected.BeatTimes[i] * fps;
                    if (frame > durationFrames)
                        break;
                    var x = XAtFrame(frame);
                    if (x > width)
                        break;
                    DrawBeatTick(canvas, x, i, framesPerBeat, barPaint, minorPaint, subPaint, ref lastLabelX);
                }
                return;
            }

            // 拍はフレームから導出する（オフセット＋n×1拍フレーム。累積誤差なし）。
            var firstBeat = framesPerBeat > 0
                ? Math.Max(0, (long)Math.Floor((_scrollOffsetFrames - Project.BeatOffsetFrames) / framesPerBeat))
                : 0;
            for (var i = firstBeat; ; i++)
            {
                var frame = Project.BeatOffsetFrames + i * framesPerBeat;
                if (frame > durationFrames)
                    break;
                var x = XAtFrame(frame);
                if (x > width)
                    break;
                DrawBeatTick(canvas, x, (int)i, framesPerBeat, barPaint, minorPaint, subPaint, ref lastLabelX);
            }
            return;
        }

        // ---- 下段：時間（フレーム／秒モード） ----
        var firstSecond = Math.Max(0, (long)Math.Floor(_scrollOffsetFrames / fps));
        for (var second = firstSecond; second * fps <= durationFrames; second++)
        {
            var x = XAtFrame(second * fps);
            if (x > width)
                break;
            canvas.DrawLine(x, HeaderHeight - 14, x, HeaderHeight, majorPaint);
            canvas.DrawText($"{second}s", x + 3, RulerSubBaseline, subPaint);
        }
    }

    /// <summary>フレーム番号ラベルの間隔（フレーム）。ラベル同士が詰まらないようズームから選ぶ。</summary>
    private long FrameLabelStep()
    {
        long[] steps = { 1, 2, 3, 5, 10, 15, 30, 60, 90, 150, 300, 600, 900, 1800, 3600 };
        foreach (var step in steps)
        {
            if (step * PixelsPerFrame >= 44)
                return step;
        }
        return 7200;
    }

    /// <summary>拍1つ分の目盛りとラベル（下段）を描く。小節先頭は「小節.拍」形式。</summary>
    private void DrawBeatTick(
        SKCanvas canvas, float x, int beatIndex, double framesPerBeat,
        SKPaint barPaint, SKPaint minorPaint, SKPaint labelPaint, ref float lastLabelX)
    {
        var isBar = BeatGridCalculator.IsBarStart(beatIndex);
        canvas.DrawLine(x, HeaderHeight - 14, x, HeaderHeight, isBar ? barPaint : minorPaint);
        var bar = beatIndex / 4 + 1;
        var beat = beatIndex % 4 + 1;
        if (isBar)
        {
            // 小節先頭は「小節.拍」形式で描く（例：1.1、2.1）。
            // ラベルが重ならない間隔があるときだけ描く。
            if (x - lastLabelX >= 56)
            {
                canvas.DrawText($"{bar}.1", x + 3, RulerSubBaseline, labelPaint);
                lastLabelX = x;
            }
        }
        else if (framesPerBeat * PixelsPerFrame >= 50)
        {
            // 拡大時だけ拍番号を「小節.拍」形式で小さく描く（例：1.2）。
            canvas.DrawText($"{bar}.{beat}", x + 3, RulerSubBaseline, labelPaint);
        }
    }

    private void DrawTracks(SKCanvas canvas, int width)
    {
        if (Project is null)
            return;

        using var lanePaint = new SKPaint { Color = ColorPanel };
        using var laneStroke = new SKPaint { Color = ColorBorder, Style = SKPaintStyle.Stroke };
        using var textPaint = CreateTextPaint(12, ColorMuted);

        for (var i = 0; i < Project.Tracks.Count; i++)
        {
            var track = Project.Tracks[i];
            var y = HeaderHeight + i * (TrackHeight + TrackGap);
            canvas.DrawRect(0, y, width, TrackHeight, lanePaint);
            canvas.DrawRect(0, y, width, TrackHeight, laneStroke);
            canvas.DrawText(track.Name, 6, y + 16, textPaint);

            foreach (var clip in track.Clips)
                DrawClip(canvas, clip, y, width);
        }
    }

    private void DrawClip(SKCanvas canvas, Clip clip, float laneY, float visibleWidth)
    {
        var x = XAtFrame(clip.StartFrame);
        var w = (float)(clip.DurationFrames * PixelsPerFrame);
        if (x + w < 0 || x > visibleWidth)
            return; // 画面外のクリップは描かない（当たり判定の対象にもならない）。
        var rect = new SKRect(x, laneY + 4, x + w, laneY + TrackHeight - 4);
        _clipRects[clip] = rect;

        var fill = clip.Kind switch
        {
            ClipKind.Video => ColorClipVideo,
            ClipKind.Audio => ColorClipAudio,
            ClipKind.Text => ColorClipText,
            ClipKind.Image => ColorClipImage,
            ClipKind.Visualization => ColorClipVisualization,
            ClipKind.SolidColor => ColorClipSolidColor,
            _ => ColorClipOther
        };

        using var fillPaint = new SKPaint { Color = fill, IsAntialias = true };
        // 選択中はアクセントで太く、複数選択中はアクセントの明色で枠を強調する（未選択との差を明確にする）。
        var isSelected = SelectedClip == clip;
        var isMultiSelected = _multiSelectedClips.Contains(clip);
        using var strokePaint = new SKPaint
        {
            Color = isSelected ? ColorAccent
                : isMultiSelected ? ColorAccentHover
                : ColorStrongBorder,
            StrokeWidth = isSelected || isMultiSelected ? 2.5f : 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        canvas.DrawRoundRect(rect, 4, 4, fillPaint);
        canvas.DrawRoundRect(rect, 4, 4, strokePaint);

        // グループ化されたクリップは上端にマゼンタの帯を引く（同じ帯同士が1グループ）。
        if (ClipGroups.IsGrouped(clip))
        {
            using var groupPaint = new SKPaint { Color = ColorAccent, IsAntialias = true };
            canvas.DrawRect(new SKRect(rect.Left + 4, rect.Top + 2, rect.Right - 4, rect.Top + 5), groupPaint);
        }

        if (ShowWaveform && clip.Kind == ClipKind.Audio)
            DrawWaveform(canvas, clip, rect, visibleWidth);

        if (w > 30)
        {
            using var textPaint = CreateTextPaint(12, ColorForeground);
            // 速度変更クリップは名前の後ろに倍率を出す（等速は従来どおり名前だけ）。
            var label = Math.Abs(clip.Speed - 1.0) > 1e-9
                ? $"{clip.Name} ×{clip.Speed:0.##}"
                : clip.Name;
            // ミュート中の音声つきクリップは名前に印を付ける（音が出ない理由をタイムライン上で分かるように）。
            if (clip.IsMuted && clip.Kind is ClipKind.Audio or ClipKind.Video)
                label += "（ミュート）";
            canvas.DrawText(label, rect.Left + 6, rect.Top + 18, textPaint);
        }
    }

    private void DrawWaveform(SKCanvas canvas, Clip clip, SKRect rect, float visibleWidth)
    {
        var data = WaveformProvider?.Invoke(clip);
        if (data is null || data.BucketCount == 0 || rect.Width <= 0)
            return;

        // 画面に見えている範囲だけ描く。長いクリップ全体のパスを作ると、
        // 再生中の毎フレームで数万点のパスを作り直すことになる。
        var visibleLeft = Math.Max(rect.Left, 0);
        var visibleRight = Math.Min(rect.Right, visibleWidth);
        if (visibleRight <= visibleLeft)
            return;

        var centerY = rect.MidY;
        var halfHeight = rect.Height / 2 - 4;
        var steps = Math.Max(2, (int)(visibleRight - visibleLeft));

        // バケットは「その表示位置で実際に鳴る音」から引く。波形データは
        // ファイル全体のバケット列なので、クリップの使用範囲（イン点・
        // 長さ・速度・逆再生）を経由しないと、トリミングしたクリップで
        // 波形と音が食い違う（写像は Core の WaveformMapping に集約）。
        var frameRate = Project?.FrameRate ?? FrameTime.FallbackFrameRate;
        int BucketAt(float x) => WaveformMapping.BucketIndexAt(
            clip, (x - rect.Left) / rect.Width, data.DurationSeconds, frameRate, data.BucketCount);

        using var path = new SKPath();
        for (var sx = 0; sx <= steps; sx++)
        {
            var x = visibleLeft + sx;
            var bucket = BucketAt(x);
            var yTop = centerY - data.MaxPeaks[bucket] * halfHeight;
            if (sx == 0)
                path.MoveTo(x, (float)yTop);
            else
                path.LineTo(x, (float)yTop);
        }
        for (var sx = steps; sx >= 0; sx--)
        {
            var x = visibleLeft + sx;
            var bucket = BucketAt(x);
            var yBottom = centerY - data.MinPeaks[bucket] * halfHeight;
            path.LineTo(x, (float)yBottom);
        }
        path.Close();

        using var fillPaint = new SKPaint
        {
            Color = ColorWaveform.WithAlpha(190),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };
        canvas.DrawPath(path, fillPaint);
    }

    /// <summary>
    /// マーカーを描く。ルーラーに下向きの三角の旗と名前ラベル、タイムライン全体に
    /// 薄い縦線を引く。選択中のマーカーはアクセント色を濃くして目立たせる。
    /// 名前ラベルは次のマーカーの旗や右端と重なりそうなときは描かない
    /// （ルーラーが文字で埋まるのを防ぐ）。
    /// </summary>
    private void DrawMarkers(SKCanvas canvas, int width, float height)
    {
        if (Project is null || Project.Markers.Count == 0)
            return;

        using var linePaint = new SKPaint
        {
            Color = ColorAccent.WithAlpha(110),
            StrokeWidth = 1.5f,
            IsAntialias = true
        };
        using var selectedLinePaint = new SKPaint
        {
            Color = ColorAccent.WithAlpha(230),
            StrokeWidth = 2,
            IsAntialias = true
        };
        using var flagPaint = new SKPaint { Color = ColorAccentHover, IsAntialias = true };
        using var selectedFlagPaint = new SKPaint { Color = ColorAccent, IsAntialias = true };
        using var textPaint = CreateTextPaint(11, ColorAccentHover);
        using var selectedTextPaint = CreateTextPaint(11, ColorForeground);

        var markers = Project.Markers; // フレーム順が不変条件。
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            var x = XAtFrame(marker.Frame);
            if (x < 0 || x > width)
                continue;

            var selected = SelectedMarker == marker;
            canvas.DrawLine(x, 0, x, height, selected ? selectedLinePaint : linePaint);

            // ルーラー内の旗（下向きの三角）。
            using var flag = new SKPath();
            flag.MoveTo(x - 6, 0);
            flag.LineTo(x + 6, 0);
            flag.LineTo(x, 11);
            flag.Close();
            canvas.DrawPath(flag, selected ? selectedFlagPaint : flagPaint);

            if (string.IsNullOrEmpty(marker.Name))
                continue;
            // 次のマーカーの旗より手前・右端より手前に収まるときだけ名前を描く。
            var nextX = i + 1 < markers.Count
                ? XAtFrame(markers[i + 1].Frame)
                : float.MaxValue;
            var textWidth = (selected ? selectedTextPaint : textPaint).MeasureText(marker.Name);
            if (x + 8 + textWidth > Math.Min(width, nextX - 4))
                continue;
            canvas.DrawText(marker.Name, x + 8, RulerFrameBaseline + 1, selected ? selectedTextPaint : textPaint);
        }
    }

    /// <summary>ルーラー上でクリックされた位置のマーカー（旗の左右6px以内）。無ければ null。</summary>
    private Marker? HitTestMarker(Point pos)
    {
        if (Project is null || pos.Y >= HeaderHeight)
            return null;
        foreach (var marker in Project.Markers)
        {
            var x = XAtFrame(marker.Frame);
            if (Math.Abs(pos.X - x) <= 6)
                return marker;
        }
        return null;
    }

    private void DrawPlayhead(SKCanvas canvas, float height)
    {
        var x = XAtFrame(_playheadFrame);
        using var paint = new SKPaint { Color = ColorAccent, StrokeWidth = 2, IsAntialias = true };
        canvas.DrawLine(x, 0, x, height, paint);
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // タイムラインをクリックしたらキーボードフォーカスもここへ移す。
        // これで矢印（コマ送り）・Space（再生切替）がタイムライン側で効く。
        TimelineElement.Focus();
        var pos = e.GetPosition(TimelineElement);
        TimelineElement.CaptureMouse();
        _editSnapshotTaken = false;

        if (pos.Y < HeaderHeight)
        {
            // 書き出し範囲の三角ハンドルを掴んだら範囲のドラッグ。
            // 掴めるのはルーラー上の三角周辺だけ（当たり判定は Core 側）。
            if (IsExportRangeVisible(out var rangeStart, out var rangeEnd))
            {
                // 当たり判定はスクロール無しの座標系で計算するため、マウス位置に
                // スクロール分を足してから渡す。
                var handle = ExportRangeGeometry.HitTestHandle(
                    pos.X + _scrollOffsetFrames * PixelsPerFrame, pos.Y,
                    rangeStart, rangeEnd, PixelsPerFrame, HeaderHeight);
                if (handle == ExportRangeGeometry.RangeHandle.In)
                {
                    _dragMode = DragMode.ExportIn;
                    return;
                }
                if (handle == ExportRangeGeometry.RangeHandle.Out)
                {
                    _dragMode = DragMode.ExportOut;
                    return;
                }
            }
            // マーカーの旗を掴んだらマーカーのドラッグ（シークにはしない）。
            var hitMarker = HitTestMarker(pos);
            if (hitMarker is not null)
            {
                _dragMode = DragMode.Marker;
                _dragMarker = hitMarker;
                MarkerSelected?.Invoke(this, hitMarker);
                return;
            }
            _dragMode = DragMode.Seek;
            SeekRequested?.Invoke(this, FrameAtPixel(pos.X));
            return;
        }

        foreach (var (clip, rect) in _clipRects.Reverse())
        {
            if (!rect.Contains((float)pos.X, (float)pos.Y))
                continue;

            // Ctrl+クリックは複数選択の切り替え（ドラッグは始めない）。グループ化の対象を選ぶ操作。
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                ClipToggleRequested?.Invoke(this, clip);
                return;
            }

            ClipSelected?.Invoke(this, clip);
            CaptureDragOrigins(clip);
            // 端の当たり判定は Core の ClipTrimming（ドラッグ中のクランプと同じ規則）。
            var edge = ClipTrimming.EdgeAt(pos.X, rect.Left, rect.Width);
            if (edge == ClipEdge.End)
            {
                _dragMode = DragMode.Trim;
                _dragClip = clip;
            }
            else if (edge == ClipEdge.Start)
            {
                _dragMode = DragMode.TrimStart;
                _dragClip = clip;
            }
            else
            {
                _dragMode = DragMode.Move;
                _dragClip = clip;
                _dragOffsetX = pos.X - rect.Left;
            }
            return;
        }

        // 空き領域はシーク扱い。ドラッグ中は再生ヘッドが追従する。
        _dragMode = DragMode.Seek;
        SeekRequested?.Invoke(this, FrameAtPixel(pos.X));
    }

    /// <summary>ドラッグ開始時点の状態を記録する（対象クリップ＋そのグループ全員＋リップル用の全クリップ開始位置）。</summary>
    private void CaptureDragOrigins(Clip clip)
    {
        _dragOrigins.Clear();
        _dragAllStarts.Clear();
        if (Project is null)
            return;
        var targets = ClipGroups.IsGrouped(clip)
            ? ClipGroups.GetClips(Project, clip.GroupId).ToList()
            : new List<Clip> { clip };
        if (!targets.Contains(clip))
            targets.Add(clip);
        foreach (var target in targets)
            _dragOrigins[target] = (target.StartFrame, target.DurationFrames, target.InPointFrames);
        foreach (var any in Project.Tracks.SelectMany(t => t.Clips))
            _dragAllStarts[any] = any.StartFrame;
    }

    /// <summary>ドラッグ対象（グループ含む）を開始時点の状態へ戻す。トリミング系は毎回のマウス移動で原点から適用し直す。</summary>
    private void RestoreDragOrigins()
    {
        foreach (var (clip, origin) in _dragOrigins)
        {
            clip.StartFrame = origin.Start;
            clip.DurationFrames = origin.Duration;
            clip.InPointFrames = origin.InPoint;
        }
        foreach (var (clip, start) in _dragAllStarts)
            clip.StartFrame = start;
    }

    /// <summary>
    /// スナップ候補を作る。マーカー・再生ヘッド・他クリップの端・先頭（SnapCalculator）に、
    /// 拍グリッド表示のときだけ拍（検出拍があればそちら、無ければ BPM グリッド）を
    /// 対象位置の近傍だけ足す。スナップが無効なら null（呼び出し側は吸着しない）。
    /// 候補はすべてフレーム位置（double）。
    /// </summary>
    private List<double>? BuildSnapCandidates(IReadOnlyCollection<Clip> excluded, double nearFrame, double nearFrame2)
    {
        if (Project is null || SnapBox.IsChecked != true)
            return null;
        var candidates = SnapCalculator.CollectSnapPoints(Project, excluded, PlayheadFrame);
        if (GridMode == GridMode.Beat)
        {
            var fps = FrameTime.EffectiveFrameRate(Project.FrameRate);
            IEnumerable<double> beats = DetectedBeatMap is { BeatTimes.Count: > 0 } detected
                ? detected.BeatTimes.Select(t => t * fps)
                : BeatGridFrames.GetBeatFrames(Project.Bpm, Project.BeatOffsetFrames,
                    Math.Max(Project.DurationFrames, (long)Math.Ceiling(nearFrame2) + 1), Project.FrameRate);
            candidates = SnapCalculator.WithNearbyBeatPoints(candidates, beats, nearFrame, SnapToleranceFrames);
            candidates = SnapCalculator.WithNearbyBeatPoints(candidates, beats, nearFrame2, SnapToleranceFrames);
        }
        return candidates;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode is DragMode.ExportIn or DragMode.ExportOut)
        {
            if (Project is null)
                return;
            // 実際に動き始めたときだけ1回、アンドゥ用の合図を出す（マーカーと同じ）。
            if (!_editSnapshotTaken)
            {
                _editSnapshotTaken = true;
                EditStarted?.Invoke(this, EventArgs.Empty);
            }
            var rangePos = e.GetPosition(TimelineElement);
            var frame = FrameAtPixel(rangePos.X);
            if (_dragMode == DragMode.ExportIn)
                ExportInDragged?.Invoke(this, frame);
            else
                ExportOutDragged?.Invoke(this, frame);
            InvalidateTimeline();
            return;
        }

        if (_dragMode == DragMode.Seek)
        {
            var seekPos = e.GetPosition(TimelineElement);
            SeekRequested?.Invoke(this, FrameAtPixel(seekPos.X));
            return;
        }

        if (_dragMode == DragMode.Marker)
        {
            if (_dragMarker is null || Project is null)
                return;
            // 実際に動き始めたときだけ1回、アンドゥ用の合図を出す。
            if (!_editSnapshotTaken)
            {
                _editSnapshotTaken = true;
                EditStarted?.Invoke(this, EventArgs.Empty);
            }
            var markerPos = e.GetPosition(TimelineElement);
            _dragMarker.Frame = FrameAtPixel(markerPos.X);
            Project.SortMarkers();
            InvalidateTimeline();
            return;
        }

        if (_dragMode == DragMode.None)
        {
            // ドラッグしていないときは、端の上でカーソルを変えて
            // 「ここが掴める」ことを示す。
            UpdateHoverCursor(e.GetPosition(TimelineElement));
            return;
        }
        if (_dragClip is null || Project is null)
            return;

        // 実際に動き始めたときだけ1回、アンドゥ用の合図を出す。
        // クリックだけ（動かない場合）ではスナップショットを積まない。
        if (!_editSnapshotTaken)
        {
            _editSnapshotTaken = true;
            EditStarted?.Invoke(this, EventArgs.Empty);
        }

        var pos = e.GetPosition(TimelineElement);
        TimelineElement.Cursor = _dragMode is DragMode.Trim or DragMode.TrimStart
            ? Cursors.SizeWE
            : Cursors.Arrow;
        var dragTargets = _dragOrigins.Keys.ToList();
        var grouped = dragTargets.Count > 1 || ClipGroups.IsGrouped(_dragClip);
        if (_dragMode == DragMode.Move)
        {
            var requestedStart = FrameAtX(pos.X - _dragOffsetX);
            var origin = _dragOrigins[_dragClip];
            if (grouped)
            {
                // グループ移動：外接範囲の両端でスナップし、全員に同じ delta（整数フレーム）を
                // 適用する（相対位置を保つ）。
                var groupStart = dragTargets.Min(c => _dragOrigins[c].Start);
                var groupEnd = dragTargets.Max(c => _dragOrigins[c].Start + _dragOrigins[c].Duration);
                var desiredGroupStart = groupStart + (requestedStart - origin.Start);
                var candidates = BuildSnapCandidates(dragTargets, desiredGroupStart, desiredGroupStart + (groupEnd - groupStart));
                var snappedGroupStart = candidates is null
                    ? desiredGroupStart
                    : SnapCalculator.SnapMoveStart(desiredGroupStart, groupEnd - groupStart, candidates, SnapToleranceFrames);
                var delta = Math.Max(
                    (long)Math.Round(snappedGroupStart - groupStart, MidpointRounding.AwayFromZero), -groupStart);
                foreach (var target in dragTargets)
                    target.StartFrame = _dragOrigins[target].Start + delta;
            }
            else
            {
                // 縦ドラッグで別トラックの行へ入ったらトラック間移動する（段階A・A1）。
                // 種別が合わない行では TryMoveClipToTrack が何もしないため元の
                // トラックに留まる。グループ移動では行移動は行わない（従来どおり横移動のみ）。
                var rowIndex = TrackIndexAtPosition(pos.Y);
                if (rowIndex is { } row && row < Project.Tracks.Count)
                {
                    var targetTrack = Project.Tracks[row];
                    var currentTrack = Project.Tracks.FirstOrDefault(t => t.Clips.Contains(_dragClip));
                    if (currentTrack is not null && !ReferenceEquals(currentTrack, targetTrack))
                        TimelineEditor.TryMoveClipToTrack(Project, _dragClip, targetTrack);
                }
                var candidates = BuildSnapCandidates(dragTargets, requestedStart, requestedStart + _dragClip.DurationFrames);
                var newStart = candidates is null
                    ? requestedStart
                    : SnapCalculator.SnapMoveStart(requestedStart, origin.Duration, candidates, SnapToleranceFrames);
                TimelineEditor.MoveClip(_dragClip,
                    Math.Max(0, (long)Math.Round(newStart, MidpointRounding.AwayFromZero)));
            }
        }
        else if (_dragMode == DragMode.Trim || _dragMode == DragMode.TrimStart)
        {
            // トリミングはドラッグ開始時点の状態から毎回計算し直す（行き過ぎて戻しても効く）。
            // Alt を押しながらのトリミングはリップル（後続が追随する。同トラックのみ・単体クリップのみ）。
            var ripple = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && !grouped;
            var track = Project.Tracks.FirstOrDefault(t => t.Clips.Contains(_dragClip));
            RestoreDragOrigins();
            try
            {
                if (_dragMode == DragMode.Trim)
                {
                    var requestedEnd = FrameAtX(pos.X);
                    var candidates = BuildSnapCandidates(dragTargets, requestedEnd, requestedEnd);
                    var snappedEnd = candidates is null
                        ? requestedEnd
                        : SnapCalculator.SnapToNearest(requestedEnd, candidates, SnapToleranceFrames) ?? requestedEnd;
                    var newEnd = (long)Math.Round(snappedEnd, MidpointRounding.AwayFromZero);
                    if (ripple && track is not null)
                        TimelineEditor.RippleTrimClipEnd(track, _dragClip, newEnd);
                    else if (grouped && ClipGroups.GetBounds(Project, _dragClip.GroupId) is { } bounds
                        && bounds.EndFrame == _dragClip.EndFrame)
                        ClipGroups.TrimGroupEnd(Project, _dragClip.GroupId, newEnd);
                    else
                        // 単体ドラッグは素材の範囲内まで延長できる（ClipTrimming が丸める）。
                        ClipTrimming.ApplyTrimEnd(_dragClip, newEnd);
                }
                else
                {
                    var requestedStart = FrameAtX(pos.X);
                    var candidates = BuildSnapCandidates(dragTargets, requestedStart, requestedStart);
                    var snappedStart = candidates is null
                        ? requestedStart
                        : SnapCalculator.SnapToNearest(requestedStart, candidates, SnapToleranceFrames) ?? requestedStart;
                    var newStart = Math.Max(0, (long)Math.Round(snappedStart, MidpointRounding.AwayFromZero));
                    if (ripple && track is not null)
                        TimelineEditor.RippleTrimClipStart(track, _dragClip, newStart);
                    else if (grouped && ClipGroups.GetBounds(Project, _dragClip.GroupId) is { } bounds
                        && bounds.StartFrame == _dragClip.StartFrame)
                        ClipGroups.TrimGroupStart(Project, _dragClip.GroupId, newStart);
                    else
                        // 単体ドラッグは素材の範囲内まで延長できる（ClipTrimming が丸める）。
                        ClipTrimming.ApplyTrimStart(_dragClip, newStart);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // 範囲外のトリミングは無視する（原点の状態のまま）。
            }
        }
        InvalidateTimeline();
    }

    /// <summary>
    /// ドラッグしていないときのカーソル。クリップの端の上ではサイズ変更
    /// カーソルにして、端が掴めることを示す（当たり判定はドラッグ開始と
    /// 同じ ClipTrimming.EdgeAt）。
    /// </summary>
    private void UpdateHoverCursor(Point pos)
    {
        var cursor = Cursors.Arrow;
        if (pos.Y >= HeaderHeight)
        {
            foreach (var (_, rect) in _clipRects.Reverse())
            {
                if (!rect.Contains((float)pos.X, (float)pos.Y))
                    continue;
                cursor = ClipTrimming.EdgeAt(pos.X, rect.Left, rect.Width) != ClipEdge.None
                    ? Cursors.SizeWE
                    : Cursors.Arrow;
                break;
            }
        }
        if (TimelineElement.Cursor != cursor)
            TimelineElement.Cursor = cursor;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var wasSeek = _dragMode == DragMode.Seek;
        if (_dragMode != DragMode.None)
            TimelineChanged?.Invoke(this, EventArgs.Empty);
        _dragMode = DragMode.None;
        _dragClip = null;
        _dragMarker = null;
        _editSnapshotTaken = false;
        TimelineElement.Cursor = Cursors.Arrow;
        TimelineElement.ReleaseMouseCapture();
        InvalidateTimeline();
        if (wasSeek)
            SeekDragFinished?.Invoke(this, EventArgs.Empty);
    }
}
