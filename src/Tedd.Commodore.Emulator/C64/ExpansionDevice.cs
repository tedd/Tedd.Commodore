using System;
using System.Collections.Generic;
using Tedd.Commodore.Emulator.Cpu;

namespace Tedd.Commodore.Emulator.C64;

/// <summary>
/// Something plugged into the expansion port of the C64 (the C128 has the same port). What the computer sees of
/// it: the EXROM and GAME lines, which the PLA uses to map the two 8K ROM windows ROML ($8000) and ROMH ($A000, or
/// $E000 in Ultimax mode); the I/O 1 ($DE00-$DEFF) and I/O 2 ($DF00-$DFFF) pages; and the IRQ and NMI lines.
/// <see cref="Cartridge"/> is the plain ROM cartridge, <see cref="BankedCartridge"/> the cartridge with bank
/// switching. Derive from this class for anything else, such as a device
/// written in .NET that 6502 programs talk to through registers in I/O 1 / I/O 2. See docs/ARCHITECTURE.md,
/// "Expansion port".
/// <para>
/// Threading: the machine calls the device on the emulation thread, inside the bus cycle that makes the access, so
/// a handler takes no emulated time. It must return quickly and never block: start slow work elsewhere and report
/// the result through a status register or <see cref="Irq"/>. Change the lines, the windows and
/// <see cref="Irq"/>/<see cref="Nmi"/> only on the emulation thread, i.e. in a handler, in <see cref="Reset"/>, or
/// through the host's <c>Invoke</c> (EmbeddedEmulator, EmulatorRunner).
/// </para>
/// <para>
/// A device that keeps state belongs in one machine. A device whose state never changes after construction (a
/// <see cref="Cartridge"/>) can be plugged into several machines at once.
/// </para>
/// </summary>
public enum ExpansionButtonKind
{
    /// <summary>A freeze button: the cartridge stops the program with an NMI and shows its own program.</summary>
    Freeze,
    /// <summary>A reset button: the cartridge pulls the RESET line of the computer.</summary>
    Reset,
    /// <summary>A button that the logic or the processor of the device reads.</summary>
    Input,
}

/// <summary>A button on an expansion port device (see <see cref="ExpansionDevice.Buttons"/>).</summary>
public sealed class ExpansionButton
{
    public ExpansionButton(string id, string label, ExpansionButtonKind kind)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Kind = kind;
    }

    /// <summary>The name for <see cref="ExpansionDevice.SetButton"/>: lower case, no spaces.</summary>
    public string Id { get; }

    /// <summary>The text for the user interface.</summary>
    public string Label { get; }

    public ExpansionButtonKind Kind { get; }

    public override string ToString() => $"{Id} ({Label}, {Kind})";
}

public abstract class ExpansionDevice : INmiWatcher
{
    /// <summary>Size of the ROML and ROMH windows.</summary>
    public const int WindowSize = 8192;

    private Action? _changed;
    private bool _resetRequest;

