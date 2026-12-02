using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace TVClockModern;

public partial class MainWindow : Window
{
    private readonly string _monitorDevice; // マルチモニタ同時表示時の担当デバイス(""=単一モード)

    /// <summary>担当モニタのデバイス名(単一モードは "")</summary>
    public string MonitorDevice => _monitorDevice;
    private readonly ContextMenu ClockMenu = new();

    private DispatcherTimer? _timer;
    private bool _exStyleApplied;

    // --- 画面外ガード(ドラッグ中の四方クランプ) ---
    private const int WM_MOVING = 0x0216;
    private HwndSource? _hwndSource;

    // --- 自前ドラッグ(OS の移動ループを使わない) ---
    private bool _dragging;
    private System.Drawing.Point _dragCursorStartPx;
    private double _dragLeftStart, _dragTopStart, _dragDpiStart;

    // 縁取り用のコピー(本体 + 8方向)
    public MainWindow(string monitorDevice = "")
    {
        _monitorDevice = monitorDevice;
        InitializeComponent();

        Topmost = App.Settings.Topmost;
        Left = App.Settings.Left;
        Top = App.Settings.Top;
        Opacity = App.Settings.WindowOpacity;

        RebuildTextVisuals();
        ApplyClickThrough();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // Alt-Tab / タスク一覧に出さない(ガジェット的挙動)
            var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_TOOLWINDOW);
            _exStyleApplied = true;

