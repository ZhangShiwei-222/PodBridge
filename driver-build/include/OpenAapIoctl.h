#pragma once

#if defined(_KERNEL_MODE)
    #include <ntddk.h>
#else
    #include <Windows.h>
    #include <winioctl.h>
#endif

#include <guiddef.h>

// Public Apple AAP Bluetooth service-class GUID. This selects the BthEnum service devnode; it is
// deliberately different from the device interface exposed to the trusted user-mode service.
DEFINE_GUID(
    GUID_OPENAAP_AAP_SERVICE,
    0x74ec2172,
    0x0bad,
    0x4d01,
    0x8f,
    0x77,
    0x99,
    0x7b,
    0x2b,
    0xe0,
    0x72,
    0x2a);

DEFINE_GUID(
    GUID_DEVINTERFACE_OPENAAP,
    0x1940220e,
    0x91ac,
    0x4db9,
    0xb7,
    0x35,
    0x2f,
    0x59,
    0x5d,
    0x93,
    0xf0,
    0x01);

#define OPENAAP_ABI_MAJOR 1u
#define OPENAAP_ABI_MINOR 2u
#define OPENAAP_STREAM_GENERATION_ABI_MINOR 2u
#define OPENAAP_MAX_SDU_BYTES 4096u
#define OPENAAP_AAP_PSM 0x1001u

#define OPENAAP_FEATURE_STREAM_V1 0x00000001u
#define OPENAAP_FEATURE_STREAM_GENERATION_V2 0x00000002u
#define OPENAAP_VALID_FEATURE_FLAGS                                                         \
    (OPENAAP_FEATURE_STREAM_V1 | OPENAAP_FEATURE_STREAM_GENERATION_V2)

#define OPENAAP_IOCTL_INDEX 0x800u

#define IOCTL_OPENAAP_GET_ABI_CAPS                                                               \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX, METHOD_BUFFERED, FILE_READ_DATA)
#define IOCTL_OPENAAP_GET_STATE                                                                  \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 1u, METHOD_BUFFERED, FILE_READ_DATA)
#define IOCTL_OPENAAP_CONNECT                                                                    \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 2u, METHOD_BUFFERED, FILE_WRITE_DATA)
#define IOCTL_OPENAAP_DISCONNECT                                                                 \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 3u, METHOD_BUFFERED, FILE_WRITE_DATA)
#define IOCTL_OPENAAP_READ_SDU                                                                   \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 4u, METHOD_BUFFERED, FILE_READ_DATA)
#define IOCTL_OPENAAP_WRITE_SDU                                                                  \
    CTL_CODE(FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 5u, METHOD_BUFFERED, FILE_WRITE_DATA)

// Debug-only ABI test. Release builds reject this IOCTL and never expose a raw-frame escape hatch.
#define IOCTL_OPENAAP_TEST_ECHO                                                                  \
    CTL_CODE(                                                                                    \
        FILE_DEVICE_UNKNOWN, OPENAAP_IOCTL_INDEX + 0x7fu, METHOD_BUFFERED,                       \
        FILE_READ_DATA | FILE_WRITE_DATA)

typedef enum _OPENAAP_TRANSPORT_STATE {
    OpenAapTransportUnavailable = 0,
    OpenAapTransportDisconnected = 1,
    OpenAapTransportConnecting = 2,
    OpenAapTransportConnected = 3,
    OpenAapTransportStopping = 4,
} OPENAAP_TRANSPORT_STATE;

#pragma pack(push, 8)

typedef struct _OPENAAP_ABI_CAPS_V1 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG MaxSduBytes;
    ULONG MaxPendingReads;
    ULONG MaxPendingWrites;
    ULONG MaxReceiveBacklogBytes;
    ULONG FeatureFlags;
    ULONG Reserved[8];
} OPENAAP_ABI_CAPS_V1;

typedef struct _OPENAAP_STATE_V1 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG State;
    ULONGLONG ConnectionGeneration;
    ULONGLONG RemoteBluetoothAddress;
    ULONG InMtu;
    ULONG OutMtu;
    LONG LastNtStatus;
    ULONG ReceiveBacklogBytes;
    ULONGLONG ReceivedSduCount;
    ULONGLONG SentSduCount;
    ULONGLONG DroppedSduCount;
    ULONG Reserved[8];
} OPENAAP_STATE_V1;

typedef struct _OPENAAP_CONTROL_V1 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG Flags;
    ULONG Reserved[5];
} OPENAAP_CONTROL_V1;

// Generation-bound input for READ_SDU. ExpectedGeneration is the connected generation returned
// by GET_STATE after CONNECT completed. RequestId is an opaque nonzero user-mode correlation ID.
typedef struct _OPENAAP_STREAM_REQUEST_V2 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG Flags;
    ULONG Reserved0;
    ULONGLONG ExpectedGeneration;
    ULONGLONG RequestId;
    ULONG Reserved[4];
} OPENAAP_STREAM_REQUEST_V2;

typedef struct _OPENAAP_FRAME_V1 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG Flags;
    ULONG PayloadLength;
    ULONGLONG RequestId;
    ULONG Reserved[4];
    UCHAR Payload[ANYSIZE_ARRAY];
} OPENAAP_FRAME_V1;

#define OPENAAP_FRAME_V1_HEADER_SIZE FIELD_OFFSET(OPENAAP_FRAME_V1, Payload)

// Generation-bound READ_SDU output and WRITE_SDU input. For writes, ConnectionGeneration is the
// expected connected generation. For reads, the driver fills it with the generation that owned
// the lower transfer. RequestId is copied from the read request or supplied by the writer.
typedef struct _OPENAAP_FRAME_V2 {
    ULONG Size;
    USHORT AbiMajor;
    USHORT AbiMinor;
    ULONG Flags;
    ULONG PayloadLength;
    ULONGLONG RequestId;
    ULONGLONG ConnectionGeneration;
    ULONG Reserved[4];
    UCHAR Payload[ANYSIZE_ARRAY];
} OPENAAP_FRAME_V2;

#define OPENAAP_FRAME_V2_HEADER_SIZE FIELD_OFFSET(OPENAAP_FRAME_V2, Payload)

#pragma pack(pop)

C_ASSERT(sizeof(OPENAAP_ABI_CAPS_V1) == 60);
C_ASSERT(FIELD_OFFSET(OPENAAP_ABI_CAPS_V1, Reserved) == 28);
C_ASSERT(sizeof(OPENAAP_STATE_V1) == 104);
C_ASSERT(FIELD_OFFSET(OPENAAP_STATE_V1, ConnectionGeneration) == 16);
C_ASSERT(FIELD_OFFSET(OPENAAP_STATE_V1, Reserved) == 72);
C_ASSERT(sizeof(OPENAAP_CONTROL_V1) == 32);
C_ASSERT(sizeof(OPENAAP_STREAM_REQUEST_V2) == 48);
C_ASSERT(FIELD_OFFSET(OPENAAP_STREAM_REQUEST_V2, ExpectedGeneration) == 16);
C_ASSERT(FIELD_OFFSET(OPENAAP_STREAM_REQUEST_V2, RequestId) == 24);
C_ASSERT(OPENAAP_FRAME_V1_HEADER_SIZE == 40);
C_ASSERT(FIELD_OFFSET(OPENAAP_FRAME_V1, RequestId) == 16);
C_ASSERT(OPENAAP_FRAME_V2_HEADER_SIZE == 48);
C_ASSERT(FIELD_OFFSET(OPENAAP_FRAME_V2, RequestId) == 16);
C_ASSERT(FIELD_OFFSET(OPENAAP_FRAME_V2, ConnectionGeneration) == 24);
