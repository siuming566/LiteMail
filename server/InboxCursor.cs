// Used under the account sync gate. Baseline the first complete scan and UID resets.
sealed class InboxCursor
{
    uint epoch, highest;
    readonly Dictionary<uint, (string Sender, string Subject)> pending = [];

    public void Observe(Mail mail)
    {
        if (mail.Folder != "Inbox" || mail.Validity != epoch || mail.Uid <= highest) return;
        if (mail.Unread) pending[mail.Uid] = (mail.Name, mail.Subject);
        else pending.Remove(mail.Uid);
    }

    public (int Count, string Sender, string Subject) Complete(uint validity, uint[] present)
    {
        var count = 0;
        uint latest = 0;
        (string Sender, string Subject) preview = ("", "");
        if (epoch != validity)
        {
            pending.Clear();
            epoch = validity;
            highest = 0;
        }
        foreach (var uid in present)
        {
            if (pending.Remove(uid, out var item))
            {
                count++;
                if (uid > latest) { latest = uid; preview = item; }
            }
            highest = Math.Max(highest, uid);
        }
        pending.Clear();
        return (count, preview.Sender, preview.Subject);
    }
}
