using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BleSlideReceiver;

/// <summary>
/// Windows 시스템 트레이(NotifyIcon) 상주 컨텍스트.
/// - 대기 중: 호스트명 + 4자리 PIN 표시
/// - 연결 완료 즉시: 프로젝터 노출 방지를 위해 PIN 숨김 및 풍선 알림 닫기
/// - 우클릭 메뉴: [새 PIN 발급], [연결 강제 초기화], [종료]
/// </summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private readonly SynchronizationContext _uiContext;
    private readonly BleReceiverServer _server;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _statusMenuItem;
    private readonly System.Windows.Forms.Timer _awakeRefreshTimer;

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

        var newPinItem = new ToolStripMenuItem("새 PIN 발급");
        newPinItem.Click += async (_, _) => await OnIssueNewPinClickedAsync();

        var resetItem = new ToolStripMenuItem("연결 강제 초기화");
        resetItem.Click += async (_, _) => await OnForceResetClickedAsync();

        var exitItem = new ToolStripMenuItem("종료");
        exitItem.Click += (_, _) => ExitTrayApplication();

        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.Add(_statusMenuItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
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

        // 좌클릭 시 미연결 대기 상태일 때만 호스트명 + PIN 풍선 알림 재표시 (연결 중에는 프로젝터 보호를 위해 PIN 미노출)
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && !_server!.IsConnected)
            {
                ShowPinBalloon("BLE 발표 리모컨 대기 중");
            }
        };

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
        ShowPinBalloon("BLE 발표 리모컨 준비 완료");
    }

    private async Task OnIssueNewPinClickedAsync()
    {
        await _server.IssueNewPinAsync();
        UpdateTrayUi();
        ShowPinBalloon("새 PIN 발급 완료");
    }

    private async Task OnForceResetClickedAsync()
    {
        await _server.ForceResetConnectionAsync();
        UpdateTrayUi();
        ShowPinBalloon("연결 강제 초기화 완료");
    }

    private void UpdateTrayUi()
    {
        bool connected = _server.IsConnected;

        if (connected)
        {
            // 연결 완료 즉시 프로젝터 노출 방지를 위해 메뉴·툴팁에서 PIN 숨김 및 떠 있는 풍선 알림 즉시 제거
            if (!_wasConnected)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Visible = true;
            }

            _notifyIcon.Icon = _connectedIcon;
            _statusMenuItem.Text = $"PC: {_machineName} | 연결됨 (PIN 숨김)";
            _notifyIcon.Text = TruncateTooltip($"BLE 리모컨 [{_machineName}] 연결됨");
        }
        else
        {
            string pin = _server.CurrentPin;
            _notifyIcon.Icon = _waitingIcon;
            _statusMenuItem.Text = $"PC: {_machineName} | PIN: {pin}";
            _notifyIcon.Text = TruncateTooltip($"BLE 리모컨 [{_machineName}] PIN: {pin}");
        }

        _wasConnected = connected;
    }

    private void ShowPinBalloon(string title)
    {
        if (_server.IsConnected)
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(
            4000,
            title,
            $"호스트: {_machineName}\n인증 PIN: {_server.CurrentPin}",
            ToolTipIcon.Info);
    }

    private void ShowUipiWarning(string cmdDesc)
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastUipiAlertUtc).TotalSeconds < 5.0)
        {
            return;
        }

        _lastUipiAlertUtc = now;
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
        _server.Dispose();
        _contextMenu.Dispose();
        _notifyIcon.Dispose();
        _waitingIcon.Dispose();
        _connectedIcon.Dispose();

        ExitThread();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
