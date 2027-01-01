using System;

namespace Tedd.Commodore.Emulator.Coprocessor;

/// <summary>What a core of the co-processor does.</summary>
public enum RiscVCoreState
{
    /// <summary>Not started (cores other than core 0 after a reset) or held in reset.</summary>
    Stopped,
    /// <summary>Executes instructions.</summary>
    Running,
    /// <summary>Executed WFI: it waits for an interrupt and uses no host time.</summary>
    Waiting,
    /// <summary>An exception occurred and the program has not set a trap vector (mtvec). See <see cref="RiscVCore.FaultCause"/>.</summary>
    Fault,
}

/// <summary>
/// One core of the cartridge co-processor: an interpreter for RV32IMA with Zicsr, machine mode only. Supported:
/// the base integer instructions, multiply/divide (M), atomics (A), the CSR instructions, ECALL, EBREAK, MRET and
/// WFI, and the three machine interrupts (software, timer, external). Not supported: compressed instructions (C),
/// floating point, user/supervisor mode, memory protection.
/// <para>
/// Time: each instruction takes one period of the co-processor clock. This is a simplification (a real ESP32-C
/// core needs more for loads, branches and divisions), which makes the emulated processor a little faster than
/// the hardware at the same frequency.
/// </para>
/// </summary>
public sealed class RiscVCore
{
    /// <summary>Bit of machine software interrupt in mip/mie.</summary>
    public const uint InterruptSoftware = 1u << 3;
    /// <summary>Bit of machine timer interrupt in mip/mie.</summary>
    public const uint InterruptTimer = 1u << 7;
    /// <summary>Bit of machine external interrupt in mip/mie (the request line from the C64).</summary>
    public const uint InterruptExternal = 1u << 11;

    private const uint StatusMie = 1u << 3, StatusMpie = 1u << 7, StatusMpp = 3u << 11;

    private readonly CoprocessorCartridge _owner;
    private readonly CoprocessorMemory _memory;
    private readonly uint[] _x = new uint[32];
    private readonly uint _ramSize;
    private uint _mstatus, _mie, _mip, _mtvec, _mepc, _mcause, _mtval, _mscratch;
    private bool _mtvecSet;
    private uint _reservation;
    private bool _reserved;
    private int _executed;

    internal RiscVCore(CoprocessorCartridge owner, CoprocessorMemory memory, int index)
    {
        _owner = owner;
        _memory = memory;
        _ramSize = memory.Size;
        Index = index;
    }

    /// <summary>Number of the core (the value of the CSR mhartid).</summary>
    public int Index { get; }

    /// <summary>The integer registers x0-x31. x0 is always zero.</summary>
    public uint[] X => _x;

    /// <summary>Address of the next instruction.</summary>
    public uint Pc { get; set; }

    public RiscVCoreState State { get; internal set; }

    /// <summary>Instructions executed since the co-processor started.</summary>
    public long Instructions { get; private set; }

    /// <summary>For <see cref="RiscVCoreState.Fault"/>: the exception cause (the value mcause would get).</summary>
    public uint FaultCause { get; private set; }
    /// <summary>For <see cref="RiscVCoreState.Fault"/>: the address of the instruction.</summary>
    public uint FaultPc { get; private set; }
    /// <summary>For <see cref="RiscVCoreState.Fault"/>: the bad address or instruction word.</summary>
    public uint FaultValue { get; private set; }

    public uint Mstatus => _mstatus | StatusMpp;
    public uint Mie => _mie;
    public uint Mip => _mip;
    public uint Mtvec => _mtvec;
    public uint Mepc => _mepc;
    public uint Mcause => _mcause;
    public uint Mtval => _mtval;

    /// <summary>Clock periods of the co-processor since it started, as this core sees them at this moment.</summary>
    internal long Now => TimeBase + _executed;

    internal long TimeBase;

    internal void SetPending(uint bit, bool on) => _mip = on ? _mip | bit : _mip & ~bit;

