using Microsoft.Win32;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace WorkBuddyAutoClaim;

internal static class TrayApplication
{
    internal const string DashboardShowEventName = @"Local\WorkBuddyAutoClaim.DashboardShow.v1";

    internal static bool TrySignalExistingDashboard(string eventName = DashboardShowEventName)
    {
        try
        {
            using var signal = EventWaitHandle.OpenExisting(eventName);
            return signal.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool SignalExistingDashboardWithRetry(string eventName = DashboardShowEventName,
        int attempts = 20, int delayMilliseconds = 100)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (TrySignalExistingDashboard(eventName)) return true;
            if (attempt < attempts) Thread.Sleep(delayMilliseconds);
        }
        return false;
    }

    internal static int RunDaemon(Config config, bool showDashboardOnStart = false)
    {
        ApplicationConfiguration.Initialize();
        using var context = new TrayDaemonContext(config, smokeTest: false, screenshotPath: null,
            showDashboardOnStart);
        Application.Run(context);
        return context.ExitCode;
    }

    internal static int RunSmokeTest(string? screenshotPath)
    {
        ApplicationConfiguration.Initialize();
        using var context = new TrayDaemonContext(new Config(), smokeTest: true, screenshotPath,
            showDashboardEventName: DashboardShowEventName + ".SmokeTest." + Guid.NewGuid().ToString("N"));
        Application.Run(context);
        return context.ExitCode;
    }
}

