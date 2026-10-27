#pragma once

#include <stddef.h>
#include <stdint.h>

#define OPENAAP_SERVICE_PIPE_NAME L"\\\\.\\pipe\\OpenAapService.v1"
#define OPENAAP_SERVICE_MAGIC 0x5049414fu
#define OPENAAP_SERVICE_ABI_MAJOR 1u
#define OPENAAP_SERVICE_ABI_MINOR 5u
#define OPENAAP_SERVICE_ABI_MIN_COMPATIBLE_MINOR 1u
#define OPENAAP_SERVICE_MAX_MESSAGE_BYTES 512u

typedef enum _OPENAAP_SERVICE_OPCODE {
    OpenAapServiceGetInfo = 1,
    OpenAapServiceGetStatus = 2,
    OpenAapServiceGetStatusForContainer = 3,
    OpenAapServiceAcquireControlLease = 4,
    OpenAapServiceSubmitTypedControl = 5,
    OpenAapServiceGetControlResult = 6,
} OPENAAP_SERVICE_OPCODE;

#define OPENAAP_SERVICE_RESPONSE_BIT 0x8000u
#define OPENAAP_SERVICE_CAP_GET_STATUS (1u << 0)
#define OPENAAP_SERVICE_CAP_GET_STATUS_FOR_CONTAINER (1u << 1)
#define OPENAAP_SERVICE_CAP_ACQUIRE_CONTROL_LEASE (1u << 2)
#define OPENAAP_SERVICE_CAP_SUBMIT_TYPED_CONTROL (1u << 3)
#define OPENAAP_SERVICE_CAP_GET_CONTROL_RESULT (1u << 4)
#define OPENAAP_SERVICE_CAP_NOISE_CONTROL (1u << 5)
#define OPENAAP_SERVICE_CAP_CONVERSATIONAL_AWARENESS (1u << 6)

#define OPENAAP_CONTROL_FAMILY_NOISE_CONTROL (1u << 0)
#define OPENAAP_CONTROL_FAMILY_CONVERSATIONAL_AWARENESS (1u << 1)
#define OPENAAP_CONTROL_VALID_FAMILY_MASK                                                   \
    (OPENAAP_CONTROL_FAMILY_NOISE_CONTROL |                                                \
        OPENAAP_CONTROL_FAMILY_CONVERSATIONAL_AWARENESS)

#define OPENAAP_CONTROL_GATE_RUNTIME_ENABLED (1u << 0)
#define OPENAAP_CONTROL_GATE_MODEL_KNOWN (1u << 1)
#define OPENAAP_CONTROL_GATE_FIRMWARE_KNOWN (1u << 2)
#define OPENAAP_CONTROL_GATE_HARDWARE_VALIDATED (1u << 3)
#define OPENAAP_CONTROL_GATE_TRANSPORT_READY (1u << 4)
#define OPENAAP_CONTROL_REQUIRED_GATE_MASK                                                  \
    (OPENAAP_CONTROL_GATE_RUNTIME_ENABLED | OPENAAP_CONTROL_GATE_MODEL_KNOWN |             \
        OPENAAP_CONTROL_GATE_FIRMWARE_KNOWN | OPENAAP_CONTROL_GATE_HARDWARE_VALIDATED |   \
        OPENAAP_CONTROL_GATE_TRANSPORT_READY)

typedef enum _OPENAAP_CONTROL_KIND {
    OpenAapControlSetNoiseControlMode = 1,
    OpenAapControlSetConversationalAwarenessEnabled = 2,
} OPENAAP_CONTROL_KIND;

typedef enum _OPENAAP_CONTROL_NOISE_MODE {
    OpenAapControlNoiseOff = 1,
    OpenAapControlNoiseCancellation = 2,
    OpenAapControlNoiseTransparency = 3,
    OpenAapControlNoiseAdaptive = 4,
} OPENAAP_CONTROL_NOISE_MODE;

