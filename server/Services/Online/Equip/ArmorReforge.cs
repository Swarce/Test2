using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Equip;

/// <summary>
/// System-armor attributes and the reforge window (Warehouse > Armor > Reforge). The client keeps a system armor's
/// attributes in <c>AvatarData.systemArmors[id]</c> = <c>SystemArmorExtraData{1 properties, 2 tempProperties,
/// 3 maxItemNum}</c> (ArmorPropertyItem{1 itemType PropertyType, 2 weaponType WeaponType, 3 value int32}); for an armor
/// whose system_armor row has canRinse (field 12) <c>ArmorItemInfo::get_Properties</c> (0x4479788) reads them from there,
/// otherwise from the row's fixedAttr (field 13). The server used to send an empty SystemArmorExtraData, so the reforge
/// window had no attributes: <c>ArmorReforgeWindow::InitLockState</c> (0x4522100) only sets <c>canLockCount</c> for 1..3
/// non-special attributes (1 -&gt; 0 and the lock buttons hidden, 2 -&gt; 1, 3 -&gt; 2), and with none it left the buttons
/// as the prefab has them and canLockCount 0; a lock tap then took <c>lockItems.Count (0) &gt;= canLockCount (0)</c> and
/// read <c>lockItems[0]</c> on the empty list (<c>OnLockBtnClick</c> 0x452386C, ArgumentOutOfRangeException).
/// <list type="bullet">
/// <item>Every system armor now has <see cref="NormalCount"/> attributes (INFERRED: the window has three attribute rows
/// and three lock buttons). Until the player changes them they are a pure function of (avatar id, armor id)
/// (<see cref="Initial"/>), so login, the buy replies and reward grants agree without storing anything; reforge, save,
/// card inlay and exchange store the result in <see cref="EquipState.SystemArmorAttributes"/>.</item>
/// <item>The pool is the client's own: <c>ArmorAttributeToolClass.attributeDic</c>, the (PropertyType, WeaponType) -&gt;
/// (min, max) table its static constructor builds (0x37BC388, 61 rows, <see cref="Pool"/>). The window scales every bar
/// and grade colour with <c>GetAttributeMax</c> over that table, so values outside it would draw wrong.</item>
/// <item>Attributes of type Special_1 / Special_2 (10 / 11) are the inlaid armor card (reqArmorInlay writes
/// Special_1 = card id, weaponType 0, Avatar::onArmorInlayResult 0x3D68560); the window shows them apart and they are
/// never redrawn or exchanged.</item>
/// </list>
/// Draws are uniform (INFERRED: the odds panel is static prefab text). Currencies are pinned offline: nothing is
/// deducted. Expected; to be confirmed on a device.
/// </summary>
public static class ArmorReforge
{
    /// <summary>One pool row: PropertyType, WeaponType and the inclusive value range.</summary>
    public readonly record struct PoolRow(uint Type, uint Weapon, int Min, int Max);

    /// <summary>ArmorAttributeToolClass .cctor (0x37BC388), in the client's insertion order. Every row's min is 1.</summary>
    public static readonly PoolRow[] Pool =
    [
        new(0, 0, 1, 10),
        new(1, 2, 1, 4), new(1, 7, 1, 6), new(1, 5, 1, 6), new(1, 6, 1, 6), new(1, 3, 1, 4), new(1, 4, 1, 4), new(1, 0, 1, 3),
        new(2, 2, 1, 6), new(2, 7, 1, 6), new(2, 5, 1, 5), new(2, 6, 1, 4), new(2, 4, 1, 4), new(2, 0, 1, 3),
        new(3, 2, 1, 3), new(3, 7, 1, 6), new(3, 5, 1, 6), new(3, 6, 1, 6), new(3, 3, 1, 2), new(3, 4, 1, 3), new(3, 0, 1, 3),
        new(4, 2, 1, 2), new(4, 7, 1, 1), new(4, 5, 1, 2), new(4, 6, 1, 2), new(4, 3, 1, 2), new(4, 4, 1, 1), new(4, 0, 1, 2),
        new(4, 1, 1, 1),
        new(5, 2, 1, 5), new(5, 7, 1, 9), new(5, 5, 1, 9), new(5, 6, 1, 10), new(5, 3, 1, 3), new(5, 4, 1, 3), new(5, 0, 1, 3),
        new(6, 2, 1, 4), new(6, 7, 1, 4), new(6, 5, 1, 4), new(6, 6, 1, 4), new(6, 3, 1, 10), new(6, 4, 1, 16), new(6, 0, 1, 4),
        new(7, 2, 1, 5), new(7, 7, 1, 5), new(7, 5, 1, 5), new(7, 6, 1, 5), new(7, 3, 1, 5), new(7, 4, 1, 5), new(7, 1, 1, 5),
        new(7, 0, 1, 5),
        new(8, 2, 1, 5), new(8, 7, 1, 5), new(8, 5, 1, 5), new(8, 6, 1, 5), new(8, 3, 1, 5), new(8, 4, 1, 5), new(8, 0, 1, 3),
        new(9, 8, 1, 1), new(9, 9, 1, 1), new(9, 18, 1, 1),
    ];