    /// <summary>True when the core waits and an enabled interrupt is pending (it continues at its next turn).</summary>
    internal bool WakePending => (_mip & _mie) != 0;

    internal void Reset()
    {
        Array.Clear(_x, 0, 32);
        Pc = 0;
        _mstatus = _mie = _mip = _mtvec = _mepc = _mcause = _mtval = _mscratch = 0;
        _mtvecSet = false;
        _reserved = false;
        State = RiscVCoreState.Stopped;
        Instructions = 0;
        FaultCause = FaultPc = FaultValue = 0;
        _executed = 0;
    }

    internal void Start(uint entry, uint stackPointer)
    {
        uint pending = _mip;
        Reset();
        _mip = pending;
        Pc = entry;
        _x[2] = stackPointer;
        _x[10] = (uint)Index;
        State = RiscVCoreState.Running;
    }

    /// <summary>A name for an exception or interrupt cause.</summary>
    public static string CauseName(uint cause) => cause switch
    {
        0 => "instruction address misaligned",
        1 => "instruction access fault",
        2 => "illegal instruction",
        3 => "breakpoint (EBREAK)",
        5 => "load access fault",
        7 => "store access fault",
        11 => "environment call (ECALL)",
        0x80000003 => "software interrupt",
        0x80000007 => "timer interrupt",
        0x8000000B => "external interrupt",
        _ => $"cause {cause}",
    };

    private void Trap(uint cause, uint value)
    {
        if (!_mtvecSet)
        {
            State = RiscVCoreState.Fault;
            FaultCause = cause;
            FaultPc = Pc;
            FaultValue = value;
            return;
        }
        _mepc = Pc;
        _mcause = cause;
        _mtval = value;
        _mstatus = (_mstatus & StatusMie) != 0 ? StatusMpie : 0;
        uint target = _mtvec & ~3u;
        if ((_mtvec & 1) != 0 && (cause & 0x80000000) != 0) target += 4 * (cause & 0x7FFFFFFF);
        Pc = target;
    }

