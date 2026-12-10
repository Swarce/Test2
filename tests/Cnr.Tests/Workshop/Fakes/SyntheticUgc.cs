using System.Security.Cryptography;
using Cnr.Services.Kbe;
using Cnr.WorkshopArchive.Official;

namespace Cnr.Tests.Workshop.Fakes;

/// <summary>
/// Synthetic official answers in the recorded SHAPE only (field numbers from the descriptor set, values invented):
/// no captured reply and no real creation is in the repo. Hosts are reserved example names.
/// </summary>
internal static class SyntheticUgc
{
    public const string FrontendHost = "frontend.example";
    public const int FrontendPort = 8443;
    public const string S3Address = "s3.example/ugc";
    public static readonly ServerTarget Front = ParseFront(Endpoints.FrontDefault);

    public static ServerTarget ParseFront(string url)
    {
        Assert.True(ServerTarget.TryParseFront(url, out var t, out var why), why);
        return t!;
    }

    public record Url(string Key, int Protocol, string Address, uint Port);

    public static byte[] ServerUrl(int protocol, string address, uint port)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)protocol); w.OptString(2, address); w.OptVarint(3, port);
        return w.ToArray();
    }

    public static byte[] Group(int state, string id, string name, params Url[] servers)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)state); w.OptString(2, id); w.OptString(3, name);
        foreach (var s in servers)
        {
            var e = new ProtoWriter();
            e.OptString(1, s.Key);
            e.LenField(2, ServerUrl(s.Protocol, s.Address, s.Port));
            w.LenField(4, e.ToArray());
        }
        w.OptString(5, "Synthetic bulletin");
        return w.ToArray();
    }

    public static Url[] DefaultServers(string frontendHost = FrontendHost, int frontendProto = 2, uint frontendPort = FrontendPort,
        string s3Address = S3Address, int s3Proto = 2) =>
    [
        new("FRONTEND", frontendProto, frontendHost, frontendPort),
        new("GATEWAY", 2, "gateway.example", 16001),
        new("S3", s3Proto, s3Address, 443),
        new("STORAGE", 2, "storage.example/Storage", 443),
        new("UGC", 1, "ugc.example", 84),
        new("KBE", 3, "kbe.example", 20013),
        new("KBE_PROXY", 3, "kbe-proxy.example", 20013),
    ];

    public static byte[] RouterReplyBytes(int code = 1, params byte[][] groups)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)code);
        foreach (var g in groups) w.LenField(2, g);
        w.OptString(3, "{}");
        return w.ToArray();
    }

    public static byte[] DefaultRouterReply() => RouterReplyBytes(1, Group(0, "1", "product", DefaultServers()));

    public static RouterResult DefaultRouter() => Cnr.WorkshopArchive.Official.RouterReply.Parse(DefaultRouterReply());

    public static byte[] PreviewBytes(ulong id)
    {
        // a PNG signature followed by synthetic bytes
        var b = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0);
        for (int i = 8; i < b.Length; i++) b[i] = (byte)(id + (ulong)i);
        return b;
    }

    public static byte[] ShareFileData(ulong id, int type = 1, int subType = 0, ulong creatorId = 0,
        uint[]? tags = null, string? previewMd5 = null)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, id);
        if (creatorId != 0)
        {
            var avatar = new ProtoWriter(); avatar.OptVarint(1, creatorId); avatar.OptString(2, $"Synthetic Creator {creatorId % 100}");
            var info = new ProtoWriter(); info.LenField(9, avatar.ToArray());
            w.LenField(2, info.ToArray());
        }
        w.OptInt32(3, 1_700_000_000);
        w.OptString(5, $"Synthetic Weapon {id % 100}");
        w.OptVarint(6, (ulong)type);
        w.OptInt32(7, subType);
        w.OptString(13, previewMd5 ?? Convert.ToHexStringLower(MD5.HashData(PreviewBytes(id))));
        w.OptVarint(15, 3);
        if (tags is { Length: > 0 })
        {
            var extra = new ProtoWriter(); extra.PackedUInt32(1, tags);
            w.LenField(28, extra.ToArray());
        }
        return w.ToArray();
    }

    public static byte[] CursorPage(int nextCursor, params byte[][] files) => RankPage(nextCursor, [], files);

    /// <summary>GetShareFileRankResponse{1 nextCursorId, 2 files, 3 nextMagicNumbers packed} (all.fds field numbers).</summary>
    public static byte[] RankPage(int nextCursor, ulong[] nextMagic, params byte[][] files)
    {
        var w = new ProtoWriter();
        w.OptInt32(1, nextCursor);
        foreach (var f in files) w.LenField(2, f);
        if (nextMagic.Length > 0)
        {
            var p = new ProtoWriter(); foreach (var m in nextMagic) p.Varint(m);
            w.LenField(3, p.ToArray());
        }
        return w.ToArray();
    }

    /// <summary>The synthetic nextMagicNumbers the default rank page hands out with cursor 36.</summary>
    public static readonly ulong[] DefaultMagic = [11, 22];

    public static byte[] FilesPage(params byte[][] files)
    {
        var w = new ProtoWriter();
        foreach (var f in files) w.LenField(1, f);
        return w.ToArray();
    }

    public static byte[] ShadowFileData(ulong id, int type = 3)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, id); w.OptVarint(2, (ulong)type); w.OptString(10, $"Synthetic Map {id % 100}");
        return w.ToArray();
    }

    public static byte[] UserInfo(ulong avatarId)
    {
        var avatar = new ProtoWriter(); avatar.OptVarint(1, avatarId); avatar.OptString(2, "Synthetic Creator");
        var info = new ProtoWriter(); info.LenField(9, avatar.ToArray());
        return info.ToArray();
    }

    public static byte[] ApiResponse(int errorCode, string? typeUrl, byte[]? value)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)errorCode);
        if (typeUrl != null)
        {
            var any = new ProtoWriter(); any.OptString(1, typeUrl);
            if (value is { Length: > 0 }) any.LenField(2, value);
            w.LenField(2, any.ToArray());
        }
        return w.ToArray();
    }

    public static byte[] RankAnswer(int nextCursor, params byte[][] files) =>
        ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileRank), CursorPage(nextCursor, files));

    public static byte[] RankAnswerWithMagic(int nextCursor, ulong[] nextMagic, params byte[][] files) =>
        ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileRank), RankPage(nextCursor, nextMagic, files));

    /// <summary>The probe's happy page: three synthetic weapons, ids 1001.., creators 7001.., subType 2, tag 5; next
    /// cursor 36 with nextMagicNumbers <see cref="DefaultMagic"/>.</summary>
    public static byte[] DefaultRankAnswer() => RankAnswerWithMagic(36, DefaultMagic,
        ShareFileData(1001, 1, 2, 7001, [5]), ShareFileData(1002, 1, 0, 7002, [5, 9]), ShareFileData(1003, 1, 0, 7003));
}
