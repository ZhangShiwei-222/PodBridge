#pragma once

#include <stddef.h>
#include <stdint.h>

#define OPENAAP_IOHOST_MAGIC 0x4849414fu
#define OPENAAP_IOHOST_ABI_MAJOR 1u
#define OPENAAP_IOHOST_ABI_MINOR 2u

#define OPENAAP_IOHOST_STREAM_MAGIC 0x3253414fu
#define OPENAAP_IOHOST_STREAM_ABI_MAJOR 1u
#define OPENAAP_IOHOST_STREAM_ABI_MINOR_LEGACY 0u
// Existing emitters keep producing minor 0 until they explicitly negotiate the feature below.
#define OPENAAP_IOHOST_STREAM_ABI_MINOR 0u
#define OPENAAP_IOHOST_STREAM_ABI_MINOR_MAXIMUM 1u
#define OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR 1u
#define OPENAAP_IOHOST_STREAM_FEATURE_DUPLEX_CONTROL_V1 0x00000001u
#define OPENAAP_IOHOST_STREAM_VALID_FEATURES OPENAAP_IOHOST_STREAM_FEATURE_DUPLEX_CONTROL_V1
#define OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES 4096u
#define OPENAAP_IOHOST_STREAM_REQUIRED_DRIVER_FEATURES 0x00000003u
#define OPENAAP_IOHOST_STREAM_VALID_DRIVER_FEATURES 0x00000003u
#define OPENAAP_IOHOST_STREAM_DRIVER_ABI_MAJOR 1u
#define OPENAAP_IOHOST_STREAM_DRIVER_ABI_MINOR_MINIMUM 2u
#define OPENAAP_IOHOST_STREAM_DRIVER_ABI_MINOR_MAXIMUM 2u

// Independent service -> IoHost protocol. It carries only closed, semantic controls; there is no
// variable raw-SDU field in this ABI.
#define OPENAAP_IOHOST_CONTROL_MAGIC 0x3143414fu
#define OPENAAP_IOHOST_CONTROL_ABI_MAJOR 1u
#define OPENAAP_IOHOST_CONTROL_ABI_MINOR 0u
#define OPENAAP_IOHOST_CONTROL_TYPED_PAYLOAD_BYTES 32u
#define OPENAAP_IOHOST_CONTROL_NOISE_MODE_AACP_SDU_BYTES 11u
#define OPENAAP_IOHOST_CONTROL_CONVERSATION_AWARENESS_AACP_SDU_BYTES 11u

typedef enum _OPENAAP_IOHOST_RESULT {
    OpenAapIoHostSuccess = 0,
    OpenAapIoHostDriverUnavailable = 1,
    OpenAapIoHostAmbiguousDevice = 2,
    OpenAapIoHostOpenFailed = 3,
    OpenAapIoHostDriverAbiMismatch = 4,
    OpenAapIoHostIoTimedOut = 5,
    OpenAapIoHostIoFailed = 6,
    OpenAapIoHostInternalError = 7,
} OPENAAP_IOHOST_RESULT;

typedef enum _OPENAAP_IOHOST_STREAM_FRAME_TYPE {
    OpenAapIoHostStreamHello = 1,
    OpenAapIoHostStreamTransportState = 2,
    OpenAapIoHostStreamSdu = 3,
    OpenAapIoHostStreamHeartbeat = 4,
    OpenAapIoHostStreamTerminalError = 5,
    OpenAapIoHostStreamControlCompletion = 6,
} OPENAAP_IOHOST_STREAM_FRAME_TYPE;

typedef enum _OPENAAP_IOHOST_CONTROL_FRAME_TYPE {
    OpenAapIoHostControlCommand = 1,
} OPENAAP_IOHOST_CONTROL_FRAME_TYPE;

typedef enum _OPENAAP_IOHOST_CONTROL_KIND {
    OpenAapIoHostControlSetNoiseControlMode = 0x0d,
    OpenAapIoHostControlSetConversationAwareness = 0x28,
} OPENAAP_IOHOST_CONTROL_KIND;

typedef enum _OPENAAP_IOHOST_NOISE_CONTROL_MODE {
    OpenAapIoHostNoiseControlOff = 1,
    OpenAapIoHostNoiseControlCancellation = 2,
    OpenAapIoHostNoiseControlTransparency = 3,
    OpenAapIoHostNoiseControlAdaptive = 4,
} OPENAAP_IOHOST_NOISE_CONTROL_MODE;

typedef enum _OPENAAP_IOHOST_BOOLEAN_CONTROL_VALUE {
    OpenAapIoHostControlDisabled = 0,
    OpenAapIoHostControlEnabled = 1,
} OPENAAP_IOHOST_BOOLEAN_CONTROL_VALUE;

typedef enum _OPENAAP_IOHOST_CONTROL_COMPLETION_RESULT {
    OpenAapIoHostControlCompletionSuccess = 0,
    OpenAapIoHostControlCompletionRejected = 1,
    OpenAapIoHostControlCompletionIoFailed = 2,
} OPENAAP_IOHOST_CONTROL_COMPLETION_RESULT;

