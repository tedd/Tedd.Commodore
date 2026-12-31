using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private readonly Dictionary<string, byte[]> _states = new(StringComparer.OrdinalIgnoreCase);

    private void RegisterStateTools()
    {
        Add("state",
            "Machine snapshots (save states): the complete machine - CPU down to the cycle inside an instruction, RAM, every chip, the disk drive and its disk, cartridge hardware - frozen and brought back later. 'save' stores a snapshot under a name in memory and/or in a file; 'load' brings the machine back to it (execution continues exactly where it was saved); 'list' and 'drop' manage the stored snapshots. " +
            "Use it to return to a known point instead of booting and loading again: save once after the program has loaded, then load before every experiment - the cycle counts that follow are identical every time. A snapshot holds no ROM images: it is loaded into a machine of the same model with the same ROMs. (To stop and continue a live machine without saving, use pause and resume; to compare memory before and after, use mem_snapshot.)",
            Schema().Enum("action", "Default save.", new[] { "save", "load", "list", "drop" })
                    .String("name", "Name of the snapshot in memory. Default 'default'.")
                    .String("path", "save: also write the snapshot to this file on the host (gzip compressed). load: read it from this file.")
                    .Bool("any_roms", "load: accept a snapshot that was saved with other ROM images. Default false."),
            State);
    }

    /// <summary>The complete state of the machine as bytes (see <see cref="MachineState"/>).</summary>
    public byte[] SaveState()
    {
        byte[] state = Array.Empty<byte>();
        Exclusive(() => state = MachineState.Save(Machine));
        return state;
    }

    /// <summary>Brings the machine back to a state made by <see cref="SaveState"/>.</summary>
    public void LoadState(ReadOnlySpan<byte> state, bool requireSameRoms = true)
    {
        byte[] copy = state.ToArray();
        Exclusive(() => ApplyState(copy, requireSameRoms));
    }

    private void ApplyState(byte[] state, bool requireSameRoms)
    {
        MachineState.Load(Machine, state, requireSameRoms);
        Debugger.NotifyReset();
        Present();
    }

    private ToolResult State(ToolArgs args)
    {
        string action = args.Str("action") ?? "save";
        string name = args.Str("name") ?? "default";
        string? path = args.Str("path");
        switch (action)
        {
            case "save":
            {
                byte[] state;
                try
                {
                    state = MachineState.Save(Machine);
                }
                catch (MachineStateException ex)
                {
                    throw new ToolException(ex.Message);
                }
                _states[name] = state;
                var sb = new StringBuilder();
                sb.Append($"Snapshot '{name}' saved: {Num(state.Length)} bytes, machine at cycle {Num(Machine.Cycles)}, frame {Num(Machine.Frames)}, raster line {Machine.Vic.RasterLine} cycle {Machine.Vic.RasterCycle}.\n");
                if (path is not null)
                {
                    string full = Path.GetFullPath(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    using (var file = File.Create(full))
                    using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
                        gzip.Write(state, 0, state.Length);
                    sb.Append($"Written to {full} ({Num(new FileInfo(full).Length)} bytes).\n");
                }
                sb.Append("CPU: ").Append(CpuLine()).Append('\n');
                return ToolResult.FromText(sb.ToString());
            }
            case "load":
            {
                byte[] state;
                string source;
                if (path is not null)
                {
                    string full = Path.GetFullPath(path);
                    if (!File.Exists(full)) throw new ToolException($"File not found: {full}");
                    state = ReadStateFile(full);
                    source = full;
                }
                else if (_states.TryGetValue(name, out byte[]? stored))
                {
                    state = stored;
                    source = $"'{name}'";
                }
                else
                {
                    throw new ToolException($"There is no snapshot '{name}'. Stored: {(_states.Count == 0 ? "none" : string.Join(", ", _states.Keys))}. Use action=save first, or give a path.");
                }
                try
                {
                    ApplyState(state, !args.Bool("any_roms"));
                }
                catch (MachineStateException ex)
                {
                    throw new ToolException(ex.Message);
                }
                return ToolResult.FromText($"Snapshot {source} loaded. Breakpoints, symbols, the trace and the profile are as they were before the load.\n" + StatusText());
            }
            case "list":
            {
                if (_states.Count == 0) return ToolResult.FromText("No snapshots in memory.\n");
                var sb = new StringBuilder();
                foreach (var pair in _states)
                {
                    var header = MachineState.ReadHeader(pair.Value);
                    sb.Append($"{pair.Key}: {Num(pair.Value.Length)} bytes, saved at cycle {Num(header.Cycles)}\n");
                }
                return ToolResult.FromText(sb.ToString());
            }
            case "drop":
                if (args.Has("name"))
                    return ToolResult.FromText(_states.Remove(name) ? $"Snapshot '{name}' removed.\n" : $"There is no snapshot '{name}'.\n");
                int count = _states.Count;
                _states.Clear();
                return ToolResult.FromText($"{count} snapshot(s) removed.\n");
            default:
                throw new ToolException($"Unknown action '{action}'. Use save, load, list or drop.");
        }
    }

    /// <summary>Reads a state file written by the state tool (gzip) or a raw state.</summary>
    public static byte[] ReadStateFile(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length < 2 || raw[0] != 0x1F || raw[1] != 0x8B) return raw;
        try
        {
            using var gzip = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            using var result = new MemoryStream();
            gzip.CopyTo(result);
            return result.ToArray();
        }
        catch (InvalidDataException)
        {
            throw new ToolException($"{path} is not a machine state file.");
        }
    }
}