    /// <summary>Non-special attributes per system armor (INFERRED: three attribute rows / lock buttons in the window).</summary>
    public const int NormalCount = 3;

    /// <summary>PropertyType Special_1 (the inlaid armor card); Special_2 is 11.</summary>
    public const uint SpecialCard = 10;

    /// <summary>Bound on stored armors (an account owns at most a few hundred; larger saves keep the initial draw).</summary>
    public const int MaxStoredArmors = 4096;

    public static bool IsSpecial(uint type) => (type & ~1u) == SpecialCard;

    // ---- the attributes of one armor -------------------------------------------------------------------------------

    /// <summary>The attributes an armor has until the player changes them: <see cref="NormalCount"/> distinct pool rows,
    /// values uniform in each row's range, from a stream seeded by (avatar id, armor id) only.</summary>
    public static List<ArmorAttribute> Initial(ulong avatarId, uint armorId)
    {
        ulong state = AccountRng.Mix(avatarId * 0x9E3779B97F4A7C15UL ^ ((ulong)armorId << 1 | 1));
        uint Next(uint n)
        {
            state = AccountRng.Mix(state);
            return n == 0 ? 0 : (uint)(state % n);   // n <= 61: the modulo bias is far below a draw's granularity
        }
        var list = new List<ArmorAttribute>(NormalCount);
        while (list.Count < NormalCount)
        {
            var row = Pool[Next((uint)Pool.Length)];
            if (list.Exists(x => x.Type == row.Type && x.Weapon == row.Weapon)) continue;
            list.Add(new ArmorAttribute { Type = row.Type, Weapon = row.Weapon, Value = row.Min + (int)Next((uint)(row.Max - row.Min + 1)) });
        }
        return list;
    }

    /// <summary>The stored attributes of <paramref name="armorId"/>, or the initial ones.</summary>
    public static List<ArmorAttribute> Current(LocalAccount a, uint armorId)
        => a.Online.Equip.SystemArmorAttributes.TryGetValue(armorId, out var s) && s.Properties.Count > 0
            ? s.Properties.Select(x => x.Copy()).ToList()
            : Initial(a.AvatarId, armorId);

    /// <summary>The stored entry of <paramref name="armorId"/>, created from the initial attributes when absent; null when
    /// the store bound is reached.</summary>
    private static ArmorAttributes? Entry(LocalAccount a, uint armorId)
    {
        var map = a.Online.Equip.SystemArmorAttributes;
        if (map.TryGetValue(armorId, out var e))
        {
            if (e.Properties.Count == 0) e.Properties = Initial(a.AvatarId, armorId);
            return e;
        }
        if (map.Count >= MaxStoredArmors) return null;
        return map[armorId] = new ArmorAttributes { Properties = Initial(a.AvatarId, armorId) };
    }

    // ---- reforge / save / inlay / exchange (call inside the store lock) ----------------------------------------------

    /// <summary>ReforgeArmorRequest: redraw every non-special attribute whose index (among the non-special ones, the lock
    /// button index of the window) is not in <paramref name="locked"/>; specials and locked ones are kept in place. A
    /// redrawn attribute takes a pool row no other attribute of the armor has. The result is the armor's pending
    /// tempProperties (the window shows them; save or discard follows). Null when the store bound is reached.</summary>
    public static ArmorAttributes? Reforge(LocalAccount a, uint armorId, IReadOnlyCollection<uint> locked)
    {
        var e = Entry(a, armorId);
        if (e == null) return null;
        var temp = e.Properties.Select(x => x.Copy()).ToList();
        var redraw = new List<int>();
        int normal = 0;
        for (int i = 0; i < temp.Count; i++)
        {
            if (IsSpecial(temp[i].Type)) continue;
            if (!locked.Contains((uint)normal)) redraw.Add(i);
            normal++;
        }
        foreach (int i in redraw)
        {
            var free = Pool.Where(r => !temp.Where((x, j) => j != i).Any(x => x.Type == r.Type && x.Weapon == r.Weapon)).ToList();
            if (free.Count == 0) continue;
            var row = free[(int)AccountRng.Below(a.Online, (uint)free.Count)];
            temp[i] = new ArmorAttribute { Type = row.Type, Weapon = row.Weapon, Value = (int)AccountRng.Range(a.Online, (uint)row.Min, (uint)row.Max) };
        }
        e.Temp = temp;
        return e;
    }

