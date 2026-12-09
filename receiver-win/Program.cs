using System.Windows.Forms;

namespace BleSlideReceiver;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var singleInstanceMutex = new Mutex(true, @"Local\BleSlideReceiver_v1_2", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "BLE 발표 리모컨 수신기가 이미 시스템 트레이에서 실행 중입니다.",
                "BLE 발표 리모컨",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
