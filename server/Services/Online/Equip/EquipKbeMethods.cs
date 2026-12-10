using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Equip;

/// <summary>
/// reqEquippedSkin (utype 48, avatar_table.txt:50 <c>UINT32 skinId, UINT8 isSystem</c>): the warehouse character-skin
/// equip. Reply alias 30 onEquippedListChanged(INT32 5, BLOB EquippedList) with exactly ONE item: the client replaces
/// equippeds.skins with the list and reads only [0]. The byte on the wire IS isSystem: WarehouseSkinListCtrl::OnEquip
/// (0x3FDDB00-0x3FDDB20) passes !SkinItemInfo.IsCustom (<c>cmp w8,#0; cset w2,eq</c>) to CommonCtrl::ReqEquipSkin, which
/// boxes it unchanged (skeleton: Avatar.reqEquippedSkin(uint skinId, byte isSystem)). The client's IsEquipped test is
/// <c>isSystem XOR IsCustom</c>, so a system skin (wire 1) must come back with isSystem=1. The skin is persisted
/// (EquippedData 3 at login). Without the reply the warehouse hangs on its spinner. Expected; to be confirmed on a device.
/// </summary>
public sealed class EquippedSkinMethod : IKbeMethodHandler
{
    /// <summary>onEquippedListChanged itemType for the skins list (PropsType.Skin).</summary>
    public const int ItemTypeSkin = 5;

    public ushort Utype => AvatarDef.Req.EquippedSkin;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        uint skinId = args.U32();
        bool isSystem = args.U8() != 0;   // wire byte = !IsCustom (see above)
        ctx.Mutate(a =>
        {
            var e = a.Online.Equip;
            if (e.SkinId == skinId && e.SkinIsSystem == isSystem) return false;
            e.SkinId = skinId;
            e.SkinIsSystem = isSystem;
            return true;
        });
        var w = new KbeWriter();
        w.I32(ItemTypeSkin);
        w.Blob(EquipCodec.EquippedItems([(skinId, isSystem)]));
        return new KbeMethodResult($"reqEquippedSkin(skin={skinId}, system={isSystem}) -> onEquippedListChanged(5)",
            new KbePush(AvatarDef.Method_onEquippedListChanged, w.ToArray()));
    }
}

/// <summary>
/// reqEquippedTexturePkg (utype 50, avatar_table.txt:52 <c>UINT32 id</c>): the settings map-texture equip. Reply alias 31
/// onEquippedTexturePkgResult(INT32, UINT32): 200 for an owned pack (the client sends 50 only for an owned one; the
/// server checks the persisted list too), else -1 (the client shows its popup). Persisted as EquippedData 4.
/// </summary>
public sealed class EquippedTexturePkgMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.EquippedTexturePkg;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        uint id = args.U32();
        bool owned = false;
        ctx.Mutate(a =>
        {
            owned = id == 0 || a.TexturePkgs.Contains(id);
            if (!owned || a.Online.Equip.TexturePkgId == id) return false;
            a.Online.Equip.TexturePkgId = id;
            return true;
        });
        var w = new KbeWriter();
        w.I32(owned ? AvatarDef.SuccessCode : -1);
        w.U32(id);
        return new KbeMethodResult($"reqEquippedTexturePkg(id={id}) -> {(owned ? "200" : "-1 (not owned)")}",
            new KbePush(AvatarDef.Method_onEquippedTexturePkgResult, w.ToArray()));
    }
}