    /// <summary>reqReplaceArmorReforge (utype 41, the window's Save = 1 / leave-without-saving = 0): save makes the pending
    /// attributes the armor's own; both clear them. Null when the store bound is reached.</summary>
    public static ArmorAttributes? Replace(LocalAccount a, uint armorId, bool save)
    {
        var e = Entry(a, armorId);
        if (e == null) return null;
        if (save && e.Temp.Count > 0) e.Properties = e.Temp;
        e.Temp = [];
        return e;
    }

    /// <summary>reqArmorInlay (utype 43) on 200: the client sets the value of every Special_1 attribute to the card id,
    /// or appends {Special_1, weaponType 0, card} when there is none (0x3D687FC / 0x3D68A5C). Mirrored here.</summary>
    public static ArmorAttributes? Inlay(LocalAccount a, uint armorId, uint cardId)
    {
        var e = Entry(a, armorId);
        if (e == null) return null;
        bool found = false;
        foreach (var x in e.Properties.Where(x => x.Type == SpecialCard)) { x.Value = unchecked((int)cardId); found = true; }
        if (!found) e.Properties.Add(new ArmorAttribute { Type = SpecialCard, Weapon = 0, Value = unchecked((int)cardId) });
        return e;
    }

    /// <summary>reqExchangeArmorProperties (utype 42) on 200, both armors system: Avatar::onExchangeArmorPropertiesResult
    /// (0x3D67DEC) splits each armor's attributes into normal and special (splitArmorProperties 0x3D67990, type 10/11)
    /// and gives A = B's normal + A's special, B = A's normal + B's special, pending attributes cleared. Mirrored here.
    /// False when the store bound is reached.</summary>
    public static bool Exchange(LocalAccount a, uint armorA, uint armorB)
    {
        if (armorA == armorB) return true;
        var ea = Entry(a, armorA);
        var eb = Entry(a, armorB);
        if (ea == null || eb == null) return false;
        List<ArmorAttribute> pa = ea.Properties, pb = eb.Properties;
        ea.Properties = [.. pb.Where(x => !IsSpecial(x.Type)), .. pa.Where(x => IsSpecial(x.Type))];
        eb.Properties = [.. pa.Where(x => !IsSpecial(x.Type)), .. pb.Where(x => IsSpecial(x.Type))];
        ea.Temp = [];
        eb.Temp = [];
        return true;
    }

    // ---- wire ----------------------------------------------------------------------------------------------------

    /// <summary>ArmorPropertyItem{1 itemType, 2 weaponType, 3 value} (proto3: zero fields omitted; a negative value is the
    /// 10-byte sign-extended int32 varint).</summary>
    public static byte[] Item(ArmorAttribute x)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, x.Type);
        w.OptVarint(2, x.Weapon);
        w.OptInt32(3, x.Value);
        return w.ToArray();
    }

    /// <summary>SystemArmorExtraData{1 properties, 2 tempProperties, 3 maxItemNum}. maxItemNum is left out: no client
    /// code reads it (no caller of its getter), and every armor of the login frame would pay two bytes for it.</summary>
    public static byte[] ExtraData(IEnumerable<ArmorAttribute> properties, IEnumerable<ArmorAttribute>? temp = null)
    {
        var w = new ProtoWriter();
        foreach (var x in properties) w.LenField(1, Item(x));
        foreach (var x in temp ?? []) w.LenField(2, Item(x));
        return w.ToArray();
    }

    /// <summary>The SystemArmorExtraData of <paramref name="armorId"/> as the login and the buy replies send it: the
    /// current attributes and any pending ones.</summary>
    public static byte[] ExtraDataFor(LocalAccount a, uint armorId)
    {
        var temp = a.Online.Equip.SystemArmorAttributes.TryGetValue(armorId, out var s) ? s.Temp : null;
        return ExtraData(Current(a, armorId), temp);
    }

    public static byte[] ExtraData(ArmorAttributes e, bool withTemp) => ExtraData(e.Properties, withTemp ? e.Temp : null);

    public static string Describe(IEnumerable<ArmorAttribute> xs) => "[" + string.Join(" ", xs.Select(x => $"{x.Type}/{x.Weapon}={x.Value}")) + "]";
}

/// <summary>One stored armor attribute (ArmorPropertyItem).</summary>
public sealed class ArmorAttribute
{
    public uint Type { get; set; }
    public uint Weapon { get; set; }
    public int Value { get; set; }

    public ArmorAttribute Copy() => (ArmorAttribute)MemberwiseClone();
}

/// <summary>A system armor's attributes once the player changed them, and the pending reforge result.</summary>
public sealed class ArmorAttributes
{
    public List<ArmorAttribute> Properties { get; set; } = [];
    public List<ArmorAttribute> Temp { get; set; } = [];
}
