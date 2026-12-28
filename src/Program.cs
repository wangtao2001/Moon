using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Moon")]
[assembly: AssemblyDescription("堡垒机隧道端口发现、保活与固定入口转发")]
[assembly: AssemblyVersion("1.2.3.0")]
[assembly: AssemblyFileVersion("1.2.3.0")]

namespace Moon
{
    internal static class Program
    {
        private const string InstanceMutexName = "Local\\Moon.SingleInstance";
        private const string ShowWindowEventName = "Local\\Moon.ShowWindow";

        [STAThread]
        private static int Main(string[] args)
        {
            bool startMinimized = false;
            if (args != null)
            {
                foreach (string argument in args)
                {
                    if (string.Equals(argument, "--minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                    }
                }
            }

            bool createdNew;
            bool showEventCreated;
            using (Mutex mutex = new Mutex(true, InstanceMutexName, out createdNew))
            using (EventWaitHandle showWindowEvent = new EventWaitHandle(
                false,
                EventResetMode.AutoReset,
                ShowWindowEventName,
                out showEventCreated))
            {
                if (!createdNew)
                {
                    try
                    {
                        showWindowEvent.Set();
                    }
                    catch
                    {
                    }
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                FileLog log = new FileLog(AppPaths.LogFile, 2L * 1024L * 1024L);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    log.Error("界面线程异常：" + e.Exception.GetType().Name + ": " + e.Exception.Message);
                    MessageBox.Show(
                        "程序遇到未处理的界面错误：\r\n" + e.Exception.Message,
                        "Moon",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    Exception exception = e.ExceptionObject as Exception;
                    log.Error("后台异常：" + (exception == null ? "unknown" : exception.GetType().Name + ": " + exception.Message));
                };

                try
                {
                    using (MainForm form = new MainForm(log, startMinimized, showWindowEvent))
                    {
                        Application.Run(form);
                    }
                }
                catch (Exception ex)
                {
                    log.Error("程序启动失败：" + ex.GetType().Name + ": " + ex.Message);
                    MessageBox.Show(
                        "Moon 启动失败：\r\n" + ex.Message,
                        "Moon",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return 1;
                }
                finally
                {
                    log.Dispose();
                }
            }
            return 0;
        }
    }

    internal sealed class MainForm : Form
    {
        private static readonly Color PageColor = Color.FromArgb(244, 246, 248);
        private static readonly Color CardColor = Color.White;
        private static readonly Color TextColor = Color.FromArgb(28, 39, 51);
        private static readonly Color MutedColor = Color.FromArgb(98, 110, 122);
        private static readonly Color AccentColor = Color.FromArgb(24, 128, 74);
        private static readonly Color WarningColor = Color.FromArgb(181, 91, 12);
        private static readonly Color ErrorColor = Color.FromArgb(184, 48, 48);
        private const int BackendIdleTimeoutSeconds = 300;
        private const int ProbeTimeoutMs = 2200;
        private static readonly int TaskbarCreatedMessage = unchecked((int)RegisterWindowMessageW("TaskbarCreated"));

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string message);

        private readonly FileLog _log;
        private readonly RelayConfig _config;
        private readonly TunnelPortTracker _tracker;
        private readonly bool _startMinimized;
        private readonly EventWaitHandle _showWindowEvent;
        private readonly int? _initialHintPort;
        private readonly List<int> _displayedPorts;
        private readonly Icon _windowIcon;
        private readonly Icon _trayIcon;

        private TunnelRelayServer _relay;
        private string _relayError;
        private bool _manualMode;
        private int _lockedPort;
        private bool _updatingUi;
        private bool _reallyExit;
        private bool _hintPending;
        private bool _discoveryErrorLogged;
        private bool _connectionCountErrorLogged;
        private bool _syncingSelection;
        private DateTime _trayPromotionUntilUtc;
        private bool _trayPromotionLogged;
        private volatile bool _exiting;
        private volatile int _selectedBackendPort;
        private bool _keepWarm;
        private int _warmIntervalSeconds;
        private int _warmGeneration;
        private readonly Dictionary<int, PortRuntimeState> _runtimeStates = new Dictionary<int, PortRuntimeState>();

        private sealed class PortRuntimeState
        {
            public int LastConnectionCount;
            public bool ExpiryKnown;
            public DateTime? IdleSinceUtc;
            public DateTime LastWarmReferenceUtc;
            public bool ProbeInFlight;
            public BackendHealthInfo Health = new BackendHealthInfo();
        }

        private System.Windows.Forms.Timer _timer;
        private NotifyIcon _notifyIcon;
        private ToolTip _toolTip;
        private Label _lblFixedValue;
        private Label _lblRouteValue;
        private DataGridView _grid;
        private Button _btnRefresh;
        private CheckBox _chkAutoFollow;
        private TextBox _txtFixedPort;
        private Button _btnApply;
        private CheckBox _chkAutoStart;
        private CheckBox _chkKeepWarm;

        public MainForm(FileLog log, bool startMinimized, EventWaitHandle showWindowEvent)
        {
            _log = log;
            _config = RelayConfig.Load(AppPaths.ConfigFile);
            _manualMode = _config.ManualMode;
            _lockedPort = _config.LockedPort;
            _keepWarm = _config.KeepWarm;
            _warmIntervalSeconds = _config.WarmIntervalSeconds > 0
                ? _config.WarmIntervalSeconds
                : RelayConfig.DefaultWarmIntervalSeconds;
            _tracker = new TunnelPortTracker();
            _startMinimized = startMinimized;
            _showWindowEvent = showWindowEvent;
            _initialHintPort = XshellProfileHint.GetLatestLoopbackPort();
            _hintPending = true;
            _displayedPorts = new List<int>();
            _relayError = null;
            _selectedBackendPort = 0;
            _windowIcon = LoadAppIcon(SystemInformation.IconSize);
            _trayIcon = LoadAppIcon(SystemInformation.SmallIconSize);

            BuildInterface();
            BuildTray();
            _trayPromotionUntilUtc = DateTime.UtcNow.AddSeconds(30);

            this.Load += OnFormLoad;
            this.Shown += OnFormShown;
            this.FormClosing += OnFormClosing;
            this.FormClosed += OnFormClosed;
        }

        protected override void WndProc(ref Message m)
        {
            if (TaskbarCreatedMessage != 0 && m.Msg == TaskbarCreatedMessage)
            {
                RestoreTrayIcon();
                _log.Info("检测到 Windows 任务栏重建，已重新注册托盘图标。");
            }
            base.WndProc(ref m);
        }

        private static Icon LoadAppIcon(Size size)
        {
            try
            {
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("Moon.app.ico"))
                {
                    if (resource != null)
                    {
                        using (Icon loaded = new Icon(resource, size))
                        {
                            return (Icon)loaded.Clone();
                        }
                    }
                }
            }
            catch
            {
                // Fall back to the executable's Win32 icon below.
            }

            try
            {
                Icon executableIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (executableIcon != null)
                {
                    if (executableIcon.Size == size)
                    {
                        return executableIcon;
                    }
                    Icon resized = new Icon(executableIcon, size);
                    executableIcon.Dispose();
                    return resized;
                }
            }
            catch
            {
            }
            return (Icon)SystemIcons.Application.Clone();
        }

        private void BuildInterface()
        {
            this.SuspendLayout();
            this.Text = "Moon";
            this.ClientSize = new Size(740, 518);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.Icon = _windowIcon;
            this.BackColor = PageColor;
            this.ForeColor = TextColor;
            this.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            this.AutoScaleDimensions = new SizeF(96F, 96F);
            this.AutoScaleMode = AutoScaleMode.Dpi;

            Label title = new Label();
            title.Text = "Moon";
            title.Font = new Font(this.Font.FontFamily, 15F, FontStyle.Bold);
            title.ForeColor = TextColor;
            title.AutoSize = true;
            title.Location = new Point(20, 14);
            this.Controls.Add(title);

            Panel card = new Panel();
            card.Location = new Point(20, 54);
            card.Size = new Size(700, 84);
            card.BackColor = CardColor;
            card.BorderStyle = BorderStyle.FixedSingle;
            this.Controls.Add(card);

            Label fixedCaption = new Label();
            fixedCaption.Text = "固定入口";
            fixedCaption.ForeColor = MutedColor;
            fixedCaption.AutoSize = true;
            fixedCaption.Location = new Point(14, 10);
            card.Controls.Add(fixedCaption);

            _lblFixedValue = new Label();
            _lblFixedValue.Text = "127.0.0.1:" + _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _lblFixedValue.Font = new Font(this.Font.FontFamily, 14F, FontStyle.Bold);
            _lblFixedValue.ForeColor = TextColor;
            _lblFixedValue.AutoSize = true;
            _lblFixedValue.Location = new Point(14, 30);
            card.Controls.Add(_lblFixedValue);

            Label routeCaption = new Label();
            routeCaption.Text = "转发到";
            routeCaption.ForeColor = MutedColor;
            routeCaption.AutoSize = true;
            routeCaption.Location = new Point(260, 10);
            card.Controls.Add(routeCaption);

            _lblRouteValue = new Label();
            _lblRouteValue.Text = "等待隧道";
            _lblRouteValue.Font = new Font(this.Font.FontFamily, 12F, FontStyle.Bold);
            _lblRouteValue.ForeColor = WarningColor;
            _lblRouteValue.AutoSize = false;
            _lblRouteValue.AutoEllipsis = true;
            _lblRouteValue.Size = new Size(420, 28);
            _lblRouteValue.Location = new Point(260, 29);
            card.Controls.Add(_lblRouteValue);

            Label section = new Label();
            section.Text = "堡垒机隧道端口";
            section.Font = new Font(this.Font.FontFamily, 10F, FontStyle.Bold);
            section.ForeColor = TextColor;
            section.AutoSize = true;
            section.Location = new Point(20, 152);
            this.Controls.Add(section);

            _btnRefresh = new Button();
            _btnRefresh.Text = "刷新";
            _btnRefresh.Location = new Point(640, 145);
            _btnRefresh.Size = new Size(80, 29);
            _btnRefresh.UseVisualStyleBackColor = true;
            _btnRefresh.Click += OnRefreshClicked;
            this.Controls.Add(_btnRefresh);

            _grid = new DataGridView();
            _grid.Location = new Point(20, 180);
            _grid.Size = new Size(700, 184);
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.AllowUserToResizeRows = false;
            _grid.AllowUserToOrderColumns = false;
            _grid.ReadOnly = true;
            _grid.RowHeadersVisible = false;
            _grid.MultiSelect = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.AutoGenerateColumns = false;
            _grid.BackgroundColor = CardColor;
            _grid.BorderStyle = BorderStyle.FixedSingle;
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            _grid.GridColor = Color.FromArgb(229, 233, 238);
            _grid.EnableHeadersVisualStyles = false;
            _grid.ColumnHeadersHeight = 32;
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(238, 242, 246);
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = TextColor;
            _grid.ColumnHeadersDefaultCellStyle.Font = new Font(this.Font, FontStyle.Bold);
            _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(238, 242, 246);
            _grid.DefaultCellStyle.BackColor = CardColor;
            _grid.DefaultCellStyle.ForeColor = TextColor;
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(219, 239, 229);
            _grid.DefaultCellStyle.SelectionForeColor = TextColor;
            _grid.RowTemplate.Height = 29;

            DataGridViewTextBoxColumn portColumn = new DataGridViewTextBoxColumn();
            portColumn.Name = "colPort";
            portColumn.HeaderText = "端口";
            portColumn.Width = 86;
            portColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(portColumn);

            DataGridViewTextBoxColumn pidColumn = new DataGridViewTextBoxColumn();
            pidColumn.Name = "colPid";
            pidColumn.HeaderText = "PID";
            pidColumn.Width = 80;
            pidColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(pidColumn);

            DataGridViewTextBoxColumn retentionColumn = new DataGridViewTextBoxColumn();
            retentionColumn.Name = "colRetention";
            retentionColumn.HeaderText = "回收倒计时";
            retentionColumn.Width = 128;
            retentionColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(retentionColumn);

            DataGridViewTextBoxColumn activeColumn = new DataGridViewTextBoxColumn();
            activeColumn.Name = "colActive";
            activeColumn.HeaderText = "隧道连接";
            activeColumn.Width = 90;
            activeColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(activeColumn);

            DataGridViewTextBoxColumn stateColumn = new DataGridViewTextBoxColumn();
            stateColumn.Name = "colState";
            stateColumn.HeaderText = "状态";
            stateColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            stateColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(stateColumn);
            _grid.SelectionChanged += OnGridSelectionChanged;
            this.Controls.Add(_grid);

            _toolTip = new ToolTip();
            _toolTip.AutoPopDelay = 15000;
            _toolTip.InitialDelay = 350;
            _toolTip.ReshowDelay = 100;

            Panel controlCard = new Panel();
            controlCard.Location = new Point(20, 378);
            controlCard.Size = new Size(700, 114);
            controlCard.BackColor = CardColor;
            controlCard.BorderStyle = BorderStyle.FixedSingle;
            this.Controls.Add(controlCard);

            _chkAutoFollow = new CheckBox();
            _chkAutoFollow.Text = "自动跟随最新端口";
            _chkAutoFollow.AutoSize = true;
            _chkAutoFollow.Location = new Point(16, 12);
            _chkAutoFollow.Checked = !_manualMode;
            _chkAutoFollow.CheckedChanged += OnAutoFollowChanged;
            controlCard.Controls.Add(_chkAutoFollow);
            _toolTip.SetToolTip(
                _chkAutoFollow,
                "开启时新连接自动使用最新的可用端口。关闭后进入手动锁定，列表里选中的一行就是当前锁定端口；改选其他行会立即切换锁定。");

            _chkKeepWarm = new CheckBox();
            _chkKeepWarm.Text = "保持端口活跃";
            _chkKeepWarm.AutoSize = true;
            _chkKeepWarm.Location = new Point(162, 12);
            _chkKeepWarm.CheckedChanged += OnKeepWarmChanged;
            controlCard.Controls.Add(_chkKeepWarm);
            _toolTip.SetToolTip(
                _chkKeepWarm,
                "每 " + _warmIntervalSeconds.ToString(CultureInfo.InvariantCulture) +
                " 秒向每个无活动连接的隧道端口读取一次 SSH banner 后关闭。\r\n" +
                "只用于保持本机 bh_am_pfe_tunnel 端口活跃；不能绕过堡垒机授权或延长已断开的 SSH 会话。");

            Panel rule = new Panel();
            rule.BackColor = Color.FromArgb(229, 233, 238);
            rule.Location = new Point(16, 48);
            rule.Size = new Size(668, 1);
            controlCard.Controls.Add(rule);

            Label portCaption = new Label();
            portCaption.Text = "固定端口";
            portCaption.AutoSize = true;
            portCaption.Location = new Point(16, 75);
            controlCard.Controls.Add(portCaption);

            _txtFixedPort = new TextBox();
            _txtFixedPort.Location = new Point(84, 73);
            _txtFixedPort.Size = new Size(70, 27);
            _txtFixedPort.MaxLength = 5;
            _txtFixedPort.TextAlign = HorizontalAlignment.Center;
            _txtFixedPort.Text = _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _txtFixedPort.KeyPress += OnFixedPortKeyPress;
            _txtFixedPort.KeyDown += OnFixedPortKeyDown;
            controlCard.Controls.Add(_txtFixedPort);

            _btnApply = new Button();
            _btnApply.Text = "应用";
            _btnApply.Location = new Point(160, 68);
            _btnApply.Size = new Size(80, 29);
            _btnApply.UseVisualStyleBackColor = true;
            _btnApply.Click += OnApplyFixedPort;
            controlCard.Controls.Add(_btnApply);

            _chkAutoStart = new CheckBox();
            _chkAutoStart.Text = "登录 Windows 后自动启动";
            _chkAutoStart.AutoSize = true;
            _chkAutoStart.Location = new Point(320, 12);
            _chkAutoStart.CheckedChanged += OnAutoStartChanged;
            controlCard.Controls.Add(_chkAutoStart);

            Button logsButton = new Button();
            logsButton.Text = "日志";
            logsButton.Location = new Point(514, 68);
            logsButton.Size = new Size(80, 29);
            logsButton.UseVisualStyleBackColor = true;
            logsButton.Click += OnOpenLogs;
            controlCard.Controls.Add(logsButton);

            Button exitButton = new Button();
            exitButton.Text = "退出";
            exitButton.Location = new Point(604, 68);
            exitButton.Size = new Size(80, 29);
            exitButton.UseVisualStyleBackColor = true;
            exitButton.Click += delegate { ExitApplication(); };
            controlCard.Controls.Add(exitButton);

            this.ResumeLayout(false);
            this.PerformLayout();
        }

        private void BuildTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem showItem = new ToolStripMenuItem("显示主窗口");
            showItem.Click += delegate { ShowFromTray(); };
            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出程序");
            exitItem.Click += delegate { ExitApplication(); };
            menu.Items.Add(showItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = "Moon";
            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { ShowFromTray(); };
        }

        private void OnFormLoad(object sender, EventArgs e)
        {
            _log.Info(string.Format(
                CultureInfo.InvariantCulture,
                "应用启动：固定入口端口 {0}，模式 {1}，启动选择提示端口 {2}。",
                _config.FixedPort,
                _manualMode ? "手动锁定 " + _lockedPort.ToString(CultureInfo.InvariantCulture) : "自动最新",
                _initialHintPort.HasValue ? _initialHintPort.Value.ToString(CultureInfo.InvariantCulture) : "无"));

            _updatingUi = true;
            _txtFixedPort.Text = _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _chkAutoStart.Checked = AutoStartManager.IsEnabled();
            _chkKeepWarm.Checked = _keepWarm;
            _updatingUi = false;

            TunnelRelayServer initialRelay;
            string initialError;
            if (TryCreateRelay(_config.FixedPort, out initialRelay, out initialError))
            {
                _relay = initialRelay;
                _relayError = null;
            }
            else
            {
                _relay = null;
                _relayError = initialError;
                _log.Error("无法启动固定入口：" + initialError);
            }

            RefreshSnapshot();
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 500;
            _timer.Tick += delegate { RefreshSnapshot(); };
            _timer.Start();

            Thread showListener = new Thread(ShowRequestLoop);
            showListener.IsBackground = true;
            showListener.Name = "Moon.ShowWindow";
            showListener.Start();
        }

        private void OnFormShown(object sender, EventArgs e)
        {
            if (_startMinimized)
            {
                this.BeginInvoke(new MethodInvoker(delegate { HideToTray(); }));
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
            }
        }

        private void OnFormClosed(object sender, FormClosedEventArgs e)
        {
            _exiting = true;
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispose();
                _timer = null;
            }
            if (_relay != null)
            {
                _relay.Dispose();
                _relay = null;
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Icon = null;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
            if (_trayIcon != null)
            {
                _trayIcon.Dispose();
            }
            if (_toolTip != null)
            {
                _toolTip.Dispose();
                _toolTip = null;
            }
            _log.Info("应用退出。");
        }

        private void ShowRequestLoop()
        {
            while (!_exiting)
            {
                try
                {
                    _showWindowEvent.WaitOne();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    break;
                }

                if (_exiting || this.IsDisposed)
                {
                    break;
                }

                try
                {
                    this.BeginInvoke(new MethodInvoker(delegate
                    {
                        if (_exiting || this.IsDisposed)
                        {
                            return;
                        }
                        RestoreTrayIcon();
                        ShowFromTray();
                        _log.Info("收到重复启动唤醒，已显示主窗口并刷新托盘图标。");
                    }));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
            }
        }

        private void HideToTray()
        {
            this.Hide();
            // Re-register while hidden so the icon cannot be left in a stale state
            // by the taskbar when the main window closes.
            RestoreTrayIcon();
        }

        private void ShowFromTray()
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new MethodInvoker(ShowFromTray));
                return;
            }
            this.Show();
            if (this.WindowState == FormWindowState.Minimized)
            {
                this.WindowState = FormWindowState.Normal;
            }
            this.Activate();
            this.BringToFront();
        }

