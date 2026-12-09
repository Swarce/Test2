using System.Text;

namespace Cnr.NavGen.Unity;

/// <summary>A type entry of a SerializedFile (class id, script info and its type tree). <see cref="RawStart"/> /
/// <see cref="RawEnd"/> delimit the entry in the file so a writer can copy it verbatim.</summary>
public sealed class SerializedType
{
    public required int ClassId { get; init; }
    public required bool IsStripped { get; init; }
    public required short ScriptTypeIndex { get; init; }
    public byte[]? ScriptId { get; init; }
    public required byte[] OldTypeHash { get; init; }
    public TypeTreeNode? Tree { get; init; }
    public int[] Dependencies { get; init; } = [];
    public required int RawStart { get; init; }
    public required int RawEnd { get; init; }
}

public sealed record SerializedObject(long PathId, long ByteStart, uint ByteSize, int TypeIndex, int ClassId);

public sealed record ExternalRef(byte[] Guid, int Type, string PathName);

/// <summary>Reader for Unity SerializedFiles (metadata version 19..22; the game uses 22) with type trees.</summary>
public sealed class SerializedFile
{
    public const int ClassGameObject = 1;
    public const int ClassTransform = 4;
    public const int ClassMesh = 43;
    public const int ClassMonoBehaviour = 114;
    public const int ClassAssetBundle = 142;
    public const int ClassNavMeshData = 238;

    public required string Name { get; init; }
    public required byte[] Data { get; init; }
    public required uint Version { get; init; }
    public required bool BigEndianData { get; init; }
    public required long DataOffset { get; init; }
    public required long FileSize { get; init; }
    public required string UnityVersion { get; init; }
    public required int TargetPlatform { get; init; }
    public required bool EnableTypeTree { get; init; }
    public required IReadOnlyList<SerializedType> Types { get; init; }
    public required IReadOnlyList<SerializedObject> Objects { get; init; }
    public required IReadOnlyList<(int FileIndex, long Identifier)> ScriptTypes { get; init; }
    public required IReadOnlyList<ExternalRef> Externals { get; init; }
    public required IReadOnlyList<SerializedType> RefTypes { get; init; }
    public required string UserInformation { get; init; }
    /// <summary>The bundle this file came from (for .resS lookups), if any.</summary>
    public UnityFs? Bundle { get; init; }

    public static SerializedFile Read(byte[] data, string name = "", UnityFs? bundle = null)
    {
        var r = new EndianReader(data, bigEndian: true);
        long metadataSize = r.U32();
        long fileSize = r.U32();
        var version = r.U32();
        long dataOffset = r.U32();
        if (version < 19 || version > 22) throw new InvalidDataException($"unsupported SerializedFile version {version}");
        var big = r.U8() != 0;
        r.Skip(3);
        if (version >= 22)
        {
            metadataSize = r.U32();
            fileSize = r.I64();
            dataOffset = r.I64();
            r.I64();
        }
        if (fileSize > data.Length || dataOffset > fileSize) throw new InvalidDataException("SerializedFile header out of range");
        r.BigEndian = big;
        var unity = r.CString();
        var platform = r.I32();
        var typeTree = r.Bool();
        var types = new List<SerializedType>();
        var typeCount = r.I32();
        if (typeCount < 0 || typeCount > 100_000) throw new InvalidDataException("bad type count");
        for (var i = 0; i < typeCount; i++) types.Add(ReadType(r, version, typeTree, false));

        var objectCount = r.I32();
        if (objectCount < 0 || objectCount > 10_000_000) throw new InvalidDataException("bad object count");
        var objects = new List<SerializedObject>(objectCount);
        for (var i = 0; i < objectCount; i++)
        {
            r.Align(4);
            var pid = r.I64();
            var start = version >= 22 ? r.I64() : r.U32();
            var size = r.U32();
            var ti = r.I32();
            if (ti < 0 || ti >= types.Count) throw new InvalidDataException($"object {pid} has bad type index {ti}");
            if (dataOffset + start + size > fileSize) throw new InvalidDataException($"object {pid} out of range");
            objects.Add(new SerializedObject(pid, start, size, ti, types[ti].ClassId));
        }
        var scripts = new List<(int, long)>();
        var scriptCount = r.I32();
        for (var i = 0; i < scriptCount; i++)
        {
            var fi = r.I32();
            r.Align(4);
            scripts.Add((fi, r.I64()));
        }
        var externals = new List<ExternalRef>();
        var extCount = r.I32();
        for (var i = 0; i < extCount; i++)
        {
            r.CString();
            var guid = r.Bytes(16);
            var type = r.I32();
            externals.Add(new ExternalRef(guid, type, r.CString()));
        }
        var refTypes = new List<SerializedType>();
        if (version >= 20)
        {
            var n = r.I32();
            for (var i = 0; i < n; i++) refTypes.Add(ReadType(r, version, typeTree, true));
        }
        var user = r.CString();
        return new SerializedFile
        {
            Name = name, Data = data, Version = version, BigEndianData = big, DataOffset = dataOffset, FileSize = fileSize,
            UnityVersion = unity, TargetPlatform = platform, EnableTypeTree = typeTree, Types = types, Objects = objects,
            ScriptTypes = scripts, Externals = externals, RefTypes = refTypes, UserInformation = user, Bundle = bundle,
        };
    }

