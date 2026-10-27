#include "Driver.h"

#ifdef ALLOC_PRAGMA
#pragma alloc_text(INIT, DriverEntry)
#endif

#define OPENAAP_MAX_PENDING_METADATA 4u
#define OPENAAP_MAX_PENDING_CONTROLS 1u
#define OPENAAP_MAX_PENDING_READS 1u
#define OPENAAP_MAX_PENDING_WRITES 1u
#define OPENAAP_MAX_PRESENTED_REQUESTS                                                    \
    (OPENAAP_MAX_PENDING_METADATA + OPENAAP_MAX_PENDING_CONTROLS +                       \
        OPENAAP_MAX_PENDING_READS + OPENAAP_MAX_PENDING_WRITES)

static OPENAAP_ADMISSION_CLASS OpenAapClassifyRequest(_In_ ULONG IoControlCode)
{
    switch (IoControlCode) {
    case IOCTL_OPENAAP_GET_ABI_CAPS:
    case IOCTL_OPENAAP_GET_STATE:
        return OpenAapAdmissionMetadata;
    case IOCTL_OPENAAP_READ_SDU:
        return OpenAapAdmissionRead;
    case IOCTL_OPENAAP_WRITE_SDU:
        return OpenAapAdmissionWrite;
    default:
        return OpenAapAdmissionControl;
    }
}

static PULONG OpenAapAdmissionCounterLocked(
    _Inout_ POPENAAP_DEVICE_CONTEXT Context,
    _In_ OPENAAP_ADMISSION_CLASS AdmissionClass,
    _Out_ PULONG Limit)
{
    switch (AdmissionClass) {
    case OpenAapAdmissionMetadata:
        *Limit = OPENAAP_MAX_PENDING_METADATA;
        return &Context->PendingMetadata;
    case OpenAapAdmissionControl:
        *Limit = OPENAAP_MAX_PENDING_CONTROLS;
        return &Context->PendingControls;
    case OpenAapAdmissionRead:
        *Limit = OPENAAP_MAX_PENDING_READS;
        return &Context->PendingReads;
    case OpenAapAdmissionWrite:
        *Limit = OPENAAP_MAX_PENDING_WRITES;
        return &Context->PendingWrites;
    default:
        *Limit = 0;
        return NULL;
    }
}

static NTSTATUS OpenAapAcquireAdmission(
    _In_ WDFDEVICE Device,
    _In_ WDFREQUEST Request,
    _In_ OPENAAP_ADMISSION_CLASS AdmissionClass)
{
    POPENAAP_DEVICE_CONTEXT deviceContext = OpenAapGetDeviceContext(Device);
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    PULONG counter;
    ULONG limit;
    KIRQL oldIrql;
    NTSTATUS status = STATUS_DEVICE_BUSY;

    requestContext->DeviceContext = NULL;
    requestContext->AdmissionClass = OpenAapAdmissionNone;
    InterlockedExchange(&requestContext->AdmissionHeld, 0);
    InterlockedExchange(&requestContext->StopRequested, 0);
    requestContext->AsyncOperation = OpenAapAsyncNone;
    requestContext->LedgerOperation = OpenAapAsyncNone;
    InterlockedExchange(&requestContext->AsyncLedgerHeld, 0);
    InterlockedExchange(&requestContext->LowerSendCommitted, 0);
    requestContext->BrbMemory = NULL;
    RtlZeroMemory(&requestContext->Brb, sizeof(requestContext->Brb));
    requestContext->OperationGeneration = 0;
    requestContext->OperationRemoteAddress = 0;
    requestContext->OperationChannelHandle = NULL;
    requestContext->OutputFrame = NULL;
    requestContext->PayloadCapacity = 0;
    requestContext->PayloadLength = 0;
    requestContext->OperationRequestId = 0;
    requestContext->OriginalStatus = STATUS_SUCCESS;

    WdfObjectReference(Device);
    KeAcquireSpinLock(&deviceContext->AdmissionLock, &oldIrql);
    counter = OpenAapAdmissionCounterLocked(deviceContext, AdmissionClass, &limit);
    if (counter != NULL && *counter < limit) {
        ++(*counter);
        requestContext->DeviceContext = deviceContext;
        requestContext->AdmissionClass = AdmissionClass;
        InterlockedExchange(&requestContext->AdmissionHeld, 1);
        status = STATUS_SUCCESS;
    }
    KeReleaseSpinLock(&deviceContext->AdmissionLock, oldIrql);
    if (!NT_SUCCESS(status)) {
        WdfObjectDereference(Device);
    }
    return status;
}

