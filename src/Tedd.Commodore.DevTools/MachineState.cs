using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.DevTools;

/// <summary>A machine state could not be read or does not fit the machine it is loaded into.</summary>
public sealed class MachineStateException : Exception
{
    public MachineStateException(string message) : base(message) { }
}

/// <summary>
/// Saves and loads the complete state of a machine (a "snapshot" or "save state"): every chip, the memory, the disk
/// drive with its disk, expansion port devices, down to the cycle inside the instruction in progress.
/// <para>
/// The state is found by reflection: every object that the machine reaches through its fields and that belongs to
/// the emulator (or is an array, a list, a queue or an <see cref="ExpansionDevice"/>) is written with all its
/// fields. A new field in a chip is therefore part of the state without any change here. Not written: delegates
/// and event subscriptions, objects of the host (sinks, debugger hooks), the natively compiled code caches of the
/// CPU (they are discarded on load) and the ROM images (their names and checksums are written; the machine that
/// loads the state supplies the ROMs).
/// </para>
/// <para>
/// A state is loaded into an existing machine of the same model: objects that exist are filled in place, so
/// references that the host holds (the video frame, the RAM array) stay valid; objects that the state has and the
/// machine has not (an inserted disk, a cartridge) are created.
/// </para>
/// </summary>
public static class MachineState
{
    private const string Magic = "TEDD.COMMODORE.STATE";
    private const int FormatVersion = 1;

    private const byte TagNull = 0, TagRef = 1, TagKeep = 2, TagRom = 3;
    private const byte TagBool = 10, TagByte = 11, TagSByte = 12, TagInt16 = 13, TagUInt16 = 14, TagInt32 = 15, TagUInt32 = 16,
        TagInt64 = 17, TagUInt64 = 18, TagSingle = 19, TagDouble = 20, TagChar = 21, TagString = 22, TagEnum = 23, TagStruct = 30;

    private const byte KindObject = 1, KindPrimitiveArray = 2, KindValueArray = 3, KindRefArray = 4;

    private static readonly Assembly EmulatorAssembly = typeof(CommodoreMachine).Assembly;

    #region Rules

    // Fields that are caches of something else and hold native code: never written, rebuilt after a load.
    private static bool SkipField(FieldInfo field) =>
        field.DeclaringType == typeof(Cpu6502) && field.Name.StartsWith("_jit", StringComparison.Ordinal);

    private static bool IsDelegate(Type type) => typeof(Delegate).IsAssignableFrom(type);

    // Objects that are part of the machine state. Everything else is kept as the machine has it.
    private static bool Owned(Type type)
    {
        if (IsDelegate(type)) return false;
        if (type.IsArray)
        {
            if (type.GetArrayRank() != 1) return false;
            Type element = type.GetElementType()!;
            if (element.IsPointer || IsDelegate(element)) return false;
            return element.IsValueType || element == typeof(string) || element == typeof(object) || element.IsInterface || element.IsArray || Owned(element) || element.Assembly == EmulatorAssembly;
        }
        if (type == typeof(RomSet) || type == typeof(Emulator.C128.C128RomSet)) return false;
        if (typeof(CpuMonitor).IsAssignableFrom(type) || typeof(ExecutionGuard).IsAssignableFrom(type)) return false;
        if (type.Assembly == EmulatorAssembly) return true;
        if (typeof(ExpansionDevice).IsAssignableFrom(type)) return true;
        if (type.IsGenericType)
        {
            Type definition = type.GetGenericTypeDefinition();
            return definition == typeof(List<>) || definition == typeof(Queue<>) || definition == typeof(Stack<>);
        }
        return false;
    }

    private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();

    private static FieldInfo[] FieldsOf(Type type)
    {
        lock (FieldCache)
        {
            if (FieldCache.TryGetValue(type, out var cached)) return cached;
            var chain = new List<Type>();
            for (Type? t = type; t is not null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType) chain.Add(t);
            chain.Reverse();
            var list = new List<FieldInfo>();
            foreach (Type t in chain)
            {
                var declared = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(declared, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var f in declared)
                {
                    if (SkipField(f) || IsDelegate(f.FieldType) || f.FieldType.IsPointer || f.FieldType.IsByRefLike) continue;
                    list.Add(f);
                }
            }
            return FieldCache[type] = list.ToArray();
        }
    }

