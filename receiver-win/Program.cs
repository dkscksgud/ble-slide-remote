using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace BleSlideReceiver;

internal static class Program
{
    private static GattServiceProvider? _serviceProvider;
    private static GattLocalCharacteristic? _ctrlFastChar;
    private static GattLocalCharacteristic? _ctrlReliableChar;
    private static GattLocalCharacteristic? _authStatusChar;

    // WinRT StopAdvertising() 호출 후 AdvertisementStatus 미갱신 버그 대비 자체 상태 플래그
    private static bool _isAdvertising;
    private static readonly object _advLock = new();

    private static async Task<int> Main()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine(" BLE 발표 리모컨 Windows 수신기 (v1.2 Phase 0 PoC)");
        Console.WriteLine("==================================================");
        Console.WriteLine($"PC 호스트명 (MachineName): {Environment.MachineName}");

        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null)
            {
                Console.WriteLine("BluetoothAdapter.IsPeripheralRoleSupported: False (블루투스 어댑터를 찾을 수 없음)");
                return 1;
            }

            bool isPeripheralSupported = adapter.IsPeripheralRoleSupported;
            Console.WriteLine($"BluetoothAdapter.IsPeripheralRoleSupported: {isPeripheralSupported}");

            if (!isPeripheralSupported)
            {
                Console.WriteLine("[오류] 현재 블루투스 어댑터가 BLE Peripheral(GATT 서버) 역할을 지원하지 않습니다.");
                return 1;
            }

            var serviceResult = await GattServiceProvider.CreateAsync(ProtocolConstants.ServiceUuid);
            if (serviceResult.Error != BluetoothError.Success)
            {
                Console.WriteLine($"[오류] GattServiceProvider 생성 실패: {serviceResult.Error}");
                return 1;
            }

            _serviceProvider = serviceResult.ServiceProvider;
            _serviceProvider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;

            if (!await RegisterCharacteristicsAsync(_serviceProvider.Service))
            {
                return 1;
            }

            StartBleAdvertising();

            Console.WriteLine();
            Console.WriteLine($"서비스 UUID 광고 중: {ProtocolConstants.ServiceUuid:D}");
            Console.WriteLine("종료하려면 Ctrl+C 또는 Enter 키를 누르세요...");

            using var exitSignal = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                exitSignal.Set();
            };

            _ = Task.Run(() =>
            {
                Console.ReadLine();
                exitSignal.Set();
            });

            exitSignal.Wait();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[예외] 수신기 실행 중 오류 발생: {ex.Message}");
            return 1;
        }
        finally
        {
            StopBleAdvertising();
            Console.WriteLine("수신기를 종료했습니다.");
        }
    }

    private static async Task<bool> RegisterCharacteristicsAsync(GattLocalService service)
    {
        // 1. CTRL_FAST: WriteWithoutResponse (+ 미지원 클라이언트 폴백용 Write)
        var fastParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.WriteWithoutResponse | GattCharacteristicProperties.Write,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "CTRL_FAST"
        };
        var fastResult = await service.CreateCharacteristicAsync(ProtocolConstants.CtrlFastUuid, fastParams);
        if (fastResult.Error != BluetoothError.Success)
        {
            Console.WriteLine($"[오류] CTRL_FAST 특성 생성 실패: {fastResult.Error}");
            return false;
        }
        _ctrlFastChar = fastResult.Characteristic;
        _ctrlFastChar.WriteRequested += OnCtrlFastWriteRequested;

        // 2. CTRL_RELIABLE: WriteWithResponse
        var reliableParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Write,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "CTRL_RELIABLE"
        };
        var reliableResult = await service.CreateCharacteristicAsync(ProtocolConstants.CtrlReliableUuid, reliableParams);
        if (reliableResult.Error != BluetoothError.Success)
        {
            Console.WriteLine($"[오류] CTRL_RELIABLE 특성 생성 실패: {reliableResult.Error}");
            return false;
        }
        _ctrlReliableChar = reliableResult.Characteristic;
        _ctrlReliableChar.WriteRequested += OnCtrlReliableWriteRequested;

        // 3. AUTH_STATUS: WriteWithResponse + Notify (v1.2 구조 예약)
        var authParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.Notify,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "AUTH_STATUS"
        };
        var authResult = await service.CreateCharacteristicAsync(ProtocolConstants.AuthStatusUuid, authParams);
        if (authResult.Error != BluetoothError.Success)
        {
            Console.WriteLine($"[오류] AUTH_STATUS 특성 생성 실패: {authResult.Error}");
            return false;
        }
        _authStatusChar = authResult.Characteristic;
        _authStatusChar.WriteRequested += OnAuthStatusWriteRequested;

        Console.WriteLine("GATT 특성 3종 등록 완료 (CTRL_FAST, CTRL_RELIABLE, AUTH_STATUS)");
        return true;
    }

    private static void StartBleAdvertising()
    {
        lock (_advLock)
        {
            if (_serviceProvider is null || _isAdvertising)
            {
                return;
            }

            // WinRT는 광고 로컬명 동적 변경 불가 -> 128-bit 서비스 UUID 광고만 활성화
            var advParams = new GattServiceProviderAdvertisingParameters
            {
                IsDiscoverable = true,
                IsConnectable = true
            };

            _serviceProvider.StartAdvertising(advParams);
            _isAdvertising = true;
            Console.WriteLine($"[광고] StartAdvertising 호출 완료 (_isAdvertising={_isAdvertising})");
        }
    }

    private static void StopBleAdvertising()
    {
        lock (_advLock)
        {
            if (_serviceProvider is null || !_isAdvertising)
            {
                return;
            }

            try
            {
                _serviceProvider.StopAdvertising();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[경고] StopAdvertising 예외: {ex.Message}");
            }
            finally
            {
                // WinRT 내부 AdvertisementStatus 미갱신 버그에 대비해 자체 플래그를 직접 갱신
                _isAdvertising = false;
                Console.WriteLine($"[광고] StopAdvertising 완료 (_isAdvertising={_isAdvertising})");
            }
        }
    }

    private static void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs args)
    {
        Console.WriteLine($"[광고 상태 이벤트] WinRT Status={args.Status}, Error={args.Error}, LocalFlag={_isAdvertising}");
    }

    private static async void OnCtrlFastWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null)
            {
                return;
            }

            byte[] payload = ReadBuffer(request.Value);
            Console.WriteLine($"[CTRL_FAST] 수신 ({payload.Length}B): {BitConverter.ToString(payload)}");

            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CTRL_FAST 오류] {ex.Message}");
        }
    }

    private static async void OnCtrlReliableWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null)
            {
                return;
            }

            byte[] payload = ReadBuffer(request.Value);

            // Opcode 0x03 (추상 단축키 명령, 3바이트): [0]=0x03, [1]=Seq, [2]=CmdId
            if (payload.Length >= 3 && payload[0] == ProtocolConstants.OpcodeAbstractCmd)
            {
                byte seq = payload[1];
                byte cmdId = payload[2];

                if (cmdId == ProtocolConstants.CmdNextSlide)
                {
                    bool injected = Win32InputInjector.SendRightArrow();
                    int lastError = injected ? 0 : Marshal.GetLastWin32Error();
                    Console.WriteLine($"[CTRL_RELIABLE] NEXT_SLIDE 수신 (Seq={seq}) -> VK_RIGHT 주입: {(injected ? "성공" : $"실패(Win32Err={lastError})")}");
                }
                else
                {
                    Console.WriteLine($"[CTRL_RELIABLE] 미구현 추상 명령 (Seq={seq}, CmdId=0x{cmdId:X2}) - Phase 0 범위 외");
                }
            }
            else
            {
                Console.WriteLine($"[CTRL_RELIABLE] 패킷 수신 ({payload.Length}B): {BitConverter.ToString(payload)}");
            }

            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CTRL_RELIABLE 오류] {ex.Message}");
        }
    }

    private static async void OnAuthStatusWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null)
            {
                return;
            }

            byte[] payload = ReadBuffer(request.Value);
            Console.WriteLine($"[AUTH_STATUS] 수신 ({payload.Length}B): {BitConverter.ToString(payload)} (Phase 0 예약)");

            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AUTH_STATUS 오류] {ex.Message}");
        }
    }

    private static byte[] ReadBuffer(IBuffer buffer)
    {
        if (buffer.Length == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] data = new byte[buffer.Length];
        DataReader.FromBuffer(buffer).ReadBytes(data);
        return data;
    }
}
