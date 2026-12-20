using Microsoft.Data.Sqlite;

namespace MultiMail.Core;

public enum Folder { Inbox, Archive, Trash }
public readonly record struct MessageKey(int Account, string RemoteId);
public sealed record Header(MessageKey Key, long Received, string Sender, string Subject, bool Unread);
public sealed record Filter(Folder Folder, int? Account = null, string Text = "", bool UnreadOnly = false);

// Single owner. This is a bounded-window projection, not the provider's sync journal.
public sealed class Inbox : IDisposable
{
    private readonly SqliteConnection db;

    public Inbox(string file)
    {
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var init = db.CreateCommand();
        init.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA cache_size=-2048;
            PRAGMA busy_timeout=1000;
            CREATE TABLE IF NOT EXISTS headers(
              account INTEGER NOT NULL, remote_id TEXT NOT NULL, received INTEGER NOT NULL,
              sender TEXT NOT NULL, subject TEXT NOT NULL, unread INTEGER NOT NULL, folder INTEGER NOT NULL,
              PRIMARY KEY(account,remote_id)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS timeline ON headers(folder,received DESC,account DESC,remote_id DESC);
            CREATE INDEX IF NOT EXISTS per_account ON headers(folder,account,received DESC,remote_id DESC);
            """;
        init.ExecuteNonQuery();
    }

    public void Insert(IEnumerable<Header> batch)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO headers VALUES ($a,$id,$date,$from,$subject,$unread,0) ON CONFLICT(account,remote_id) DO NOTHING";
        var a = cmd.Parameters.Add("$a", SqliteType.Integer);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var date = cmd.Parameters.Add("$date", SqliteType.Integer);
        var from = cmd.Parameters.Add("$from", SqliteType.Text);
        var subject = cmd.Parameters.Add("$subject", SqliteType.Text);
        var unread = cmd.Parameters.Add("$unread", SqliteType.Integer);
        cmd.Prepare();
        foreach (var h in batch)
        {
            a.Value = h.Key.Account;
            id.Value = h.Key.RemoteId;
            date.Value = h.Received;
            from.Value = h.Sender;
            subject.Value = h.Subject;
            unread.Value = h.Unread;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<Header> Page(Filter filter, Header? after = null, int size = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 100);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT account,remote_id,received,sender,subject,unread FROM headers WHERE folder=$f";
        cmd.Parameters.AddWithValue("$f", (int)filter.Folder);
        if (filter.Account is int account)
        {
            cmd.CommandText += " AND account=$a";
            cmd.Parameters.AddWithValue("$a", account);
        }
        if (filter.UnreadOnly) cmd.CommandText += " AND unread=1";
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            cmd.CommandText += " AND (instr(lower(subject),lower($q))>0 OR instr(lower(sender),lower($q))>0)";
            cmd.Parameters.AddWithValue("$q", filter.Text.Trim());
        }
        if (after != null)
        {
            cmd.CommandText += " AND (received,account,remote_id)<($d,$c,$id)";
            cmd.Parameters.AddWithValue("$d", after.Received);
            cmd.Parameters.AddWithValue("$c", after.Key.Account);
            cmd.Parameters.AddWithValue("$id", after.Key.RemoteId);
        }
        cmd.CommandText += " ORDER BY received DESC,account DESC,remote_id DESC LIMIT $size";
        cmd.Parameters.AddWithValue("$size", size);
        using var rows = cmd.ExecuteReader();
        var results = new List<Header>(size);
        while (rows.Read())
            results.Add(new Header(new(rows.GetInt32(0), rows.GetString(1)), rows.GetInt64(2),
                rows.GetString(3), rows.GetString(4), rows.GetBoolean(5)));
        return results;
    }

    public void Update(MessageKey key, Folder folder, bool unread)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE headers SET folder=$f, unread=$u WHERE account=$a AND remote_id=$id";
        cmd.Parameters.AddWithValue("$a", key.Account);
        cmd.Parameters.AddWithValue("$id", key.RemoteId);
        cmd.Parameters.AddWithValue("$f", (int)folder);
        cmd.Parameters.AddWithValue("$u", unread);
        if (cmd.ExecuteNonQuery() != 1) throw new KeyNotFoundException();
    }

    public void Dispose() => db.Dispose();
}