    /// <summary>
    /// Executes up to <paramref name="ticks"/> instructions and returns how many were executed. Fewer means that the
    /// core stopped, waits or faulted; the caller counts the rest as idle time.
    /// </summary>
    internal int Run(int ticks)
    {
        if (State != RiscVCoreState.Running)
        {
            if (State == RiscVCoreState.Waiting && (_mip & _mie) != 0) State = RiscVCoreState.Running;
            else return 0;
        }
        var x = _x;
        var memory = _memory;
        uint fetchLimit = _ramSize - 4;
        uint pc = Pc;
        uint cause = 0, trapValue = 0;
        bool check = true;      // the interrupt lines can change only between runs, or by a store or CSR write of this core
        int n = 0;
        while (n < ticks)
        {
            if (check)
            {
                check = false;
                uint pending = _mip & _mie;
                if (pending != 0 && (_mstatus & StatusMie) != 0)
                {
                    Pc = pc;
                    _executed = n;
                    Trap(0x80000000 | ((pending & InterruptExternal) != 0 ? 11u : (pending & InterruptSoftware) != 0 ? 3u : 7u), 0);
                    if (State != RiscVCoreState.Running) break;
                    pc = Pc;
                }
            }

            if ((pc & 3) != 0) { cause = 0; trapValue = pc; goto trap; }
            if (pc > fetchLimit) { cause = 1; trapValue = pc; goto trap; }
            uint ins = memory.Read32(pc);
            int rd = (int)(ins >> 7) & 31;
            uint a = x[(ins >> 15) & 31];
            uint b = x[(ins >> 20) & 31];
            uint next = pc + 4;
            if ((ins & 3) != 3) goto illegalWord;
            switch ((ins >> 2) & 0x1F)
            {
                case 0x0D: // LUI
                    x[rd] = ins & 0xFFFFF000;
                    break;
                case 0x05: // AUIPC
                    x[rd] = pc + (ins & 0xFFFFF000);
                    break;
                case 0x1B: // JAL
                {
                    uint imm = (uint)((int)ins >> 31 << 20) | (ins & 0x000FF000) | ((ins >> 9) & 0x800) | ((ins >> 20) & 0x7FE);
                    uint target = pc + imm;
                    if ((target & 3) != 0) { cause = 0; trapValue = target; goto trap; }
                    x[rd] = next;
                    next = target;
                    break;
                }
                case 0x19: // JALR
                {
                    if (((ins >> 12) & 7) != 0) goto default;
                    uint target = (a + (uint)((int)ins >> 20)) & ~1u;
                    if ((target & 3) != 0) { cause = 0; trapValue = target; goto trap; }
                    x[rd] = next;
                    next = target;
                    break;
                }
                case 0x18: // branches
                {
                    bool taken;
                    switch ((ins >> 12) & 7)
                    {
                        case 0: taken = a == b; break;
                        case 1: taken = a != b; break;
                        case 4: taken = (int)a < (int)b; break;
                        case 5: taken = (int)a >= (int)b; break;
                        case 6: taken = a < b; break;
                        case 7: taken = a >= b; break;
                        default: goto illegal;
                    }
                    if (taken)
                    {
                        uint imm = (uint)((int)ins >> 31 << 12) | ((ins << 4) & 0x800) | ((ins >> 20) & 0x7E0) | ((ins >> 7) & 0x1E);
                        uint target = pc + imm;
                        if ((target & 3) != 0) { cause = 0; trapValue = target; goto trap; }
                        next = target;
                    }
                    break;
                }
                case 0x00: // loads
                {
                    uint address = a + (uint)((int)ins >> 20);
                    uint f3 = (ins >> 12) & 7;
                    uint size = f3 == 2 ? 4u : (f3 & 3) == 1 ? 2u : 1u;
                    if (f3 == 3 || f3 > 5) goto illegal;
                    uint value;
                    if (address <= _ramSize - size && size <= _ramSize)
                        value = size == 4 ? memory.Read32(address) : size == 2 ? memory.Read16(address) : memory.Read8(address);
                    else
                    {
                        _executed = n;
                        if (!_owner.MmioRead(this, address, (int)size, out value)) { cause = 5; trapValue = address; goto trap; }
                    }
                    x[rd] = f3 switch { 0 => (uint)(sbyte)value, 1 => (uint)(short)value, _ => value };
                    break;
                }
                case 0x08: // stores
                {
                    uint address = a + (uint)(((int)ins >> 25 << 5) | (int)((ins >> 7) & 31));
                    uint f3 = (ins >> 12) & 7;
                    if (f3 > 2) goto illegal;
                    uint size = 1u << (int)f3;
                    if (address <= _ramSize - size && size <= _ramSize)
                    {
                        if (size == 4) memory.Write32(address, b);
                        else if (size == 2) memory.Write16(address, b);
                        else memory.Write8(address, (byte)b);
                    }
                    else
                    {
                        _executed = n;
                        if (!_owner.MmioWrite(this, address, (int)size, b)) { cause = 7; trapValue = address; goto trap; }
                        check = true;
                    }
                    break;
                }
                case 0x04: // register-immediate
                {
                    uint imm = (uint)((int)ins >> 20);
                    int shift = (int)(ins >> 20) & 31;
                    switch ((ins >> 12) & 7)
                    {
                        case 0: x[rd] = a + imm; break;
                        case 1: if ((ins >> 25) != 0) goto illegal; x[rd] = a << shift; break;
                        case 2: x[rd] = (int)a < (int)imm ? 1u : 0u; break;
                        case 3: x[rd] = a < imm ? 1u : 0u; break;
                        case 4: x[rd] = a ^ imm; break;
                        case 5:
                            if ((ins >> 25) == 0) x[rd] = a >> shift;
                            else if ((ins >> 25) == 0x20) x[rd] = (uint)((int)a >> shift);
                            else goto illegal;
                            break;
                        case 6: x[rd] = a | imm; break;
                        default: x[rd] = a & imm; break;
                    }
                    break;
                }
                case 0x0C: // register-register
                {
                    uint f3 = (ins >> 12) & 7;
                    uint f7 = ins >> 25;
                    if (f7 == 1)
                    {
                        switch (f3)
                        {
                            case 0: x[rd] = a * b; break;
                            case 1: x[rd] = (uint)(((long)(int)a * (int)b) >> 32); break;
                            case 2: x[rd] = (uint)(((long)(int)a * (long)b) >> 32); break;
                            case 3: x[rd] = (uint)(((ulong)a * b) >> 32); break;
                            case 4: x[rd] = b == 0 ? 0xFFFFFFFF : a == 0x80000000 && b == 0xFFFFFFFF ? a : (uint)((int)a / (int)b); break;
                            case 5: x[rd] = b == 0 ? 0xFFFFFFFF : a / b; break;
                            case 6: x[rd] = b == 0 ? a : a == 0x80000000 && b == 0xFFFFFFFF ? 0 : (uint)((int)a % (int)b); break;
                            default: x[rd] = b == 0 ? a : a % b; break;
                        }
                        break;
                    }
                    if (f7 != 0 && !(f7 == 0x20 && (f3 == 0 || f3 == 5))) goto illegal;
                    switch (f3)
                    {
                        case 0: x[rd] = f7 == 0 ? a + b : a - b; break;
                        case 1: x[rd] = a << (int)(b & 31); break;
                        case 2: x[rd] = (int)a < (int)b ? 1u : 0u; break;
                        case 3: x[rd] = a < b ? 1u : 0u; break;
                        case 4: x[rd] = a ^ b; break;
                        case 5: x[rd] = f7 == 0 ? a >> (int)(b & 31) : (uint)((int)a >> (int)(b & 31)); break;
                        case 6: x[rd] = a | b; break;
                        default: x[rd] = a & b; break;
                    }
                    break;
                }
                case 0x03: // FENCE: nothing to do
                    break;
                case 0x0B: // atomics
                {
                    if (((ins >> 12) & 7) != 2) goto illegal;
                    if (a > fetchLimit || (a & 3) != 0) { cause = (ins >> 27) == 2 ? 5u : 7u; trapValue = a; goto trap; }
                    uint old = memory.Read32(a);
                    switch (ins >> 27)
                    {
                        case 2: _reserved = true; _reservation = a; x[rd] = old; break;                        // LR.W
                        case 3:                                                                                // SC.W
                            if (_reserved && _reservation == a) { memory.Write32(a, b); _owner.ClearReservations(a); x[rd] = 0; }
                            else x[rd] = 1;
                            _reserved = false;
                            break;
                        case 1: memory.Write32(a, b); goto amo;
                        case 0: memory.Write32(a, old + b); goto amo;
                        case 4: memory.Write32(a, old ^ b); goto amo;
                        case 12: memory.Write32(a, old & b); goto amo;
                        case 8: memory.Write32(a, old | b); goto amo;
                        case 16: memory.Write32(a, (int)old < (int)b ? old : b); goto amo;
                        case 20: memory.Write32(a, (int)old > (int)b ? old : b); goto amo;
                        case 24: memory.Write32(a, old < b ? old : b); goto amo;
                        case 28: memory.Write32(a, old > b ? old : b); goto amo;
                        amo:
                            _owner.ClearReservations(a);
                            x[rd] = old;
                            break;
                        default: goto illegal;
                    }
                    break;
                }
                case 0x1C: // system
                {
                    uint f3 = (ins >> 12) & 7;
                    if (f3 == 0)
                    {
                        if (ins == 0x00000073) { cause = 11; trapValue = 0; goto trap; }
                        if (ins == 0x00100073) { cause = 3; trapValue = pc; goto trap; }
                        if (ins == 0x30200073) // MRET
                        {
                            _mstatus = (_mstatus & StatusMpie) != 0 ? StatusMie | StatusMpie : StatusMpie;
                            next = _mepc & ~3u;
                            check = true;
                            break;
                        }
                        if (ins == 0x10500073) // WFI
                        {
                            if ((_mip & _mie) == 0)
                            {
                                Pc = next;
                                State = RiscVCoreState.Waiting;
                                Instructions += n + 1;
                                return n + 1;
                            }
                            break;
                        }
                        goto illegal;
                    }
                    if (f3 == 4) goto illegal;
                    uint csr = ins >> 20;
                    int rs1 = (int)(ins >> 15) & 31;
                    uint operand = (f3 & 4) != 0 ? (uint)rs1 : a;
                    _executed = n;
                    if (!ReadCsr(csr, out uint oldValue)) goto illegal;
                    bool write = (f3 & 3) == 1 || rs1 != 0;
                    if (write)
                    {
                        uint newValue = (f3 & 3) switch { 1 => operand, 2 => oldValue | operand, _ => oldValue & ~operand };
                        if (!WriteCsr(csr, newValue)) goto illegal;
                        check = true;
                    }
                    x[rd] = oldValue;
                    break;
                }
                default:
                illegal:
                    cause = 2;
                    trapValue = ins;
                    goto trap;
            }
            x[0] = 0;
            pc = next;
            n++;
            continue;

        illegalWord:
            cause = 2;
            trapValue = ins;
        trap:
            Pc = pc;
            _executed = n;
            Trap(cause, trapValue);
            n++;
            if (State != RiscVCoreState.Running) { Instructions += n; return n; }
            pc = Pc;
        }
        Pc = pc;
        Instructions += n;
        return n;
    }

