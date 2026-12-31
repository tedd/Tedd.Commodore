using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tedd.Commodore.Emulator.Drive;

namespace Tedd.Commodore.Emulator.Media;

/// <summary>One ROM (or RAM) chip of a cartridge image: a CHIP packet of a CRT file.</summary>
public sealed class CrtChip
{
    public CrtChip(ushort loadAddress, byte[] data, int bank = 0, int chipType = 0)
    {
        LoadAddress = loadAddress;
        Data = data ?? throw new ArgumentNullException(nameof(data));
        Bank = bank;
        ChipType = chipType;
    }

    /// <summary>Address where the chip appears: $8000 (ROML), $A000 or $E000 (ROMH).</summary>
    public ushort LoadAddress { get; }

    /// <summary>The chip content.</summary>
    public byte[] Data { get; }

    /// <summary>Bank number, for cartridge hardware with bank switching.</summary>
    public int Bank { get; }

    /// <summary>0 = ROM, 1 = RAM, 2 = flash ROM.</summary>
    public int ChipType { get; }
}

/// <summary>
/// Writers for the media formats: files onto a D64 disk image, T64 tape containers and CRT cartridge images.
/// (A PRG file is written by <see cref="PrgFile.ToBytes"/>.)
/// </summary>
public static class MediaBuilder
{
    #region D64

    /// <summary>
    /// Writes a file onto a disk image as the 1541 does: a sector chain (the first two bytes of each sector link
    /// to the next one), the sectors marked as used in the BAM and a directory entry. For a program the data
    /// starts with the two byte load address (<see cref="PrgFile.ToBytes"/>).
    /// Throws <see cref="InvalidOperationException"/> when the disk or the directory is full or the name exists.
    /// </summary>
    public static D64DirectoryEntry AddFile(this D64Image disk, string name, ReadOnlySpan<byte> data, D64FileType type = D64FileType.Prg)
    {
        if (disk is null) throw new ArgumentNullException(nameof(disk));
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("A file name is necessary.", nameof(name));
        if (name.Length > 16) throw new ArgumentException("A file name has at most 16 characters.", nameof(name));

        byte[] rawName = D64Image.AsciiToPetscii(name, 16);
        foreach (var existing in disk.ReadDirectory())
            if (existing.RawName.AsSpan().SequenceEqual(rawName))
                throw new InvalidOperationException($"The disk has a file \"{name}\" already.");

        int blocks = Math.Max(1, (data.Length + D64Image.DataBytesPerSector - 1) / D64Image.DataBytesPerSector);
        if (blocks > disk.FreeBlocks)
            throw new InvalidOperationException($"The disk is full: the file needs {blocks} blocks, {disk.FreeBlocks} are free.");

        // Find the directory slot first: a full directory must not leave an orphan chain.
        var (dirTrack, dirSector, slot) = FindDirectorySlot(disk);

        // The chain. Sectors on one track follow each other with an interleave of 10, as the 1541 writes them.
        int firstTrack = 0, firstSector = 0;
        int track = 0, sector = 0;
        int position = 0;
        for (int block = 0; block < blocks; block++)
        {
            var (nextTrack, nextSector) = AllocateDataSector(disk, track, sector);
            if (block == 0)
            {
                firstTrack = nextTrack;
                firstSector = nextSector;
            }
            else
            {
                var previous = disk.GetSector(track, sector);
                previous[0] = (byte)nextTrack;
                previous[1] = (byte)nextSector;
            }
            track = nextTrack;
            sector = nextSector;
            var span = disk.GetSector(track, sector);
            span.Clear();
            int count = Math.Min(D64Image.DataBytesPerSector, data.Length - position);
            data.Slice(position, count).CopyTo(span.Slice(2));
            position += count;
            span[0] = 0;
            span[1] = (byte)(count + 1);       // last sector: index of the last valid byte
        }

        var entry = disk.GetSector(dirTrack, dirSector).Slice(slot * D64Image.EntrySize, D64Image.EntrySize);
        entry.Slice(2).Clear();                  // bytes 0-1 of slot 0 are the directory chain link
        entry[2] = (byte)(0x80 | (byte)type);    // closed file
        entry[3] = (byte)firstTrack;
        entry[4] = (byte)firstSector;
        rawName.CopyTo(entry.Slice(5, 16));
        entry[30] = (byte)blocks;
        entry[31] = (byte)(blocks >> 8);

        foreach (var e in disk.ReadDirectory())
            if (e.DirectoryTrack == dirTrack && e.DirectorySector == dirSector && e.EntrySlot == slot)
                return e;
        throw new InvalidOperationException("The directory entry could not be read back.");
    }