static VOID OpenAapReleaseAdmission(_In_ WDFREQUEST Request)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    POPENAAP_DEVICE_CONTEXT deviceContext;
    PULONG counter;
    ULONG limit;
    KIRQL oldIrql;

    if (InterlockedCompareExchange(&requestContext->AdmissionHeld, 0, 1) != 1) {
        return;
    }
    deviceContext = requestContext->DeviceContext;
    NT_ASSERT(deviceContext != NULL);
    if (deviceContext == NULL) {
        return;
    }

    KeAcquireSpinLock(&deviceContext->AdmissionLock, &oldIrql);
    counter = OpenAapAdmissionCounterLocked(
        deviceContext, requestContext->AdmissionClass, &limit);
    UNREFERENCED_PARAMETER(limit);
    NT_ASSERT(counter != NULL && *counter != 0);
    if (counter != NULL && *counter != 0) {
        --(*counter);
    }
    requestContext->AdmissionClass = OpenAapAdmissionNone;
    requestContext->DeviceContext = NULL;
    KeReleaseSpinLock(&deviceContext->AdmissionLock, oldIrql);
    WdfObjectDereference(deviceContext->Device);
}

static BOOLEAN OpenAapReservedFieldsAreZero(_In_reads_(Count) const ULONG *Values, _In_ ULONG Count)
{
    ULONG index;
    for (index = 0; index < Count; ++index) {
        if (Values[index] != 0) {
            return FALSE;
        }
    }
    return TRUE;
}

static NTSTATUS OpenAapValidateControl(
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _Outptr_ const OPENAAP_CONTROL_V1 **Control)
{
    OPENAAP_CONTROL_V1 *control = NULL;
    size_t actualInputSize = 0;
    NTSTATUS status;

    if (InputBufferLength != sizeof(OPENAAP_CONTROL_V1)) {
        return STATUS_INVALID_PARAMETER;
    }
    status = WdfRequestRetrieveInputBuffer(
        Request, sizeof(OPENAAP_CONTROL_V1), (PVOID *)&control, &actualInputSize);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    if (actualInputSize != InputBufferLength || control->Size != sizeof(*control) ||
        control->AbiMajor != OPENAAP_ABI_MAJOR ||
        control->AbiMinor > OPENAAP_ABI_MINOR || control->Flags != 0 ||
        !OpenAapReservedFieldsAreZero(control->Reserved, RTL_NUMBER_OF(control->Reserved))) {
        return STATUS_INVALID_PARAMETER;
    }
    *Control = control;
    return STATUS_SUCCESS;
}

static NTSTATUS OpenAapValidateFrameV1(
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _Outptr_ const OPENAAP_FRAME_V1 **Frame)
{
    OPENAAP_FRAME_V1 *frame = NULL;
    size_t actualInputSize = 0;
    NTSTATUS status;

    if (InputBufferLength < OPENAAP_FRAME_V1_HEADER_SIZE ||
        InputBufferLength > OPENAAP_FRAME_V1_HEADER_SIZE + OPENAAP_MAX_SDU_BYTES) {
        return STATUS_INVALID_PARAMETER;
    }
    status = WdfRequestRetrieveInputBuffer(
        Request, OPENAAP_FRAME_V1_HEADER_SIZE, (PVOID *)&frame, &actualInputSize);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    if (actualInputSize != InputBufferLength || frame->AbiMajor != OPENAAP_ABI_MAJOR ||
        frame->AbiMinor > OPENAAP_ABI_MINOR || frame->Flags != 0 ||
        frame->PayloadLength > OPENAAP_MAX_SDU_BYTES ||
        frame->Size != OPENAAP_FRAME_V1_HEADER_SIZE + frame->PayloadLength ||
        frame->Size != InputBufferLength ||
        !OpenAapReservedFieldsAreZero(frame->Reserved, RTL_NUMBER_OF(frame->Reserved))) {
        return STATUS_INVALID_PARAMETER;
    }
    *Frame = frame;
    return STATUS_SUCCESS;
}

