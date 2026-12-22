using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace BleSlideReceiver;

/// <summary>
/// WinRT GattServiceProvider 기반 BLE 서버 (PIN 인증, 60초 토큰 복구, 2초/6초 하트비트, 단일 기기 광고 제어).
/// </summary>
internal sealed class BleReceiverServer : IDisposable
{
    private GattServiceProvider? _serviceProvider;
    private GattLocalCharacteristic? _ctrlFastChar;
    private GattLocalCharacteristic? _ctrlReliableChar;
    private GattLocalCharacteristic? _authStatusChar;

    // WinRT StopAdvertising() 상태 미갱신 버그 방어용 자체 플래그
    private bool _isAdvertising;
    private readonly object _stateLock = new();

    // 보안 및 세션 상태
    private string _currentPin = GenerateRandomPin();
    private byte[]? _sessionToken;
    private bool _isAuthenticated;
    private string? _activeDeviceId;
    private GattSession? _activeGattSession;
    private DateTime _lastActivityUtc = DateTime.MinValue;
    private DateTime _tokenGraceExpiresUtc = DateTime.MinValue;

    // PIN 브루트포스 방어 (5회 실패 시 10초 잠금)
    private int _failedPinAttempts;
    private DateTime _lockoutUntilUtc = DateTime.MinValue;

    // 하트비트 감시 타이머 (1초 주기로 6초 무응답 검사)
    private System.Threading.Timer? _watchdogTimer;
    private bool _disposed;

    public string CurrentPin
    {
        get { lock (_stateLock) { return _currentPin; } }
    }

    public bool IsConnected
    {
        get { lock (_stateLock) { return _isAuthenticated; } }
    }

    public bool IsAdvertising
    {
        get { lock (_stateLock) { return _isAdvertising; } }
    }

    /// <summary>
    /// 인증 연결/해제 또는 PIN 변경 시 발생 (UI 스레드 마샬링은 구독자가 수행).
    /// </summary>
    public event Action? StateChanged;

    /// <summary>
    /// SendInput 반환값이 0(UIPI 관리자 권한 충돌)일 때 발생.
    /// </summary>
    public event Action<string>? UipiBlockedDetected;

