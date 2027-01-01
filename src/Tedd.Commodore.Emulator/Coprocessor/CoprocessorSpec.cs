using System;
using System.Collections.Generic;
using System.Text;

namespace Tedd.Commodore.Emulator.Coprocessor;

/// <summary>
/// The largest co-processor that the emulator accepts. The default is what one ESP32 class module on a cartridge
/// board gives: 240 MHz, 64 MiB of RAM, two cores. Make another instance to permit more (or less).
/// </summary>
public sealed class CoprocessorLimits
{
    public CoprocessorLimits(long maxFrequencyHz = 240_000_000, long maxRamBytes = 64L << 20, int maxCores = 2)
    {
        if (maxFrequencyHz < 1 || maxFrequencyHz > 4_000_000_000L) throw new ArgumentOutOfRangeException(nameof(maxFrequencyHz));
        if (maxRamBytes < CoprocessorMemory.PageSize || maxRamBytes > 0x80000000L) throw new ArgumentOutOfRangeException(nameof(maxRamBytes), "64 KiB to 2 GiB.");
        if (maxCores < 1 || maxCores > 32) throw new ArgumentOutOfRangeException(nameof(maxCores), "1 to 32.");
        MaxFrequencyHz = maxFrequencyHz;
        MaxRamBytes = maxRamBytes;
        MaxCores = maxCores;
    }

    /// <summary>240 MHz, 64 MiB, 2 cores.</summary>
    public static CoprocessorLimits Default { get; } = new();

    /// <summary>
    /// The limits of the board in <c>hardware/generic-cartridge</c> (RP2350B with its 8 MiB PSRAM): 150 MHz, 8 MiB, 1 core.
    /// The chip has two cores, but one of them serves the bus of the computer.
    /// </summary>
    public static CoprocessorLimits Rp2350Board { get; } = new(150_000_000, 8L << 20, 1);

    public long MaxFrequencyHz { get; }
    public long MaxRamBytes { get; }
    public int MaxCores { get; }

    public override string ToString() => $"{MaxFrequencyHz / 1e6:0.###} MHz, {MaxRamBytes / 1048576.0:0.###} MiB, {MaxCores} core(s)";
}

/// <summary>What a button of a co-processor cartridge is wired to.</summary>
public enum CoprocessorButtonAction
{
    /// <summary>An input of the processor only: the firmware reads it and decides.</summary>
    Input = 0,
    /// <summary>Wired to the RESET line of the computer. The firmware sees it too.</summary>
    Reset = 1,
    /// <summary>Wired to the NMI line of the computer (low while pressed). The firmware sees it too.</summary>
    Nmi = 2,
}

/// <summary>A button on the board of a co-processor cartridge.</summary>
public sealed class CoprocessorButton
{
    public CoprocessorButton(string label, CoprocessorButtonAction action = CoprocessorButtonAction.Input)
    {
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Action = action;
    }

    /// <summary>The text on the board and in the user interface: 1 to 16 printable ASCII characters.</summary>
    public string Label { get; }

    public CoprocessorButtonAction Action { get; }

    /// <summary>The name for tools: the label in lower case, with '_' for each character that is not a letter or a digit.</summary>
    public string Id
    {
        get
        {
            var sb = new StringBuilder(Label.Length);
            foreach (char c in Label.Trim().ToLowerInvariant())
                sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_');
            return sb.ToString();
        }
    }

    /// <summary>Reads a list such as "Freeze:nmi, Reset:reset, Menu" (the action is input, reset or nmi; default input).</summary>
    public static List<CoprocessorButton> ParseList(string text)
    {
        var list = new List<CoprocessorButton>();
        foreach (string part in (text ?? "").Split(','))
        {
            string item = part.Trim();
            if (item.Length == 0) continue;
            int colon = item.LastIndexOf(':');
            string label = colon < 0 ? item : item.Substring(0, colon).Trim();
            string action = colon < 0 ? "input" : item.Substring(colon + 1).Trim().ToLowerInvariant();
            list.Add(new CoprocessorButton(label, action switch
            {
                "input" => CoprocessorButtonAction.Input,
                "reset" => CoprocessorButtonAction.Reset,
                "nmi" => CoprocessorButtonAction.Nmi,
                _ => throw new ArgumentException($"Button action '{action}' is not known; use input, reset or nmi."),
            }));
        }
        return list;
    }

