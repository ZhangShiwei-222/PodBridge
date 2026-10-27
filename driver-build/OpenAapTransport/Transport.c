#include "Driver.h"

#define OPENAAP_CONNECT_TIMEOUT_MS 5000u
#define OPENAAP_WRITE_SEND_TIMEOUT_MS 1500u
#define OPENAAP_CLOSE_TIMEOUT_MS 2000u
#define OPENAAP_REMOTE_INFO_TIMEOUT_MS 1000u
#define OPENAAP_READ_CANCEL_DRAIN_TIMEOUT_MS 2500u
#define OPENAAP_INCOMING_QUEUE_DEPTH 4u
#define OPENAAP_MAX_RECEIVE_BACKLOG_BYTES \
    (OPENAAP_MAX_SDU_BYTES * OPENAAP_INCOMING_QUEUE_DEPTH)
#define OPENAAP_100NS_PER_MILLISECOND 10000ull
#define OPENAAP_CONNECT_WINDOW_100NS (60ull * 1000ull * OPENAAP_100NS_PER_MILLISECOND)
#define OPENAAP_CONNECT_ATTEMPTS_PER_WINDOW 6u
#define OPENAAP_CONNECT_TOKEN_COST OPENAAP_CONNECT_WINDOW_100NS
#define OPENAAP_CONNECT_TOKEN_CAPACITY \
    (OPENAAP_CONNECT_ATTEMPTS_PER_WINDOW * OPENAAP_CONNECT_TOKEN_COST)
#define OPENAAP_CONNECT_BACKOFF_BASE_MS 250u
#define OPENAAP_CONNECT_BACKOFF_MAX_MS 8000u
#define OPENAAP_FINAL_RUNDOWN_RETRY_MS 100u
#define OPENAAP_FINAL_RUNDOWN_WAIT_MS 500u
#define OPENAAP_TOKEN_SCALE 10000000ull
#define OPENAAP_OUTBOUND_SDU_CAPACITY 8ull
#define OPENAAP_OUTBOUND_BYTE_CAPACITY (16ull * 1024ull)
#define OPENAAP_OUTBOUND_SDU_REFILL_PER_SECOND 32ull
#define OPENAAP_OUTBOUND_BYTE_REFILL_PER_SECOND (64ull * 1024ull)
#define OPENAAP_OUTBOUND_FULL_REFILL_100NS \
    ((OPENAAP_OUTBOUND_SDU_CAPACITY * OPENAAP_TOKEN_SCALE) / \
        OPENAAP_OUTBOUND_SDU_REFILL_PER_SECOND)

static EVT_WDF_REQUEST_COMPLETION_ROUTINE OpenAapConnectCompletion;
static EVT_WDF_REQUEST_COMPLETION_ROUTINE OpenAapReadCompletion;
static EVT_WDF_REQUEST_COMPLETION_ROUTINE OpenAapWriteCompletion;
static EVT_WDF_REQUEST_COMPLETION_ROUTINE OpenAapOwnedCloseCompletion;

static NTSTATUS OpenAapStartOwnedClose(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _Out_opt_ WDFREQUEST *WaitRequest,
    _Out_opt_ ULONGLONG *WaitGeneration);

static OPENAAP_ASYNC_LEDGER_OPERATION OpenAapLedgerOperation(
    _In_ OPENAAP_ASYNC_OPERATION Operation)
{
    switch (Operation) {
    case OpenAapAsyncConnect:
        return OpenAapAsyncLedgerConnect;
    case OpenAapAsyncRead:
        return OpenAapAsyncLedgerRead;
    case OpenAapAsyncWrite:
        return OpenAapAsyncLedgerWrite;
    case OpenAapAsyncClose:
        return OpenAapAsyncLedgerClose;
    default:
        return OpenAapAsyncLedgerOperationCount;
    }
}

static WDFREQUEST *OpenAapActiveRequestSlotLocked(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ OPENAAP_ASYNC_OPERATION Operation)
{
    switch (Operation) {
    case OpenAapAsyncConnect:
        return &Context->ActiveConnectRequest;
    case OpenAapAsyncRead:
        return &Context->ActiveReadRequest;
    case OpenAapAsyncWrite:
        return &Context->ActiveWriteRequest;
    default:
        return NULL;
    }
}

// The caller holds SubmitGateLock -> StateLock. The slot owns a request reference from reserve
// until the only legal release path: send failure or the lower completion routine.
static BOOLEAN OpenAapReserveRequestOperationLocked(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_ OPENAAP_ASYNC_OPERATION Operation)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    OPENAAP_ASYNC_LEDGER_OPERATION ledgerOperation = OpenAapLedgerOperation(Operation);
    WDFREQUEST *slot = OpenAapActiveRequestSlotLocked(Context, Operation);
    unsigned long previousTotal;

    if (slot == NULL || ledgerOperation == OpenAapAsyncLedgerOperationCount ||
        *slot != NULL || requestContext->AsyncLedgerHeld != 0 ||
        Context->SurpriseRemoved || Context->PowerStopping ||
        InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0) {
        return FALSE;
    }
    previousTotal = Context->AsyncLedger.Total;
    if (OpenAapAsyncLedgerTryAcquire(
            &Context->AsyncLedger, ledgerOperation) != OpenAapAsyncLedgerApplied) {
        return FALSE;
    }
    if (previousTotal == 0) {
        KeClearEvent(&Context->AsyncOperationsDrained);
    }
    requestContext->LedgerOperation = Operation;
    InterlockedExchange(&requestContext->LowerSendCommitted, 0);
    WdfObjectReference(Request);
    *slot = Request;
    if (Operation == OpenAapAsyncRead) {
        KeClearEvent(&Context->ActiveReadDone);
    }
    InterlockedExchange(&requestContext->AsyncLedgerHeld, 1);
    return TRUE;
}

static BOOLEAN OpenAapReserveCloseOperationLocked(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    unsigned long previousTotal;

    if (Context->CloseLedgerHeld != 0 || Context->SurpriseRemoved ||
        InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0) {
        return FALSE;
    }
    previousTotal = Context->AsyncLedger.Total;
    if (OpenAapAsyncLedgerTryAcquire(
            &Context->AsyncLedger, OpenAapAsyncLedgerClose) !=
        OpenAapAsyncLedgerApplied) {
        return FALSE;
    }
    if (previousTotal == 0) {
        KeClearEvent(&Context->AsyncOperationsDrained);
    }
    WdfObjectReference(Context->Device);
    InterlockedExchange(&Context->CloseLedgerHeld, 1);
    return TRUE;
}

static BOOLEAN OpenAapReleaseRequestOperation(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_ OPENAAP_ASYNC_OPERATION Operation)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    OPENAAP_ASYNC_LEDGER_OPERATION ledgerOperation = OpenAapLedgerOperation(Operation);
    OPENAAP_ASYNC_LEDGER_RESULT ledgerResult;
    WDFREQUEST *slot;
    BOOLEAN releaseReference = FALSE;
    KIRQL oldIrql;

    if (InterlockedCompareExchange(&requestContext->AsyncLedgerHeld, 0, 1) != 1) {
        return FALSE;
    }
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    slot = OpenAapActiveRequestSlotLocked(Context, Operation);
    NT_ASSERT(slot != NULL && *slot == Request);
    NT_ASSERT(requestContext->LedgerOperation == Operation);
    if (slot == NULL || *slot != Request ||
        requestContext->LedgerOperation != Operation) {
        InterlockedExchange(&requestContext->AsyncLedgerHeld, 1);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return FALSE;
    }
    ledgerResult = OpenAapAsyncLedgerRelease(
        &Context->AsyncLedger, ledgerOperation);
    NT_ASSERT(ledgerResult == OpenAapAsyncLedgerApplied);
    if (ledgerResult != OpenAapAsyncLedgerApplied) {
        InterlockedExchange(&requestContext->AsyncLedgerHeld, 1);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return FALSE;
    }
    *slot = NULL;
    releaseReference = TRUE;
    InterlockedExchange(&requestContext->LowerSendCommitted, 0);
    requestContext->LedgerOperation = OpenAapAsyncNone;
    if (Operation == OpenAapAsyncRead) {
        KeSetEvent(&Context->ActiveReadDone, IO_NO_INCREMENT, FALSE);
    }
    if (OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger)) {
        KeSetEvent(&Context->AsyncOperationsDrained, IO_NO_INCREMENT, FALSE);
        if (!Context->PowerStopping && !Context->SurpriseRemoved &&
            Context->ChannelHandle == NULL && !Context->CloseInFlight) {
            Context->State.State = Context->RemoteAddressReady
                ? OpenAapTransportDisconnected
                : OpenAapTransportUnavailable;
        }
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);

    if (releaseReference) {
        WdfObjectDereference(Request);
    }
    return TRUE;
}

static BOOLEAN OpenAapReleaseCloseOperation(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    OPENAAP_ASYNC_LEDGER_RESULT ledgerResult;
    KIRQL oldIrql;

    if (InterlockedCompareExchange(&Context->CloseLedgerHeld, 0, 1) != 1) {
        return FALSE;
    }
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    ledgerResult = OpenAapAsyncLedgerRelease(
        &Context->AsyncLedger, OpenAapAsyncLedgerClose);
    NT_ASSERT(ledgerResult == OpenAapAsyncLedgerApplied);
    if (ledgerResult != OpenAapAsyncLedgerApplied) {
        InterlockedExchange(&Context->CloseLedgerHeld, 1);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return FALSE;
    }
    if (OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger)) {
        KeSetEvent(&Context->AsyncOperationsDrained, IO_NO_INCREMENT, FALSE);
        if (!Context->PowerStopping && !Context->SurpriseRemoved &&
            Context->ChannelHandle == NULL && !Context->CloseInFlight) {
            Context->State.State = Context->RemoteAddressReady
                ? OpenAapTransportDisconnected
                : OpenAapTransportUnavailable;
        }
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    WdfObjectDereference(Context->Device);
    return TRUE;
}

