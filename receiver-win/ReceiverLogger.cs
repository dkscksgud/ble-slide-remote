using System.Diagnostics;

namespace BleSlideReceiver;

/// <summary>
/// 전 영역 표준 로그 라벨링 유틸리티 ([HH:mm:ss.fff] [라벨] 메시지).
/// </summary>
internal static class ReceiverLogger
{
    public const string BleConn = "BLE_CONN";
    public const string AuthSecurity = "AUTH_SECURITY";
    public const string Heartbeat = "HEARTBEAT";
    public const string InputCmd = "INPUT_CMD";
    public const string TrayUi = "TRAY_UI";

    public static void Log(string label, string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{label}] {message}";
        Debug.WriteLine(line);
        Trace.WriteLine(line);
    }
}
