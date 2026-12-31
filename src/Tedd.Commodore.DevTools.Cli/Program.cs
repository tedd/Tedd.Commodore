using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.DevTools.Mcp;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.DevTools.Cli;

/// <summary>c64dev: a headless Commodore 64 / 128 with the development tools, for AI agents and scripts.</summary>
internal static class Program
{
    private const string Usage = """
        c64dev - headless cycle-exact Commodore 64 / 128 with a debugger for AI agents

        Usage:
          c64dev mcp [options]                 MCP server on standard input/output (for Claude Code, Claude Desktop, Cursor, ...)
          c64dev serve [--port 6464] [options] MCP server on http://localhost:<port>/mcp, plus GET /tools and POST /tools/<name>
          c64dev call <tool> [json] [options]  Boot a machine, call one tool, print the result
          c64dev script <file> [options]       Call tools from a file: one per line, "<tool> <json arguments>" (# starts a comment)
          c64dev tools                         List the tools with their arguments
          c64dev fetch-openroms [directory]    Download the free OpenROMs C64 ROM images (default: ~/.c64dev/roms)

        Options:
          --machine c64|c128   Machine model (default c64)
          --roms <directory>   ROM images (default: $C64_ROMS / $C128_ROMS, ./roms, ~/.c64dev/roms)
          --ntsc               NTSC timing instead of PAL
          --no-drive           Do not attach the 1541 disk drive
          --80                 C128: boot on the 80-column screen
          --load <file>        Load a .prg/.t64/.d64/.crt after boot (--no-run: do not start it)
          --no-boot            Do not run to the BASIC READY prompt first
          --out <directory>    call/script: save returned images here as PNG

        ROM images: the C64 needs basic, kernal and chargen (8192 + 8192 + 4096 bytes); original Commodore ROMs,
        or the free OpenROMs ("c64dev fetch-openroms"). The 1541 and the C128 need their original ROMs.
        """;

    private sealed class Options
    {
        public string Machine = "c64";
        public string? Roms;
        public bool Ntsc, NoDrive, Columns80, NoBoot, NoRun;
        public string? Load, Out;
        public int Port = 6464;
        public readonly List<string> Positional = new();
    }

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help" or "/?")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }
        string command = args[0];
        Options options;
        try
        {
            options = Parse(args.AsSpan(1));
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        try
        {
            switch (command)
            {
                case "fetch-openroms":
                    return FetchOpenRoms(options.Positional.Count > 0 ? options.Positional[0] : DefaultRomDirectory());
                case "mcp":
                {
                    using var host = CreateHost(options);
                    StdioTransport.Run(new McpServer(host));
                    return 0;
                }
                case "serve":
                {
                    using var host = CreateHost(options);
                    using var http = new HttpTransport(new McpServer(host), options.Port);
                    Console.Error.WriteLine($"c64dev: {host.Machine.Model} ready. MCP endpoint {http.Url} (Ctrl+C to stop)");
                    using var stop = new ManualResetEventSlim();
                    Console.CancelKeyPress += (_, e) =>
                    {
                        e.Cancel = true;
                        stop.Set();
                    };
                    http.Start();
                    stop.Wait();
                    return 0;
                }
                case "tools":
                    return ListTools(options);
                case "call":
                {
                    if (options.Positional.Count == 0) throw new ArgumentException("call needs a tool name. 'c64dev tools' lists them.");
                    using var host = CreateHost(options);
                    string json = options.Positional.Count > 1 ? options.Positional[1] : "{}";
                    return Print(host.Call(options.Positional[0], json), options, 0) ? 0 : 3;
                }
                case "script":
                {
                    if (options.Positional.Count == 0) throw new ArgumentException("script needs a file name.");
                    using var host = CreateHost(options);
                    return RunScript(host, options.Positional[0], options);
                }
                default:
                    Console.Error.WriteLine($"Unknown command '{command}'.\n");
                    Console.Error.WriteLine(Usage);
                    return 1;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or HttpRequestException or System.Net.HttpListenerException)
        {
            Console.Error.WriteLine("c64dev: " + e.Message);
            return 2;
        }
    }

    private static Options Parse(ReadOnlySpan<string> args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next(ReadOnlySpan<string> all) => i + 1 < all.Length ? all[++i] : throw new ArgumentException($"{a} needs a value.");
            switch (a)
            {
                case "--machine": o.Machine = Next(args).ToLowerInvariant(); break;
                case "--roms": o.Roms = Next(args); break;
                case "--ntsc": o.Ntsc = true; break;
                case "--pal": o.Ntsc = false; break;
                case "--no-drive": o.NoDrive = true; break;
                case "--80": o.Columns80 = true; break;
                case "--no-boot": o.NoBoot = true; break;
                case "--no-run": o.NoRun = true; break;
                case "--load": o.Load = Next(args); break;
                case "--out": o.Out = Next(args); break;
                case "--port":
                    if (!int.TryParse(Next(args), out o.Port) || o.Port is < 1 or > 65535) throw new ArgumentException("--port needs a number 1-65535.");
                    break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unknown option {a}. Run c64dev --help.");
                    o.Positional.Add(a);
                    break;
            }
        }
        if (o.Machine is not ("c64" or "c128")) throw new ArgumentException("--machine must be c64 or c128.");
        return o;
    }