    private static (int Track, int Sector, int Slot) FindDirectorySlot(D64Image disk)
    {
        int track = D64Image.DirectoryTrack, sector = D64Image.FirstDirectorySector;
        for (int guard = 0; guard < 64; guard++)
        {
            var block = disk.GetSector(track, sector);
            for (int slot = 0; slot < D64Image.EntriesPerSector; slot++)
                if (block[slot * D64Image.EntrySize + 2] == 0)
                    return (track, sector, slot);
            if (block[0] == D64Image.DirectoryTrack && block[1] < D64Image.SectorsPerTrack(D64Image.DirectoryTrack))
            {
                sector = block[1];
                continue;
            }
            // A new directory sector on track 18, interleave 3.
            int sectors = D64Image.SectorsPerTrack(D64Image.DirectoryTrack);
            for (int i = 0; i < sectors; i++)
            {
                int candidate = (sector + 3 + i) % sectors;
                if (!disk.IsSectorFree(D64Image.DirectoryTrack, candidate)) continue;
                disk.SetSectorFree(D64Image.DirectoryTrack, candidate, false);
                block[0] = D64Image.DirectoryTrack;
                block[1] = (byte)candidate;
                var fresh = disk.GetSector(D64Image.DirectoryTrack, candidate);
                fresh.Clear();
                fresh[1] = 0xFF;
                return (D64Image.DirectoryTrack, candidate, 0);
            }
            break;
        }
        throw new InvalidOperationException("The directory is full (144 files).");
    }

    private static (int Track, int Sector) AllocateDataSector(D64Image disk, int lastTrack, int lastSector)
    {
        const int Interleave = 10;
        if (lastTrack != 0 && disk.FreeBlocksOnTrack(lastTrack) > 0 && lastTrack != D64Image.DirectoryTrack)
        {
            int sectors = D64Image.SectorsPerTrack(lastTrack);
            for (int i = 0; i < sectors; i++)
            {
                int candidate = (lastSector + Interleave + i) % sectors;
                if (!disk.IsSectorFree(lastTrack, candidate)) continue;
                disk.SetSectorFree(lastTrack, candidate, false);
                return (lastTrack, candidate);
            }
        }
        // The track nearest to the directory track with a free sector: 17, 19, 16, 20, ...
        for (int distance = 1; distance < D64Image.MaxTrack; distance++)
        {
            for (int side = 0; side < 2; side++)
            {
                int track = side == 0 ? D64Image.DirectoryTrack - distance : D64Image.DirectoryTrack + distance;
                if (track < 1 || track > disk.TrackCount) continue;
                int sectors = D64Image.SectorsPerTrack(track);
                for (int candidate = 0; candidate < sectors; candidate++)
                {
                    if (!disk.IsSectorFree(track, candidate)) continue;
                    disk.SetSectorFree(track, candidate, false);
                    return (track, candidate);
                }
            }
        }
        throw new InvalidOperationException("The disk is full.");
    }

    #endregion

    #region T64

    /// <summary>
    /// Builds a T64 tape container (the tape format of the C64S emulator: a directory and the program data,
    /// not the signal on the tape) with the given programs.
    /// </summary>
    public static byte[] BuildT64(string tapeName, IReadOnlyList<(string Name, PrgFile Program)> programs)
    {
        if (programs is null) throw new ArgumentNullException(nameof(programs));
        if (programs.Count == 0) throw new ArgumentException("A T64 file needs at least one program.", nameof(programs));
        if (programs.Count > 0xFFFF) throw new ArgumentException("Too many programs.", nameof(programs));

        int directory = T64Image.HeaderSize + programs.Count * T64Image.EntrySize;
        int total = directory;
        foreach (var p in programs) total += p.Program.Data.Length;
        var file = new byte[total];

        byte[] signature = Encoding.ASCII.GetBytes("C64S tape image file");
        signature.CopyTo(file, 0);
        file[0x20] = 0x01; file[0x21] = 0x01;                               // version $0101
        file[0x22] = (byte)programs.Count; file[0x23] = (byte)(programs.Count >> 8);
        file[0x24] = (byte)programs.Count; file[0x25] = (byte)(programs.Count >> 8);
        WritePadded(file.AsSpan(0x28, 24), tapeName ?? "", 0x20);

        int offset = directory;
        for (int i = 0; i < programs.Count; i++)
        {
            var (name, program) = programs[i];
            int end = program.LoadAddress + program.Data.Length;
            if (end > 0x10000) throw new ArgumentException($"Program \"{name}\" goes past $FFFF.", nameof(programs));
            var e = file.AsSpan(T64Image.HeaderSize + i * T64Image.EntrySize, T64Image.EntrySize);
            e[0] = 1;                                                        // normal tape file
            e[1] = 0x82;                                                     // PRG
            e[2] = (byte)program.LoadAddress; e[3] = (byte)(program.LoadAddress >> 8);
            e[4] = (byte)end; e[5] = (byte)(end >> 8);
            e[8] = (byte)offset; e[9] = (byte)(offset >> 8); e[10] = (byte)(offset >> 16); e[11] = (byte)(offset >> 24);
            WritePadded(e.Slice(16, 16), name ?? "", 0x20);
            program.Data.CopyTo(file, offset);
            offset += program.Data.Length;
        }
        return file;
    }

