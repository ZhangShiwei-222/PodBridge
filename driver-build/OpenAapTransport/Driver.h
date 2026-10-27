#pragma once

#include <ntddk.h>
#include <wdf.h>
#include <bthdef.h>
#include <bthioctl.h>
#include <bthguid.h>
#include <bthddi.h>

#include "../include/OpenAapAsyncLedgerPolicy.h"
#include "../include/OpenAapIoctl.h"

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD OpenAapEvtDeviceAdd;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL OpenAapEvtIoDeviceControl;
EVT_WDF_IO_QUEUE_IO_STOP OpenAapEvtIoStop;
EVT_WDF_IO_QUEUE_IO_RESUME OpenAapEvtIoResume;
EVT_WDF_IO_IN_CALLER_CONTEXT OpenAapEvtIoInCallerContext;
EVT_WDF_DEVICE_D0_ENTRY OpenAapEvtDeviceD0Entry;
EVT_WDF_DEVICE_D0_EXIT OpenAapEvtDeviceD0Exit;
EVT_WDF_DEVICE_SELF_MANAGED_IO_INIT OpenAapEvtDeviceSelfManagedIoInit;
EVT_WDF_DEVICE_SELF_MANAGED_IO_CLEANUP OpenAapEvtDeviceSelfManagedIoCleanup;
EVT_WDF_DEVICE_SURPRISE_REMOVAL OpenAapEvtDeviceSurpriseRemoval;
EVT_WDF_DEVICE_FILE_CREATE OpenAapEvtDeviceFileCreate;
EVT_WDF_FILE_CLEANUP OpenAapEvtFileCleanup;
EVT_WDF_OBJECT_CONTEXT_CLEANUP OpenAapEvtDeviceContextCleanup;
EVT_WDF_OBJECT_CONTEXT_DESTROY OpenAapEvtDeviceContextDestroy;
EVT_WDF_OBJECT_CONTEXT_CLEANUP OpenAapEvtRequestContextCleanup;

typedef enum _OPENAAP_ADMISSION_CLASS {
    OpenAapAdmissionNone = 0,
    OpenAapAdmissionMetadata = 1,
    OpenAapAdmissionControl = 2,
    OpenAapAdmissionRead = 3,
    OpenAapAdmissionWrite = 4
} OPENAAP_ADMISSION_CLASS;

typedef enum _OPENAAP_ASYNC_OPERATION {
    OpenAapAsyncNone = 0,
    OpenAapAsyncConnect = 1,
    OpenAapAsyncRead = 2,
    OpenAapAsyncWrite = 3,
    OpenAapAsyncClose = 4
} OPENAAP_ASYNC_OPERATION;

typedef struct _OPENAAP_DEVICE_CONTEXT {
    WDFDEVICE Device;
    WDFIOTARGET IoTarget;
    KSPIN_LOCK StateLock;
    KSPIN_LOCK AdmissionLock;
    KSPIN_LOCK SubmitGateLock;
    EX_RUNDOWN_REF SubmitRundown;
    BTH_PROFILE_DRIVER_INTERFACE ProfileInterface;
    BOOLEAN ProfileInterfaceAcquired;
    BOOLEAN RemoteAddressReady;
    BOOLEAN SurpriseRemoved;
    BOOLEAN SubmitRundownCompleted;
    volatile LONG SubmissionClosed;
    BOOLEAN PowerStopping;
    BOOLEAN CloseInFlight;
    BOOLEAN CloseRequestReady;
    BOOLEAN CloseAttemptCompleted;
    BOOLEAN CloseCompletionSignaled;
    BOOLEAN CloseRequestReuseClaimed;
    BOOLEAN CloseAfterReadDrain;
    BOOLEAN InterfaceReleasePending;
    BTH_ADDR RemoteAddress;
    BTH_ADDR ChannelRemoteAddress;
    L2CAP_CHANNEL_HANDLE ChannelHandle;
    WDFREQUEST ActiveConnectRequest;
    WDFREQUEST ActiveReadRequest;
    WDFREQUEST ActiveWriteRequest;
    KEVENT ActiveReadDone;
    KEVENT AsyncOperationsDrained;
    OPENAAP_ASYNC_LEDGER_POLICY AsyncLedger;
    volatile LONG CloseLedgerHeld;
    WDFREQUEST CloseRequest;
    ULONG CloseWaiterCount;
    ULONGLONG ConnectLastRefill;
    ULONGLONG ConnectCredits;
    ULONGLONG NextConnectAllowed;
    ULONG ConsecutiveConnectFailures;
    ULONGLONG OutboundLastRefill;
    ULONGLONG OutboundSduCredits;
    ULONGLONG OutboundByteCredits;
    ULONG PendingMetadata;
    ULONG PendingControls;
    ULONG PendingReads;
    ULONG PendingWrites;
    OPENAAP_STATE_V1 State;
} OPENAAP_DEVICE_CONTEXT, *POPENAAP_DEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(OPENAAP_DEVICE_CONTEXT, OpenAapGetDeviceContext)

