// dllmain.cpp : Defines the entry point for the DLL application.
#include "pch.h"
#include <stdio.h>
#include <stdlib.h>
#include <stdbool.h>
#include <windows.h>

// A macro to allow invocation with a format string
#define msgboxf(format, ...) \
    { \
        int _msgboxf_len = snprintf(NULL, 0, format, __VA_ARGS__); \
        char* _msgboxf_buf = (char*)malloc(_msgboxf_len + 1); \
        snprintf(_msgboxf_buf, _msgboxf_len + 1, format, __VA_ARGS__); \
        MessageBoxA(NULL, _msgboxf_buf, NULL, 0); \
        free(_msgboxf_buf); \
    }

#define debugf(format, ...) \
    { \
        int _debugf_len = snprintf(NULL, 0, format, __VA_ARGS__); \
        char* _debugf_buf = (char*)malloc(_debugf_len + 1); \
        snprintf(_debugf_buf, _debugf_len + 1, format, __VA_ARGS__); \
        OutputDebugStringA(_debugf_buf); \
        free(_debugf_buf); \
    }


#define EXPORT __declspec(dllexport)

#define INITIAL_SIZE 64

// Pinned ("frozen") addresses, kept sorted so a lookup is a binary search.
// Every hooked `free` in the process looks up this list, while the diver adds and removes entries from its own
// threads. Access is guarded by an SRW lock: shared for lookups, exclusive for changes, so a lookup never sees a
// half-updated array.
static SRWLOCK trackedLock = SRWLOCK_INIT;
static void** trackedAddresses = NULL;
static size_t trackedCount = 0;
static size_t arraySize = 0;

// ----------------
// Address Tracking
// ----------------

// Index of the first entry >= address. Call with the lock held.
static size_t LowerBound(void* address) {
    size_t lo = 0, hi = trackedCount;
    while (lo < hi) {
        size_t mid = lo + (hi - lo) / 2;
        if ((uintptr_t)trackedAddresses[mid] < (uintptr_t)address)
            lo = mid + 1;
        else
            hi = mid;
    }
    return lo;
}

static bool IsTracked(void* address) {
    // Fast path for the common case of nothing pinned: no lock, so frees are not serialized on the lock's cache line.
    // A pin racing with a free of the same address can't be decided either way, so a stale read is harmless.
    if (*(volatile size_t*)&trackedCount == 0)
        return false;
    AcquireSRWLockShared(&trackedLock);
    size_t i = LowerBound(address);
    bool found = i < trackedCount && trackedAddresses[i] == address;
    ReleaseSRWLockShared(&trackedLock);
    return found;
}

EXPORT void AddAddress(void* address) {
    AcquireSRWLockExclusive(&trackedLock);
    size_t i = LowerBound(address);
    if (i == trackedCount || trackedAddresses[i] != address) {
        if (trackedCount >= arraySize) {
            size_t newSize = arraySize == 0 ? INITIAL_SIZE : arraySize * 2;
            void** temp = (void**)realloc(trackedAddresses, newSize * sizeof(void*));
            if (temp != NULL) {
                trackedAddresses = temp;
                arraySize = newSize;
            }
        }
        if (trackedCount < arraySize) {
            memmove(&trackedAddresses[i + 1], &trackedAddresses[i], (trackedCount - i) * sizeof(void*));
            trackedAddresses[i] = address;
            trackedCount++;
        } else {
            OutputDebugStringA("[mogHelper][ERROR] AddAddress: out of memory, address NOT pinned\n");
        }
    }
    ReleaseSRWLockExclusive(&trackedLock);
}

EXPORT void RemoveAddress(void* address) {
    AcquireSRWLockExclusive(&trackedLock);
    size_t i = LowerBound(address);
    if (i < trackedCount && trackedAddresses[i] == address) {
        memmove(&trackedAddresses[i], &trackedAddresses[i + 1], (trackedCount - i - 1) * sizeof(void*));
        trackedCount--;
    }
    ReleaseSRWLockExclusive(&trackedLock);
}

// ----------------
// Hooks
// ----------------

#define MAX_HOOKS 10

// Array of original free function pointers
void* originalFreeFunctions[MAX_HOOKS] = { nullptr };

// Macro to define the hook function for each index
// garbgeOrDebugArg is an ugly hack to support both free/_free (1 argument) and _free_dbg (2 arguments)
// I'm risking violating the stack and this only works because both my function and the callees use `cdecl`
#define DEFINE_HOOK_FOR_FREE(index) \
    EXPORT void HookForFree##index(void* ptr, void* garbgeOrDebugArg) { \
        if (ptr != nullptr && IsTracked(ptr)) { \
            return; /* Pinned: do not free */ \
        } \
        if (originalFreeFunctions[index] != nullptr) { \
            reinterpret_cast<void(*)(void*, void*)>(originalFreeFunctions[index])(ptr, garbgeOrDebugArg); \
        } else { \
            debugf("[mogHelper][ERROR] HookForFree"#index" could not free ptr = %p because originalFreeFunctions["#index"] func ptr was null...\n", ptr); \
        } \
    }


// Use the macro to define the hook functions for each slot
DEFINE_HOOK_FOR_FREE(0)
DEFINE_HOOK_FOR_FREE(1)
DEFINE_HOOK_FOR_FREE(2)
DEFINE_HOOK_FOR_FREE(3)
DEFINE_HOOK_FOR_FREE(4)
DEFINE_HOOK_FOR_FREE(5)
DEFINE_HOOK_FOR_FREE(6)
DEFINE_HOOK_FOR_FREE(7)
DEFINE_HOOK_FOR_FREE(8)
DEFINE_HOOK_FOR_FREE(9)

// Dynamically assign a slot to a module, ensuring no duplicates
EXPORT int AllocateHookForModule(void* originalFree) {
    // Get existing index for free or allocate a new index
    for (int i = 0; i < MAX_HOOKS; ++i) {
        if (originalFreeFunctions[i] == originalFree) {
            return i;  // Return the index if the function is already assigned
        }
        if (originalFreeFunctions[i] == nullptr) {
            originalFreeFunctions[i] = originalFree;
            return i;  // Return the index of the newly assigned slot
        }
    }

    return -1;
}

// Free resources when done
BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved) {
    switch (ul_reason_for_call) {
    case DLL_PROCESS_ATTACH:
        break;
    case DLL_PROCESS_DETACH:
        if (trackedAddresses) {
            free(trackedAddresses);
        }
        break;
    }
    return TRUE;
}
