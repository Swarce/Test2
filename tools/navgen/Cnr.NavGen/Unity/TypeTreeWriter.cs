using System.Buffers.Binary;
using System.Text;

namespace Cnr.NavGen.Unity;

/// <summary>Growable byte buffer with switchable endianness (the write side of <see cref="EndianReader"/>).</summary>
public sealed class EndianWriter(bool bigEndian = false)
{
    private readonly MemoryStream _s = new();
    public bool BigEndian { get; set; } = bigEndian;
    public int Length => (int)_s.Length;
    public byte[] ToArray() => _s.ToArray();

    public void Bytes(ReadOnlySpan<byte> b) => _s.Write(b);
    public void U8(byte v) => _s.WriteByte(v);
    public void Bool(bool v) => _s.WriteByte(v ? (byte)1 : (byte)0);
    public void U16(ushort v) { Span<byte> b = stackalloc byte[2]; if (BigEndian) BinaryPrimitives.WriteUInt16BigEndian(b, v); else BinaryPrimitives.WriteUInt16LittleEndian(b, v); _s.Write(b); }
    public void I16(short v) => U16(unchecked((ushort)v));
    public void U32(uint v) { Span<byte> b = stackalloc byte[4]; if (BigEndian) BinaryPrimitives.WriteUInt32BigEndian(b, v); else BinaryPrimitives.WriteUInt32LittleEndian(b, v); _s.Write(b); }
    public void I32(int v) => U32(unchecked((uint)v));
    public void U64(ulong v) { Span<byte> b = stackalloc byte[8]; if (BigEndian) BinaryPrimitives.WriteUInt64BigEndian(b, v); else BinaryPrimitives.WriteUInt64LittleEndian(b, v); _s.Write(b); }
    public void I64(long v) => U64(unchecked((ulong)v));
    public void F32(float v) => U32(BitConverter.SingleToUInt32Bits(v));
    public void F64(double v) => U64(BitConverter.DoubleToUInt64Bits(v));
    public void CString(string s) { _s.Write(Encoding.UTF8.GetBytes(s)); _s.WriteByte(0); }

    /// <summary>Pads with zeros to a multiple of <paramref name="n"/> (relative to the start of this buffer).</summary>
    public void Align(int n)
    {
        while (_s.Length % n != 0) _s.WriteByte(0);
    }
}

/// <summary>Serialises a <see cref="UObject"/> with a type tree: the exact inverse of <see cref="TypeTreeReader"/>
/// (same alignment and array rules), so writer(reader(object)) reproduces the original bytes. Every field of the tree
/// must be present in the object; a missing field or a value of the wrong kind is an error, never a default.</summary>
public static class TypeTreeWriter
{
    public static byte[] WriteObject(TypeTreeNode root, UObject value, bool bigEndian = false)
    {
        var w = new EndianWriter(bigEndian);
        WriteValue(root, value, w, root.Name);
        return w.ToArray();
    }

    public static void WriteValue(TypeTreeNode node, object? value, EndianWriter w, string path)
    {
        var align = node.Aligned;
        switch (node.Type)
        {
            case "SInt8": w.U8(unchecked((byte)(sbyte)Num(value, path))); break;
            case "UInt8": case "char": w.U8(unchecked((byte)Num(value, path))); break;
            case "short": case "SInt16": w.I16(unchecked((short)Num(value, path))); break;
            case "UInt16": case "unsigned short": w.U16(unchecked((ushort)Num(value, path))); break;
            case "int": case "SInt32": w.I32(unchecked((int)Num(value, path))); break;
            case "UInt32": case "unsigned int": case "Type*": w.U32(unchecked((uint)Num(value, path))); break;
            case "long long": case "SInt64": w.I64(Num(value, path)); break;
            case "UInt64": case "unsigned long long": case "FileSize":
                w.U64(value is ulong u ? u : unchecked((ulong)Num(value, path)));
                break;
            case "float":
                w.F32(value switch { float f => f, double d => (float)d, _ => throw Bad(path, "float", value) });
                break;
            case "double":
                w.F64(value switch { double d => d, float f => f, _ => throw Bad(path, "double", value) });
                break;
            case "bool": w.Bool(value is bool b ? b : throw Bad(path, "bool", value)); break;
            case "string":
                {
                    var bytes = Encoding.UTF8.GetBytes(value as string ?? throw Bad(path, "string", value));
                    w.I32(bytes.Length);
                    w.Bytes(bytes);
                    if (node.Children.Count > 0 && node.Children[0].Aligned) align = true;
                    break;
                }
            case "TypelessData":
                {
                    var bytes = value as byte[] ?? throw Bad(path, "byte[]", value);
                    w.I32(bytes.Length);
                    w.Bytes(bytes);
                    break;
                }
            case "ReferencedObject":
            case "ManagedReferencesRegistry":
                throw new NotSupportedException($"{node.Type} (SerializeReference) is not supported");
            default:
                if ((node.TypeFlags & 1) != 0 && node.Children.Count == 2) WriteArray(node, value, w, path);
                else if (node.Children.Count == 1 && node.Children[0].Type == "Array")
                {
                    if (node.Children[0].Aligned) align = true;
                    WriteArray(node.Children[0], value, w, path);
                }
                else
                {
                    var o = value as UObject ?? throw Bad(path, node.Type, value);
                    foreach (var c in node.Children)
                    {
                        if (!o.Has(c.Name)) throw new InvalidDataException($"{path}.{c.Name} ({c.Type}) is missing");
                        WriteValue(c, o[c.Name], w, $"{path}.{c.Name}");
                    }
                }
                break;
        }
        if (align) w.Align(4);
    }

    private static void WriteArray(TypeTreeNode array, object? value, EndianWriter w, string path)
    {
        var elem = array.Children[1];
        if (value is byte[] bytes)
        {
            if (!((elem.Type is "UInt8" or "char" or "SInt8") && elem.Children.Count == 0 && !elem.Aligned))
                throw Bad(path, $"array of {elem.Type}", value);
            w.I32(bytes.Length);
            w.Bytes(bytes);
            return;
        }
        var list = value as List<object?> ?? throw Bad(path, "list", value);
        w.I32(list.Count);
        for (var i = 0; i < list.Count; i++) WriteValue(elem, list[i], w, $"{path}[{i}]");
    }

    private static long Num(object? v, string path) => v switch
    {
        long l => l,
        int i => i,
        ulong u => unchecked((long)u),
        bool b => b ? 1 : 0,
        byte b => b,
        _ => throw Bad(path, "integer", v),
    };

    private static InvalidDataException Bad(string path, string want, object? got) =>
        new($"{path}: expected {want}, got {got?.GetType().Name ?? "null"}");
}
