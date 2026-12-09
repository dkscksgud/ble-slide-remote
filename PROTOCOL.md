# 오프라인 BLE 발표 리모컨 프로토콜 명세서 (v1.2)

> **단일 진실 공급원 (Single Source of Truth)**
> 모든 수신기(`receiver-win/`, `receiver-mac/`)와 웹 클라이언트(`docs/index.html`)는 본 문서에 정의된 128-bit 소문자 UUID, 패킷 바이너리 레이아웃, 추상 명령 코드를 100% 동일하게 참조한다.

---

## 1. BLE GATT 서비스 및 특성 UUID 정의

Web Bluetooth API 규격에 따라 모든 UUID는 **128-bit 소문자(lowercase)** 형식을 사용한다.

| 구분 | 식별자 | 128-bit UUID (소문자) | GATT 속성 (Properties) | 용도 |
| :--- | :--- | :--- | :--- | :--- |
| **Service** | `SLIDE_REMOTE_SVC` | `7a4b0001-8c3e-4d1a-9f2b-1e5c6d7e8f00` | Primary Service (광고 대상) | 커스텀 발표 리모컨 서비스 |
| **Char 1** | `CTRL_FAST` | `7a4b0002-8c3e-4d1a-9f2b-1e5c6d7e8f00` | `WriteWithoutResponse` (미지원 시 `WriteWithResponse` 폴백) | 저지연 연속 입력 (`0x01` PING, `0x04` 트랙패드) |
| **Char 2** | `CTRL_RELIABLE` | `7a4b0003-8c3e-4d1a-9f2b-1e5c6d7e8f00` | `WriteWithResponse` | 신뢰성 단일 명령 (`0x02` 클릭·드래그, `0x03` 추상 단축키, `0x05` UTF-8 청크) |
| **Char 3** | `AUTH_STATUS` | `7a4b0004-8c3e-4d1a-9f2b-1e5c6d7e8f00` | `WriteWithResponse`, `Notify` | `0x10` 4자리 PIN 인증 및 `0x11` 60초 세션 토큰 복구 |

### 채널 분리 원칙
- **`CTRL_FAST`**: 유실이 허용되는 고빈도/저지연 패킷 전용. 클라이언트는 `characteristic.properties.writeWithoutResponse`를 확인하고, 미지원 환경(일부 iOS/Bluefy 또는 OS 스택)에서는 `writeValueWithResponse`로 자동 폴백한다.
- **`CTRL_RELIABLE`**: 유실이 불가한 단발 명령 전용. 모든 패킷에 1바이트 시퀀스 번호(`Seq`, `0x00`~`0xFF` 순환)를 포함하며, 클라이언트는 단일 In-Flight 직렬화 큐(`!isWriting`)로 동시 쓰기 예외를 방지한다.
- **`AUTH_STATUS`**: 4자리 PIN 전송(`WriteWithResponse`) 및 서버 측 검증 결과·세션 토큰 반환(`Notify`).

---

## 2. 바이너리 패킷 레이아웃 (MTU 20B 이내)

BLE 4.0 기본 ATT MTU(23바이트, 페이로드 최대 **20바이트**) 환경에서 분할 없이 전송 가능하도록 모든 패킷을 20바이트 이하로 고정한다. 다중 바이트 정수 사용 시 **Little-Endian**을 따른다.

### 2.1 `CTRL_FAST` 채널 패킷

#### `0x01` 하트비트 PING (2 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x01` |
| `1` | 1B | `Seq` | `uint8` | 순환 시퀀스 번호 (`0x00`~`0xFF`) |

- **하트비트 주기 및 타임아웃 규격 (Phase 1 확정):**
  - 인증이 완료된 클라이언트는 **2초 주기**로 `CTRL_FAST` 채널에 `0x01` PING 패킷을 전송한다.
  - 수신기는 활성 세션 중 마지막 유효 패킷(`0x01` PING 또는 제어 패킷) 수신 시점으로부터 **6초 이상 무응답**이 지속되면 연결이 끊어진 것으로 판정하여 세션을 자동 해제하고, 발급된 Session Token을 **60초 유예(Reserved)** 상태로 전환한 뒤 BLE 광고를 재개한다.

#### `0x04` 트랙패드 상대좌표 / 스크롤 (4 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x04` |
| `1` | 1B | `Mode` | `uint8` | `0x00`: 커서 상대 이동, `0x01`: 2-finger 스크롤 |
| `2` | 1B | `dX` | `int8` | X축 상대 변위 (`-127` ~ `+127`) |
| `3` | 1B | `dY` | `int8` | Y축 상대 변위 (`-127` ~ `+127`) |

---

### 2.2 `CTRL_RELIABLE` 채널 패킷