    private static string DefaultRomDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".c64dev", "roms");

    private static DevToolsHost CreateHost(Options options)
    {
        EmulatorSession session;
        string home = DefaultRomDirectory();
        if (options.Machine == "c128")
        {
            C128RomSet? roms = options.Roms is not null ? C128RomSet.Load(options.Roms)
                : C128RomSet.TryLoadDefault() ?? (C128RomSet.HasRoms(home) ? C128RomSet.Load(home) : null);
            if (roms is null)
                throw new ArgumentException("No Commodore 128 ROM images found. Put the original C128 ROMs (basiclo, basichi, kernal, chargen and the C64 ROMs) into a directory and pass --roms <directory> or set C128_ROMS. There is no free replacement for the C128 ROMs.");
            session = new EmulatorSession(roms, attachDrive: !options.NoDrive, columns80: options.Columns80);
        }
        else
        {
            RomSet? roms = options.Roms is not null ? RomSet.Load(options.Roms) : RomSet.TryLoadDefault() ?? TryLoad(home);
            if (roms is null)
                throw new ArgumentException($"No Commodore 64 ROM images found. Run 'c64dev fetch-openroms' to download the free OpenROMs into {home}, or put basic.bin, kernal.bin and chargen.bin into a directory and pass --roms <directory> (or set C64_ROMS).");
            session = new EmulatorSession(roms, attachDrive: !options.NoDrive);
        }
        if (options.Ntsc) session.VideoStandard = VideoStandard.Ntsc;

        var host = new DevToolsHost(session);
        if (!options.NoBoot)
        {
            int frames = host.RunUntilReady(900);
            if (frames < 0) Console.Error.WriteLine("c64dev: BASIC did not reach READY within 900 frames; continuing.");
        }
        if (options.Load is not null)
        {
            string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["path"] = Path.GetFullPath(options.Load), ["run"] = !options.NoRun });
            var result = host.Call("machine_load", json);
            if (result.IsError) throw new ArgumentException(result.Text);
            Console.Error.WriteLine("c64dev: " + result.Text.TrimEnd());
        }
        return host;
    }

    private static RomSet? TryLoad(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? RomSet.Load(directory) : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool Print(ToolResult result, Options options, int index)
    {
        int image = 0;
        foreach (var item in result.Content)
        {
            if (item.Text is { } text)
            {
                (result.IsError ? Console.Error : Console.Out).WriteLine(text.TrimEnd());
            }
            else if (item.Png is { } png)
            {
                if (options.Out is null)
                {
                    Console.WriteLine($"[image, {png.Length} bytes PNG: pass --out <directory> or the tool's 'path' argument to save it]");
                    continue;
                }
                Directory.CreateDirectory(options.Out);
                string path = Path.Combine(options.Out, $"image-{index:000}-{image++}.png");
                File.WriteAllBytes(path, png);
                Console.WriteLine($"[image saved to {Path.GetFullPath(path)}]");
            }
        }
        return !result.IsError;
    }

    private static int RunScript(DevToolsHost host, string file, Options options)
    {
        int n = 0, failed = 0;
        foreach (string raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int space = line.IndexOfAny(new[] { ' ', '\t' });
            string tool = space < 0 ? line : line[..space];
            string json = space < 0 ? "{}" : line[(space + 1)..].Trim();
            Console.WriteLine($"--- {tool} {json}");
            if (!Print(host.Call(tool, json), options, n)) failed++;
            n++;
        }
        return failed == 0 ? 0 : 3;
    }

    private static int ListTools(Options options)
    {
        // The tool list does not depend on the ROMs: a machine with empty ROM images is enough to build it.
        var roms = new RomSet(new byte[RomSet.BasicSize], new byte[RomSet.KernalSize], new byte[RomSet.CharSize], null, "", "none");
        using var host = new DevToolsHost(new EmulatorSession(roms, attachDrive: false));
        foreach (var tool in host.Tools)
        {
            Console.WriteLine(tool.Name);
            Console.WriteLine("    " + tool.Description);
            if (tool.InputSchema["properties"] is System.Text.Json.Nodes.JsonObject properties)
            {
                var required = new HashSet<string>();
                if (tool.InputSchema["required"] is System.Text.Json.Nodes.JsonArray list)
                    foreach (var r in list)
                        if (r is not null) required.Add(r.GetValue<string>());
                foreach (var (name, schema) in properties)
                {
                    string description = schema?["description"]?.GetValue<string>() ?? "";
                    string values = schema?["enum"] is System.Text.Json.Nodes.JsonArray e ? " [" + string.Join("|", e) + "]" : "";
                    Console.WriteLine($"      {name}{(required.Contains(name) ? " (required)" : "")}{values}: {description}");
                }
            }
            Console.WriteLine();
        }
        return 0;
    }

    private static int FetchOpenRoms(string directory)
    {
        const string source = "https://raw.githubusercontent.com/MEGA65/open-roms/master/";
        (string Remote, string Local, int Size)[] files =
        {
            ("bin/basic_generic.rom", "basic.bin", 8192),
            ("bin/kernal_generic.rom", "kernal.bin", 8192),
            ("bin/chargen_openroms.rom", "chargen.bin", 4096),
            ("LICENSE", "LICENSE", 0),
            ("COPYING.LESSER", "COPYING.LESSER", 0),
        };
        Directory.CreateDirectory(directory);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("c64dev");
        foreach (var (remote, local, size) in files)
        {
            byte[] data = client.GetByteArrayAsync(source + remote).GetAwaiter().GetResult();
            if (size > 0 && data.Length != size)
                throw new InvalidDataException($"{remote}: expected {size} bytes, got {data.Length}.");
            File.WriteAllBytes(Path.Combine(directory, local), data);
            Console.WriteLine($"{local,-16} {data.Length,6} bytes");
        }
        Console.WriteLine($"OpenROMs (LGPL-3.0, https://github.com/MEGA65/open-roms) saved to {Path.GetFullPath(directory)}.");
        Console.WriteLine("They replace the C64 BASIC, KERNAL and character ROMs. There is no 1541 ROM among them: the machine runs without a disk drive; programs are loaded with machine_load (.prg).");
        return 0;
    }
}
