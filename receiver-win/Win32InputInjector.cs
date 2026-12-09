using System.Runtime.InteropServices;

namespace BleSlideReceiver;

/// <summary>
/// Win32 SendInput을 사용해 하드웨어 스캔코드 및 EXTENDEDKEY 플래그가 포함된 키 입력을 OS에 주입한다.
/// </summary>
internal static class Win32InputInjector
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint MapVkToVsc = 0x00;

    public const ushort VkRight = 0x27;

    /// <summary>
    /// 오른쪽 방향키(VK_RIGHT)를 KEYEVENTF_EXTENDEDKEY 및 하드웨어 스캔코드와 함께 OS에 주입한다.
    /// </summary>
    public static bool SendRightArrow()
    {
        return SendExtendedKey(VkRight);
    }

    private static bool SendExtendedKey(ushort virtualKey)
    {
        ushort scanCode = (ushort)MapVirtualKey(virtualKey, MapVkToVsc);

        INPUT[] inputs =
        [
            new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = virtualKey,
                        wScan = scanCode,
                        dwFlags = KeyEventFExtendedKey,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            },
            new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = virtualKey,
                        wScan = scanCode,
                        dwFlags = KeyEventFExtendedKey | KeyEventFKeyUp,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            }
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [MarshalAs(UnmanagedType.LPArray), In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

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
