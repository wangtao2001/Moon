using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Moon")]
[assembly: AssemblyDescription("堡垒机隧道端口发现与固定入口转发")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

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
        private DateTime _trayPromotionUntilUtc;
        private bool _trayPromotionLogged;
        private volatile bool _exiting;
        private volatile int _selectedBackendPort;

        private System.Windows.Forms.Timer _timer;
        private NotifyIcon _notifyIcon;
        private Label _lblFixedValue;
        private Label _lblRouteValue;
        private Label _lblSummary;
        private DataGridView _grid;
        private Button _btnRefresh;
        private RadioButton _rbAuto;
        private RadioButton _rbManual;
        private Button _btnLock;
        private TextBox _txtFixedPort;
        private Button _btnApply;
        private CheckBox _chkAutoStart;

        public MainForm(FileLog log, bool startMinimized, EventWaitHandle showWindowEvent)
        {
            _log = log;
            _config = RelayConfig.Load(AppPaths.ConfigFile);
            _manualMode = _config.ManualMode;
            _lockedPort = _config.LockedPort;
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
            this.ClientSize = new Size(716, 488);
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
            title.Location = new Point(18, 14);
            this.Controls.Add(title);

            Panel card = new Panel();
            card.Location = new Point(18, 54);
            card.Size = new Size(680, 102);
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
            routeCaption.Location = new Point(264, 10);
            card.Controls.Add(routeCaption);

            _lblRouteValue = new Label();
            _lblRouteValue.Text = "等待隧道";
            _lblRouteValue.Font = new Font(this.Font.FontFamily, 12F, FontStyle.Bold);
            _lblRouteValue.ForeColor = WarningColor;
            _lblRouteValue.AutoSize = false;
            _lblRouteValue.AutoEllipsis = true;
            _lblRouteValue.Size = new Size(390, 28);
            _lblRouteValue.Location = new Point(264, 29);
            card.Controls.Add(_lblRouteValue);

            _lblSummary = new Label();
            _lblSummary.Text = "自动模式 · 等待网页发起会话";
            _lblSummary.ForeColor = WarningColor;
            _lblSummary.AutoSize = false;
            _lblSummary.AutoEllipsis = true;
            _lblSummary.Size = new Size(646, 21);
            _lblSummary.Location = new Point(14, 68);
            card.Controls.Add(_lblSummary);

            Label section = new Label();
            section.Text = "堡垒机隧道端口";
            section.Font = new Font(this.Font.FontFamily, 10F, FontStyle.Bold);
            section.ForeColor = TextColor;
            section.AutoSize = true;
            section.Location = new Point(20, 171);
            this.Controls.Add(section);

            _btnRefresh = new Button();
            _btnRefresh.Text = "刷新";
            _btnRefresh.Location = new Point(608, 164);
            _btnRefresh.Size = new Size(90, 29);
            _btnRefresh.UseVisualStyleBackColor = true;
            _btnRefresh.Click += OnRefreshClicked;
            this.Controls.Add(_btnRefresh);

            _grid = new DataGridView();
            _grid.Location = new Point(18, 199);
            _grid.Size = new Size(680, 184);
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

            DataGridViewTextBoxColumn seenColumn = new DataGridViewTextBoxColumn();
            seenColumn.Name = "colSeen";
            seenColumn.HeaderText = "首次发现";
            seenColumn.Width = 140;
            seenColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(seenColumn);

            DataGridViewTextBoxColumn activeColumn = new DataGridViewTextBoxColumn();
            activeColumn.Name = "colActive";
            activeColumn.HeaderText = "活动连接";
            activeColumn.Width = 90;
            activeColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(activeColumn);

            DataGridViewTextBoxColumn stateColumn = new DataGridViewTextBoxColumn();
            stateColumn.Name = "colState";
            stateColumn.HeaderText = "状态";
            stateColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            stateColumn.SortMode = DataGridViewColumnSortMode.NotSortable;
            _grid.Columns.Add(stateColumn);
            _grid.SelectionChanged += delegate { UpdateLockButton(); };
            this.Controls.Add(_grid);

            _rbAuto = new RadioButton();
            _rbAuto.Text = "自动（最新）";
            _rbAuto.AutoSize = true;
            _rbAuto.Checked = true;
            _rbAuto.Location = new Point(20, 397);
            _rbAuto.CheckedChanged += OnAutoModeChanged;
            this.Controls.Add(_rbAuto);

            _rbManual = new RadioButton();
            _rbManual.Text = "手动锁定";
            _rbManual.AutoSize = true;
            _rbManual.Location = new Point(140, 397);
            _rbManual.CheckedChanged += OnManualModeChanged;
            this.Controls.Add(_rbManual);

            _btnLock = new Button();
            _btnLock.Text = "锁定所选端口";
            _btnLock.Location = new Point(250, 393);
            _btnLock.Size = new Size(126, 29);
            _btnLock.UseVisualStyleBackColor = true;
            _btnLock.Click += OnLockSelected;
            this.Controls.Add(_btnLock);

            Label portCaption = new Label();
            portCaption.Text = "固定端口";
            portCaption.AutoSize = true;
            portCaption.Location = new Point(20, 449);
            this.Controls.Add(portCaption);

            _txtFixedPort = new TextBox();
            _txtFixedPort.Location = new Point(88, 444);
            _txtFixedPort.Size = new Size(70, 27);
            _txtFixedPort.MaxLength = 5;
            _txtFixedPort.TextAlign = HorizontalAlignment.Center;
            _txtFixedPort.Text = _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _txtFixedPort.KeyPress += OnFixedPortKeyPress;
            _txtFixedPort.KeyDown += OnFixedPortKeyDown;
            this.Controls.Add(_txtFixedPort);

            _btnApply = new Button();
            _btnApply.Text = "应用";
            _btnApply.Location = new Point(166, 442);
            _btnApply.Size = new Size(72, 29);
            _btnApply.UseVisualStyleBackColor = true;
            _btnApply.Click += OnApplyFixedPort;
            this.Controls.Add(_btnApply);

            _chkAutoStart = new CheckBox();
            _chkAutoStart.Text = "登录 Windows 后自动启动";
            _chkAutoStart.AutoSize = true;
            _chkAutoStart.Location = new Point(256, 446);
            _chkAutoStart.CheckedChanged += OnAutoStartChanged;
            this.Controls.Add(_chkAutoStart);

            Button logsButton = new Button();
            logsButton.Text = "日志";
            logsButton.Location = new Point(516, 442);
            logsButton.Size = new Size(82, 29);
            logsButton.UseVisualStyleBackColor = true;
            logsButton.Click += OnOpenLogs;
            this.Controls.Add(logsButton);

            Button exitButton = new Button();
            exitButton.Text = "退出";
            exitButton.Location = new Point(606, 442);
            exitButton.Size = new Size(92, 29);
            exitButton.UseVisualStyleBackColor = true;
            exitButton.Click += delegate { ExitApplication(); };
            this.Controls.Add(exitButton);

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
            foreach (int port in update.Added)
            {
                _log.Info("发现隧道端口 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "。");
            }
            foreach (int port in update.Removed)
            {
                _log.Info("隧道端口 " + port.ToString(CultureInfo.InvariantCulture) + " 已关闭。");
            }

            ApplySelection();
            UpdateGrid(update.Active);
            UpdateStatus();
        }

        private void ApplySelection()
        {
            int? selected = _tracker.GetSelectedPort(_manualMode, _lockedPort);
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
                    _log.Warn("当前没有可用的堡垒机隧道端口，新连接会被关闭。");
                }
            }
        }

        private void UpdateGrid(List<TrackedTunnelPort> active)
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
                int? previousSelectedPort = GetSelectedRowPort();
                _grid.Rows.Clear();
                _displayedPorts.Clear();
                foreach (TrackedTunnelPort item in active)
                {
                    int rowIndex = _grid.Rows.Add(
                        item.Port.ToString(CultureInfo.InvariantCulture),
                        item.Pid.ToString(CultureInfo.InvariantCulture),
                        item.FirstSeenUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        "0",
                        "可用");
                    _grid.Rows[rowIndex].Tag = item.Port;
                    _displayedPorts.Add(item.Port);
                }

                int wantedPort = previousSelectedPort.HasValue ? previousSelectedPort.Value : _selectedBackendPort;
                if (wantedPort > 0)
                {
                    SelectRowByPort(wantedPort);
                }
            }

            Dictionary<int, int> counts = _relay == null
                ? new Dictionary<int, int>()
                : _relay.GetActiveBackendCounts();
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag == null)
                {
                    continue;
                }
                int port = (int)row.Tag;
                int count;
                counts.TryGetValue(port, out count);
                row.Cells["colActive"].Value = count.ToString(CultureInfo.InvariantCulture);
                if (port == _selectedBackendPort)
                {
                    row.Cells["colState"].Value = _manualMode ? "当前转发 · 已锁定" : "当前转发 · 自动";
                    row.Cells["colState"].Style.ForeColor = AccentColor;
                }
                else
                {
                    row.Cells["colState"].Value = "可用";
                    row.Cells["colState"].Style.ForeColor = MutedColor;
                }
            }
            UpdateLockButton();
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

        private void SelectRowByPort(int port)
        {
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag != null && (int)row.Tag == port)
                {
                    row.Selected = true;
                    _grid.CurrentCell = row.Cells[0];
                    return;
                }
            }
        }

        private void UpdateLockButton()
        {
            _btnLock.Enabled = _grid.SelectedRows.Count > 0 && GetSelectedRowPort().HasValue;
        }

        private void UpdateStatus()
        {
            _updatingUi = true;
            _rbAuto.Checked = !_manualMode;
            _rbManual.Checked = _manualMode;
            _updatingUi = false;

            string fixedAddress = "127.0.0.1:" + _config.FixedPort.ToString(CultureInfo.InvariantCulture);
            _lblFixedValue.Text = fixedAddress;
            int activeConnections = _relay == null ? 0 : _relay.ActiveConnectionCount;

            bool listening = _relay != null && _relay.IsListening;
            if (!listening)
            {
                _lblRouteValue.Text = "未监听";
                _lblRouteValue.ForeColor = ErrorColor;
                _lblSummary.Text = string.IsNullOrEmpty(_relayError)
                    ? "固定入口尚未启动"
                    : "固定入口 " + _config.FixedPort.ToString(CultureInfo.InvariantCulture) + " 启动失败：" + _relayError;
                _lblSummary.ForeColor = ErrorColor;
            }
            else if (_selectedBackendPort > 0)
            {
                _lblRouteValue.Text = "127.0.0.1:" + _selectedBackendPort.ToString(CultureInfo.InvariantCulture);
                _lblRouteValue.ForeColor = AccentColor;
                _lblSummary.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} · 活动连接 {1}",
                    _manualMode ? "手动锁定模式" : "自动模式",
                    activeConnections);
                _lblSummary.ForeColor = MutedColor;
            }
            else
            {
                _lblRouteValue.Text = _manualMode
                    ? "锁定端口当前离线"
                    : "等待隧道";
                _lblRouteValue.ForeColor = WarningColor;
                _lblSummary.Text = _manualMode
                    ? "手动锁定 :" + _lockedPort.ToString(CultureInfo.InvariantCulture) + " · 等待端口上线"
                    : "自动模式 · 等待网页发起会话";
                _lblSummary.ForeColor = WarningColor;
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

        private void OnAutoModeChanged(object sender, EventArgs e)
        {
            if (_updatingUi || !_rbAuto.Checked || !_manualMode)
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
        }

        private void OnManualModeChanged(object sender, EventArgs e)
        {
            if (_updatingUi || !_rbManual.Checked || _manualMode)
            {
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
                _rbManual.Checked = false;
                _rbAuto.Checked = true;
                _updatingUi = false;
                System.Media.SystemSounds.Beep.Play();
                UpdateStatus();
                return;
            }

            SetManualMode(selected.Value);
        }

        private void OnLockSelected(object sender, EventArgs e)
        {
            int? selected = GetSelectedRowPort();
            if (selected.HasValue)
            {
                SetManualMode(selected.Value);
            }
        }

        private void SetManualMode(int port)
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
