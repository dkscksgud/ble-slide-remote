namespace BleSlideReceiver;

/// <summary>
/// PROTOCOL.md (v1.2) 단일 진실 공급원 기반 128-bit 소문자 UUID 및 패킷 상수 정의.
/// </summary>
internal static class ProtocolConstants
{
    // 128-bit 커스텀 서비스 및 3분리 GATT 특성 UUID (소문자 기준)
    public static readonly Guid ServiceUuid = Guid.Parse("7a4b0001-8c3e-4d1a-9f2b-1e5c6d7e8f00");
    public static readonly Guid CtrlFastUuid = Guid.Parse("7a4b0002-8c3e-4d1a-9f2b-1e5c6d7e8f00");
    public static readonly Guid CtrlReliableUuid = Guid.Parse("7a4b0003-8c3e-4d1a-9f2b-1e5c6d7e8f00");
    public static readonly Guid AuthStatusUuid = Guid.Parse("7a4b0004-8c3e-4d1a-9f2b-1e5c6d7e8f00");

    // Opcode 정의
    public const byte OpcodePing = 0x01;
    public const byte OpcodeMouseAction = 0x02;
    public const byte OpcodeAbstractCmd = 0x03;
    public const byte OpcodeTrackpadMove = 0x04;
    public const byte OpcodeUtf8Chunk = 0x05;
    public const byte OpcodeAuthPin = 0x10;
    public const byte OpcodeAuthResume = 0x11;

    // AUTH_STATUS 응답 코드
    public const byte AuthStatusOk = 0x00;
    public const byte AuthStatusInvalidPin = 0x01;
    public const byte AuthStatusLocked = 0x02;
    public const byte AuthStatusTokenExpired = 0x03;
    public const byte AuthStatusForceReset = 0xFF;

    // 하트비트 및 보안 타임아웃 상수
    public const double HeartbeatTimeoutSeconds = 6.0;
    public const double SessionTokenGraceSeconds = 60.0;
    public const int MaxFailedPinAttempts = 5;
    public const int PinLockoutSeconds = 10;

    // 추상 명령 코드표 (Opcode 0x03, CmdId)
    public const byte CmdNextSlide = 0x01;
    public const byte CmdPrevSlide = 0x02;
    public const byte CmdScreenBlack = 0x03;
    public const byte CmdScreenWhite = 0x04;
    public const byte CmdStartShow = 0x05;
    public const byte CmdEndShow = 0x06;
    public const byte CmdStartCurrent = 0x07;
    public const byte CmdVolUp = 0x08;
    public const byte CmdVolDown = 0x09;
}