// Session-ending transitions and generation-bound lower submissions share this lock order. A
// submitter releases StateLock before WdfRequestSend but retains SubmitGateLock, so synchronous
// transfer completion can safely take StateLock while no transition can invalidate the session.
_IRQL_requires_max_(DISPATCH_LEVEL)
_IRQL_raises_(DISPATCH_LEVEL)
static FORCEINLINE VOID OpenAapAcquireSessionGate(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _Out_ _At_(*SubmitOldIrql, _IRQL_saves_) PKIRQL SubmitOldIrql,
    _Out_ _At_(*StateOldIrql, _Post_equal_to_(DISPATCH_LEVEL)) PKIRQL StateOldIrql)
{
    KeAcquireSpinLock(&Context->SubmitGateLock, SubmitOldIrql);
    KeAcquireSpinLockAtDpcLevel(&Context->StateLock);
    *StateOldIrql = DISPATCH_LEVEL;
}

_IRQL_requires_(DISPATCH_LEVEL)
static FORCEINLINE VOID OpenAapReleaseSessionGate(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ _IRQL_restores_ KIRQL SubmitOldIrql,
    _In_ KIRQL StateOldIrql)
{
    NT_ASSERT(StateOldIrql == DISPATCH_LEVEL);
    UNREFERENCED_PARAMETER(StateOldIrql);
    KeReleaseSpinLockFromDpcLevel(&Context->StateLock);
    KeReleaseSpinLock(&Context->SubmitGateLock, SubmitOldIrql);
}

typedef struct _OPENAAP_REQUEST_CONTEXT {
    POPENAAP_DEVICE_CONTEXT DeviceContext;
    OPENAAP_ADMISSION_CLASS AdmissionClass;
    volatile LONG AdmissionHeld;
    volatile LONG StopRequested;
    OPENAAP_ASYNC_OPERATION AsyncOperation;
    OPENAAP_ASYNC_OPERATION LedgerOperation;
    volatile LONG AsyncLedgerHeld;
    volatile LONG LowerSendCommitted;
    WDFMEMORY BrbMemory;
    BRB Brb;
    ULONGLONG OperationGeneration;
    BTH_ADDR OperationRemoteAddress;
    L2CAP_CHANNEL_HANDLE OperationChannelHandle;
    OPENAAP_FRAME_V2 *OutputFrame;
    ULONG PayloadCapacity;
    ULONG PayloadLength;
    ULONGLONG OperationRequestId;
    NTSTATUS OriginalStatus;
} OPENAAP_REQUEST_CONTEXT, *POPENAAP_REQUEST_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(OPENAAP_REQUEST_CONTEXT, OpenAapGetRequestContext)

typedef struct _OPENAAP_CLOSE_REQUEST_CONTEXT {
    POPENAAP_DEVICE_CONTEXT DeviceContext;
    WDFMEMORY BrbMemory;
    BRB Brb;
    KEVENT Done;
    BTH_ADDR RemoteAddress;
    L2CAP_CHANNEL_HANDLE ChannelHandle;
    ULONGLONG Generation;
    NTSTATUS Status;
    volatile LONG LowerSendCommitted;
} OPENAAP_CLOSE_REQUEST_CONTEXT, *POPENAAP_CLOSE_REQUEST_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(
    OPENAAP_CLOSE_REQUEST_CONTEXT, OpenAapGetCloseRequestContext)

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportQueryInterface(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportInitializeRequests(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportPrepareRemote(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartConnect(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportDisconnect(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportFinalizeRemoval(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartDisconnect(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request);

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartReadSdu(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _Inout_ OPENAAP_FRAME_V2 *Frame,
    _In_ ULONG BufferCapacity,
    _In_ ULONGLONG ExpectedGeneration,
    _In_ ULONGLONG RequestId);

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartWriteSdu(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_reads_bytes_(BufferBytes) const UCHAR *Buffer,
    _In_ ULONG BufferBytes,
    _In_ ULONGLONG ExpectedGeneration,
    _In_ ULONGLONG RequestId);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID OpenAapTransportCancelActiveRead(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportCancelActiveReadAndWait(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportCleanupFile(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportMarkSurpriseRemoved(_Inout_ POPENAAP_DEVICE_CONTEXT Context);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportReleaseInterface(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ BOOLEAN FinalDestroy);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID OpenAapTransportReleaseRequestLedger(_In_ WDFREQUEST Request);
