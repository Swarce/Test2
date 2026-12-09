using System.Text;

namespace Cnr.NavGen.Unity;

/// <summary>One node of a SerializedFile type tree.</summary>
public sealed class TypeTreeNode
{
    public const int AlignFlag = 0x4000;

    public required string Type { get; init; }
    public required string Name { get; init; }
    public required int Level { get; init; }
    public required int ByteSize { get; init; }
    public required int Index { get; init; }
    public required int TypeFlags { get; init; }
    public required int MetaFlag { get; init; }
    public required int Version { get; init; }
    public List<TypeTreeNode> Children { get; } = [];
    public bool Aligned => (MetaFlag & AlignFlag) != 0;

    /// <summary>Dotted field list of the tree ("m_Name:string", "m_Tiles.Array.data.m_MeshData:vector", …), used to
    /// assert that a template type has the layout the writer expects.</summary>
    public IEnumerable<string> Fields(string prefix = "")
    {
        var me = prefix.Length == 0 ? $"{Name}:{Type}" : $"{prefix}.{Name}:{Type}";
        yield return me;
        foreach (var c in Children)
            foreach (var f in c.Fields(prefix.Length == 0 ? Name : $"{prefix}.{Name}")) yield return f;
    }

    /// <summary>Builds the tree from the flat, level-ordered node list of a type tree blob.</summary>
    public static TypeTreeNode BuildTree(IReadOnlyList<TypeTreeNode> flat)
    {
        if (flat.Count == 0) throw new InvalidDataException("empty type tree");
        var stack = new List<TypeTreeNode> { flat[0] };
        for (var i = 1; i < flat.Count; i++)
        {
            var n = flat[i];
            while (stack.Count > 0 && stack[^1].Level >= n.Level) stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0 || n.Level != stack[^1].Level + 1) throw new InvalidDataException("malformed type tree levels");
            stack[^1].Children.Add(n);
            stack.Add(n);
        }
        return flat[0];
    }

    /// <summary>Unity's shared type-tree string table (engine constant; offsets with bit 31 set point into it).</summary>
    public static string CommonString(uint offset) =>
        CommonStrings.TryGetValue(offset, out var s) ? s : offset.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly Dictionary<uint, string> CommonStrings = BuildCommon();

    private static Dictionary<uint, string> BuildCommon()
    {
        const string table =
            "AABB\0AnimationClip\0AnimationCurve\0AnimationState\0Array\0Base\0BitField\0bitset\0bool\0char\0ColorRGBA\0" +
            "Component\0data\0deque\0double\0dynamic_array\0FastPropertyName\0first\0float\0Font\0GameObject\0" +
            "Generic Mono\0GradientNEW\0GUID\0GUIStyle\0int\0list\0long long\0map\0Matrix4x4f\0MdFour\0MonoBehaviour\0" +
            "MonoScript\0m_ByteSize\0m_Curve\0m_EditorClassIdentifier\0m_EditorHideFlags\0m_Enabled\0m_ExtensionPtr\0" +
            "m_GameObject\0m_Index\0m_IsArray\0m_IsStatic\0m_MetaFlag\0m_Name\0m_ObjectHideFlags\0m_PrefabInternal\0" +
            "m_PrefabParentObject\0m_Script\0m_StaticEditorFlags\0m_Type\0m_Version\0Object\0pair\0PPtr<Component>\0" +
            "PPtr<GameObject>\0PPtr<Material>\0PPtr<MonoBehaviour>\0PPtr<MonoScript>\0PPtr<Object>\0PPtr<Prefab>\0" +
            "PPtr<Sprite>\0PPtr<TextAsset>\0PPtr<Texture>\0PPtr<Texture2D>\0PPtr<Transform>\0Prefab\0Quaternionf\0Rectf\0" +
            "RectInt\0RectOffset\0second\0set\0short\0size\0SInt16\0SInt32\0SInt64\0SInt8\0staticvector\0string\0TextAsset\0" +
            "TextMesh\0Texture\0Texture2D\0Transform\0TypelessData\0UInt16\0UInt32\0UInt64\0UInt8\0unsigned int\0" +
            "unsigned long long\0unsigned short\0vector\0Vector2f\0Vector3f\0Vector4f\0m_ScriptingClassIdentifier\0" +
            "Gradient\0Type*\0int2_storage\0int3_storage\0BoundsInt\0m_CorrespondingSourceObject\0m_PrefabInstance\0" +
            "m_PrefabAsset\0FileSize\0Hash128\0";
        var d = new Dictionary<uint, string>();
        uint o = 0;
        foreach (var s in table.Split('\0'))
        {
            if (s.Length == 0) continue;
            d[o] = s;
            o += (uint)Encoding.UTF8.GetByteCount(s) + 1;
        }
        return d;
    }
}