    private bool ReadCsr(uint csr, out uint value)
    {
        switch (csr)
        {
            case 0x300: value = _mstatus | StatusMpp; return true;
            case 0x301: value = (1u << 30) | (1u << 0) | (1u << 8) | (1u << 12); return true;  // RV32 I M A
            case 0x304: value = _mie; return true;
            case 0x305: value = _mtvec; return true;
            case 0x340: value = _mscratch; return true;
            case 0x341: value = _mepc; return true;
            case 0x342: value = _mcause; return true;
            case 0x343: value = _mtval; return true;
            case 0x344: value = _mip; return true;
            case 0xB00: case 0xC00: case 0xC01: value = (uint)Now; return true;
            case 0xB80: case 0xC80: case 0xC81: value = (uint)(Now >> 32); return true;
            case 0xB02: case 0xC02: value = (uint)(Instructions + _executed); return true;
            case 0xB82: case 0xC82: value = (uint)((Instructions + _executed) >> 32); return true;
            case 0xF11: case 0xF12: case 0xF13: value = 0; return true;
            case 0xF14: value = (uint)Index; return true;
            default: value = 0; return false;
        }
    }

    private bool WriteCsr(uint csr, uint value)
    {
        switch (csr)
        {
            case 0x300: _mstatus = value & (StatusMie | StatusMpie); return true;
            case 0x301: return true;
            case 0x304: _mie = value & (InterruptSoftware | InterruptTimer | InterruptExternal); return true;
            case 0x305: _mtvec = value & ~2u; _mtvecSet = true; return true;
            case 0x340: _mscratch = value; return true;
            case 0x341: _mepc = value & ~3u; return true;
            case 0x342: _mcause = value; return true;
            case 0x343: _mtval = value; return true;
            case 0x344: return true;   // the pending bits come from the hardware
            case 0xB00: case 0xB80: case 0xB02: case 0xB82: return true;
            default: return false;
        }
    }

    internal void ClearReservation(uint address)
    {
        if (_reservation == address) _reserved = false;
    }
}