            // ドラッグ中も画面外へ出さない(WM_MOVING を補正)。オフなら何もしない。
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(MoveGuardHook);
        };

        BuildContextMenu();

        Loaded += OnLoaded;
        SizeChanged += OnSizeChangedForPreset;
        Closing += (_, _) => SavePosition();
        Closed += (_, _) =>
        {
            Logger.Info($"時計ウィンドウClosed: monitor={_monitorDevice}");
            // タイマーを停止(閉じた窓の監視を続けない)
            _timer?.Stop();
            _proximityTimer?.Stop();
            _hwndSource?.RemoveHook(MoveGuardHook);
            _hwndSource = null;
            App.Clocks.Remove(this);
        };
    }

    // ---------- テキスト描画(文字単位: 縁取り+影+間隔+切替効果) ----------

    /// <summary>1レイヤー(縁取り込みのテキスト)の状態。旧9レイヤーを StrokeText の一要素に統合。</summary>
    private sealed class LayerState
    {
        public StackPanel Panel = new();
        public List<Grid> Cells = new();
        public FontFamily Family = new("Yu Gothic UI");
        public double Size = 64;
        public FontWeight Weight = FontWeights.Normal;
        public Brush Brush = Brushes.White;
        public Brush? OutlineBrush;
        public double OutlineThickness;
    }

    private sealed class TextLayers
    {
        public Grid Host = new();
        public List<LayerState> Layers = new();
        public string LastText = "";
    }

    private TextLayers _timeLayers = new();
    private TextLayers _dateLayers = new();
    private TextLayers _weekdayLayers = new();
    private StackPanel? _diagPanel;   // 斜め日付用(トークンごとに段差)
    private string _diagText = "";

    private void RebuildTextVisuals()
    {
        var s = App.Settings;
        var family = new FontFamily(s.FontFamily);
        var textColor = ParseColor(s.TextColor, Colors.White);
        var outlineColor = ParseColor(s.OutlineColor, Colors.Black);
        var weight = StrokeText.ParseWeight(s.FontWeight);

        // レイアウトごとにホストを作り直す(ClockPanel の中身は ComposeClock が組み替える)
        _timeLayers.Host = new Grid();
        _dateLayers.Host = new Grid();
        _weekdayLayers.Host = new Grid();

        RebuildLayers(_timeLayers, family, s.FontSize, textColor, outlineColor, weight);
        RebuildLayers(_dateLayers, family, Math.Max(12, s.FontSize * 0.35), textColor, outlineColor, weight);
        RebuildLayers(_weekdayLayers, family, Math.Max(12, s.FontSize * 0.35), textColor, outlineColor, weight);

        _diagPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _diagText = "";

        ComposeClock();
        UpdateClock();
    }

    /// <summary>並び順・揃え・曜日の位置に従って ClockPanel を組み立て直す。</summary>
    private void ComposeClock()
    {
        var s = App.Settings;
        ClockPanel.Children.Clear();

        var dateBlock = s.LayoutDiagonal && _diagPanel is not null
            ? (FrameworkElement)_diagPanel
            : _dateLayers.Host;

        var composed = ClockLayout.ComposeRows(
            _timeLayers.Host,
            dateBlock,
            _weekdayLayers.Host,
            s.LayoutOrder,
            s.LayoutAlign,
            s.LayoutWeekday,
            Math.Max(4, s.FontSize * 0.15));

        ClockPanel.Children.Add(composed);
    }

    /// <summary>斜め日付: 日付をトークンに分け、1つごとに右・下へ段差を付けて並べる。
    /// trailing(例: " (水)")は段差にせず、最後のトークンと同じ高さへ水平に置く。</summary>
    private void BuildDiagonalDate(string text, string trailing)
    {
        var panel = _diagPanel;
        if (panel is null) return;

        panel.Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var s = App.Settings;
        var family = new FontFamily(s.FontFamily);
        var textColor = ParseColor(s.TextColor, Colors.White);
        var outlineColor = ParseColor(s.OutlineColor, Colors.Black);
        var weight = StrokeText.ParseWeight(s.FontWeight);
        var size = Math.Max(12, s.FontSize * 0.35);
        var thickness = s.OutlineEnabled ? Math.Clamp(s.OutlineThickness, 0.5, 20) : 0;
        var ob = new SolidColorBrush(outlineColor);
        ob.Freeze();
        var fill = new SolidColorBrush(textColor);
        fill.Freeze();

        var tokens = ClockLayout.Tokenize(text);
        var dx = size * ClockLayout.DiagonalStepX;
        var dy = size * ClockLayout.DiagonalStepY;

        for (var i = 0; i < tokens.Count; i++)
        {
            var st = new StrokeText
            {
                Text = tokens[i],
                Font = family,
                FontSize = size,
                Weight = weight,
                Fill = fill,
                OutlineBrush = ob,
                OutlineThickness = thickness,
            };
            st.RenderTransform = new TranslateTransform(0, i * dy);
            if (i > 0) st.Margin = new Thickness(dx, 0, 0, 0);
            panel.Children.Add(st);
        }

        // 曜日は段差に含めず、日付の総縦幅(段差込み)に高さを合わせて下端を揃える
        var (tailSize, tailOffset, tailMargin) = ClockLayout.FitWeekdayTail(text, trailing, size, family, weight);
        if (trailing.Length > 0)
        {
            var tail = new StrokeText
            {
                Text = trailing,
                Font = family,
                FontSize = tailSize,
                Weight = weight,
                Fill = fill,
                OutlineBrush = ob,
                OutlineThickness = thickness,
            };
            tail.RenderTransform = new TranslateTransform(0, tailOffset);
            panel.Children.Add(tail);
        }

        // 段差(と大きめの曜日)で下にはみ出す分の高さを確保する
        panel.Margin = new Thickness(0, 0, 0, Math.Max(0, tailMargin));

        panel.Effect = s.TextShadow
            ? new DropShadowEffect
            {
                BlurRadius = s.ShadowBlur,
                ShadowDepth = Math.Min(8, s.ShadowBlur / 4),
                Opacity = s.ShadowOpacity,
                Color = Colors.Black,
            }
            : null;
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    private static void RebuildLayers(TextLayers layers, FontFamily family, double size,
        Color mainColor, Color outlineColor, FontWeight weight)
    {
        var s = App.Settings;
        layers.Host.Children.Clear();
        layers.Layers.Clear();
        layers.LastText = "";

        var outlineThickness = s.OutlineEnabled ? Math.Clamp(s.OutlineThickness, 0.5, 20) : 0;
        var ob = new SolidColorBrush(outlineColor);
        ob.Freeze();

        // 縁取り込みの単一レイヤー(旧: 本体+8方向コピーの9レイヤー)
        var st = new LayerState
        {
            Family = family,
            Size = size,
            Weight = weight,
            Brush = new SolidColorBrush(mainColor),
            OutlineBrush = ob,
            OutlineThickness = outlineThickness,
        };
        st.Panel.Orientation = Orientation.Horizontal; // 文字を横に並べる
        if (s.TextShadow)
        {
            st.Panel.Effect = new DropShadowEffect
            {
                BlurRadius = s.ShadowBlur,
                ShadowDepth = Math.Min(8, s.ShadowBlur / 4),
                Opacity = s.ShadowOpacity,
                Color = Colors.Black,
            };
        }
        layers.Host.Children.Add(st.Panel);
        layers.Layers.Add(st);
    }

    /// <summary>レイヤーの文字セルをテキストに同期(桁数変化で再構築)。</summary>
    private static void UpdateChars(LayerState st, string text, double letterSp, double sepSp)
    {
        if (st.Cells.Count != text.Length)
        {
            st.Cells.Clear();
            st.Panel.Children.Clear();
            for (var i = 0; i < text.Length; i++)
            {
                var cell = new Grid { ClipToBounds = true }; // スロット風にクリップ
                cell.Children.Add(new StrokeText
                {
                    Font = st.Family,
                    FontSize = st.Size,
                    Weight = st.Weight,
                    Fill = st.Brush,
                    OutlineBrush = st.OutlineBrush,
                    OutlineThickness = st.OutlineThickness,
                });
                st.Panel.Children.Add(cell);
                st.Cells.Add(cell);
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var el = (StrokeText)st.Cells[i].Children[0];
            el.Text = text[i].ToString();

            // 間隔: 区切り文字の前後に区切り間隔、全文字の後に文字間隔
            var isSep = !char.IsLetterOrDigit(text[i]);
            var left = isSep ? sepSp / 2 : 0;
            var right = (isSep ? sepSp / 2 : 0) + letterSp;
            if (i == 0) left = 0;
            if (i == text.Length - 1) right = 0;
            el.Margin = new Thickness(left, 0, right, 0);
        }
    }

    private void SetText(TextLayers layers, string text, Visibility visibility)
    {
        if (text != layers.LastText)
        {
            var old = layers.LastText;
            layers.LastText = text;
            var s = App.Settings;

            foreach (var st in layers.Layers)
                UpdateChars(st, text, s.LetterSpacing, s.SeparatorSpacing);

            // 切り替え効果(桁数が変わった時はスムーズにできないのでスキップ)
            if (s.TransitionEffect != "none" && old.Length == text.Length
                && layers.Host.Visibility == Visibility.Visible)
            {
                for (var i = 0; i < text.Length; i++)
                    if (old[i] != text[i])
                        AnimateCharChange(layers, i, old[i], text[i]);
            }
        }
        layers.Host.Visibility = visibility;
    }

    /// <summary>変化した1文字の切替効果アニメーション(全レイヤー同時)。</summary>
    private static void AnimateCharChange(TextLayers layers, int index, char oldChar, char newChar)
    {
        var s = App.Settings;
        var dur = TimeSpan.FromMilliseconds(Math.Clamp(s.TransitionDurationMs, 50, 500));
        var half = TimeSpan.FromMilliseconds(dur.TotalMilliseconds / 2);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        // フェードイン・アウトは ghost 不要: 単一 TextBlock で
        // 「旧文字をフェードアウト → 完了時に新文字へ切替 → フェードイン」を行う。
        // (ghost の BeginAnimation は状態依存で不安定だったため ghost を使わない)
        if (s.TransitionEffect == "fade")
        {
            var newStr = newChar.ToString();

            foreach (var st in layers.Layers)
            {
                if (index >= st.Cells.Count) continue;
                var cell = st.Cells[index];
                var tb = (StrokeText)cell.Children[0];

                // 残像があれば除去
                for (var i = cell.Children.Count - 1; i >= 1; i--)
                    cell.Children.RemoveAt(i);

                tb.BeginAnimation(OpacityProperty, null);
                tb.Text = oldChar.ToString();
                tb.Opacity = 1;

                var outAnim = new DoubleAnimation(1, 0, half)
                {
                    FillBehavior = FillBehavior.HoldEnd,
                };
                outAnim.Completed += (_, _) =>
                {
                    tb.Text = newStr;
                    tb.BeginAnimation(OpacityProperty, null);
                    tb.Opacity = 0;
                    var inAnim = new DoubleAnimation(0, 1, half)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    inAnim.Completed += (_, _) =>
                    {
                        tb.BeginAnimation(OpacityProperty, null);
                        tb.Opacity = 1;
                    };
                    tb.BeginAnimation(OpacityProperty, inAnim);
                };
                tb.BeginAnimation(OpacityProperty, outAnim);
            }
            return;
        }

        foreach (var st in layers.Layers)
        {
            if (index >= st.Cells.Count) continue;
            var cell = st.Cells[index];
            var tb = (StrokeText)cell.Children[0];

            // 古い残像があれば除去
            for (var i = cell.Children.Count - 1; i >= 1; i--)
                cell.Children.RemoveAt(i);

            var ghost = new StrokeText
            {
                Text = oldChar.ToString(),
                Font = st.Family,
                FontSize = st.Size,
                Weight = st.Weight,
                Fill = st.Brush,
                OutlineBrush = st.OutlineBrush,
                OutlineThickness = st.OutlineThickness,
                Margin = tb.Margin,
            };

            // 重要: ビジュアルツリーに追加してからアニメーションを開始する。
            // 追加前に BeginAnimation すると、ツリー外の要素にはアニメが適用されず
            // 旧文字が不透明のまま残る(#フェードのバグ)。
            cell.Children.Add(ghost);

            DoubleAnimation? mainAnim = null;
            DoubleAnimation? ghostAnim = null;

            switch (s.TransitionEffect)
            {
                case "flipx":
                case "flipy":
                {
                    // 文字の中心を軸に反転(横回転=縦方向の中心、縦回転=横方向の中心)
                    tb.RenderTransformOrigin = new Point(0.5, 0.5);
                    ghost.RenderTransformOrigin = new Point(0.5, 0.5);
                    var axis = s.TransitionEffect == "flipx"
                        ? ScaleTransform.ScaleXProperty : ScaleTransform.ScaleYProperty;
                    var mainT = new ScaleTransform();
                    // BeginTime 遅延中はベース値が見えるため、先に 0 (潰れた状態) へ
                    if (s.TransitionEffect == "flipx") mainT.ScaleX = 0; else mainT.ScaleY = 0;
                    tb.RenderTransform = mainT;
                    mainAnim = new DoubleAnimation(0, 1, dur)
                    {
                        BeginTime = half, EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    mainT.BeginAnimation(axis, mainAnim);

                    var ghostT = new ScaleTransform();
                    ghost.RenderTransform = ghostT;
                    ghostAnim = new DoubleAnimation(1, 0, half)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    ghostT.BeginAnimation(axis, ghostAnim);
                    break;
                }
                case "slideup":
                case "slidedown":
                {
                    // スロット式: 旧数字が抜けると同時に新数字が流れ込む(同時進行)
                    var dir = s.TransitionEffect == "slideup" ? -1 : 1; // 上へ抜ける=負方向
                    var lineH = st.Size * 1.25;

                    var mainT = new TranslateTransform(0, -dir * lineH);
                    tb.RenderTransform = mainT;
                    mainAnim = new DoubleAnimation(-dir * lineH, 0, dur)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    mainT.BeginAnimation(TranslateTransform.YProperty, mainAnim);

                    var ghostT = new TranslateTransform(0, 0);
                    ghost.RenderTransform = ghostT;
                    ghostAnim = new DoubleAnimation(0, dir * lineH, dur)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    ghostT.BeginAnimation(TranslateTransform.YProperty, ghostAnim);
                    break;
                }
                case "fade":
                {
                    // フェードイン・アウト: 古い文字が徐々に消え(等速)、その後新しい文字が出る
                    // (古い文字のフェードアウトに EaseOut を使うと即座に消えて見えない)
                    tb.Opacity = 0;
                    mainAnim = new DoubleAnimation(0, 1, half)
                    {
                        BeginTime = half, EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    tb.BeginAnimation(OpacityProperty, mainAnim);
                    ghostAnim = new DoubleAnimation(1, 0, half)
                    {
                        FillBehavior = FillBehavior.HoldEnd,
                    };
                    ghost.BeginAnimation(OpacityProperty, ghostAnim);
                    break;
                }
                case "crossfade":
                {
                    // クロスフェード: 同時に交差
                    tb.Opacity = 0;
                    mainAnim = new DoubleAnimation(0, 1, dur)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    tb.BeginAnimation(OpacityProperty, mainAnim);
                    ghostAnim = new DoubleAnimation(1, 0, dur)
                    {
                        EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd,
                    };
                    ghost.BeginAnimation(OpacityProperty, ghostAnim);
                    break;
                }
                default:
                    return;
            }

            var g = ghostAnim;
            g.Completed += (_, _) => cell.Children.Remove(ghost);
            var m = mainAnim;
            if (m is not null)
                m.Completed += (_, _) =>
                {
                    tb.BeginAnimation(OpacityProperty, null);
                    tb.Opacity = 1;
                    tb.RenderTransform = null; // 残存オフセットによる位置ズレを防ぐ
                };
        }
    }

    // ---------- 時刻表示(秒同期: 毎秒1回の起床でCPU負荷最小化) ----------
    private void StartTimer()
    {
        _timer?.Stop();
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += TimerTick;
        ScheduleNextTick();
        _timer.Start();
        UpdateClock();
    }

    private void TimerTick(object? sender, EventArgs e)
    {
        UpdateClock();
        ScheduleNextTick();
    }

    private void ScheduleNextTick()
    {
        // 次の「秒の境目 + 15ms」まで寝る(5Hzポーリングをやめて1Hzに)
        var timer = _timer;
        if (timer is null) return;
        var ms = 1000 - DateTime.Now.Millisecond + 15;
        timer.Interval = TimeSpan.FromMilliseconds(ms);
    }

    private static bool _formatErrorLogged;

    /// <summary>書式例外でもタイマーを止めず、最後の正常表示を維持する。</summary>
    private static string SafeTimeText(DateTime now, string format, string? fallback)
    {
        try
        {
            var r = now.ToString(format);
            _formatErrorLogged = false; // 書式が治ったら再度ログできるように
            return r;
        }
        catch (Exception ex)
        {
            if (!_formatErrorLogged)
            {
                _formatErrorLogged = true;
                Logger.Error($"時刻書式が不正のため前回表示を維持: {format}", ex);
            }
            return fallback ?? now.ToString("HH:mm");
        }
    }

    private void UpdateClock()
    {
        try
        {
            var now = DateTime.Now;

            var s = App.Settings;
            SetText(_timeLayers, SafeTimeText(now, s.TimeFormat, _timeLayers.LastText), Visibility.Visible);

            var showDate = !string.IsNullOrWhiteSpace(s.DateFormat) && s.ShowDate;
            var dateText = "";
            var weekdayText = "";
            var diagTrailing = "";

            if (showDate)
            {
                var fmt = s.DateFormat!;
                if (string.Equals(s.LayoutWeekday, "inline", StringComparison.OrdinalIgnoreCase))
                {
                    dateText = SafeTimeText(now, fmt, _dateLayers.LastText);
                }
                else
                {
                    // 曜日を切り離す(right=時刻の右へ / hidden=出さない)
                    var (df, wf) = ClockLayout.SplitWeekdayFormat(fmt);
                    if (df.Length > 0) dateText = SafeTimeText(now, df, _dateLayers.LastText);
                    if (string.Equals(s.LayoutWeekday, "right", StringComparison.OrdinalIgnoreCase) && wf.Length > 0)
                        weekdayText = SafeTimeText(now, wf, _weekdayLayers.LastText);
                }

                // 斜め表示: 曜日 (水) は段差にせず、日付の最後のトークンと同じ高さへ水平に置く
                if (s.LayoutDiagonal && string.Equals(s.LayoutWeekday, "inline", StringComparison.OrdinalIgnoreCase))
                {
                    var (dfInline, wfInline) = ClockLayout.SplitWeekdayFormat(fmt);
                    if (dfInline.Length > 0 && wfInline.Length > 0)
                    {
                        var dateOnly = SafeTimeText(now, dfInline, "");
                        if (dateOnly.Length > 0 && dateText.Length > dateOnly.Length &&
                            dateText.StartsWith(dateOnly, StringComparison.Ordinal))
                        {
                            diagTrailing = dateText.Substring(dateOnly.Length); // 例: " (水)"
                            dateText = dateOnly;
                        }
                    }
                }
            }

            // 日付: 斜めレイアウトならトークンを組み直す(毎分1回だけ)
            if (s.LayoutDiagonal && _diagPanel is not null)
            {
                var diagKey = dateText + "\u0001" + diagTrailing;
                if (!string.Equals(_diagText, diagKey, StringComparison.Ordinal))
                {
                    _diagText = diagKey;
                    BuildDiagonalDate(dateText, diagTrailing);
                }
                _diagPanel.Visibility = dateText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            else
            {
                SetText(_dateLayers, dateText,
                    dateText.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
            }

            SetText(_weekdayLayers, weekdayText,
                weekdayText.Length == 0 ? Visibility.Collapsed : Visibility.Visible);

            // 位置の自動保存は1分ごと(ディスクにも書くのでクラッシュ耐性あり)
            if (now.Second == 0)
            {
                SavePosition();
                App.Settings.Save();
            }
        }
        catch (Exception ex)
        {
            // 描画例外でタイマーを停止しない(次の秒で自動復帰する)
            Logger.Error("時計描画中の例外", ex);
        }
    }

    // ---------- 位置・モニタ追従 ----------
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_monitorDevice))
            RestoreOrCenterOnMonitor();
        else
        {
            ApplyTargetMonitor();
            // 位置プリセット記憶時はそれを優先(桁数変化に追従)
            if (!string.IsNullOrWhiteSpace(App.Settings.PositionPreset))
                ApplyPreset(App.Settings.PositionPreset);
        }
        ClampToScreen();
        ApplyTopmost();
        ApplyClickThrough();
        StartProximityWatch();
        StartTimer();
        TopmostKeeper.Start();   // 前面移動の監視 + 番犬(何回呼んでも 1 回だけ有効)

        // モニタ構成・DPI 変化への追従
        void OnDisplayChanged(object? s, EventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                ApplyTargetMonitor();
                ClampToScreen();
                EnsureTopmost(force: true);   // 解像度変更後は z 順が戻るので再主張
            });
        }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
    }

    private double Dpi => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    private bool TryGetWorkingArea(out System.Drawing.Rectangle wa, out string deviceName)
    {
        try
        {
            var center = new System.Drawing.Point(
                (int)((Left + ActualWidth / 2) * Dpi),
                (int)((Top + ActualHeight / 2) * Dpi));
            var screen = System.Windows.Forms.Screen.FromPoint(center);
            wa = screen.WorkingArea;
            deviceName = screen.DeviceName;
            return true;
        }
        catch
        {
            wa = default;
            deviceName = "";
            return false;
        }
    }

    private void SavePosition()
    {
        try
        {
            var s = App.Settings;
            if (string.IsNullOrEmpty(_monitorDevice))
            {
                s.Left = Left;
                s.Top = Top;

                // モニタ指定時は、そのモニタ原点からの相対位置も記憶
                if (!string.IsNullOrWhiteSpace(s.TargetMonitor)
                    && TryGetWorkingArea(out var wa, out var device)
                    && device == s.TargetMonitor)
                {
                    s.MonitorPositions[s.TargetMonitor] = new[]
                    {
                        Math.Round(Left - wa.Left / Dpi, 1),
                        Math.Round(Top - wa.Top / Dpi, 1),
                    };
                }
            }
            else
            {
                // 担当モニタ原点からの相対位置で記憶(モニタ構成変化に強い)。
                // 時計が担当モニタ以外にドラッグされている間は保存しない
                // (他モニタ基準の座標で担当モニタの記憶を汚染しない)。
                if (TryGetWorkingArea(out var wa, out var curDevice) && curDevice == _monitorDevice)
                    s.MonitorPositions[_monitorDevice] = new[]
                    {
                        Math.Round(Left - wa.Left / Dpi, 1),
                        Math.Round(Top - wa.Top / Dpi, 1),
                    };
            }
        }
        catch (Exception ex)
        {
            Logger.Error("位置保存に失敗", ex);
        }
    }

    /// <summary>担当モニタに復帰/中央配置(マルチモニタ同時表示時)。</summary>
    private void RestoreOrCenterOnMonitor()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.AllScreens
                .FirstOrDefault(sc => sc.DeviceName == _monitorDevice);
            if (screen is null)
            {
                Logger.Info($"担当モニタが見つからない(切断?): {_monitorDevice}");
                return;
            }

            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var wa = screen.WorkingArea;
            if (App.Settings.MonitorPositions.TryGetValue(_monitorDevice, out var pos) && pos is { Length: 2 })
            {
                // 作業領域原点からの相対位置を復元
                Left = wa.Left / dpi + pos[0];
                Top = wa.Top / dpi + pos[1];
            }
            else
            {
                Left = (wa.Left + (wa.Width - ActualWidth * dpi) / 2) / dpi;
                Top = (wa.Top + (wa.Height - ActualHeight * dpi) / 2) / dpi;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("モニタへの復帰に失敗", ex);
        }
    }

    /// <summary>桁数変化などで窓サイズが変わった時、位置プリセットを再適用する。</summary>
    private void OnSizeChangedForPreset(object sender, SizeChangedEventArgs e)
    {
        try
        {
            // 起動初期のサイズ決定中は無視、プリセット未使用時も何もしない
            if (!IsLoaded || e.NewSize.Equals(e.PreviousSize)) return;
            var preset = App.Settings.PositionPreset;
            if (!string.IsNullOrWhiteSpace(preset))
            {
                ApplyPreset(preset); // SavePosition は行うが Settings.Save() はしない(軽量)
                return;
            }
            // プリセットなしでも、はみ出さない設定ならサイズ変化後に画面内へ収める
            if (App.Settings.KeepOnScreen) ClampToScreen();
        }
        catch { }
    }

    /// <summary>位置プリセット適用(自分のモニタ基準)。</summary>
    public void ApplyPreset(string preset)
    {
        try
        {
            if (!TryGetWorkingArea(out var wa, out _)) return;
            var dpi = Dpi;
            var m = 8 * dpi; // 余白 8 DIP
            var wpx = ActualWidth * dpi;
            var hpx = ActualHeight * dpi;

            double xPx, yPx;
            switch (preset)
            {
                case "topleft": xPx = wa.Left + m; yPx = wa.Top + m; break;
                case "topright": xPx = wa.Right - m - wpx; yPx = wa.Top + m; break;
                case "bottomleft": xPx = wa.Left + m; yPx = wa.Bottom - m - hpx; break;
                case "bottomright": xPx = wa.Right - m - wpx; yPx = wa.Bottom - m - hpx; break;
                case "center": xPx = wa.Left + (wa.Width - wpx) / 2; yPx = wa.Top + (wa.Height - hpx) / 2; break;
                default: return;
            }
            Left = xPx / dpi;
            Top = yPx / dpi;
            App.Settings.PositionPreset = preset; // サイズ変化時に再整列できるよう記憶
            SavePosition();
            ClampToScreen();
        }
        catch (Exception ex)
        {
            Logger.Error("位置プリセット適用に失敗", ex);
        }
    }

    /// <summary>指定モニタが有効なら、そのモニタの作業領域中央へ移動する。</summary>
    private void ApplyTargetMonitor()
    {
        try
        {
            var s = App.Settings;
            if (string.IsNullOrWhiteSpace(s.TargetMonitor)) return;

            var target = System.Windows.Forms.Screen.AllScreens
                .FirstOrDefault(sc => sc.DeviceName == s.TargetMonitor);
            if (target is null)
            {
                Logger.Info($"指定モニタが見つからないため自動にフォールバック: {s.TargetMonitor}");
                return;
            }

            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var center = new System.Drawing.Point(
                (int)((Left + ActualWidth / 2) * dpi),
                (int)((Top + ActualHeight / 2) * dpi));

            var current = System.Windows.Forms.Screen.FromPoint(center);
            if (current.DeviceName == target.DeviceName) return; // 既に正しい

            var wa = target.WorkingArea;
            if (App.Settings.MonitorPositions.TryGetValue(s.TargetMonitor, out var rel) && rel is { Length: 2 })
            {
                // 記憶した相対位置へ復元
                Left = wa.Left / dpi + rel[0];
                Top = wa.Top / dpi + rel[1];
            }
            else
            {
                // 初回は中央へ
                Left = (wa.Left + (wa.Width - ActualWidth * dpi) / 2) / dpi;
                Top = (wa.Top + (wa.Height - ActualHeight * dpi) / 2) / dpi;
                s.MonitorPositions[s.TargetMonitor] = new[]
                {
                    Math.Round(Left - wa.Left / dpi, 1),
                    Math.Round(Top - wa.Top / dpi, 1),
                };
            }
        }
        catch (Exception ex)
        {
            Logger.Error("モニタへの配置に失敗", ex);
        }
    }

    /// <summary>WM_MOVING: OS 主導の移動(外部からの移動)でも四辺を作業領域内へ補正する。オフなら素通し。</summary>
    private IntPtr MoveGuardHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOVING || !App.Settings.KeepOnScreen) return IntPtr.Zero;
        try
        {
            var r = Marshal.PtrToStructure<ScreenGuard.MoveRect>(lParam);
            var w = Math.Max(0, r.Right - r.Left);
            var h = Math.Max(0, r.Bottom - r.Top);
            if (w == 0 || h == 0) return IntPtr.Zero;

            // モニタは窓の中心で判定(補正しても中心は同じモニタに留まるので振動しない)
            var center = new System.Drawing.Point(r.Left + w / 2, r.Top + h / 2);
            var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;

            if (ScreenGuard.Constrain(wa, ref r))
            {
                Marshal.StructureToPtr(r, lParam, false);
                handled = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("移動時の画面外クランプに失敗", ex);
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// ドラッグ先の位置を返す。ガード ON なら作業領域内へ収め、OFF なら一切補正しない。
    /// (自前ドラッグ・クランプ・サイズ変更時クランプの共通経路)
    /// </summary>
    private (double Left, double Top) ComputeGuardPosition(double left, double top, double dpi)
    {
        if (!App.Settings.KeepOnScreen) return (left, top);   // 完全フリー
        var wDip = Math.Max(0, ActualWidth);
        var hDip = Math.Max(0, ActualHeight);
        if (wDip <= 0 || hDip <= 0) return (left, top);

        // モニタは窓の中心で判定(左上基準だと跨ぎ位置で対象がずれる)
        var center = new System.Drawing.Point(
            (int)((left + wDip / 2) * dpi),
            (int)((top + hDip / 2) * dpi));
        var wa = System.Windows.Forms.Screen.FromPoint(center).WorkingArea;
        return ScreenGuard.Clamp(wa, dpi, wDip, hDip, left, top);
    }

    /// <summary>ウィンドウの四辺を作業領域内へ収める。「画面外に出さない」がオフなら一切補正しない。</summary>
    private void ClampToScreen()
    {
        // 完全フリー設定: 起動時・適用時・プリセット時・モニタ変更時も含めて何もしない
        if (!App.Settings.KeepOnScreen) return;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (Math.Max(0, ActualWidth) <= 0 || Math.Max(0, ActualHeight) <= 0) return;

            var (newLeft, newTop) = ComputeGuardPosition(Left, Top, dpi);
            if (Math.Abs(newLeft - Left) > 0.5 || Math.Abs(newTop - Top) > 0.5)
            {
                Left = newLeft;
                Top = newTop;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("位置クランプ失敗", ex);
        }
    }

    // ---------- 常に手前 / クリックスルー ----------
    private IntPtr Hwnd => _hwnd != IntPtr.Zero ? _hwnd : (_hwnd = new WindowInteropHelper(this).EnsureHandle());
    private IntPtr _hwnd;

    public void ApplyTopmost()
    {
        try
        {
            Topmost = App.Settings.Topmost;
            // WPF の Topmost は「値が変化した時」しか SetWindowPos を呼ばない。
            // 同じ true のまま実状態だけ失われているケースがあるため、明示的に再主張する。
            if (App.Settings.Topmost)
            {
                EnsureTopmost(force: true);
            }
            else
            {
                if (!IsLoaded) return;
                var hwnd = Hwnd;
                if (hwnd == IntPtr.Zero) return;
                const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                                 | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            }
        }
        catch (Exception ex) { Logger.Error("Topmost適用失敗", ex); }
    }

    /// <summary>「常に手前」を強制する(フォーカスは奪わない)。
    /// force=true: 既に最前面フラグがあっても最前面帯の先頭へ上げ直す。
    /// force=false: 最前面フラグが失われている時だけ戻す(毎秒の番犬用)。</summary>
    public void EnsureTopmost(bool force)
    {
        if (!App.Settings.Topmost) return;
        if (!IsLoaded) return;                       // 閉じた/生成前の窓には触らない
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;

        var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        var isTopmost = (ex & NativeMethods.WS_EX_TOPMOST) != 0;
        if (!force && isTopmost) return;             // 健全: 何もしない

        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                         | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
        if (!NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags))
        {
            Logger.Info($"常に手前の再適用に失敗: err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            return;
        }
        if (!isTopmost) Logger.Info("常に手前を再適用(フラグ消失を検出)");
    }

    public void ApplyClickThrough()
    {
        try
        {
            if (!_exStyleApplied || !IsLoaded) return; // 閉じた窓に対しては何もしない
            var hwnd = Hwnd;
            var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            var transparent = App.Settings.ClickThrough && !_modActive && !_menuOpen;
            if (transparent)
                NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                    ex | NativeMethods.WS_EX_TRANSPARENT);
            else
                NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                    ex & ~NativeMethods.WS_EX_TRANSPARENT);
        }
        catch (Exception ex)
        {
            Logger.Error("クリックスルー適用失敗", ex);
        }
    }

    // ---------- マウス接近フェード + モディファイアキー ----------
    private DispatcherTimer? _proximityTimer;
    private bool _near;
    private bool _modActive;   // 透明解除キー押下中
    private bool _menuOpen;    // コンテキストメニュー表示中
    private double _lastFadeTarget = -1; // 不可能値で初期化(NANは比較が常にfalseになるため不可)

    private static bool ModifierPressed()
    {
        var vk = App.Settings.ModifierKey switch
        {
            "Ctrl" => NativeMethods.VK_CONTROL,
            "Alt" => NativeMethods.VK_MENU,
            "Shift" => NativeMethods.VK_SHIFT,
            _ => 0,
        };
        return vk != 0 && NativeMethods.GetAsyncKeyState(vk) < 0;
    }

    private bool InteractionWatchNeeded =>
        App.Settings.ProximityEnabled ||
        (App.Settings.ClickThrough && App.Settings.ModifierKey != "None");

    private void StartProximityWatch()
    {
        _proximityTimer?.Stop();
        _proximityTimer = null;
        _near = false;
        _modActive = false;
        _lastFadeTarget = -1;

        if (!InteractionWatchNeeded) return;

        _proximityTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            // 接近フェードがある時のみ 60Hz(反応遅れ最大16ms)。
            // 解除キー監視だけなら 30Hz で十分(反応遅れ最大33ms)
            Interval = TimeSpan.FromMilliseconds(
                App.Settings.ProximityEnabled ? 16 : 33),
        };
        _proximityTimer.Tick += (_, _) => UpdateInteractionState();
        _proximityTimer.Start();
    }

    private void UpdateInteractionState()
    {
        if (!IsLoaded) return; // 閉じた窓の監視は停止
        try
        {
            // モディファイアキー → クリックスルー一時解除
            var mod = ModifierPressed();
            if (mod != _modActive)
            {
                Logger.Info($"透明解除キー: {_modActive} → {mod}");
                _modActive = mod;
                ApplyClickThrough();
            }

            // 接近判定
            var near = false;
            var prevNear = _near;
            if (App.Settings.ProximityEnabled)
            {
                var cur = System.Windows.Forms.Cursor.Position;
                var dpi = Dpi;
                var x = Left * dpi; var y = Top * dpi;
                var w = ActualWidth * dpi; var h = ActualHeight * dpi;

                // ウィンドウ矩形の外側からの距離(内側なら 0)
                var dx = Math.Max(Math.Max(x - cur.X, cur.X - (x + w)), 0);
                var dy = Math.Max(Math.Max(y - cur.Y, cur.Y - (y + h)), 0);
                near = Math.Sqrt(dx * dx + dy * dy) <= App.Settings.ProximityDistance;
            }
            _near = near;
            if (near != prevNear)
                Logger.Info($"接近判定: {prevNear} → {near}");

            // 目標不透明度: 解除キー中/メニュー中は完全表示 → 接近時 → 通常
            var target = (_modActive || _menuOpen) ? 1.0
                : _near ? App.Settings.ProximityOpacity
                : App.Settings.WindowOpacity;

            if (Math.Abs(target - _lastFadeTarget) > 0.001)
            {
                Logger.Info($"フェード: {Math.Round(_lastFadeTarget, 3)} → {Math.Round(target, 3)} (near={_near}, mod={_modActive}, menu={_menuOpen})");
                _lastFadeTarget = target;
                FadeTo(target);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("インタラクション監視に失敗", ex);
            try { _proximityTimer?.Stop(); } catch { }
        }
    }

    private void FadeTo(double opacity)
    {
        try
        {
            var anim = new DoubleAnimation(
                opacity,
                TimeSpan.FromMilliseconds(App.Settings.FadeDurationMs))
            {
                FillBehavior = FillBehavior.HoldEnd, // GPU コンポジションで滑らかに
            };
            anim.EasingFunction = App.Settings.FadeEasing switch
            {
                "linear" => null,
                "easein" => new QuadraticEase { EasingMode = EasingMode.EaseIn },
                _ => new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            BeginAnimation(OpacityProperty, anim);
        }
        catch (Exception ex)
        {
            Logger.Error("フェードに失敗", ex);
            Opacity = opacity;
        }
    }

    // ---------- 設定反映(適用ボタン/設定画面を閉じた後) ----------
    public void ApplySettingsFromDialog()
    {
        if (!IsLoaded) return; // 閉じた窓には反映しない
        try
        {
            Logger.Info($"設定反映: monitor={_monitorDevice}");
            RebuildTextVisuals();
            ApplyTopmost();
            ApplyClickThrough();

            BeginAnimation(OpacityProperty, null); // アニメーションを解放してから
            Opacity = App.Settings.WindowOpacity;

            StartProximityWatch();

            if (string.IsNullOrEmpty(_monitorDevice))
            {
                // 単一モード: 対象モニターへ移動してから、そのモニター内でプリセット整列
                // (#6: プリセットありでも対象モニター変更が無視されない順序)
                ApplyTargetMonitor();
                if (!string.IsNullOrWhiteSpace(App.Settings.PositionPreset))
                    ApplyPreset(App.Settings.PositionPreset);
            }
            // マルチモニタ同時表示時は担当モニタ内の現在位置を維持

            ClampToScreen();
            UpdateClock();
            App.Settings.Save();
        }
        catch (Exception ex)
        {
            Logger.Error("設定反映に失敗", ex);
        }
    }

    // ---------- 右クリックメニュー ----------
    private void BuildContextMenu()
    {
        var miSettings = new MenuItem { Header = L.T("menu.settings") };
        miSettings.Click += (_, _) => ShowSettings();

        var miTopmost = new MenuItem { Header = L.T("menu.topmost"), IsCheckable = true };
        miTopmost.Click += (_, _) =>
        {
            // 開いた時点で同期済みの最新状態を反転(#7)
            App.Settings.Topmost = !App.Settings.Topmost;
            App.ApplyToAllClocks();
            App.Settings.Save();
        };

        var miClickThrough = new MenuItem { Header = L.T("menu.clickthrough"), IsCheckable = true };
        miClickThrough.Click += (_, _) =>
        {
            App.Settings.ClickThrough = !App.Settings.ClickThrough;
            App.ApplyToAllClocks();
            App.Settings.Save();
        };

        // 位置プリセット サブメニュー(位置のみ即時反映)
        var presetMenu = new MenuItem { Header = L.T("menu.positionPreset") };
        foreach (var (label, tag) in new[]
        {
            (L.T("preset.topleft"), "topleft"), (L.T("preset.topright"), "topright"),
            (L.T("preset.bottomleft"), "bottomleft"), (L.T("preset.bottomright"), "bottomright"),
            (L.T("preset.center"), "center"),
        })
        {
            var tag2 = tag;
            var mi = new MenuItem { Header = label };
            mi.Click += (_, _) => App.ApplyPositionPreset(tag2);
            presetMenu.Items.Add(mi);
        }

        // Windows 自動起動(チェックは開くたびに同期)
        var miAutoStart = new MenuItem { Header = L.T("menu.autostart"), IsCheckable = true };
        miAutoStart.Click += (_, _) =>
        {
            App.Settings.AutoStart = miAutoStart.IsChecked;
            App.SetAutoStart(miAutoStart.IsChecked);
            App.Settings.Save();
        };

        // このアプリについて(設定画面の情報タブへ)
        var miAbout = new MenuItem { Header = L.T("menu.about") };
        miAbout.Click += (_, _) => ShowSettings("info");

        var miExit = new MenuItem { Header = L.T("menu.exit") };
        // アプリ全体を終了(時計1つの Close ではない)(#8)
        miExit.Click += (_, _) => Application.Current.Shutdown();

        // メニュー表示中はクリックスルー解除(閉じたら復帰)+ 最新状態へ同期(#7)
        ClockMenu.Opened += (_, _) =>
        {
            _menuOpen = true;
            ApplyClickThrough();
            miTopmost.IsChecked = App.Settings.Topmost;
            miClickThrough.IsChecked = App.Settings.ClickThrough;
            miAutoStart.IsChecked = App.Settings.AutoStart;
        };
        ClockMenu.Closed += (_, _) => { _menuOpen = false; ApplyClickThrough(); };

        ClockMenu.Items.Clear();
        ClockMenu.Items.Add(miSettings);
        ClockMenu.Items.Add(presetMenu);
        ClockMenu.Items.Add(new Separator());
        ClockMenu.Items.Add(miTopmost);
        ClockMenu.Items.Add(miClickThrough);
        ClockMenu.Items.Add(miAutoStart);
        ClockMenu.Items.Add(new Separator());
        ClockMenu.Items.Add(miAbout);
        ClockMenu.Items.Add(miExit);
    }

    // ---------- 入力 ----------
    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (e.ClickCount == 2)
            {
                ShowSettings();
                return;
            }
            if (e.ButtonState != MouseButtonState.Pressed) return;

            // 設定画面表示中に時計がクリックされたら、設定画面を1回だけ前面へ
            if (App.SettingsWindowOpen)
                App.BringSettingsToFront();

            BeginDrag();
        }
        catch (Exception ex)
        {
            Logger.Error("ドラッグ開始に失敗", ex);
        }
    }

    /// <summary>
    /// 自前ドラッグの開始。OS のウィンドウ移動ループ(DragMove)は上端を画面内に
    /// 留めてしまうため、マウスキャプチャ + 位置計算で動かす(ガードOFFなら上下左右すべて自由)。
    /// </summary>
    private void BeginDrag()
    {
        _dragCursorStartPx = System.Windows.Forms.Cursor.Position;
        _dragLeftStart = Left;
        _dragTopStart = Top;
        _dragDpiStart = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        _dragging = true;

        Mouse.Capture(this, CaptureMode.SubTree);
        PreviewMouseMove += OnDragMouseMove;
        PreviewMouseLeftButtonUp += OnDragMouseUp;
        LostMouseCapture += OnDragLostCapture;
    }

    private void OnDragMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (Math.Abs(dpi - _dragDpiStart) > 0.01)
            {
                // モニタ間で拡大率が変わったら基準を取り直す(座標の飛びを防ぐ)
                _dragCursorStartPx = System.Windows.Forms.Cursor.Position;
                _dragLeftStart = Left;
                _dragTopStart = Top;
                _dragDpiStart = dpi;
                return;
            }

            var p = System.Windows.Forms.Cursor.Position;
            var dx = (p.X - _dragCursorStartPx.X) / dpi;
            var dy = (p.Y - _dragCursorStartPx.Y) / dpi;
            var (nl, nt) = ComputeGuardPosition(_dragLeftStart + dx, _dragTopStart + dy, dpi);
            Left = nl;
            Top = nt;
        }
        catch (Exception ex)
        {
            Logger.Error("ドラッグ中の位置計算に失敗", ex);
        }
    }

    private void OnDragMouseUp(object sender, MouseButtonEventArgs e) => FinishDrag();

    private void OnDragLostCapture(object sender, MouseEventArgs e) => FinishDrag();

    /// <summary>ドラッグ終了: 位置を確定して保存する(ガードOFFなら画面外のまま保存)。</summary>
    private void FinishDrag()
    {
        if (!_dragging) return;
        _dragging = false;

        PreviewMouseMove -= OnDragMouseMove;
        PreviewMouseLeftButtonUp -= OnDragMouseUp;
        LostMouseCapture -= OnDragLostCapture;
        Mouse.Capture(null);

        ClampToScreen(); // ガードON時の保険(オフなら何もしない)

        // ユーザーの手動移動でプリセットを解除(#6: 再起動後も手動位置を維持)
        App.Settings.PositionPreset = "";
        // ドラッグ終了時に即保存(強制終了されても位置が残る)
        SavePosition();
        App.Settings.Save();
    }

    private void OnContextMenuRequest(object sender, MouseButtonEventArgs e)
        => ClockMenu.IsOpen = true;

    public void ShowSettings(string initialTab = "")
    {
        try
        {
            if (App.SettingsWindowOpen)
            {
                // 既に開いている場合は前面へ出してタブだけ切り替える
                App.BringSettingsToFront();
                if (initialTab.Length > 0) App.SelectSettingsTab(initialTab);
                return;
            }

            // モードレスで開く(ShowDialogは全ウィンドウを無効化し時計が反応しなくなるため)
            App.SettingsWindowOpen = true;
            App.PendingSettingsTab = initialTab;
            var dlg = new SettingsWindow();
            dlg.Closed += (_, _) =>
            {
                App.SettingsWindowOpen = false;
                App.ApplyToAllClocks();
            };
            dlg.Show();
            // 開く時は通常表示。時計がクリックされた時だけ前面に上げる(ShowSettingsのクリック処理)
        }
        catch (Exception ex)
        {
            Logger.Error("設定画面オープン失敗", ex);
        }
    }
}
