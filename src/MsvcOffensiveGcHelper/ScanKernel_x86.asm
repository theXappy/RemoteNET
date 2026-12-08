; In-place vftable scan kernel (x86). Same contract as ScanKernel_x64.asm, with 4-byte fields:
;   +0 currentAddress, +4 endAddress, +8 hashTable, +12 hashTableMask, +16 maskKey, +20 nextHitRecord,
;   +24 hitRecordsEnd
; Each slot is masked straight from memory (`xor reg, [mem]`), so the raw value is never in a register or on
; the stack. The only registers pushed are the caller's ebx/esi/edi.
;
; int __cdecl ScanKernel(SCAN_STATE* state)

.686
.model flat, C
.code

ScanKernel PROC
        push    ebx
        push    esi
        push    edi
        mov     ecx, [esp+16]           ; state
        mov     esi, [ecx]              ; currentAddress
        mov     edi, [ecx+8]            ; hashTable
        mov     ebx, [ecx+20]           ; nextHitRecord
next_slot:
        cmp     esi, [ecx+4]
        jae     done
        mov     eax, [ecx+16]           ; maskKey
        xor     eax, [esi]              ; eax = slot ^ maskKey  (masked straight from memory)
        add     esi, 4
        test    eax, eax
        jz      next_slot
        mov     edx, eax
        shr     edx, 2                  ; vftables are 4-aligned
probe:
        and     edx, [ecx+12]
        cmp     eax, [edi+edx*4]
        je      hit
        cmp     dword ptr [edi+edx*4], 0
        je      next_slot
        inc     edx
        jmp     probe
hit:
        lea     eax, [esi-4]
        mov     [ebx], eax
        mov     [ebx+4], edx
        add     ebx, 8
        mov     [ecx+20], ebx
        cmp     ebx, [ecx+24]
        jb      next_slot
        mov     [ecx], esi
        mov     eax, 1
        jmp     leave_kernel
done:
        mov     [ecx], esi
        xor     eax, eax
leave_kernel:
        pop     edi
        pop     esi
        pop     ebx
        ret
ScanKernel ENDP

END