#### `0x02` 마우스 클릭·드래그 (4 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x02` |
| `1` | 1B | `Seq` | `uint8` | 순환 시퀀스 번호 (`0x00`~`0xFF`) |
| `2` | 1B | `Button` | `uint8` | `0x01`: 좌클릭, `0x02`: 우클릭, `0x04`: 휠클릭 |
| `3` | 1B | `Action` | `uint8` | `0x01`: Click, `0x02`: DoubleClick, `0x03`: Down(드래그 시작), `0x04`: Up(드래그 종료) |

#### `0x03` 추상 단축키 명령 ID (3 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x03` |
| `1` | 1B | `Seq` | `uint8` | 순환 시퀀스 번호 (`0x00`~`0xFF`) |
| `2` | 1B | `CmdId` | `uint8` | 섹션 3의 추상 명령 코드표 참조 |

#### `0x05` UTF-8 텍스트 분할 청크 (최대 20 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x05` |
| `1` | 1B | `Seq` | `uint8` | 청크 시퀀스 번호 (`0x00`~`0xFF`) |
| `2` | 1B | `Flags` | `uint8` | `bit0 (0x01)`: 마지막 청크(END), `bit1 (0x02)`: 완료 후 Enter 입력 |
| `3..19` | 1~17B | `Payload` | `utf8[]` | UTF-8 인코딩 문자열 조각 (최대 17바이트) |

---

### 2.3 `AUTH_STATUS` 채널 패킷

> **보안 원칙:** 인증(`0x10` 또는 `0x11`)이 완료되지 않은 세션에서 수신되는 `CTRL_FAST` 및 `CTRL_RELIABLE` 패킷은 수신기가 무시(Drop)하며 OS 입력으로 주입하지 않는다. 클라이언트는 요청 전송 전 반드시 `AUTH_STATUS`의 `Notify` 구독을 먼저 활성화해야 한다.

#### `0x10` PIN 인증 요청 (Client → Server, `WriteWithResponse`, 6 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x10` |
| `1` | 1B | `Seq` | `uint8` | 시퀀스 번호 (`0x00`~`0xFF`) |
| `2..5` | 4B | `PinAscii` | `uint8[4]` | 4자리 숫자 PIN의 ASCII 코드 (`0x30`~`0x39` × 4) |

#### `0x10` PIN 인증 응답 (Server → Client, `Notify`, 6 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x10` |
| `1` | 1B | `Status` | `uint8` | `0x00`: 인증 성공, `0x01`: PIN 불일치, `0x02`: 연속 5회 오입력 잠금(10초) |
| `2..5` | 4B | `SessionToken` | `uint8[4]` | 성공 시 **연결 해제 후 60초 유효** 4바이트 비영(Non-zero) 랜덤 세션 토큰 (실패 시 `0x00000000`) |

#### `0x11` 세션 토큰 재연결 요청 (Client → Server, `WriteWithResponse`, 6 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x11` |
| `1` | 1B | `Seq` | `uint8` | 시퀀스 번호 (`0x00`~`0xFF`) |
| `2..5` | 4B | `SessionToken` | `uint8[4]` | 직전 `0x10` 인증 성공 시 발급받은 4바이트 세션 토큰 |

#### `0x11` 세션 토큰 재연결 응답 (Server → Client, `Notify`, 6 Bytes)
| Offset | 크기 | 필드명 | 타입 | 설명 |
| :---: | :---: | :--- | :--- | :--- |
| `0` | 1B | `Opcode` | `uint8` | 고정값 `0x11` |
| `1` | 1B | `Status` | `uint8` | `0x00`: 즉시 복구 성공, `0x03`: 토큰 만료(60초 초과) 또는 불일치 |
| `2..5` | 4B | `SessionToken` | `uint8[4]` | 복구 성공 시 유효 세션 토큰 그대로 반환 (실패 시 `0x00000000`, 클라이언트는 `0x10` PIN 프롬프트로 전환) |

- **60초 무중단 재연결 핸드셰이크 흐름:**
  1. 스마트폰 화면 잠금이나 브라우저 백그라운드 전환으로 BLE 연결이 끊기면, 수신기는 연결 해제 시점으로부터 **60초간** 직전 `SessionToken`을 메모리에 보존(Reserved)하고 광고를 재개한다.
  2. 클라이언트가 포그라운드 복귀(`visibilitychange`) 등으로 재연결한 직후 메모리에 보관 중인 토큰으로 `[0x11, Seq, Token[0..3]]`을 전송하면, 60초 이내일 경우 PIN 재입력 없이 즉시 인증 세션이 복구된다.
  3. 수신기 트레이 메뉴에서 `[새 PIN 발급]` 또는 `[연결 강제 초기화]`를 실행하면 기존 `SessionToken`은 즉시 폐기된다.