internal sealed class TrayDaemonContext : ApplicationContext
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _icon;
    private readonly DashboardForm _dashboard;
    private readonly ToolStripMenuItem _startupItem;
    private readonly AutoResetEvent _configChanged = new(false);
    private readonly System.Windows.Forms.Timer _lifecycleTimer = new() { Interval = 500 };
    private readonly EventWaitHandle _showDashboardEvent;
    private readonly RegisteredWaitHandle _showDashboardRegistration;
    private readonly Task<int>? _schedulerTask;
    private int _retryInProgress;
    private int _startupOperationInProgress;
    private Program.StartupTaskState _startupState = Program.StartupTaskState.Unavailable;

    internal int ExitCode { get; private set; }

    internal TrayDaemonContext(Config initialConfig, bool smokeTest, string? screenshotPath,
        bool showDashboardOnStart = false, string? showDashboardEventName = null)
    {
        _icon = CreateTrayIcon();
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开守护面板", null, (_, _) => ShowDashboard());
        menu.Items.Add("重试领取", null, (_, _) => StartRetry());
        menu.Items.Add(new ToolStripSeparator());
        _startupItem = new ToolStripMenuItem("开机启动") { CheckOnClick = false };
        _startupItem.Click += (_, _) => ToggleStartup();
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出守护", null, (_, _) => ExitDaemon());
        menu.Opening += (_, _) => BeginStartupStateRefresh();

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "WorkBuddy 自动领取守护",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowDashboard();
        };

        Func<RunStatus?>? statusLoader = smokeTest ? () => new RunStatus
        {
            UpdatedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 2, TimeSpan.FromHours(8)),
            Mode = "Automatic",
            Outcome = "Claimed",
            Message = "接口领取成功，未启动 WorkBuddy 图形界面。",
            BeforeBalance = "2272.85",
            AfterBalance = "2372.85",
            AttemptsPerformed = 1,
            MaxAttempts = 5,
            ExecutionChannel = "Api",
            CreditGained = "100",
            StreakDays = 4,
            CurrentBalance = "3216.25",
            CurrentBalanceSource = CreditsValueSource.Api,
            CurrentBalanceUpdatedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 2, TimeSpan.FromHours(8)),
            CheckInCreditsTotal = "500",
            ActivityCreditsRecordedTotal = 178,
            GrowthMessage = "旅行礼物已领取；任务奖励无可领取项；补登无需处理；连登奖励等待下一档；今日抽奖已完成；Buddy 盲盒额度已用完",
            GrowthUpdatedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 1, TimeSpan.FromHours(8)),
            GrowthCreditsGained = 20,
            GrowthEnergy = 18,
            GrowthStreakDays = 4,
            GrowthModules = new Dictionary<string, string>
            {
                ["travel"] = "旅行礼物已领取 · +20 积分",
                ["tasks"] = "无可领取奖励",
                ["makeup"] = "无需补登",
                ["redeem"] = "等待下一档奖励",
                ["lottery"] = "今日抽奖已完成",
                ["buddy"] = "今日额度已用完"
            },
            RouteDiscoveryMessage = "接口路由已通过只读状态校验。",
            RouteDiscoveryUpdatedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.FromHours(8)),
            UpdateMessage = "当前已是最新版本。",
            UpdateCheckedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.FromHours(8))
        } : null;
        _dashboard = new DashboardForm(StartRetry, () => Volatile.Read(ref _retryInProgress) != 0,
            () => _configChanged.Set(), statusLoader, smokeTest ? () => new Config() : null);
        _ = _dashboard.Handle;
        _showDashboardEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
            showDashboardEventName ?? TrayApplication.DashboardShowEventName);
        _showDashboardRegistration = ThreadPool.RegisterWaitForSingleObject(_showDashboardEvent,
            static (state, _) => ((TrayDaemonContext)state!).RequestShowDashboard(), this,
            Timeout.InfiniteTimeSpan, executeOnlyOnce: false);
        BeginStartupStateRefresh();

        if (showDashboardOnStart)
        {
            var showTimer = new System.Windows.Forms.Timer { Interval = 100 };
            showTimer.Tick += (_, _) =>
            {
                showTimer.Stop();
                ShowDashboard();
                showTimer.Dispose();
            };
            showTimer.Start();
        }

        if (smokeTest)
        {
            var smokeTimer = new System.Windows.Forms.Timer { Interval = 600 };
            smokeTimer.Tick += (_, _) =>
            {
                smokeTimer.Stop();
                try
                {
                    ShowDashboard();
                    if (!_notifyIcon.Visible || !_dashboard.IsHandleCreated || _dashboard.Width < 500 || _dashboard.Height < 500)
                        throw new InvalidOperationException("托盘图标或守护面板未正确创建。");
                    var menuLabels = _notifyIcon.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>()
                        .Select(item => item.Text ?? string.Empty).ToArray();
                    if (!menuLabels.Contains("打开守护面板") || !menuLabels.Contains("重试领取") ||
                        !menuLabels.Any(label => label.StartsWith("开机启动", StringComparison.Ordinal)) || !menuLabels.Contains("退出守护"))
                        throw new InvalidOperationException("托盘右键菜单缺少打开、重试、开机启动或退出命令。");
                    _dashboard.ValidateSmoke();
                    if (!string.IsNullOrWhiteSpace(screenshotPath))
                    {
                        var fullPath = Path.GetFullPath(screenshotPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                        _dashboard.SaveSmokeScreenshots(fullPath);
                    }
                    ExitCode = 0;
                }
                catch
                {
                    ExitCode = 1;
                }
                finally
                {
                    _notifyIcon.Visible = false;
                    _dashboard.AllowClose();
                    _dashboard.Close();
                    ExitThread();
                    smokeTimer.Dispose();
                }
            };
            smokeTimer.Start();
            return;
        }

        _schedulerTask = Task.Run(() => Program.RunDaemon(initialConfig, _configChanged));
        _lifecycleTimer.Tick += (_, _) =>
        {
            if (!_schedulerTask.IsCompleted) return;
            try { ExitCode = _schedulerTask.GetAwaiter().GetResult(); }
            catch { ExitCode = 1; }
            _notifyIcon.Visible = false;
            _dashboard.AllowClose();
            _dashboard.Close();
            ExitThread();
        };
        _lifecycleTimer.Start();
    }

    private void ShowDashboard()
    {
        _dashboard.RefreshFromDisk();
        if (!_dashboard.Visible) _dashboard.Show();
        if (_dashboard.WindowState == FormWindowState.Minimized) _dashboard.WindowState = FormWindowState.Normal;
        _dashboard.BringToFront();
        _dashboard.Activate();
    }

    private void RequestShowDashboard()
    {
        if (_dashboard.IsDisposed || !_dashboard.IsHandleCreated) return;
        try { _dashboard.BeginInvoke(ShowDashboard); }
        catch (InvalidOperationException) { }
    }

    private void StartRetry()
    {
        if (Interlocked.CompareExchange(ref _retryInProgress, 1, 0) != 0)
        {
            ShowDashboard();
            return;
        }
        ShowDashboard();
        _dashboard.SetRetryRunning(true);
        _ = Task.Run(Program.RunManualRetryFromTray).ContinueWith(task =>
        {
            Interlocked.Exchange(ref _retryInProgress, 0);
            if (_dashboard.IsDisposed) return;
            try
            {
                _dashboard.BeginInvoke(() =>
                {
                    _dashboard.SetRetryRunning(false);
                    _dashboard.RefreshFromDisk();
                });
            }
            catch { }
        }, TaskScheduler.Default);
    }

    private void ExitDaemon()
    {
        var status = Program.LoadRunStatus();
        if (Volatile.Read(ref _retryInProgress) != 0 ||
            (status?.Outcome == "Running" && DateTimeOffset.Now - status.UpdatedAt < TimeSpan.FromMinutes(15)))
        {
            _notifyIcon.ShowBalloonTip(5000, "WorkBuddy 自动领取守护",
                "领取正在执行，为避免中途打断，请完成后再退出。", ToolTipIcon.Info);
            ShowDashboard();
            return;
        }
        _notifyIcon.Visible = false;
        _dashboard.AllowClose();
        _dashboard.Close();
        ExitThread();
    }

    private void BeginStartupStateRefresh()
    {
        if (Interlocked.CompareExchange(ref _startupOperationInProgress, 1, 0) != 0) return;
        _startupItem.Enabled = false;
        _startupItem.Text = "开机启动（检查中…）";
        _ = Task.Run(Program.GetStartupTaskState).ContinueWith(task =>
        {
            try
            {
                _dashboard.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref _startupOperationInProgress, 0);
                    ApplyStartupMenuState(task.Status == TaskStatus.RanToCompletion
                        ? task.Result
                        : Program.StartupTaskState.Unavailable);
                });
            }
            catch { Interlocked.Exchange(ref _startupOperationInProgress, 0); }
        }, TaskScheduler.Default);
    }

    private void ApplyStartupMenuState(Program.StartupTaskState state)
    {
        _startupState = state;
        _startupItem.Checked = state == Program.StartupTaskState.Enabled;
        _startupItem.Enabled = state != Program.StartupTaskState.Unavailable;
        _startupItem.Text = state == Program.StartupTaskState.Unavailable ? "开机启动（状态不可用）" : "开机启动";
    }

    private void ToggleStartup()
    {
        if (Interlocked.CompareExchange(ref _startupOperationInProgress, 1, 0) != 0) return;
        var enable = _startupState != Program.StartupTaskState.Enabled;
        _startupItem.Enabled = false;
        _startupItem.Text = enable ? "开机启动（正在启用…）" : "开机启动（正在禁用…）";
        _ = Task.Run(() => Program.SetStartupEnabled(enable)).ContinueWith(task =>
        {
            try
            {
                _dashboard.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref _startupOperationInProgress, 0);
                    if (task.IsFaulted)
                    {
                        ApplyStartupMenuState(Program.StartupTaskState.Unavailable);
                        _notifyIcon.ShowBalloonTip(7000, "开机启动设置失败",
                            task.Exception?.GetBaseException().Message ?? "未知错误", ToolTipIcon.Error);
                        return;
                    }
                    ApplyStartupMenuState(enable ? Program.StartupTaskState.Enabled : Program.StartupTaskState.Disabled);
                    _notifyIcon.ShowBalloonTip(5000, "WorkBuddy 自动领取守护",
                        enable ? "已开启开机启动。" : "已关闭开机启动，当前守护仍会继续运行。", ToolTipIcon.Info);
                });
            }
            catch { Interlocked.Exchange(ref _startupOperationInProgress, 0); }
        }, TaskScheduler.Default);
    }

    protected override void ExitThreadCore()
    {
        _lifecycleTimer.Stop();
        _notifyIcon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showDashboardRegistration.Unregister(null);
            _showDashboardEvent.Dispose();
            _lifecycleTimer.Dispose();
            _notifyIcon.Dispose();
            _dashboard.Dispose();
            _configChanged.Dispose();
            _icon.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Icon CreateTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var background = new SolidBrush(Color.FromArgb(20, 168, 118));
            graphics.FillEllipse(background, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
            using var foreground = new SolidBrush(Color.White);
            var text = "W";
            var size = graphics.MeasureString(text, font);
            graphics.DrawString(text, font, foreground, (32 - size.Width) / 2, (32 - size.Height) / 2 - 1);
        }
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}