static WDFREQUEST OpenAapReferenceCommittedRequest(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ OPENAAP_ASYNC_OPERATION Operation)
{
    POPENAAP_REQUEST_CONTEXT requestContext;
    WDFREQUEST *slot;
    WDFREQUEST request = NULL;
    KIRQL stateIrql;
    KIRQL submitIrql;

    OpenAapAcquireSessionGate(Context, &submitIrql, &stateIrql);
    slot = OpenAapActiveRequestSlotLocked(Context, Operation);
    if (!Context->SurpriseRemoved && slot != NULL && *slot != NULL) {
        requestContext = OpenAapGetRequestContext(*slot);
        if (requestContext->AsyncLedgerHeld != 0 &&
            requestContext->LowerSendCommitted != 0) {
            request = *slot;
            WdfObjectReference(request);
        }
    }
    OpenAapReleaseSessionGate(Context, submitIrql, stateIrql);
    return request;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID OpenAapTransportReleaseRequestLedger(_In_ WDFREQUEST Request)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    POPENAAP_DEVICE_CONTEXT context = requestContext->DeviceContext;
    OPENAAP_ASYNC_OPERATION operation = requestContext->LedgerOperation;

    if (context == NULL || operation == OpenAapAsyncNone) {
        return;
    }
    if (requestContext->LowerSendCommitted != 0) {
        // WDF must not tear down a sent request before its lower completion. Preserve the ledger
        // on any violated assumption so the BthPort interface cannot be released early.
        NT_ASSERT(FALSE);
        return;
    }
    (VOID)OpenAapReleaseRequestOperation(context, Request, operation);
}

static NTSTATUS OpenAapSendRequestBrbAsync(
    _In_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_ ULONG BrbBytes,
    _In_ ULONG TimeoutMilliseconds,
    _In_ PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionRoutine)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    WDF_OBJECT_ATTRIBUTES memoryAttributes;
    WDFMEMORY_OFFSET brbOffset;
    WDF_REQUEST_SEND_OPTIONS sendOptions;
    WDFREQUEST *activeSlot;
    BOOLEAN sessionCurrent;
    KIRQL stateIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    if (BrbBytes == 0 || BrbBytes > sizeof(requestContext->Brb) ||
        CompletionRoutine == NULL ||
        (TimeoutMilliseconds == 0 && requestContext->AsyncOperation != OpenAapAsyncRead)) {
        return STATUS_INVALID_PARAMETER;
    }
    if (!ExAcquireRundownProtection(&Context->SubmitRundown)) {
        return STATUS_DEVICE_REMOVED;
    }
    if (requestContext->BrbMemory == NULL) {
        WDF_OBJECT_ATTRIBUTES_INIT(&memoryAttributes);
        memoryAttributes.ParentObject = Request;
        status = WdfMemoryCreatePreallocated(
            &memoryAttributes,
            &requestContext->Brb,
            sizeof(requestContext->Brb),
            &requestContext->BrbMemory);
        if (!NT_SUCCESS(status)) {
            goto Exit;
        }
    }
    if (TimeoutMilliseconds != 0) {
        status = WdfRequestAllocateTimer(Request);
        if (!NT_SUCCESS(status)) {
            goto Exit;
        }
    }

    brbOffset.BufferOffset = 0;
    brbOffset.BufferLength = BrbBytes;
    status = WdfIoTargetFormatRequestForInternalIoctlOthers(
        Context->IoTarget,
        Request,
        IOCTL_INTERNAL_BTH_SUBMIT_BRB,
        requestContext->BrbMemory,
        &brbOffset,
        NULL,
        NULL,
        NULL,
        NULL);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    WdfRequestSetCompletionRoutine(
        Request, CompletionRoutine, requestContext);
    if (TimeoutMilliseconds == 0) {
        WDF_REQUEST_SEND_OPTIONS_INIT(&sendOptions, 0);
    } else {
        WDF_REQUEST_SEND_OPTIONS_INIT(
            &sendOptions, WDF_REQUEST_SEND_OPTION_TIMEOUT);
        WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(
            &sendOptions, WDF_REL_TIMEOUT_IN_MS(TimeoutMilliseconds));
    }
    KeAcquireSpinLock(&Context->SubmitGateLock, &submitIrql);
    if (InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0) {
        status = STATUS_DEVICE_REMOVED;
    } else {
        sessionCurrent = TRUE;
        if (requestContext->AsyncOperation == OpenAapAsyncConnect) {
            KeAcquireSpinLock(&Context->StateLock, &stateIrql);
            sessionCurrent = !Context->PowerStopping &&
                Context->State.State == OpenAapTransportConnecting &&
                Context->State.ConnectionGeneration == requestContext->OperationGeneration &&
                Context->RemoteAddress == requestContext->OperationRemoteAddress;
            KeReleaseSpinLock(&Context->StateLock, stateIrql);
        } else if (requestContext->AsyncOperation == OpenAapAsyncRead ||
            requestContext->AsyncOperation == OpenAapAsyncWrite) {
            // SubmitGateLock remains held after StateLock is released. Every session-ending
            // transition takes the same locks in this order, so the validated channel cannot be
            // replaced between this check and WdfRequestSend.
            KeAcquireSpinLock(&Context->StateLock, &stateIrql);
            sessionCurrent =
                Context->State.State == OpenAapTransportConnected &&
                Context->State.ConnectionGeneration == requestContext->OperationGeneration &&
                Context->ChannelHandle != NULL &&
                Context->ChannelHandle == requestContext->OperationChannelHandle &&
                Context->ChannelRemoteAddress == requestContext->OperationRemoteAddress;
            KeReleaseSpinLock(&Context->StateLock, stateIrql);
        }
        if (!sessionCurrent) {
            status = STATUS_RETRY;
        } else {
            KeAcquireSpinLock(&Context->StateLock, &stateIrql);
            activeSlot = OpenAapActiveRequestSlotLocked(
                Context, requestContext->AsyncOperation);
            sessionCurrent = activeSlot != NULL &&
                requestContext->AsyncLedgerHeld != 0 &&
                requestContext->LedgerOperation == requestContext->AsyncOperation &&
                *activeSlot == Request;
            if (sessionCurrent) {
                InterlockedExchange(&requestContext->LowerSendCommitted, 1);
            }
            KeReleaseSpinLock(&Context->StateLock, stateIrql);
            if (!sessionCurrent) {
                status = STATUS_INVALID_DEVICE_STATE;
            } else if (!WdfRequestSend(Request, Context->IoTarget, &sendOptions)) {
                status = WdfRequestGetStatus(Request);
                KeAcquireSpinLock(&Context->StateLock, &stateIrql);
                InterlockedExchange(&requestContext->LowerSendCommitted, 0);
                KeReleaseSpinLock(&Context->StateLock, stateIrql);
            } else {
                // Completion owns the ledger from this point and may already have run
                // synchronously. Do not access Request or requestContext again.
                status = STATUS_PENDING;
            }
        }
    }
    KeReleaseSpinLock(&Context->SubmitGateLock, submitIrql);

Exit:
    ExReleaseRundownProtection(&Context->SubmitRundown);
    return status;
}

