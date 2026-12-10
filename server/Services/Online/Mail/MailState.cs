namespace Cnr.Services.Online.Mail;

/// <summary>The system mailbox (online-full.md §3.8): bounded to 200 mails, oldest read ones dropped first.</summary>
public sealed class MailState
{
    public ulong NextId { get; set; } = 1;
    public List<MailEntry> Mails { get; set; } = [];
    /// <summary>Seed keys of mails already delivered (e.g. "welcome-1"), so a seed is never sent twice.</summary>
    public List<string> SeededKeys { get; set; } = [];
}

public sealed class MailEntry
{
    public ulong Id { get; set; }
    public string Title { get; set; } = "";
    public string Header { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>Creation time (unix seconds).</summary>
    public ulong Time { get; set; }
    /// <summary>Expiry time (unix seconds; display only).</summary>
    public ulong Expiry { get; set; }
    /// <summary>MessageDetail.hasRead. For a mail with attachments, read = collected (the claim flag).</summary>
    public bool Read { get; set; }
    public bool Claimed { get; set; }
    /// <summary>Attachments (empty = none).</summary>
    public List<Rewards.Reward> Attachments { get; set; } = [];
}
