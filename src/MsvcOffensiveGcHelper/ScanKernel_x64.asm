; In-place vftable scan kernel (x64).
;
; Finds pointer-sized slots in [currentAddress, endAddress) whose value is one of a set of vftable addresses,
; without ever producing a raw vftable address anywhere: the set is only known masked (vftable ^ maskKey), and
; each slot is masked straight from memory with `xor reg, [mem]`, so the raw value is never in a register, let
; alone in a stack slot or a buffer that a concurrent scan could find. The function is a leaf: it uses only
; volatile registers and never touches the stack.
;
; int ScanKernel(SCAN_STATE* state)     ; rcx = state
;
; SCAN_STATE (all fields pointer-sized; see ScanState in MemoryScanner.cs):
;   +0   currentAddress   next slot to scan (aligned); written back on return
;   +8   endAddress       end of the range
;   +16  hashTable        hash set of masked vftables, 0 = empty entry (layout: MaskedVftableSet in MemoryScanner.cs)
;   +24  hashTableMask    hash table size - 1 (the size is a power of two)
;   +32  maskKey          this scan's random key; table entries are vftable ^ maskKey
;   +40  nextHitRecord    where to write the next hit record { slot address, hash table index }
;   +48  hitRecordsEnd    end of the hit record buffer
;
; Hash table lookup: index = (masked >> 3) & hashTableMask, then linear probing until a match or an empty entry.
; This must match how MaskedVftableSet fills the table.
;
; Returns 0 when the range is done, 1 when the hit buffer is full (call again after draining it).
; A fault (the range freed under the scan) is handled by the caller, which resumes after the faulting page.

.code

ScanKernel PROC
        mov     r9,  [rcx]              ; currentAddress
        mov     r10, [rcx+8]            ; endAddress
        mov     r8,  [rcx+16]           ; hashTable
        mov     r11, [rcx+40]           ; nextHitRecord
next_slot:
        cmp     r9, r10
        jae     done
        mov     rax, [rcx+32]           ; maskKey
        xor     rax, [r9]               ; rax = slot ^ maskKey  (masked straight from memory)
        add     r9, 8
        test    rax, rax                ; slot == key: never a vftable, and 0 marks empty table entries
        jz      next_slot
        mov     rdx, rax
        shr     rdx, 3                  ; vftables are 8-aligned: low bits carry no information
probe:
        and     rdx, [rcx+24]
        cmp     rax, [r8+rdx*8]
        je      hit
        cmp     qword ptr [r8+rdx*8], 0
        je      next_slot
        inc     rdx
        jmp     probe
hit:
        lea     rax, [r9-8]             ; the slot's address (overwrites the masked value)
        mov     [r11], rax
        mov     [r11+8], rdx
        add     r11, 16
        mov     [rcx+40], r11           ; publish each record at once, so a later fault keeps it
        cmp     r11, [rcx+48]
        jb      next_slot
        mov     [rcx], r9
        mov     eax, 1
        ret
done:
        mov     [rcx], r9
        xor     eax, eax
        ret
ScanKernel ENDP

END
