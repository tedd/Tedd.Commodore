using System;
using System.IO;
using System.Text;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.IO;
using Tedd.Commodore.Emulator.Tools;
using Tedd.Commodore.Emulator.Video;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private static readonly string[] ChipNames = { "vic", "sid", "cia1", "cia2", "mmu", "vdc", "port" };

    private void RegisterVideoTools()
    {
        Add("screenshot",
            "The picture the machine shows now, as a PNG image (returned to you, and saved when 'path' is given). On a stopped machine the frame buffer holds the current frame down to the raster position and the previous frame below it; run to a frame end (step mode=frame) for a clean picture.",
            Schema().String("path", "Also save the PNG to this file on the host.")
                    .Enum("source", "C128: which video chip. Default: the one the machine displays.", new[] { "auto", "vic", "vdc" })
                    .Bool("full", "VIC-II: the whole raster frame including the blanking area instead of the visible part. Default false.")
                    .Int("scale", "Integer magnification 1-4. Default 1.")
                    .Bool("image", "Return the image itself. Default true; false returns only the description (use with path)."),
            Screenshot);

        Add("screen_text",
            "The text on the screen (screen memory converted to ASCII, 25 lines of 40 characters; the 80-column screen of a C128 with source=vdc). The fastest way to read what a program printed.",
            Schema().Enum("source", "Default: the screen the machine displays.", new[] { "auto", "vic", "vdc" }),
            ScreenText);

        Add("sprite_get",
            "The eight VIC-II sprites: position, colours, flags, data pointer and data address, DMA state and collisions. With 'sprite' also the 63 data bytes and the shape as text; with image=true a PNG of all eight shapes.",
            Schema().Int("sprite", "Sprite number 0-7 for the details of one sprite.")
                    .Bool("image", "Return a picture of the eight sprite shapes (4x magnified). Default false."),
            SpriteGet);

        Add("sprite_set",
            "Changes a sprite: its registers (position, colour, enable, multicolour, expansion, priority), the data pointer, and the 63 bytes of shape data in the sprite bank. Shape data is written to the block the pointer selects (pointer * 64 in the VIC bank).",
            Schema().Int("sprite", "Sprite number 0-7.", required: true)
                    .Int("x", "X position 0-511.").Int("y", "Y position 0-255.")
                    .Bool("enabled", "Sprite on or off.")
                    .Int("color", "Sprite colour 0-15.")
                    .Bool("multicolor", "Multicolour mode.")
                    .Bool("expand_x", "Double width.").Bool("expand_y", "Double height.")
                    .Bool("behind", "Behind the foreground graphics.")
                    .Int("pointer", "Data pointer (0-255): the shape is at pointer * 64 in the VIC bank.")
                    .String("data", "Shape data as hex text (up to 63 bytes, 3 per row).")
                    .StringArray("rows", "Shape as up to 21 text rows of 24 characters: '.' or ' ' = transparent, anything else = set. In multicolour mode 12 characters per row: '.'/0 transparent, 1 = multicolour 0 ($D025), 2 = sprite colour, 3 = multicolour 1 ($D026).")
                    .Int("multicolor0", "Shared multicolour 0 ($D025).")
                    .Int("multicolor1", "Shared multicolour 1 ($D026)."),
            SpriteSet);

        Add("charset_get",
            "The character set the VIC-II uses now: where it is (VIC bank and address, ROM or RAM), and the 8 bytes and shape of single characters. With image=true a PNG of all 256 characters.",
            Schema().Int("char", "Screen code 0-255 of the first character to show.")
                    .Int("count", "How many characters to show as text. Default 1, at most 32.")
                    .Bool("image", "Return a picture of the whole set (16 x 16 characters, 3x magnified). Default false."),
            CharsetGet);

        Add("charset_set",
            "Changes character shapes, or moves the character set into RAM. Characters in ROM cannot be changed: first call with copy_rom_to=<address in the VIC bank, e.g. $3000> to copy the current set to RAM and point $D018 at it. Then write characters with 'char' and 'rows' or 'data'.",
            Schema().Address("copy_rom_to", "Copy the current 2 KiB set to this address inside the VIC bank ($0000-$3800 in $800 steps) and switch the VIC-II to it.")
                    .Int("char", "Screen code 0-255 of the (first) character to write.")
                    .StringArray("rows", "8 text rows of 8 characters per character: '.' or ' ' = clear, anything else = set.")
                    .String("data", "Character bytes as hex text, 8 per character."),
            CharsetSet);

        Add("chip_get",
            "State of a peripheral chip: every register with its name and value, and internal state the registers do not show (VIC-II raster, bad line, sprite DMA; SID envelope and oscillator; CIA timers; C128 MMU and VDC; the processor port).",
            Schema().Enum("chip", "Which chip.", ChipNames, required: true),
            ChipGet);

        Add("chip_set",
            "Writes a register of a peripheral chip directly, whatever the memory banking is: the same effect as the CPU writing it. Registers are numbered from 0 within the chip (VIC-II 0-46, SID 0-28, CIA 0-15, MMU 0-10, VDC 0-36).",
            Schema().Enum("chip", "Which chip.", ChipNames, required: true)
                    .Int("register", "Register number within the chip (or a full address such as $D418).", required: true)
                    .Int("value", "Byte to write.", required: true),
            ChipSet);

        Add("type_text",
            "Types text on the machine's keyboard through the KERNAL keyboard buffer (\\n = RETURN). The machine has to run for the text to be read: on a stopped machine call 'run' afterwards.",
            Schema().String("text", "Text to type, e.g. \"LOAD\\\"$\\\",8\\n\" or \"SYS 49152\\n\".", required: true),
            TypeText);

        Add("key",
            "Presses, releases or taps a key of the keyboard matrix (for programs that read the keyboard directly). Key names: A-Z, D0-D9, Return, Space, F1, F3, F5, F7, CursorDown, CursorRight, LeftShift, RightShift, Control, Commodore, RunStop, Home, Delete, Plus, Minus, Period, Comma, Colon, Semicolon, Equals, At, Asterisk, Slash, Pound, ArrowUp, ArrowLeft, Restore; C128: Escape, Tab, Alt, Help, Keypad0-9, Up, Down, Left, Right, NoScroll, LineFeed.",
            Schema().String("key", "Key name, or 'all' with action=release.", required: true)
                    .Enum("action", "Default tap: press, run 'frames' frames, release (stopped machine only).", new[] { "tap", "press", "release" })
                    .Int("frames", "tap: frames to hold the key. Default 3."),
            Key);

        Add("joystick",
            "Sets the state of a joystick. Directions and fire stay as set until changed.",
            Schema().Int("port", "Control port 1 or 2. Default 2.")
                    .Bool("up", "Up.").Bool("down", "Down.").Bool("left", "Left.").Bool("right", "Right.").Bool("fire", "Fire button.")
                    .Bool("release", "Release everything on this port first."),
            Joystick);
    }

    private VideoFrame FrameFor(string source)
    {
        switch (source)
        {
            case "vic":
                return VideoFrame.ForVic(Machine.Vic, Machine.Frames);
            case "vdc":
                if (C128 is not { } c128) throw new ToolException("The VDC exists on the C128 only.");
                c128.Vdc.Render();
                return VideoFrame.ForVdc(c128.Vdc.Frame, Machine.Frames);
            default:
                return Session.CurrentFrame;
        }
    }

    private static uint[] Scale(uint[] pixels, int width, int height, int scale)
    {
        if (scale <= 1) return pixels;
        var result = new uint[width * scale * height * scale];
        for (int y = 0; y < height * scale; y++)
        {
            int src = (y / scale) * width;
            int dst = y * width * scale;
            for (int x = 0; x < width * scale; x++)
                result[dst + x] = pixels[src + x / scale];
        }
        return result;
    }

    private ToolResult Screenshot(ToolArgs args)
    {
        var frame = FrameFor(args.Str("source", "auto")!);
        bool full = args.Bool("full") && frame.Source == VideoSource.VicII;
        int width = full ? frame.FullWidth : frame.Width;
        int height = full ? frame.FullHeight : frame.Height;
        var pixels = new uint[width * height];
        if (full)
            Array.Copy(frame.Pixels, pixels, pixels.Length);
        else
            frame.CopyVisible(pixels);
        int scale = Math.Clamp(args.Int("scale", 1), 1, 4);
        byte[] png = PngWriter.Encode(width * scale, height * scale, Scale(pixels, width, height, scale));

        var sb = new StringBuilder();
        sb.Append(frame.Source == VideoSource.Vdc ? "VDC (80 columns)" : "VIC-II").Append(' ').Append(width * scale).Append('x').Append(height * scale)
          .Append(" PNG, frame ").Append(Machine.Frames).Append(", raster ").Append(RasterText());
        if (frame.Source == VideoSource.VicII)
        {
            var vic = Machine.Vic;
            sb.Append(", border ").Append(ChipInfo.ColorNames[vic.Peek(0x20) & 15]).Append(", background ").Append(ChipInfo.ColorNames[vic.Peek(0x21) & 15]);
            if (!full) sb.Append($". Picture x = raster x - {frame.VisibleX}, y = raster line - {frame.VisibleY}");
        }
        sb.Append('\n');
        if (args.Str("path") is { Length: > 0 } path)
        {
            File.WriteAllBytes(path, png);
            sb.Append("Saved to ").Append(Path.GetFullPath(path)).Append('\n');
        }
        var result = ToolResult.FromText(sb.ToString());
        if (args.Bool("image", true)) result.AddImage(png);
        return result;
    }

    private ToolResult ScreenText(ToolArgs args)
    {
        string source = args.Str("source", "auto")!;
        bool vdc = source == "vdc" || (source == "auto" && Session.ShowingVdc);
        if (vdc)
        {
            if (C128 is not { } c128) throw new ToolException("The VDC exists on the C128 only.");
            return ToolResult.FromText(c128.GetVdcScreenText());
        }
        return ToolResult.FromText(Machine.GetScreenText());
    }

    private ToolResult SpriteGet(ToolArgs args)
    {
        var snapshot = SpriteSnapshot.Capture(Machine.Vic, Machine.VicBank);
        var sb = new StringBuilder();
        sb.Append("VIC bank $").Append(snapshot.BankBase.ToString("X4")).Append(", pointers at $").Append((snapshot.BankBase + snapshot.VideoMatrix + 0x3F8).ToString("X4"))
          .Append(", multicolour 0 ").Append(ChipInfo.ColorNames[snapshot.MulticolorColor0]).Append(", multicolour 1 ").Append(ChipInfo.ColorNames[snapshot.MulticolorColor1])
          .Append(", ").Append(snapshot.ActiveDmaCount).Append(" sprite(s) with DMA on (2 stolen cycles per line each)\n");
        sb.Append(" #  on     x    y  colour       mc  xx  yy  behind  ptr  data    dma  collisions\n");
        foreach (var s in snapshot.Sprites)
        {
            string hit = (s.SpriteCollision ? "sprite " : "") + (s.DataCollision ? "data" : "");
            sb.Append($" {s.Index}  {(s.Enabled ? "yes" : "no "),-3} {s.X,4} {s.Y,4}  {ChipInfo.ColorNames[s.Color],-11}  {Flag(s.Multicolor)}   {Flag(s.ExpandX)}   {Flag(s.ExpandY)}   {Flag(s.BehindForeground)}       ${s.Pointer:X2}  ${s.CpuDataAddress:X4}   {Flag(s.DmaActive)}   {hit}\n");
        }
        sb.Append("(x and y are the raster coordinates of the registers; the top left corner of the 40x25 text area is x=24, y=50.)\n");

        if (args.OptInt("sprite") is { } n)
        {
            if (n is < 0 or > 7) throw new ToolException("Sprite number must be 0-7.");
            var s = snapshot[n];
            sb.Append("\nSprite ").Append(n).Append(" data at $").Append(s.CpuDataAddress.ToString("X4")).Append(s.Multicolor ? " (multicolour: 0 transparent, 1 = $D025, 2 = sprite colour, 3 = $D026)" : " (# = set)").Append('\n');
            for (int row = 0; row < SpriteSnapshot.Height; row++)
            {
                int bits = (s.Data[row * 3] << 16) | (s.Data[row * 3 + 1] << 8) | s.Data[row * 3 + 2];
                if (s.Multicolor)
                    for (int pair = 0; pair < 12; pair++)
                    {
                        int v = (bits >> (22 - pair * 2)) & 3;
                        sb.Append(v == 0 ? '.' : (char)('0' + v));
                    }
                else
                    for (int x = 0; x < 24; x++) sb.Append(((bits >> (23 - x)) & 1) != 0 ? '#' : '.');
                sb.Append("   ").Append(s.Data[row * 3].ToString("X2")).Append(' ').Append(s.Data[row * 3 + 1].ToString("X2")).Append(' ').Append(s.Data[row * 3 + 2].ToString("X2")).Append('\n');
            }
        }

        var result = ToolResult.FromText(sb.ToString());
        if (args.Bool("image"))
        {
            const int scale = 4, gap = 4;
            int cell = SpriteSnapshot.Width * scale + gap;
            int width = cell * 8 + gap, height = SpriteSnapshot.Height * scale + gap * 2;
            var pixels = new uint[width * height];
            uint backdrop = VicII.Palette[snapshot.BackgroundColor];
            Array.Fill(pixels, 0xFF404040u);
            var indices = new byte[SpriteSnapshot.Width * SpriteSnapshot.Height];
            for (int i = 0; i < 8; i++)
            {
                snapshot[i].Render(indices);
                for (int y = 0; y < SpriteSnapshot.Height * scale; y++)
                    for (int x = 0; x < SpriteSnapshot.Width * scale; x++)
                    {
                        byte c = indices[(y / scale) * SpriteSnapshot.Width + x / scale];
                        pixels[(gap + y) * width + gap + i * cell + x] = c == SpriteSnapshot.Transparent ? backdrop : VicII.Palette[c & 15];
                    }
            }
            result.AddImage(PngWriter.Encode(width, height, pixels));
        }
        return result;
    }

    private static string Flag(bool value) => value ? "x" : "-";

    private void VicBit(int register, int bit, bool? value)
    {
        if (value is not { } v) return;
        var vic = Machine.Vic;
        byte current = vic.Peek(register);
        vic.Write(register, (byte)(v ? current | (1 << bit) : current & ~(1 << bit)));
    }

    private int VicRamBase => (Machine.VicBank << 14) | (C128 is { } c ? c.Mmu.VicRamBank << 16 : 0);

    private ToolResult SpriteSet(ToolArgs args)
    {
        int n = args.RequiredInt("sprite");
        if (n is < 0 or > 7) throw new ToolException("Sprite number must be 0-7.");
        var vic = Machine.Vic;
        var sb = new StringBuilder();
        if (args.OptInt("x") is { } x)
        {
            if (x is < 0 or > 511) throw new ToolException("x must be 0-511.");
            vic.Write(n * 2, (byte)x);
            VicBit(0x10, n, x > 255);
        }
        if (args.Has("y")) vic.Write(n * 2 + 1, Byte(args, "y"));
        if (args.Has("color")) vic.Write(0x27 + n, (byte)(args.RequiredInt("color") & 15));
        if (args.Has("multicolor0")) vic.Write(0x25, (byte)(args.RequiredInt("multicolor0") & 15));
        if (args.Has("multicolor1")) vic.Write(0x26, (byte)(args.RequiredInt("multicolor1") & 15));
        VicBit(0x15, n, args.OptBool("enabled"));
        VicBit(0x1C, n, args.OptBool("multicolor"));
        VicBit(0x1D, n, args.OptBool("expand_x"));
        VicBit(0x17, n, args.OptBool("expand_y"));
        VicBit(0x1B, n, args.OptBool("behind"));

        byte[] ram = Machine.Ram;
        int ramBase = VicRamBase;
        int matrix = (vic.Peek(0x18) & 0xF0) << 6;
        int pointerAddress = ramBase + matrix + 0x3F8 + n;
        if (args.Has("pointer"))
        {
            ram[pointerAddress] = Byte(args, "pointer");
            sb.Append("Pointer at $").Append((pointerAddress & 0xFFFF).ToString("X4")).Append(" set to $").Append(ram[pointerAddress].ToString("X2")).Append('\n');
        }
        int dataAddress = ramBase + (ram[pointerAddress] << 6);

        byte[]? data = null;
        if (args.Str("data") is { Length: > 0 } hex)
        {
            data = AsmText.ParseHex(hex);
            if (data.Length > 64) throw new ToolException("Sprite data is at most 63 bytes (64 with the padding byte).");
        }
        else if (args.Has("rows"))
        {
            string[] rows = args.Strings("rows");
            if (rows.Length > SpriteSnapshot.Height) throw new ToolException("A sprite has 21 rows.");
            bool multicolor = (vic.Peek(0x1C) & (1 << n)) != 0;
            data = new byte[rows.Length * 3];
            for (int row = 0; row < rows.Length; row++)
            {
                string text = rows[row];
                int bits = 0;
                if (multicolor)
                {
                    if (text.Length > 12) throw new ToolException($"Row {row}: a multicolour row has 12 characters.");
                    for (int i = 0; i < text.Length; i++)
                    {
                        int v = text[i] switch { '1' => 1, '2' => 2, '3' => 3, '.' or ' ' or '0' => 0, _ => 2 };
                        bits |= v << (22 - i * 2);
                    }
                }
                else
                {
                    if (text.Length > 24) throw new ToolException($"Row {row}: a row has 24 characters.");
                    for (int i = 0; i < text.Length; i++)
                        if (text[i] is not ('.' or ' ' or '0')) bits |= 1 << (23 - i);
                }
                data[row * 3] = (byte)(bits >> 16);
                data[row * 3 + 1] = (byte)(bits >> 8);
                data[row * 3 + 2] = (byte)bits;
            }
        }
        if (data is not null)
        {
            Array.Copy(data, 0, ram, dataAddress, data.Length);
            Cpu.InvalidateCode();
            sb.Append(data.Length).Append(" byte(s) of shape data written to $").Append((dataAddress & 0xFFFF).ToString("X4")).Append(IsC128 ? $" (RAM bank {dataAddress >> 16})" : "").Append('\n');
            if ((dataAddress & 0x3000) == 0x1000 && (Machine.VicBank & 1) == 0)
                sb.Append("Warning: in this VIC bank $1000-$1FFF shows the character ROM to the VIC-II, so the sprite will not show this data. Use a pointer outside $40-$7F.\n");
        }
        var s = SpriteSnapshot.Capture(vic, Machine.VicBank)[n];
        sb.Append($"Sprite {n}: {(s.Enabled ? "on" : "off")}, x={s.X} y={s.Y}, colour {ChipInfo.ColorNames[s.Color]}, {(s.Multicolor ? "multicolour" : "hires")}, pointer ${s.Pointer:X2} -> data ${s.CpuDataAddress:X4}\n");
        return ToolResult.FromText(sb.ToString());
    }

    private static void AppendGlyph(StringBuilder sb, ReadOnlySpan<byte> glyph)
    {
        for (int row = 0; row < 8; row++)
        {
            for (int x = 0; x < 8; x++) sb.Append((glyph[row] & (0x80 >> x)) != 0 ? '#' : '.');
            sb.Append("   $").Append(glyph[row].ToString("X2")).Append('\n');
        }
    }

    private ToolResult CharsetGet(ToolArgs args)
    {
        var vic = Machine.Vic;
        var set = CharacterSet.FromVic(vic, Machine.VicBank);
        byte d018 = vic.Peek(0x18);
        var sb = new StringBuilder();
        sb.Append("Character set at $").Append((set.BankBase + set.VicAddress).ToString("X4")).Append(" (VIC bank $").Append(set.BankBase.ToString("X4")).Append(" + $").Append(set.VicAddress.ToString("X4"))
          .Append(", $D018 = $").Append(d018.ToString("X2")).Append("): ").Append(set.IsRomShadow ? "character ROM (read only; use charset_set copy_rom_to to move it to RAM)" : "RAM").Append('\n');
        sb.Append("Screen memory at $").Append(Machine.ScreenAddress.ToString("X4")).Append('\n');
        if (args.OptInt("char") is { } first)
        {
            if (first is < 0 or > 255) throw new ToolException("char must be 0-255.");
            int count = Math.Clamp(args.Int("count", 1), 1, 32);
            for (int i = first; i < Math.Min(256, first + count); i++)
            {
                sb.Append("\nScreen code ").Append(i).Append(" ($").Append(i.ToString("X2")).Append(") at $").Append((set.BankBase + set.VicAddress + i * 8).ToString("X4")).Append('\n');
                AppendGlyph(sb, set.Glyph(i));
            }
        }
        var result = ToolResult.FromText(sb.ToString());
        if (args.Bool("image"))
        {
            const int scale = 3, cell = 8 * scale + 1;
            int size = cell * 16 + 1;
            var pixels = new uint[size * size];
            Array.Fill(pixels, 0xFF303030u);
            for (int i = 0; i < 256; i++)
            {
                var glyph = set.Glyph(i);
                int ox = 1 + (i % 16) * cell, oy = 1 + (i / 16) * cell;
                for (int y = 0; y < 8 * scale; y++)
                    for (int x = 0; x < 8 * scale; x++)
                        pixels[(oy + y) * size + ox + x] = (glyph[y / scale] & (0x80 >> (x / scale))) != 0 ? 0xFFFFFFFFu : 0xFF000000u;
            }
            result.AddImage(PngWriter.Encode(size, size, pixels));
        }
        return result;
    }

    private ToolResult CharsetSet(ToolArgs args)
    {
        var vic = Machine.Vic;
        byte[] ram = Machine.Ram;
        int ramBase = VicRamBase;
        var sb = new StringBuilder();
        if (args.Has("copy_rom_to"))
        {
            int target = args.RequiredInt("copy_rom_to") & 0x3FFF;
            if ((target & 0x7FF) != 0) throw new ToolException("copy_rom_to must be a multiple of $800 inside the VIC bank ($0000, $0800, ... $3800).");
            if ((target & 0x3000) == 0x1000 && (Machine.VicBank & 1) == 0)
                throw new ToolException("In this VIC bank $1000-$1FFF shows the character ROM to the VIC-II; choose another address, for example $3000.");
            var current = CharacterSet.FromVic(vic, Machine.VicBank);
            current.Data.CopyTo(ram.AsSpan(ramBase + target, CharacterSet.SetSize));
            vic.Write(0x18, CharacterSet.D018For(target, vic.Peek(0x18)));
            Cpu.InvalidateCode();
            sb.Append("Copied the current set (2048 bytes) to RAM at $").Append(((ramBase + target) & 0xFFFF).ToString("X4")).Append(" and set $D018 to $").Append(vic.Peek(0x18).ToString("X2"))
              .Append(". A program that writes $D018 itself (the KERNAL does on RUN/STOP-RESTORE) switches back.\n");
        }

        if (args.Has("char"))
        {
            int index = args.RequiredInt("char");
            if (index is < 0 or > 255) throw new ToolException("char must be 0-255.");
            var set = CharacterSet.FromVic(vic, Machine.VicBank);
            if (set.IsRomShadow) throw new ToolException("The VIC-II reads its characters from ROM. Call charset_set with copy_rom_to (for example $3000) first.");
            byte[] data;
            if (args.Str("data") is { Length: > 0 } hex)
            {
                data = AsmText.ParseHex(hex);
            }
            else
            {
                string[] rows = args.Strings("rows");
                if (rows.Length == 0) throw new ToolException("Give 'rows' or 'data'.");
                data = new byte[rows.Length];
                for (int row = 0; row < rows.Length; row++)
                {
                    if (rows[row].Length > 8) throw new ToolException($"Row {row}: a character row has 8 characters.");
                    for (int i = 0; i < rows[row].Length; i++)
                        if (rows[row][i] is not ('.' or ' ' or '0')) data[row] |= (byte)(0x80 >> i);
                }
            }
            if (index * 8 + data.Length > CharacterSet.SetSize) throw new ToolException("The data runs past the end of the character set.");
            int address = ramBase + set.VicAddress + index * 8;
            Array.Copy(data, 0, ram, address, data.Length);
            Cpu.InvalidateCode();
            sb.Append(data.Length).Append(" byte(s) written to $").Append((address & 0xFFFF).ToString("X4")).Append(" (screen code ").Append(index).Append(")\n");
            AppendGlyph(sb, CharacterSet.FromVic(vic, Machine.VicBank).Glyph(index));
        }
        if (sb.Length == 0) throw new ToolException("Give 'copy_rom_to', or 'char' with 'rows' or 'data'.");
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult ChipGet(ToolArgs args)
    {
        string chip = args.RequiredStr("chip").ToLowerInvariant();
        var sb = new StringBuilder();
        switch (chip)
        {
            case "vic":
            {
                var vic = Machine.Vic;
                sb.Append("VIC-II ").Append(vic.IsVicIIe ? "(8564/8566 VIC-IIe) " : "").Append(vic.Standard).Append(": raster line ").Append(vic.RasterLine).Append(" cycle ").Append(vic.RasterCycle)
                  .Append(" of ").Append(vic.CurrentLinesPerFrame).Append('x').Append(vic.CurrentCyclesPerLine).Append(", ").Append(vic.BadLine ? "BAD LINE, " : "").Append(vic.DisplayState ? "display state" : "idle state")
                  .Append(", BA ").Append(vic.Ba ? "high" : "LOW (CPU halted)").Append(", IRQ ").Append(vic.Irq ? "asserted" : "idle").Append('\n');
                sb.Append("VIC bank $").Append((Machine.VicBank << 14).ToString("X4")).Append(", screen $").Append(Machine.ScreenAddress.ToString("X4")).Append(", sprite DMA: ");
                for (int i = 0; i < 8; i++) sb.Append(vic.SpriteDma(i) ? (char)('0' + i) : '-');
                sb.Append('\n');
                for (int r = 0; r <= 0x30; r++)
                {
                    if (r >= 0x2F && !vic.IsVicIIe) break;
                    byte v = vic.Peek(r);
                    string meaning = ChipInfo.Describe(0xD000 + r, v, IsC128);
                    sb.Append("$D0").Append(r.ToString("X2")).Append(" (").Append(r.ToString().PadLeft(2)).Append(") = $").Append(v.ToString("X2")).Append("  ").Append(ChipInfo.Vic(r)).Append(meaning.Length > 0 ? ": " + meaning : "").Append('\n');
                }
                break;
            }
            case "sid":
            {
                var sid = Machine.Sid;
                sb.Append("SID 6581 (write-only registers are shown as last written)\n");
                for (int voice = 0; voice < 3; voice++)
                {
                    int b = voice * 7;
                    int freq = sid.Peek(b) | (sid.Peek(b + 1) << 8);
                    int pw = (sid.Peek(b + 2) | (sid.Peek(b + 3) << 8)) & 0xFFF;
                    double hz = freq * Machine.CurrentClockFrequency / 16777216.0;
                    sb.Append(FormattableString.Invariant($"Voice {voice + 1}: freq ${freq:X4} ({hz:0.0} Hz), pulse ${pw:X3}, control ${sid.Peek(b + 4):X2} ({ChipInfo.SidControl(sid.Peek(b + 4))}), AD ${sid.Peek(b + 5):X2}, SR ${sid.Peek(b + 6):X2}; envelope level {sid.PeekEnvelope(voice)}, oscillator ${sid.PeekAccumulator(voice):X6}\n"));
                }
                int cutoff = (sid.Peek(21) & 7) | (sid.Peek(22) << 3);
                sb.Append(FormattableString.Invariant($"Filter: cutoff {cutoff} ({Emulator.Audio.Sid6581.CutoffFrequencyHz(cutoff):0} Hz), {ChipInfo.Describe(0xD417, sid.Peek(23), false)}; {ChipInfo.Describe(0xD418, sid.Peek(24), false)}\n"));
                for (int r = 0; r <= 28; r++)
                    sb.Append("$D4").Append(r.ToString("X2")).Append(" (").Append(r.ToString().PadLeft(2)).Append(") = $").Append(sid.Peek(r).ToString("X2")).Append("  ").Append(ChipInfo.Sid(r)).Append('\n');
                break;
            }
            case "cia1":
            case "cia2":
            {
                Cia6526 cia = chip == "cia1" ? Machine.Cia1 : Machine.Cia2;
                int page = chip == "cia1" ? 0xDC00 : 0xDD00;
                int ta = cia.Peek(4) | (cia.Peek(5) << 8), tb = cia.Peek(6) | (cia.Peek(7) << 8);
                sb.Append(cia.Name).Append(chip == "cia1" ? " (keyboard, joysticks, IRQ)" : " (serial bus, VIC bank, NMI)").Append(": timer A ").Append(ta).Append(", timer B ").Append(tb)
                  .Append(", interrupt line ").Append(cia.IrqLine ? "asserted" : "idle").Append(", port A out $").Append(cia.PortAOutput.ToString("X2")).Append(", port B out $").Append(cia.PortBOutput.ToString("X2")).Append('\n');
                for (int r = 0; r < 16; r++)
                    sb.Append('$').Append((page + r).ToString("X4")).Append(" (").Append(r.ToString().PadLeft(2)).Append(") = $").Append(cia.Peek(r).ToString("X2")).Append("  ").Append(ChipInfo.Cia(r))
                      .Append(r == 13 ? " (read: flags; a real read clears them, this view does not)" : "").Append('\n');
                break;
            }
            case "mmu":
            {
                if (C128 is not { } c128) throw new ToolException("The MMU exists on the C128 only.");
                var mmu = c128.Mmu;
                sb.Append(MemoryConfigText()).Append('\n');
                sb.Append("Common RAM: ").Append(mmu.CommonSize).Append(" bytes").Append(mmu.CommonBottom ? " bottom" : "").Append(mmu.CommonTop ? " top" : "").Append(!mmu.CommonBottom && !mmu.CommonTop ? " (off)" : "")
                  .Append("; page 0 -> page $").Append(mmu.Page0.ToString("X2")).Append(" bank ").Append(mmu.Page0Bank).Append(", page 1 -> page $").Append(mmu.Page1.ToString("X2")).Append(" bank ").Append(mmu.Page1Bank).Append('\n');
                for (int r = 0; r <= 11; r++)
                    sb.Append("$D5").Append(r.ToString("X2")).Append(" = $").Append(mmu.Peek(r).ToString("X2")).Append("  ").Append(ChipInfo.Mmu(r)).Append('\n');
                break;
            }
            case "vdc":
            {
                if (C128 is not { } c128) throw new ToolException("The VDC exists on the C128 only.");
                var vdc = c128.Vdc;
                sb.Append("VDC 8563: raster line ").Append(vdc.RasterLine).Append(vdc.VerticalBlank ? " (vertical blank)" : "").Append(", selected register ").Append(vdc.SelectedRegister).Append(", ").Append(vdc.Ram.Length).Append(" bytes RAM (space 'vdc')\n");
                for (int r = 0; r <= 36; r++)
                {
                    sb.Append('R').Append(r.ToString().PadLeft(2)).Append("=$").Append(vdc.Register(r).ToString("X2")).Append(r % 8 == 7 ? "\n" : "  ");
                }
                sb.Append('\n');
                break;
            }
            case "port":
            {
                byte ddr = Machine.PeekMemory(0), data = Machine.PeekMemory(1);
                sb.Append("Processor port: $00 (direction) = $").Append(ddr.ToString("X2")).Append(", $01 (data as read) = $").Append(data.ToString("X2")).Append('\n');
                sb.Append(MemoryConfigText()).Append('\n');
                break;
            }
            default:
                throw new ToolException($"Unknown chip '{chip}'. Chips: {string.Join(", ", ChipNames)}");
        }
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult ChipSet(ToolArgs args)
    {
        string chip = args.RequiredStr("chip").ToLowerInvariant();
        int register = args.RequiredInt("register");
        byte value = Byte(args, "value");
        byte before, after;
        string name;
        switch (chip)
        {
            case "vic":
                register &= 0x3F;
                before = Machine.Vic.Peek(register);
                Machine.Vic.Write(register, value);
                after = Machine.Vic.Peek(register);
                name = ChipInfo.Vic(register);
                break;
            case "sid":
                register &= 0x1F;
                before = Machine.Sid.Peek(register);
                Machine.Sid.Write(register, value);
                after = Machine.Sid.Peek(register);
                name = ChipInfo.Sid(register);
                break;
            case "cia1":
            case "cia2":
            {
                var cia = chip == "cia1" ? Machine.Cia1 : Machine.Cia2;
                register &= 0x0F;
                before = cia.Peek(register);
                cia.Write(register, value);
                after = cia.Peek(register);
                name = ChipInfo.Cia(register);
                break;
            }
            case "mmu":
            {
                if (C128 is not { } c128) throw new ToolException("The MMU exists on the C128 only.");
                register = register >= 0xFF00 ? 0 : register & 0x0F;
                before = c128.Mmu.Peek(register);
                c128.Mmu.Write(register, value);
                after = c128.Mmu.Peek(register);
                name = ChipInfo.Mmu(register);
                Cpu.InvalidateCode();
                break;
            }
            case "vdc":
            {
                if (C128 is not { } c128) throw new ToolException("The VDC exists on the C128 only.");
                if (register is < 0 or > 36) throw new ToolException("VDC registers are 0-36.");
                before = c128.Vdc.Register(register);
                int selected = c128.Vdc.SelectedRegister;
                c128.Vdc.Write(0, (byte)register);
                c128.Vdc.Write(1, value);
                c128.Vdc.Write(0, (byte)selected);
                after = c128.Vdc.Register(register);
                name = "R" + register;
                break;
            }
            case "port":
                register &= 1;
                before = Machine.PeekMemory((ushort)register);
                Machine.WriteMemory((ushort)register, value);
                after = Machine.PeekMemory((ushort)register);
                name = register == 0 ? "DIRECTION" : "DATA";
                Cpu.InvalidateCode();
                break;
            default:
                throw new ToolException($"Unknown chip '{chip}'. Chips: {string.Join(", ", ChipNames)}");
        }
        return ToolResult.FromText($"{chip} register {register} ({name}): ${before:X2} -> wrote ${value:X2}, reads back ${after:X2}");
    }

    private ToolResult TypeText(ToolArgs args)
    {
        string text = args.RequiredStr("text");
        Session.TypeText(text);
        return ToolResult.FromText($"{text.Length} character(s) queued for the keyboard buffer." + (Stopped ? " The machine is stopped: call 'run' (frames) to let it read them." : ""));
    }

    private ToolResult Key(ToolArgs args)
    {
        string keyName = args.RequiredStr("key");
        string action = args.Str("action", "tap")!;
        var keyboard = Machine.Keyboard;
        if (keyName.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            Session.ReleaseAllInput();
            keyboard.SetRestore(false);
            return ToolResult.FromText("All keys and joysticks released.");
        }
        bool restore = keyName.Equals("restore", StringComparison.OrdinalIgnoreCase);
        C64Key key = default;
        if (!restore)
        {
            string lookup = keyName.Length == 1 && char.IsDigit(keyName[0]) ? "D" + keyName : keyName;
            if (!Enum.TryParse(lookup, ignoreCase: true, out key) || !Enum.IsDefined(key))
            {
                if (keyName.Length == 1 && Keyboard.TryMapChar(keyName[0], out var mapped, out _)) key = mapped;
                else throw new ToolException($"Unknown key '{keyName}'. See the tool description for the key names.");
            }
        }
        void Set(bool pressed)
        {
            if (restore) keyboard.SetRestore(pressed);
            else keyboard.Set(key, pressed);
        }
        switch (action)
        {
            case "press":
                Set(true);
                return ToolResult.FromText($"{keyName} pressed (held until released).");
            case "release":
                Set(false);
                return ToolResult.FromText($"{keyName} released.");
            default:
            {
                RequireStopped("a key tap (on a running machine use press and release)");
                int frames = Math.Clamp(args.Int("frames", 3), 1, 500);
                Set(true);
                var request = RunRequest.Create();
                request.Frames = frames;
                var result = Debugger.Run(request);
                Set(false);
                Present();
                return ToolResult.FromText($"{keyName} held for {result.Frames} frame(s) and released. {(result.Reason == StopReason.Frames ? "" : "Stopped early: " + result.Description)}");
            }
        }
    }

    private ToolResult Joystick(ToolArgs args)
    {
        int port = args.Int("port", 2);
        if (port is not (1 or 2)) throw new ToolException("port must be 1 or 2.");
        var stick = port == 1 ? Machine.Joystick1 : Machine.Joystick2;
        if (args.Bool("release")) stick.Clear();
        if (args.OptBool("up") is { } up) stick.Up = up;
        if (args.OptBool("down") is { } down) stick.Down = down;
        if (args.OptBool("left") is { } left) stick.Left = left;
        if (args.OptBool("right") is { } right) stick.Right = right;
        if (args.OptBool("fire") is { } fire) stick.Fire = fire;
        return ToolResult.FromText($"Joystick {port}: {(stick.Up ? "up " : "")}{(stick.Down ? "down " : "")}{(stick.Left ? "left " : "")}{(stick.Right ? "right " : "")}{(stick.Fire ? "fire" : "")}{(stick.Levels == 0xFF ? "released" : "")}");
    }
}
