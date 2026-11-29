using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using QuotaMonitor.Core;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace QuotaMonitor.Desktop;

public partial class MonitorWindow : Window
{
    private const string RunSetting = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "AntigravityQuotaMonitor";
    private readonly MonitorState monitorState;
    private readonly AgySource source = new();
    private readonly Schedule schedule = new(DateTimeOffset.UtcNow);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, Snapshot> snapshots = new();
    private readonly Forms.NotifyIcon tray;
    private readonly TaskbarWidget taskbarWidget;
    private readonly Drawing.Icon darkTrayIcon = LoadTrayIcon("tray-dark.ico");
    private readonly Drawing.Icon lightTrayIcon = LoadTrayIcon("tray-light.ico");
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.ToolStripMenuItem trayRefresh;
    private readonly string settingsPath = System.IO.Path.Combine(App.Data, "settings.json");
    private Settings settings;
    private bool ready, stopped, busy, locked, suspended, trayHintShown;
    private bool networkAvailable = true;
    private bool loginStarting, loginSubmitting, loginAlertSent;
    private int pathGeneration;
    private DateTimeOffset resumeAfter;
    private DateTime scannedStatus;
    private string? operationStatus;
    private AgyLoginSession? loginSession;
    private string? loginLaunchError;
    private string? loginGuidance;
    private string? dismissedNotice;
    private Row[] rendered = [];

