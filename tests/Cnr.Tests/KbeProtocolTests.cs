using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Golden-byte tests for the KBE wire serializers and the server->client payload builders. The wire format
/// (little-endian ints, NUL-terminated ASCII, uint32-length blobs, 4-byte float / 8-byte double, Vector* as
/// packed floats, UNICODE as a uint32-length UTF-8 blob) is fixed by the KBEngine client's MemoryStream, so
/// these assert exact bytes. Only the baked property/method *alias ids* are unknown at build time; the builders
/// take them as arguments, so everything here is deterministic. See docs/research/04-kbengine.md.
/// </summary>
public sealed class KbeProtocolTests
{
    [Fact]
    public void Writer_primitives_are_little_endian()
    {
        var w = new KbeWriter();
        w.U16(0x0102);
        w.U32(0x01020304);
        w.U64(0x0102030405060708);
        Assert.Equal(new byte[]
        {
            0x02, 0x01,
            0x04, 0x03, 0x02, 0x01,
            0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
        }, w.ToArray());
    }

    [Fact]
    public void Writer_string_is_ascii_nul_terminated()
    {
        var w = new KbeWriter();
        w.Str("ok");
        Assert.Equal(new byte[] { (byte)'o', (byte)'k', 0 }, w.ToArray());
    }

    [Fact]
    public void Writer_blob_is_length_prefixed()
    {
        var w = new KbeWriter();
        w.Blob(new byte[] { 0xAA, 0xBB });
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x00, 0xAA, 0xBB }, w.ToArray());
    }

    [Fact]
    public void Writer_unicode_is_utf8_length_prefixed_blob()
    {
        var w = new KbeWriter();
        w.Unicode("é");                       // U+00E9 -> 2 UTF-8 bytes C3 A9
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x00, 0xC3, 0xA9 }, w.ToArray());
    }

    [Fact]
    public void Float_and_double_round_trip_through_reader()
    {
        var w = new KbeWriter();
        w.Float(1.5f);
        w.Double(-2.25);
        w.Vector3(1f, 2f, 3f);
        var bytes = w.ToArray();
        Assert.Equal(4 + 8 + 12, bytes.Length);

        var r = new KbeReader(bytes, 0, bytes.Length);
        Assert.Equal(1.5f, r.Float());
        Assert.Equal(-2.25, r.Double());
        Assert.Equal(1f, r.Float());
        Assert.Equal(2f, r.Float());
        Assert.Equal(3f, r.Float());
        Assert.Equal(bytes.Length, r.Pos);
    }

    [Fact]
    public void EntityEnterWorld_is_eid_moduleId_onground_and_has_no_spaceId()
    {
        var body = KbeMsg.EntityEnterWorld(entityId: 1);   // defaults moduleId=1, isOnGround=1
        Assert.Equal(new byte[]
        {
            0x01, 0x00, 0x00, 0x00,  // int32 eid = 1
            0x01,                    // uint8 moduleId = 1 (a valid id; read before the entity-exists check)
            0x01,                    // int8 isOnGround = 1
        }, body);
    }

    [Fact]
    public void UpdatePropertys_empty_is_just_the_entity_id()
    {
        // An empty set is a valid no-op: the client's read loop never runs and the entity keeps its defaults.
        var body = KbeMsg.UpdatePropertys(1, useAlias: true, Array.Empty<(ushort, byte[])>());
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, body);
    }

    [Fact]
    public void UpdatePropertys_alias_uses_one_byte_ids_then_values()
    {
        // Two int32 properties, alias ids 5 and 9 (illustrative — real alias ids are baked and unknown).
        var coins = Val(w => w.I32(100));
        var level = Val(w => w.I32(7));
        var body = KbeMsg.UpdatePropertys(1, useAlias: true, new (ushort, byte[])[] { (5, coins), (9, level) });
        Assert.Equal(new byte[]
        {
            0x01, 0x00, 0x00, 0x00,        // int32 eid
            0x05, 0x64, 0x00, 0x00, 0x00,  // alias 5, int32 100
            0x09, 0x07, 0x00, 0x00, 0x00,  // alias 9, int32 7
        }, body);
    }

    [Fact]
    public void UpdatePropertys_without_alias_uses_two_byte_ids()
    {
        var body = KbeMsg.UpdatePropertys(1, useAlias: false, new (ushort, byte[])[] { (0x0102, Val(w => w.U8(0xFF))) });
        Assert.Equal(new byte[]
        {
            0x01, 0x00, 0x00, 0x00,  // int32 eid
            0x02, 0x01,              // uint16 utype 0x0102
            0xFF,                    // value
        }, body);
    }

    [Fact]
    public void RemoteMethodCall_alias_is_eid_methodId_then_args()
    {
        // Illustrative shape of the login-complete call: alias id 3, args (uint64 now).
        var args = Val(w => w.U64(0x1122334455667788));
        var body = KbeMsg.RemoteMethodCall(1, useAlias: true, methodId: 3, args);
        Assert.Equal(new byte[]
        {
            0x01, 0x00, 0x00, 0x00,                          // int32 eid
            0x03,                                            // uint8 method alias
            0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,  // uint64 arg
        }, body);
    }

    private static byte[] Val(Action<KbeWriter> write) { var w = new KbeWriter(); write(w); return w.ToArray(); }
}
