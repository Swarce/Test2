using System.Text;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Notify;

/// <summary>
/// Builds alias 79 <c>onServerNotifyList(BLOB ServerNotifyList)</c> pushes (avatar_table.txt:184 <c>79 184
/// onServerNotifyList BLOB</c>). Generalizes <see cref="ServerNotifyCodec"/> (whose RemoveConfig stays as is). Message
/// shapes from the client's descriptors: <c>ServerNotifyList{1 repeated ServerNotify}</c>; ServerNotify is a oneof:
/// 1 mail MailNotify, 2 friend FriendNotify, 4 config ConfigNotify, 5 guild GuildNotify, 6 props PropsNotify{1 propsType},
/// 7 tasks TaskNotify, 9 common CommonNotify{1 name, 2 Any}; ConfigNotify is a oneof: 1 removeConfig, 12 serverSwitches,
/// 23 rechargeEventConfig. One builder may hold several notifies; <see cref="Pushes"/> splits them into several alias 79
/// pushes so that no frame exceeds <see cref="MaxListBytes"/>.
/// </summary>
public sealed class ServerNotifyBuilder
{
    /// <summary>Largest ServerNotifyList per push: well under the 65534-byte KBE frame payload limit (KbeListener.MaxPayload).</summary>
    public const int MaxListBytes = 60_000;

    // ServerNotify oneof cases.
    public const int CaseMail = 1, CaseFriend = 2, CaseConfig = 4, CaseGuild = 5, CaseProps = 6, CaseTasks = 7, CaseCommon = 9;
    // ConfigNotify oneof cases.
    public const int ConfigRemove = 1, ConfigServerSwitches = 12, ConfigRechargeEvent = 23;

    private readonly List<byte[]> _notifies = [];

    public int Count => _notifies.Count;

    /// <summary>Add one ServerNotify whose oneof case <paramref name="oneofCase"/> carries <paramref name="message"/>.</summary>
    public ServerNotifyBuilder Add(int oneofCase, byte[] message)
    {
        var n = new ProtoWriter();
        n.LenField(oneofCase, message);
        _notifies.Add(n.ToArray());
        return this;
    }

    /// <summary>ServerNotify{4 config: ConfigNotify{<paramref name="configCase"/>: <paramref name="message"/>}}.</summary>
    public ServerNotifyBuilder Config(int configCase, byte[] message)
    {
        var c = new ProtoWriter();
        c.LenField(configCase, message);
        return Add(CaseConfig, c.ToArray());
    }

    /// <summary>Append every notify of <paramref name="other"/>, in order (one login source's isolated batch).</summary>
    public ServerNotifyBuilder AddFrom(ServerNotifyBuilder other)
    {
        _notifies.AddRange(other._notifies);
        return this;
    }

    /// <summary>ConfigNotify.removeConfig{1 configKey}: the client sets that config to its empty defaults.</summary>
    public ServerNotifyBuilder RemoveConfig(string configKey)
    {
        var r = new ProtoWriter();
        r.LenField(1, Encoding.UTF8.GetBytes(configKey));
        return Config(ConfigRemove, r.ToArray());
    }

    /// <summary>ConfigNotify.serverSwitches (replaces the client's whole ServerSwitches object).</summary>
    public ServerNotifyBuilder ServerSwitches(byte[] serverSwitches) => Config(ConfigServerSwitches, serverSwitches);

    /// <summary>ConfigNotify.rechargeEventConfig.</summary>
    public ServerNotifyBuilder RechargeEventConfig(byte[] config) => Config(ConfigRechargeEvent, config);

    /// <summary>ServerNotify{9 common: CommonNotify{1 name, 2 Any{1 typeUrl, 2 value}}} (ServerNotifier::OnCommonNotified).</summary>
    public ServerNotifyBuilder Common(string name, string typeUrl, byte[] value)
    {
        var any = new ProtoWriter();
        any.LenField(1, Encoding.UTF8.GetBytes(typeUrl));
        any.LenField(2, value);
        var c = new ProtoWriter();
        c.LenField(1, Encoding.UTF8.GetBytes(name));
        c.LenField(2, any.ToArray());
        return Add(CaseCommon, c.ToArray());
    }

    /// <summary>ServerNotify{6 props: PropsNotify{1 propsType}} (BattlePassService::OnPropsChangeNotified: 37 energy
    /// points, 41 battle-pass exp make it re-read its season state).</summary>
    public ServerNotifyBuilder Props(uint propsType)
    {
        var p = new ProtoWriter();
        p.VarintField(1, propsType);
        return Add(CaseProps, p.ToArray());
    }

    public ServerNotifyBuilder Tasks(byte[] taskNotify) => Add(CaseTasks, taskNotify);
    public ServerNotifyBuilder Guild(byte[] guildNotify) => Add(CaseGuild, guildNotify);
    public ServerNotifyBuilder Friend(byte[] friendNotify) => Add(CaseFriend, friendNotify);
    public ServerNotifyBuilder Mail(byte[] mailNotify) => Add(CaseMail, mailNotify);

    /// <summary>The ServerNotifyList messages, each at most <paramref name="maxBytes"/> unless one notify alone is larger
    /// (it then goes alone; the listener refuses a frame over the KBE limit with a log line).</summary>
    public List<byte[]> Lists(int maxBytes = MaxListBytes)
    {
        var lists = new List<byte[]>();
        var cur = new ProtoWriter();
        foreach (var n in _notifies)
        {
            int add = 1 + VarintSize((ulong)n.Length) + n.Length;
            if (cur.Length > 0 && cur.Length + add > maxBytes) { lists.Add(cur.ToArray()); cur = new ProtoWriter(); }
            cur.LenField(1, n);
        }
        if (cur.Length > 0) lists.Add(cur.ToArray());
        return lists;
    }

    /// <summary>The alias 79 pushes (one BLOB argument each), in order.</summary>
    public List<KbePush> Pushes(int maxBytes = MaxListBytes)
        => Lists(maxBytes).Select(l => new KbePush(AvatarDef.Method_onServerNotifyList, Blob(l))).ToList();

    private static byte[] Blob(byte[] b)
    {
        var w = new KbeWriter();
        w.Blob(b);
        return w.ToArray();
    }

    private static int VarintSize(ulong v)
    {
        int n = 1;
        while (v >= 0x80) { v >>= 7; n++; }
        return n;
    }
}
