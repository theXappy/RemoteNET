// In-place vftable scan: a fault-tolerant wrapper around the assembly kernel (ScanKernel_*.asm).
// See ScanKernel_x64.asm for why the kernel is in assembly: raw vftable addresses must never be written to
// memory by the scanner, or the scan finds its own copies.
#include "pch.h"
#include <stdint.h>

// Shared with ScanState in MemoryScanner.cs (fields are documented there) and with the field offsets in
// ScanKernel_*.asm; keep all three in sync.
struct SCAN_STATE
{
    uintptr_t currentAddress;
    uintptr_t endAddress;
    uintptr_t hashTable;
    uintptr_t hashTableMask;
    uintptr_t maskKey;
    uintptr_t nextHitRecord;
    uintptr_t hitRecordsEnd;
    uintptr_t prefilterMask;    // 0 disables the AVX2 kernel's quick rejection test
    uintptr_t prefilterValue;
};

extern "C" int ScanKernel(SCAN_STATE* state);
#ifdef _WIN64
extern "C" int ScanKernelAvx2(SCAN_STATE* state);
static const bool g_hasAvx2 = IsProcessorFeaturePresent(PF_AVX2_INSTRUCTIONS_AVAILABLE) != FALSE;
#endif

static int RunKernel(SCAN_STATE* state)
{
#ifdef _WIN64
    if (g_hasAvx2 && state->prefilterMask != 0)
        return ScanKernelAvx2(state);
#endif
    return ScanKernel(state);
}

static int FaultFilter(EXCEPTION_POINTERS* info, uintptr_t* faultAddress)
{
    EXCEPTION_RECORD* record = info->ExceptionRecord;
    DWORD code = record->ExceptionCode;
    if ((code == EXCEPTION_ACCESS_VIOLATION || code == EXCEPTION_IN_PAGE_ERROR || code == EXCEPTION_GUARD_PAGE) &&
        record->NumberParameters >= 2)
    {
        *faultAddress = record->ExceptionInformation[1];
        return EXCEPTION_EXECUTE_HANDLER;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

// Scans state->currentAddress .. state->endAddress. Returns 0 when done, 1 when the hit buffer is full (drain it,
// reset nextHitRecord and call again), -1 if a fault happened outside the scanned range (scan abandoned).
// Pages that are freed or decommitted while being scanned are skipped.
extern "C" __declspec(dllexport) int __cdecl ScanInPlace(SCAN_STATE* state)
{
    for (;;)
    {
        uintptr_t start = state->currentAddress;
        uintptr_t fault = 0;
        __try
        {
            return RunKernel(state);
        }
        __except (FaultFilter(GetExceptionInformation(), &fault))
        {
            if (fault < start || fault >= state->endAddress)
            {
                state->currentAddress = state->endAddress;
                return -1;
            }
            uintptr_t nextPage = (fault | 0xFFF) + 1;
            state->currentAddress = nextPage < state->endAddress ? nextPage : state->endAddress;
        }
    }
}
