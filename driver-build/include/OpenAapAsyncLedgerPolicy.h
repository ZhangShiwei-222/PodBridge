#ifndef OPENAAP_ASYNC_LEDGER_POLICY_H
#define OPENAAP_ASYNC_LEDGER_POLICY_H

/*
 * Pure state-transition policy for the OpenAAP transport's asynchronous BRBs.
 *
 * The kernel owns synchronization and the drained event.  Callers must hold
 * their ledger lock while invoking these helpers and translate a transition
 * from Total == 0 to Total != 0 (or back) into the corresponding event change.
 * This header intentionally has no Windows or WDK dependency so the exact
 * policy used by the driver can also be exercised by deterministic user-mode
 * tests.
 */

#if defined(_MSC_VER)
#define OPENAAP_ASYNC_LEDGER_INLINE static __inline
#else
#define OPENAAP_ASYNC_LEDGER_INLINE static inline
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef enum _OPENAAP_ASYNC_LEDGER_OPERATION {
    OpenAapAsyncLedgerConnect = 0,
    OpenAapAsyncLedgerRead = 1,
    OpenAapAsyncLedgerWrite = 2,
    OpenAapAsyncLedgerClose = 3,
    OpenAapAsyncLedgerOperationCount = 4
} OPENAAP_ASYNC_LEDGER_OPERATION;

typedef enum _OPENAAP_ASYNC_LEDGER_RESULT {
    OpenAapAsyncLedgerApplied = 0,
    OpenAapAsyncLedgerClosed = 1,
    OpenAapAsyncLedgerInvalidOperation = 2,
    OpenAapAsyncLedgerOverflow = 3,
    OpenAapAsyncLedgerUnderflow = 4
} OPENAAP_ASYNC_LEDGER_RESULT;

typedef struct _OPENAAP_ASYNC_LEDGER_POLICY {
    unsigned long ConnectCount;
    unsigned long ReadCount;
    unsigned long WriteCount;
    unsigned long CloseCount;
    unsigned long Total;
    unsigned long Accepting;
} OPENAAP_ASYNC_LEDGER_POLICY;

OPENAAP_ASYNC_LEDGER_INLINE unsigned long *OpenAapAsyncLedgerCounter(
    OPENAAP_ASYNC_LEDGER_POLICY *ledger,
    OPENAAP_ASYNC_LEDGER_OPERATION operation)
{
    if (ledger == 0) {
        return 0;
    }

    switch (operation) {
    case OpenAapAsyncLedgerConnect:
        return &ledger->ConnectCount;
    case OpenAapAsyncLedgerRead:
        return &ledger->ReadCount;
    case OpenAapAsyncLedgerWrite:
        return &ledger->WriteCount;
    case OpenAapAsyncLedgerClose:
        return &ledger->CloseCount;
    default:
        return 0;
    }
}

OPENAAP_ASYNC_LEDGER_INLINE void OpenAapAsyncLedgerInitialize(
    OPENAAP_ASYNC_LEDGER_POLICY *ledger)
{
    if (ledger == 0) {
        return;
    }

    ledger->ConnectCount = 0;
    ledger->ReadCount = 0;
    ledger->WriteCount = 0;
    ledger->CloseCount = 0;
    ledger->Total = 0;
    ledger->Accepting = 1;
}