static NTSTATUS OpenAapValidateStreamRequestV2(
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _Outptr_ const OPENAAP_STREAM_REQUEST_V2 **StreamRequest)
{
    OPENAAP_STREAM_REQUEST_V2 *streamRequest = NULL;
    size_t actualInputSize = 0;
    NTSTATUS status;

    if (InputBufferLength != sizeof(OPENAAP_STREAM_REQUEST_V2)) {
        return STATUS_INVALID_PARAMETER;
    }
    status = WdfRequestRetrieveInputBuffer(
        Request, sizeof(OPENAAP_STREAM_REQUEST_V2), (PVOID *)&streamRequest, &actualInputSize);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    if (actualInputSize != InputBufferLength ||
        streamRequest->Size != sizeof(*streamRequest) ||
        streamRequest->AbiMajor != OPENAAP_ABI_MAJOR ||
        streamRequest->AbiMinor < OPENAAP_STREAM_GENERATION_ABI_MINOR ||
        streamRequest->AbiMinor > OPENAAP_ABI_MINOR || streamRequest->Flags != 0 ||
        streamRequest->Reserved0 != 0 || streamRequest->ExpectedGeneration == 0 ||
        streamRequest->RequestId == 0 ||
        !OpenAapReservedFieldsAreZero(
            streamRequest->Reserved, RTL_NUMBER_OF(streamRequest->Reserved))) {
        return STATUS_INVALID_PARAMETER;
    }
    *StreamRequest = streamRequest;
    return STATUS_SUCCESS;
}

static NTSTATUS OpenAapValidateFrameV2(
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _Outptr_ const OPENAAP_FRAME_V2 **Frame)
{
    OPENAAP_FRAME_V2 *frame = NULL;
    size_t actualInputSize = 0;
    NTSTATUS status;

    if (InputBufferLength <= OPENAAP_FRAME_V2_HEADER_SIZE ||
        InputBufferLength > OPENAAP_FRAME_V2_HEADER_SIZE + OPENAAP_MAX_SDU_BYTES) {
        return STATUS_INVALID_PARAMETER;
    }
    status = WdfRequestRetrieveInputBuffer(
        Request, OPENAAP_FRAME_V2_HEADER_SIZE + 1u, (PVOID *)&frame, &actualInputSize);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    if (actualInputSize != InputBufferLength || frame->AbiMajor != OPENAAP_ABI_MAJOR ||
        frame->AbiMinor < OPENAAP_STREAM_GENERATION_ABI_MINOR ||
        frame->AbiMinor > OPENAAP_ABI_MINOR || frame->Flags != 0 ||
        frame->PayloadLength == 0 || frame->PayloadLength > OPENAAP_MAX_SDU_BYTES ||
        frame->Size != OPENAAP_FRAME_V2_HEADER_SIZE + frame->PayloadLength ||
        frame->Size != InputBufferLength || frame->RequestId == 0 ||
        frame->ConnectionGeneration == 0 ||
        !OpenAapReservedFieldsAreZero(frame->Reserved, RTL_NUMBER_OF(frame->Reserved))) {
        return STATUS_INVALID_PARAMETER;
    }
    *Frame = frame;
    return STATUS_SUCCESS;
}

static VOID OpenAapCompleteCaps(
    _In_ WDFREQUEST Request, _In_ size_t InputBufferLength, _In_ size_t OutputBufferLength)
{
    OPENAAP_ABI_CAPS_V1 *caps = NULL;
    size_t outputSize = 0;
    NTSTATUS status;

    if (InputBufferLength != 0) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }
    if (OutputBufferLength < sizeof(OPENAAP_ABI_CAPS_V1)) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    status = WdfRequestRetrieveOutputBuffer(
        Request, sizeof(OPENAAP_ABI_CAPS_V1), (PVOID *)&caps, &outputSize);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }

    if (caps == NULL || outputSize < sizeof(*caps)) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    RtlZeroMemory(caps, sizeof(*caps));
    caps->Size = sizeof(*caps);
    caps->AbiMajor = OPENAAP_ABI_MAJOR;
    caps->AbiMinor = OPENAAP_ABI_MINOR;
    caps->MaxSduBytes = OPENAAP_MAX_SDU_BYTES;
    caps->MaxPendingReads = 1;
    caps->MaxPendingWrites = 1;
    caps->MaxReceiveBacklogBytes = OPENAAP_MAX_SDU_BYTES * 4u;
    caps->FeatureFlags =
        OPENAAP_FEATURE_STREAM_V1 | OPENAAP_FEATURE_STREAM_GENERATION_V2;
    WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, sizeof(*caps));
}

