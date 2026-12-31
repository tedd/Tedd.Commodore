namespace Tedd.Commodore.Emulator.Cpu;

/// <summary>
/// Receives what a <see cref="Cpu6502"/> does, one call per event: the start of every instruction (or interrupt
/// sequence) and every bus read and write. A debugger attaches one through <see cref="Cpu6502.Monitor"/> for
/// instruction traces, watchpoints and cycle profiles; with none attached the CPU pays one predictable branch per
/// bus cycle and one per instruction.
/// <para>
/// While a monitor is attached the CPU never takes its multi-instruction fast path (the paged burst and the JIT),
/// so every access is reported. All calls arrive on the emulation thread, inside <see cref="Cpu6502.Clock"/>;
/// they must not allocate and must not clock the machine.
/// </para>
/// </summary>
public abstract class CpuMonitor
{
    /// <summary><see cref="OnInstruction"/> kind: an opcode is about to be fetched from <see cref="Cpu6502.PC"/>.</summary>
    public const int Opcode = 0;
    /// <summary><see cref="OnInstruction"/> kind: the seven cycle IRQ sequence starts instead of an instruction.</summary>
    public const int IrqEntry = 1;
    /// <summary><see cref="OnInstruction"/> kind: the seven cycle NMI sequence starts instead of an instruction.</summary>
    public const int NmiEntry = 2;

    /// <summary>
    /// Called in the first cycle of an instruction or interrupt sequence, before its opcode fetch: the registers
    /// still hold what the previous instruction left and <see cref="Cpu6502.PC"/> is the address of the opcode (for
    /// an interrupt: the address execution returns to). <see cref="Cpu6502.Cycles"/> already counts this cycle.
    /// </summary>
    public abstract void OnInstruction(Cpu6502 cpu, int kind);

    /// <summary>Called after every bus read, dummy reads included, with the value that was read.</summary>
    public abstract void OnRead(ushort address, byte value);

    /// <summary>Called before every bus write reaches the bus, so the old content can still be peeked.</summary>
    public abstract void OnWrite(ushort address, byte value);
}