/// <summary>A deserialized object: field names in type-tree order. Values are <see cref="long"/> (all signed and
/// unsigned integers up to 32 bits and SInt64), <see cref="ulong"/> (UInt64), <see cref="float"/>,
/// <see cref="double"/>, <see cref="bool"/>, <see cref="string"/>, <see cref="byte"/>[] (UInt8/char arrays,
/// TypelessData), <see cref="List{T}"/> of values, or nested <see cref="UObject"/>s.</summary>
public sealed class UObject
{
    private readonly List<KeyValuePair<string, object?>> _fields = [];
    private readonly Dictionary<string, int> _index = [];

    public IReadOnlyList<KeyValuePair<string, object?>> Fields => _fields;

    public void Add(string name, object? value)
    {
        _index.TryAdd(name, _fields.Count);
        _fields.Add(new(name, value));
    }

    public bool Has(string name) => _index.ContainsKey(name);

    /// <summary>Replaces the value of an existing field (the writer needs every type-tree field to be present, so a
    /// field the template does not have is an error, not an addition).</summary>
    public void Set(string name, object? value)
    {
        if (!_index.TryGetValue(name, out var i)) throw new KeyNotFoundException($"no field {name}");
        _fields[i] = new(name, value);
    }

    /// <summary>Deep copy (nested objects, lists and byte arrays are copied; strings and numbers are immutable).</summary>
    public UObject Clone()
    {
        var o = new UObject();
        foreach (var (k, v) in _fields) o.Add(k, CloneValue(v));
        return o;
    }

    private static object? CloneValue(object? v) => v switch
    {
        UObject u => u.Clone(),
        List<object?> l => l.Select(CloneValue).ToList(),
        byte[] b => b.ToArray(),
        _ => v,
    };

    /// <summary>A PPtr value {m_FileID, m_PathID}.</summary>
    public static UObject PPtr(long pathId, long fileId = 0)
    {
        var o = new UObject();
        o.Add("m_FileID", fileId);
        o.Add("m_PathID", pathId);
        return o;
    }

    public object? this[string name] =>
        _index.TryGetValue(name, out var i) ? _fields[i].Value : throw new KeyNotFoundException($"no field {name}");

    public UObject Obj(string name) => this[name] as UObject ?? throw new InvalidDataException($"{name} is not an object");
    public List<object?> List(string name) => this[name] as List<object?> ?? throw new InvalidDataException($"{name} is not an array");
    public IEnumerable<UObject> Objs(string name) => List(name).Select(o => o as UObject ?? throw new InvalidDataException($"{name} holds a non-object"));
    public byte[] Bytes(string name) => this[name] switch
    {
        byte[] b => b,
        List<object?> l => l.Select(x => (byte)ToLong(x)).ToArray(),
        _ => throw new InvalidDataException($"{name} is not a byte array"),
    };
    public string Str(string name) => this[name] as string ?? throw new InvalidDataException($"{name} is not a string");
    public long I(string name) => ToLong(this[name]);
    public float F(string name) => this[name] switch
    {
        float f => f,
        double d => (float)d,
        var v => ToLong(v),
    };
    public bool B(string name) => this[name] switch { bool b => b, var v => ToLong(v) != 0 };