    public override string ToString() => $"{Label}:{Action.ToString().ToLowerInvariant()}";
}

/// <summary>
/// The configuration of a co-processor cartridge: the processor, its program and the ROM that the C64 sees.
/// </summary>
public sealed class CoprocessorSpec
{
    /// <summary>Clock of the co-processor in Hz. One instruction for each period and core.</summary>
    public long FrequencyHz { get; set; } = 240_000_000;

    /// <summary>RAM of the co-processor in bytes, a multiple of 64 KiB. The address space starts at 0.</summary>
    public long RamBytes { get; set; } = 64L << 20;

    /// <summary>Number of cores. Core 0 starts at reset; it starts the others.</summary>
    public int Cores { get; set; } = 2;

    /// <summary>The program of the co-processor ("flash"): copied to <see cref="LoadAddress"/> each time the processor starts.</summary>
    public byte[] Firmware { get; set; } = Array.Empty<byte>();

    /// <summary>Where the firmware goes in RAM.</summary>
    public uint LoadAddress { get; set; }

    /// <summary>Where core 0 starts.</summary>
    public uint EntryAddress { get; set; }

    /// <summary>True: the processor starts at reset. False: it starts when the C64 sets the RUN bit.</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>ROM for the C64 in units of 8 KiB (0 to 64 units). Unit 0 is at $8000 and unit 1 at $A000 after a reset.</summary>
    public byte[] C64Rom { get; set; } = Array.Empty<byte>();

    /// <summary>Level of the EXROM line after a reset (true = high, not asserted).</summary>
    public bool Exrom { get; set; } = true;

    /// <summary>Level of the GAME line after a reset (true = high, not asserted).</summary>
    public bool Game { get; set; } = true;

    /// <summary>The buttons on the board (0 to <see cref="MaxButtons"/>). Button n is bit n of the button registers.</summary>
    public List<CoprocessorButton> Buttons { get; set; } = new();

    /// <summary>The largest number of buttons.</summary>
    public const int MaxButtons = 8;

    /// <summary>Throws <see cref="ArgumentException"/> when the configuration is not possible or exceeds <paramref name="limits"/>.</summary>
    public void Validate(CoprocessorLimits? limits = null)
    {
        limits ??= CoprocessorLimits.Default;
        if (FrequencyHz < 1 || FrequencyHz > limits.MaxFrequencyHz)
            throw new ArgumentException($"The co-processor frequency is {FrequencyHz:N0} Hz; 1 to {limits.MaxFrequencyHz:N0} Hz is possible (limit: {limits}).");
        if (RamBytes < CoprocessorMemory.PageSize || RamBytes % CoprocessorMemory.PageSize != 0 || RamBytes > limits.MaxRamBytes)
            throw new ArgumentException($"The co-processor RAM is {RamBytes:N0} bytes; a multiple of 65,536 up to {limits.MaxRamBytes:N0} is possible (limit: {limits}).");
        if (Cores < 1 || Cores > limits.MaxCores)
            throw new ArgumentException($"The co-processor has {Cores} core(s); 1 to {limits.MaxCores} is possible (limit: {limits}).");
        if ((long)LoadAddress + Firmware.Length > RamBytes)
            throw new ArgumentException($"The firmware (${LoadAddress:X8}, {Firmware.Length:N0} bytes) does not fit in {RamBytes:N0} bytes of RAM.");
        if ((EntryAddress & 3) != 0 || EntryAddress >= RamBytes)
            throw new ArgumentException($"The entry address ${EntryAddress:X8} is not a multiple of 4 inside the RAM.");
        if (C64Rom.Length % 8192 != 0 || C64Rom.Length > 64 * 8192)
            throw new ArgumentException($"The C64 ROM has {C64Rom.Length:N0} bytes; a multiple of 8,192 up to 524,288 is possible.");
        if (Buttons.Count > MaxButtons)
            throw new ArgumentException($"The cartridge has {Buttons.Count} buttons; at most {MaxButtons} are possible.");
        var ids = new HashSet<string>();
        foreach (var button in Buttons)
        {
            if (button.Label.Length < 1 || button.Label.Length > 16)
                throw new ArgumentException($"The button label '{button.Label}' must have 1 to 16 characters.");
            foreach (char c in button.Label)
                if (c < 0x20 || c > 0x7E || c == ',' || c == ':')
                    throw new ArgumentException($"The button label '{button.Label}' must be printable ASCII without ',' and ':'.");
            if (!ids.Add(button.Id))
                throw new ArgumentException($"Two buttons have the name '{button.Id}'.");
        }
    }

