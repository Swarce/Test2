using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Cnr.NavGen.Voxel;

/// <summary>Minimal NBT reader (big-endian; gzip, zlib or raw), enough for the map region files. Values: tag 1..6 as
/// long/float/double, 7 as byte[], 8 string, 9 List, 10 Dictionary, 11 int[], 12 long[].</summary>
public static class Nbt
{
    public static (string Name, object Value) Parse(byte[] data)
    {
        var raw = Decompress(data);
        var r = new Reader(raw);
        var tag = r.U8();
        var name = r.Str();
        return (name, r.Payload(tag, 0));
    }

    public static byte[] Decompress(byte[] data)
    {
        Stream? s = null;
        if (data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b) s = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        else if (data.Length >= 2 && data[0] == 0x78)
        {
            try
            {
                using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
                var o = new MemoryStream();
                z.CopyTo(o);
                return o.ToArray();
            }
            catch (InvalidDataException) { return data; }
        }
        if (s is null) return data;
        using (s)
        {
            var o = new MemoryStream();
            s.CopyTo(o);
            return o.ToArray();
        }
    }

    private sealed class Reader(byte[] b)
    {
        private int _p;

        private ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > b.Length - _p) throw new InvalidDataException($"NBT: read past the end at {_p}");
            var s = b.AsSpan(_p, n);
            _p += n;
            return s;
        }

        public byte U8() => Take(1)[0];
        private int I32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));

        public string Str()
        {
            var n = BinaryPrimitives.ReadUInt16BigEndian(Take(2));
            return Encoding.UTF8.GetString(Take(n));
        }

        public object Payload(int tag, int depth)
        {
            if (depth > 512) throw new InvalidDataException("NBT nested too deep");
            switch (tag)
            {
                case 1: return (long)(sbyte)Take(1)[0];
                case 2: return (long)BinaryPrimitives.ReadInt16BigEndian(Take(2));
                case 3: return (long)I32();
                case 4: return BinaryPrimitives.ReadInt64BigEndian(Take(8));
                case 5: return BinaryPrimitives.ReadSingleBigEndian(Take(4));
                case 6: return BinaryPrimitives.ReadDoubleBigEndian(Take(8));
                case 7: return Take(Count()).ToArray();
                case 8: return Str();
                case 9:
                    {
                        var elem = U8();
                        var n = Count();
                        var l = new List<object>(Math.Min(n, 4096));
                        for (var i = 0; i < n; i++) l.Add(Payload(elem, depth + 1));
                        return l;
                    }
                case 10:
                    {
                        var d = new Dictionary<string, object>(StringComparer.Ordinal);
                        while (true)
                        {
                            var t = U8();
                            if (t == 0) return d;
                            var key = Str();
                            d[key] = Payload(t, depth + 1);
                        }
                    }
                case 11:
                    {
                        var n = Count();
                        var a = new int[n];
                        for (var i = 0; i < n; i++) a[i] = I32();
                        return a;
                    }
                case 12:
                    {
                        var n = Count();
                        var a = new long[n];
                        for (var i = 0; i < n; i++) a[i] = BinaryPrimitives.ReadInt64BigEndian(Take(8));
                        return a;
                    }
                default: throw new InvalidDataException($"NBT: unknown tag {tag} at {_p}");
            }
        }

        private int Count()
        {
            var n = I32();
            if (n < 0 || n > b.Length - _p + 1) throw new InvalidDataException("NBT: bad length");
            return n;
        }
    }
}