static WDFREQUEST OpenAapReferenceActiveRead(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    return OpenAapReferenceCommittedRequest(Context, OpenAapAsyncRead);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID OpenAapTransportCancelActiveRead(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    WDFREQUEST request = OpenAapReferenceActiveRead(Context);

    if (request != NULL) {
        (VOID)WdfRequestCancelSentRequest(request);
        WdfObjectDereference(request);
    }
}

static VOID OpenAapCancelCommittedTransfers(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    static const OPENAAP_ASYNC_OPERATION operations[] = {
        OpenAapAsyncConnect,
        OpenAapAsyncRead,
        OpenAapAsyncWrite
    };
    WDFREQUEST request;
    ULONG index;

    for (index = 0; index < ARRAYSIZE(operations); ++index) {
        request = OpenAapReferenceCommittedRequest(Context, operations[index]);
        if (request != NULL) {
            (VOID)WdfRequestCancelSentRequest(request);
            WdfObjectDereference(request);
        }
    }
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportCancelActiveReadAndWait(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    LARGE_INTEGER timeout;
    WDFREQUEST request;
    NTSTATUS status;

    // Entry requires PASSIVE_LEVEL; keep this routine resident across spin-lock sections.
    request = OpenAapReferenceActiveRead(Context);
    if (request != NULL) {
        (VOID)WdfRequestCancelSentRequest(request);
    }
    timeout.QuadPart = -((LONGLONG)OPENAAP_READ_CANCEL_DRAIN_TIMEOUT_MS *
        (LONGLONG)OPENAAP_100NS_PER_MILLISECOND);
    status = KeWaitForSingleObject(
        &Context->ActiveReadDone, Executive, KernelMode, FALSE, &timeout);
    if (request != NULL) {
        WdfObjectDereference(request);
    }
    return status == STATUS_TIMEOUT ? STATUS_IO_TIMEOUT : status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportCleanupFile(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    KIRQL oldIrql;
    NTSTATUS status;

    // Entry requires PASSIVE_LEVEL; keep this routine resident across spin-lock sections.
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    Context->CloseAfterReadDrain = TRUE;
    KeReleaseSpinLock(&Context->StateLock, oldIrql);

    status = OpenAapTransportCancelActiveReadAndWait(Context);
    if (!NT_SUCCESS(status)) {
        // ActiveReadRequest and the admission reference keep both request and device alive. Its
        // completion tail consumes CloseAfterReadDrain and closes only after the lower READ drains.
        KeAcquireSpinLock(&Context->StateLock, &oldIrql);
        Context->State.LastNtStatus = status;
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return status;
    }

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    Context->CloseAfterReadDrain = FALSE;
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    return OpenAapTransportDisconnect(Context);
}

static BOOLEAN OpenAapRecordTransferResult(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ ULONGLONG Generation,
    _In_ L2CAP_CHANNEL_HANDLE ChannelHandle,
    _In_ NTSTATUS Status,
    _In_ ULONG BytesTransferred,
    _In_ BOOLEAN IsRead)
{
    BOOLEAN sessionCurrent = FALSE;
    KIRQL oldIrql;

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->State.ConnectionGeneration == Generation &&
        Context->ChannelHandle == ChannelHandle &&
        Context->State.State == OpenAapTransportConnected) {
        sessionCurrent = TRUE;
        Context->State.LastNtStatus = Status;
        if (NT_SUCCESS(Status)) {
            if (IsRead) {
                ++Context->State.ReceivedSduCount;
                if (BytesTransferred >= Context->State.ReceiveBacklogBytes) {
                    Context->State.ReceiveBacklogBytes = 0;
                } else {
                    Context->State.ReceiveBacklogBytes -= BytesTransferred;
                }
            } else {
                ++Context->State.SentSduCount;
            }
        }
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    return sessionCurrent;
}

static VOID OpenAapRecordConnectFailureLocked(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    ULONG shift;
    ULONG backoffMilliseconds;

    if (Context->ConsecutiveConnectFailures < 6u) {
        ++Context->ConsecutiveConnectFailures;
    }
    shift = Context->ConsecutiveConnectFailures - 1u;
    backoffMilliseconds = OPENAAP_CONNECT_BACKOFF_BASE_MS << shift;
    if (backoffMilliseconds > OPENAAP_CONNECT_BACKOFF_MAX_MS) {
        backoffMilliseconds = OPENAAP_CONNECT_BACKOFF_MAX_MS;
    }
    Context->NextConnectAllowed = KeQueryInterruptTime() +
        ((ULONGLONG)backoffMilliseconds * OPENAAP_100NS_PER_MILLISECOND);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID OpenAapTransportIndicationCallback(
    _In_opt_ PVOID CallbackContext,
    _In_ INDICATION_CODE Indication,
    _In_ PINDICATION_PARAMETERS Parameters)
{
    POPENAAP_DEVICE_CONTEXT context = (POPENAAP_DEVICE_CONTEXT)CallbackContext;
    KIRQL oldIrql;
    KIRQL submitIrql;

    if (context == NULL || Parameters == NULL) {
        return;
    }

    if (Indication == IndicationRemoteDisconnect) {
        Parameters->Parameters.Disconnect.CloseNow = TRUE;
        OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
        const BTH_ADDR expectedAddress = context->ChannelHandle != NULL
            ? context->ChannelRemoteAddress
            : context->RemoteAddress;
        const BOOLEAN matchesConnectedChannel =
            Parameters->BtAddress == expectedAddress && context->ChannelHandle != NULL &&
            context->ChannelHandle == Parameters->ConnectionHandle;
        const BOOLEAN matchesConnectingChannel =
            Parameters->BtAddress == expectedAddress &&
            context->State.State == OpenAapTransportConnecting &&
            context->ChannelHandle == NULL;
        if (matchesConnectedChannel || matchesConnectingChannel) {
            context->ChannelHandle = NULL;
            context->ChannelRemoteAddress = 0;
            context->State.State = context->SurpriseRemoved
                ? OpenAapTransportUnavailable
                : OpenAapTransportDisconnected;
            context->State.InMtu = 0;
            context->State.OutMtu = 0;
            context->State.ReceiveBacklogBytes = 0;
            context->State.LastNtStatus = STATUS_DEVICE_NOT_CONNECTED;
            ++context->State.ConnectionGeneration;
        }
        OpenAapReleaseSessionGate(context, submitIrql, oldIrql);
        OpenAapTransportCancelActiveRead(context);
        return;
    }

    KeAcquireSpinLock(&context->StateLock, &oldIrql);
    if (Indication == IndicationRecvPacket &&
        Parameters->BtAddress == context->ChannelRemoteAddress &&
        context->ChannelHandle != NULL &&
        context->ChannelHandle == Parameters->ConnectionHandle &&
        context->State.State == OpenAapTransportConnected) {
        context->State.ReceiveBacklogBytes =
            Parameters->Parameters.RecvPacket.TotalQueueLength >
                OPENAAP_MAX_RECEIVE_BACKLOG_BYTES
            ? OPENAAP_MAX_RECEIVE_BACKLOG_BYTES
            : Parameters->Parameters.RecvPacket.TotalQueueLength;
    }
    KeReleaseSpinLock(&context->StateLock, oldIrql);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportQueryInterface(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    NTSTATUS status;

    RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
    status = WdfFdoQueryForInterface(
        Context->Device,
        &GUID_BTHDDI_PROFILE_DRIVER_INTERFACE,
        (PINTERFACE)&Context->ProfileInterface,
        sizeof(Context->ProfileInterface),
        BTHDDI_PROFILE_DRIVER_INTERFACE_VERSION_FOR_QI,
        NULL);
    if (NT_SUCCESS(status) &&
        (Context->ProfileInterface.BthInitializeBrb == NULL ||
            Context->ProfileInterface.Interface.InterfaceDereference == NULL)) {
        if (Context->ProfileInterface.Interface.InterfaceDereference != NULL) {
            Context->ProfileInterface.Interface.InterfaceDereference(
                Context->ProfileInterface.Interface.Context);
        }
        status = STATUS_NOINTERFACE;
    }
    if (NT_SUCCESS(status)) {
        Context->ProfileInterfaceAcquired = TRUE;
    } else {
        RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
    }
    return status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportInitializeRequests(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    WDF_OBJECT_ATTRIBUTES requestAttributes;
    WDF_OBJECT_ATTRIBUTES memoryAttributes;
    POPENAAP_CLOSE_REQUEST_CONTEXT closeContext;
    NTSTATUS status;

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
        &requestAttributes, OPENAAP_CLOSE_REQUEST_CONTEXT);
    requestAttributes.ParentObject = Context->Device;
    status = WdfRequestCreate(
        &requestAttributes, Context->IoTarget, &Context->CloseRequest);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    closeContext = OpenAapGetCloseRequestContext(Context->CloseRequest);
    RtlZeroMemory(closeContext, sizeof(*closeContext));
    closeContext->DeviceContext = Context;
    KeInitializeEvent(&closeContext->Done, NotificationEvent, TRUE);

    WDF_OBJECT_ATTRIBUTES_INIT(&memoryAttributes);
    memoryAttributes.ParentObject = Context->CloseRequest;
    status = WdfMemoryCreatePreallocated(
        &memoryAttributes,
        &closeContext->Brb,
        sizeof(closeContext->Brb),
        &closeContext->BrbMemory);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    status = WdfRequestAllocateTimer(Context->CloseRequest);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    Context->CloseRequestReady = TRUE;
    return STATUS_SUCCESS;
}

static VOID OpenAapFinishOwnedClose(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _Inout_ POPENAAP_CLOSE_REQUEST_CONTEXT CloseContext,
    _In_ NTSTATUS Status)
{
    BOOLEAN lowerAccepted;
    BOOLEAN channelAlreadyGone;
    KIRQL oldIrql;

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    lowerAccepted = OpenAapAsyncCloseCompletionRetiresChannel(
        (unsigned long)CloseContext->LowerSendCommitted) != 0;
    if (Context->SurpriseRemoved) {
        Status = STATUS_DEVICE_REMOVED;
    }
    channelAlreadyGone =
        Context->ChannelHandle == NULL && Context->ChannelRemoteAddress == 0;
    if (channelAlreadyGone && !Context->SurpriseRemoved) {
        Status = STATUS_SUCCESS;
    } else if (Context->ChannelHandle == CloseContext->ChannelHandle &&
        Context->ChannelRemoteAddress == CloseContext->RemoteAddress) {
        if (lowerAccepted) {
            // A completion for a CLOSE BRB that BthPort accepted ends ownership of the
            // callback-bearing channel even when the final status says that the peer or
            // target had already disconnected. Setup/send failures never take this path.
            Context->ChannelHandle = NULL;
            Context->ChannelRemoteAddress = 0;
            Context->State.State = Context->SurpriseRemoved
                ? OpenAapTransportUnavailable
                : OpenAapTransportDisconnected;
            Context->State.InMtu = 0;
            Context->State.OutMtu = 0;
            Context->State.ReceiveBacklogBytes = 0;
        } else {
            Context->State.State = Context->SurpriseRemoved
                ? OpenAapTransportUnavailable
                : OpenAapTransportStopping;
        }
    }
    Context->State.LastNtStatus = Status;
    CloseContext->Status = Status;
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
}

static NTSTATUS OpenAapResetAndPublishOwnedCloseRequest(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _Inout_ POPENAAP_CLOSE_REQUEST_CONTEXT CloseContext)
{
    WDF_REQUEST_REUSE_PARAMS reuseParams;
    NTSTATUS publishedStatus;
    NTSTATUS reuseStatus;
    KIRQL oldIrql;

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->CloseRequest != Request ||
        !OpenAapAsyncCloseReuseBarrierSatisfied(
            Context->CloseAttemptCompleted ? 1ul : 0ul,
            Context->CloseCompletionSignaled ? 1ul : 0ul,
            Context->CloseWaiterCount,
            Context->CloseRequestReuseClaimed ? 1ul : 0ul)) {
        NT_ASSERT(FALSE);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return STATUS_INVALID_DEVICE_STATE;
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);

    WDF_REQUEST_REUSE_PARAMS_INIT(
        &reuseParams, WDF_REQUEST_REUSE_NO_FLAGS, STATUS_SUCCESS);
    reuseStatus = WdfRequestReuse(Request, &reuseParams);
    publishedStatus = (NTSTATUS)OpenAapAsyncClosePublishedStatus(
        (long)CloseContext->Status,
        (long)reuseStatus,
        NT_SUCCESS(reuseStatus) ? 1ul : 0ul);

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->CloseRequest != Request ||
        !OpenAapAsyncCloseReuseBarrierSatisfied(
            Context->CloseAttemptCompleted ? 1ul : 0ul,
            Context->CloseCompletionSignaled ? 1ul : 0ul,
            Context->CloseWaiterCount,
            Context->CloseRequestReuseClaimed ? 1ul : 0ul)) {
        NT_ASSERT(FALSE);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        return STATUS_INVALID_DEVICE_STATE;
    }
    Context->CloseRequestReady = OpenAapAsyncCloseRequestReadyAfterReset(
        NT_SUCCESS(reuseStatus) ? 1ul : 0ul) != 0;
    if (!NT_SUCCESS(reuseStatus)) {
        Context->State.LastNtStatus = publishedStatus;
        CloseContext->Status = publishedStatus;
    }
    Context->CloseInFlight = FALSE;
    if (OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger) &&
        OpenAapAsyncLedgerIsConsistent(&Context->AsyncLedger) &&
        Context->ChannelHandle == NULL && !Context->PowerStopping &&
        !Context->SurpriseRemoved) {
        // D0Entry can race the lower completion and temporarily publish Stopping. The final
        // reusable-idle transition owns the terminal normalization for that exact close.
        Context->State.State = Context->RemoteAddressReady
            ? OpenAapTransportDisconnected
            : OpenAapTransportUnavailable;
        Context->State.LastNtStatus = CloseContext->Status;
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    return reuseStatus;
}

static VOID OpenAapCompleteOwnedCloseAttempt(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _Inout_ POPENAAP_CLOSE_REQUEST_CONTEXT CloseContext,
    _In_ NTSTATUS Status)
{
    BOOLEAN resetRequest = FALSE;
    KIRQL oldIrql;

    OpenAapFinishOwnedClose(Context, CloseContext, Status);
    (VOID)OpenAapReleaseCloseOperation(Context);

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    Context->CloseAttemptCompleted = TRUE;
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    KeSetEvent(&CloseContext->Done, IO_NO_INCREMENT, FALSE);
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->CloseRequest == Request) {
        Context->CloseCompletionSignaled = TRUE;
        if (OpenAapAsyncCloseCanClaimReuse(
                Context->CloseAttemptCompleted ? 1ul : 0ul,
                Context->CloseCompletionSignaled ? 1ul : 0ul,
                Context->CloseWaiterCount,
                Context->CloseRequestReuseClaimed ? 1ul : 0ul)) {
            Context->CloseRequestReuseClaimed = TRUE;
            resetRequest = TRUE;
        }
    } else {
        NT_ASSERT(FALSE);
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    if (resetRequest) {
        (VOID)OpenAapResetAndPublishOwnedCloseRequest(Context, Request, CloseContext);
    }
}

static NTSTATUS OpenAapReleaseOwnedCloseWaiter(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_ ULONGLONG Generation,
    _Out_ NTSTATUS *AttemptStatus)
{
    POPENAAP_CLOSE_REQUEST_CONTEXT closeContext =
        OpenAapGetCloseRequestContext(Request);
    BOOLEAN resetRequest = FALSE;
    BOOLEAN validWaiter = FALSE;
    NTSTATUS resetStatus = STATUS_SUCCESS;
    KIRQL oldIrql;

    *AttemptStatus = STATUS_RETRY;
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->CloseRequest == Request && OpenAapAsyncCloseWaiterMatches(
            Generation, closeContext->Generation, Context->CloseWaiterCount)) {
        *AttemptStatus = closeContext->Status;
        --Context->CloseWaiterCount;
        validWaiter = TRUE;
        if (OpenAapAsyncCloseCanClaimReuse(
                Context->CloseAttemptCompleted ? 1ul : 0ul,
                Context->CloseCompletionSignaled ? 1ul : 0ul,
                Context->CloseWaiterCount,
                Context->CloseRequestReuseClaimed ? 1ul : 0ul)) {
            Context->CloseRequestReuseClaimed = TRUE;
            resetRequest = TRUE;
        }
    } else {
        NT_ASSERT(FALSE);
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);

    if (resetRequest) {
        resetStatus = OpenAapResetAndPublishOwnedCloseRequest(
            Context, Request, closeContext);
    }
    WdfObjectDereference(Request);
    if (!validWaiter) {
        return STATUS_RETRY;
    }
    return NT_SUCCESS(resetStatus) ? STATUS_SUCCESS : resetStatus;
}

static VOID OpenAapOwnedCloseCompletion(
    _In_ WDFREQUEST Request,
    _In_ WDFIOTARGET Target,
    _In_ PWDF_REQUEST_COMPLETION_PARAMS Params,
    _In_ WDFCONTEXT CompletionContext)
{
    POPENAAP_CLOSE_REQUEST_CONTEXT closeContext =
        (POPENAAP_CLOSE_REQUEST_CONTEXT)CompletionContext;
    POPENAAP_DEVICE_CONTEXT deviceContext = closeContext->DeviceContext;

    UNREFERENCED_PARAMETER(Target);
    OpenAapCompleteOwnedCloseAttempt(
        deviceContext, Request, closeContext, Params->IoStatus.Status);
}

static NTSTATUS OpenAapStartOwnedClose(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _Out_opt_ WDFREQUEST *WaitRequest,
    _Out_opt_ ULONGLONG *WaitGeneration)
{
    POPENAAP_CLOSE_REQUEST_CONTEXT closeContext;
    struct _BRB_L2CA_CLOSE_CHANNEL *closeChannel;
    WDF_REQUEST_SEND_OPTIONS sendOptions;
    WDFMEMORY_OFFSET brbOffset;
    WDFREQUEST request = NULL;
    BTH_ADDR remoteAddress;
    L2CAP_CHANNEL_HANDLE channelHandle;
    ULONGLONG generation;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    if (WaitRequest != NULL) {
        *WaitRequest = NULL;
    }
    if (WaitGeneration != NULL) {
        *WaitGeneration = 0;
    }
    if ((WaitRequest == NULL) != (WaitGeneration == NULL)) {
        return STATUS_INVALID_PARAMETER;
    }
    if (!ExAcquireRundownProtection(&Context->SubmitRundown)) {
        return STATUS_DEVICE_REMOVED;
    }

    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    if (Context->SurpriseRemoved) {
        status = STATUS_DEVICE_REMOVED;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return status;
    }
    if (Context->CloseInFlight) {
        if (Context->CloseRequestReuseClaimed) {
            status = STATUS_RETRY;
            Context->State.LastNtStatus = status;
            OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
            ExReleaseRundownProtection(&Context->SubmitRundown);
            return status;
        }
        status = STATUS_PENDING;
        if (WaitRequest != NULL) {
            NT_ASSERT(Context->CloseRequest != NULL);
            if (Context->CloseWaiterCount == ~0ul) {
                status = STATUS_QUOTA_EXCEEDED;
                Context->State.LastNtStatus = status;
            } else {
                closeContext = OpenAapGetCloseRequestContext(Context->CloseRequest);
                ++Context->CloseWaiterCount;
                WdfObjectReference(Context->CloseRequest);
                *WaitRequest = Context->CloseRequest;
                *WaitGeneration = closeContext->Generation;
            }
        }
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return status;
    }
    if (Context->ChannelHandle == NULL) {
        Context->ChannelRemoteAddress = 0;
        if (Context->State.State != OpenAapTransportUnavailable) {
            Context->State.State = OpenAapTransportDisconnected;
        }
        Context->State.InMtu = 0;
        Context->State.OutMtu = 0;
        Context->State.ReceiveBacklogBytes = 0;
        Context->State.LastNtStatus = STATUS_SUCCESS;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        OpenAapCancelCommittedTransfers(Context);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return STATUS_SUCCESS;
    }
    if (Context->CloseRequest == NULL || !Context->CloseRequestReady) {
        status = STATUS_DEVICE_NOT_READY;
        Context->State.State = OpenAapTransportStopping;
        Context->State.LastNtStatus = status;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return status;
    }
    if (WaitRequest != NULL && Context->CloseWaiterCount == ~0ul) {
        status = STATUS_QUOTA_EXCEEDED;
        Context->State.LastNtStatus = status;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return status;
    }
    if (!OpenAapReserveCloseOperationLocked(Context)) {
        status = InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0
            ? STATUS_DEVICE_REMOVED
            : STATUS_DEVICE_BUSY;
        Context->State.LastNtStatus = status;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        ExReleaseRundownProtection(&Context->SubmitRundown);
        return status;
    }

    channelHandle = Context->ChannelHandle;
    remoteAddress = Context->ChannelRemoteAddress;
    generation = ++Context->State.ConnectionGeneration;
    request = Context->CloseRequest;
    closeContext = OpenAapGetCloseRequestContext(request);
    closeContext->DeviceContext = Context;
    closeContext->RemoteAddress = remoteAddress;
    closeContext->ChannelHandle = channelHandle;
    closeContext->Generation = generation;
    closeContext->Status = STATUS_PENDING;
    InterlockedExchange(&closeContext->LowerSendCommitted, 0);
    KeClearEvent(&closeContext->Done);
    Context->CloseInFlight = TRUE;
    Context->CloseRequestReady = FALSE;
    Context->CloseAttemptCompleted = FALSE;
    Context->CloseCompletionSignaled = FALSE;
    Context->CloseRequestReuseClaimed = FALSE;
    if (WaitRequest != NULL) {
        ++Context->CloseWaiterCount;
        WdfObjectReference(request);
        *WaitRequest = request;
        *WaitGeneration = generation;
    }
    Context->State.State = OpenAapTransportStopping;
    Context->State.LastNtStatus = STATUS_PENDING;
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
    OpenAapCancelCommittedTransfers(Context);

    RtlZeroMemory(&closeContext->Brb, sizeof(closeContext->Brb));
    Context->ProfileInterface.BthInitializeBrb(
        &closeContext->Brb, BRB_L2CA_CLOSE_CHANNEL);
    closeChannel = &closeContext->Brb.BrbL2caCloseChannel;
    closeChannel->BtAddress = remoteAddress;
    closeChannel->ChannelHandle = channelHandle;

    brbOffset.BufferOffset = 0;
    brbOffset.BufferLength = sizeof(*closeChannel);
    status = WdfIoTargetFormatRequestForInternalIoctlOthers(
        Context->IoTarget,
        request,
        IOCTL_INTERNAL_BTH_SUBMIT_BRB,
        closeContext->BrbMemory,
        &brbOffset,
        NULL,
        NULL,
        NULL,
        NULL);
    if (!NT_SUCCESS(status)) {
        goto SendFailed;
    }
    WdfRequestSetCompletionRoutine(
        request, OpenAapOwnedCloseCompletion, closeContext);
    WDF_REQUEST_SEND_OPTIONS_INIT(
        &sendOptions, WDF_REQUEST_SEND_OPTION_TIMEOUT);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(
        &sendOptions, WDF_REL_TIMEOUT_IN_MS(OPENAAP_CLOSE_TIMEOUT_MS));
    KeAcquireSpinLock(&Context->SubmitGateLock, &submitIrql);
    if (InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0) {
        status = STATUS_DEVICE_REMOVED;
    } else {
        KeAcquireSpinLock(&Context->StateLock, &oldIrql);
        InterlockedExchange(&closeContext->LowerSendCommitted, 1);
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        if (!WdfRequestSend(request, Context->IoTarget, &sendOptions)) {
            status = WdfRequestGetStatus(request);
            KeAcquireSpinLock(&Context->StateLock, &oldIrql);
            InterlockedExchange(&closeContext->LowerSendCommitted, 0);
            KeReleaseSpinLock(&Context->StateLock, oldIrql);
        } else {
            // Completion may have executed synchronously and owns the close ledger.
            status = STATUS_PENDING;
        }
    }
    KeReleaseSpinLock(&Context->SubmitGateLock, submitIrql);
    if (status != STATUS_PENDING) {
        goto SendFailed;
    }
    ExReleaseRundownProtection(&Context->SubmitRundown);
    return STATUS_PENDING;

SendFailed:
    OpenAapCompleteOwnedCloseAttempt(Context, request, closeContext, status);
    if (WaitRequest != NULL && *WaitRequest != NULL) {
        NTSTATUS attemptStatus;
        const NTSTATUS releaseStatus = OpenAapReleaseOwnedCloseWaiter(
            Context, *WaitRequest, *WaitGeneration, &attemptStatus);
        if (!NT_SUCCESS(releaseStatus)) {
            status = releaseStatus;
        }
        *WaitRequest = NULL;
        *WaitGeneration = 0;
    }
    ExReleaseRundownProtection(&Context->SubmitRundown);
    return status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportPrepareRemote(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    BTH_DEVICE_INFO remoteInfo;
    WDF_MEMORY_DESCRIPTOR outputDescriptor;
    WDF_REQUEST_SEND_OPTIONS options;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    if (!Context->ProfileInterfaceAcquired) {
        return STATUS_DEVICE_NOT_READY;
    }
    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    if (Context->ChannelHandle != NULL) {
        Context->State.State = OpenAapTransportStopping;
        Context->State.LastNtStatus = STATUS_DEVICE_BUSY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_DEVICE_BUSY;
    }
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);

    RtlZeroMemory(&remoteInfo, sizeof(remoteInfo));
    WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(&outputDescriptor, &remoteInfo, sizeof(remoteInfo));
    WDF_REQUEST_SEND_OPTIONS_INIT(&options, WDF_REQUEST_SEND_OPTION_SYNCHRONOUS);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(
        &options, WDF_REL_TIMEOUT_IN_MS(OPENAAP_REMOTE_INFO_TIMEOUT_MS));
    status = WdfIoTargetSendInternalIoctlSynchronously(
        Context->IoTarget,
        NULL,
        IOCTL_INTERNAL_BTHENUM_GET_DEVINFO,
        NULL,
        &outputDescriptor,
        &options,
        NULL);
    if (NT_SUCCESS(status) &&
        (((remoteInfo.flags & BDIF_ADDRESS) == 0) || remoteInfo.address == 0)) {
        status = STATUS_DEVICE_DATA_ERROR;
    }

    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    Context->State.LastNtStatus = status;
    if (Context->ChannelHandle != NULL) {
        Context->State.State = OpenAapTransportStopping;
        Context->State.LastNtStatus = STATUS_DEVICE_BUSY;
        status = STATUS_DEVICE_BUSY;
    } else if (NT_SUCCESS(status) && !Context->SurpriseRemoved) {
        Context->RemoteAddress = remoteInfo.address;
        Context->RemoteAddressReady = TRUE;
        Context->State.RemoteBluetoothAddress = remoteInfo.address;
        Context->State.State = OpenAapTransportDisconnected;
    } else {
        Context->RemoteAddress = 0;
        Context->RemoteAddressReady = FALSE;
        Context->State.RemoteBluetoothAddress = 0;
        Context->State.State = OpenAapTransportUnavailable;
    }
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
    return status;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartConnect(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    struct _BRB_L2CA_OPEN_CHANNEL *openChannel;
    ULONGLONG now;
    ULONGLONG elapsed;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    if (Context->SurpriseRemoved || Context->PowerStopping ||
        !Context->ProfileInterfaceAcquired ||
        !Context->RemoteAddressReady ||
        !OpenAapAsyncCloseResourceAllowsChannel(
            Context->CloseRequest != NULL ? 1ul : 0ul,
            Context->CloseRequestReady ? 1ul : 0ul,
            Context->CloseInFlight ? 1ul : 0ul)) {
        Context->State.LastNtStatus = STATUS_DEVICE_NOT_READY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_DEVICE_NOT_READY;
    }
    if (Context->State.State == OpenAapTransportConnected &&
        Context->ChannelHandle != NULL) {
        Context->State.LastNtStatus = STATUS_SUCCESS;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_SUCCESS;
    }
    if (Context->ChannelHandle != NULL || Context->CloseInFlight ||
        Context->State.State == OpenAapTransportConnecting ||
        Context->State.State == OpenAapTransportStopping) {
        Context->State.State = Context->ChannelHandle != NULL
            ? OpenAapTransportStopping
            : Context->State.State;
        Context->State.LastNtStatus = STATUS_DEVICE_BUSY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_DEVICE_BUSY;
    }

    now = KeQueryInterruptTime();
    if (Context->ConnectLastRefill == 0) {
        Context->ConnectCredits = OPENAAP_CONNECT_TOKEN_CAPACITY;
    } else {
        elapsed = now - Context->ConnectLastRefill;
        if (elapsed >= OPENAAP_CONNECT_WINDOW_100NS) {
            Context->ConnectCredits = OPENAAP_CONNECT_TOKEN_CAPACITY;
        } else {
            Context->ConnectCredits = min(
                OPENAAP_CONNECT_TOKEN_CAPACITY,
                Context->ConnectCredits +
                    elapsed * OPENAAP_CONNECT_ATTEMPTS_PER_WINDOW);
        }
    }
    Context->ConnectLastRefill = now;
    if (now < Context->NextConnectAllowed) {
        Context->State.LastNtStatus = STATUS_RETRY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_RETRY;
    }
    if (Context->ConnectCredits < OPENAAP_CONNECT_TOKEN_COST) {
        Context->State.LastNtStatus = STATUS_QUOTA_EXCEEDED;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_QUOTA_EXCEEDED;
    }
    requestContext->AsyncOperation = OpenAapAsyncConnect;
    requestContext->OperationGeneration = ++Context->State.ConnectionGeneration;
    requestContext->OperationRemoteAddress = Context->RemoteAddress;
    requestContext->OperationChannelHandle = NULL;
    if (!OpenAapReserveRequestOperationLocked(
            Context, Request, OpenAapAsyncConnect)) {
        requestContext->AsyncOperation = OpenAapAsyncNone;
        Context->State.LastNtStatus =
            InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0
                ? STATUS_DEVICE_REMOVED
                : STATUS_DEVICE_BUSY;
        status = Context->State.LastNtStatus;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return status;
    }
    Context->ConnectCredits -= OPENAAP_CONNECT_TOKEN_COST;
    Context->State.State = OpenAapTransportConnecting;
    Context->State.InMtu = 0;
    Context->State.OutMtu = 0;
    Context->State.ReceiveBacklogBytes = 0;
    Context->State.LastNtStatus = STATUS_PENDING;
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);

    RtlZeroMemory(&requestContext->Brb, sizeof(requestContext->Brb));
    Context->ProfileInterface.BthInitializeBrb(
        &requestContext->Brb, BRB_L2CA_OPEN_CHANNEL);
    openChannel = &requestContext->Brb.BrbL2caOpenChannel;
    openChannel->Psm = OPENAAP_AAP_PSM;
    openChannel->ChannelFlags = CF_ROLE_EITHER;
    openChannel->BtAddress = requestContext->OperationRemoteAddress;
    openChannel->ConfigOut.Flags = CFG_MTU;
    openChannel->ConfigOut.Mtu.Min = L2CAP_MIN_MTU;
    openChannel->ConfigOut.Mtu.Max = (USHORT)OPENAAP_MAX_SDU_BYTES;
    openChannel->ConfigOut.Mtu.Preferred = L2CAP_DEFAULT_MTU;
    openChannel->ConfigIn.Flags = CFG_MTU;
    openChannel->ConfigIn.Mtu.Min = L2CAP_MIN_MTU;
    openChannel->ConfigIn.Mtu.Max = (USHORT)OPENAAP_MAX_SDU_BYTES;
    openChannel->ConfigIn.Mtu.Preferred = L2CAP_DEFAULT_MTU;
    openChannel->CallbackFlags = CALLBACK_DISCONNECT | CALLBACK_RECV_PACKET;
    openChannel->Callback = OpenAapTransportIndicationCallback;
    openChannel->CallbackContext = Context;
    openChannel->ReferenceObject = WdfDeviceWdmGetDeviceObject(Context->Device);
    openChannel->IncomingQueueDepth = OPENAAP_INCOMING_QUEUE_DEPTH;

    status = OpenAapSendRequestBrbAsync(
        Context,
        Request,
        sizeof(*openChannel),
        OPENAAP_CONNECT_TIMEOUT_MS,
        OpenAapConnectCompletion);
    if (status == STATUS_PENDING) {
        return status;
    }

    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    if (Context->State.ConnectionGeneration == requestContext->OperationGeneration &&
        Context->State.State == OpenAapTransportConnecting) {
        Context->State.State = Context->SurpriseRemoved
            ? OpenAapTransportUnavailable
            : OpenAapTransportDisconnected;
        Context->State.LastNtStatus = status;
        if (status != STATUS_CANCELLED && status != STATUS_DEVICE_REMOVED) {
            OpenAapRecordConnectFailureLocked(Context);
        }
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    (VOID)OpenAapReleaseRequestOperation(
        Context, Request, OpenAapAsyncConnect);
    requestContext->AsyncOperation = OpenAapAsyncNone;
    return status;
}

static VOID OpenAapConnectCompletion(
    _In_ WDFREQUEST Request,
    _In_ WDFIOTARGET Target,
    _In_ PWDF_REQUEST_COMPLETION_PARAMS Params,
    _In_ WDFCONTEXT CompletionContext)
{
    POPENAAP_REQUEST_CONTEXT requestContext =
        (POPENAAP_REQUEST_CONTEXT)CompletionContext;
    POPENAAP_DEVICE_CONTEXT context = requestContext->DeviceContext;
    struct _BRB_L2CA_OPEN_CHANNEL *openChannel =
        &requestContext->Brb.BrbL2caOpenChannel;
    BOOLEAN accepted = FALSE;
    BOOLEAN adoptedForClose = FALSE;
    BOOLEAN stopRequested;
    KIRQL oldIrql;
    NTSTATUS status = Params->IoStatus.Status;

    UNREFERENCED_PARAMETER(Target);
    stopRequested =
        InterlockedCompareExchange(&requestContext->StopRequested, 0, 0) != 0;
    if (NT_SUCCESS(status) &&
        (openChannel->ChannelHandle == NULL ||
            openChannel->InResults.Params.Mtu == 0 ||
            openChannel->OutResults.Params.Mtu == 0 ||
            openChannel->InResults.Params.Mtu > OPENAAP_MAX_SDU_BYTES ||
            openChannel->OutResults.Params.Mtu > OPENAAP_MAX_SDU_BYTES)) {
        status = STATUS_DEVICE_DATA_ERROR;
    }

    KeAcquireSpinLock(&context->StateLock, &oldIrql);
    if (NT_SUCCESS(status) && !stopRequested && !context->SurpriseRemoved &&
        context->State.ConnectionGeneration == requestContext->OperationGeneration &&
        context->State.State == OpenAapTransportConnecting) {
        context->ChannelHandle = openChannel->ChannelHandle;
        context->ChannelRemoteAddress = requestContext->OperationRemoteAddress;
        context->State.State = OpenAapTransportConnected;
        context->State.InMtu = openChannel->InResults.Params.Mtu;
        context->State.OutMtu = openChannel->OutResults.Params.Mtu;
        context->State.LastNtStatus = STATUS_SUCCESS;
        context->ConsecutiveConnectFailures = 0;
        context->NextConnectAllowed = 0;
        accepted = TRUE;
    } else {
        if (NT_SUCCESS(status)) {
            status = stopRequested ? STATUS_CANCELLED : STATUS_DEVICE_NOT_CONNECTED;
        }
        if (openChannel->ChannelHandle != NULL && !context->SurpriseRemoved &&
            context->ChannelHandle == NULL) {
            context->ChannelHandle = openChannel->ChannelHandle;
            context->ChannelRemoteAddress = requestContext->OperationRemoteAddress;
            context->State.State = OpenAapTransportStopping;
            adoptedForClose = TRUE;
        } else if (context->State.ConnectionGeneration ==
                requestContext->OperationGeneration &&
            context->State.State == OpenAapTransportConnecting) {
            context->State.State = context->SurpriseRemoved
                ? OpenAapTransportUnavailable
                : OpenAapTransportDisconnected;
        }
        context->State.LastNtStatus = status;
        if (status != STATUS_CANCELLED && status != STATUS_DEVICE_REMOVED) {
            OpenAapRecordConnectFailureLocked(context);
        }
    }
    KeReleaseSpinLock(&context->StateLock, oldIrql);

    (VOID)OpenAapReleaseRequestOperation(
        context, Request, OpenAapAsyncConnect);
    requestContext->AsyncOperation = OpenAapAsyncNone;
    if (!accepted && adoptedForClose) {
        // The close request, BRB memory, and timer were prepared before any channel could be
        // accepted, so a stale connect can start rundown directly from its completion path.
        (VOID)OpenAapStartOwnedClose(context, NULL, NULL);
    }
    WdfRequestComplete(Request, accepted ? STATUS_SUCCESS : status);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS OpenAapTransportDisconnect(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    LARGE_INTEGER timeout;
    WDFREQUEST closeRequest = NULL;
    POPENAAP_CLOSE_REQUEST_CONTEXT closeContext;
    ULONGLONG attemptGeneration;
    KIRQL oldIrql;
    NTSTATUS attemptStatus;
    NTSTATUS releaseStatus;
    NTSTATUS waitStatus;
    NTSTATUS status;

    // Entry requires PASSIVE_LEVEL; keep this routine resident across spin-lock sections.
    status = OpenAapStartOwnedClose(Context, &closeRequest, &attemptGeneration);
    if (status != STATUS_PENDING) {
        return status;
    }
    NT_ASSERT(closeRequest != NULL);
    if (closeRequest == NULL) {
        return STATUS_INVALID_DEVICE_STATE;
    }
    closeContext = OpenAapGetCloseRequestContext(closeRequest);

    timeout.QuadPart = -((LONGLONG)(OPENAAP_CLOSE_TIMEOUT_MS + 500u) *
        (LONGLONG)OPENAAP_100NS_PER_MILLISECOND);
    waitStatus = KeWaitForSingleObject(
        &closeContext->Done, Executive, KernelMode, FALSE, &timeout);
    if (waitStatus == STATUS_TIMEOUT) {
        (VOID)WdfRequestCancelSentRequest(closeRequest);
        timeout.QuadPart = -((LONGLONG)500u *
            (LONGLONG)OPENAAP_100NS_PER_MILLISECOND);
        waitStatus = KeWaitForSingleObject(
            &closeContext->Done, Executive, KernelMode, FALSE, &timeout);
    }
    if (waitStatus != STATUS_SUCCESS) {
        status = waitStatus == STATUS_TIMEOUT ? STATUS_IO_TIMEOUT : waitStatus;
        KeAcquireSpinLock(&Context->StateLock, &oldIrql);
        if (Context->CloseInFlight && Context->CloseRequest == closeRequest) {
            Context->State.LastNtStatus = status;
        }
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
    }
    releaseStatus = OpenAapReleaseOwnedCloseWaiter(
        Context, closeRequest, attemptGeneration, &attemptStatus);
    if (!NT_SUCCESS(releaseStatus)) {
        status = releaseStatus;
    } else if (waitStatus == STATUS_SUCCESS) {
        status = attemptStatus;
    }
    return status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportFinalizeRemoval(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    LARGE_INTEGER waitTimeout;
    LARGE_INTEGER retryDelay;
    BOOLEAN operationsQuiescent;
    BOOLEAN channelPresent;
    BOOLEAN closeInFlight;
    BOOLEAN surpriseRemoved;
    KIRQL oldIrql;

    // Entry requires PASSIVE_LEVEL; keep this routine resident across spin-lock sections.
    waitTimeout.QuadPart = -((LONGLONG)OPENAAP_FINAL_RUNDOWN_WAIT_MS *
        (LONGLONG)OPENAAP_100NS_PER_MILLISECOND);
    retryDelay.QuadPart = -((LONGLONG)OPENAAP_FINAL_RUNDOWN_RETRY_MS *
        (LONGLONG)OPENAAP_100NS_PER_MILLISECOND);

    // Returning from orderly removal while BthPort still owns a channel callback can turn a
    // later indication into a device-context use-after-free. This is intentionally fail-safe:
    // ordinary D0/file cleanup remains bounded, but final PnP removal does not outlive a BRB.
    for (;;) {
        KeAcquireSpinLock(&Context->StateLock, &oldIrql);
        surpriseRemoved = Context->SurpriseRemoved;
        KeReleaseSpinLock(&Context->StateLock, oldIrql);
        if (!surpriseRemoved) {
            OpenAapCancelCommittedTransfers(Context);
        }

        KeAcquireSpinLock(&Context->StateLock, &oldIrql);
        channelPresent = Context->ChannelHandle != NULL;
        closeInFlight = Context->CloseInFlight;
        surpriseRemoved = Context->SurpriseRemoved;
        operationsQuiescent =
            OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger) &&
            OpenAapAsyncLedgerIsConsistent(&Context->AsyncLedger) &&
            Context->ActiveConnectRequest == NULL &&
            Context->ActiveReadRequest == NULL &&
            Context->ActiveWriteRequest == NULL &&
            Context->CloseWaiterCount == 0 &&
            !closeInFlight;
        KeReleaseSpinLock(&Context->StateLock, oldIrql);

        if (operationsQuiescent && !channelPresent) {
            // A stale connect completion can publish a channel immediately before releasing its
            // ledger slot. Recheck the complete predicate before returning from final rundown.
            KeAcquireSpinLock(&Context->StateLock, &oldIrql);
            channelPresent = Context->ChannelHandle != NULL;
            operationsQuiescent =
                OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger) &&
                OpenAapAsyncLedgerIsConsistent(&Context->AsyncLedger) &&
                Context->ActiveConnectRequest == NULL &&
                Context->ActiveReadRequest == NULL &&
                Context->ActiveWriteRequest == NULL &&
                Context->CloseWaiterCount == 0 &&
                !Context->CloseInFlight;
            KeReleaseSpinLock(&Context->StateLock, oldIrql);
            if (operationsQuiescent && !channelPresent) {
                return;
            }
            continue;
        }

        if (channelPresent && !surpriseRemoved) {
            // This also joins an already-owned close. A pre-send setup failure leaves the
            // channel published, so the next iteration retries instead of pretending it closed.
            (VOID)OpenAapTransportDisconnect(Context);
        } else {
            (VOID)KeWaitForSingleObject(
                &Context->AsyncOperationsDrained,
                Executive,
                KernelMode,
                FALSE,
                &waitTimeout);
        }

        // The drained event is signalled while no ledger entry exists. Delay before retrying
        // so an allocation/format failure cannot turn final removal into a hot loop.
        (VOID)KeDelayExecutionThread(KernelMode, FALSE, &retryDelay);
    }
}

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartDisconnect(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request)
{
    NTSTATUS status;

    UNREFERENCED_PARAMETER(Request);
    status = OpenAapStartOwnedClose(Context, NULL, NULL);
    return status == STATUS_PENDING ? STATUS_SUCCESS : status;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartReadSdu(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _Inout_ OPENAAP_FRAME_V2 *Frame,
    _In_ ULONG BufferCapacity,
    _In_ ULONGLONG ExpectedGeneration,
    _In_ ULONGLONG RequestId)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    struct _BRB_L2CA_ACL_TRANSFER *transfer;
    ULONG inMtu;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    if (Frame == NULL || BufferCapacity == 0 ||
        BufferCapacity > OPENAAP_MAX_SDU_BYTES || ExpectedGeneration == 0 ||
        RequestId == 0) {
        return STATUS_INVALID_BUFFER_SIZE;
    }
    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    if (Context->SurpriseRemoved || Context->PowerStopping ||
        Context->State.State != OpenAapTransportConnected ||
        Context->ChannelHandle == NULL) {
        Context->State.LastNtStatus = STATUS_DEVICE_NOT_CONNECTED;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_DEVICE_NOT_CONNECTED;
    }
    if (Context->State.ConnectionGeneration != ExpectedGeneration) {
        Context->State.LastNtStatus = STATUS_RETRY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_RETRY;
    }
    inMtu = Context->State.InMtu;
    if (inMtu == 0 || BufferCapacity < inMtu) {
        Context->State.LastNtStatus = STATUS_BUFFER_TOO_SMALL;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_BUFFER_TOO_SMALL;
    }
    requestContext->AsyncOperation = OpenAapAsyncRead;
    requestContext->OperationGeneration = Context->State.ConnectionGeneration;
    requestContext->OperationChannelHandle = Context->ChannelHandle;
    requestContext->OperationRemoteAddress = Context->ChannelRemoteAddress;
    requestContext->OutputFrame = Frame;
    requestContext->PayloadCapacity = inMtu;
    requestContext->PayloadLength = 0;
    requestContext->OperationRequestId = RequestId;
    if (!OpenAapReserveRequestOperationLocked(
            Context, Request, OpenAapAsyncRead)) {
        requestContext->AsyncOperation = OpenAapAsyncNone;
        status = InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0
            ? STATUS_DEVICE_REMOVED
            : STATUS_DEVICE_BUSY;
        Context->State.LastNtStatus = status;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return status;
    }
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);

    RtlZeroMemory(&requestContext->Brb, sizeof(requestContext->Brb));
    Context->ProfileInterface.BthInitializeBrb(
        &requestContext->Brb, BRB_L2CA_ACL_TRANSFER);
    transfer = &requestContext->Brb.BrbL2caAclTransfer;
    transfer->BtAddress = requestContext->OperationRemoteAddress;
    transfer->ChannelHandle = requestContext->OperationChannelHandle;
    transfer->TransferFlags = ACL_TRANSFER_DIRECTION_IN | ACL_SHORT_TRANSFER_OK;
    transfer->BufferSize = inMtu;
    transfer->Buffer = Frame->Payload;
    transfer->BufferMDL = NULL;

    status = OpenAapSendRequestBrbAsync(
        Context,
        Request,
        sizeof(*transfer),
        0,
        OpenAapReadCompletion);
    if (status != STATUS_PENDING) {
        (VOID)OpenAapRecordTransferResult(
            Context,
            requestContext->OperationGeneration,
            requestContext->OperationChannelHandle,
            status,
            0,
            TRUE);
        (VOID)OpenAapReleaseRequestOperation(
            Context, Request, OpenAapAsyncRead);
        requestContext->AsyncOperation = OpenAapAsyncNone;
    }
    return status;
}

static VOID OpenAapReadCompletion(
    _In_ WDFREQUEST Request,
    _In_ WDFIOTARGET Target,
    _In_ PWDF_REQUEST_COMPLETION_PARAMS Params,
    _In_ WDFCONTEXT CompletionContext)
{
    POPENAAP_REQUEST_CONTEXT requestContext =
        (POPENAAP_REQUEST_CONTEXT)CompletionContext;
    POPENAAP_DEVICE_CONTEXT deviceContext = requestContext->DeviceContext;
    struct _BRB_L2CA_ACL_TRANSFER *transfer =
        &requestContext->Brb.BrbL2caAclTransfer;
    BOOLEAN closeAfterDrain = FALSE;
    ULONG bytesRead = 0;
    ULONG_PTR completionBytes = 0;
    KIRQL oldIrql;
    NTSTATUS status = Params->IoStatus.Status;

    UNREFERENCED_PARAMETER(Target);
    if (NT_SUCCESS(status)) {
        if (transfer->BufferSize > requestContext->PayloadCapacity ||
            transfer->BufferSize > OPENAAP_MAX_SDU_BYTES) {
            status = STATUS_DEVICE_DATA_ERROR;
        } else {
            bytesRead = transfer->BufferSize;
        }
    }
    if (!OpenAapRecordTransferResult(
        deviceContext,
        requestContext->OperationGeneration,
        requestContext->OperationChannelHandle,
        status,
        bytesRead,
        TRUE) && NT_SUCCESS(status)) {
        status = STATUS_RETRY;
        bytesRead = 0;
    }
    if (NT_SUCCESS(status)) {
        requestContext->OutputFrame->Size = OPENAAP_FRAME_V2_HEADER_SIZE + bytesRead;
        requestContext->OutputFrame->AbiMajor = OPENAAP_ABI_MAJOR;
        requestContext->OutputFrame->AbiMinor = OPENAAP_ABI_MINOR;
        requestContext->OutputFrame->PayloadLength = bytesRead;
        requestContext->OutputFrame->RequestId = requestContext->OperationRequestId;
        requestContext->OutputFrame->ConnectionGeneration =
            requestContext->OperationGeneration;
        completionBytes = requestContext->OutputFrame->Size;
    }

    KeAcquireSpinLock(&deviceContext->StateLock, &oldIrql);
    if (deviceContext->CloseAfterReadDrain) {
        if (deviceContext->SurpriseRemoved) {
            deviceContext->CloseAfterReadDrain = FALSE;
        } else if (!deviceContext->PowerStopping) {
            deviceContext->CloseAfterReadDrain = FALSE;
            closeAfterDrain = deviceContext->ChannelHandle != NULL &&
                !deviceContext->CloseInFlight;
        }
    }
    KeReleaseSpinLock(&deviceContext->StateLock, oldIrql);
    (VOID)OpenAapReleaseRequestOperation(
        deviceContext, Request, OpenAapAsyncRead);
    requestContext->AsyncOperation = OpenAapAsyncNone;
    if (closeAfterDrain) {
        (VOID)OpenAapStartOwnedClose(deviceContext, NULL, NULL);
    }
    if (NT_SUCCESS(status)) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, completionBytes);
    } else {
        WdfRequestComplete(Request, status);
    }
}