    protected ExpansionDevice(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    /// <summary>A name for the user interface.</summary>
    public string Name { get; }

    /// <summary>EXROM line level: true = high (not asserted), which is also the level with nothing plugged in.</summary>
    public bool Exrom { get; private set; } = true;

    /// <summary>GAME line level: true = high (not asserted), which is also the level with nothing plugged in.</summary>
    public bool Game { get; private set; } = true;

    /// <summary>True when the lines select the Ultimax configuration (EXROM high, GAME low).</summary>
    public bool IsUltimax => Exrom && !Game;

    /// <summary>
    /// The array behind ROML, or null when the device puts nothing on the bus there (the CPU then reads open bus
    /// wherever the PLA maps ROML). The window is the <see cref="WindowSize"/> bytes from <see cref="RomLOffset"/>.
    /// </summary>
    public byte[]? RomL { get; private set; }

    /// <summary>Where the ROML window starts in <see cref="RomL"/>.</summary>
    public int RomLOffset { get; private set; }

    /// <summary>The array behind ROMH, or null (see <see cref="RomL"/>).</summary>
    public byte[]? RomH { get; private set; }

    /// <summary>Where the ROMH window starts in <see cref="RomH"/>.</summary>
    public int RomHOffset { get; private set; }

    /// <summary>IRQ line: true = asserted (pulled low). Combined with the machine's other IRQ sources every cycle.</summary>
    public bool Irq { get; protected set; }

    /// <summary>
    /// NMI line: true = asserted (pulled low). Combined with the machine's other NMI sources every cycle; the CPU
    /// takes an NMI on the edge of the combined line, so release it before asserting it again.
    /// </summary>
    public bool Nmi { get; protected set; }

    /// <summary>Drives the EXROM and GAME lines (true = high, not asserted). The memory map follows at once.</summary>
    protected void SetLines(bool exrom, bool game)
    {
        if (exrom == Exrom && game == Game) return;
        Exrom = exrom;
        Game = game;
        _changed?.Invoke();
    }

    /// <summary>
    /// Points the ROML window at <paramref name="data"/> from <paramref name="offset"/> (null = nothing on the bus).
    /// The CPU reads the array directly, so changes to its contents show on the next read; call this again only to
    /// move the window, e.g. to switch banks.
    /// </summary>
    protected void MapRomL(byte[]? data, int offset = 0)
    {
        CheckWindow(data, offset);
        RomL = data;
        RomLOffset = offset;
        _changed?.Invoke();
    }

    /// <summary>Points the ROMH window at <paramref name="data"/> from <paramref name="offset"/>; see <see cref="MapRomL"/>.</summary>
    protected void MapRomH(byte[]? data, int offset = 0)
    {
        CheckWindow(data, offset);
        RomH = data;
        RomHOffset = offset;
        _changed?.Invoke();
    }

    private static void CheckWindow(byte[]? data, int offset)
    {
        if (data is null) return;
        if (offset < 0 || offset > data.Length - WindowSize)
            throw new ArgumentOutOfRangeException(nameof(offset), $"An 8K window from {offset} does not fit in {data.Length} bytes");
    }

    /// <summary>
    /// A CPU read of I/O 1 or I/O 2 (<paramref name="address"/> is $DE00-$DFFF). Return null to leave the bus alone:
    /// the CPU then reads the last value seen on the bus, as with nothing plugged in.
    /// </summary>
    public virtual byte? ReadIo(ushort address) => null;

    /// <summary>
    /// The same read for debuggers and memory viewers: it must not change anything. The default shows open bus;
    /// override it when reads have side effects that <see cref="ReadIo"/> performs, or to show the registers.
    /// </summary>
    public virtual byte? PeekIo(ushort address) => null;

    /// <summary>A CPU write to I/O 1 or I/O 2 (<paramref name="address"/> is $DE00-$DFFF).</summary>
    public virtual void WriteIo(ushort address, byte value) { }

    /// <summary>
    /// True for a device that must see each CPU access of the ROML window (<see cref="RomLRead"/>,
    /// <see cref="RomLWrite"/>), as some bank switching cartridges and cartridges with RAM do. The computer then
    /// accesses ROML through a slower path. The value must not change after construction.
    /// </summary>
    public virtual bool WatchesRomL => false;

    /// <summary>
    /// A CPU read of the ROML window (only called when <see cref="WatchesRomL"/> is true). The byte that the CPU
    /// gets is already taken; a change of the windows or lines made here shows from the next access.
    /// </summary>
    public virtual void RomLRead(ushort address) { }

    /// <summary>
    /// A CPU write to $8000-$9FFF while the ROML window is mapped (only called when <see cref="WatchesRomL"/> is
    /// true). The RAM of the computer under the window gets the value too. A device with RAM in the window stores
    /// the value here.
    /// </summary>
    public virtual void RomLWrite(ushort address, byte value) { }

    /// <summary>
    /// True for a device that must know when the CPU starts an NMI sequence (<see cref="NmiTaken"/>). The value
    /// must not change after construction.
    /// </summary>
    public virtual bool WatchesNmi => false;

    /// <summary>
    /// The CPU is in the first cycle of an NMI sequence (the pushes and the vector fetch follow), or an NMI takes
    /// over a BRK or IRQ sequence just before the vector fetch.
    /// A freezer cartridge changes the memory configuration here, thus the CPU reads the NMI vector from the
    /// cartridge. The hardware finds this moment from the bus signals.
    /// </summary>
    public virtual void NmiTaken() { }

    /// <summary>The buttons and switches on the device. The default is none.</summary>
    public virtual IReadOnlyList<ExpansionButton> Buttons => Array.Empty<ExpansionButton>();

    /// <summary>
    /// Presses (<paramref name="pressed"/> true) or releases a button. Call it on the emulation thread, and through
    /// the machine (<c>SetExpansionButton</c>), which also does a reset that the button asks for. Throws
    /// <see cref="ArgumentException"/> for an unknown <paramref name="id"/>.
    /// </summary>
    public virtual void SetButton(string id, bool pressed) =>
        throw new ArgumentException($"The device '{Name}' has no button '{id}'.", nameof(id));

    /// <summary>
    /// Pulls the RESET line of the computer for a moment: the machine does a reset (not a power cycle) before its
    /// next cycle, which also calls <see cref="Reset"/> of this device. A device that is not clocked can only do
    /// this in <see cref="SetButton"/>.
    /// </summary>
    protected void PulseReset() => _resetRequest = true;

    /// <summary>True one time after <see cref="PulseReset"/>.</summary>
    internal bool TakeResetRequest()
    {
        bool request = _resetRequest;
        _resetRequest = false;
        return request;
    }

    /// <summary>
    /// True for a device with its own clock, such as a processor: the machine then calls <see cref="Clock"/> once in
    /// each system cycle. The value must not change after construction.
    /// </summary>
    public virtual bool IsClocked => false;

    /// <summary>
    /// One system cycle of the computer has passed (only called when <see cref="IsClocked"/> is true). It is called
    /// at the end of the cycle, after the CPU access; a change of <see cref="Irq"/> or <see cref="Nmi"/> made here
    /// reaches the CPU in the next cycle. <paramref name="systemClockHz"/> is the system clock of the computer
    /// (985,248 Hz PAL, 1,022,727 Hz NTSC), for a device that counts its own time against it.
    /// </summary>
    public virtual void Clock(int systemClockHz) { }

    /// <summary>
    /// The machine's reset line: called when the machine resets, before its memory map is rebuilt.
    /// <paramref name="hard"/> is true for a power cycle, false for the reset button.
    /// </summary>
    public virtual void Reset(bool hard) { }

    /// <summary>Called by the memory map the device is plugged into, to hear about line and window changes.</summary>
    internal void Connect(Action changed) => _changed += changed;

    internal void Disconnect(Action changed) => _changed -= changed;
}
