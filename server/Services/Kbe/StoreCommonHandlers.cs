using Cnr.Core;
using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>
/// The store CommonRequests (reqCommonRequest, utype 126 -&gt; onCommonResponse, alias 21) for the item families the KBE
/// buy methods do not cover: character items, fly effects, mutation-monster items (buy, then the equip the store sends
/// right after it) and the four survival props, plus the collect toggle. Every reply is <c>CommonResponse{CallId, ErrorCode=Success 1, Any{type_url, value=08 01}}</c>: the
/// response's field 1 (code, or isSuccess for UpdateCollectItemResponse) = 1 = Success. The client records the purchase
/// in-session from its own CommonResponse callback (NewUserDataPrefs b__137_57 for character items, verified; b__137_11
/// for fly effects, inferred: its body adds to flyEffects but its request/response slot mapping is not verified; the
/// monster and survival callbacks are inferred) and reloads ownership at login from the AvatarData fields
/// AvatarDataBuilder writes from the persisted lists. Request and response shapes, the type_url package and the
/// Success values were read from the client (descriptor literal and skeletons); behaviour is expected, to be confirmed
/// on a device. The price is ignored (offline, nothing is charged).
/// </summary>
public sealed class StoreCommonHandlers(AccountStore store)
{
    public const string BuyCharacterItemResponseType = EquipCodec.TypeUrlPrefix + "BuyCharacterItemResponse";
    public const string ModifyEquippedCharacterItemResponseType = EquipCodec.TypeUrlPrefix + "ModifyEquippedCharacterItemResponse";
    public const string ActiveFlyEffectResponseType = EquipCodec.TypeUrlPrefix + "ActiveFlyEffectResponse";
    public const string EquipFlyEffectResponseType = EquipCodec.TypeUrlPrefix + "EquipFlyEffectResponse";
    public const string BuyMutationMonsterResponseType = EquipCodec.TypeUrlPrefix + "BuyMutationMonsterResponse";
    public const string ModifyEquippedMutationMonsterResponseType = EquipCodec.TypeUrlPrefix + "ModifyEquippedMutationMonsterResponse";
    public const string UnlockOrUpgradeSurvivalPropsResponseType = EquipCodec.TypeUrlPrefix + "UnlockOrUpgradeSurvivalPropsResponse";
    public const string UpdateCollectItemResponseType = EquipCodec.TypeUrlPrefix + "UpdateCollectItemResponse";

    // PropsType values UnlockOrUpgradeSurvivalPropsRequest.propsType carries for the four survival families.
    public const uint PropsStrategyTool = 59, PropsToolSkin = 61, PropsGuard = 62, PropsGlider = 63, PropsDiveEffect = 64;

    /// <summary>True for the CommonRequest methods this class answers.</summary>
    public static bool Handles(string method) => method is "BuyCharacterItemRequest" or "ModifyEquippedCharacterItemRequest"
        or "ActiveFlyEffectRequest" or "EquipFlyEffectRequest" or "BuyMutationMonsterRequest" or "ModifyEquippedMutationMonsterRequest"
        or "UnlockOrUpgradeSurvivalPropsRequest" or "UpdateCollectItemRequest";