    private static Dictionary<object, string> RomArrays(CommodoreMachine machine)
    {
        var result = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        object? roms = machine.GetType().GetProperty("Roms")?.GetValue(machine);
        if (roms is null) return result;
        foreach (var p in roms.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            if (p.PropertyType == typeof(byte[]) && p.GetIndexParameters().Length == 0 && p.GetValue(roms) is byte[] data)
                result.TryAdd(data, p.Name);
        return result;
    }

    #endregion

    #region Save

    /// <summary>Writes the state of <paramref name="machine"/>. The machine must stand still (no other thread clocks it).</summary>
    public static byte[] Save(CommodoreMachine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var writer = new Writer(machine);
        return writer.Run();
    }

    private sealed class Writer
    {
        private readonly CommodoreMachine _machine;
        private readonly Dictionary<object, int> _ids = new(ReferenceEqualityComparer.Instance);
        private readonly List<object> _objects = new();
        private readonly Dictionary<object, string> _roms;
        private readonly MemoryStream _stream = new();
        private readonly BinaryWriter _w;

        public Writer(CommodoreMachine machine)
        {
            _machine = machine;
            _roms = RomArrays(machine);
            _w = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
        }

        public byte[] Run()
        {
            _w.Write(Magic);
            _w.Write(FormatVersion);
            _w.Write(_machine.GetType().FullName!);
            _w.Write(EmulatorAssembly.GetName().Version?.ToString() ?? "");
            _w.Write(_machine.Cycles);

            Id(_machine);
            // The table grows while objects are written; the count is patched afterwards.
            long countPosition = _stream.Position;
            _w.Write(0);
            for (int i = 0; i < _objects.Count; i++)
                WriteObject(_objects[i]);
            _w.Flush();
            long end = _stream.Position;
            _stream.Position = countPosition;
            _w.Write(_objects.Count);
            _w.Flush();
            _stream.Position = end;
            return _stream.ToArray();
        }

        private int Id(object o)
        {
            if (_ids.TryGetValue(o, out int id)) return id;
            id = _objects.Count;
            _ids[o] = id;
            _objects.Add(o);
            return id;
        }

        private void WriteObject(object o)
        {
            Type type = o.GetType();
            if (o is Array array)
            {
                Type element = type.GetElementType()!;
                if (element.IsPrimitive)
                {
                    _w.Write(KindPrimitiveArray);
                    _w.Write(type.AssemblyQualifiedName!);
                    _w.Write(array.Length);
                    var bytes = new byte[Buffer.ByteLength(array)];
                    Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                    _w.Write(bytes.Length);
                    _w.Write(bytes);
                }
                else
                {
                    _w.Write(element.IsValueType || element == typeof(string) ? KindValueArray : KindRefArray);
                    _w.Write(type.AssemblyQualifiedName!);
                    _w.Write(array.Length);
                    for (int i = 0; i < array.Length; i++)
                        WriteValue(array.GetValue(i), element);
                }
                return;
            }

            _w.Write(KindObject);
            _w.Write(type.AssemblyQualifiedName!);
            var fields = FieldsOf(type);
            _w.Write(fields.Length);
            foreach (var f in fields)
            {
                _w.Write(f.DeclaringType!.FullName!);
                _w.Write(f.Name);
                WriteValue(f.GetValue(o), f.FieldType);
            }
        }

        private void WriteValue(object? value, Type staticType)
        {
            if (Nullable.GetUnderlyingType(staticType) is { } underlying)
            {
                if (value is null)
                {
                    _w.Write(TagNull);
                    return;
                }
                staticType = underlying;   // a Nullable<T> with a value is boxed as T
            }
            if (staticType.IsEnum)
            {
                _w.Write(TagEnum);
                _w.Write(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            if (staticType.IsPrimitive)
            {
                WritePrimitive(value!);
                return;
            }
            if (staticType.IsValueType)
            {
                var fields = FieldsOf(staticType);
                _w.Write(TagStruct);
                _w.Write(fields.Length);
                foreach (var f in fields)
                {
                    _w.Write(f.Name);
                    WriteValue(f.GetValue(value), f.FieldType);
                }
                return;
            }

            if (value is null)
            {
                _w.Write(TagNull);
                return;
            }
            if (value is string s)
            {
                _w.Write(TagString);
                _w.Write(s);
                return;
            }
            if (_roms.TryGetValue(value, out string? romName))
            {
                _w.Write(TagRom);
                _w.Write(romName);
                _w.Write(Crc32((byte[])value));
                return;
            }
            Type runtime = value.GetType();
            if (runtime.IsPrimitive || runtime.IsEnum || (runtime.IsValueType && !staticType.IsValueType))
            {
                // A boxed value in a field of type object: not used by the emulator; keep what the machine has.
                _w.Write(TagKeep);
                return;
            }
            if (!Owned(runtime))
            {
                _w.Write(TagKeep);
                return;
            }
            _w.Write(TagRef);
            _w.Write(Id(value));
        }

        private void WritePrimitive(object value)
        {
            switch (value)
            {
                case bool v: _w.Write(TagBool); _w.Write(v); break;
                case byte v: _w.Write(TagByte); _w.Write(v); break;
                case sbyte v: _w.Write(TagSByte); _w.Write(v); break;
                case short v: _w.Write(TagInt16); _w.Write(v); break;
                case ushort v: _w.Write(TagUInt16); _w.Write(v); break;
                case int v: _w.Write(TagInt32); _w.Write(v); break;
                case uint v: _w.Write(TagUInt32); _w.Write(v); break;
                case long v: _w.Write(TagInt64); _w.Write(v); break;
                case ulong v: _w.Write(TagUInt64); _w.Write(v); break;
                case float v: _w.Write(TagSingle); _w.Write(v); break;
                case double v: _w.Write(TagDouble); _w.Write(v); break;
                case char v: _w.Write(TagChar); _w.Write((ushort)v); break;
                default: throw new MachineStateException($"A field of type {value.GetType()} cannot be saved.");
            }
        }
    }

    #endregion

    #region Load

    private sealed class Value
    {
        public byte Tag;
        public object? Scalar;                         // primitives, strings, enum value (long), ROM name
        public uint Crc;
        public int Id;
        public (string Name, Value Value)[]? Fields;   // struct
    }

    private sealed class Record
    {
        public byte Kind;
        public string TypeName = "";
        public int Length;
        public byte[]? Bytes;
        public Value[]? Elements;
        public (string Declaring, string Name, Value Value)[]? Fields;
    }

    /// <summary>What a state file says about itself.</summary>
    public readonly record struct Header(string MachineType, string EmulatorVersion, long Cycles, int Objects);

    /// <summary>Reads the header of a state without loading it.</summary>
    public static Header ReadHeader(ReadOnlySpan<byte> state)
    {
        using var stream = new MemoryStream(state.ToArray(), writable: false);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        return ReadHeader(r);
    }

    private static Header ReadHeader(BinaryReader r)
    {
        try
        {
            if (r.ReadString() != Magic) throw new MachineStateException("This is not a machine state file.");
            int version = r.ReadInt32();
            if (version != FormatVersion) throw new MachineStateException($"Machine state format {version} is not supported (this version reads format {FormatVersion}).");
            string machine = r.ReadString();
            string emulator = r.ReadString();
            long cycles = r.ReadInt64();
            int count = r.ReadInt32();
            return new Header(machine, emulator, cycles, count);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or FormatException or ArgumentException)
        {
            throw new MachineStateException("This is not a machine state file.");
        }
    }

    /// <summary>
    /// Loads a state into <paramref name="machine"/>, which must be of the same model as the machine that saved it
    /// and must stand still. With <paramref name="requireSameRoms"/> a state that was saved with other ROM images
    /// is refused (the program in it would continue inside code that is not there).
    /// On an error the machine can be left partly changed: reset it or load another state.
    /// </summary>
    public static void Load(CommodoreMachine machine, ReadOnlySpan<byte> state, bool requireSameRoms = true)
    {
        ArgumentNullException.ThrowIfNull(machine);
        using var stream = new MemoryStream(state.ToArray(), writable: false);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        Header header = ReadHeader(r);
        if (header.MachineType != machine.GetType().FullName)
            throw new MachineStateException($"The state is of a {ShortName(header.MachineType)}; this machine is a {machine.GetType().Name}.");
        if (header.Objects <= 0 || header.Objects > 10_000_000)
            throw new MachineStateException("The machine state is damaged.");

        Record[] records;
        try
        {
            records = new Record[header.Objects];
            for (int i = 0; i < records.Length; i++)
                records[i] = ReadRecord(r);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or FormatException or ArgumentException or OverflowException)
        {
            throw new MachineStateException("The machine state is damaged (it ends early or holds invalid data).");
        }

        new Loader(machine, records, requireSameRoms, header).Run();
    }

    private static string ShortName(string fullName) => fullName[(fullName.LastIndexOf('.') + 1)..];

    private static Record ReadRecord(BinaryReader r)
    {
        var record = new Record { Kind = r.ReadByte(), TypeName = r.ReadString() };
        switch (record.Kind)
        {
            case KindObject:
            {
                int n = r.ReadInt32();
                if (n < 0 || n > 100_000) throw new FormatException();
                record.Fields = new (string, string, Value)[n];
                for (int i = 0; i < n; i++)
                    record.Fields[i] = (r.ReadString(), r.ReadString(), ReadValue(r, 0));
                break;
            }
            case KindPrimitiveArray:
            {
                record.Length = r.ReadInt32();
                int bytes = r.ReadInt32();
                if (record.Length < 0 || bytes < 0 || bytes > r.BaseStream.Length - r.BaseStream.Position) throw new FormatException();
                record.Bytes = r.ReadBytes(bytes);
                break;
            }
            case KindValueArray:
            case KindRefArray:
            {
                record.Length = r.ReadInt32();
                if (record.Length < 0 || record.Length > r.BaseStream.Length - r.BaseStream.Position) throw new FormatException();
                record.Elements = new Value[record.Length];
                for (int i = 0; i < record.Length; i++)
                    record.Elements[i] = ReadValue(r, 0);
                break;
            }
            default:
                throw new FormatException();
        }
        return record;
    }

    private static Value ReadValue(BinaryReader r, int depth)
    {
        if (depth > 32) throw new FormatException();
        var v = new Value { Tag = r.ReadByte() };
        switch (v.Tag)
        {
            case TagNull: case TagKeep: break;
            case TagRef: v.Id = r.ReadInt32(); break;
            case TagRom: v.Scalar = r.ReadString(); v.Crc = r.ReadUInt32(); break;
            case TagBool: v.Scalar = r.ReadBoolean(); break;
            case TagByte: v.Scalar = r.ReadByte(); break;
            case TagSByte: v.Scalar = r.ReadSByte(); break;
            case TagInt16: v.Scalar = r.ReadInt16(); break;
            case TagUInt16: v.Scalar = r.ReadUInt16(); break;
            case TagInt32: v.Scalar = r.ReadInt32(); break;
            case TagUInt32: v.Scalar = r.ReadUInt32(); break;
            case TagInt64: v.Scalar = r.ReadInt64(); break;
            case TagUInt64: v.Scalar = r.ReadUInt64(); break;
            case TagSingle: v.Scalar = r.ReadSingle(); break;
            case TagDouble: v.Scalar = r.ReadDouble(); break;
            case TagChar: v.Scalar = (char)r.ReadUInt16(); break;
            case TagString: v.Scalar = r.ReadString(); break;
            case TagEnum: v.Scalar = r.ReadInt64(); break;
            case TagStruct:
            {
                int n = r.ReadInt32();
                if (n < 0 || n > 10_000) throw new FormatException();
                v.Fields = new (string, Value)[n];
                for (int i = 0; i < n; i++)
                    v.Fields[i] = (r.ReadString(), ReadValue(r, depth + 1));
                break;
            }
            default: throw new FormatException();
        }
        return v;
    }

    private sealed class Loader
    {
        private static readonly object Keep = new();

        private readonly CommodoreMachine _machine;
        private readonly Record[] _records;
        private readonly bool _requireSameRoms;
        private readonly Header _header;
        private readonly object?[] _live;
        private readonly HashSet<object> _used = new(ReferenceEqualityComparer.Instance);
        private readonly Queue<int> _toFill = new();
        private readonly Dictionary<string, byte[]> _roms = new(StringComparer.Ordinal);

        public Loader(CommodoreMachine machine, Record[] records, bool requireSameRoms, Header header)
        {
            _machine = machine;
            _records = records;
            _requireSameRoms = requireSameRoms;
            _header = header;
            _live = new object?[records.Length];
            foreach (var pair in RomArrays(machine))
                _roms[pair.Value] = (byte[])pair.Key;
        }

        public void Run()
        {
            Materialize(0, _machine, _machine.GetType());
            if (!ReferenceEquals(_live[0], _machine))
                throw new MachineStateException("The machine state does not start with the machine.");
            while (_toFill.Count > 0)
                Fill(_toFill.Dequeue());

            // A device in the expansion port that the load created has no connection to the memory map yet.
            _machine.ReconnectExpansion();

            // Native code that was compiled for the memory content before the load is not valid any more.
            foreach (object? o in _live)
                if (o is Cpu6502 cpu)
                    cpu.InvalidateCode();
        }

        private MachineStateException Mismatch(string what) =>
            new($"The machine state does not fit this version of the emulator ({what}). It was saved by version {_header.EmulatorVersion}; this is version {EmulatorAssembly.GetName().Version}.");

        private Type ResolveType(string name)
        {
            Type? type = Type.GetType(name, throwOnError: false);
            if (type is null)
            {
                // The assembly version in the name can differ: try the plain type name in the emulator assembly.
                int comma = name.IndexOf(',');
                type = EmulatorAssembly.GetType(comma > 0 ? name[..comma] : name, throwOnError: false);
            }
            if (type is null) throw Mismatch($"type {name} does not exist");
            if (!Owned(type)) throw new MachineStateException($"The machine state names the type {type}, which is not part of a machine state.");
            return type;
        }

        private object Materialize(int id, object? candidate, Type staticType)
        {
            if ((uint)id >= (uint)_records.Length) throw new MachineStateException("The machine state is damaged (invalid object number).");
            if (_live[id] is { } known)
            {
                if (!staticType.IsInstanceOfType(known)) throw Mismatch($"a {known.GetType().Name} where a {staticType.Name} is expected");
                return known;
            }
            Record record = _records[id];
            Type type = ResolveType(record.TypeName);
            if (!staticType.IsAssignableFrom(type)) throw Mismatch($"a {type.Name} where a {staticType.Name} is expected");

            object live;
            bool fits = candidate is not null && candidate.GetType() == type && !_used.Contains(candidate)
                        && (candidate is not Array a || a.Length == record.Length);
            if (fits)
            {
                live = candidate!;
            }
            else if (type.IsArray)
            {
                if (record.Kind == KindObject) throw Mismatch("an array is stored as an object");
                long size = (long)record.Length * 8;
                if (record.Length > 256 * 1024 * 1024 || (record.Kind != KindPrimitiveArray && size > 1L << 31)) throw new MachineStateException("The machine state is damaged (array too large).");
                live = Array.CreateInstance(type.GetElementType()!, record.Length);
            }
            else
            {
                if (record.Kind != KindObject) throw Mismatch("an object is stored as an array");
                if (type.IsAbstract || typeof(CommodoreMachine).IsAssignableFrom(type)) throw Mismatch($"a {type.Name} cannot be created");
                live = RuntimeHelpers.GetUninitializedObject(type);
            }
            _used.Add(live);
            _live[id] = live;
            _toFill.Enqueue(id);
            return live;
        }

        private void Fill(int id)
        {
            Record record = _records[id];
            object live = _live[id]!;
            Type type = live.GetType();
            switch (record.Kind)
            {
                case KindPrimitiveArray:
                {
                    var array = (Array)live;
                    if (!type.GetElementType()!.IsPrimitive || Buffer.ByteLength(array) != record.Bytes!.Length) throw Mismatch($"array {type.Name} has another element size");
                    Buffer.BlockCopy(record.Bytes, 0, array, 0, record.Bytes.Length);
                    break;
                }
                case KindValueArray:
                case KindRefArray:
                {
                    var array = (Array)live;
                    Type element = type.GetElementType()!;
                    for (int i = 0; i < array.Length; i++)
                    {
                        object? value = ToRuntime(record.Elements![i], element, array.GetValue(i));
                        if (!ReferenceEquals(value, Keep)) array.SetValue(value, i);
                    }
                    break;
                }
                default:
                {
                    var fields = FieldsOf(type);
                    if (fields.Length != record.Fields!.Length) throw Mismatch($"{type.Name} has {fields.Length} fields, the state has {record.Fields.Length}");
                    for (int i = 0; i < fields.Length; i++)
                    {
                        FieldInfo f = fields[i];
                        var (declaring, name, stored) = record.Fields[i];
                        if (f.Name != name || f.DeclaringType!.FullName != declaring) throw Mismatch($"{type.Name}: field {declaring}.{name} is not there");
                        object? value = ToRuntime(stored, f.FieldType, f.GetValue(live));
                        if (!ReferenceEquals(value, Keep)) f.SetValue(live, value);
                    }
                    break;
                }
            }
        }

        private object? ToRuntime(Value v, Type staticType, object? current)
        {
            if (Nullable.GetUnderlyingType(staticType) is { } underlying)
            {
                if (v.Tag == TagNull) return null;
                staticType = underlying;
            }
            switch (v.Tag)
            {
                case TagKeep:
                    return Keep;
                case TagNull:
                    if (staticType.IsValueType) throw Mismatch($"null for a {staticType.Name}");
                    return null;
                case TagRef:
                    if (staticType.IsValueType) throw Mismatch($"an object for a {staticType.Name}");
                    return Materialize(v.Id, current, staticType);
                case TagRom:
                {
                    string name = (string)v.Scalar!;
                    if (!_roms.TryGetValue(name, out byte[]? rom))
                        throw new MachineStateException($"The state uses the ROM image '{name}', which this machine does not have (for example the 1541 ROM for a state with a disk drive).");
                    if (_requireSameRoms && Crc32(rom) != v.Crc)
                        throw new MachineStateException($"The state was saved with another '{name}' ROM image (checksum {v.Crc:X8}, this machine has {Crc32(rom):X8}). Load it into a machine with the same ROMs.");
                    if (!staticType.IsInstanceOfType(rom)) throw Mismatch($"a ROM image for a {staticType.Name}");
                    return rom;
                }
                case TagString:
                    if (!staticType.IsAssignableFrom(typeof(string))) throw Mismatch($"a string for a {staticType.Name}");
                    return v.Scalar;
                case TagEnum:
                    if (!staticType.IsEnum) throw Mismatch($"an enum value for a {staticType.Name}");
                    return Enum.ToObject(staticType, (long)v.Scalar!);
                case TagStruct:
                {
                    if (!staticType.IsValueType || staticType.IsPrimitive || staticType.IsEnum) throw Mismatch($"a struct for a {staticType.Name}");
                    object box = current ?? RuntimeHelpers.GetUninitializedObject(staticType);
                    var fields = FieldsOf(staticType);
                    if (fields.Length != v.Fields!.Length) throw Mismatch($"struct {staticType.Name} has other fields");
                    for (int i = 0; i < fields.Length; i++)
                    {
                        if (fields[i].Name != v.Fields[i].Name) throw Mismatch($"struct {staticType.Name}: field {v.Fields[i].Name} is not there");
                        object? value = ToRuntime(v.Fields[i].Value, fields[i].FieldType, fields[i].GetValue(box));
                        if (!ReferenceEquals(value, Keep)) fields[i].SetValue(box, value);
                    }
                    return box;
                }
                default:
                    if (v.Scalar is null || v.Scalar.GetType() != staticType) throw Mismatch($"a {v.Scalar?.GetType().Name} for a {staticType.Name}");
                    return v.Scalar;
            }
        }
    }

    #endregion

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    /// <summary>CRC-32 (IEEE) of a byte sequence, as used for the ROM checksums in a state.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>
    /// Diagnostic: the types of the objects that a state of <paramref name="machine"/> holds, and of the objects it
    /// reaches but leaves to the host, with their counts.
    /// </summary>
    public static (IReadOnlyDictionary<string, int> Saved, IReadOnlyDictionary<string, int> Kept) Describe(CommodoreMachine machine)
    {
        var saved = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var roms = RomArrays(machine);
        var queue = new Queue<object>();
        queue.Enqueue(machine);
        seen.Add(machine);

        void Visit(object? value)
        {
            if (value is null || value is string) return;
            Type t = value.GetType();
            if (t.IsPrimitive || t.IsEnum) return;
            if (t.IsValueType)
            {
                foreach (var f in FieldsOf(t)) Visit(f.GetValue(value));
                return;
            }
            if (!seen.Add(value)) return;
            if (roms.ContainsKey(value) || !Owned(t))
            {
                string key = roms.TryGetValue(value, out string? rom) ? "ROM " + rom : t.FullName ?? t.Name;
                kept[key] = kept.GetValueOrDefault(key) + 1;
                return;
            }
            queue.Enqueue(value);
        }

        while (queue.Count > 0)
        {
            object o = queue.Dequeue();
            Type t = o.GetType();
            string name = t.IsArray ? t.GetElementType()!.Name + "[]" : t.FullName ?? t.Name;
            saved[name] = saved.GetValueOrDefault(name) + 1;
            if (o is Array array)
            {
                Type element = t.GetElementType()!;
                if (element.IsPrimitive || element.IsEnum || element == typeof(string)) continue;
                foreach (object? item in array) Visit(item);
                continue;
            }
            foreach (var f in FieldsOf(t)) Visit(f.GetValue(o));
        }
        return (saved, kept);
    }
}