/* Irreversible for one device-context lifetime. */
OPENAAP_ASYNC_LEDGER_INLINE void OpenAapAsyncLedgerCloseSubmissions(
    OPENAAP_ASYNC_LEDGER_POLICY *ledger)
{
    if (ledger != 0) {
        ledger->Accepting = 0;
    }
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncLedgerIsAccepting(
    const OPENAAP_ASYNC_LEDGER_POLICY *ledger)
{
    /* Any unexpected value fails closed. */
    return ledger != 0 && ledger->Accepting == 1;
}

OPENAAP_ASYNC_LEDGER_INLINE OPENAAP_ASYNC_LEDGER_RESULT
OpenAapAsyncLedgerTryAcquire(
    OPENAAP_ASYNC_LEDGER_POLICY *ledger,
    OPENAAP_ASYNC_LEDGER_OPERATION operation)
{
    unsigned long *counter;
    const unsigned long maximum = ~0UL;

    if (!OpenAapAsyncLedgerIsAccepting(ledger)) {
        return OpenAapAsyncLedgerClosed;
    }

    counter = OpenAapAsyncLedgerCounter(ledger, operation);
    if (counter == 0) {
        return OpenAapAsyncLedgerInvalidOperation;
    }
    if (*counter == maximum || ledger->Total == maximum) {
        return OpenAapAsyncLedgerOverflow;
    }

    ++(*counter);
    ++ledger->Total;
    return OpenAapAsyncLedgerApplied;
}

OPENAAP_ASYNC_LEDGER_INLINE OPENAAP_ASYNC_LEDGER_RESULT
OpenAapAsyncLedgerRelease(
    OPENAAP_ASYNC_LEDGER_POLICY *ledger,
    OPENAAP_ASYNC_LEDGER_OPERATION operation)
{
    unsigned long *counter = OpenAapAsyncLedgerCounter(ledger, operation);

    if (counter == 0) {
        return OpenAapAsyncLedgerInvalidOperation;
    }
    if (*counter == 0 || ledger->Total == 0) {
        /* Preserve the state so a duplicate completion cannot wrap a count. */
        return OpenAapAsyncLedgerUnderflow;
    }

    --(*counter);
    --ledger->Total;
    return OpenAapAsyncLedgerApplied;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncLedgerIsConsistent(
    const OPENAAP_ASYNC_LEDGER_POLICY *ledger)
{
    unsigned long remaining;

    if (ledger == 0) {
        return 0;
    }

    remaining = ledger->Total;
    if (ledger->ConnectCount > remaining) {
        return 0;
    }
    remaining -= ledger->ConnectCount;
    if (ledger->ReadCount > remaining) {
        return 0;
    }
    remaining -= ledger->ReadCount;
    if (ledger->WriteCount > remaining) {
        return 0;
    }
    remaining -= ledger->WriteCount;
    if (ledger->CloseCount > remaining) {
        return 0;
    }
    remaining -= ledger->CloseCount;
    return remaining == 0;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncLedgerIsDrained(
    const OPENAAP_ASYNC_LEDGER_POLICY *ledger)
{
    return ledger != 0 && ledger->Total == 0 &&
        ledger->ConnectCount == 0 && ledger->ReadCount == 0 &&
        ledger->WriteCount == 0 && ledger->CloseCount == 0;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncLedgerCanReleaseInterface(
    const OPENAAP_ASYNC_LEDGER_POLICY *ledger,
    unsigned long closeInFlight,
    unsigned long channelPresent,
    unsigned long activeRequestSlotPresent)
{
    return OpenAapAsyncLedgerIsDrained(ledger) &&
        OpenAapAsyncLedgerIsConsistent(ledger) &&
        closeInFlight == 0 && channelPresent == 0 &&
        activeRequestSlotPresent == 0;
}

/*
 * OpenAapFinishOwnedClose is also used for local setup/send failures.  Only a
 * request that crossed the WdfRequestSend(TRUE) ownership boundary may retire
 * the callback-bearing channel when BthPort completes it; the completion
 * status itself can legitimately report that the target was already gone.
 */
OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseCompletionRetiresChannel(
    unsigned long lowerSendCommitted)
{
    return lowerSendCommitted == 1;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseResourceAllowsChannel(
    unsigned long requestPresent,
    unsigned long requestReady,
    unsigned long closeInFlight)
{
    /* Any unexpected marker fails closed before a callback-bearing channel is opened. */
    return requestPresent == 1 && requestReady == 1 && closeInFlight == 0;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseCanClaimReuse(
    unsigned long attemptCompleted,
    unsigned long completionSignaled,
    unsigned long waiterCount,
    unsigned long reuseClaimed)
{
    return attemptCompleted == 1 && completionSignaled == 1 &&
        waiterCount == 0 && reuseClaimed == 0;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseReuseBarrierSatisfied(
    unsigned long attemptCompleted,
    unsigned long completionSignaled,
    unsigned long waiterCount,
    unsigned long reuseClaimed)
{
    return attemptCompleted == 1 && completionSignaled == 1 &&
        waiterCount == 0 && reuseClaimed == 1;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseWaiterMatches(
    unsigned long long expectedGeneration,
    unsigned long long actualGeneration,
    unsigned long waiterCount)
{
    return expectedGeneration != 0 && expectedGeneration == actualGeneration &&
        waiterCount != 0;
}

OPENAAP_ASYNC_LEDGER_INLINE int OpenAapAsyncCloseRequestReadyAfterReset(
    unsigned long resetSucceeded)
{
    return resetSucceeded == 1;
}

OPENAAP_ASYNC_LEDGER_INLINE long OpenAapAsyncClosePublishedStatus(
    long attemptStatus,
    long resetStatus,
    unsigned long resetSucceeded)
{
    return resetSucceeded == 1 ? attemptStatus : resetStatus;
}

#ifdef __cplusplus
} /* extern "C" */
#endif

#undef OPENAAP_ASYNC_LEDGER_INLINE

#endif /* OPENAAP_ASYNC_LEDGER_POLICY_H */