    public async Task<(bool Ok, string ErrorMessage)> StartAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null)
            {
                ReceiverLogger.Log(ReceiverLogger.BleConn, "블루투스 어댑터 없음 (IsPeripheralRoleSupported=False)");
                return (false, "블루투스 어댑터를 찾을 수 없습니다 (IsPeripheralRoleSupported: False).");
            }

            ReceiverLogger.Log(ReceiverLogger.BleConn, $"어댑터 진단 완료 (Host={Environment.MachineName}, IsPeripheralRoleSupported={adapter.IsPeripheralRoleSupported})");

            if (!adapter.IsPeripheralRoleSupported)
            {
                return (false, "현재 PC 블루투스 어댑터가 BLE Peripheral(GATT 서버) 역할을 지원하지 않습니다.");
            }

            var serviceResult = await GattServiceProvider.CreateAsync(ProtocolConstants.ServiceUuid);
            if (serviceResult.Error != BluetoothError.Success)
            {
                return (false, $"GattServiceProvider 생성 실패: {serviceResult.Error}");
            }

            _serviceProvider = serviceResult.ServiceProvider;

            if (!await RegisterCharacteristicsAsync(_serviceProvider.Service))
            {
                return (false, "GATT 특성(CTRL_FAST / CTRL_RELIABLE / AUTH_STATUS) 생성에 실패했습니다.");
            }

            StartBleAdvertising();
            _watchdogTimer = new System.Threading.Timer(CheckHeartbeatTimeout, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, $"BLE 서버 초기화 예외: {ex.Message}");
        }
    }

    private async Task<bool> RegisterCharacteristicsAsync(GattLocalService service)
    {
        // 1. CTRL_FAST (WriteWithoutResponse + 폴백용 Write)
        var fastParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.WriteWithoutResponse | GattCharacteristicProperties.Write,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "CTRL_FAST"
        };
        var fastResult = await service.CreateCharacteristicAsync(ProtocolConstants.CtrlFastUuid, fastParams);
        if (fastResult.Error != BluetoothError.Success) return false;
        _ctrlFastChar = fastResult.Characteristic;
        _ctrlFastChar.WriteRequested += OnCtrlFastWriteRequested;

        // 2. CTRL_RELIABLE (WriteWithResponse)
        var reliableParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Write,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "CTRL_RELIABLE"
        };
        var reliableResult = await service.CreateCharacteristicAsync(ProtocolConstants.CtrlReliableUuid, reliableParams);
        if (reliableResult.Error != BluetoothError.Success) return false;
        _ctrlReliableChar = reliableResult.Characteristic;
        _ctrlReliableChar.WriteRequested += OnCtrlReliableWriteRequested;

        // 3. AUTH_STATUS (WriteWithResponse + Notify)
        var authParams = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.Notify,
            WriteProtectionLevel = GattProtectionLevel.Plain,
            UserDescription = "AUTH_STATUS"
        };
        var authResult = await service.CreateCharacteristicAsync(ProtocolConstants.AuthStatusUuid, authParams);
        if (authResult.Error != BluetoothError.Success) return false;
        _authStatusChar = authResult.Characteristic;
        _authStatusChar.WriteRequested += OnAuthStatusWriteRequested;

        return true;
    }

    private void StartBleAdvertising()
    {
        lock (_stateLock)
        {
            if (_disposed || _serviceProvider is null || _isAdvertising)
            {
                return;
            }

            try
            {
                var advParams = new GattServiceProviderAdvertisingParameters
                {
                    IsDiscoverable = true,
                    IsConnectable = true
                };
                _serviceProvider.StartAdvertising(advParams);
                _isAdvertising = true;
                ReceiverLogger.Log(ReceiverLogger.BleConn, $"광고 시작 (_isAdvertising={_isAdvertising})");
            }
            catch
            {
                _isAdvertising = false;
                ReceiverLogger.Log(ReceiverLogger.BleConn, $"광고 시작 실패 (_isAdvertising={_isAdvertising})");
            }
        }
    }

    private void StopBleAdvertising()
    {
        lock (_stateLock)
        {
            if (_serviceProvider is null || !_isAdvertising)
            {
                return;
            }

            try
            {
                _serviceProvider.StopAdvertising();
            }
            catch
            {
                // WinRT 광고 중지 예외 무시
            }
            finally
            {
                _isAdvertising = false;
                ReceiverLogger.Log(ReceiverLogger.BleConn, $"광고 중지 (_isAdvertising={_isAdvertising})");
            }
        }
    }

    /// <summary>
    /// [새 PIN 발급]: 기존 세션·토큰을 즉시 폐기하고 새 4자리 PIN을 발급한 뒤 광고를 재개한다.
    /// </summary>
    public Task IssueNewPinAsync() => ResetSessionInternalAsync(rotatePin: true);

    /// <summary>
    /// [연결 강제 초기화]: PIN은 유지하되 현재 연결 및 60초 유예 토큰을 즉시 폐기하고 광고를 재시작한다.
    /// </summary>
    public Task ForceResetConnectionAsync() => ResetSessionInternalAsync(rotatePin: false);

    private async Task ResetSessionInternalAsync(bool rotatePin)
    {
        await NotifyForceResetIfSubscribedAsync();
        await Task.Delay(150);

        lock (_stateLock)
        {
            DetachActiveSessionLocked();
            if (rotatePin)
            {
                _currentPin = GenerateRandomPin();
            }
            _sessionToken = null;
            _isAuthenticated = false;
            _activeDeviceId = null;
            _tokenGraceExpiresUtc = DateTime.MinValue;
            _failedPinAttempts = 0;
            _lockoutUntilUtc = DateTime.MinValue;
        }

        StopBleAdvertising();
        StartBleAdvertising();
        ReceiverLogger.Log(ReceiverLogger.AuthSecurity, rotatePin ? "새 PIN 발급 및 기존 세션 초기화 완료" : "연결 강제 초기화 및 토큰 폐기 완료");
        StateChanged?.Invoke();
    }

    private void CheckHeartbeatTimeout(object? state)
    {
        bool timedOut = false;
        lock (_stateLock)
        {
            if (_disposed || !_isAuthenticated)
            {
                return;
            }

            if ((DateTime.UtcNow - _lastActivityUtc).TotalSeconds >= ProtocolConstants.HeartbeatTimeoutSeconds)
            {
                TransitionToGracePeriodLocked();
                timedOut = true;
            }
        }

        if (timedOut)
        {
            ReceiverLogger.Log(ReceiverLogger.Heartbeat, "6초 무응답 타임아웃 감지 -> 세션 해제 및 60초 토큰 유예 전환");
            StartBleAdvertising();
            StateChanged?.Invoke();
        }
    }

    private void OnActiveGattSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (args.Status != GattSessionStatus.Closed)
        {
            return;
        }

        bool wasAuthenticated = false;
        lock (_stateLock)
        {
            if (_activeDeviceId == sender.DeviceId.Id && _isAuthenticated)
            {
                TransitionToGracePeriodLocked();
                wasAuthenticated = true;
            }
        }

        if (wasAuthenticated)
        {
            ReceiverLogger.Log(ReceiverLogger.BleConn, "GATT 세션 종료 감지 -> 60초 토큰 유예 전환 및 광고 재개");
            StartBleAdvertising();
            StateChanged?.Invoke();
        }
    }

    private void TransitionToGracePeriodLocked()
    {
        DetachActiveSessionLocked();
        _isAuthenticated = false;
        _activeDeviceId = null;
        if (_sessionToken is not null)
        {
            _tokenGraceExpiresUtc = DateTime.UtcNow.AddSeconds(ProtocolConstants.SessionTokenGraceSeconds);
        }
    }

    private void BindActiveSessionLocked(GattSession session)
    {
        DetachActiveSessionLocked();
        _activeGattSession = session;
        _activeDeviceId = session.DeviceId.Id;
        _activeGattSession.SessionStatusChanged += OnActiveGattSessionStatusChanged;
    }

    private void DetachActiveSessionLocked()
    {
        if (_activeGattSession is not null)
        {
            try
            {
                _activeGattSession.SessionStatusChanged -= OnActiveGattSessionStatusChanged;
            }
            catch { }
            _activeGattSession = null;
        }
    }

    private async void OnAuthStatusWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null) return;

            byte[] payload = ReadBuffer(request.Value);
            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }

            if (payload.Length < 6)
            {
                return;
            }

            byte opcode = payload[0];

            if (opcode == ProtocolConstants.OpcodeAuthPin)
            {
                await HandlePinAuthAsync(args.Session, payload);
            }
            else if (opcode == ProtocolConstants.OpcodeAuthResume)
            {
                await HandleTokenResumeAsync(args.Session, payload);
            }
        }
        catch
        {
            // 비정상 인증 패킷 무시
        }
    }

    private async Task HandlePinAuthAsync(GattSession session, byte[] payload)
    {
        byte[] response = new byte[6];
        response[0] = ProtocolConstants.OpcodeAuthPin;
        bool authSucceeded = false;

        lock (_stateLock)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _lockoutUntilUtc)
            {
                response[1] = ProtocolConstants.AuthStatusLocked;
            }
            else
            {
                byte[] expectedPinBytes = Encoding.ASCII.GetBytes(_currentPin);
                byte[] receivedPin = payload[2..6];

                if (CryptographicOperations.FixedTimeEquals(receivedPin, expectedPinBytes))
                {
                    _failedPinAttempts = 0;
                    _lockoutUntilUtc = DateTime.MinValue;
                    _sessionToken = GenerateNonZeroToken();
                    BindActiveSessionLocked(session);
                    _isAuthenticated = true;
                    _lastActivityUtc = now;
                    _tokenGraceExpiresUtc = DateTime.MaxValue;

                    response[1] = ProtocolConstants.AuthStatusOk;
                    System.Buffer.BlockCopy(_sessionToken, 0, response, 2, 4);
                    authSucceeded = true;
                }
                else
                {
                    _failedPinAttempts++;
                    if (_failedPinAttempts >= ProtocolConstants.MaxFailedPinAttempts)
                    {
                        _failedPinAttempts = 0;
                        _lockoutUntilUtc = now.AddSeconds(ProtocolConstants.PinLockoutSeconds);
                        response[1] = ProtocolConstants.AuthStatusLocked;
                    }
                    else
                    {
                        response[1] = ProtocolConstants.AuthStatusInvalidPin;
                    }
                }
            }
        }

        await NotifyAuthBytesAsync(response);

        if (authSucceeded)
        {
            ReceiverLogger.Log(ReceiverLogger.AuthSecurity, "0x10 PIN 인증 성공 -> 4B 세션 토큰 발급 및 광고 중지");
            // 연결 완료 시 타 기기 간섭 차단을 위해 BLE 광고 중지
            StopBleAdvertising();
            StateChanged?.Invoke();
        }
        else
        {
            ReceiverLogger.Log(ReceiverLogger.AuthSecurity, $"0x10 PIN 인증 실패 (Status=0x{response[1]:X2})");
        }
    }

    private async Task HandleTokenResumeAsync(GattSession session, byte[] payload)
    {
        byte[] response = new byte[6];
        response[0] = ProtocolConstants.OpcodeAuthResume;
        bool resumeSucceeded = false;

        lock (_stateLock)
        {
            DateTime now = DateTime.UtcNow;
            byte[] clientToken = payload[2..6];

            bool tokenValid = _sessionToken is not null &&
                              (_isAuthenticated || now <= _tokenGraceExpiresUtc) &&
                              CryptographicOperations.FixedTimeEquals(clientToken, _sessionToken);

            if (tokenValid && _sessionToken is not null)
            {
                BindActiveSessionLocked(session);
                _isAuthenticated = true;
                _lastActivityUtc = now;
                _tokenGraceExpiresUtc = DateTime.MaxValue;

                response[1] = ProtocolConstants.AuthStatusOk;
                System.Buffer.BlockCopy(_sessionToken, 0, response, 2, 4);
                resumeSucceeded = true;
            }
            else
            {
                response[1] = ProtocolConstants.AuthStatusTokenExpired;
            }
        }

        await NotifyAuthBytesAsync(response);

        if (resumeSucceeded)
        {
            ReceiverLogger.Log(ReceiverLogger.AuthSecurity, "0x11 60초 세션 토큰 즉시 복구 성공");
            StopBleAdvertising();
            StateChanged?.Invoke();
        }
        else
        {
            ReceiverLogger.Log(ReceiverLogger.AuthSecurity, "0x11 세션 토큰 만료/불일치 (Status=0x03)");
        }
    }

    private async void OnCtrlFastWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null) return;

            byte[] payload = ReadBuffer(request.Value);
            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }

            lock (_stateLock)
            {
                if (!_isAuthenticated || _activeDeviceId != args.Session.DeviceId.Id)
                {
                    return;
                }

                // 0x01 PING (2B) 및 유효 CTRL_FAST 패킷 수신 시 하트비트 시각 갱신
                if (payload.Length > 0)
                {
                    _lastActivityUtc = DateTime.UtcNow;
                }
            }
        }
        catch
        {
            // 스트림 예외 무시
        }
    }

    private async void OnCtrlReliableWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request is null) return;

            byte[] payload = ReadBuffer(request.Value);
            if (request.Option == GattWriteOption.WriteWithResponse)
            {
                request.Respond();
            }

            bool authorized = false;
            lock (_stateLock)
            {
                if (_isAuthenticated && _activeDeviceId == args.Session.DeviceId.Id)
                {
                    _lastActivityUtc = DateTime.UtcNow;
                    authorized = true;
                }
            }

            if (!authorized)
            {
                return;
            }

            if (payload.Length >= 3 && payload[0] == ProtocolConstants.OpcodeAbstractCmd)
            {
                byte cmdId = payload[2];
                var (success, blockedByUipi, desc) = Win32InputInjector.ExecuteAbstractCommand(cmdId);
                ReceiverLogger.Log(ReceiverLogger.InputCmd, $"명령 수신 CmdId=0x{cmdId:X2} ({desc}) -> {(success ? "성공" : blockedByUipi ? "UIPI 차단" : "실패")}");
                if (blockedByUipi)
                {
                    UipiBlockedDetected?.Invoke(desc);
                }
            }
        }
        catch
        {
            // 스트림 예외 무시
        }
    }

    private async Task NotifyForceResetIfSubscribedAsync()
    {
        byte[] resetPacket = [ProtocolConstants.OpcodeAuthPin, ProtocolConstants.AuthStatusForceReset, 0, 0, 0, 0];
        await NotifyAuthBytesAsync(resetPacket);
    }

    private async Task NotifyAuthBytesAsync(byte[] data)
    {
        var authChar = _authStatusChar;
        if (authChar is null)
        {
            return;
        }

        try
        {
            if (authChar.SubscribedClients.Count == 0)
            {
                return;
            }

            IBuffer buffer = data.AsBuffer();
            await authChar.NotifyValueAsync(buffer);
        }
        catch
        {
            // 알림 전송 중 연결 해제 시 무시
        }
    }

    private static string GenerateRandomPin()
    {
        return RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
    }

    private static byte[] GenerateNonZeroToken()
    {
        byte[] token = new byte[4];
        do
        {
            RandomNumberGenerator.Fill(token);
        } while (token[0] == 0 && token[1] == 0 && token[2] == 0 && token[3] == 0);

        return token;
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

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            DetachActiveSessionLocked();
        }

        _watchdogTimer?.Dispose();
        _watchdogTimer = null;
        StopBleAdvertising();
    }
}