_IRQL_requires_max_(DISPATCH_LEVEL)
NTSTATUS OpenAapTransportStartWriteSdu(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ WDFREQUEST Request,
    _In_reads_bytes_(BufferBytes) const UCHAR *Buffer,
    _In_ ULONG BufferBytes,
    _In_ ULONGLONG ExpectedGeneration,
    _In_ ULONGLONG RequestId)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    struct _BRB_L2CA_ACL_TRANSFER *transfer;
    ULONG outMtu;
    ULONGLONG now;
    ULONGLONG elapsed;
    ULONGLONG sduCost;
    ULONGLONG byteCost;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    if (Buffer == NULL || BufferBytes == 0 || BufferBytes > OPENAAP_MAX_SDU_BYTES ||
        ExpectedGeneration == 0 || RequestId == 0) {
        return STATUS_INVALID_BUFFER_SIZE;
    }
    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    if (Context->SurpriseRemoved || Context->PowerStopping ||
        Context->State.State != OpenAapTransportConnected ||
        Context->ChannelHandle == NULL) {
        Context->State.LastNtStatus = STATUS_DEVICE_NOT_CONNECTED;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_DEVICE_NOT_CONNECTED;
    }
    if (Context->State.ConnectionGeneration != ExpectedGeneration) {
        Context->State.LastNtStatus = STATUS_RETRY;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_RETRY;
    }
    requestContext->AsyncOperation = OpenAapAsyncWrite;
    requestContext->OperationGeneration = Context->State.ConnectionGeneration;
    requestContext->OperationChannelHandle = Context->ChannelHandle;
    requestContext->OperationRemoteAddress = Context->ChannelRemoteAddress;
    requestContext->PayloadLength = BufferBytes;
    requestContext->OperationRequestId = RequestId;
    outMtu = Context->State.OutMtu;
    if (BufferBytes > outMtu) {
        Context->State.LastNtStatus = STATUS_INVALID_BUFFER_SIZE;
        requestContext->AsyncOperation = OpenAapAsyncNone;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_INVALID_BUFFER_SIZE;
    }
    now = KeQueryInterruptTime();
    if (Context->OutboundLastRefill == 0) {
        Context->OutboundSduCredits =
            OPENAAP_OUTBOUND_SDU_CAPACITY * OPENAAP_TOKEN_SCALE;
        Context->OutboundByteCredits =
            OPENAAP_OUTBOUND_BYTE_CAPACITY * OPENAAP_TOKEN_SCALE;
    } else {
        elapsed = now - Context->OutboundLastRefill;
        if (elapsed >= OPENAAP_OUTBOUND_FULL_REFILL_100NS) {
            Context->OutboundSduCredits =
                OPENAAP_OUTBOUND_SDU_CAPACITY * OPENAAP_TOKEN_SCALE;
            Context->OutboundByteCredits =
                OPENAAP_OUTBOUND_BYTE_CAPACITY * OPENAAP_TOKEN_SCALE;
        } else {
            Context->OutboundSduCredits = min(
                OPENAAP_OUTBOUND_SDU_CAPACITY * OPENAAP_TOKEN_SCALE,
                Context->OutboundSduCredits +
                    elapsed * OPENAAP_OUTBOUND_SDU_REFILL_PER_SECOND);
            Context->OutboundByteCredits = min(
                OPENAAP_OUTBOUND_BYTE_CAPACITY * OPENAAP_TOKEN_SCALE,
                Context->OutboundByteCredits +
                    elapsed * OPENAAP_OUTBOUND_BYTE_REFILL_PER_SECOND);
        }
    }
    Context->OutboundLastRefill = now;
    sduCost = OPENAAP_TOKEN_SCALE;
    byteCost = (ULONGLONG)BufferBytes * OPENAAP_TOKEN_SCALE;
    if (Context->OutboundSduCredits < sduCost ||
        Context->OutboundByteCredits < byteCost) {
        Context->State.LastNtStatus = STATUS_QUOTA_EXCEEDED;
        requestContext->AsyncOperation = OpenAapAsyncNone;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return STATUS_QUOTA_EXCEEDED;
    }
    if (!OpenAapReserveRequestOperationLocked(
            Context, Request, OpenAapAsyncWrite)) {
        requestContext->AsyncOperation = OpenAapAsyncNone;
        status = InterlockedCompareExchange(&Context->SubmissionClosed, 0, 0) != 0
            ? STATUS_DEVICE_REMOVED
            : STATUS_DEVICE_BUSY;
        Context->State.LastNtStatus = status;
        OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);
        return status;
    }
    Context->OutboundSduCredits -= sduCost;
    Context->OutboundByteCredits -= byteCost;
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);

    RtlZeroMemory(&requestContext->Brb, sizeof(requestContext->Brb));
    Context->ProfileInterface.BthInitializeBrb(
        &requestContext->Brb, BRB_L2CA_ACL_TRANSFER);
    transfer = &requestContext->Brb.BrbL2caAclTransfer;
    transfer->BtAddress = requestContext->OperationRemoteAddress;
    transfer->ChannelHandle = requestContext->OperationChannelHandle;
    transfer->TransferFlags = ACL_TRANSFER_DIRECTION_OUT;
    transfer->BufferSize = BufferBytes;
    transfer->Buffer = (PVOID)Buffer;
    transfer->BufferMDL = NULL;

    status = OpenAapSendRequestBrbAsync(
        Context,
        Request,
        sizeof(*transfer),
        OPENAAP_WRITE_SEND_TIMEOUT_MS,
        OpenAapWriteCompletion);
    if (status != STATUS_PENDING) {
        (VOID)OpenAapRecordTransferResult(
            Context,
            requestContext->OperationGeneration,
            requestContext->OperationChannelHandle,
            status,
            0,
            FALSE);
        (VOID)OpenAapReleaseRequestOperation(
            Context, Request, OpenAapAsyncWrite);
        requestContext->AsyncOperation = OpenAapAsyncNone;
    }
    return status;
}