    public static long ToLong(object? v) => v switch
    {
        long l => l,
        ulong u => unchecked((long)u),
        bool b => b ? 1 : 0,
        float f => (long)f,
        double d => (long)d,
        _ => throw new InvalidDataException($"not a number: {v?.GetType().Name ?? "null"}"),
    };

    /// <summary>(x, y, z) of a Vector3f.</summary>
    public (float X, float Y, float Z) V3(string name)
    {
        var o = Obj(name);
        return (o.F("x"), o.F("y"), o.F("z"));
    }
}

/// <summary>Reads object data according to its type tree (Unity's SerializedFile rules: align to 4 after fields that
/// carry the 0x4000 meta flag; arrays are a size followed by elements).</summary>
public static class TypeTreeReader
{
    public static UObject ReadObject(TypeTreeNode root, EndianReader r)
    {
        var v = ReadValue(root, r);
        return v as UObject ?? throw new InvalidDataException($"root type {root.Type} is not a class");
    }

    public static object? ReadValue(TypeTreeNode node, EndianReader r)
    {
        var align = node.Aligned;
        object? value;
        switch (node.Type)
        {
            case "SInt8": value = (long)r.I8(); break;
            case "UInt8": case "char": value = (long)r.U8(); break;
            case "short": case "SInt16": value = (long)r.I16(); break;
            case "UInt16": case "unsigned short": value = (long)r.U16(); break;
            case "int": case "SInt32": value = (long)r.I32(); break;
            case "UInt32": case "unsigned int": case "Type*": value = (long)r.U32(); break;
            case "long long": case "SInt64": value = r.I64(); break;
            case "UInt64": case "unsigned long long": case "FileSize": value = r.U64(); break;
            case "float": value = r.F32(); break;
            case "double": value = r.F64(); break;
            case "bool": value = r.Bool(); break;
            case "string":
                {
                    var n = r.I32();
                    if (n < 0 || n > r.Remaining) throw new InvalidDataException("bad string length");
                    value = Encoding.UTF8.GetString(r.Bytes(n));
                    if (node.Children.Count > 0 && node.Children[0].Aligned) align = true;
                    break;
                }
            case "TypelessData":
                {
                    var n = r.I32();
                    if (n < 0 || n > r.Remaining) throw new InvalidDataException("bad data length");
                    value = r.Bytes(n);
                    break;
                }
            case "ReferencedObject":
            case "ManagedReferencesRegistry":
                throw new NotSupportedException($"{node.Type} (SerializeReference) is not supported");
            default:
                if ((node.TypeFlags & 1) != 0 && node.Children.Count == 2) value = ReadArray(node, r);
                else if (node.Children.Count == 1 && node.Children[0].Type == "Array")
                {
                    if (node.Children[0].Aligned) align = true;
                    value = ReadArray(node.Children[0], r);
                }
                else
                {
                    var o = new UObject();
                    foreach (var c in node.Children) o.Add(c.Name, ReadValue(c, r));
                    value = o;
                }
                break;
        }
        if (align) r.Align(4);
        return value;
    }

    /// <summary>An "Array" node: children are (int size, T data).</summary>
    private static object ReadArray(TypeTreeNode array, EndianReader r)
    {
        var n = r.I32();
        if (n < 0 || n > r.Remaining) throw new InvalidDataException($"bad array size {n}");
        var elem = array.Children[1];
        if ((elem.Type is "UInt8" or "char" or "SInt8") && elem.Children.Count == 0 && !elem.Aligned) return r.Bytes(n);
        var list = new List<object?>(n);
        for (var i = 0; i < n; i++) list.Add(ReadValue(elem, r));
        return list;
    }
}