typedef enum _OPENAAP_IOHOST_STREAM_ERROR_STAGE {
    OpenAapIoHostStreamStageEnumerate = 1,
    OpenAapIoHostStreamStageContainerId = 2,
    OpenAapIoHostStreamStageOpen = 3,
    OpenAapIoHostStreamStageCaps = 4,
    OpenAapIoHostStreamStageApproval = 5,
    OpenAapIoHostStreamStageConnect = 6,
    OpenAapIoHostStreamStageState = 7,
    OpenAapIoHostStreamStageHandshake = 8,
    OpenAapIoHostStreamStageNotifications = 9,
    OpenAapIoHostStreamStageRead = 10,
    OpenAapIoHostStreamStageOutput = 11,
    OpenAapIoHostStreamStageDisconnect = 12,
    OpenAapIoHostStreamStageInternal = 13,
} OPENAAP_IOHOST_STREAM_ERROR_STAGE;

#define OPENAAP_IOHOST_DEVICE_PRESENT (1u << 0)
#define OPENAAP_IOHOST_CAPS_VALID (1u << 1)
#define OPENAAP_IOHOST_STATE_VALID (1u << 2)
#define OPENAAP_IOHOST_CONTAINER_ID_VALID (1u << 3)
#define OPENAAP_IOHOST_VALID_FLAG_MASK 0x0000000fu

#pragma pack(push, 8)

// Existing one-shot ABI. Its magic, version, shape and 128-byte size are immutable.
typedef struct _OPENAAP_IOHOST_RESPONSE_V1 {
    uint32_t Magic;
    uint32_t Size;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint32_t Result;
    uint32_t Flags;
    uint32_t Win32Error;
    uint16_t DriverAbiMajor;
    uint16_t DriverAbiMinor;
    uint32_t TransportState;
    uint64_t ConnectionGeneration;
    uint32_t InMtu;
    uint32_t OutMtu;
    int32_t LastNtStatus;
    uint32_t ReceiveBacklogBytes;
    uint32_t MaxSduBytes;
    uint32_t MaxPendingReads;
    uint32_t MaxPendingWrites;
    uint32_t MaxReceiveBacklogBytes;
    uint64_t ReceivedSduCount;
    uint64_t SentSduCount;
    uint64_t DroppedSduCount;
    uint8_t DeviceContainerId[16];
    uint32_t DriverFeatureFlags;
    uint32_t Reserved[3];
} OPENAAP_IOHOST_RESPONSE_V1;

typedef struct _OPENAAP_IOHOST_STREAM_HEADER_V1 {
    uint32_t Magic;
    uint16_t HeaderSize;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint16_t Type;
    uint32_t Flags;
    uint32_t TotalSize;
    uint32_t PayloadSize;
    uint64_t Sequence;
    uint64_t ConnectionGeneration;
    uint8_t LaunchNonce[16];
    uint32_t Reserved[2];
} OPENAAP_IOHOST_STREAM_HEADER_V1;

typedef struct _OPENAAP_IOHOST_STREAM_HELLO_V1 {
    OPENAAP_IOHOST_STREAM_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint16_t DriverAbiMajor;
    uint16_t DriverAbiMinor;
    uint32_t MaxSduBytes;
    uint32_t MaxPendingReads;
    uint32_t MaxPendingWrites;
    uint32_t MaxReceiveBacklogBytes;
    uint32_t DriverFeatureFlags;
    uint32_t TransportState;
    uint32_t InMtu;
    uint32_t OutMtu;
    int32_t LastNtStatus;
    uint32_t Reserved[2];
} OPENAAP_IOHOST_STREAM_HELLO_V1;

// Minor-1 overlay of HELLO_V1. It preserves the exact 128-byte frame shape and assigns only the
// first formerly-reserved word; minor-0 senders and receivers continue to require both words zero.
typedef struct _OPENAAP_IOHOST_STREAM_HELLO_V2 {
    OPENAAP_IOHOST_STREAM_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint16_t DriverAbiMajor;
    uint16_t DriverAbiMinor;
    uint32_t MaxSduBytes;
    uint32_t MaxPendingReads;
    uint32_t MaxPendingWrites;
    uint32_t MaxReceiveBacklogBytes;
    uint32_t DriverFeatureFlags;
    uint32_t TransportState;
    uint32_t InMtu;
    uint32_t OutMtu;
    int32_t LastNtStatus;
    uint32_t IoHostFeatureFlags;
    uint32_t Reserved;
} OPENAAP_IOHOST_STREAM_HELLO_V2;

typedef struct _OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1 {
    OPENAAP_IOHOST_STREAM_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint32_t TransportState;
    uint32_t InMtu;
    uint32_t OutMtu;
    int32_t LastNtStatus;
    uint32_t ReceiveBacklogBytes;
    uint32_t Reserved[7];
} OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1;

typedef struct _OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1 {
    OPENAAP_IOHOST_STREAM_HEADER_V1 Header;
    uint32_t Result;
    uint32_t Win32Error;
    int32_t LastNtStatus;
    uint32_t Stage;
    uint32_t Reserved[4];
} OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1;