    private record Settings(string Path, bool Notifications = true, bool StatusLine = false,
        bool Taskbar = false, int TaskbarX = 0, int TaskbarY = 0, bool TaskbarLeft = false,
        QuotaPoolId[]? TaskbarPools = null);
    private record PoolChoice(QuotaPoolId Id, string Label)
    {
        public bool Selected { get; set; }
    }
    private record Row(string Title, string Subtitle, string Window, string Remaining,
        string Status, string Severity, Brush Brush, Brush Tint, Brush Bar, double Percent,
        Visibility PaceVisibility, GridLength PaceLeft, GridLength PaceRight, string? PaceHint,
        string Reset, string Source, string Sample, string Detail);
    private record PeriodChoice(string? Id)
    {
        public override string ToString() => Id is null ? "全部周期" : Period(Id);
    }
    // Shared, frozen tints keep row records value-equal across repaints so the
    // list is only rebound when a reading actually changes.
    private static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0x8D, 0x9E)));
    private static readonly Brush MutedTint = Freeze(new SolidColorBrush(Color.FromRgb(0xF0, 0xF3, 0xF6)));
    private static readonly Brush OkTint = Freeze(new SolidColorBrush(Color.FromRgb(0xEA, 0xF4, 0xEE)));
    private static readonly Brush OkBar = Freeze(new SolidColorBrush(Color.FromRgb(0x8C, 0xA3, 0xB6)));

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    // Windows 11 lets the native caption follow the in-app header colour. On
    // older builds the attribute is rejected and the stock light frame stays.
    private void ApplyTitleBar()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        // DWM colours are COLORREF (0x00BBGGRR), not the RGB order used in XAML.
        int on = 1, caption = 0x00261B10, text = 0x00F6F0E8;
        DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public MonitorWindow()
    {
        InitializeComponent();
        taskbarWidget = new TaskbarWidget(ShowPanel);
        settings = LoadSettings();
        monitorState = new(System.IO.Path.Combine(App.Data, "history.db"));
        if (monitorState.Cooldown() is { } cooldown) schedule.Restore(cooldown);
        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开额度面板", null, (_, _) => Dispatch(ShowPanel));
        trayRefresh = new("刷新额度", null, (_, _) => Dispatch(() => _ = Refresh(true)));
        menu.Items.Add(trayRefresh);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatch(() => Application.Current.Shutdown()));
        tray = new() { Text = "AGQuotaMonitor · 待查询", Icon = TrayIconForTheme(), ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Dispatch(ShowPanel);
        tray.BalloonTipClicked += (_, _) => Dispatch(() =>
        {
            Views.SelectedIndex = 0;
            ShowPanel();
        });
        BridgeCommand.Text = $"\"{Environment.ProcessPath}\" --status-line";
        CliPath.Text = settings.Path;
        Notifications.IsChecked = settings.Notifications;
        StatusLineEnabled.IsChecked = settings.StatusLine;
        TaskbarEnabled.IsChecked = settings.Taskbar;
        TaskbarAnchor.SelectedIndex = settings.TaskbarLeft ? 1 : 0;
        ShowTaskbarOffsets();
        AutoStart.IsChecked = StartupValue() is not null;
        SourceFilter.SelectedIndex = SourceFilter.Items.Add("全部来源");
        ready = true;
        PreviewKeyDown += KeyPressed;
        BeginEntrance();
        SourceInitialized += (_, _) => ApplyTitleBar();
        Loaded += (_, _) => FitToWorkArea();
        if (new System.Windows.Interop.WindowInteropHelper(this).Handle != IntPtr.Zero) ApplyTitleBar();
    }

    // The default size is tuned for a 1080p panel at 100%. On a high-DPI
    // display the same DIP size can exceed the work area, which clips the
    // footer, so the window shrinks to fit and stays centred.
    private void FitToWorkArea()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        // Screen reports physical pixels; Window sizes are DIPs, so divide by
        // the window's own DPI scale instead of trusting SystemParameters.
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = Forms.Screen.FromHandle(handle).WorkingArea;
        var workWidth = area.Width / dpi.DpiScaleX;
        var workHeight = area.Height / dpi.DpiScaleY;
        var left = area.Left / dpi.DpiScaleX;
        var top = area.Top / dpi.DpiScaleY;
        var width = Math.Min(Width, Math.Max(MinWidth, workWidth - 32));
        var height = Math.Min(Height, Math.Max(MinHeight, workHeight - 32));
        if (width >= Width && height >= Height) return;
        Width = width;
        Height = height;
        Left = left + (workWidth - width) / 2;
        Top = top + (workHeight - height) / 2;
    }

    public void Start(bool trayStartup = false)
    {
        timer.Tick += OnTick;
        SystemEvents.UserPreferenceChanged += ThemeChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.SessionSwitch += SessionChanged;
        networkAvailable = NetworkInterface.GetIsNetworkAvailable();
        NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
        if (trayStartup)
        {
            resumeAfter = DateTimeOffset.UtcNow.AddSeconds(10);
            schedule.Advance(resumeAfter);
        }
        timer.Start();
        OnTick(null, EventArgs.Empty);
    }

    public void Stop()
    {
        if (stopped) return;
        stopped = true;
        timer.Stop();
        taskbarWidget.Dispose();
        lifetime.Cancel();
        CloseLoginSession();
        SystemEvents.UserPreferenceChanged -= ThemeChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        SystemEvents.SessionSwitch -= SessionChanged;
        NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        tray.Visible = false;
        tray.Dispose();
        darkTrayIcon.Dispose();
        lightTrayIcon.Dispose();
        menu.Dispose();
        monitorState.Dispose();
    }

    public void ShowPanel()
    {
        if (stopped) return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        BeginEntrance();
        Paint();
    }

    private void Dispatch(Action action)
    {
        if (!stopped && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action);
    }

    private void BeginEntrance()
    {
        // A short lift-in: content fades and rises 8px once, never on repaint.
        if (Content is not FrameworkElement root) return;
        root.Opacity = 0;
        var transform = root.RenderTransform as TranslateTransform ?? new TranslateTransform();
        root.RenderTransform = transform;
        transform.Y = 8;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (stopped || suspended) return;
        var now = DateTimeOffset.UtcNow;
        if (settings.StatusLine) ReadStatus(now);
        Paint();
        if (!busy && networkAvailable && now >= resumeAfter && schedule.Allows(now, false)) _ = Refresh(false);
    }

    private async Task Refresh(bool manual)
    {
        if (stopped || suspended || busy || !networkAvailable) return;
        var now = DateTimeOffset.UtcNow;
        if (now < resumeAfter || !schedule.Allows(now, manual)) return;
        busy = true;
        var generation = pathGeneration;
        operationStatus = null;
        if (manual) dismissedNotice = null;
        Paint();
        StartRefreshMotion();
        try
        {
            var result = await source.ReadAsync(settings.Path, lifetime.Token);
            if (stopped || generation != pathGeneration) return;
            now = DateTimeOffset.UtcNow;
            schedule.Complete(result, now, Interval(), .9 + Random.Shared.NextDouble() * .2);
            if (result.Error == Failure.RateLimited) monitorState.SetCooldown(schedule.NotBefore);
            if (schedule.NeedsLogin && !loginAlertSent)
            {
                loginAlertSent = true;
                tray.ShowBalloonTip(8000, "反重力登录已过期",
                    "登录凭据（Refresh Token）已过期，请打开面板点击「重新登录」完成浏览器验证。",
                    Forms.ToolTipIcon.Warning);
            }
            if (result.Error == Failure.None)
            {
                loginAlertSent = false;
                loginLaunchError = null;
                loginGuidance = null;
                CloseLoginSession();
                AuthCodeInput.Text = string.Empty;
                monitorState.SetCooldown(null);
            }
            if (result.Snapshot is { } snapshot) Apply(snapshot, now);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                    or ArgumentException or InvalidOperationException)
        {
            if (!stopped)
            {
                schedule.Complete(Reading.Fail(Failure.Temporary), DateTimeOffset.UtcNow, Interval());
                operationStatus = "无法完成查询或保存，请稍后重试";
            }
        }
        finally
        {
            busy = false;
            if (!stopped)
            {
                StopRefreshMotion();
                Paint();
            }
        }
    }

    private void ReadStatus(DateTimeOffset now)
    {
        try
        {
            var file = new FileInfo(App.StatusPath);
            if (!file.Exists || file.Length > 524288 || file.LastWriteTimeUtc == scannedStatus) return;
            var report = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(App.StatusPath));
            scannedStatus = file.LastWriteTimeUtc;
            if (report is not { Source: "CLI 状态栏", Account.Length: 64, Buckets.Count: > 0 and <= 500 } ||
                report.Observed > now || now - report.Observed > Schedule.StatusLineWindow) return;
            schedule.ObserveStatusLine(report.Observed, now);
            loginAlertSent = false;
            loginLaunchError = null;
            loginGuidance = null;
            CloseLoginSession();
            if (snapshots.TryGetValue(report.Source, out var existing) && existing.Observed >= report.Observed) return;
            Apply(report, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        { operationStatus = "无法读取或保存状态栏采样"; }
    }

    private void Apply(Snapshot snapshot, DateTimeOffset now)
    {
        snapshots.TryGetValue(snapshot.Source, out var prior);
        snapshots[snapshot.Source] = SnapshotCache.Update(prior, snapshot);
        var notices = settings.Notifications ? monitorState.UpdateAlerts(snapshot, now) : [];
        if (notices.Count > 0)
        {
            var notice = notices.OrderByDescending(n => n.Severity).First();
            var others = notices.Count > 1 ? $"，另有 {notices.Count - 1} 个额度窗口" : "";
            tray.ShowBalloonTip(6000, "反重力额度提醒", notice.Text + others,
                notice.Severity == 2 ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Warning);
        }
        if (!SourceFilter.Items.Contains(snapshot.Source)) SourceFilter.Items.Add(snapshot.Source);
    }

    private TimeSpan Interval()
    {
        if (locked || Forms.SystemInformation.PowerStatus.PowerLineStatus == Forms.PowerLineStatus.Offline)
            return TimeSpan.FromMinutes(30);
        if (IsVisible) return TimeSpan.FromMinutes(5);
        var now = DateTimeOffset.UtcNow;
        var healthy = snapshots.TryGetValue("CLI", out var cli) &&
            cli.Buckets.Where(b => !b.Disabled && b.Fraction is not null).ToArray() is { Length: > 0 } active &&
            active.All(b => b.Fraction > .30 && (b.Reset is null || b.Reset > now.AddMinutes(30)));
        return TimeSpan.FromMinutes(healthy ? 20 : 15);
    }

    private void Paint()
    {
        if (!ready || stopped) return;
        var now = DateTimeOffset.UtcNow;
        var selected = SourceFilter.SelectedItem as string;
        var view = snapshots.Values.Where(s => selected is null or "全部来源" || s.Source == selected).ToArray();
        var actual = snapshots.Values.OrderByDescending(s => s.Account is not null).ThenByDescending(s => s.Observed)
            .FirstOrDefault(s => s.Buckets.Any(b => !Stale(s, b, now) && b.Fraction is not null));
        var active = actual?.Buckets.Where(b => !Stale(actual, b, now) && !b.Disabled).ToArray() ?? [];
        var minimum = active.Length > 0 ? active.Min(b => b.Fraction) : null;
        var past = actual?.Buckets.Any(b => !b.Disabled && Stale(actual, b, now)) ?? false;
        var quotaStatus = minimum is <= .05 ? " · 紧急" : minimum is <= .20 ? " · 偏低" : "";
        var tooltip = minimum is { } fraction ? $"{actual!.Source} · 最低 {fraction:P0}{quotaStatus}{(past ? " · 部分过期" : "")}"
            : "AGQuotaMonitor · 等待查询";
        tooltip = tooltip.Length > 63 ? tooltip[..60] + "..." : tooltip;
        if (tray.Text != tooltip) tray.Text = tooltip;
        var pools = QuotaPools.Collect(snapshots.Values.OrderByDescending(s => s.Account is not null)
            .ThenByDescending(s => s.Observed), now, SnapshotMaxAge);
        var selectedPools = QuotaPools.Select(pools, settings.TaskbarPools ?? []);
        RefreshTaskbarPoolChoices(pools, selectedPools);
        if (settings.Taskbar)
        {
            var columns = selectedPools.Length == 0
                ? [new TaskbarWidget.PoolColumn(null, QuotaPools.DefaultPeriods(pools, actual?.Source))]
                : TaskbarPoolColumns(selectedPools);
            var placement = taskbarWidget.Update(settings.TaskbarLeft, settings.TaskbarX, settings.TaskbarY,
                columns, UsesLightTaskbar());
            TaskbarStatus.Text = placement switch
            {
                TaskbarWidget.Placement.Visible => "主任务栏已显示 5h 和 1w 额度。",
                TaskbarWidget.Placement.Shifted => "已显示在主任务栏，位置已让开其他小组件。",
                TaskbarWidget.Placement.Occupied => "任务栏没有空位，暂时从系统托盘查看。",
                _ => "主任务栏暂不可嵌入，仍可从托盘查看额度。"
            };
        }
        else TaskbarStatus.Text = "小组件已关闭；开启开关后才会在主任务栏显示。";
        var canManual = !suspended && networkAvailable && !busy && now >= resumeAfter && schedule.Allows(now, true);
        RefreshButton.IsEnabled = canManual;
        trayRefresh.Enabled = canManual;
        if (loginSession is { IsActive: false } && !loginSubmitting)
        {
            CloseLoginSession();
            if (schedule.NeedsLogin && loginLaunchError is null)
                loginGuidance = "登录会话已结束，请重新点击「重新登录」拉起浏览器获取最新代码。";
        }
        var needsLogin = schedule.NeedsLogin;
        var waitingCode = loginSession is { IsActive: true };
        LoginActions.Visibility = needsLogin ? Visibility.Visible : Visibility.Collapsed;
        DismissNoticeButton.Visibility = needsLogin ? Visibility.Collapsed : Visibility.Visible;
        OpenCliLoginButton.IsEnabled = needsLogin && !busy && !suspended && !loginStarting && !loginSubmitting;
        OpenCliLoginButton.Content = loginStarting ? "正在拉起…" : waitingCode ? "重新拉起登录页" : "重新登录";
        OpenCliLoginButton.Style = (Style)FindResource(waitingCode ? "GhostButton" : "PrimaryButton");
        CopyLoginUrlButton.Visibility = needsLogin && waitingCode ? Visibility.Visible : Visibility.Collapsed;
        CopyLoginUrlButton.IsEnabled = !loginStarting && !loginSubmitting;
        VerifyLoginButton.IsEnabled = needsLogin && !busy && !suspended && !loginStarting && !loginSubmitting &&
            (schedule.LastError != Failure.RateLimited || now >= schedule.NotBefore);
        AuthCodePlaceholder.Visibility = string.IsNullOrEmpty(AuthCodeInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        AuthCodePlaceholder.Text = waitingCode
            ? "在此粘贴浏览器登录后显示的验证代码（或回调链接），按 Enter 提交"
            : "请先点击「重新登录」拉起浏览器，再在此粘贴登录验证代码";
        AuthCodeInput.IsEnabled = needsLogin && !loginSubmitting;
        PasteAuthCodeButton.IsEnabled = needsLogin && !loginSubmitting;
        SubmitAuthCodeButton.Content = loginSubmitting ? "验证中…" : "提交验证码";
        SubmitAuthCodeButton.IsEnabled = needsLogin && waitingCode && !loginStarting && !loginSubmitting &&
            !string.IsNullOrWhiteSpace(AuthCodeInput.Text);

        // Filters keep stable object identity so keyboard navigation is not reset.
        var periods = view.SelectMany(s => s.Buckets).Select(b => b.Window).Distinct().Order().Select(p => new PeriodChoice(p))
            .Prepend(new PeriodChoice(null)).ToArray();
        if (PeriodFilter.ItemsSource is not PeriodChoice[] oldPeriods || !oldPeriods.SequenceEqual(periods))
        {
            var prior = PeriodFilter.SelectedItem as PeriodChoice;
            PeriodFilter.ItemsSource = periods;
            PeriodFilter.SelectedItem = periods.Contains(prior) ? prior : periods[0];
        }
        var period = (PeriodFilter.SelectedItem as PeriodChoice)?.Id;
        var rows = view.SelectMany(s => s.Buckets.Where(b => period is null || period == b.Window)
            .Select(b => MakeRow(s, b, now))).ToArray();
        if (!rows.SequenceEqual(rendered))
        {
            var selectedRow = QuotaList.SelectedItem as Row;
            QuotaList.ItemsSource = rows;
            rendered = rows;
            if (selectedRow is not null)
                QuotaList.SelectedItem = rows.FirstOrDefault(r =>
                    r.Title == selectedRow.Title && r.Source == selectedRow.Source && r.Window == selectedRow.Window);
        }
        var showEmpty = rows.Length == 0;
        EmptyQuota.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        QuotaList.Visibility = showEmpty ? Visibility.Collapsed : Visibility.Visible;

        MinimumValue.Text = minimum is { } lowest ? lowest.ToString("P0") : "—";
        MinimumValue.Foreground = minimum is <= .05 ? (Brush)FindResource("Critical") :
            minimum is <= .20 ? (Brush)FindResource("Warning") : (Brush)FindResource("Ink");
        WindowCount.Text = active.Length.ToString(CultureInfo.CurrentCulture);
        SourceCount.Text = view.Length.ToString(CultureInfo.CurrentCulture);
        Summary.Text = view.Length switch
        {
            0 => "等待首次查询",
            1 => Identity(view[0]),
            _ => $"{view.Length} 个独立来源"
        };
        SummaryPlan.Text = actual?.Plan is { Length: > 0 } plan ? plan : actual?.Account is null ? "账号未核验" : "CLI 账号";
        SummarySampled.Text = actual is null ? "" : $"  · 采样于 {Date(actual.Observed)}";

        var urgent = rendered.Where(r => r.Severity == "critical").Select(r => r.Title).Take(2).ToArray();
        LowQuotaBar.Visibility = urgent.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (urgent.Length > 0) LowQuotaText.Text = $"{string.Join("、", urgent)} 已低于 5%，建议切换模型或等待重置。";

        var last = snapshots.Values.Max(s => (DateTimeOffset?)s.Observed);
        var status = suspended ? "已暂停" : !networkAvailable ? "未连接网络" : busy ? "正在读取额度" :
            operationStatus ?? (schedule.PendingLoginConfirmation ? "登录状态待二次确认，稍后静默复检" : schedule.LastError switch
        {
            Failure.None => last is null ? "等待首次查询" : "运行正常",
            Failure.Missing => "未找到 agy.exe，请在设置中选择",
            Failure.Login => "登录已过期，请重新登录",
            Failure.Denied => "当前账号无权查询额度",
            Failure.Preflight => "外网或代理未就绪，保留上次读数",
            Failure.Offline => "网络不可达，保留上次读数",
            Failure.RateLimited => "查询速率受限，冷却中",
            Failure.Unsupported => "CLI 版本或报告格式不受支持",
            _ => "查询暂时失败，稍后自动重试"
        });
        Status.Text = last is { } time ? $"{status}  ·  上次成功 {Clock(time)}" : status;
        NextQuery.Text = !networkAvailable ? "等待联网" :
            needsLogin ? (waitingCode ? "等待输入验证码" : "等待重新登录") :
            schedule.HasFreshStatusLine(now) && schedule.FreshStatusUntil is { } freshUntil ? $"状态栏有效 · 免冷启至 {Clock(freshUntil)}" :
            schedule.WaitsForUser ? "等待手动刷新" :
            $"下次查询 {Clock(schedule.Next >= resumeAfter ? schedule.Next : resumeAfter)}";
        StatusDot.Fill = (Brush)FindResource(suspended || !networkAvailable || schedule.LastError is Failure.Login or Failure.Denied
            or Failure.Missing or Failure.Unsupported ? "Critical" : busy || schedule.LastError != Failure.None ? "Warning" : "Success");
        LiveDot.Opacity = busy ? 0.45 : 1;

        var notice = !networkAvailable
            ? "当前未连接网络，已暂停查询（不会触发登录流程）；联网后将自动恢复。"
            : schedule.LastError switch
            {
                Failure.Preflight => "外网或代理连通性预检未通过，已跳过本次 CLI 查询（不会触发登录流程）；网络或代理恢复后将自动重试。",
                Failure.Offline => "连接官方服务超时或网络中断，保留上次读数，稍后自动重试。",
                Failure.Missing => "没有找到官方 agy.exe。可在设置中选择它，或先安装官方 CLI。",
                Failure.Unsupported => "当前 agy 版本或额度报告格式不受支持，读数暂不可用。",
                Failure.Denied => "当前账号没有额度查询权限，请确认账号与套餐。",
                Failure.RateLimited => needsLogin ? $"查询限流，请在 {Clock(schedule.NotBefore)} 后再验证。" :
                    "查询被官方接口限流，已进入冷却并会在允许时自动重试。",
                _ => null
            };
        if (needsLogin)
        {
            var guide = loginLaunchError ?? loginGuidance ??
                "登录凭据（Refresh Token）已过期，自动轮询已暂停。请点击「重新登录」拉起浏览器，并将登录后显示的代码粘贴到下方输入框。";
            notice = notice is null ? guide : $"{guide}\n{notice}";
        }
        var showNotice = notice is not null && (needsLogin || notice != dismissedNotice);
        NoticeBanner.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        if (showNotice) NoticeText.Text = notice!;

    }

    private TimeSpan SnapshotMaxAge(Snapshot s) =>
        s.Source == "CLI 状态栏" ? Schedule.StatusLineWindow : TimeSpan.FromMinutes(Math.Max(35, Interval().TotalMinutes * 2));

    private bool Stale(Snapshot s, Bucket b, DateTimeOffset now) => b.IsStale(s.Observed, now, SnapshotMaxAge(s));

    private Row MakeRow(Snapshot s, Bucket b, DateTimeOffset now)
    {
        var stale = !b.Disabled && Stale(s, b, now);
        var remaining = b.Disabled ? "已禁用" : b.Fraction is { } fraction ? fraction.ToString("P1", CultureInfo.CurrentCulture) :
            b.Amount is { } amount ? $"{amount:0.##} {b.Unit ?? "单位未披露"}" : "未披露";
        var status = stale ? "过期" : b.Disabled ? "停用" : b.Fraction is <= .05 ? "紧急" :
            b.Fraction is <= .20 ? "偏低" : "正常";
        var severity = stale || b.Disabled ? "muted" : b.Fraction is <= .05 ? "critical" :
            b.Fraction is <= .20 ? "warning" : "ok";
        var brush = severity switch
        {
            "critical" => (Brush)FindResource("Critical"),
            "warning" => (Brush)FindResource("Warning"),
            "muted" => MutedBrush,
            _ => (Brush)FindResource("Ink")
        };
        var tint = severity switch
        {
            "critical" => (Brush)FindResource("CriticalTint"),
            "warning" => (Brush)FindResource("WarningTint"),
            "muted" => MutedTint,
            _ => OkTint
        };
        var percent = b.Fraction is { } pct ? Math.Clamp(pct * 100, 0, 100) : 0;
        var evenPace = QuotaPace.EvenPaceRemaining(b, s.Observed, now, SnapshotMaxAge(s));
        var paceVisibility = evenPace is not null ? Visibility.Visible : Visibility.Collapsed;
        // Quantize to 0.5% steps (<1px on the 150px bar) so the 2s timer does not rebind rows unnecessarily.
        var pacePercent = evenPace is { } pace
            ? Math.Clamp(Math.Round(pace * 200, MidpointRounding.AwayFromZero) / 2.0, 0, 100)
            : 0;
        var paceLeft = new GridLength(pacePercent, GridUnitType.Star);
        var paceRight = new GridLength(100 - pacePercent, GridUnitType.Star);
        string? paceHint = null;
        if (evenPace is not null && b.Fraction is { } actualFraction)
        {
            var diff = Math.Round(actualFraction * 100 - pacePercent, 1);
            paceHint = diff <= -2.0
                ? $"均匀消耗参考：剩余 {pacePercent:0.#}%（消耗偏快，低于参考 {Math.Abs(diff):0.#}%）"
                : diff >= 2.0
                    ? $"均匀消耗参考：剩余 {pacePercent:0.#}%（消耗较慢，高于参考 {diff:0.#}%）"
                    : $"均匀消耗参考：剩余 {pacePercent:0.#}%（接近均匀节奏）";
        }
        // A healthy row keeps ink for its number but gets a soft slate bar, so
        // the table does not read as a row of black blocks.
        var bar = severity == "ok" ? OkBar : brush;
        var reset = b.Reset is { } r ? Date(r) : "—";
        var observed = b.LastObserved ?? s.Observed;
        var subtitle = b.Models is { Length: > 0 } models ? $"含 {models}" :
            b.Disabled ? "官方报告标记为禁用" : b.Unit is { Length: > 0 } unit ? $"计量单位 {unit}" : "共享额度池";
        var detail = $"{b.Group}\n{b.Name}\n{(b.Models is null ? "" : $"模型：{b.Models}\n")}" +
            $"{Identity(s)}\n状态：{status}\n采样：{Date(observed)}\n周期：{Period(b.Window)}" +
            (paceHint is null ? "" : $"\n{paceHint}");
        return new($"{b.Group} · {b.Name}", subtitle, Period(b.Window), remaining, status, severity, brush, tint, bar, percent,
            paceVisibility, paceLeft, paceRight, paceHint, reset, s.Source, $"采样 {Clock(observed)}", detail);
    }

    private static string Identity(Snapshot snapshot) => snapshot.Account is null ? "账号未核验" :
        $"{snapshot.Plan ?? "账号"} · {snapshot.Account[..Math.Min(8, snapshot.Account.Length)]}";
    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm");
    private static string Date(DateTimeOffset time) => time.ToLocalTime().ToString("MM-dd HH:mm");
    private static string Period(string window) => window switch
    {
        "5h" => "5 小时", "weekly" => "周", "daily" => "日", "monthly" => "月", "14d" => "14 天", _ => window
    };

    private void StartRefreshMotion()
    {
        if (RefreshGlyph.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform();
            RefreshGlyph.RenderTransform = rotate;
        }
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever };
        rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        var opacity = new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(900))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        LiveDot.BeginAnimation(OpacityProperty, opacity);
    }

    private void StopRefreshMotion()
    {
        if (RefreshGlyph.RenderTransform is RotateTransform rotate) rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        LiveDot.BeginAnimation(OpacityProperty, null);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 || e.Key == Key.R && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        { _ = Refresh(true); e.Handled = true; }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.D1 or Key.D2)
        { Views.SelectedIndex = e.Key - Key.D1; e.Handled = true; }
        else if (e.Key == Key.Escape)
        { Hide(); e.Handled = true; }
    }

    private void ExportSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (rendered.Length == 0) { SettingsFeedback.Text = "当前没有可复制的读数"; return; }
        var csv = new StringBuilder("额度池/条目,周期,剩余,状态,预计重置,来源,采样\n");
        foreach (var row in rendered)
            csv.AppendLine(string.Join(",", new[] { row.Title, row.Window, row.Remaining, row.Status, row.Reset, row.Source, row.Sample }
                .Select(v => $"\"{v.Replace("\"", "\"\"")}\"")));
        try
        {
            Clipboard.SetText(csv.ToString());
            ShowTransientNotice("已复制当前读数为 CSV。");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException)
        { ShowTransientNotice("剪贴板被占用，请重试。"); }
    }

    private void CopyBridgeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BridgeCommand.Text);
            SettingsFeedback.Text = "状态栏命令已复制";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException)
        { SettingsFeedback.Text = "复制失败，请手动选择命令"; }
    }

    private void DismissNotice(object sender, RoutedEventArgs e)
    {
        dismissedNotice = NoticeText.Text;
        NoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowTransientNotice(string text)
    {
        SettingsFeedback.Text = text;
        operationStatus = text;
        Paint();
    }

    private void OpenSettingsClick(object sender, RoutedEventArgs e) => Views.SelectedIndex = Views.Items.Count - 1;

    private void OpenDataClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(App.Data);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{App.Data}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { SettingsFeedback.Text = "无法打开数据目录"; }
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e) => Dispatch(() =>
    {
        if (e.Mode == PowerModes.Suspend) suspended = true;
        if (e.Mode == PowerModes.Resume)
        {
            suspended = false;
            resumeAfter = DateTimeOffset.UtcNow.AddSeconds(15);
            schedule.Advance(resumeAfter);
        }
    });

    private void SessionChanged(object sender, SessionSwitchEventArgs e) => Dispatch(() =>
    {
        if (e.Reason == SessionSwitchReason.SessionLock) locked = true;
        if (e.Reason == SessionSwitchReason.SessionUnlock) locked = false;
    });

    private void NetworkChanged(object? sender, NetworkAvailabilityEventArgs e) => Dispatch(() =>
    {
        networkAvailable = e.IsAvailable;
        if (e.IsAvailable)
        {
            dismissedNotice = null;
            schedule.Advance(DateTimeOffset.UtcNow.AddSeconds(6));
        }
        Paint();
    });

    private void ThemeChanged(object sender, UserPreferenceChangedEventArgs e) => Dispatch(() =>
    {
        if (stopped) return;
        var icon = TrayIconForTheme();
        if (tray.Icon != icon) tray.Icon = icon;
    });

    private Drawing.Icon TrayIconForTheme() => UsesLightTaskbar() ? darkTrayIcon : lightTrayIcon;

    private static bool UsesLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static Drawing.Icon LoadTrayIcon(string name)
    {
        using var stream = Application.GetResourceStream(new Uri($"pack://application:,,,/AGQuotaMonitor;component/Assets/{name}")).Stream;
        return new Drawing.Icon(stream);
    }

    private Settings LoadSettings()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath)) ?? new(AgySource.DefaultPath); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { return new(AgySource.DefaultPath); }
    }

    private void SaveSettings()
    {
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings));
    }

    private void TaskbarSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        settings = settings with { Taskbar = TaskbarEnabled.IsChecked == true };
        if (!settings.Taskbar)
            taskbarWidget.Dispose();
        SaveTaskbarSettings();
        Paint();
    }

    private void ApplyTaskbarOffsets(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TaskbarOffsetX.Text, out var x) || !int.TryParse(TaskbarOffsetY.Text, out var y))
        {
            SettingsFeedback.Text = "请输入整数像素偏移。";
            return;
        }
        settings = settings with { TaskbarX = TaskbarWidget.ClampOffset(x), TaskbarY = TaskbarWidget.ClampOffset(y) };
        ShowTaskbarOffsets();
        SaveTaskbarSettings();
        Paint();
    }

    private void TaskbarAnchorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || TaskbarAnchor.SelectedIndex < 0) return;
        settings = settings with { TaskbarLeft = TaskbarAnchor.SelectedIndex == 1 };
        SaveTaskbarSettings();
        Paint();
    }

    private void RefreshTaskbarPoolChoices(QuotaPoolReading[] pools, QuotaPoolReading[] selected)
    {
        var chosen = selected.Select(pool => pool.Id).ToHashSet();
        var present = pools.Select(pool => pool.Id).ToHashSet();
        var choices = pools.Concat(selected.Where(pool => !present.Contains(pool.Id)))
            .OrderBy(pool => pool.Id.Name, StringComparer.CurrentCulture).ThenBy(pool => pool.Id.Source, StringComparer.CurrentCulture)
            .Select(pool => new PoolChoice(pool.Id,
                $"{pool.Id.Name} · {pool.Id.Source} · {(present.Contains(pool.Id) ?
                    $"5h {FormatPeriod(pool.Periods.FiveHour)} / 1w {FormatPeriod(pool.Periods.Weekly)}" : "当前未返回")}")
                { Selected = chosen.Contains(pool.Id) }).ToArray();
        if (TaskbarPoolChoices.ItemsSource is not PoolChoice[] previous || !previous.SequenceEqual(choices))
            TaskbarPoolChoices.ItemsSource = choices;
        TaskbarPoolsEmpty.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskbarPoolsScroll.Visibility = choices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TaskbarPoolChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not CheckBox { DataContext: PoolChoice choice } check) return;
        choice.Selected = check.IsChecked == true;
        var selected = (settings.TaskbarPools ?? []).Where(id => id != choice.Id);
        if (choice.Selected) selected = selected.Append(choice.Id);
        settings = settings with { TaskbarPools = selected.ToArray() };
        SaveTaskbarSettings();
        Paint();
    }

    private static string FormatPeriod(double? fraction) => fraction is double value ? value.ToString("P0") : "—";

    private static TaskbarWidget.PoolColumn[] TaskbarPoolColumns(QuotaPoolReading[] pools)
    {
        var names = pools.Select(pool => QuotaPoolLabel.Wrap(pool.Id.Name)).ToArray();
        return pools.Select((pool, i) => new TaskbarWidget.PoolColumn(
            Array.IndexOf(names, names[i]) != Array.LastIndexOf(names, names[i])
                ? QuotaPoolLabel.Wrap($"{i + 1}. {pool.Id.Name}") : names[i],
            pool.Periods))
            .ToArray();
    }

    private void ShowTaskbarOffsets()
    {
        TaskbarOffsetX.Text = TaskbarWidget.ClampOffset(settings.TaskbarX).ToString(CultureInfo.CurrentCulture);
        TaskbarOffsetY.Text = TaskbarWidget.ClampOffset(settings.TaskbarY).ToString(CultureInfo.CurrentCulture);
    }

    private void SaveTaskbarSettings()
    {
        try { SaveSettings(); SettingsFeedback.Text = "任务栏设置已保存"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { SettingsFeedback.Text = "偏移已应用，但无法保存设置。"; }
    }

    private static string? StartupValue()
    {
        try { using var key = Registry.CurrentUser.OpenSubKey(RunSetting); return key?.GetValue(RunName) as string; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try
        {
            if (sender == AutoStart)
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunSetting);
                if (AutoStart.IsChecked == true) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
                else key.DeleteValue(RunName, throwOnMissingValue: false);
            }
            settings = settings with { Notifications = Notifications.IsChecked == true, StatusLine = StatusLineEnabled.IsChecked == true };
            if (!settings.StatusLine)
            {
                snapshots.Remove("CLI 状态栏");
                SourceFilter.Items.Remove("CLI 状态栏");
                if (SourceFilter.SelectedIndex < 0) SourceFilter.SelectedIndex = 0;
                schedule.ClearStatusLine(DateTimeOffset.UtcNow);
            }
            else scannedStatus = default;
            SaveSettings();
            SettingsFeedback.Text = "设置已保存";
            Paint();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AutoStart.IsChecked = StartupValue() is not null;
            SettingsFeedback.Text = "无法保存设置";
        }
    }

    private void ChooseCli(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new() { Title = "选择官方 agy.exe", Filter = "Antigravity CLI (agy.exe)|agy.exe",
            FileName = "agy.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        if (!string.Equals(System.IO.Path.GetFileName(dialog.FileName), "agy.exe", StringComparison.OrdinalIgnoreCase)) return;
        pathGeneration++;
        loginLaunchError = null;
        loginGuidance = null;
        CloseLoginSession();
        snapshots.Remove("CLI");
        settings = settings with { Path = dialog.FileName };
        CliPath.Text = settings.Path;
        try { SaveSettings(); SettingsFeedback.Text = "CLI 路径已保存"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SettingsFeedback.Text = "无法保存 CLI 路径"; }
        _ = Refresh(true);
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => _ = Refresh(true);

    private void VerifyLoginClick(object sender, RoutedEventArgs e)
    {
        schedule.ResetLoginCooldown(DateTimeOffset.UtcNow);
        _ = Refresh(true);
    }

    private void CloseLoginSession()
    {
        loginSession?.Dispose();
        loginSession = null;
    }

    private async void OpenCliLoginClick(object sender, RoutedEventArgs e)
    {
        if (stopped || busy || suspended || !schedule.NeedsLogin || loginStarting || loginSubmitting) return;
        CloseLoginSession();
        loginStarting = true;
        loginLaunchError = null;
        loginGuidance = "正在生成登录链接并拉起浏览器…";
        Paint();
        try
        {
            var started = await AgyLoginSession.StartAsync(settings.Path, lifetime.Token);
            if (stopped) return;
            if (started.AlreadyLoggedIn)
            {
                loginGuidance = "CLI 已处于有效登录状态，正在刷新额度…";
                schedule.ResetLoginCooldown(DateTimeOffset.UtcNow);
                loginStarting = false;
                Paint();
                await Refresh(true);
                return;
            }
            if (started.Session is { } session && started.AuthUri is not null)
            {
                loginSession = session;
                // agy acp --login automatically launches the user's browser once with the generated OAuth URL;
                // CopyLoginUrlButton remains available if the user wants to paste the link into another browser.
                loginGuidance = "已拉起浏览器登录页面。完成授权后，请将页面显示的验证代码粘贴到下方输入框并提交（若浏览器未弹出可点「复制登录链接」）。";
                AuthCodeInput.Focus();
            }
            else
            {
                loginLaunchError = started.Error ?? "无法启动 CLI 登录流程。";
                loginGuidance = null;
            }
        }
        finally
        {
            loginStarting = false;
            if (!stopped) Paint();
        }
    }

    private void CopyLoginUrlClick(object sender, RoutedEventArgs e)
    {
        if (loginSession is not { IsActive: true } session) return;
        try
        {
            Clipboard.SetText(session.AuthUri.AbsoluteUri);
            loginLaunchError = null;
            loginGuidance = "登录链接已复制。在浏览器完成授权后，将页面显示的验证代码粘贴到下方即可。";
        }
        catch (ExternalException)
        {
            loginLaunchError = "剪贴板暂时被占用，请稍后重试复制。";
        }
        Paint();
    }

    private void PasteAuthCodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                AuthCodeInput.Text = AgyLoginSession.CleanCode(Clipboard.GetText());
                AuthCodeInput.CaretIndex = AuthCodeInput.Text.Length;
                AuthCodeInput.Focus();
            }
        }
        catch (ExternalException)
        {
            loginLaunchError = "剪贴板暂时被占用，请直接在输入框按 Ctrl+V 粘贴。";
        }
        Paint();
    }

    private void AuthCodeChanged(object sender, TextChangedEventArgs e) => Paint();

    private void AuthCodeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SubmitAuthCodeAsync();
        }
    }

    private void SubmitAuthCodeClick(object sender, RoutedEventArgs e) => _ = SubmitAuthCodeAsync();

    private async Task SubmitAuthCodeAsync()
    {
        if (stopped || loginStarting || loginSubmitting || !schedule.NeedsLogin) return;
        if (loginSession is not { IsActive: true } session)
        {
            loginLaunchError = "请先点击「重新登录」拉起浏览器，获取与当前登录会话匹配的验证代码。";
            Paint();
            return;
        }
        if (string.IsNullOrWhiteSpace(AuthCodeInput.Text))
        {
            loginLaunchError = "请先粘贴浏览器页面提供的验证代码。";
            Paint();
            return;
        }
        loginSubmitting = true;
        loginLaunchError = null;
        loginGuidance = "正在向官方 CLI 提交验证代码并完成登录…";
        Paint();
        try
        {
            var result = await session.SubmitCodeAsync(AuthCodeInput.Text, lifetime.Token);
            if (stopped) return;
            loginSession = null;
            if (result.Success)
            {
                AuthCodeInput.Text = string.Empty;
                loginAlertSent = false;
                loginLaunchError = null;
                loginGuidance = "登录验证成功，正在读取最新额度…";
                schedule.ResetLoginCooldown(DateTimeOffset.UtcNow);
                loginSubmitting = false;
                Paint();
                await Refresh(true);
                return;
            }
            loginLaunchError = result.Error ?? "验证代码无效或已过期，请点击「重新登录」重新获取。";
            loginGuidance = null;
        }
        finally
        {
            loginSubmitting = false;
            if (!stopped) Paint();
        }
    }
    private void FilterChanged(object sender, SelectionChangedEventArgs e) => Paint();
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (stopped || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        Hide();
        if (!trayHintShown)
        {
            trayHintShown = true;
            tray.ShowBalloonTip(4000, "继续在后台监测", "窗口已收进托盘，双击图标可重新打开。", Forms.ToolTipIcon.Info);
        }
    }
    private void WindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) Hide();
    }
}
