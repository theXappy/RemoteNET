; AVX2 variant of ScanKernel (see ScanKernel_x64.asm for the contract and the no-plaintext rule).
;
; Adds a quick rejection test, four slots at a time, before the hash table lookup. The lookup is the slow part
; of the scan, and almost no memory holds a vftable. All the vftables we look for share many bits (they sit in a
; few DLL address ranges, so their high bits match, and they are 8-aligned); XOR with maskKey keeps bit positions,
; so all masked vftables share those bits too. The caller computes them from the masked values alone:
;   +56  prefilterMask    the bits on which all masked vftables agree
;   +64  prefilterValue   their common value
; A slot whose (slot ^ maskKey) & prefilterMask differs from prefilterValue cannot be one of the vftables. A block
; of four slots goes to the hash table lookup only if one of its slots passes. Ordinary heap data (small numbers,
; text, heap pointers) almost never does. Slots are still masked straight from memory (`vpxor ymm, ymm, [mem]`).
;
; Leaf function: only volatile registers (rax, rcx, rdx, r8-r11, ymm0-ymm5), no stack.
; Blocks are 32-byte aligned, so a block never crosses a page: unaligned starts and the tail go through the
; scalar loop.

.code

ScanKernelAvx2 PROC
        mov     r9,  [rcx]              ; currentAddress
        mov     r8,  [rcx+16]           ; hashTable
        mov     r11, [rcx+40]           ; nextHitRecord
        vpbroadcastq ymm5, qword ptr [rcx+32]   ; maskKey
        vpbroadcastq ymm4, qword ptr [rcx+56]   ; prefilterMask
        vpbroadcastq ymm3, qword ptr [rcx+64]   ; prefilterValue
block:
        mov     r10, [rcx+8]            ; endAddress
        test    r9, 31
        jnz     align_start
        lea     rax, [r9+32]
        cmp     rax, r10
        ja      next_slot               ; under four slots left: scalar up to end
        vpxor   ymm0, ymm5, ymmword ptr [r9]    ; four masked slots
        vpand   ymm0, ymm0, ymm4
        vpcmpeqq ymm0, ymm0, ymm3
        vptest  ymm0, ymm0
        jnz     candidate
        mov     r9, rax
        jmp     block
candidate:
        mov     r10, rax                ; probe just this block with the scalar loop
        jmp     next_slot
align_start:
        lea     rax, [r9+31]
        and     rax, -32
        cmp     rax, r10
        jae     next_slot               ; r10 = end
        mov     r10, rax                ; scalar up to the next 32-byte boundary

        ; Scalar loop over [r9, r10): same as ScanKernel.
next_slot:
        cmp     r9, r10
        jae     scalar_done
        mov     rax, [rcx+32]
        xor     rax, [r9]
        add     r9, 8
        test    rax, rax
        jz      next_slot
        mov     rdx, rax
        shr     rdx, 3
probe:
        and     rdx, [rcx+24]
        cmp     rax, [r8+rdx*8]
        je      hit
        cmp     qword ptr [r8+rdx*8], 0
        je      next_slot
        inc     rdx
        jmp     probe
hit:
        lea     rax, [r9-8]
        mov     [r11], rax
        mov     [r11+8], rdx
        add     r11, 16
        mov     [rcx+40], r11
        cmp     r11, [rcx+48]
        jb      next_slot
        mov     [rcx], r9
        vzeroupper
        mov     eax, 1
        ret
scalar_done:
        cmp     r9, [rcx+8]
        jb      block
        mov     [rcx], r9
        vzeroupper
        xor     eax, eax
        ret
ScanKernelAvx2 ENDP

END