// Fixed child -> service acknowledgement. It is valid only after minor-1 Hello negotiated the
// duplex-control feature. The normal stream header supplies launch nonce, stream sequence and
// connection generation; the payload binds the acknowledgement to one semantic command.
typedef struct _OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1 {
    OPENAAP_IOHOST_STREAM_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint64_t ControlSequence;
    uint64_t RequestId;
    uint32_t Result;
    uint32_t Win32Error;
    int32_t LastNtStatus;
    uint32_t Reserved;
} OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1;

// Fixed service -> IoHost header. Every identity/correlation field is authenticated by exact
// comparison against per-launch state before a typed control is considered.
typedef struct _OPENAAP_IOHOST_CONTROL_HEADER_V1 {
    uint32_t Magic;
    uint16_t HeaderSize;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint16_t Type;
    uint32_t Flags;
    uint32_t TotalSize;
    uint32_t PayloadSize;
    uint64_t Sequence;
    uint64_t RequestId;
    uint64_t ExpectedConnectionGeneration;
    uint8_t LaunchNonce[16];
} OPENAAP_IOHOST_CONTROL_HEADER_V1;

// Closed typed payload: ContainerId + ControlKind + value. No byte array or caller-supplied SDU
// exists in this contract; IoHost must map supported semantic values to its own fixed commands.
typedef struct _OPENAAP_IOHOST_CONTROL_COMMAND_V1 {
    OPENAAP_IOHOST_CONTROL_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint32_t ControlKind;
    uint32_t Value;
    uint32_t Reserved[2];
} OPENAAP_IOHOST_CONTROL_COMMAND_V1;

#pragma pack(pop)

#if defined(__cplusplus)
static_assert(sizeof(OPENAAP_IOHOST_RESPONSE_V1) == 128, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Magic) == 0, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Size) == 4, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, AbiMajor) == 8, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, AbiMinor) == 10, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Result) == 12, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Flags) == 16, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Win32Error) == 20, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, DriverAbiMajor) == 24, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, DriverAbiMinor) == 26, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, TransportState) == 28, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, ConnectionGeneration) == 32, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, InMtu) == 40, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, OutMtu) == 44, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, LastNtStatus) == 48, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, ReceiveBacklogBytes) == 52, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, MaxSduBytes) == 56, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, MaxPendingReads) == 60, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, MaxPendingWrites) == 64, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, MaxReceiveBacklogBytes) == 68, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, ReceivedSduCount) == 72, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, SentSduCount) == 80, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, DroppedSduCount) == 88, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, DeviceContainerId) == 96, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, DriverFeatureFlags) == 112, "IoHost response ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_RESPONSE_V1, Reserved) == 116, "IoHost response ABI changed");

static_assert(sizeof(OPENAAP_IOHOST_STREAM_HEADER_V1) == 64, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, Flags) == 12, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, TotalSize) == 16, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, PayloadSize) == 20, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, Sequence) == 24, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, ConnectionGeneration) == 32, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, LaunchNonce) == 40, "IoHost stream header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HEADER_V1, Reserved) == 56, "IoHost stream header ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_STREAM_HELLO_V1) == 128, "IoHost stream hello ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_STREAM_HELLO_V2) == 128, "IoHost stream hello V2 ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_HELLO_V2, IoHostFeatureFlags) == 120,
    "IoHost stream hello V2 ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1) == 128, "IoHost stream state ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1) == 96, "IoHost stream error ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1) == 112,
    "IoHost stream control completion ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1, ControlSequence) == 80,
    "IoHost stream control completion ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1, RequestId) == 88,
    "IoHost stream control completion ABI changed");

static_assert(sizeof(OPENAAP_IOHOST_CONTROL_HEADER_V1) == 64,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, Flags) == 12,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, TotalSize) == 16,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, PayloadSize) == 20,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, Sequence) == 24,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, RequestId) == 32,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1,
                  ExpectedConnectionGeneration) == 40,
    "IoHost control header ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_HEADER_V1, LaunchNonce) == 48,
    "IoHost control header ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_CONTROL_COMMAND_V1) == 96,
    "IoHost typed control command ABI changed");
static_assert(sizeof(OPENAAP_IOHOST_CONTROL_COMMAND_V1) -
        sizeof(OPENAAP_IOHOST_CONTROL_HEADER_V1) ==
        OPENAAP_IOHOST_CONTROL_TYPED_PAYLOAD_BYTES,
    "IoHost typed control payload ABI changed");
static_assert(offsetof(OPENAAP_IOHOST_CONTROL_COMMAND_V1, ControlKind) == 80,
    "IoHost typed control command ABI changed");

#include <algorithm>
#include <cstring>