---

## 3. 추상 명령 코드표 (`Opcode 0x03`, `CmdId`)

웹 클라이언트는 OS나 발표 앱 종류를 알 필요 없이 추상 `CmdId`만 전송하며, 각 OS 수신기가 활성 앱/OS에 맞는 키 입력으로 변환한다.

| `CmdId` | 상수명 | 기능 설명 | Windows 매핑 | macOS 매핑 | 비고 / 우선순위 |
| :---: | :--- | :--- | :--- | :--- | :--- |
| `0x01` | `CMD_NEXT_SLIDE` | 다음 슬라이드 | `VK_RIGHT` (`0x27`, `EXTENDEDKEY`) | `Right Arrow` | **Phase 0 PoC 대상** |
| `0x02` | `CMD_PREV_SLIDE` | 이전 슬라이드 | `VK_LEFT` (`0x25`, `EXTENDEDKEY`) | `Left Arrow` | |
| `0x03` | `CMD_SCREEN_BLACK` | 화면 검정 토글 | `.` (마침표, `VK_OEM_PERIOD`) 우선 | `.` (마침표) 우선 | PowerPoint/Keynote 공통 표준 (`.` 우선) |
| `0x04` | `CMD_SCREEN_WHITE` | 흰 화면 토글 | `,` (쉼표, `VK_OEM_COMMA`) 우선 | `,` (쉼표) 우선 | PowerPoint/Keynote 공통 표준 (`,` 우선) |
| `0x05` | `CMD_START_SHOW` | 슬라이드쇼 시작 | 앱별 분기 (아래 표 참조) | 앱별 분기 (아래 표 참조) | **미리보기 `Cmd+L` 금지** |
| `0x06` | `CMD_END_SHOW` | 슬라이드쇼 종료 | `Escape` (`VK_ESCAPE`) | `Escape` | |
| `0x07` | `CMD_START_CURRENT` | 현재 슬라이드부터 시작 | PPT: `Shift+F5` | PPT: `Cmd+Return` | 선택 리매핑 지원 |
| `0x08` | `CMD_VOL_UP` | 시스템 볼륨 증가 | `VK_VOLUME_UP` (`0xAF`, `EXTENDEDKEY`) | Volume Up Media Key | Phase 1 추가 |
| `0x09` | `CMD_VOL_DOWN` | 시스템 볼륨 감소 | `VK_VOLUME_DOWN` (`0xAE`, `EXTENDEDKEY`) | Volume Down Media Key | Phase 1 추가 |

### 3.1 `CMD_START_SHOW` (`0x05`) 앱별 고정 단축키 매핑

| 대상 앱 | OS | 확정 단축키 | 주의사항 |
| :--- | :--- | :--- | :--- |
| **Microsoft PowerPoint** | Windows | `F5` | 처음부터 슬라이드쇼 시작 |
| **Microsoft PowerPoint** | macOS | `Cmd + Shift + Return` | 처음부터 슬라이드쇼 시작 |
| **Apple Keynote** | macOS | `Option + Cmd + P` | 슬라이드쇼 재생 |
| **Adobe Acrobat / Reader** | Windows / macOS | `Ctrl + L` (Win) / `Cmd + L` (Mac) | 전체 화면 모드 |
| **macOS 미리보기 (Preview)** | macOS | **`Shift + Cmd + F` 고정** | **`Cmd + L` 절대 사용 금지** (Preview에서 `Cmd + L`은 '왼쪽으로 회전' 단축키로 동작하는 버그/오동작 유발) |

---

## 4. 구현 주의사항 (플랫폼 제약)

1. **Windows (WinRT `GattServiceProvider`)**:
   - WinRT API는 광고 로컬 이름(Local Name) 동적 변경을 지원하지 않으므로 **128-bit 서비스 UUID 광고**만 수행한다.
   - `StopAdvertising()` 호출 후 WinRT 내부 `AdvertisementStatus`가 갱신되지 않는 OS 버그에 대비해 수신기 내부에서 별도 상태 플래그(`_isAdvertising`)를 직접 관리한다.
   - 방향키(`VK_RIGHT` 등) 주입 시 Win32 `SendInput`에 `KEYEVENTF_EXTENDEDKEY` 플래그와 `MapVirtualKey` 하드웨어 스캔코드를 반드시 함께 설정한다.
2. **iOS (Bluefy WKWebView)**:
   - WKWebView 환경에서는 PWA Service Worker 오프라인 캐싱이 동작하지 않으므로 `docs/index.html`은 외부 의존성 없는 단일 경량 HTML로 유지한다.
   - iOS 설정 앱에서 BLE 페어링을 수행하면 Web Bluetooth 연결이 꼬이므로 페어링 없이 Bluefy 내에서 직접 연결한다.