typedef enum _OPENAAP_CONTROL_RESULT_STATUS {
    OpenAapControlResultQueued = 1,
    OpenAapControlResultSuperseded = 2,
    OpenAapControlResultSubmittedUnconfirmed = 3,
    OpenAapControlResultConfirmed = 4,
    OpenAapControlResultOutcomeUnknown = 5,
    OpenAapControlResultRejected = 6,
    OpenAapControlResultCancelledBeforeDispatch = 7,
    OpenAapControlResultNoOpAlreadyDesired = 8,
} OPENAAP_CONTROL_RESULT_STATUS;

#define OPENAAP_CONTROL_REQUEST_REQUIRE_CONFIRMATION (1u << 0)
#define OPENAAP_CONTROL_VALID_REQUEST_FLAGS OPENAAP_CONTROL_REQUEST_REQUIRE_CONFIRMATION

#define OPENAAP_CONTROL_RESULT_FINAL (1u << 0)
#define OPENAAP_CONTROL_RESULT_DRIVER_SUBMITTED (1u << 1)
#define OPENAAP_CONTROL_RESULT_DEVICE_CONFIRMED (1u << 2)
#define OPENAAP_CONTROL_RESULT_DUPLICATE (1u << 3)
#define OPENAAP_CONTROL_RESULT_MAY_HAVE_APPLIED (1u << 4)
#define OPENAAP_CONTROL_VALID_RESULT_FLAGS                                                  \
    (OPENAAP_CONTROL_RESULT_FINAL | OPENAAP_CONTROL_RESULT_DRIVER_SUBMITTED |              \
        OPENAAP_CONTROL_RESULT_DEVICE_CONFIRMED | OPENAAP_CONTROL_RESULT_DUPLICATE |       \
        OPENAAP_CONTROL_RESULT_MAY_HAVE_APPLIED)

typedef enum _OPENAAP_PUBLIC_TRANSPORT_STATE {
    OpenAapPublicTransportUnavailable = 0,
    OpenAapPublicTransportDisconnected = 1,
    OpenAapPublicTransportConnecting = 2,
    OpenAapPublicTransportConnected = 3,
    OpenAapPublicTransportStopping = 4,
} OPENAAP_PUBLIC_TRANSPORT_STATE;

typedef enum _OPENAAP_PUBLIC_VALID_FIELD {
    // OpenAapValidBattery* means the component is currently available. The independent
    // OpenAapHasLastKnownBattery* bit means the value/timestamp pair has been observed at least
    // once and may be displayed explicitly as cached when the current-valid bit is clear.
    OpenAapValidTransport = 1u << 0,
    OpenAapValidBatteryComponent02 = 1u << 1,
    OpenAapValidBatteryComponent04 = 1u << 2,
    OpenAapValidBatteryCase = 1u << 3,
    OpenAapValidEarPrimary = 1u << 4,
    OpenAapValidEarSecondary = 1u << 5,
    OpenAapValidNoiseControl = 1u << 6,
    OpenAapHasLastKnownBatteryComponent02 = 1u << 7,
    OpenAapHasLastKnownBatteryComponent04 = 1u << 8,
    OpenAapHasLastKnownBatteryCase = 1u << 9,
    OpenAapValidDeviceContainerId = 1u << 10,
} OPENAAP_PUBLIC_VALID_FIELD;

#define OPENAAP_PUBLIC_VALID_FIELD_MASK 0x000007ffu
#define OPENAAP_PUBLIC_LIVE_DEVICE_FIELD_MASK 0x0000007eu

#pragma pack(push, 8)

typedef struct _OPENAAP_SERVICE_MESSAGE_HEADER_V1 {
    uint32_t Magic;
    uint16_t HeaderSize;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint16_t MessageType;
    uint32_t Flags;
    uint64_t RequestId;
    uint32_t PayloadSize;
    uint32_t Reserved;
} OPENAAP_SERVICE_MESSAGE_HEADER_V1;