internal sealed class DashboardForm : Form
{
    private readonly Action _retry;
    private readonly Func<bool> _retryRunning;
    private readonly Action _configSaved;
    private readonly Func<RunStatus?> _loadStatus;
    private readonly Func<Config> _loadConfig;
    private readonly Label _statusTitle = new();
    private readonly Label _balanceValue = new();
    private readonly Label _updatedValue = new();
    private readonly Label _nextRunValue = new();
    private readonly Label _detailValue = new();
    private readonly Label _growthCurrentBalanceValue = new();
    private readonly Label _growthCheckInCreditsValue = new();
    private readonly Label _growthActivityTotalValue = new();
    private readonly Label _growthStreakValue = new();
    private readonly Label _growthCreditsValue = new();
    private readonly Label _growthEnergyValue = new();
    private readonly Label _growthUpdatedValue = new();
    private readonly Label _growthSummaryValue = new();
    private readonly Dictionary<string, Label> _growthModuleValues = new(StringComparer.Ordinal);
    private readonly Button _retryButton = new();
    private readonly FlowLayoutPanel _endpointApprovalPanel = new();
    private readonly Label _endpointApprovalLabel = new();
    private readonly TextBox _workBuddyPath = new();
    private readonly DateTimePicker _claimTime = new();
    private readonly NumericUpDown _automaticAttempts = new();
    private readonly NumericUpDown _manualAttempts = new();
    private readonly NumericUpDown _retryInterval = new();
    private readonly NumericUpDown _launchWait = new();
    private readonly NumericUpDown _cardWait = new();
    private readonly CheckBox _apiFastPath = new();
    private readonly CheckBox _growthCenter = new();
    private readonly CheckBox _automaticMakeup = new();
    private readonly CheckBox _automaticConsumables = new();
    private readonly CheckBox _routeDiscovery = new();
    private readonly CheckBox _automaticUpdates = new();
    private readonly Label _saveMessage = new();
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(16, 7) };
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1500 };
    private bool _allowClose;
    private bool _darkMode;

    internal DashboardForm(Action retry, Func<bool> retryRunning, Action configSaved,
        Func<RunStatus?>? statusLoader = null, Func<Config>? configLoader = null)
    {
        _retry = retry;
        _retryRunning = retryRunning;
        _configSaved = configSaved;
        _loadStatus = statusLoader ?? Program.LoadRunStatus;
        _loadConfig = configLoader ?? Program.LoadConfig;
        Text = "WorkBuddy 自动领取守护";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(560, 610);
        Size = new Size(620, 680);
        Font = new Font("Microsoft YaHei UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;

        _tabs.TabPages.Add(BuildOverviewTab());
        _tabs.TabPages.Add(BuildGrowthCenterTab());
        _tabs.TabPages.Add(BuildSettingsTab());
        Controls.Add(_tabs);

        FormClosing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            Hide();
        };
        Shown += (_, _) => RefreshFromDisk();
        _refreshTimer.Tick += (_, _) => RefreshFromDisk();
        _refreshTimer.Start();
        ApplyTheme();
        LoadSettings();
    }

    private TabPage BuildGrowthCenterTab()
    {
        var page = new TabPage("成长中心") { Padding = new Padding(18) };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            AutoScroll = true
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 196));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = new Label
        {
            Text = "成长中心概况",
            Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 15, FontStyle.Bold)
        };
        var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2 };
        for (var i = 0; i < 3; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        stats.Controls.Add(BuildStatCard("当前余额", _growthCurrentBalanceValue), 0, 0);
        stats.Controls.Add(BuildStatCard("签到累计（服务端）", _growthCheckInCreditsValue), 1, 0);
        stats.Controls.Add(BuildStatCard("活动累计（本机记录）", _growthActivityTotalValue), 2, 0);
        stats.Controls.Add(BuildStatCard("连续领取", _growthStreakValue), 0, 1);
        stats.Controls.Add(BuildStatCard("最近一次积分", _growthCreditsValue), 1, 1);
        stats.Controls.Add(BuildStatCard("当前能量", _growthEnergyValue), 2, 1);

        _growthUpdatedValue.Dock = DockStyle.Fill;
        _growthUpdatedValue.TextAlign = ContentAlignment.MiddleLeft;
        _growthSummaryValue.Dock = DockStyle.Fill;
        _growthSummaryValue.AutoEllipsis = true;
        _growthSummaryValue.Padding = new Padding(10, 8, 10, 8);
        _growthSummaryValue.Tag = "card";

        var modules = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 6,
            Padding = new Padding(0, 6, 0, 0)
        };
        modules.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        modules.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var moduleDefinitions = GrowthModuleCatalog.Visible;
        for (var row = 0; row < moduleDefinitions.Count; row++)
        {
            modules.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            var definition = moduleDefinitions[row];
            var key = definition.Key;
            var title = definition.Title;
            var titleLabel = new Label
            {
                Text = title,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font(Font, FontStyle.Bold),
                Padding = new Padding(8, 0, 4, 0),
                Tag = "card"
            };
            var detailLabel = new Label
            {
                Text = "暂无记录",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Padding = new Padding(8, 0, 8, 0),
                Tag = "card"
            };
            _growthModuleValues[key] = detailLabel;
            modules.Controls.Add(titleLabel, 0, row);
            modules.Controls.Add(detailLabel, 1, row);
        }

        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(stats, 0, 1);
        layout.Controls.Add(_growthUpdatedValue, 0, 2);
        layout.Controls.Add(_growthSummaryValue, 0, 3);
        layout.Controls.Add(modules, 0, 4);
        page.Controls.Add(layout);
        return page;
    }

    private Panel BuildStatCard(string title, Label value, Label? caption = null)
    {
        var card = new Panel { Dock = DockStyle.Fill, Margin = new Padding(4), Padding = new Padding(10), Tag = "card" };
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = caption is null ? 2 : 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Tag = "card"
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        stack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        if (caption is not null) stack.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        var titleLabel = new Label { Text = title, Dock = DockStyle.Fill, Tag = "card" };
        value.Text = "--";
        value.Dock = DockStyle.Fill;
        value.Font = new Font("Segoe UI Variable Display", 17, FontStyle.Bold);
        value.TextAlign = ContentAlignment.MiddleLeft;
        value.Tag = "card";
        stack.Controls.Add(titleLabel, 0, 0);
        stack.Controls.Add(value, 0, 1);
        if (caption is not null)
        {
            caption.Text = "尚未读取";
            caption.Dock = DockStyle.Fill;
            caption.Font = new Font(Font.FontFamily, 8.5f);
            caption.TextAlign = ContentAlignment.BottomLeft;
            caption.Tag = "card";
            stack.Controls.Add(caption, 0, 2);
        }
        card.Controls.Add(stack);
        return card;
    }

    private TabPage BuildOverviewTab()
    {
        var page = new TabPage("概览") { Padding = new Padding(22) };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 9,
            AutoScroll = true
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        _statusTitle.Font = new Font(Font.FontFamily, 15, FontStyle.Bold);
        _statusTitle.Text = "暂无领取记录";
        _statusTitle.Dock = DockStyle.Fill;
        _balanceValue.Font = new Font("Segoe UI Variable Display", 30, FontStyle.Bold);
        _balanceValue.Text = "--";
        _balanceValue.Dock = DockStyle.Fill;
        _updatedValue.Dock = DockStyle.Fill;
        _nextRunValue.Dock = DockStyle.Fill;
        _detailValue.Dock = DockStyle.Fill;
        _detailValue.AutoEllipsis = true;
        _detailValue.Padding = new Padding(0, 10, 0, 0);

        _retryButton.Text = "↻  重试领取";
        _retryButton.Font = new Font(Font.FontFamily, 11, FontStyle.Bold);
        _retryButton.Height = 44;
        _retryButton.Width = 190;
        _retryButton.Anchor = AnchorStyles.Left;
        _retryButton.FlatStyle = FlatStyle.Flat;
        _retryButton.Click += (_, _) => _retry();

        _endpointApprovalPanel.Dock = DockStyle.Fill;
        _endpointApprovalPanel.FlowDirection = FlowDirection.LeftToRight;
        _endpointApprovalPanel.Visible = false;
        _endpointApprovalLabel.AutoSize = true;
        _endpointApprovalLabel.Padding = new Padding(0, 8, 8, 0);
        var allowEndpoint = new Button { Text = "允许域名", AutoSize = true, Height = 34 };
        allowEndpoint.Click += (_, _) => UpdatePendingEndpoint(allow: true);
        var rejectEndpoint = new Button { Text = "拒绝", AutoSize = true, Height = 34 };
        rejectEndpoint.Click += (_, _) => UpdatePendingEndpoint(allow: false);
        _endpointApprovalPanel.Controls.Add(_endpointApprovalLabel);
        _endpointApprovalPanel.Controls.Add(allowEndpoint);
        _endpointApprovalPanel.Controls.Add(rejectEndpoint);

        var hint = new Label
        {
            Text = "关闭此窗口只会隐藏到右下角，守护仍会继续运行。",
            Dock = DockStyle.Fill,
            AutoSize = false
        };
        layout.Controls.Add(_statusTitle);
        layout.Controls.Add(_balanceValue);
        layout.Controls.Add(_updatedValue);
        layout.Controls.Add(_nextRunValue);
        layout.Controls.Add(new Label { Text = "最近详情", Dock = DockStyle.Fill, Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(_detailValue);
        layout.Controls.Add(_retryButton);
        layout.Controls.Add(_endpointApprovalPanel);
        layout.Controls.Add(hint);
        page.Controls.Add(layout);
        return page;
    }

    private TabPage BuildSettingsTab()
    {
        var page = new TabPage("设置") { Padding = new Padding(18) };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 15,
            AutoScroll = true
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
        for (var i = 0; i < 13; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _workBuddyPath.Dock = DockStyle.Fill;
        var browse = new Button { Text = "浏览…", Dock = DockStyle.Fill };
        browse.Click += (_, _) => BrowseForWorkBuddy();
        ConfigureTimePicker();
        ConfigureNumeric(_automaticAttempts, 1, 5, 5);
        ConfigureNumeric(_manualAttempts, 1, 10, 1);
        ConfigureNumeric(_retryInterval, 10, 3600, 60);
        ConfigureNumeric(_launchWait, 5, 120, 20);
        ConfigureNumeric(_cardWait, 5, 120, 30);
        _apiFastPath.Text = "优先使用服务端接口（推荐）";
        _apiFastPath.Dock = DockStyle.Fill;
        _growthCenter.Text = "成长中心全套（每 4 小时）";
        _growthCenter.Dock = DockStyle.Fill;
        _automaticMakeup.Text = "自动补登（会消耗补登卡）";
        _automaticMakeup.Dock = DockStyle.Fill;
        _automaticConsumables.Text = "自动使用活动道具（抽奖机会、能量）";
        _automaticConsumables.Dock = DockStyle.Fill;
        _routeDiscovery.Text = "自动发现并只读验证接口路由";
        _routeDiscovery.Dock = DockStyle.Fill;
        _automaticUpdates.Text = "自动检查、验证并安装 GitHub Release";
        _automaticUpdates.Dock = DockStyle.Fill;

        AddSettingRow(layout, 0, "WorkBuddy 程序", _workBuddyPath, browse);
        AddSettingRow(layout, 1, "每天领取时间", _claimTime, new Label { Text = "HH:mm", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 2, "自动尝试次数", _automaticAttempts, new Label { Text = "次", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 3, "手动尝试次数", _manualAttempts, new Label { Text = "次", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 4, "失败重试间隔", _retryInterval, new Label { Text = "秒", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 5, "程序启动等待", _launchWait, new Label { Text = "秒", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 6, "领取界面等待", _cardWait, new Label { Text = "秒", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 7, "接口快速通道", _apiFastPath, new Label { Text = "", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 8, "成长中心", _growthCenter, new Label { Text = "", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 9, "补登卡", _automaticMakeup, new Label { Text = "默认关闭", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 10, "活动道具", _automaticConsumables, new Label { Text = "默认关闭", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 11, "接口路由更新", _routeDiscovery, new Label { Text = "", TextAlign = ContentAlignment.MiddleCenter });
        AddSettingRow(layout, 12, "程序自动更新", _automaticUpdates, new Label { Text = "", TextAlign = ContentAlignment.MiddleCenter });

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight };
        var save = new Button { Text = "保存并立即应用", AutoSize = true, Height = 36 };
        save.Click += (_, _) => SaveSettings();
        var advanced = new Button { Text = "打开高级配置", AutoSize = true, Height = 36 };
        advanced.Click += (_, _) => OpenAdvancedConfig();
        actions.Controls.Add(save);
        actions.Controls.Add(advanced);
        layout.Controls.Add(actions, 0, 13);
        layout.SetColumnSpan(actions, 3);
        _saveMessage.Dock = DockStyle.Fill;
        _saveMessage.AutoSize = false;
        _saveMessage.Padding = new Padding(0, 10, 0, 0);
        layout.Controls.Add(_saveMessage, 0, 14);
        layout.SetColumnSpan(_saveMessage, 3);
        page.Controls.Add(layout);
        return page;
    }

    private static void AddSettingRow(TableLayoutPanel layout, int row, string label, Control editor, Control suffix)
    {
        layout.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
        editor.Margin = new Padding(3, 8, 3, 8);
        suffix.Margin = new Padding(3, 8, 3, 8);
        layout.Controls.Add(editor, 1, row);
        layout.Controls.Add(suffix, 2, row);
    }

    private void ConfigureTimePicker()
    {
        _claimTime.Format = DateTimePickerFormat.Custom;
        _claimTime.CustomFormat = "HH:mm";
        _claimTime.ShowUpDown = true;
        _claimTime.Dock = DockStyle.Left;
        _claimTime.Width = 120;
    }

    private static void ConfigureNumeric(NumericUpDown control, decimal minimum, decimal maximum, decimal value)
    {
        control.Minimum = minimum;
        control.Maximum = maximum;
        control.Value = value;
        control.Width = 120;
        control.Dock = DockStyle.Left;
    }

    internal void RefreshFromDisk()
    {
        var darkMode = IsDarkMode();
        if (darkMode != _darkMode) ApplyTheme();
        var status = _loadStatus();
        var view = DashboardStatusView.From(status);
        _statusTitle.Text = view.Title;
        _statusTitle.ForeColor = status?.Outcome switch
        {
            "Failed" => Color.FromArgb(232, 93, 88),
            "Running" or "Queued" or "Pending" => Color.FromArgb(226, 168, 51),
            _ => Color.FromArgb(20, 168, 118)
        };
        _balanceValue.Text = view.Balance;
        _updatedValue.Text = "更新时间：" + view.UpdatedAt;
        _detailValue.Text = view.Detail;
        var growthView = GrowthCenterDashboardView.From(status);
        _growthCurrentBalanceValue.Text = growthView.CurrentBalance;
        _growthCheckInCreditsValue.Text = growthView.CheckInCreditsTotal;
        _growthActivityTotalValue.Text = growthView.ActivityCreditsRecordedTotal;
        _growthStreakValue.Text = growthView.StreakDays;
        _growthCreditsValue.Text = growthView.LatestReward;
        _growthEnergyValue.Text = growthView.Energy;
        _growthUpdatedValue.Text = "余额来源：" + growthView.CurrentBalanceSource.Replace('\n', ' ') +
                                   "\n最近领取：" + growthView.LatestRewardAt +
                                   " · 最近轮询：" + growthView.UpdatedAt;
        _growthSummaryValue.Text = growthView.Summary;
        _growthSummaryValue.ForeColor = growthView.NeedsAttention
            ? Color.FromArgb(232, 93, 88)
            : (_darkMode ? Color.FromArgb(238, 240, 243) : Color.FromArgb(31, 35, 40));
        foreach (var module in growthView.Modules)
            if (_growthModuleValues.TryGetValue(module.Key, out var label)) label.Text = module.Detail;
        _endpointApprovalPanel.Visible = !string.IsNullOrWhiteSpace(status?.PendingEndpointHost);
        _endpointApprovalLabel.Text = status?.PendingEndpointHost is { Length: > 0 } host
            ? $"待确认接口域名：{host}"
            : "";
        try
        {
            var config = _loadConfig();
            _nextRunValue.Text = "下次自动领取：" + CalculateNextRun(config, status).ToString("yyyy-MM-dd HH:mm");
        }
        catch (Exception ex)
        {
            _nextRunValue.Text = "配置错误：" + ex.Message;
        }
        var busy = _retryRunning() || status?.Outcome is "Running" or "Queued";
        _retryButton.Enabled = !busy;
        _retryButton.Text = busy ? "…  正在领取" : "↻  重试领取";
    }

    internal void SetRetryRunning(bool running)
    {
        _retryButton.Enabled = !running;
        _retryButton.Text = running ? "…  正在领取" : "↻  重试领取";
    }

    internal void SaveSmokeScreenshots(string overviewPath)
    {
        _tabs.SelectedIndex = 0;
        Application.DoEvents();
        SaveWindowBitmap(overviewPath);
        _tabs.SelectedIndex = 1;
        Application.DoEvents();
        var growthPath = Path.Combine(Path.GetDirectoryName(overviewPath)!,
            Path.GetFileNameWithoutExtension(overviewPath) + "-growth.png");
        SaveWindowBitmap(growthPath);
        _tabs.SelectedIndex = 2;
        Application.DoEvents();
        var settingsPath = Path.Combine(Path.GetDirectoryName(overviewPath)!,
            Path.GetFileNameWithoutExtension(overviewPath) + "-settings.png");
        SaveWindowBitmap(settingsPath);
        _tabs.SelectedIndex = 0;
    }

    internal void ValidateSmoke()
    {
        if (_tabs.TabPages.Count != 3 || _tabs.TabPages[0].Text != "概览" ||
            _tabs.TabPages[1].Text != "成长中心" || _tabs.TabPages[2].Text != "设置")
            throw new InvalidOperationException("守护面板必须包含概览、成长中心和设置页。");
        if (_growthModuleValues.Count != 6 || string.IsNullOrWhiteSpace(_growthCurrentBalanceValue.Text) ||
            string.IsNullOrWhiteSpace(_growthStreakValue.Text))
            throw new InvalidOperationException("成长中心页缺少总积分、连续领取天数或分模块状态。");
        if (!_retryButton.Text.Contains("重试领取", StringComparison.Ordinal) ||
            _automaticAttempts.Minimum != 1 || _manualAttempts.Minimum != 1 ||
            !_growthCenter.Text.Contains("成长中心", StringComparison.Ordinal) ||
            !_automaticMakeup.Text.Contains("补登卡", StringComparison.Ordinal) ||
            !_automaticConsumables.Text.Contains("道具", StringComparison.Ordinal))
            throw new InvalidOperationException("守护面板缺少可用的重试领取或次数配置控件。");
        if (!_routeDiscovery.Text.Contains("接口路由", StringComparison.Ordinal) ||
            !_automaticUpdates.Text.Contains("GitHub Release", StringComparison.Ordinal))
            throw new InvalidOperationException("守护面板缺少接口路由或程序自动更新开关。");
    }

    private void SaveWindowBitmap(string path)
    {
        using var bitmap = new Bitmap(Width, Height);
        DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private void LoadSettings()
    {
        try
        {
            var config = _loadConfig();
            _workBuddyPath.Text = config.WorkBuddyPath;
            if (TimeSpan.TryParseExact(config.ClaimTime, @"hh\:mm", null, out var time))
                _claimTime.Value = DateTime.Today.Add(time);
            _automaticAttempts.Value = Math.Clamp(config.MaxAttempts, (int)_automaticAttempts.Minimum, (int)_automaticAttempts.Maximum);
            _manualAttempts.Value = Math.Clamp(config.ManualMaxAttempts, (int)_manualAttempts.Minimum, (int)_manualAttempts.Maximum);
            _retryInterval.Value = Math.Clamp(config.RetryIntervalSeconds, (int)_retryInterval.Minimum, (int)_retryInterval.Maximum);
            _launchWait.Value = Math.Clamp(config.LaunchWaitSeconds, (int)_launchWait.Minimum, (int)_launchWait.Maximum);
            _cardWait.Value = Math.Clamp(config.CardReadyTimeoutSeconds, (int)_cardWait.Minimum, (int)_cardWait.Maximum);
            _apiFastPath.Checked = config.UseApiFastPath;
            _growthCenter.Checked = config.EnableGrowthCenter;
            _automaticMakeup.Checked = config.EnableAutomaticMakeup;
            _automaticConsumables.Checked = config.EnableAutomaticConsumables;
            _routeDiscovery.Checked = config.EnableAutomaticRouteDiscovery;
            _automaticUpdates.Checked = config.EnableAutomaticUpdates;
        }
        catch (Exception ex)
        {
            _saveMessage.Text = "读取配置失败：" + ex.Message;
        }
    }

    private void SaveSettings()
    {
        try
        {
            var config = _loadConfig();
            config.WorkBuddyPath = _workBuddyPath.Text.Trim();
            config.ClaimTime = _claimTime.Value.ToString("HH:mm");
            config.MaxAttempts = Decimal.ToInt32(_automaticAttempts.Value);
            config.ManualMaxAttempts = Decimal.ToInt32(_manualAttempts.Value);
            config.RetryIntervalSeconds = Decimal.ToInt32(_retryInterval.Value);
            config.LaunchWaitSeconds = Decimal.ToInt32(_launchWait.Value);
            config.CardReadyTimeoutSeconds = Decimal.ToInt32(_cardWait.Value);
            config.UseApiFastPath = _apiFastPath.Checked;
            config.EnableGrowthCenter = _growthCenter.Checked;
            config.EnableAutomaticMakeup = _automaticMakeup.Checked;
            config.EnableAutomaticConsumables = _automaticConsumables.Checked;
            config.EnableAutomaticRouteDiscovery = _routeDiscovery.Checked;
            config.EnableAutomaticUpdates = _automaticUpdates.Checked;
            Program.SaveConfig(config);
            _configSaved();
            _saveMessage.Text = $"已保存并应用 · {DateTime.Now:HH:mm:ss}";
            RefreshFromDisk();
        }
        catch (Exception ex)
        {
            _saveMessage.Text = "保存失败：" + ex.Message;
        }
    }

    private void UpdatePendingEndpoint(bool allow)
    {
        try
        {
            var host = Program.LoadRunStatus()?.PendingEndpointHost;
            if (string.IsNullOrWhiteSpace(host)) return;
            if (allow) Program.ApproveApiHost(host);
            else Program.RejectPendingApiHost(host);
            _configSaved();
            _saveMessage.Text = allow ? $"已允许接口域名：{host}" : $"已拒绝接口域名：{host}";
            RefreshFromDisk();
        }
        catch (Exception ex)
        {
            _saveMessage.Text = "更新接口域名失败：" + ex.Message;
        }
    }

    private void BrowseForWorkBuddy()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "WorkBuddy (WorkBuddy.exe)|WorkBuddy.exe|可执行文件 (*.exe)|*.exe",
            CheckFileExists = true,
            InitialDirectory = Path.GetDirectoryName(_workBuddyPath.Text)
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _workBuddyPath.Text = dialog.FileName;
    }

    internal static void OpenAdvancedConfig(string? pathOverride = null, Action<ProcessStartInfo>? startProcess = null)
    {
        var path = pathOverride ?? Program.ConfigFilePath;
        if (!File.Exists(path))
        {
            if (pathOverride is null) Program.LoadConfig();
            else throw new FileNotFoundException("找不到高级配置文件。", path);
        }

        startProcess ??= startInfo =>
        {
            _ = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动配置文件编辑器。");
        };

        try
        {
            startProcess(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            var fallback = new ProcessStartInfo("notepad.exe")
            {
                UseShellExecute = false
            };
            fallback.ArgumentList.Add(path);
            startProcess(fallback);
        }
    }

    private static DateTime CalculateNextRun(Config config, RunStatus? status)
    {
        var time = TimeSpan.ParseExact(config.ClaimTime, @"hh\:mm", null);
        var now = DateTime.Now;
        var today = now.Date.Add(time);
        var hasTodayTerminalResult = status is not null && status.UpdatedAt.LocalDateTime.Date == now.Date &&
                                     status.Outcome is "Claimed" or "AlreadyClaimed";
        if (hasTodayTerminalResult || now >= today) return today.AddDays(1);
        return today;
    }

    private void ApplyTheme()
    {
        _darkMode = IsDarkMode();
        var background = _darkMode ? Color.FromArgb(30, 32, 36) : Color.FromArgb(247, 248, 250);
        var surface = _darkMode ? Color.FromArgb(39, 42, 47) : Color.White;
        var foreground = _darkMode ? Color.FromArgb(238, 240, 243) : Color.FromArgb(31, 35, 40);
        var muted = _darkMode ? Color.FromArgb(180, 185, 193) : Color.FromArgb(87, 96, 106);
        var accent = Color.FromArgb(20, 168, 118);
        BackColor = background;
        ForeColor = foreground;
        ApplyThemeToChildren(this, background, surface, foreground, muted, accent);
        _statusTitle.ForeColor = accent;
        _retryButton.BackColor = accent;
        _retryButton.ForeColor = Color.White;
        _retryButton.FlatAppearance.BorderColor = accent;
    }

    private static void ApplyThemeToChildren(Control parent, Color background, Color surface, Color foreground, Color muted, Color accent)
    {
        foreach (Control control in parent.Controls)
        {
            control.ForeColor = foreground;
            control.BackColor = control is TabPage or TextBox or NumericUpDown or DateTimePicker ||
                                string.Equals(control.Tag as string, "card", StringComparison.Ordinal)
                ? surface
                : background;
            if (control is Label label && !label.Font.Bold) label.ForeColor = muted;
            if (control is Button button)
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderColor = _BorderColor(background, foreground);
                button.BackColor = surface;
            }
            ApplyThemeToChildren(control, background, surface, foreground, muted, accent);
        }
    }

    private static Color _BorderColor(Color background, Color foreground) =>
        Color.FromArgb(90, foreground.R, foreground.G, foreground.B);

    private static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }

    internal void AllowClose() => _allowClose = true;

    protected override void Dispose(bool disposing)
    {
        if (disposing) _refreshTimer.Dispose();
        base.Dispose(disposing);
    }
}