static VOID OpenAapCompleteState(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _In_ size_t OutputBufferLength)
{
    OPENAAP_STATE_V1 *output = NULL;
    POPENAAP_DEVICE_CONTEXT context;
    size_t outputSize = 0;
    KIRQL oldIrql;
    NTSTATUS status;

    if (InputBufferLength != 0) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }
    if (OutputBufferLength < sizeof(OPENAAP_STATE_V1)) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    status = WdfRequestRetrieveOutputBuffer(
        Request, sizeof(OPENAAP_STATE_V1), (PVOID *)&output, &outputSize);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }

    if (output == NULL || outputSize < sizeof(*output)) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    context = OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    KeAcquireSpinLock(&context->StateLock, &oldIrql);
    RtlCopyMemory(output, &context->State, sizeof(*output));
    KeReleaseSpinLock(&context->StateLock, oldIrql);
    WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, sizeof(*output));
}

static VOID OpenAapCompleteControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _In_ size_t OutputBufferLength,
    _In_ BOOLEAN Connect)
{
    const OPENAAP_CONTROL_V1 *control = NULL;
    POPENAAP_DEVICE_CONTEXT context;
    NTSTATUS status;

    if (OutputBufferLength != 0) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }
    status = OpenAapValidateControl(Request, InputBufferLength, &control);
    UNREFERENCED_PARAMETER(control);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    context = OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    status = Connect
        ? OpenAapTransportStartConnect(context, Request)
        : OpenAapTransportStartDisconnect(context, Request);
    if (status != STATUS_PENDING) {
        WdfRequestComplete(Request, status);
    }
}

static VOID OpenAapCompleteRead(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _In_ size_t OutputBufferLength)
{
    const OPENAAP_STREAM_REQUEST_V2 *streamRequest = NULL;
    OPENAAP_FRAME_V2 *frame = NULL;
    POPENAAP_DEVICE_CONTEXT context;
    ULONG payloadCapacity;
    ULONGLONG expectedGeneration;
    ULONGLONG requestId;
    size_t actualOutputSize = 0;
    NTSTATUS status;

    status = OpenAapValidateStreamRequestV2(
        Request, InputBufferLength, &streamRequest);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    // METHOD_BUFFERED aliases the input and output through one SystemBuffer. Preserve the V2
    // request fields before the output header is zeroed below.
    expectedGeneration = streamRequest->ExpectedGeneration;
    requestId = streamRequest->RequestId;
    if (OutputBufferLength <= OPENAAP_FRAME_V2_HEADER_SIZE) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    status = WdfRequestRetrieveOutputBuffer(
        Request,
        OPENAAP_FRAME_V2_HEADER_SIZE + 1u,
        (PVOID *)&frame,
        &actualOutputSize);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    if (frame == NULL || actualOutputSize <= OPENAAP_FRAME_V2_HEADER_SIZE) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    payloadCapacity = (ULONG)min(
        actualOutputSize - OPENAAP_FRAME_V2_HEADER_SIZE, OPENAAP_MAX_SDU_BYTES);
    if (payloadCapacity > OPENAAP_MAX_SDU_BYTES) {
        payloadCapacity = OPENAAP_MAX_SDU_BYTES;
    }

    RtlZeroMemory(frame, OPENAAP_FRAME_V2_HEADER_SIZE);
    context = OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    status = OpenAapTransportStartReadSdu(
        context,
        Request,
        frame,
        payloadCapacity,
        expectedGeneration,
        requestId);
    if (status != STATUS_PENDING) {
        WdfRequestComplete(Request, status);
    }
}