typedef struct _OPENAAP_SERVICE_INFO_V1 {
    uint32_t Size;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint32_t CapabilityFlags;
    uint32_t MaxMessageBytes;
    uint32_t RecommendedPollMilliseconds;
    uint32_t ServiceBuild;
    uint32_t Reserved[2];
} OPENAAP_SERVICE_INFO_V1;

typedef struct _OPENAAP_PUBLIC_STATE_V1 {
    uint32_t Size;
    uint16_t AbiMajor;
    uint16_t AbiMinor;
    uint64_t Generation;
    uint64_t ObservedAtUnixMilliseconds;
    uint64_t BatteryComponent02ObservedAtUnixMilliseconds;
    uint64_t BatteryComponent04ObservedAtUnixMilliseconds;
    uint64_t BatteryCaseObservedAtUnixMilliseconds;
    uint32_t ValidFields;
    uint32_t TransportState;
    uint8_t BatteryComponent02;
    uint8_t BatteryComponent04;
    uint8_t BatteryCase;
    uint8_t BatteryStatusComponent02;
    uint8_t BatteryStatusComponent04;
    uint8_t BatteryStatusCase;
    uint8_t EarPrimary;
    uint8_t EarSecondary;
    uint8_t NoiseControlMode;
    uint8_t Reserved8[7];
    int32_t LastTransportNtStatus;
    uint8_t DeviceContainerId[16];
    uint32_t Reserved32[1];
    // ABI minor 5. Random, nonzero identity of one service-side state provider lifetime.
    // Servers must project this as zero for requests from minor 1-4 clients.
    uint64_t ProviderEpoch;
} OPENAAP_PUBLIC_STATE_V1;

typedef struct _OPENAAP_SERVICE_GET_INFO_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
} OPENAAP_SERVICE_GET_INFO_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_GET_INFO_RESPONSE_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    OPENAAP_SERVICE_INFO_V1 Info;
} OPENAAP_SERVICE_GET_INFO_RESPONSE_V1;

typedef struct _OPENAAP_SERVICE_GET_STATUS_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
} OPENAAP_SERVICE_GET_STATUS_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_GET_STATUS_FOR_CONTAINER_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
} OPENAAP_SERVICE_GET_STATUS_FOR_CONTAINER_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_GET_STATUS_RESPONSE_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint32_t Win32Result;
    uint32_t Reserved;
    OPENAAP_PUBLIC_STATE_V1 State;
} OPENAAP_SERVICE_GET_STATUS_RESPONSE_V1;

typedef struct _OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint32_t RequestedControlFamilyMask;
    uint32_t Flags;
    uint32_t Reserved[2];
} OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_RESPONSE_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint32_t Win32Result;
    uint32_t Reserved0;
    uint8_t DeviceContainerId[16];
    uint8_t ControlLeaseToken[16];
    uint64_t LeaseRevision;
    uint32_t ExpiresInMilliseconds;
    uint32_t ProtocolCapabilityMask;
    uint32_t EffectiveControlFamilyMask;
    uint32_t CapabilityGateFlags;
    uint64_t TargetSessionGeneration;
    uint64_t PublicStateGeneration;
    uint64_t CapabilityRevision;
    uint32_t Reserved[2];
} OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_RESPONSE_V1;

typedef struct _OPENAAP_SERVICE_SUBMIT_TYPED_CONTROL_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint8_t ControlLeaseToken[16];
    uint64_t LeaseRevision;
    uint64_t CommandSequence;
    uint64_t ExpectedTargetSessionGeneration;
    uint64_t ExpectedPublicStateGeneration;
    uint32_t ControlKind;
    uint32_t Value;
    uint32_t Flags;
    uint32_t Reserved[5];
} OPENAAP_SERVICE_SUBMIT_TYPED_CONTROL_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_GET_CONTROL_RESULT_REQUEST_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint8_t DeviceContainerId[16];
    uint8_t ControlLeaseToken[16];
    uint64_t LeaseRevision;
    uint64_t CommandSequence;
    uint32_t Reserved[4];
} OPENAAP_SERVICE_GET_CONTROL_RESULT_REQUEST_V1;

