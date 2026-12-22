using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BleSlideReceiver;

/// <summary>
/// Win32 SendInput 기반 키보드 주입, 포그라운드 발표 앱 감지 및 절전 방지 유틸리티.
/// </summary>
internal static class Win32InputInjector
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint MapVkToVsc = 0x00;

    // 절전·화면보호기 차단 플래그
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    // 가상 키 코드 정의
    public const ushort VkShift = 0x10;
    public const ushort VkControl = 0x11;
    public const ushort VkEscape = 0x1B;
    public const ushort VkLeft = 0x25;
    public const ushort VkRight = 0x27;
    public const ushort VkL = 0x4C;
    public const ushort VkF5 = 0x74;
    public const ushort VkVolumeDown = 0xAE;
    public const ushort VkVolumeUp = 0xAF;
    public const ushort VkOemComma = 0xBC;   // ',' 흰 화면 (IME 무관 동작)
    public const ushort VkOemPeriod = 0xBE;  // '.' 화면 검정 (IME 무관 동작)

    /// <summary>
    /// 추상 명령(CmdId)을 활성 앱/OS에 맞는 키 입력으로 변환해 주입한다.
    /// 반환값 sentZero가 true이면 SendInput이 0을 반환한 상태(UIPI 권한 충돌 가능성)이다.
    /// </summary>
    public static (bool Success, bool BlockedByUipi, string Description) ExecuteAbstractCommand(byte cmdId)
    {
        return cmdId switch
        {
            ProtocolConstants.CmdNextSlide => SendSingleKey(VkRight, extended: true, "NEXT_SLIDE (VK_RIGHT)"),
            ProtocolConstants.CmdPrevSlide => SendSingleKey(VkLeft, extended: true, "PREV_SLIDE (VK_LEFT)"),
            ProtocolConstants.CmdScreenBlack => SendSingleKey(VkOemPeriod, extended: false, "SCREEN_BLACK ('.')"),
            ProtocolConstants.CmdScreenWhite => SendSingleKey(VkOemComma, extended: false, "SCREEN_WHITE (',')"),
            ProtocolConstants.CmdStartShow => ExecuteStartShowForForegroundApp(),
            ProtocolConstants.CmdEndShow => SendSingleKey(VkEscape, extended: false, "END_SHOW (Escape)"),
            ProtocolConstants.CmdStartCurrent => SendModifiedKey(VkShift, VkF5, "START_CURRENT (Shift+F5)"),
            ProtocolConstants.CmdVolUp => SendVolumeKey(VkVolumeUp, "VOL_UP (VK_VOLUME_UP)"),
            ProtocolConstants.CmdVolDown => SendVolumeKey(VkVolumeDown, "VOL_DOWN (VK_VOLUME_DOWN)"),
            _ => (false, false, $"미지원 CmdId(0x{cmdId:X2})")
        };
    }

    /// <summary>
    /// 포그라운드 프로세스를 감지해 슬라이드쇼 시작 단축키를 분기한다.
    /// (Adobe Acrobat/Reader: Ctrl+L, PowerPoint 및 기타 기본: F5)
    /// </summary>
    private static (bool Success, bool BlockedByUipi, string Description) ExecuteStartShowForForegroundApp()
    {
        string procName = GetForegroundProcessName();

        if (procName.Equals("Acrobat", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("AcroRd32", StringComparison.OrdinalIgnoreCase))
        {
            return SendModifiedKey(VkControl, VkL, $"START_SHOW [{procName}] (Ctrl+L)");
        }

        // PowerPoint(POWERPNT), Impress(soffice.bin), WPS(wpp) 및 기본 발표 환경은 F5
        string label = string.IsNullOrEmpty(procName) ? "Default" : procName;
        return SendSingleKey(VkF5, extended: false, $"START_SHOW [{label}] (F5)");
    }

    private static string GetForegroundProcessName()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return string.Empty;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
            {
                return string.Empty;
            }

            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 시스템 볼륨 키(VK_VOLUME_UP/DOWN)를 wScan=0 + KEYEVENTF_EXTENDEDKEY로 SendInput 전송하고,
    /// 반환값이 0일 경우 keybd_event 폴백(Down + Up)을 수행한다.
    /// </summary>
    private static (bool Success, bool BlockedByUipi, string Description) SendVolumeKey(ushort virtualKey, string label)
    {
        INPUT[] inputs =
        [
            CreateKeyInput(virtualKey, 0, KeyEventFExtendedKey),
            CreateKeyInput(virtualKey, 0, KeyEventFExtendedKey | KeyEventFKeyUp)
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == inputs.Length)
        {
            return (true, false, label);
        }

        if (sent == 0)
        {
            // SendInput이 0을 반환한 경우 keybd_event 폴백 수행
            keybd_event((byte)virtualKey, 0, KeyEventFExtendedKey, UIntPtr.Zero);
            keybd_event((byte)virtualKey, 0, KeyEventFExtendedKey | KeyEventFKeyUp, UIntPtr.Zero);
            return (true, false, $"{label} [keybd_event 폴백]");
        }

        return (false, false, label);
    }

    private static (bool Success, bool BlockedByUipi, string Description) SendSingleKey(ushort virtualKey, bool extended, string label)
    {
        uint baseFlags = extended ? KeyEventFExtendedKey : 0u;
        ushort scanCode = (ushort)MapVirtualKey(virtualKey, MapVkToVsc);

        INPUT[] inputs =
        [
            CreateKeyInput(virtualKey, scanCode, baseFlags),
            CreateKeyInput(virtualKey, scanCode, baseFlags | KeyEventFKeyUp)
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return (sent == inputs.Length, sent == 0, label);
    }

    private static (bool Success, bool BlockedByUipi, string Description) SendModifiedKey(ushort modifierVk, ushort keyVk, string label)
    {
        ushort modScan = (ushort)MapVirtualKey(modifierVk, MapVkToVsc);
        ushort keyScan = (ushort)MapVirtualKey(keyVk, MapVkToVsc);

        INPUT[] inputs =
        [
            CreateKeyInput(modifierVk, modScan, 0),
            CreateKeyInput(keyVk, keyScan, 0),
            CreateKeyInput(keyVk, keyScan, KeyEventFKeyUp),
            CreateKeyInput(modifierVk, modScan, KeyEventFKeyUp)
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return (sent == inputs.Length, sent == 0, label);
    }

    private static INPUT CreateKeyInput(ushort virtualKey, ushort scanCode, uint flags)
    {
        return new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = scanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    /// <summary>
    /// 발표 중 Windows 절전 및 화면보호기 진입을 차단한다 (호출 스레드 유지 필요).
    /// </summary>
    public static void EnablePresentationAwake()
    {
        _ = SetThreadExecutionState(EsContinuous | EsDisplayRequired | EsSystemRequired);
    }

    /// <summary>
    /// 앱 종료 시 절전 방지 상태를 해제한다.
    /// </summary>
    public static void ClearPresentationAwake()
    {
        _ = SetThreadExecutionState(EsContinuous);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [MarshalAs(UnmanagedType.LPArray), In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    // x64 환경에서 SendInput 구조체 크기를 정확히 맞추기 위해 전체 Union 멤버를 선언
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;

        [FieldOffset(0)]
        public KEYBDINPUT ki;

        [FieldOffset(0)]
        public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
