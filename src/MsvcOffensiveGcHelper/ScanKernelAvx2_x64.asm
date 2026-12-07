; AVX2 variant of ScanKernel (see ScanKernel_x64.asm for the contract and the no-plaintext rule).
;
; Adds a pre-filter on four slots at a time. Every masked vftable (vftable ^ key) agrees on some bits - the
; high bits, since vftables live in a few DLL address ranges, and the alignment bits. XOR keeps bit positions, so
; the masked set shares them too; the caller finds them from the masked values alone:
;   +56  filterMask   bits on which every masked vftable agrees
;   +64  filterValue  their common value
; A block of four slots goes to the hash probe only if one of them has (slot ^ key) & filterMask == filterValue.
; Ordinary heap data (small numbers, text, heap pointers) almost never passes, so the unpredictable probe branch
; mostly disappears. Slots are still masked straight from memory (`vpxor ymm, ymm, [mem]`).
;
; Leaf function: only volatile registers (rax, rcx, rdx, r8-r11, ymm0-ymm5), no stack.
; Blocks are 32-byte aligned, so a block never crosses a page: unaligned starts and the tail go through the
; scalar loop.

.code

ScanKernelAvx2 PROC
        mov     r9,  [rcx]              ; cur
        mov     r8,  [rcx+16]           ; table
        mov     r11, [rcx+40]           ; hitsCur
        vpbroadcastq ymm5, qword ptr [rcx+32]   ; key
        vpbroadcastq ymm4, qword ptr [rcx+56]   ; filterMask
        vpbroadcastq ymm3, qword ptr [rcx+64]   ; filterValue
block:
        mov     r10, [rcx+8]            ; end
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