static VOID OpenAapCompleteWrite(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength,
    _In_ size_t OutputBufferLength)
{
    const OPENAAP_FRAME_V2 *frame = NULL;
    POPENAAP_DEVICE_CONTEXT context;
    NTSTATUS status;

    if (OutputBufferLength != 0) {
        WdfRequestComplete(Request, STATUS_INVALID_PARAMETER);
        return;
    }
    status = OpenAapValidateFrameV2(Request, InputBufferLength, &frame);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    context = OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    status = OpenAapTransportStartWriteSdu(
        context,
        Request,
        frame->Payload,
        frame->PayloadLength,
        frame->ConnectionGeneration,
        frame->RequestId);
    if (status != STATUS_PENDING) {
        WdfRequestComplete(Request, status);
    }
}

#if defined(OPENAAP_ENABLE_TEST_IOCTL)
static VOID OpenAapCompleteTestEcho(
    _In_ WDFREQUEST Request, _In_ size_t InputBufferLength, _In_ size_t OutputBufferLength)
{
    const OPENAAP_FRAME_V1 *frame = NULL;
    PVOID output = NULL;
    size_t actualOutputSize = 0;
    NTSTATUS status = OpenAapValidateFrameV1(Request, InputBufferLength, &frame);

    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    if (frame->Size > OutputBufferLength) {
        WdfRequestComplete(Request, STATUS_BUFFER_TOO_SMALL);
        return;
    }
    status = WdfRequestRetrieveOutputBuffer(
        Request, frame->Size, &output, &actualOutputSize);
    UNREFERENCED_PARAMETER(actualOutputSize);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    RtlMoveMemory(output, frame, frame->Size);
    WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, frame->Size);
}
#endif

NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, OpenAapEvtDeviceAdd);
    return WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, NULL);
}

NTSTATUS OpenAapEvtDeviceAdd(_In_ WDFDRIVER Driver, _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    WDF_PNPPOWER_EVENT_CALLBACKS powerCallbacks;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_OBJECT_ATTRIBUTES fileAttributes;
    WDF_OBJECT_ATTRIBUTES deviceAttributes;
    WDF_OBJECT_ATTRIBUTES requestAttributes;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDFDEVICE device = NULL;
    POPENAAP_DEVICE_CONTEXT context;
    NTSTATUS status;

    UNREFERENCED_PARAMETER(Driver);
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    WdfDeviceInitSetExclusive(DeviceInit, TRUE);

    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&powerCallbacks);
    powerCallbacks.EvtDeviceD0Entry = OpenAapEvtDeviceD0Entry;
    powerCallbacks.EvtDeviceD0Exit = OpenAapEvtDeviceD0Exit;
    powerCallbacks.EvtDeviceSelfManagedIoInit = OpenAapEvtDeviceSelfManagedIoInit;
    powerCallbacks.EvtDeviceSelfManagedIoCleanup = OpenAapEvtDeviceSelfManagedIoCleanup;
    powerCallbacks.EvtDeviceSurpriseRemoval = OpenAapEvtDeviceSurpriseRemoval;
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &powerCallbacks);

    WDF_FILEOBJECT_CONFIG_INIT(
        &fileConfig, OpenAapEvtDeviceFileCreate, WDF_NO_EVENT_CALLBACK, OpenAapEvtFileCleanup);
    WDF_OBJECT_ATTRIBUTES_INIT(&fileAttributes);
    fileAttributes.ExecutionLevel = WdfExecutionLevelPassive;
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, &fileAttributes);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&requestAttributes, OPENAAP_REQUEST_CONTEXT);
    requestAttributes.EvtCleanupCallback = OpenAapEvtRequestContextCleanup;
    WdfDeviceInitSetRequestAttributes(DeviceInit, &requestAttributes);
    WdfDeviceInitSetIoInCallerContextCallback(DeviceInit, OpenAapEvtIoInCallerContext);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, OPENAAP_DEVICE_CONTEXT);
    deviceAttributes.EvtCleanupCallback = OpenAapEvtDeviceContextCleanup;
    deviceAttributes.EvtDestroyCallback = OpenAapEvtDeviceContextDestroy;
    deviceAttributes.ExecutionLevel = WdfExecutionLevelPassive;
    deviceAttributes.SynchronizationScope = WdfSynchronizationScopeDevice;
    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    context = OpenAapGetDeviceContext(device);
    RtlZeroMemory(context, sizeof(*context));
    context->Device = device;
    context->IoTarget = WdfDeviceGetIoTarget(device);
    KeInitializeSpinLock(&context->StateLock);
    KeInitializeSpinLock(&context->AdmissionLock);
    KeInitializeSpinLock(&context->SubmitGateLock);
    ExInitializeRundownProtection(&context->SubmitRundown);
    KeInitializeEvent(&context->ActiveReadDone, NotificationEvent, TRUE);
    KeInitializeEvent(&context->AsyncOperationsDrained, NotificationEvent, TRUE);
    OpenAapAsyncLedgerInitialize(&context->AsyncLedger);
    context->State.Size = sizeof(context->State);
    context->State.AbiMajor = OPENAAP_ABI_MAJOR;
    context->State.AbiMinor = OPENAAP_ABI_MINOR;
    context->State.State = OpenAapTransportUnavailable;
    context->State.LastNtStatus = STATUS_DEVICE_NOT_READY;

    status = OpenAapTransportQueryInterface(context);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    status = OpenAapTransportInitializeRequests(context);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchParallel);
    queueConfig.EvtIoDeviceControl = OpenAapEvtIoDeviceControl;
    queueConfig.EvtIoStop = OpenAapEvtIoStop;
    queueConfig.EvtIoResume = OpenAapEvtIoResume;
    queueConfig.Settings.Parallel.NumberOfPresentedRequests =
        OPENAAP_MAX_PRESENTED_REQUESTS;
    status = WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, NULL);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    return WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_OPENAAP, NULL);
}

