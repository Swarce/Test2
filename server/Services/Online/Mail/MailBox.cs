using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Mail;

/// <summary>
/// The system mailbox store (online-full.md §3.8): adding mails (bounded to <see cref="MaxMails"/>, the oldest read mails dropped
/// first, then the oldest), the MailNotify push for a mail added in-session, and the welcome-mail seed. Expected; to be
/// confirmed on a device.
/// </summary>
public static class MailBox
{
    public const int MaxMails = 200;
    /// <summary>Mails expire (display only) a year after their creation (INFERRED: the list shows the create date).</summary>
    public const ulong ExpirySeconds = 365 * Periods.Day;
    /// <summary>MailNotify.MailType.OFFICIAL.</summary>
    public const int Official = 1;

    public static MailEntry Add(MailState m, string title, string body, IEnumerable<Reward>? attachments, ulong now)
    {
        var e = new MailEntry
        {
            Id = m.NextId++, Title = title, Body = body, Time = now, Expiry = now + ExpirySeconds,
            Attachments = attachments?.Select(r => r.Copy()).ToList() ?? [],
        };
        m.Mails.Add(e);
        while (m.Mails.Count > MaxMails)
        {
            var drop = m.Mails.FirstOrDefault(x => x.Read) ?? m.Mails[0];
            m.Mails.Remove(drop);
        }
        return e;
    }

    /// <summary>alias 79 ServerNotify.mail = MailNotify{1 type OFFICIAL, 2 alterCount}: the red dot without a poll.</summary>
    public static List<KbePush> NotifyPushes(int alterCount)
    {
        var w = new ProtoWriter();
        w.VarintField(1, Official);
        w.OptInt32(2, alterCount);
        return new ServerNotifyBuilder().Mail(w.ToArray()).Pushes();
    }

    public static int Unread(MailState m) => m.Mails.Count(x => !x.Read);

    // ---- welcome mail ----------------------------------------------------------------------------------------------------

    public const string WelcomeKey = "welcome-1";
    public const string WelcomeTitle = "Welcome back";
    public const string WelcomeBody = "Your offline server is ready. Here is a small gift to start with. Have fun!";

    /// <summary>A rename card, 3 double-reward cards, 1000 weapon grade stones and 100 grade cores (item 4): items the
    /// reward engine persists and the client applies (coins / gems are pinned, so they would be a pointless gift).</summary>
    public static List<Reward> WelcomeAttachments() =>
    [
        new(RewardEngine.NickNameCard, 1),
        new(RewardEngine.DoubleRewardCard, 3),
        new(RewardEngine.WeaponGradeStone, 1000),
        new(RewardEngine.WeaponGradeCore, 100, 4),
    ];
}

/// <summary>The welcome mail, seeded once (key <see cref="MailBox.WelcomeKey"/>) at the first migration call.</summary>
public sealed class WelcomeMailSeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var m = a.Online.Mail;
        if (m.SeededKeys.Contains(MailBox.WelcomeKey)) return false;
        m.SeededKeys.Add(MailBox.WelcomeKey);
        MailBox.Add(m, MailBox.WelcomeTitle, MailBox.WelcomeBody, MailBox.WelcomeAttachments(), Periods.Unix(now));
        return true;
    }
}
