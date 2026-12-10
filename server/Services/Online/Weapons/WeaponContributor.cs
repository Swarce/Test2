using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Weapons;

/// <summary>
/// The login fields of the weapon feature (online-full.md §1.5 / §3.2): AvatarData 25 mutationMonsterInfos (retrofit points and
/// monster skin), 39 systemWeaponModifiedRecords (rebuild records), and inside each owned weapon's WeaponExtraData 3
/// inlayCards (the slots reqEquippedWeaponInlayCard stored, padded with 0 to the weapon's slot count), 4 skinId (the
/// weapon skin reqEquippedSystemWeaponSkin stored, mapped to its weapon by system_weapon_skin) and 5 plateNumber. Each
/// only when set. Weapon relations (38), plates (31), modifiers (props 35) and the card / debris counters are emitted
/// by the reward-state contributor. Expected; to be confirmed on a device.
/// </summary>
public sealed class WeaponContributor : IAvatarDataContributor
{
    public const int FMutationMonsterInfos = 25, FModifiedRecords = 39;
    public const int WInlayCards = 3, WSkinId = 4, WPlateNumber = 5;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var ws = a.Online.Weapons;
        var cfg = parts.Context.Config;
        parts.Top.Write(FMutationMonsterInfos, w => CommonCodec.WriteMessageMap(w, FMutationMonsterInfos,
            ws.Monsters.Where(kv => kv.Value.SkinId != 0 || kv.Value.Proficiency != 0 || kv.Value.RetrofitPoints.Count > 0), m =>
            {
                var v = new ProtoWriter();
                v.OptVarint(1, m.Proficiency);
                CommonCodec.WriteU32Map(v, 2, m.RetrofitPoints, skipZero: false);
                v.OptVarint(3, m.SkinId);
                return v.ToArray();
            }));
        parts.Top.Write(FModifiedRecords, w => CommonCodec.WriteMessageMap(w, FModifiedRecords, ws.ModifiedRecords, WeaponHandlers.Record));

        var owned = a.SystemWeapons.ToHashSet();
        foreach (var weapon in a.WeaponInlayCards.Where(c => c.IsSystem && owned.Contains(c.WeaponId)).Select(c => c.WeaponId).Distinct())
        {
            var slots = a.WeaponInlayCards.Where(c => c.IsSystem && c.WeaponId == weapon && c.Index >= 0).ToList();
            if (slots.Count == 0) continue;
            uint grade = Math.Max(WeaponTables.Info(cfg, weapon).grade, a.SystemWeaponGrades.GetValueOrDefault(weapon));
            int len = Math.Max(slots.Max(c => c.Index) + 1, WeaponTables.InlaySlots(grade));
            var list = new uint[len];
            foreach (var c in slots) list[c.Index] = c.CardId;
            // A positional list: zeros are written too (the client indexes inlayCards[slot]).
            parts.Weapon(weapon).Write(WInlayCards, w => w.LenField(WInlayCards, Packed(list)));
        }

        var skinOf = new Dictionary<uint, uint>();
        foreach (var skin in a.EquippedWeaponSkins)                                  // most recent last: it wins
            if (cfg.WeaponSkins.TryGetValue(skin, out var row) && row.WeaponId != 0) skinOf[row.WeaponId] = skin;
        foreach (var (weapon, skin) in skinOf.Where(kv => owned.Contains(kv.Key)))
            parts.Weapon(weapon).OptVarint(WSkinId, skin);
        foreach (var (weapon, number) in ws.EquippedPlate.Where(kv => owned.Contains(kv.Key)))
            parts.Weapon(weapon).OptVarint(WPlateNumber, number);
    }

    private static byte[] Packed(IEnumerable<uint> xs)
    {
        var w = new ProtoWriter();
        foreach (var x in xs) w.Varint(x);
        return w.ToArray();
    }
}