typedef struct _OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1 {
    OPENAAP_SERVICE_MESSAGE_HEADER_V1 Header;
    uint32_t Win32Result;
    uint32_t Status;
    uint8_t DeviceContainerId[16];
    uint64_t LeaseRevision;
    uint64_t CommandSequence;
    uint64_t TargetSessionGeneration;
    uint64_t PublicStateGeneration;
    uint32_t ResultFlags;
    // Typed result value. For conversational awareness this is 0/1. It deliberately does not
    // alter OPENAAP_PUBLIC_STATE_V1: ABI minor 1/2 clients require all existing reserved bytes and
    // unknown ValidFields bits to remain zero. A future public-state version or down-level
    // projection is required before adding conversational-awareness state there.
    uint32_t ObservedValue;
    int32_t LastNtStatus;
    // Added in ABI minor 4. Servers must leave this zero for requests from minor 1-3 clients.
    // This is the terminal Win32 error reported by the persistent control route, not the
    // request-level Win32Result above. OutcomeUnknown must never be retried from this value.
    uint32_t LastWin32Error;
    uint64_t CompletedAtUnixMilliseconds;
    uint32_t Reserved[4];
} OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1;

#pragma pack(pop)

#if defined(__cplusplus)
static_assert(sizeof(OPENAAP_SERVICE_MESSAGE_HEADER_V1) == 32, "service header ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_MESSAGE_HEADER_V1, RequestId) == 16, "service header ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_MESSAGE_HEADER_V1, PayloadSize) == 24, "service header ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_INFO_V1) == 32, "service info ABI changed");
static_assert(sizeof(OPENAAP_PUBLIC_STATE_V1) == 104, "public state ABI changed");
static_assert(offsetof(OPENAAP_PUBLIC_STATE_V1, Generation) == 8, "public state ABI changed");
static_assert(offsetof(OPENAAP_PUBLIC_STATE_V1, DeviceContainerId) == 76, "public state ABI changed");
static_assert(offsetof(OPENAAP_PUBLIC_STATE_V1, Reserved32) == 92, "public state ABI changed");
static_assert(offsetof(OPENAAP_PUBLIC_STATE_V1, ProviderEpoch) == 96,
    "public state ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_INFO_REQUEST_V1) == 32, "info request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_INFO_RESPONSE_V1) == 64, "info response ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_STATUS_REQUEST_V1) == 32, "status request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_STATUS_FOR_CONTAINER_REQUEST_V1) == 48,
    "targeted status request ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_GET_STATUS_FOR_CONTAINER_REQUEST_V1, DeviceContainerId) ==
        sizeof(OPENAAP_SERVICE_MESSAGE_HEADER_V1),
    "targeted status request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_STATUS_RESPONSE_V1) == 144, "status response ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_REQUEST_V1) == 64,
    "control lease request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_RESPONSE_V1) == 128,
    "control lease response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_RESPONSE_V1, ControlLeaseToken) == 56,
    "control lease response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_ACQUIRE_CONTROL_LEASE_RESPONSE_V1,
                  TargetSessionGeneration) == 96,
    "control lease response ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_SUBMIT_TYPED_CONTROL_REQUEST_V1) == 128,
    "typed control request ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_SUBMIT_TYPED_CONTROL_REQUEST_V1, CommandSequence) == 72,
    "typed control request ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_SUBMIT_TYPED_CONTROL_REQUEST_V1, ControlKind) == 96,
    "typed control request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_GET_CONTROL_RESULT_REQUEST_V1) == 96,
    "control result request ABI changed");
static_assert(sizeof(OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1) == 128,
    "control result response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1, ResultFlags) == 88,
    "control result response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1, ObservedValue) == 92,
    "control result response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1, LastWin32Error) == 100,
    "control result response ABI changed");
static_assert(offsetof(OPENAAP_SERVICE_CONTROL_RESULT_RESPONSE_V1,
                  CompletedAtUnixMilliseconds) == 104,
    "control result response ABI changed");
#endif