        private void RestoreTrayIcon()
        {
            if (_exiting || this.IsDisposed || _notifyIcon == null || _trayIcon == null)
            {
                return;
            }

            try
            {
                string tooltip = _notifyIcon.Text;
                _notifyIcon.Visible = false;
                _notifyIcon.Icon = _trayIcon;
                _notifyIcon.Text = string.IsNullOrEmpty(tooltip) ? "Moon" : tooltip;
                _notifyIcon.Visible = true;
                DateTime target = DateTime.UtcNow.AddSeconds(8);
                if (target > _trayPromotionUntilUtc)
                {
                    _trayPromotionUntilUtc = target;
                }
            }
            catch (Exception ex)
            {
                _log.Warn("重新注册托盘图标失败：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void TryPromoteOwnTrayIconIfNeeded()
        {
            if (DateTime.UtcNow > _trayPromotionUntilUtc)
            {
                return;
            }

            bool changed = false;
            try
            {
                string executable = Path.GetFullPath(Application.ExecutablePath);
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(
                    @"Control Panel\NotifyIconSettings",
                    true))
                {
                    if (root != null)
                    {
                        foreach (string subKeyName in root.GetSubKeyNames())
                        {
                            try
                            {
                                using (RegistryKey entry = root.OpenSubKey(subKeyName, true))
                                {
                                    if (entry == null)
                                    {
                                        continue;
                                    }

                                    string storedPath = entry.GetValue("ExecutablePath") as string;
                                    if (string.IsNullOrEmpty(storedPath))
                                    {
                                        continue;
                                    }

                                    string expandedPath;
                                    string fullPath;
                                    try
                                    {
                                        expandedPath = Environment.ExpandEnvironmentVariables(storedPath);
                                        fullPath = Path.GetFullPath(expandedPath);
                                    }
                                    catch
                                    {
                                        continue;
                                    }

                                    if (!string.Equals(fullPath, executable, StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }

                                    string initialTooltip = entry.GetValue(
                                        "InitialTooltip",
                                        null,
                                        RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                                    if (initialTooltip != "Moon")
                                    {
                                        entry.SetValue("InitialTooltip", "Moon", RegistryValueKind.String);
                                    }

                                    object promoted = entry.GetValue(
                                        "IsPromoted",
                                        null,
                                        RegistryValueOptions.DoNotExpandEnvironmentNames);
                                    // Explorer writes IsPromoted=0 when the icon is first
                                    // registered, often just after the first timer tick. Keep
                                    // checking during the startup window and promote our own
                                    // entry whenever Explorer resets it. Windows applies the
                                    // change to a live icon immediately.
                                    int promotedValue = promoted is int ? (int)promoted : -1;
                                    if (promotedValue != 1)
                                    {
                                        entry.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                                        changed = true;
                                    }
                                }
                            }
                            catch
                            {
                                // Other applications' tray entries are not required reading.
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _trayPromotionUntilUtc = DateTime.MinValue;
                _log.Warn("检查托盘图标显示设置失败：" + ex.GetType().Name + ": " + ex.Message);
                return;
            }

            if (changed && !_trayPromotionLogged)
            {
                _trayPromotionLogged = true;
                _log.Info("已把本程序托盘图标设为在任务栏通知区域显示。");
            }
        }

        private void ExitApplication()
        {
            _reallyExit = true;
            this.Close();
        }

        private bool TryCreateRelay(int port, out TunnelRelayServer relay, out string error)
        {
            relay = null;
            error = null;
            TunnelRelayServer candidate = new TunnelRelayServer(port, GetSelectedBackend, _log);
            try
            {
                candidate.Start();
                relay = candidate;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try
                {
                    candidate.Dispose();
                }
                catch
                {
                }
                return false;
            }
        }

        private int GetSelectedBackend()
        {
            return _selectedBackendPort;
        }

        private void OnRefreshClicked(object sender, EventArgs e)
        {
            RefreshSnapshot();
        }

        private void RefreshSnapshot()
        {
            List<TunnelListenerInfo> snapshot;
            try
            {
                snapshot = TunnelDiscovery.GetTunnelListeners();
                _discoveryErrorLogged = false;
            }
            catch (Exception ex)
            {
                if (!_discoveryErrorLogged)
                {
                    _discoveryErrorLogged = true;
                    _log.Error("读取本机监听端口失败：" + ex.GetType().Name + ": " + ex.Message);
                }
                UpdateStatus();
                return;
            }

            int? hint = _hintPending ? _initialHintPort : null;
            _hintPending = false;
            TrackerUpdate update = _tracker.Update(snapshot, hint);

            Dictionary<int, int> connectionCounts = null;
            try
            {
                connectionCounts = TunnelDiscovery.GetActiveConnectionCounts(snapshot);
                _connectionCountErrorLogged = false;
            }
            catch (Exception ex)
            {
                if (!_connectionCountErrorLogged)
                {
                    _connectionCountErrorLogged = true;
                    _log.Warn("读取隧道连接数失败，暂时沿用上一次结果：" + ex.GetType().Name + ": " + ex.Message);
                }
            }

            DateTime now = DateTime.UtcNow;
            foreach (int port in update.Removed)
            {
                _runtimeStates.Remove(port);
            }
            foreach (int port in update.Added)
            {
                PortRuntimeState state = new PortRuntimeState();
                state.ExpiryKnown = !update.Initial;
                state.IdleSinceUtc = update.Initial ? (DateTime?)null : now;
                state.LastWarmReferenceUtc = DateTime.MinValue;
                _runtimeStates[port] = state;
                _log.Info("发现隧道端口 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "。");
                if (!update.Initial)
                {
                    NotifyLifecycle("发现新的隧道端口：" + port.ToString(CultureInfo.InvariantCulture) + "。", ToolTipIcon.Info);
                }
            }
            foreach (int port in update.Removed)
            {
                _log.Info("隧道端口 " + port.ToString(CultureInfo.InvariantCulture) + " 已关闭。");
                if (!update.Initial)
                {
                    NotifyLifecycle("隧道端口 " + port.ToString(CultureInfo.InvariantCulture) + " 已回收。", ToolTipIcon.Info);
                }
            }

            if (connectionCounts != null)
            {
                foreach (TrackedTunnelPort item in update.Active)
                {
                    PortRuntimeState state;
                    if (!_runtimeStates.TryGetValue(item.Port, out state))
                    {
                        continue;
                    }
                    int count;
                    connectionCounts.TryGetValue(item.Port, out count);
                    int previous = state.LastConnectionCount;
                    state.LastConnectionCount = count;
                    if (count > 0)
                    {
                        state.ExpiryKnown = true;
                        state.IdleSinceUtc = null;
                        state.LastWarmReferenceUtc = now;
                    }
                    else if (previous > 0)
                    {
                        state.ExpiryKnown = true;
                        state.IdleSinceUtc = now;
                        state.LastWarmReferenceUtc = now;
                    }
                }
            }

            MaybeStartWarmProbes(update.Active, now);
            ApplySelection();
            UpdateGrid(update.Active, now);
            UpdateStatus();
        }

        private void ApplySelection()
        {
            HashSet<int> excludedPorts = null;
            HashSet<int> preferredPorts = null;
            if (!_manualMode && _keepWarm)
            {
                excludedPorts = new HashSet<int>();
                preferredPorts = new HashSet<int>();
                foreach (KeyValuePair<int, PortRuntimeState> entry in _runtimeStates)
                {
                    if (entry.Value.Health.Status == BackendHealthStatus.Failed)
                    {
                        excludedPorts.Add(entry.Key);
                    }
                    else if (entry.Value.Health.Status == BackendHealthStatus.Healthy)
                    {
                        preferredPorts.Add(entry.Key);
                    }
                }
            }

            int? selected = _tracker.GetSelectedPort(_manualMode, _lockedPort, excludedPorts, preferredPorts);
            int newBackendPort = selected.HasValue ? selected.Value : 0;
            if (newBackendPort != _selectedBackendPort)
            {
                _selectedBackendPort = newBackendPort;
                if (newBackendPort > 0)
                {
                    _log.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "新连接现在转发到 127.0.0.1:{0}（{1}）。",
                        newBackendPort,
                        _manualMode ? "手动锁定" : "自动最新"));
                }
                else if (_manualMode)
                {
                    _log.Warn("锁定的隧道端口 " + _lockedPort.ToString(CultureInfo.InvariantCulture) + " 当前不在线，新连接会被关闭。");
                }
                else
                {
                    _log.Warn(
                        !_manualMode && _keepWarm && excludedPorts != null && excludedPorts.Count > 0
                            ? "端口探测失败且没有其他可用后端，新连接会被关闭。"
                            : "当前没有可用的堡垒机隧道端口，新连接会被关闭。");
                }
            }
        }

        private void MaybeStartWarmProbes(List<TrackedTunnelPort> active, DateTime now)
        {
            if (!_keepWarm || _exiting)
            {
                return;
            }

            foreach (TrackedTunnelPort item in active)
            {
                PortRuntimeState state;
                if (!_runtimeStates.TryGetValue(item.Port, out state))
                {
                    continue;
                }
                if (state.ProbeInFlight ||
                    state.Health.Status == BackendHealthStatus.Failed ||
                    state.LastConnectionCount > 0)
                {
                    continue;
                }
                if ((now - state.LastWarmReferenceUtc).TotalSeconds < _warmIntervalSeconds)
                {
                    continue;
                }
                StartBackendProbe(item.Port, state);
            }
        }

        private void StartBackendProbe(int port, PortRuntimeState state)
        {
            state.ProbeInFlight = true;
            state.Health.Status = BackendHealthStatus.Probing;
            int generation = _warmGeneration;
            _log.Info("开始端口保活探测：127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "。");
            Task.Run(async delegate
            {
                BackendProbeResult result = await TunnelProbe.ProbeAsync(port, ProbeTimeoutMs).ConfigureAwait(false);
                try
                {
                    if (!_exiting && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate { CompleteBackendProbe(port, state, result, generation); }));
                    }
                }
                catch
                {
                }
            });
        }

        private void CompleteBackendProbe(int port, PortRuntimeState state, BackendProbeResult result, int generation)
        {
            PortRuntimeState current;
            if (_exiting || !_runtimeStates.TryGetValue(port, out current) || !ReferenceEquals(current, state))
            {
                return;
            }

            state.ProbeInFlight = false;
            if (!_keepWarm || generation != _warmGeneration)
            {
                state.Health = new BackendHealthInfo();
                state.LastWarmReferenceUtc = DateTime.UtcNow;
                RefreshSnapshot();
                return;
            }

            int previousFailures = state.Health.ConsecutiveFailures;
            state.Health.Status = result.Status;
            state.Health.Detail = result.Detail;
            state.Health.CheckedAtUtc = result.CheckedAtUtc;
            state.Health.ConsecutiveFailures = result.Status == BackendHealthStatus.Healthy
                ? 0
                : previousFailures + 1;
            state.LastWarmReferenceUtc = result.CheckedAtUtc;
            state.IdleSinceUtc = result.CheckedAtUtc;
            state.ExpiryKnown = true;

            if (result.Status == BackendHealthStatus.Healthy)
            {
                _log.Info("保活探测成功：127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + " 返回 " + result.Detail + "。");
                if (previousFailures > 0)
                {
                    NotifyLifecycle("隧道端口 " + port.ToString(CultureInfo.InvariantCulture) + " 已恢复 SSH 响应。", ToolTipIcon.Info);
                }
            }
            else
            {
                _log.Warn("保活探测失败：127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "：" + result.Detail + "。");
                if (previousFailures == 0)
                {
                    NotifyLifecycle("隧道端口 " + port.ToString(CultureInfo.InvariantCulture) + " 探测失败，自动模式会跳过它。", ToolTipIcon.Warning);
                }
            }
            RefreshSnapshot();
        }

        private void UpdateGrid(List<TrackedTunnelPort> active, DateTime now)
        {
            bool membershipChanged = active.Count != _displayedPorts.Count;
            if (!membershipChanged)
            {
                for (int i = 0; i < active.Count; i++)
                {
                    if (active[i].Port != _displayedPorts[i])
                    {
                        membershipChanged = true;
                        break;
                    }
                }
            }

            if (membershipChanged)
            {
                _syncingSelection = true;
                try
                {
                    _grid.Rows.Clear();
                    _displayedPorts.Clear();
                    foreach (TrackedTunnelPort item in active)
                    {
                        int rowIndex = _grid.Rows.Add(
                            item.Port.ToString(CultureInfo.InvariantCulture),
                            item.Pid.ToString(CultureInfo.InvariantCulture),
                            "0",
                            "—",
                            "监听中");
                        _grid.Rows[rowIndex].Tag = item.Port;
                        _displayedPorts.Add(item.Port);
                    }

                    if (_selectedBackendPort <= 0 || !SelectRowByPort(_selectedBackendPort))
                    {
                        _grid.ClearSelection();
                    }
                }
                finally
                {
                    _syncingSelection = false;
                }
            }

            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag == null)
                {
                    continue;
                }
                int port = (int)row.Tag;
                PortRuntimeState state;
                if (!_runtimeStates.TryGetValue(port, out state))
                {
                    state = new PortRuntimeState();
                }
                row.Cells["colActive"].Value = state.LastConnectionCount.ToString(CultureInfo.InvariantCulture);
                row.Cells["colRetention"].Value = FormatRetention(state, now);
                row.Cells["colRetention"].Style.ForeColor = state.LastConnectionCount > 0
                    ? MutedColor
                    : (state.Health.Status == BackendHealthStatus.Failed ? ErrorColor : TextColor);

                string stateText;
                Color stateColor = MutedColor;
                if (port == _selectedBackendPort)
                {
                    stateText = _manualMode ? "当前转发 · 已锁定" : "当前转发 · 自动";
                    if (state.Health.Status == BackendHealthStatus.Healthy)
                    {
                        stateText += " · SSH 正常";
                    }
                    else if (state.Health.Status == BackendHealthStatus.Failed)
                    {
                        stateText += " · 探测失败";
                    }
                    stateColor = state.Health.Status == BackendHealthStatus.Failed ? ErrorColor : AccentColor;
                }
                else if (state.Health.Status == BackendHealthStatus.Healthy)
                {
                    stateText = "SSH 正常";
                    stateColor = AccentColor;
                }
                else if (state.Health.Status == BackendHealthStatus.Failed)
                {
                    stateText = _manualMode ? "探测失败" : "探测失败 · 自动跳过";
                    stateColor = ErrorColor;
                }
                else if (state.Health.Status == BackendHealthStatus.Probing)
                {
                    stateText = "检测中…";
                    stateColor = WarningColor;
                }
                else
                {
                    stateText = _keepWarm ? "等待探测" : "监听中";
                }
                row.Cells["colState"].Value = stateText;
                row.Cells["colState"].Style.ForeColor = stateColor;
            }
        }

        private static string FormatRetention(PortRuntimeState state, DateTime now)
        {
            if (state == null)
            {
                return "—";
            }
            if (state.LastConnectionCount > 0)
            {
                return "活跃中";
            }
            if (!state.ExpiryKnown || !state.IdleSinceUtc.HasValue)
            {
                return "计时未知";
            }

            double remainingSeconds =
                BackendIdleTimeoutSeconds - (now - state.IdleSinceUtc.Value).TotalSeconds;
            if (remainingSeconds <= 0)
            {
                return "等待回收";
            }
            int rounded = (int)Math.Ceiling(remainingSeconds);
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:00}:{1:00}",
                rounded / 60,
                rounded % 60);
        }

        private void NotifyLifecycle(string message, ToolTipIcon icon)
        {
            if (_notifyIcon == null || _exiting || this.Visible)
            {
                return;
            }
            try
            {
                _notifyIcon.ShowBalloonTip(2500, "Moon", message, icon);
            }
            catch
            {
            }
        }

        private int? GetSelectedRowPort()
        {
            if (_grid.SelectedRows.Count == 0)
            {
                return null;
            }
            object tag = _grid.SelectedRows[0].Tag;
            if (tag is int)
            {
                return (int)tag;
            }
            return null;
        }

        private bool SelectRowByPort(int port)
        {
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag != null && (int)row.Tag == port)
                {
                    row.Selected = true;
                    _grid.CurrentCell = row.Cells[0];
                    return true;
                }
            }
            return false;
        }

        private void UpdateStatus()
        {
            _updatingUi = true;
            _chkAutoFollow.Checked = !_manualMode;
            _updatingUi = false;

            string fixedAddress = "127.0.0.1:" + _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _lblFixedValue.Text = fixedAddress;

            bool listening = _relay != null && _relay.IsListening;
            if (!listening)
            {
                _lblRouteValue.Text = "未监听";
                _lblRouteValue.ForeColor = ErrorColor;
            }
            else if (_selectedBackendPort > 0)
            {
                PortRuntimeState selectedState;
                _runtimeStates.TryGetValue(_selectedBackendPort, out selectedState);
                BackendHealthStatus selectedHealth = selectedState == null
                    ? BackendHealthStatus.Unknown
                    : selectedState.Health.Status;
                _lblRouteValue.Text = "127.0.0.1:" + _selectedBackendPort.ToString(CultureInfo.InvariantCulture);
                _lblRouteValue.ForeColor = selectedHealth == BackendHealthStatus.Failed ? ErrorColor : AccentColor;
            }
            else
            {
                _lblRouteValue.Text = _manualMode
                    ? "锁定端口当前离线"
                    : "等待隧道";
                _lblRouteValue.ForeColor = WarningColor;
            }

            string trayText;
            if (!listening)
            {
                trayText = "Moon 异常";
            }
            else if (_selectedBackendPort > 0)
            {
                trayText = string.Format(
                    CultureInfo.InvariantCulture,
                    "Moon :{0} → :{1}",
                    _config.FixedPort,
                    _selectedBackendPort);
            }
            else
            {
                trayText = string.Format(
                    CultureInfo.InvariantCulture,
                    "Moon :{0}（等待隧道）",
                    _config.FixedPort);
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Text = trayText.Length <= 63 ? trayText : trayText.Substring(0, 63);
            }
            TryPromoteOwnTrayIconIfNeeded();
        }

        private void SaveConfig()
        {
            try
            {
                _config.Save(AppPaths.ConfigFile);
            }
            catch (Exception ex)
            {
                _log.Error("保存配置失败：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void OnGridSelectionChanged(object sender, EventArgs e)
        {
            if (_syncingSelection || _updatingUi)
            {
                return;
            }
            if (!_manualMode)
            {
                // In automatic mode the highlighted row always reflects the
                // active route, never a separate pending selection.
                _syncingSelection = true;
                try
                {
                    if (_selectedBackendPort <= 0 || !SelectRowByPort(_selectedBackendPort))
                    {
                        _grid.ClearSelection();
                    }
                }
                finally
                {
                    _syncingSelection = false;
                }
                return;
            }
            int? selected = GetSelectedRowPort();
            if (selected.HasValue && selected.Value != _lockedPort)
            {
                SetManualLock(selected.Value);
            }
        }

        private void OnAutoFollowChanged(object sender, EventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            if (_chkAutoFollow.Checked)
            {
                if (!_manualMode)
                {
                    return;
                }
                _manualMode = false;
                _lockedPort = 0;
                _config.ManualMode = false;
                _config.LockedPort = 0;
                SaveConfig();
                _log.Info("切换为自动跟随最新端口。");
                RefreshSnapshot();
                return;
            }

            int? selected = GetSelectedRowPort();
            if (!selected.HasValue && _selectedBackendPort > 0)
            {
                selected = _selectedBackendPort;
            }
            if (!selected.HasValue)
            {
                _updatingUi = true;
                _chkAutoFollow.Checked = true;
                _updatingUi = false;
                System.Media.SystemSounds.Beep.Play();
                UpdateStatus();
                return;
            }
            SetManualLock(selected.Value);
        }

        private void OnKeepWarmChanged(object sender, EventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            _keepWarm = _chkKeepWarm.Checked;
            _config.KeepWarm = _keepWarm;
            SaveConfig();
            _warmGeneration++;
            foreach (PortRuntimeState state in _runtimeStates.Values)
            {
                state.Health = new BackendHealthInfo();
                state.LastWarmReferenceUtc = DateTime.MinValue;
            }
            _log.Info(_keepWarm
                ? "已开启端口保活探测：间隔 " + _warmIntervalSeconds.ToString(CultureInfo.InvariantCulture) +
                  " 秒，只读取 SSH banner 后关闭连接。"
                : "已关闭端口保活探测。");
            RefreshSnapshot();
        }

        private void SetManualLock(int port)
        {
            _manualMode = true;
            _lockedPort = port;
            _config.ManualMode = true;
            _config.LockedPort = port;
            SaveConfig();
            _log.Info("切换为手动锁定端口 " + port.ToString(CultureInfo.InvariantCulture) + "。");
            RefreshSnapshot();
        }

        private void OnFixedPortKeyPress(object sender, KeyPressEventArgs e)
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar))
            {
                e.Handled = true;
            }
        }

        private void OnFixedPortKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                ApplyFixedPortFromTextBox();
            }
        }

