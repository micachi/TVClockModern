using System;
using System.Linq;
using System.Windows.Threading;
using Application = System.Windows.Application;

namespace TVClockModern;

/// <summary>
/// 「常に手前」が失われないように維持する番犬。
///
/// 背景: WS_EX_TOPMOST は一度付けただけでは永続しない。
///  - 別の常駐アプリ(最前面を主張するユーティリティ/トースト等)が後から
///    最前面帯に入ると、後勝ちでそのウィンドウの下に潜る
///  - フルスクリーン解除 / ロック解除 / モニタ構成変更 / DWM リセット等で
///    最前面フラグや z 順がリセットされることがある
/// WPF の Window.Topmost は「値が変化した時」しか反映しないため、
/// 値が true のまま実状態だけ失われたケースを検出できない。
///
/// 対策:
///  - フォアグラウンド変更 (EVENT_SYSTEM_FOREGROUND) を WinEvent で受けて即座に再主張
///  - 取りこぼし用に 1 秒周期の保険でフラグ消失をチェックして再主張
///  - いずれも SWP_NOACTIVATE でフォーカスは奪わない
/// </summary>
internal static class TopmostKeeper
{
    private const int WatchdogMs = 1000;
    private const int MinForceIntervalMs = 250; // 連続イベントでの過剰な再主張を抑える

    private static NativeMethods.WinEventProc? _proc;   // デリゲートの GC 対策で保持
    private static IntPtr _hook;
    private static DispatcherTimer? _timer;
    private static int _lastForceTick = Environment.TickCount - MinForceIntervalMs;

    public static void Start()
    {
        if (_timer is not null) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        try
        {
            _proc = OnForegroundChanged;
            _hook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _proc, 0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (_hook == IntPtr.Zero)
                Logger.Error("WinEvent フック設定に失敗", new InvalidOperationException("SetWinEventHook が NULL"));
        }
        catch (Exception ex)
        {
            Logger.Error("WinEvent フック設定に失敗", ex);
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(WatchdogMs),
        };
        _timer.Tick += (_, _) => RaiseAll(force: false);
        _timer.Start();
        Logger.Info("常に手前の番犬を開始");
    }

    public static void Stop()
    {
        try { _timer?.Stop(); } catch { }
        _timer = null;
        try
        {
            if (_hook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hook);
        }
        catch (Exception ex)
        {
            Logger.Error("WinEvent フック解除に失敗", ex);
        }
        _hook = IntPtr.Zero;
        _proc = null;
    }

    private static void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint thread, uint time)
    {
        // フックコールバックはフックを張ったスレッド(UI スレッド)に届くが、
        // 念のためディスパッチャ経由にしておく。
        try
        {
            var app = Application.Current;
            if (app is null) return;
            if (app.Dispatcher.CheckAccess()) RaiseAll(force: true);
            else app.Dispatcher.BeginInvoke(() => RaiseAll(force: true));
        }
        catch (Exception ex)
        {
            Logger.Error("前面変更時の再主張に失敗", ex);
        }
    }

    /// <summary>全時計の「常に手前」を再主張する。必ず UI スレッドで実行される。</summary>
    /// <param name="force">true: フラグが残っていても最前面帯の先頭へ上げ直す。</param>
    public static void RaiseAll(bool force)
    {
        var app = Application.Current;
        if (app is null) return;
        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(() => RaiseAll(force));
            return;
        }
        if (!App.Settings.Topmost) return;

        if (force)
        {
            var now = Environment.TickCount;
            if (unchecked(now - _lastForceTick) < MinForceIntervalMs) return;
            _lastForceTick = now;
        }

        foreach (var clock in App.Clocks.ToList())
        {
            try { clock.EnsureTopmost(force); }
            catch (Exception ex) { Logger.Error("常に手前の維持に失敗", ex); }
        }
    }
}