    /// <summary>
    /// Apply one request (persisting before the caller replies) and return the response type_url to answer with value
    /// <c>08 01</c>, or null when the request body is malformed (logged; no reply, nothing stored) or the method is not
    /// one of <see cref="Handles"/>. Synchronous: the caller sends the reply.
    /// </summary>
    public string? Handle(ulong accountId, string method, byte[] anyValue)
    {
        var f = new ulong[5]; // fields 1..4 (varint) of the request; index 0 unused
        // ModifyEquippedMutationMonsterRequest.itemIds (field 1, repeated uint32): packed (proto3 default) or unpacked.
        bool listField1 = method == "ModifyEquippedMutationMonsterRequest";
        var ids = new List<uint>();
        try
        {
            var pr = new ProtoReader(anyValue);
            while (pr.ReadTag(out int field, out int wire))
            {
                if (listField1 && field == 1 && wire == 2)
                {
                    var packed = new ProtoReader(pr.Bytes());
                    while (!packed.End) ids.Add((uint)packed.Varint());
                }
                else if (field is >= 1 and <= 4 && wire == 0)
                {
                    f[field] = pr.Varint();
                    if (listField1 && field == 1) ids.Add((uint)f[1]);
                }
                else pr.Skip(wire);
            }
        }
        catch (FormatException) { Log.Warn("kbe", $"<- {method} malformed; ignored"); return null; }

        switch (method)
        {
            case "BuyCharacterItemRequest":
            {
                uint id = (uint)f[1];                                    // itemId
                bool added = store.AddOwned(accountId, OwnedKind.CharacterItem, id);
                Log.Info("kbe", $"<- BuyCharacterItemRequest(itemId={id}) -> Success{(added ? " +owned" : "")}");
                return BuyCharacterItemResponseType;
            }
            case "ModifyEquippedCharacterItemRequest":
            {
                uint id = (uint)f[1];                                    // itemId
                store.SetEquippedCharacterItem(accountId, id);
                Log.Info("kbe", $"<- ModifyEquippedCharacterItemRequest(itemId={id}) -> Success");
                return ModifyEquippedCharacterItemResponseType;
            }
            case "ActiveFlyEffectRequest":
            {
                uint id = (uint)f[1];                                    // effectId (field 2 isFree is only logged)
                bool added = store.AddOwned(accountId, OwnedKind.FlyEffect, id);
                Log.Info("kbe", $"<- ActiveFlyEffectRequest(effectId={id}, isFree={f[2] != 0}) -> Success{(added ? " +owned" : "")}");
                return ActiveFlyEffectResponseType;
            }
            case "EquipFlyEffectRequest":
            {
                uint id = (uint)f[1];                                    // effectId
                store.SetEquippedFlyEffect(accountId, id);
                Log.Info("kbe", $"<- EquipFlyEffectRequest(effectId={id}) -> Success");
                return EquipFlyEffectResponseType;
            }
            case "BuyMutationMonsterRequest":
            {
                uint id = (uint)f[1];                                    // itemId
                bool added = store.AddOwned(accountId, OwnedKind.MutationMonster, id);
                Log.Info("kbe", $"<- BuyMutationMonsterRequest(itemId={id}) -> Success{(added ? " +owned" : "")}");
                return BuyMutationMonsterResponseType;
            }
            case "ModifyEquippedMutationMonsterRequest":
            {
                // The store sends this right after a successful BuyMutationMonsterRequest (StoreBuyConfirmWindow
                // <BuyMonsterItem>b__37_0: the equipped list plus the new item while it holds at most 3) behind a
                // RequestServerResultCtrl overlay that only its callback (b__37_1) closes; the warehouse sends it too.
                // The reply's code (field 1) = Success 1 makes the callback raise its success event. The list replaces the
                // stored one.
                store.SetEquippedMutationMonsters(accountId, ids);
                Log.Info("kbe", $"<- ModifyEquippedMutationMonsterRequest(itemIds=[{string.Join(",", ids)}]) -> Success");
                return ModifyEquippedMutationMonsterResponseType;
            }
            case "UnlockOrUpgradeSurvivalPropsRequest":
            {
                ulong type = f[1]; uint id = (uint)f[2];                 // propsType (PropsType enum), id
                string what;
                switch (type)
                {
                    case PropsStrategyTool: what = $"strategy tool lv={store.AddOrUpgradeStrategyTool(accountId, id)}"; break;
                    case PropsToolSkin: what = Owned(AddToolSkin(accountId, id), "strategy-tool skin"); break;
                    case PropsGuard: what = Owned(store.AddOwned(accountId, OwnedKind.SurvivalGuard, id), "guard"); break;
                    case PropsGlider: what = Owned(store.AddOwned(accountId, OwnedKind.SurvivalGlider, id), "glider"); break;
                    case PropsDiveEffect: what = Owned(store.AddOwned(accountId, OwnedKind.SurvivalDiveEffect, id), "dive effect"); break;
                    default: what = "unknown propsType, not stored"; break; // still answered, so the spinner closes
                }
                Log.Info("kbe", $"<- UnlockOrUpgradeSurvivalPropsRequest(propsType={type}, id={id}) -> Success ({what})");
                return UnlockOrUpgradeSurvivalPropsResponseType;
            }
            case "UpdateCollectItemRequest":
                // The collect (favourite) toggle: the client keeps it itself (AddOrRemoveCollectedItem on isSuccess); not
                // persisted here, so it does not survive a relogin (inferred).
                Log.Info("kbe", $"<- UpdateCollectItemRequest(action={f[1]}, propsType={f[2]}, isSystem={f[3] != 0}, itemId={f[4]}) -> Success (not stored)");
                return UpdateCollectItemResponseType;
            default:
                return null;
        }
    }

    private static string Owned(bool added, string what) => added ? what + " +owned" : what;

    /// <summary>A strategy-tool skin (propsType 61): persisted in SurvivalModeProps.strategyToolSkins (2), so
    /// EquipSurvivalPropsRequest(61) still finds it unlocked after a relogin (onl_equip coverage gap).</summary>
    private bool AddToolSkin(ulong accountId, uint id)
    {
        bool added = false;
        store.MutateIf(accountId, a =>
        {
            var skins = a.Online.Cosmetics.SurvivalToolSkins;
            if (id == 0 || skins.Contains(id)) return false;
            skins.Add(id);
            return added = true;
        });
        return added;
    }
}