    private static void WritePadded(Span<byte> target, string text, byte padding)
    {
        target.Fill(padding);
        for (int i = 0; i < text.Length && i < target.Length; i++)
            target[i] = Petscii.AsciiToPetscii(text[i]);
    }

    #endregion

    #region CRT

    /// <summary>
    /// Builds a CRT cartridge image: the 64 byte header and one CHIP packet for each chip.
    /// <paramref name="hardwareType"/> 0 is a normal 8K/16K/Ultimax cartridge; other numbers name cartridge
    /// hardware (the list is in the CRT format description of VICE). <paramref name="exrom"/> and
    /// <paramref name="game"/> are the levels of the two lines (false = low = active).
    /// </summary>
    public static byte[] BuildCrt(string name, IReadOnlyList<CrtChip> chips, bool exrom, bool game, int hardwareType = 0)
    {
        if (chips is null) throw new ArgumentNullException(nameof(chips));
        if (chips.Count == 0) throw new ArgumentException("A cartridge needs at least one chip.", nameof(chips));

        using var stream = new MemoryStream();
        var header = new byte[0x40];
        Encoding.ASCII.GetBytes("C64 CARTRIDGE   ").CopyTo(header, 0);
        header[0x13] = 0x40;                                 // header length, big-endian
        header[0x14] = 0x01;                                 // version 1.0
        header[0x16] = (byte)(hardwareType >> 8);
        header[0x17] = (byte)hardwareType;
        header[0x18] = (byte)(exrom ? 1 : 0);
        header[0x19] = (byte)(game ? 1 : 0);
        byte[] nameBytes = Encoding.ASCII.GetBytes((name ?? "").ToUpperInvariant());
        Array.Copy(nameBytes, 0, header, 0x20, Math.Min(nameBytes.Length, 32));
        stream.Write(header, 0, header.Length);

        foreach (var chip in chips)
        {
            if (chip.Data.Length == 0 || chip.Data.Length > 0xFFFF)
                throw new ArgumentException($"A chip has {chip.Data.Length} bytes; 1 to 65535 are possible.", nameof(chips));
            var packet = new byte[0x10];
            Encoding.ASCII.GetBytes("CHIP").CopyTo(packet, 0);
            int length = 0x10 + chip.Data.Length;
            packet[4] = (byte)(length >> 24); packet[5] = (byte)(length >> 16); packet[6] = (byte)(length >> 8); packet[7] = (byte)length;
            packet[8] = (byte)(chip.ChipType >> 8); packet[9] = (byte)chip.ChipType;
            packet[0xA] = (byte)(chip.Bank >> 8); packet[0xB] = (byte)chip.Bank;
            packet[0xC] = (byte)(chip.LoadAddress >> 8); packet[0xD] = (byte)chip.LoadAddress;
            packet[0xE] = (byte)(chip.Data.Length >> 8); packet[0xF] = (byte)chip.Data.Length;
            stream.Write(packet, 0, packet.Length);
            stream.Write(chip.Data, 0, chip.Data.Length);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Builds a normal cartridge (hardware type 0) from a ROM image: up to 8192 bytes at $8000 give an 8K cartridge
    /// (EXROM low, GAME high), up to 16384 bytes a 16K cartridge ($8000-$BFFF, both lines low). With
    /// <paramref name="ultimax"/> the image (up to 8192 bytes) is placed at $E000 in place of the KERNAL
    /// (EXROM high, GAME low). Shorter images are filled with $FF.
    /// </summary>
    public static byte[] BuildNormalCrt(string name, ReadOnlySpan<byte> rom, bool ultimax = false)
    {
        if (rom.Length == 0) throw new ArgumentException("The ROM image is empty.", nameof(rom));
        int limit = ultimax ? 8192 : 16384;
        if (rom.Length > limit) throw new ArgumentException($"The ROM image has {rom.Length} bytes; a normal cartridge holds {limit}.", nameof(rom));
        int size = rom.Length <= 8192 ? 8192 : 16384;
        var image = new byte[size];
        image.AsSpan().Fill(0xFF);
        if (ultimax) rom.CopyTo(image.AsSpan(size - rom.Length));   // the vectors are at the end
        else rom.CopyTo(image);
        if (ultimax)
            return BuildCrt(name, new[] { new CrtChip(0xE000, image) }, exrom: true, game: false);
        return BuildCrt(name, new[] { new CrtChip(0x8000, image) }, exrom: false, game: size == 8192);
    }

    #endregion
}