NTSTATUS OpenAapEvtDeviceD0Entry(
    _In_ WDFDEVICE Device, _In_ WDF_POWER_DEVICE_STATE PreviousState)
{
    POPENAAP_DEVICE_CONTEXT context;
    KIRQL oldIrql;
    KIRQL submitIrql;

    UNREFERENCED_PARAMETER(PreviousState);
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    context = OpenAapGetDeviceContext(Device);
    OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
    context->PowerStopping = FALSE;
    ++context->State.ConnectionGeneration;
    if (context->ChannelHandle != NULL ||
        !OpenAapAsyncCloseResourceAllowsChannel(
            context->CloseRequest != NULL ? 1ul : 0ul,
            context->CloseRequestReady ? 1ul : 0ul,
            context->CloseInFlight ? 1ul : 0ul) ||
        context->AsyncLedger.Total != 0) {
        context->State.State = OpenAapTransportStopping;
        context->State.LastNtStatus = STATUS_DEVICE_BUSY;
    } else {
        context->State.State = context->RemoteAddressReady
            ? OpenAapTransportDisconnected
            : OpenAapTransportUnavailable;
        context->State.LastNtStatus = context->RemoteAddressReady
            ? STATUS_SUCCESS
            : STATUS_DEVICE_NOT_READY;
    }
    OpenAapReleaseSessionGate(context, submitIrql, oldIrql);
    OpenAapTransportCancelActiveRead(context);
    return STATUS_SUCCESS;
}

NTSTATUS OpenAapEvtDeviceD0Exit(_In_ WDFDEVICE Device, _In_ WDF_POWER_DEVICE_STATE TargetState)
{
    POPENAAP_DEVICE_CONTEXT context;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    UNREFERENCED_PARAMETER(TargetState);
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    context = OpenAapGetDeviceContext(Device);
    OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
    context->PowerStopping = TRUE;
    ++context->State.ConnectionGeneration;
    context->State.State = context->SurpriseRemoved
        ? OpenAapTransportUnavailable
        : OpenAapTransportStopping;
    context->State.LastNtStatus = STATUS_PENDING;
    OpenAapReleaseSessionGate(context, submitIrql, oldIrql);

    status = OpenAapTransportDisconnect(context);
    OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
    context->State.LastNtStatus = status;
    OpenAapReleaseSessionGate(context, submitIrql, oldIrql);
    // A best-effort channel close must not make a system power transition fail. The async ledger
    // keeps the profile interface alive if BthPort completes a timed-out BRB after D0 exit.
    return STATUS_SUCCESS;
}

NTSTATUS OpenAapEvtDeviceSelfManagedIoInit(_In_ WDFDEVICE Device)
{
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    return OpenAapTransportPrepareRemote(OpenAapGetDeviceContext(Device));
}