namespace OpenAap::IoHostStream {

template <size_t Count>
inline bool ReservedFieldsAreZero(const uint32_t (&values)[Count]) noexcept
{
    for (const uint32_t value : values) {
        if (value != 0) {
            return false;
        }
    }
    return true;
}

inline bool NonzeroBytes(const uint8_t *bytes, size_t count) noexcept
{
    bool nonzero = false;
    for (size_t index = 0; index < count; ++index) {
        nonzero = nonzero || bytes[index] != 0;
    }
    return nonzero;
}

inline bool HelloFeatureWordsValid(
    uint16_t streamAbiMinor, uint32_t featureFlags, uint32_t reserved) noexcept
{
    if (streamAbiMinor < OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR) {
        return featureFlags == 0 && reserved == 0;
    }
    return (featureFlags & ~OPENAAP_IOHOST_STREAM_VALID_FEATURES) == 0 && reserved == 0;
}

inline bool DuplexControlFeatureNegotiated(
    uint16_t streamAbiMinor, uint32_t featureFlags) noexcept
{
    return streamAbiMinor >= OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR &&
        streamAbiMinor <= OPENAAP_IOHOST_STREAM_ABI_MINOR_MAXIMUM &&
        (featureFlags & ~OPENAAP_IOHOST_STREAM_VALID_FEATURES) == 0 &&
        (featureFlags & OPENAAP_IOHOST_STREAM_FEATURE_DUPLEX_CONTROL_V1) != 0;
}

inline uint32_t HelloFeatureFlags(
    const OPENAAP_IOHOST_STREAM_HELLO_V1 &hello) noexcept
{
    return hello.Header.AbiMinor >= OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR
        ? hello.Reserved[0]
        : 0;
}

inline OPENAAP_IOHOST_STREAM_HEADER_V1 MakeHeaderForMinor(
    OPENAAP_IOHOST_STREAM_FRAME_TYPE type,
    uint32_t payloadSize,
    uint64_t sequence,
    uint64_t connectionGeneration,
    const uint8_t (&launchNonce)[16],
    uint16_t streamAbiMinor) noexcept
{
    OPENAAP_IOHOST_STREAM_HEADER_V1 header{};
    header.Magic = OPENAAP_IOHOST_STREAM_MAGIC;
    header.HeaderSize = sizeof(header);
    header.AbiMajor = OPENAAP_IOHOST_STREAM_ABI_MAJOR;
    header.AbiMinor = streamAbiMinor;
    header.Type = static_cast<uint16_t>(type);
    header.TotalSize = static_cast<uint32_t>(sizeof(header)) + payloadSize;
    header.PayloadSize = payloadSize;
    header.Sequence = sequence;
    header.ConnectionGeneration = connectionGeneration;
    std::memcpy(header.LaunchNonce, launchNonce, sizeof(header.LaunchNonce));
    return header;
}

inline OPENAAP_IOHOST_STREAM_HEADER_V1 MakeHeader(
    OPENAAP_IOHOST_STREAM_FRAME_TYPE type,
    uint32_t payloadSize,
    uint64_t sequence,
    uint64_t connectionGeneration,
    const uint8_t (&launchNonce)[16]) noexcept
{
    return MakeHeaderForMinor(type, payloadSize, sequence,
        connectionGeneration, launchNonce, OPENAAP_IOHOST_STREAM_ABI_MINOR);
}

inline bool ValidateHeader(
    const OPENAAP_IOHOST_STREAM_HEADER_V1 &header,
    size_t availableBytes,
    const uint8_t (&launchNonce)[16],
    uint64_t expectedSequence) noexcept
{
    if (header.Magic != OPENAAP_IOHOST_STREAM_MAGIC ||
        header.HeaderSize != sizeof(header) ||
        header.AbiMajor != OPENAAP_IOHOST_STREAM_ABI_MAJOR ||
        header.AbiMinor > OPENAAP_IOHOST_STREAM_ABI_MINOR_MAXIMUM ||
        header.Type < OpenAapIoHostStreamHello ||
        header.Type > OpenAapIoHostStreamControlCompletion ||
        (header.Type == OpenAapIoHostStreamControlCompletion &&
            header.AbiMinor < OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR) ||
        header.Flags != 0 ||
        header.PayloadSize > OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES ||
        header.TotalSize < sizeof(header) || header.TotalSize != availableBytes ||
        header.TotalSize != sizeof(header) + header.PayloadSize ||
        header.Sequence != expectedSequence || expectedSequence == 0 ||
        std::memcmp(header.LaunchNonce, launchNonce, sizeof(header.LaunchNonce)) != 0 ||
        !ReservedFieldsAreZero(header.Reserved)) {
        return false;
    }
    return true;
}

inline bool SequenceFollows(uint64_t previous, uint64_t next) noexcept
{
    return previous != UINT64_MAX && next == previous + 1;
}

inline constexpr bool ValidateDriverStreamCaps(
    uint16_t abiMajor,
    uint16_t abiMinor,
    uint32_t maxSduBytes,
    uint32_t maxPendingReads,
    uint32_t maxPendingWrites,
    uint32_t maxReceiveBacklogBytes,
    uint32_t featureFlags) noexcept
{
    return abiMajor == OPENAAP_IOHOST_STREAM_DRIVER_ABI_MAJOR &&
        abiMinor >= OPENAAP_IOHOST_STREAM_DRIVER_ABI_MINOR_MINIMUM &&
        abiMinor <= OPENAAP_IOHOST_STREAM_DRIVER_ABI_MINOR_MAXIMUM &&
        maxSduBytes != 0 &&
        maxSduBytes <= OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES &&
        maxPendingReads == 1 && maxPendingWrites == 1 &&
        maxReceiveBacklogBytes >= maxSduBytes &&
        maxReceiveBacklogBytes <= OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES * 4u &&
        (featureFlags & OPENAAP_IOHOST_STREAM_REQUIRED_DRIVER_FEATURES) ==
            OPENAAP_IOHOST_STREAM_REQUIRED_DRIVER_FEATURES &&
        (featureFlags & ~OPENAAP_IOHOST_STREAM_VALID_DRIVER_FEATURES) == 0;
}

static_assert(
    ValidateDriverStreamCaps(1, 2, 4096, 1, 1, 4096, 0x3),
    "valid V2 stream capabilities rejected");
static_assert(
    !ValidateDriverStreamCaps(1, 2, 4096, 1, 1, 4096, 0x2),
    "generation-only capabilities must not imply base streaming");
static_assert(
    !ValidateDriverStreamCaps(1, 1, 4096, 1, 1, 4096, 0x3),
    "driver ABI minor 1 must not enable V2 streaming");
static_assert(
    !ValidateDriverStreamCaps(1, 3, 4096, 1, 1, 4096, 0x3),
    "unknown driver ABI minor must fail closed");
static_assert(
    !ValidateDriverStreamCaps(1, 2, 4096, 0, 1, 4096, 0x3) &&
        !ValidateDriverStreamCaps(1, 2, 4096, 1, 0, 4096, 0x3) &&
        !ValidateDriverStreamCaps(1, 2, 4096, 1, 1, 2048, 0x3),
    "invalid V2 stream resource limits must fail closed");
static_assert(
    !ValidateDriverStreamCaps(1, 2, 4096, 1, 1, 4096, 0x7),
    "unknown driver feature bits must fail closed");

inline bool ValidateFrame(
    const void *data,
    size_t availableBytes,
    const uint8_t (&launchNonce)[16],
    uint64_t expectedSequence,
    uint32_t negotiatedMaxSduBytes,
    uint32_t connectedInMtu,
    uint64_t minimumConnectionGeneration,
    uint64_t currentConnectionGeneration,
    uint32_t negotiatedIoHostFeatureFlags = 0) noexcept
{
    if (data == nullptr || availableBytes < sizeof(OPENAAP_IOHOST_STREAM_HEADER_V1) ||
        availableBytes > sizeof(OPENAAP_IOHOST_STREAM_HEADER_V1) +
                OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES ||
        (negotiatedIoHostFeatureFlags & ~OPENAAP_IOHOST_STREAM_VALID_FEATURES) != 0) {
        return false;
    }

    OPENAAP_IOHOST_STREAM_HEADER_V1 header{};
    std::memcpy(&header, data, sizeof(header));
    if (!ValidateHeader(header, availableBytes, launchNonce, expectedSequence)) {
        return false;
    }

    switch (header.Type) {
    case OpenAapIoHostStreamHello: {
        if (availableBytes != sizeof(OPENAAP_IOHOST_STREAM_HELLO_V1) ||
            header.PayloadSize != sizeof(OPENAAP_IOHOST_STREAM_HELLO_V1) - sizeof(header)) {
            return false;
        }
        OPENAAP_IOHOST_STREAM_HELLO_V1 frame{};
        std::memcpy(&frame, data, sizeof(frame));
        const bool connectedShape = frame.TransportState != 3 ||
            (frame.Header.ConnectionGeneration != 0 &&
                frame.InMtu != 0 && frame.OutMtu != 0);
        return NonzeroBytes(frame.DeviceContainerId, sizeof(frame.DeviceContainerId)) &&
            ValidateDriverStreamCaps(
                frame.DriverAbiMajor, frame.DriverAbiMinor, frame.MaxSduBytes,
                frame.MaxPendingReads, frame.MaxPendingWrites,
                frame.MaxReceiveBacklogBytes, frame.DriverFeatureFlags) &&
            frame.TransportState <= 4 && frame.InMtu <= frame.MaxSduBytes &&
            frame.OutMtu <= frame.MaxSduBytes && connectedShape &&
            HelloFeatureWordsValid(
                frame.Header.AbiMinor, frame.Reserved[0], frame.Reserved[1]);
    }
    case OpenAapIoHostStreamTransportState: {
        if (availableBytes != sizeof(OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1) ||
            header.PayloadSize !=
                sizeof(OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1) - sizeof(header)) {
            return false;
        }
        OPENAAP_IOHOST_STREAM_TRANSPORT_STATE_V1 frame{};
        std::memcpy(&frame, data, sizeof(frame));
        const bool connectedShape = frame.TransportState != 3 ||
            (header.ConnectionGeneration != 0 && frame.InMtu != 0 && frame.OutMtu != 0);
        return header.ConnectionGeneration >= minimumConnectionGeneration &&
            negotiatedMaxSduBytes != 0 &&
            negotiatedMaxSduBytes <= OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES &&
            NonzeroBytes(frame.DeviceContainerId, sizeof(frame.DeviceContainerId)) &&
            frame.TransportState <= 4 && frame.InMtu <= negotiatedMaxSduBytes &&
            frame.OutMtu <= negotiatedMaxSduBytes &&
            frame.ReceiveBacklogBytes <= negotiatedMaxSduBytes * 4u &&
            connectedShape && ReservedFieldsAreZero(frame.Reserved);
    }
    case OpenAapIoHostStreamSdu: {
        const uint32_t allowed = (std::min)(
            OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES,
            (std::min)(negotiatedMaxSduBytes, connectedInMtu));
        return currentConnectionGeneration != 0 &&
            header.ConnectionGeneration == currentConnectionGeneration &&
            header.PayloadSize != 0 && header.PayloadSize <= allowed;
    }
    case OpenAapIoHostStreamHeartbeat:
        return availableBytes == sizeof(header) && header.PayloadSize == 0 &&
            currentConnectionGeneration != 0 &&
            header.ConnectionGeneration == currentConnectionGeneration;
    case OpenAapIoHostStreamTerminalError: {
        if (availableBytes != sizeof(OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1) ||
            header.PayloadSize !=
                sizeof(OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1) - sizeof(header)) {
            return false;
        }
        OPENAAP_IOHOST_STREAM_TERMINAL_ERROR_V1 frame{};
        std::memcpy(&frame, data, sizeof(frame));
        return header.ConnectionGeneration >= minimumConnectionGeneration &&
            frame.Result > OpenAapIoHostSuccess &&
            frame.Result <= OpenAapIoHostInternalError &&
            (frame.Win32Error != 0 || frame.LastNtStatus != 0) &&
            frame.Stage >= OpenAapIoHostStreamStageEnumerate &&
            frame.Stage <= OpenAapIoHostStreamStageInternal &&
            ReservedFieldsAreZero(frame.Reserved);
    }
    case OpenAapIoHostStreamControlCompletion: {
        if (header.AbiMinor < OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR ||
            (negotiatedIoHostFeatureFlags &
                OPENAAP_IOHOST_STREAM_FEATURE_DUPLEX_CONTROL_V1) == 0 ||
            availableBytes != sizeof(OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1) ||
            header.PayloadSize !=
                sizeof(OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1) - sizeof(header) ||
            currentConnectionGeneration == 0 ||
            header.ConnectionGeneration != currentConnectionGeneration) {
            return false;
        }
        OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1 frame{};
        std::memcpy(&frame, data, sizeof(frame));
        const bool resultShape =
            frame.Result == OpenAapIoHostControlCompletionSuccess
            ? frame.Win32Error == 0 && frame.LastNtStatus == 0
            : frame.Result <= OpenAapIoHostControlCompletionIoFailed &&
                (frame.Win32Error != 0 || frame.LastNtStatus != 0);
        return NonzeroBytes(frame.DeviceContainerId, sizeof(frame.DeviceContainerId)) &&
            frame.ControlSequence != 0 && frame.RequestId != 0 &&
            resultShape && frame.Reserved == 0;
    }
    default:
        return false;
    }
}

inline OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1 MakeControlCompletion(
    uint64_t streamSequence,
    uint64_t controlSequence,
    uint64_t requestId,
    uint64_t connectionGeneration,
    const uint8_t (&launchNonce)[16],
    const uint8_t (&deviceContainerId)[16],
    OPENAAP_IOHOST_CONTROL_COMPLETION_RESULT result,
    uint32_t win32Error,
    int32_t lastNtStatus) noexcept
{
    OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1 frame{};
    frame.Header = MakeHeaderForMinor(OpenAapIoHostStreamControlCompletion,
        sizeof(frame) - sizeof(frame.Header), streamSequence,
        connectionGeneration, launchNonce,
        OPENAAP_IOHOST_STREAM_DUPLEX_CONTROL_ABI_MINOR);
    std::memcpy(frame.DeviceContainerId, deviceContainerId,
        sizeof(frame.DeviceContainerId));
    frame.ControlSequence = controlSequence;
    frame.RequestId = requestId;
    frame.Result = static_cast<uint32_t>(result);
    frame.Win32Error = win32Error;
    frame.LastNtStatus = lastNtStatus;
    return frame;
}

inline bool ValidateControlCompletion(
    const void *data,
    size_t availableBytes,
    const uint8_t (&launchNonce)[16],
    const uint8_t (&deviceContainerId)[16],
    uint64_t expectedStreamSequence,
    uint64_t expectedControlSequence,
    uint64_t expectedRequestId,
    uint64_t expectedConnectionGeneration,
    uint32_t negotiatedIoHostFeatureFlags) noexcept
{
    if (expectedControlSequence == 0 || expectedRequestId == 0 ||
        expectedConnectionGeneration == 0 ||
        !NonzeroBytes(launchNonce, sizeof(launchNonce)) ||
        !NonzeroBytes(deviceContainerId, sizeof(deviceContainerId)) ||
        !ValidateFrame(data, availableBytes, launchNonce, expectedStreamSequence,
            0, 0, expectedConnectionGeneration, expectedConnectionGeneration,
            negotiatedIoHostFeatureFlags)) {
        return false;
    }
    OPENAAP_IOHOST_STREAM_CONTROL_COMPLETION_V1 frame{};
    std::memcpy(&frame, data, sizeof(frame));
    return frame.Header.Type == OpenAapIoHostStreamControlCompletion &&
        frame.ControlSequence == expectedControlSequence &&
        frame.RequestId == expectedRequestId &&
        std::memcmp(frame.DeviceContainerId, deviceContainerId,
            sizeof(frame.DeviceContainerId)) == 0;
}

} // namespace OpenAap::IoHostStream

