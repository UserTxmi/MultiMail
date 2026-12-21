using System.Text;
using Microsoft.Data.Sqlite;

namespace MultiMail.Core.Cache;

public readonly record struct CacheKey(Guid AccountId, string Folder, uint Validity, uint Uid, string? RemoteId = null);
public sealed record CachedHeader(CacheKey Key, DateTimeOffset Date, string Sender, string Subject, bool Unread);

// One owner: serialize calls to this instance. This cache is a projection, not a synchronization cursor.
public sealed class MailCache : IDisposable
{
    private const int ApplicationId = 0x424D4301;
    private const int HeaderCharge = 96;
    private const int BodyCharge = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly SqliteConnection db;
    private readonly long maxBytes;

    public MailCache(string path, long maxBytes = 134217728)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        this.maxBytes = maxBytes;
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), ForeignKeys = true, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            db.CreateFunction<string,string,bool>("mail_contains", static (s, q) => s.Contains(q,StringComparison.OrdinalIgnoreCase), isDeterministic: true);
            using var config = Cmd("PRAGMA locking_mode=EXCLUSIVE; PRAGMA trusted_schema=OFF; PRAGMA secure_delete=ON;");
            config.ExecuteNonQuery();
            var app = Number("PRAGMA application_id");
            var fresh = app == 0 && Number("SELECT count(*) FROM sqlite_schema") == 0;
            if (!fresh && (app != ApplicationId || Number("PRAGMA user_version") != 1))
                throw new InvalidDataException("Not a supported mail cache.");
            using var journal = Cmd("PRAGMA journal_mode=DELETE");
            if (!string.Equals(journal.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Cannot establish rollback journal mode.");
            using var configureSize = Cmd("PRAGMA journal_size_limit=0; PRAGMA auto_vacuum=FULL;");
            configureSize.ExecuteNonQuery();
            using var tx = db.BeginTransaction();
            if (fresh) CreateSchema(tx);
            Trim(tx);
            tx.Commit();
        }
        catch { db.Dispose(); throw; }
    }

    private void CreateSchema(SqliteTransaction tx)
    {
        using var ddl = Cmd($"""
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version=1;
            CREATE TABLE usage(singleton INTEGER PRIMARY KEY CHECK(singleton=1), bytes INTEGER NOT NULL CHECK(bytes>=0));
            INSERT INTO usage VALUES(1,0);
            CREATE TABLE headers(
                id INTEGER PRIMARY KEY, account TEXT NOT NULL, folder TEXT NOT NULL COLLATE BINARY,
                validity INTEGER NOT NULL, uid INTEGER NOT NULL, utc INTEGER NOT NULL, zone INTEGER NOT NULL,
                sender TEXT NOT NULL, subject TEXT NOT NULL, unread INTEGER NOT NULL, charge INTEGER NOT NULL,
                UNIQUE(account,folder,validity,uid));
            CREATE INDEX timeline ON headers(folder,utc DESC,account,validity DESC,uid DESC);
            CREATE INDEX oldest ON headers(utc,id);
            CREATE TABLE bodies(
                header INTEGER PRIMARY KEY REFERENCES headers(id) ON DELETE CASCADE,
                text TEXT NOT NULL, touched INTEGER NOT NULL, charge INTEGER NOT NULL);
            CREATE INDEX lru ON bodies(touched,header);
            """, tx);
        ddl.ExecuteNonQuery();
        foreach (var table in new[] { "headers", "bodies" })
        {
            // Only these internal table names are interpolated; mail data always uses parameters.
            using var triggers = Cmd($"""
                CREATE TRIGGER {table}_insert AFTER INSERT ON {table} BEGIN
                    UPDATE usage SET bytes=bytes+NEW.charge WHERE singleton=1; END;
                CREATE TRIGGER {table}_size AFTER UPDATE OF charge ON {table} BEGIN
                    UPDATE usage SET bytes=bytes-OLD.charge+NEW.charge WHERE singleton=1; END;
                CREATE TRIGGER {table}_delete AFTER DELETE ON {table} BEGIN
                    UPDATE usage SET bytes=bytes-OLD.charge WHERE singleton=1; END;
                """, tx);
            triggers.ExecuteNonQuery();
        }
    }

    // The page's UIDVALIDITY is authoritative, including when there are no rows.
    public void StorePage(Guid accountId, string folder, uint validity, IReadOnlyList<CachedHeader> headers)
        => StorePage(accountId, folder, validity, headers, false, false, false);

    // Only reconcile a complete sequence window from a single read-only selection.
    // Unseen UIDs outside the window may still exist on the server.
    public void StoreWindow(Guid accountId, string folder, uint validity, IReadOnlyList<CachedHeader> headers,
        bool newest, bool oldest)
    {
        if (headers.Count > 50 || headers.Any(h => h.Key.RemoteId != null) || (headers.Count == 0 && !(newest && oldest))) throw new ArgumentException();
        StorePage(accountId, folder, validity, headers, true, newest, oldest);
    }

    private void StorePage(Guid accountId, string folder, uint validity, IReadOnlyList<CachedHeader> headers,
        bool reconcile, bool newest, bool oldest)
    {
        var box = Mailbox(folder);
        ArgumentOutOfRangeException.ThrowIfZero(validity);
        ArgumentNullException.ThrowIfNull(headers);
        var account = accountId.ToString("D");
        using var tx = db.BeginTransaction();
        using var expire = Cmd("DELETE FROM headers WHERE account=$a AND folder=$f AND validity<>$v", tx,
            ("$a",account), ("$f",box), ("$v",(long)validity));
        expire.ExecuteNonQuery();
        if (reconcile)
        {
            var lower = oldest ? 1 : headers.Min(h => h.Key.Uid);
            var upper = newest ? uint.MaxValue : headers.Max(h => h.Key.Uid);
            var keep = headers.Count == 0 ? "" : " AND uid NOT IN (" + string.Join(',', headers.Select((_, i) => "$u" + i)) + ")";
            using var prune = Cmd("DELETE FROM headers WHERE account=$a AND folder=$f AND uid BETWEEN $lo AND $hi" + keep,
                tx, ("$a",account), ("$f",box), ("$lo",(long)lower), ("$hi",(long)upper));
            for (int i = 0; i < headers.Count; i++) prune.Parameters.AddWithValue("$u" + i, (long)headers[i].Key.Uid);
            prune.ExecuteNonQuery();
        }
        using var upsert = Cmd("""
            INSERT INTO headers(account,folder,validity,uid,utc,zone,sender,subject,unread,charge)
            VALUES($a,$f,$v,$u,$d,$z,$s,$t,$n,$c)
            ON CONFLICT(account,folder,validity,uid) DO UPDATE SET utc=excluded.utc,zone=excluded.zone,
                sender=excluded.sender,subject=excluded.subject,unread=excluded.unread,charge=excluded.charge
            WHERE (utc,zone,sender,subject,unread,charge) IS NOT
                (excluded.utc,excluded.zone,excluded.sender,excluded.subject,excluded.unread,excluded.charge)
            """, tx, ("$a",account), ("$f",box), ("$v",(long)validity));
        var uid = upsert.Parameters.AddWithValue("$u", 0L);
        var date = upsert.Parameters.Add("$d", SqliteType.Integer);
        var offset = upsert.Parameters.Add("$z", SqliteType.Integer);
        var sender = upsert.Parameters.Add("$s", SqliteType.Text);
        var subject = upsert.Parameters.Add("$t", SqliteType.Text);
        var unread = upsert.Parameters.Add("$n", SqliteType.Integer);
        var size = upsert.Parameters.Add("$c", SqliteType.Integer);
        var fixedSize = HeaderCharge + (long)Utf8.GetByteCount(box);
        foreach (var h in headers)
        {
            ArgumentNullException.ThrowIfNull(h);
            if (h.Key.AccountId != accountId || h.Key.Validity != validity || Mailbox(h.Key.Folder) != box)
                throw new ArgumentException("Header key is outside this page.", nameof(headers));
            uid.Value = Identifier(h.Key);
            var charge = fixedSize + Bytes(h.Sender) + Bytes(h.Subject) + (uid.Value is byte[] bytes ? bytes.Length : 0);
            if (charge > maxBytes)
            {
                // A single uncacheable header must not evict other accounts' contents.
                using var drop = Cmd("DELETE FROM headers WHERE " + KeyWhere, tx, KeyArgs(h.Key));
                drop.ExecuteNonQuery();
                continue;
            }
            date.Value = h.Date.UtcTicks;
            offset.Value = (int)h.Date.Offset.TotalMinutes;
            sender.Value = h.Sender; subject.Value = h.Subject; unread.Value = h.Unread; size.Value = charge;
            upsert.ExecuteNonQuery();
        }
        Trim(tx);
        tx.Commit();
    }

    // Only decoded plain text belongs here. Do not pass MIME attachments or HTML parts.
    public void PutBody(CacheKey key, string text)
    {
        var charge = BodyCharge + (long)Bytes(text);
        RejectMarkup(text);
        using var tx = db.BeginTransaction();
        using var lookup = Cmd("SELECT id,charge FROM headers WHERE " + KeyWhere, tx, KeyArgs(key));
        long id, headerCharge;
        using (var row = lookup.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidOperationException("No header for this body in the current generation.");
            id = row.GetInt64(0); headerCharge = row.GetInt64(1);
        }
        if (charge > maxBytes - headerCharge)
        {
            using var drop = Cmd("DELETE FROM bodies WHERE header=$id", tx, ("$id",id));
            drop.ExecuteNonQuery();
        }
        else
        {
            using var put = Cmd($"""
                INSERT INTO bodies(header,text,touched,charge) VALUES($id,$t,{NextTouch},$c)
                ON CONFLICT(header) DO UPDATE SET text=excluded.text,touched=excluded.touched,charge=excluded.charge
                """, tx, ("$id",id), ("$t",text), ("$c",charge));
            put.ExecuteNonQuery();
            Trim(tx);
        }
        tx.Commit();
    }

    public string? GetBody(CacheKey key)
    {
        using var get = Cmd($"""
            UPDATE bodies SET touched={NextTouch}
            WHERE header=(SELECT id FROM headers WHERE {KeyWhere}) RETURNING text
            """, null, KeyArgs(key));
        return (string?)get.ExecuteScalar();
    }

    public void RemoveAccount(Guid accountId)
    {
        using var delete = Cmd("DELETE FROM headers WHERE account=$a", null, ("$a",accountId.ToString("D")));
        delete.ExecuteNonQuery();
    }

    public void RetainAccounts(IEnumerable<Guid> accounts)
    {
        var valid = accounts.ToHashSet();
        var stale = new List<Guid>();
        using var query = Cmd("SELECT DISTINCT account FROM headers");
        using (var rows = query.ExecuteReader())
            while (rows.Read())
            {
                var id = Guid.ParseExact(rows.GetString(0), "D");
                if (!valid.Contains(id)) stale.Add(id);
            }
        foreach (var id in stale) RemoveAccount(id);
    }

    // Literal ordinal-ignore-case substring matching; page offsets refer to the current view.
    public IReadOnlyList<CachedHeader> Search(Guid? accountId, string folder, string query, bool unreadOnly, int limit, int offset)
    {
        var box = Mailbox(folder);
        Bytes(query);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var sql = "SELECT account,folder,validity,uid,utc,zone,sender,subject,unread FROM headers WHERE folder=$f";
        if (accountId.HasValue) sql += " AND account=$a";
        if (unreadOnly) sql += " AND unread=1";
        if (query.Length != 0) sql += " AND (mail_contains(subject,$q) OR mail_contains(sender,$q))";
        sql += " ORDER BY utc DESC,account,validity DESC,uid DESC LIMIT $n OFFSET $skip";
        using var cmd = Cmd(sql, null, ("$f",box), ("$n",limit), ("$skip",offset));
        if (accountId is { } account) cmd.Parameters.AddWithValue("$a", account.ToString("D"));
        if (query.Length != 0) cmd.Parameters.AddWithValue("$q", query);
        var found = new List<CachedHeader>();
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetValue(3);
            var key = new CacheKey(Guid.ParseExact(rows.GetString(0),"D"), rows.GetString(1),
                checked((uint)rows.GetInt64(2)), id is long uid ? checked((uint)uid) : 0,
                id is byte[] bytes ? Utf8.GetString(bytes) : null);
            var date = new DateTimeOffset(rows.GetInt64(4), TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(rows.GetInt32(5)));
            found.Add(new(key,date,rows.GetString(6),rows.GetString(7),rows.GetBoolean(8)));
        }
        return found;
    }

    // A logical byte budget at commit, not a cap on the database, rollback journal or temp files.
    // Drop the shortest LRU prefix of bodies sufficient to free the excess; only then drop oldest headers.
    private void Trim(SqliteTransaction tx)
    {
        var excess = Number("SELECT bytes FROM usage WHERE singleton=1", tx) - maxBytes;
        if (excess <= 0) return;
        excess = EvictPrefix(tx, "bodies", "touched", "header", excess);
        if (excess > 0) EvictPrefix(tx, "headers", "utc", "id", excess);
    }

    // Stop the index scan as soon as enough bytes are found. No full-cache scan or per-victim allocation.
    // Table and column names come only from Trim; no user value is interpolated.
    private long EvictPrefix(SqliteTransaction tx, string table, string rank, string key, long excess)
    {
        using var candidates = Cmd($"SELECT {rank},{key},charge FROM {table} ORDER BY {rank},{key}", tx);
        long boundary=0, tie=0;
        using (var rows = candidates.ExecuteReader())
        {
            if (!rows.Read()) return excess;
            do
            {
                boundary=rows.GetInt64(0); tie=rows.GetInt64(1); excess-=rows.GetInt64(2);
            } while (excess>0 && rows.Read());
        }
        using var drop = Cmd($"DELETE FROM {table} WHERE ({rank},{key}) <= ($rank,$key)", tx,
            ("$rank",boundary), ("$key",tie));
        drop.ExecuteNonQuery();
        return excess;
    }

    private const string KeyWhere = "account=$a AND folder=$f AND validity=$v AND uid=$u";
    private const string NextTouch = "(SELECT COALESCE(MAX(touched),0)+1 FROM bodies)";

    // SQLite preserves BLOBs in an INTEGER affinity column. This keeps existing IMAP keys
    // numeric and makes even "001", "1" and UID 1 distinct without a lossy surrogate.
    private static object Identifier(CacheKey key)
    {
        if (key.RemoteId is { } remote)
        {
            if (key.Uid != 0 || remote.Length is 0 or > 8192 || remote.Any(char.IsControl)) throw new ArgumentException();
            return Utf8.GetBytes(remote);
        }
        ArgumentOutOfRangeException.ThrowIfZero(key.Uid);
        return (long)key.Uid;
    }

    private static (string,object)[] KeyArgs(CacheKey key)
    {
        ArgumentOutOfRangeException.ThrowIfZero(key.Validity);
        return [("$a",key.AccountId.ToString("D")), ("$f",Mailbox(key.Folder)), ("$v",(long)key.Validity), ("$u",Identifier(key))];
    }

    private static string Mailbox(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        Bytes(folder);
        return folder.Equals("INBOX",StringComparison.OrdinalIgnoreCase) ? "INBOX" : folder;
    }

    private static int Bytes(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("NUL is not accepted in cache text.");
        return Utf8.GetByteCount(value);
    }

    private static void RejectMarkup(string value)
    {
        // Fail closed on tag-like text. Not an HTML parser or a substitute for selecting text/plain.
        var lastEnd = value.LastIndexOf('>');
        for (int i = 0; i < lastEnd; i++)
        {
            if (value[i] != '<' || !(char.IsAsciiLetter(value[i+1]) || value[i+1] is '/' or '!' or '?')) continue;
            // Plain-text mail often encloses an address or a URL in angle brackets.
            var end = value.IndexOf('>',i+1);
            var token = value.AsSpan(i+1,end-i-1);
            if (!SimpleAddress(token) && !WebAddress(token))
                throw new ArgumentException("Only plain text bodies can be cached.");
            i = end;
        }
    }

    private static bool WebAddress(ReadOnlySpan<char> token)
    {
        if (token.Length > 8192 || !(token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) return false;
        foreach (char c in token)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or '\'' or '\\' or '`') return false;
        return Uri.TryCreate(token.ToString(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0;
    }

    private static bool SimpleAddress(ReadOnlySpan<char> token)
    {
        int at = token.IndexOf('@');
        if (at < 1 || at == token.Length-1) return false;
        for (int i=0; i<token.Length; i++)
        {
            if (i==at || char.IsAsciiLetterOrDigit(token[i]) || token[i] is '.' or '-') continue;
            if (i<at && token[i] is '+' or '_') continue;
            return false;
        }
        return true;
    }

    private long Number(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = Cmd(sql, tx);
        return (long)cmd.ExecuteScalar()!;
    }

    private SqliteCommand Cmd(string sql, SqliteTransaction? tx = null, params (string Name,object Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }

    public void Dispose() => db.Dispose();
}