VOID OpenAapEvtDeviceSelfManagedIoCleanup(_In_ WDFDEVICE Device)
{
    POPENAAP_DEVICE_CONTEXT context;
    KIRQL oldIrql;
    KIRQL submitIrql;
    NTSTATUS status;

    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    context = OpenAapGetDeviceContext(Device);
    OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
    context->PowerStopping = TRUE;
    ++context->State.ConnectionGeneration;
    context->State.State = context->SurpriseRemoved
        ? OpenAapTransportUnavailable
        : OpenAapTransportStopping;
    OpenAapReleaseSessionGate(context, submitIrql, oldIrql);
    status = OpenAapTransportDisconnect(context);
    OpenAapTransportFinalizeRemoval(context);
    OpenAapAcquireSessionGate(context, &submitIrql, &oldIrql);
    context->RemoteAddressReady = FALSE;
    context->RemoteAddress = 0;
    context->State.RemoteBluetoothAddress = 0;
    context->State.State = context->ChannelHandle != NULL
        ? OpenAapTransportStopping
        : OpenAapTransportUnavailable;
    context->State.LastNtStatus = status;
    OpenAapReleaseSessionGate(context, submitIrql, oldIrql);
}

VOID OpenAapEvtDeviceSurpriseRemoval(_In_ WDFDEVICE Device)
{
    OpenAapTransportMarkSurpriseRemoved(OpenAapGetDeviceContext(Device));
}

VOID OpenAapEvtDeviceFileCreate(
    _In_ WDFDEVICE Device, _In_ WDFREQUEST Request, _In_ WDFFILEOBJECT FileObject)
{
    PUNICODE_STRING fileName;

    UNREFERENCED_PARAMETER(Device);
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    fileName = WdfFileObjectGetFileName(FileObject);
    WdfRequestComplete(
        Request,
        fileName != NULL && fileName->Length != 0
            ? STATUS_OBJECT_NAME_INVALID
            : STATUS_SUCCESS);
}

VOID OpenAapEvtFileCleanup(_In_ WDFFILEOBJECT FileObject)
{
    POPENAAP_DEVICE_CONTEXT context;

    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    context = OpenAapGetDeviceContext(WdfFileObjectGetDevice(FileObject));
    (VOID)OpenAapTransportCleanupFile(context);
}

VOID OpenAapEvtDeviceContextCleanup(_In_ WDFOBJECT DeviceObject)
{
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    OpenAapTransportReleaseInterface(
        OpenAapGetDeviceContext((WDFDEVICE)DeviceObject), FALSE);
}

VOID OpenAapEvtDeviceContextDestroy(_In_ WDFOBJECT DeviceObject)
{
    // WDF entry is passive; callbacks remain resident when callees acquire spin locks.
    // Self-managed cleanup already performed the callback-bearing channel rundown.
    // Destroy is only the final assertion/dereference point after child teardown;
    // it must never manufacture quiescence by clearing a channel or ledger entry.
    OpenAapTransportReleaseInterface(
        OpenAapGetDeviceContext((WDFDEVICE)DeviceObject), TRUE);
}

VOID OpenAapEvtRequestContextCleanup(_In_ WDFOBJECT RequestObject)
{
    OpenAapTransportReleaseRequestLedger((WDFREQUEST)RequestObject);
    OpenAapReleaseAdmission((WDFREQUEST)RequestObject);
}

VOID OpenAapEvtIoInCallerContext(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request)
{
    WDF_REQUEST_PARAMETERS parameters;
    OPENAAP_ADMISSION_CLASS admissionClass = OpenAapAdmissionControl;
    NTSTATUS status;

    WDF_REQUEST_PARAMETERS_INIT(&parameters);
    WdfRequestGetParameters(Request, &parameters);
    if (parameters.Type != WdfRequestTypeDeviceControl) {
        WdfObjectReference(Request);
        status = WdfDeviceEnqueueRequest(Device, Request);
        if (!NT_SUCCESS(status)) {
            WdfRequestComplete(Request, status);
        }
        WdfObjectDereference(Request);
        return;
    }
    admissionClass = OpenAapClassifyRequest(
        parameters.Parameters.DeviceIoControl.IoControlCode);

    status = OpenAapAcquireAdmission(Device, Request, admissionClass);
    if (!NT_SUCCESS(status)) {
        WdfRequestComplete(Request, status);
        return;
    }
    WdfObjectReference(Request);
    status = WdfDeviceEnqueueRequest(Device, Request);
    if (!NT_SUCCESS(status)) {
        OpenAapReleaseAdmission(Request);
        WdfRequestComplete(Request, status);
    }
    WdfObjectDereference(Request);
}