        private void OnApplyFixedPort(object sender, EventArgs e)
        {
            ApplyFixedPortFromTextBox();
        }

        private void ApplyFixedPortFromTextBox()
        {
            int newPort;
            if (!int.TryParse(
                _txtFixedPort.Text.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out newPort) || !RelayConfig.IsValidPort(newPort))
            {
                MessageBox.Show(
                    this,
                    "固定入口端口必须是 1024 到 65535 之间的整数。",
                    "端口无效",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                _txtFixedPort.Text = _config.FixedPort.ToString(CultureInfo.InvariantCulture);
                return;
            }

            if (newPort == _config.FixedPort && _relay != null && _relay.IsListening)
            {
                return;
            }

            TunnelRelayServer candidate;
            string error;
            if (!TryCreateRelay(newPort, out candidate, out error))
            {
                _log.Error("切换固定入口到 " + newPort.ToString(CultureInfo.InvariantCulture) + " 失败：" + error);
                _txtFixedPort.Text = _config.FixedPort.ToString(CultureInfo.InvariantCulture);
                if (_relay == null)
                {
                    _relayError = error;
                    UpdateStatus();
                }
                MessageBox.Show(
                    this,
                    "无法监听 127.0.0.1:" + newPort.ToString(CultureInfo.InvariantCulture) + "。\r\n\r\n" + error +
                    "\r\n\r\n原设置保持不变，请换一个未占用的端口。",
                    "固定入口启动失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }

            TunnelRelayServer oldRelay = _relay;
            int oldPort = _config.FixedPort;
            _relay = candidate;
            _relayError = null;
            _config.FixedPort = newPort;
            SaveConfig();
            if (oldRelay != null)
            {
                oldRelay.Dispose();
            }
            _log.Info("固定入口端口已从 " + oldPort.ToString(CultureInfo.InvariantCulture) + " 改为 " +
                newPort.ToString(CultureInfo.InvariantCulture) + "。");
            _txtFixedPort.Text = newPort.ToString(CultureInfo.InvariantCulture);
            UpdateStatus();
        }

        private void OnAutoStartChanged(object sender, EventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            bool enable = _chkAutoStart.Checked;
            try
            {
                AutoStartManager.SetEnabled(enable, Application.ExecutablePath);
                _log.Info(enable ? "已启用当前用户登录后自动启动。" : "已关闭登录后自动启动。");
            }
            catch (Exception ex)
            {
                _log.Error("更新自动启动设置失败：" + ex.GetType().Name + ": " + ex.Message);
                _updatingUi = true;
                _chkAutoStart.Checked = !enable;
                _updatingUi = false;
                MessageBox.Show(
                    this,
                    "无法更新登录后自动启动设置：\r\n" + ex.Message,
                    "设置失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private void OnOpenLogs(object sender, EventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDirectory);
                Process.Start("explorer.exe", "\"" + AppPaths.LogDirectory + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "无法打开日志目录：\r\n" + ex.Message,
                    "打开日志失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }
}
