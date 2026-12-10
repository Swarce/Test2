using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The custom-item KBE methods with their UGC property write-through (online-full.md §3.9, onl_ugc B4). The reply is exactly
/// the <see cref="AvatarStoreHandlers"/> row's (same echo, same persistence); on 200 the property blob the client now
/// holds in <c>ugcItems[type].&lt;oneof&gt;.properties[id]</c> is mirrored into the file row, so the next login emits the
/// state the client computed in-session. What each client handler writes (read in the disassembly):
/// <list type="bullet">
/// <item>66 reqUpgradeCustomWeaponAimRate(UINT32 id, INT32 rate): onUpgradeCustomWeaponAimRateResult stores the rate
/// in WeaponProperty.aimRate (11) and maxAimRate (17);</item>
/// <item>67 reqResetCustomWeaponAttribute(UINT32 id, UINT8, BLOB WeaponProperty): the reply echoes the blob, which
/// replaces the property;</item>
/// <item>68 reqUpgradeCustomWeaponNew(UINT32 id, INT32 lv, INT32 type): onUpgradeCustomWeaponNewResult stores lv in
/// WeaponProperty.extraData (16).level (2);</item>
/// <item>70 reqActiveCustomArmorNew(UINT32 id, INT32 type): the reply's fresh ArmorProperty replaces the armor's (type 7).</item>
/// </list>
/// The id is the custom item's UGC file index. A file the server does not know is left alone (the reply is unchanged).
/// 72 reqUseWeaponEffect is not mirrored: the client picks the WeaponProperty field from the effect's type in its
/// weapon-effect config (types 1-3, 7-9, 11, 12 -&gt; fields 13, 14, 15, 20, 22, 21, 18, 19), a table the server does not
/// decode. Expected; to be confirmed on a device.
/// </summary>
public sealed class UgcCustomItemMethod(ushort utype) : IKbeMethodHandler
{
    public ushort Utype { get; } = utype;

    /// <summary>The utypes this class answers (one instance each in OnlineHandlers.KbeMethods).</summary>
    public static readonly ushort[] Utypes = [66, 67, 68, 70];

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        var row = AvatarStoreHandlers.Row(Utype);
        var a = KbeArgs.Read(ref args, row.RequestTypes);
        var (reply, note) = row.Answer(new StoreCtx(ctx.Store, ctx.AccountId, WeaponGrades.For), a);
        string through = "";
        if (reply[0].Num == AvatarDef.SuccessCode)
        {
            uint id = a[0].U32;
            uint type = Utype == 70 ? UgcRules.Armor : UgcRules.Weapon;
            Func<byte[], byte[]?> edit = Utype switch
            {
                66 => p => UgcCodec.SetInt32Fields(p, (11, a[1].I32), (17, a[1].I32)),
                67 => _ => a[2].Bytes,
                68 => p => UgcCodec.EditMessageField(p, 16, x => UgcCodec.SetInt32Fields(x, (2, a[1].I32))),
                _ => _ => reply[2].Bytes,
            };
            through = WriteThrough(ctx, type, id, edit);
        }
        var payload = KbeArgs.Write(row.ReplyTypes, reply);
        return new KbeMethodResult($"{row.Name}({string.Join(", ", a)}) -> {row.ReplyName}({reply[0].Num}) {note}{through}",
            new KbePush(row.Alias, payload));
    }

    /// <summary>Replace the property of file (type, id) with <paramref name="edit"/>'s result; a log suffix.</summary>
    public static string WriteThrough(KbeMethodCtx ctx, uint type, uint id, Func<byte[], byte[]?> edit)
    {
        string result = $"; UGC file ({type},{id}) unknown, not mirrored";
        ctx.Mutate(acc =>
        {
            if (UgcRules.Find(acc.Online.Ugc, type, id) is not { } f) return false;
            var next = edit(f.Property);
            if (next == null) { result = $"; UGC file ({type},{id}) property malformed, kept"; return false; }
            if (next.AsSpan().SequenceEqual(f.Property)) { result = $"; UGC file ({type},{id}) property unchanged"; return false; }
            if (next.Length > UgcRules.MaxPropertyBytes) { result = $"; UGC file ({type},{id}) property {next.Length} B over the cap, kept"; return false; }
            f.Property = next;
            f.UpdateTime = ctx.UnixNow;
            result = $"; UGC file ({type},{id}) property mirrored ({next.Length} B)";
            return true;
        });
        return result;
    }
}

/// <summary>
/// ActiveAndEquipCustomSkinRequest{1 skinId} (sent after a UGC copy, RookieRewardsItemTipsCtrl): the client's global
/// handler sets <c>ugcItems[2].skins.properties[skinId].level = 1</c> on isSuccess, and its indexer throws for an unknown
/// skin. So: the custom skin file exists -&gt; SkinProperty.level (1) = 1 is stored and isSuccess=1; otherwise isSuccess=0
/// (the handler skips). Expected; to be confirmed on a device.
/// </summary>
public sealed class UgcCommonHandlers : ICommonHandler
{
    public IEnumerable<string> Kinds => ["ActiveAndEquipCustomSkinRequest"];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = Equip.RequestFields.Parse(body);
        uint skin = f?.U32(1) ?? 0;
        bool ok = false;
        if (f != null)
            ctx.Mutate(a =>
            {
                if (UgcRules.Find(a.Online.Ugc, UgcRules.Skin, skin) is not { } file) return false;
                ok = true;
                var next = UgcCodec.SetInt32Fields(file.Property, (1, 1));
                if (next == null || next.Length > UgcRules.MaxPropertyBytes || next.AsSpan().SequenceEqual(file.Property)) return false;
                file.Property = next;
                return true;
            });
        return ok ? new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), $"custom skin {skin} active (level 1)")
                  : new CommonReply(CommonCodec.ResponseFor(kind), [], $"refused (custom skin {skin} unknown)");
    }
}