VOID OpenAapEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode)
{
    switch (IoControlCode) {
    case IOCTL_OPENAAP_GET_ABI_CAPS:
        OpenAapCompleteCaps(Request, InputBufferLength, OutputBufferLength);
        return;
    case IOCTL_OPENAAP_GET_STATE:
        OpenAapCompleteState(Queue, Request, InputBufferLength, OutputBufferLength);
        return;
    case IOCTL_OPENAAP_CONNECT:
        OpenAapCompleteControl(
            Queue, Request, InputBufferLength, OutputBufferLength, TRUE);
        return;
    case IOCTL_OPENAAP_DISCONNECT:
        OpenAapCompleteControl(
            Queue, Request, InputBufferLength, OutputBufferLength, FALSE);
        return;
    case IOCTL_OPENAAP_READ_SDU:
        OpenAapCompleteRead(Queue, Request, InputBufferLength, OutputBufferLength);
        return;
    case IOCTL_OPENAAP_WRITE_SDU:
        OpenAapCompleteWrite(Queue, Request, InputBufferLength, OutputBufferLength);
        return;
#if defined(OPENAAP_ENABLE_TEST_IOCTL)
    case IOCTL_OPENAAP_TEST_ECHO:
        OpenAapCompleteTestEcho(Request, InputBufferLength, OutputBufferLength);
        return;
#endif
    default:
        WdfRequestComplete(Request, STATUS_INVALID_DEVICE_REQUEST);
        return;
    }
}

VOID OpenAapEvtIoStop(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ ULONG ActionFlags)
{
    POPENAAP_REQUEST_CONTEXT requestContext = OpenAapGetRequestContext(Request);
    POPENAAP_DEVICE_CONTEXT deviceContext =
        OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    KIRQL oldIrql;

    InterlockedExchange(&requestContext->StopRequested, 1);
    KeAcquireSpinLock(&deviceContext->StateLock, &oldIrql);
    deviceContext->PowerStopping = TRUE;
    KeReleaseSpinLock(&deviceContext->StateLock, oldIrql);
    if ((ActionFlags & WdfRequestStopActionPurge) != 0) {
        // A purged, forwarded request stays owned by its lower completion routine.
        (VOID)WdfRequestCancelSentRequest(Request);
        return;
    }
    if ((ActionFlags & WdfRequestStopActionSuspend) != 0) {
        // BthPort participates in this stack's Dx transition and every completion routine below is
        // safe outside D0. Do not make an intentionally unbounded idle READ gate system power.
        WdfRequestStopAcknowledge(Request, FALSE);
        return;
    }

    // Fail safe for any future stop reason while retaining completion ownership.
    WdfRequestStopAcknowledge(Request, FALSE);
}

VOID OpenAapEvtIoResume(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request)
{
    POPENAAP_DEVICE_CONTEXT context =
        OpenAapGetDeviceContext(WdfIoQueueGetDevice(Queue));
    BOOLEAN closeAfterDrain = FALSE;
    KIRQL oldIrql;

    // Requeue=FALSE leaves the request forwarded. BthPort resumes it with the stack; completion
    // generation checks reject any transfer that belonged to the pre-D0 session. If a power
    // transition was aborted, this is also the safe D0 point to finish a deferred file close.
    UNREFERENCED_PARAMETER(Request);
    KeAcquireSpinLock(&context->StateLock, &oldIrql);
    context->PowerStopping = FALSE;
    if (context->CloseAfterReadDrain) {
        context->CloseAfterReadDrain = FALSE;
        closeAfterDrain = !context->SurpriseRemoved &&
            context->ChannelHandle != NULL && !context->CloseInFlight;
    }
    KeReleaseSpinLock(&context->StateLock, oldIrql);
    if (closeAfterDrain) {
        (VOID)OpenAapTransportStartDisconnect(context, Request);
    }
}