    private static SerializedType ReadType(EndianReader r, uint version, bool typeTree, bool isRef)
    {
        var start = r.Position;
        var classId = r.I32();
        var stripped = r.Bool();
        var sti = r.I16();
        byte[]? scriptId = null;
        if ((isRef && sti >= 0) || classId == ClassMonoBehaviour) scriptId = r.Bytes(16);
        var hash = r.Bytes(16);
        TypeTreeNode? tree = null;
        int[] deps = [];
        if (typeTree)
        {
            tree = ReadTreeBlob(r, version);
            if (version >= 21)
            {
                if (isRef) { r.CString(); r.CString(); r.CString(); }
                else
                {
                    var n = r.I32();
                    if (n < 0 || n > 100_000) throw new InvalidDataException("bad dependency count");
                    deps = new int[n];
                    for (var i = 0; i < n; i++) deps[i] = r.I32();
                }
            }
        }
        return new SerializedType
        {
            ClassId = classId, IsStripped = stripped, ScriptTypeIndex = sti, ScriptId = scriptId, OldTypeHash = hash,
            Tree = tree, Dependencies = deps, RawStart = start, RawEnd = r.Position,
        };
    }

    private static TypeTreeNode ReadTreeBlob(EndianReader r, uint version)
    {
        var count = r.I32();
        var strSize = r.I32();
        if (count <= 0 || count > 1_000_000 || strSize < 0) throw new InvalidDataException("bad type tree blob");
        var raw = new (ushort Ver, byte Level, byte Flags, uint TypeOff, uint NameOff, int Size, int Index, int Meta)[count];
        for (var i = 0; i < count; i++)
        {
            raw[i] = (r.U16(), r.U8(), r.U8(), r.U32(), r.U32(), r.I32(), r.I32(), r.I32());
            if (version >= 19) r.U64();
        }
        var strings = r.Bytes(strSize);
        string S(uint off)
        {
            if ((off & 0x80000000) != 0) return TypeTreeNode.CommonString(off & 0x7FFFFFFF);
            if (off >= strings.Length) throw new InvalidDataException("type tree string out of range");
            var end = Array.IndexOf(strings, (byte)0, (int)off);
            if (end < 0) throw new InvalidDataException("unterminated type tree string");
            return Encoding.UTF8.GetString(strings, (int)off, end - (int)off);
        }
        var flat = raw.Select(n => new TypeTreeNode
        {
            Version = n.Ver, Level = n.Level, TypeFlags = n.Flags, Type = S(n.TypeOff), Name = S(n.NameOff),
            ByteSize = n.Size, Index = n.Index, MetaFlag = n.Meta,
        }).ToList();
        return TypeTreeNode.BuildTree(flat);
    }

    /// <summary>Raw bytes of an object.</summary>
    public ReadOnlySpan<byte> ObjectBytes(SerializedObject o) => Data.AsSpan((int)(DataOffset + o.ByteStart), (int)o.ByteSize);

    /// <summary>Deserializes an object with its type tree and checks that the whole object was consumed.</summary>
    public UObject ReadObject(SerializedObject o)
    {
        var tree = Types[o.TypeIndex].Tree ?? throw new InvalidDataException("file has no type trees");
        var r = new EndianReader(Data, (int)(DataOffset + o.ByteStart), (int)o.ByteSize, BigEndianData);
        var v = TypeTreeReader.ReadObject(tree, r);
        if (r.Remaining != 0) throw new InvalidDataException($"object {o.PathId} ({tree.Type}): {r.Remaining} bytes left after reading");
        return v;
    }

    public SerializedObject? Find(long pathId) => Objects.FirstOrDefault(o => o.PathId == pathId);

    public IEnumerable<SerializedObject> OfClass(int classId) => Objects.Where(o => o.ClassId == classId);
}
