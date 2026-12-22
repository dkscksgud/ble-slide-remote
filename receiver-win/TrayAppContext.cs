using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BleSlideReceiver;

/// <summary>
/// Windows 시스템 트레이(NotifyIcon) 및 대기 중 PIN 표시 미니 창 컨텍스트.
/// - 대기 중: 우측 하단 미니 창에 호스트명 + 4자리 PIN(28pt Bold) 상시 표시
/// - 연결 완료 즉시: 프로젝터 노출 방지를 위해 미니 창 자동 숨김 및 트레이 메뉴/툴팁에서 PIN 제거
/// - 우클릭 메뉴: [PIN 창 보기], [새 PIN 발급], [연결 강제 초기화], [종료]
/// </summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private readonly SynchronizationContext _uiContext;
    private readonly BleReceiverServer _server;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _statusMenuItem;
    private readonly ToolStripMenuItem _showPinWindowMenuItem;
    private readonly System.Windows.Forms.Timer _awakeRefreshTimer;

    private readonly PinMiniForm _pinMiniForm;
    private readonly Icon _waitingIcon;
    private readonly Icon _connectedIcon;
    private readonly string _machineName = Environment.MachineName;

    private DateTime _lastUipiAlertUtc = DateTime.MinValue;
    private bool _wasConnected;

    public TrayAppContext()
    {
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(_uiContext);

        // 발표 중 절전 및 화면보호기 진입 차단 (메인 UI 스레드 유지)
        Win32InputInjector.EnablePresentationAwake();
        _awakeRefreshTimer = new System.Windows.Forms.Timer { Interval = 30_000 };
        _awakeRefreshTimer.Tick += (_, _) => Win32InputInjector.EnablePresentationAwake();
        _awakeRefreshTimer.Start();

        _waitingIcon = CreateBadgeIcon(Color.FromArgb(37, 99, 235));   // 파랑: 대기 중
        _connectedIcon = CreateBadgeIcon(Color.FromArgb(22, 163, 74)); // 초록: 연결됨

        _statusMenuItem = new ToolStripMenuItem
        {
            Enabled = false
        };

        _showPinWindowMenuItem = new ToolStripMenuItem("PIN 창 보기");
        _showPinWindowMenuItem.Click += (_, _) => ShowPinMiniFormIfWaiting();

        var newPinItem = new ToolStripMenuItem("새 PIN 발급");
        newPinItem.Click += async (_, _) => await OnIssueNewPinClickedAsync();

        var resetItem = new ToolStripMenuItem("연결 강제 초기화");
        resetItem.Click += async (_, _) => await OnForceResetClickedAsync();

        var exitItem = new ToolStripMenuItem("종료");
        exitItem.Click += (_, _) => ExitTrayApplication();

        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.Add(_statusMenuItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(_showPinWindowMenuItem);
        _contextMenu.Items.Add(newPinItem);
        _contextMenu.Items.Add(resetItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _waitingIcon,
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        // 좌클릭 시 미연결 대기 상태일 때만 PIN 미니 창 재표시
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowPinMiniFormIfWaiting();
            }
        };

        _pinMiniForm = new PinMiniForm(
            _machineName,
            onIssueNewPin: async () => await OnIssueNewPinClickedAsync());

        _server = new BleReceiverServer();
        _server.StateChanged += () => _uiContext.Post(_ => UpdateTrayUi(), null);
        _server.UipiBlockedDetected += cmdDesc => _uiContext.Post(_ => ShowUipiWarning(cmdDesc), null);

        UpdateTrayUi();
        _ = InitializeServerAsync();
    }

    private async Task InitializeServerAsync()
    {
        var (ok, errorMessage) = await _server.StartAsync();
        if (!ok)
        {
            _notifyIcon.ShowBalloonTip(
                5000,
                "BLE 발표 리모컨 오류",
                errorMessage,
                ToolTipIcon.Error);
            MessageBox.Show(errorMessage, "BLE 발표 리모컨 수신기", MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitTrayApplication();
            return;
        }

        UpdateTrayUi();
        ShowPinMiniFormIfWaiting();
    }

    private async Task OnIssueNewPinClickedAsync()
    {
        try
        {
            await _server.IssueNewPinAsync();
            UpdateTrayUi();
            ShowPinMiniFormIfWaiting();
        }
        catch { }
    }

    private async Task OnForceResetClickedAsync()
    {
        try
        {
            await _server.ForceResetConnectionAsync();
            UpdateTrayUi();
            ShowPinMiniFormIfWaiting();
        }
        catch { }
    }

    private void UpdateTrayUi()
    {
        bool connected = _server.IsConnected;

        if (connected)
        {
            // 연결 완료 즉시 프로젝터 노출 방지를 위해 미니 창 숨김 + 트레이 메뉴/툴팁에서 PIN 제거
            if (!_wasConnected)
            {
                _pinMiniForm.Hide();
                _notifyIcon.Visible = false;
                _notifyIcon.Visible = true;
                ReceiverLogger.Log(ReceiverLogger.TrayUi, "연결 완료 -> PIN 미니 창 자동 숨김 및 트레이 PIN 제거");
            }

            _notifyIcon.Icon = _connectedIcon;
            _statusMenuItem.Text = $"PC: {_machineName} | 연결됨 (PIN 숨김)";
            _notifyIcon.Text = TruncateTooltip($"BLE 리모컨 [{_machineName}] 연결됨");
            _showPinWindowMenuItem.Enabled = false;
        }
        else
        {
            string pin = _server.CurrentPin;
            _notifyIcon.Icon = _waitingIcon;
            _statusMenuItem.Text = $"PC: {_machineName} | PIN: {pin}";
            _notifyIcon.Text = TruncateTooltip($"BLE 리모컨 [{_machineName}] PIN: {pin}");
            _showPinWindowMenuItem.Enabled = true;

            _pinMiniForm.UpdatePin(pin);

            // 연결 해제 / 6초 하트비트 타임아웃 시 미니 창 자동 재표시
            if (_wasConnected)
            {
                ShowPinMiniFormIfWaiting();
            }
        }

        _wasConnected = connected;
    }

    private void ShowPinMiniFormIfWaiting()
    {
        if (_server.IsConnected)
        {
            return;
        }

        _pinMiniForm.UpdatePin(_server.CurrentPin);
        _pinMiniForm.PositionBottomRight();
        if (!_pinMiniForm.Visible)
        {
            _pinMiniForm.Show();
            ReceiverLogger.Log(ReceiverLogger.TrayUi, "대기 상태 -> PIN 미니 창 표시");
        }
        _pinMiniForm.BringToFront();
    }

    private void ShowUipiWarning(string cmdDesc)
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastUipiAlertUtc).TotalSeconds < 5.0)
        {
            return;
        }

        _lastUipiAlertUtc = now;
        ReceiverLogger.Log(ReceiverLogger.InputCmd, $"UIPI 권한 충돌 경고 표시 (차단된 명령: {cmdDesc})");
        _notifyIcon.ShowBalloonTip(
            5000,
            "권한 충돌 감지 (SendInput 차단됨)",
            $"관리자 권한으로 수신기를 재실행하세요.\n(차단된 명령: {cmdDesc})",
            ToolTipIcon.Warning);
    }

    private static string TruncateTooltip(string text)
    {
        // NotifyIcon.Text는 최대 63자 제한
        return text.Length <= 63 ? text : text[..63];
    }

    private static Icon CreateBadgeIcon(Color fillColor)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var brush = new SolidBrush(fillColor);
            using var pen = new Pen(Color.White, 2.2f);
            g.FillEllipse(brush, 2, 2, 28, 28);
            g.DrawEllipse(pen, 2, 2, 28, 28);

            // 슬라이드 재생 삼각형 심볼 렌더링
            PointF[] playTriangle =
            [
                new PointF(13, 10),
                new PointF(13, 22),
                new PointF(23, 16)
            ];
            using var whiteBrush = new SolidBrush(Color.White);
            g.FillPolygon(whiteBrush, playTriangle);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    private void ExitTrayApplication()
    {
        _awakeRefreshTimer.Stop();
        _awakeRefreshTimer.Dispose();
        Win32InputInjector.ClearPresentationAwake();

        _notifyIcon.Visible = false;
        _pinMiniForm.AllowClose();
        _pinMiniForm.Close();
        _pinMiniForm.Dispose();
        _server.Dispose();
        _contextMenu.Dispose();
        _notifyIcon.Dispose();
        _waitingIcon.Dispose();
        _connectedIcon.Dispose();

        ExitThread();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>
    /// 대기 중 PC 호스트명과 4자리 PIN을 우측 하단에 상시 표시하는 경량 미니 창.
    /// </summary>
    private sealed class PinMiniForm : Form
    {
        private readonly Label _pinLabel;
        private bool _allowClose;

        public PinMiniForm(string machineName, Func<Task> onIssueNewPin)
        {
            Text = "BLE 발표 리모컨";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(270, 146);
            BackColor = Color.FromArgb(18, 18, 22);
            ForeColor = Color.White;

            var hostLabel = new Label
            {
                Text = $"PC: {machineName}",
                AutoSize = false,
                Bounds = new Rectangle(12, 10, 246, 22),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(180, 190, 205),
                TextAlign = ContentAlignment.MiddleCenter
            };

            _pinLabel = new Label
            {
                Text = "----",
                AutoSize = false,
                Bounds = new Rectangle(12, 34, 246, 56),
                Font = new Font("Segoe UI", 28f, FontStyle.Bold),
                ForeColor = Color.FromArgb(96, 165, 250),
                TextAlign = ContentAlignment.MiddleCenter
            };

            var btnNewPin = new Button
            {
                Text = "새 PIN 발급",
                Bounds = new Rectangle(12, 100, 118, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnNewPin.FlatAppearance.BorderSize = 0;
            btnNewPin.Click += async (_, _) => await onIssueNewPin();

            var btnHide = new Button
            {
                Text = "트레이로 숨기기",
                Bounds = new Rectangle(140, 100, 118, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 45, 55),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnHide.FlatAppearance.BorderSize = 0;
            btnHide.Click += (_, _) => Hide();

            Controls.Add(hostLabel);
            Controls.Add(_pinLabel);
            Controls.Add(btnNewPin);
            Controls.Add(btnHide);

            PositionBottomRight();
        }

        public void UpdatePin(string pin)
        {
            _pinLabel.Text = pin;
        }

        public void PositionBottomRight()
        {
            Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);
            Location = new Point(
                workArea.Right - Width - 16,
                workArea.Bottom - Height - 16);
        }

        public void AllowClose()
        {
            _allowClose = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }
    }
}