static VOID OpenAapWriteCompletion(
    _In_ WDFREQUEST Request,
    _In_ WDFIOTARGET Target,
    _In_ PWDF_REQUEST_COMPLETION_PARAMS Params,
    _In_ WDFCONTEXT CompletionContext)
{
    POPENAAP_REQUEST_CONTEXT requestContext =
        (POPENAAP_REQUEST_CONTEXT)CompletionContext;
    POPENAAP_DEVICE_CONTEXT deviceContext = requestContext->DeviceContext;
    struct _BRB_L2CA_ACL_TRANSFER *transfer =
        &requestContext->Brb.BrbL2caAclTransfer;
    NTSTATUS status = Params->IoStatus.Status;

    UNREFERENCED_PARAMETER(Target);
    if (NT_SUCCESS(status) &&
        transfer->BufferSize != requestContext->PayloadLength) {
        status = STATUS_DEVICE_DATA_ERROR;
    }
    if (!OpenAapRecordTransferResult(
        deviceContext,
        requestContext->OperationGeneration,
        requestContext->OperationChannelHandle,
        status,
        NT_SUCCESS(status) ? requestContext->PayloadLength : 0,
        FALSE) && NT_SUCCESS(status)) {
        status = STATUS_RETRY;
    }
    (VOID)OpenAapReleaseRequestOperation(
        deviceContext, Request, OpenAapAsyncWrite);
    requestContext->AsyncOperation = OpenAapAsyncNone;
    WdfRequestComplete(Request, status);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportMarkSurpriseRemoved(_Inout_ POPENAAP_DEVICE_CONTEXT Context)
{
    BOOLEAN completeRundown = FALSE;
    KIRQL oldIrql;
    KIRQL submitIrql;

    // Entry requires PASSIVE_LEVEL; keep this routine resident across spin-lock sections.
    InterlockedExchange(&Context->SubmissionClosed, 1);
    OpenAapAcquireSessionGate(Context, &submitIrql, &oldIrql);
    Context->SurpriseRemoved = TRUE;
    Context->PowerStopping = TRUE;
    OpenAapAsyncLedgerCloseSubmissions(&Context->AsyncLedger);
    if (!Context->SubmitRundownCompleted) {
        Context->SubmitRundownCompleted = TRUE;
        completeRundown = TRUE;
    }
    Context->ChannelHandle = NULL;
    Context->ChannelRemoteAddress = 0;
    Context->RemoteAddressReady = FALSE;
    Context->State.State = OpenAapTransportUnavailable;
    Context->State.InMtu = 0;
    Context->State.OutMtu = 0;
    Context->State.ReceiveBacklogBytes = 0;
    Context->State.LastNtStatus = STATUS_DEVICE_REMOVED;
    ++Context->State.ConnectionGeneration;
    OpenAapReleaseSessionGate(Context, submitIrql, oldIrql);

    if (completeRundown) {
        ExRundownCompleted(&Context->SubmitRundown);
        ExWaitForRundownProtectionRelease(&Context->SubmitRundown);
    }
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID OpenAapTransportReleaseInterface(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ BOOLEAN FinalDestroy)
{
    BTH_PROFILE_DRIVER_INTERFACE profileInterface;
    unsigned long activeRequestSlotPresent;
    BOOLEAN canRelease;
    BOOLEAN operationsQuiescent;
    KIRQL oldIrql;

    RtlZeroMemory(&profileInterface, sizeof(profileInterface));
    KeAcquireSpinLock(&Context->StateLock, &oldIrql);
    activeRequestSlotPresent =
        Context->ActiveConnectRequest != NULL ||
        Context->ActiveReadRequest != NULL ||
        Context->ActiveWriteRequest != NULL ||
        Context->CloseWaiterCount != 0;
    operationsQuiescent = OpenAapAsyncLedgerIsDrained(&Context->AsyncLedger) &&
        OpenAapAsyncLedgerIsConsistent(&Context->AsyncLedger) &&
        activeRequestSlotPresent == 0 && !Context->CloseInFlight;
    NT_ASSERT(!FinalDestroy || operationsQuiescent);
    NT_ASSERT(!FinalDestroy || Context->ChannelHandle == NULL);
    canRelease = OpenAapAsyncLedgerCanReleaseInterface(
        &Context->AsyncLedger,
        Context->CloseInFlight ? 1ul : 0ul,
        Context->ChannelHandle != NULL ? 1ul : 0ul,
        activeRequestSlotPresent) != 0;
    if (FinalDestroy && (!operationsQuiescent || Context->ChannelHandle != NULL)) {
        // Keep the release gate fail-closed in free builds where NT_ASSERT is compiled out.
        canRelease = FALSE;
    }
    Context->InterfaceReleasePending = !canRelease;
    if (canRelease && Context->ProfileInterfaceAcquired) {
        Context->ProfileInterfaceAcquired = FALSE;
        Context->InterfaceReleasePending = FALSE;
        profileInterface = Context->ProfileInterface;
        RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
    }
    KeReleaseSpinLock(&Context->StateLock, oldIrql);
    if (!canRelease) {
        // Keep the queried interface alive while either a BRB or its callback-bearing
        // channel can still reference BthPort. Device destroy retries after child teardown.
        return;
    }
    if (profileInterface.Interface.InterfaceDereference != NULL) {
        profileInterface.Interface.InterfaceDereference(
            profileInterface.Interface.Context);
    }
}