namespace OpenAap::IoHostControl {

enum class DuplexPumpReadyAction : uint8_t {
    Wait,
    Stop,
    Control,
    Driver,
};

inline constexpr DuplexPumpReadyAction SelectDuplexPumpReadyAction(
    bool stopReady, bool controlReady, bool driverReady) noexcept
{
    return stopReady
        ? DuplexPumpReadyAction::Stop
        : controlReady
        ? DuplexPumpReadyAction::Control
        : driverReady ? DuplexPumpReadyAction::Driver
                      : DuplexPumpReadyAction::Wait;
}

inline constexpr bool TypedValueValid(uint32_t controlKind, uint32_t value) noexcept
{
    switch (controlKind) {
    case OpenAapIoHostControlSetNoiseControlMode:
        return value >= OpenAapIoHostNoiseControlOff &&
            value <= OpenAapIoHostNoiseControlAdaptive;
    case OpenAapIoHostControlSetConversationAwareness:
        return value == OpenAapIoHostControlDisabled ||
            value == OpenAapIoHostControlEnabled;
    default:
        return false;
    }
}

inline constexpr uint32_t GeneratedSduBytes(uint32_t controlKind) noexcept
{
    switch (controlKind) {
    case OpenAapIoHostControlSetNoiseControlMode:
        return OPENAAP_IOHOST_CONTROL_NOISE_MODE_AACP_SDU_BYTES;
    case OpenAapIoHostControlSetConversationAwareness:
        return OPENAAP_IOHOST_CONTROL_CONVERSATION_AWARENESS_AACP_SDU_BYTES;
    default:
        return 0;
    }
}

// Public AACP kind 0x28 uses 0x01 for on and 0x02 for off. Keeping this translation
// explicit prevents the private Boolean value from being copied into a device command verbatim.
inline constexpr uint8_t ConversationAwarenessAacpValue(uint32_t value) noexcept
{
    return value == OpenAapIoHostControlEnabled
        ? 0x01u
        : value == OpenAapIoHostControlDisabled ? 0x02u : 0u;
}

inline bool ControlSequenceFollows(uint64_t previous, uint64_t next) noexcept
{
    return previous != UINT64_MAX && next == previous + 1;
}

inline OPENAAP_IOHOST_CONTROL_HEADER_V1 MakeHeader(
    uint64_t sequence,
    uint64_t requestId,
    uint64_t expectedConnectionGeneration,
    const uint8_t (&launchNonce)[16]) noexcept
{
    OPENAAP_IOHOST_CONTROL_HEADER_V1 header{};
    header.Magic = OPENAAP_IOHOST_CONTROL_MAGIC;
    header.HeaderSize = sizeof(header);
    header.AbiMajor = OPENAAP_IOHOST_CONTROL_ABI_MAJOR;
    header.AbiMinor = OPENAAP_IOHOST_CONTROL_ABI_MINOR;
    header.Type = OpenAapIoHostControlCommand;
    header.TotalSize = sizeof(OPENAAP_IOHOST_CONTROL_COMMAND_V1);
    header.PayloadSize = OPENAAP_IOHOST_CONTROL_TYPED_PAYLOAD_BYTES;
    header.Sequence = sequence;
    header.RequestId = requestId;
    header.ExpectedConnectionGeneration = expectedConnectionGeneration;
    std::memcpy(header.LaunchNonce, launchNonce, sizeof(header.LaunchNonce));
    return header;
}

inline OPENAAP_IOHOST_CONTROL_COMMAND_V1 MakeCommand(
    uint64_t sequence,
    uint64_t requestId,
    uint64_t expectedConnectionGeneration,
    const uint8_t (&launchNonce)[16],
    const uint8_t (&deviceContainerId)[16],
    OPENAAP_IOHOST_CONTROL_KIND controlKind,
    uint32_t value) noexcept
{
    OPENAAP_IOHOST_CONTROL_COMMAND_V1 command{};
    command.Header = MakeHeader(
        sequence, requestId, expectedConnectionGeneration, launchNonce);
    std::memcpy(command.DeviceContainerId, deviceContainerId,
        sizeof(command.DeviceContainerId));
    command.ControlKind = static_cast<uint32_t>(controlKind);
    command.Value = value;
    return command;
}

inline bool ValidateHeader(
    const OPENAAP_IOHOST_CONTROL_HEADER_V1 &header,
    size_t availableBytes,
    const uint8_t (&launchNonce)[16],
    uint64_t expectedSequence,
    uint64_t expectedConnectionGeneration) noexcept
{
    return header.Magic == OPENAAP_IOHOST_CONTROL_MAGIC &&
        header.HeaderSize == sizeof(header) &&
        header.AbiMajor == OPENAAP_IOHOST_CONTROL_ABI_MAJOR &&
        header.AbiMinor == OPENAAP_IOHOST_CONTROL_ABI_MINOR &&
        header.Type == OpenAapIoHostControlCommand && header.Flags == 0 &&
        header.TotalSize == sizeof(OPENAAP_IOHOST_CONTROL_COMMAND_V1) &&
        header.TotalSize == availableBytes &&
        header.PayloadSize == OPENAAP_IOHOST_CONTROL_TYPED_PAYLOAD_BYTES &&
        header.TotalSize == sizeof(header) + header.PayloadSize &&
        expectedSequence != 0 && header.Sequence == expectedSequence &&
        header.RequestId != 0 &&
        expectedConnectionGeneration != 0 &&
        header.ExpectedConnectionGeneration == expectedConnectionGeneration &&
        IoHostStream::NonzeroBytes(launchNonce, sizeof(launchNonce)) &&
        std::memcmp(header.LaunchNonce, launchNonce,
            sizeof(header.LaunchNonce)) == 0;
}

inline bool ValidateCommand(
    const void *data,
    size_t availableBytes,
    const uint8_t (&launchNonce)[16],
    const uint8_t (&deviceContainerId)[16],
    uint64_t expectedSequence,
    uint64_t expectedConnectionGeneration,
    uint16_t negotiatedStreamAbiMinor,
    uint32_t negotiatedIoHostFeatureFlags,
    uint32_t negotiatedMaxSduBytes,
    uint32_t connectedOutMtu) noexcept
{
    if (data == nullptr || availableBytes != sizeof(OPENAAP_IOHOST_CONTROL_COMMAND_V1) ||
        !IoHostStream::NonzeroBytes(deviceContainerId, sizeof(deviceContainerId)) ||
        !IoHostStream::DuplexControlFeatureNegotiated(
            negotiatedStreamAbiMinor, negotiatedIoHostFeatureFlags) ||
        negotiatedMaxSduBytes == 0 ||
        negotiatedMaxSduBytes > OPENAAP_IOHOST_STREAM_MAX_SDU_BYTES ||
        connectedOutMtu == 0 || connectedOutMtu > negotiatedMaxSduBytes) {
        return false;
    }

    OPENAAP_IOHOST_CONTROL_COMMAND_V1 command{};
    std::memcpy(&command, data, sizeof(command));
    const uint32_t generatedSduBytes = GeneratedSduBytes(command.ControlKind);
    return ValidateHeader(command.Header, availableBytes, launchNonce,
               expectedSequence, expectedConnectionGeneration) &&
        std::memcmp(command.DeviceContainerId, deviceContainerId,
            sizeof(command.DeviceContainerId)) == 0 &&
        generatedSduBytes != 0 && generatedSduBytes <= negotiatedMaxSduBytes &&
        generatedSduBytes <= connectedOutMtu &&
        TypedValueValid(command.ControlKind, command.Value) &&
        IoHostStream::ReservedFieldsAreZero(command.Reserved);
}

static_assert(TypedValueValid(
    OpenAapIoHostControlSetNoiseControlMode, OpenAapIoHostNoiseControlAdaptive));
static_assert(!TypedValueValid(
    OpenAapIoHostControlSetNoiseControlMode, OpenAapIoHostNoiseControlAdaptive + 1u));
static_assert(!TypedValueValid(
    OpenAapIoHostControlSetNoiseControlMode, OpenAapIoHostNoiseControlOff - 1u));
static_assert(GeneratedSduBytes(OpenAapIoHostControlSetNoiseControlMode) == 11u);
static_assert(TypedValueValid(
    OpenAapIoHostControlSetConversationAwareness, OpenAapIoHostControlEnabled));
static_assert(!TypedValueValid(
    OpenAapIoHostControlSetConversationAwareness, 2u));
static_assert(GeneratedSduBytes(OpenAapIoHostControlSetConversationAwareness) == 11u);
static_assert(ConversationAwarenessAacpValue(OpenAapIoHostControlEnabled) == 0x01u);
static_assert(ConversationAwarenessAacpValue(OpenAapIoHostControlDisabled) == 0x02u);
static_assert(SelectDuplexPumpReadyAction(true, true, true) ==
    DuplexPumpReadyAction::Stop);
static_assert(SelectDuplexPumpReadyAction(false, true, true) ==
    DuplexPumpReadyAction::Control);

} // namespace OpenAap::IoHostControl
#endif