    public CoprocessorSpec Clone()
    {
        var copy = (CoprocessorSpec)MemberwiseClone();
        copy.Buttons = new List<CoprocessorButton>(Buttons);
        return copy;
    }
}

/// <summary>A program for the co-processor: bytes, where they go and where execution starts.</summary>
public sealed class FirmwareImage
{
    public FirmwareImage(uint loadAddress, uint entry, byte[] data)
    {
        LoadAddress = loadAddress;
        Entry = entry;
        Data = data ?? throw new ArgumentNullException(nameof(data));
    }

    public uint LoadAddress { get; }
    public uint Entry { get; }
    public byte[] Data { get; }

    /// <summary>True for a 32-bit little-endian ELF file.</summary>
    public static bool IsElf(ReadOnlySpan<byte> data) =>
        data.Length >= 52 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F';

    /// <summary>
    /// Reads an ELF executable for RISC-V (32 bit, little endian), for example the output of
    /// <c>riscv32-unknown-elf-gcc -march=rv32ima -mabi=ilp32 -nostdlib</c>. The loadable segments become one flat
    /// image from the lowest address to the highest; the gaps are zero.
    /// </summary>
    public static FirmwareImage FromElf(ReadOnlySpan<byte> data, long maxBytes = 64L << 20)
    {
        if (!IsElf(data)) throw new FormatException("Not an ELF file.");
        if (data[4] != 1 || data[5] != 1) throw new FormatException("The ELF file is not 32 bit little endian.");
        ushort machine = U16(data, 18);
        if (machine != 243) throw new FormatException($"The ELF file is for machine type {machine}, not for RISC-V (243).");
        uint entry = U32(data, 24);
        uint phoff = U32(data, 28);
        int phentsize = U16(data, 42), phnum = U16(data, 44);
        long low = long.MaxValue, high = 0;
        for (int i = 0; i < phnum; i++)
        {
            int p = checked((int)(phoff + (uint)(i * phentsize)));
            if (p + 32 > data.Length) throw new FormatException("The ELF program headers are outside the file.");
            if (U32(data, p) != 1) continue;                    // PT_LOAD
            uint paddr = U32(data, p + 12), memsz = U32(data, p + 20);
            if (memsz == 0) continue;
            low = Math.Min(low, paddr);
            high = Math.Max(high, (long)paddr + memsz);
        }
        if (high == 0) throw new FormatException("The ELF file has no loadable segment.");
        if (high - low > maxBytes) throw new FormatException($"The ELF image has {high - low:N0} bytes; the limit is {maxBytes:N0}.");
        var image = new byte[high - low];
        for (int i = 0; i < phnum; i++)
        {
            int p = (int)(phoff + (uint)(i * phentsize));
            if (U32(data, p) != 1) continue;
            uint offset = U32(data, p + 4), paddr = U32(data, p + 12), filesz = U32(data, p + 16);
            if ((long)offset + filesz > data.Length) throw new FormatException("An ELF segment is outside the file.");
            data.Slice((int)offset, (int)filesz).CopyTo(image.AsSpan((int)(paddr - low)));
        }
        return new FirmwareImage((uint)low, entry, image);
    }

    private static ushort U16(ReadOnlySpan<byte> d, int o) => (ushort)(d[o] | d[o + 1] << 8);
    private static uint U32(ReadOnlySpan<byte> d, int o) => (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
}
