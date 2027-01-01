namespace Tedd.Commodore.Emulator.Machines;

/// <summary>
/// The chips that lag behind the CPU while a machine runs a frame. The memory map calls these methods before an access
/// that can see or change the state of a chip; afterwards the chip has run up to the cycle of the access, as if all
/// chips had been clocked in every cycle.
/// </summary>
internal interface ILaggingChips
{
    /// <summary>Before an access to the SID.</summary>
    void CatchUpSid();

    /// <summary>Before something outside the emulator looks at the machine.</summary>
    void CatchUpAll();
}
