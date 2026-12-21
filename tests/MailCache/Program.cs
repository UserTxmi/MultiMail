using Microsoft.Data.Sqlite;
using MultiMail.Core.Cache;

namespace MailCacheChecks;

internal static class Program
{
    private static readonly Guid A = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid B = new("00000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Epoch = new(2025, 1, 10, 13, 0, 0, TimeSpan.FromHours(-3));

    private static CachedHeader H(uint uid, Guid? account = null, string folder = "INBOX", uint validity = 1,
        string sender = "a", string subject = "s", bool unread = false, DateTimeOffset? date = null)
        => new(new(account ?? A, folder, validity, uid), date ?? Epoch.AddSeconds(uid), sender, subject, unread);

    private static void Page(MailCache c, params CachedHeader[] headers)
    {
        var k = headers[0].Key;
        c.StorePage(k.AccountId, k.Folder, k.Validity, headers);
    }

    private static IReadOnlyList<CachedHeader> Find(MailCache c, Guid? account = null, string folder = "INBOX",
        string query = "", bool unread = false, int limit = 50, int skip = 0)
        => c.Search(account, folder, query, unread, limit, skip);

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    private static void Throws<T>(Action attempt) where T : Exception
    {
        try { attempt(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void PersistAndFlags(string path)
    {
        var h = H(8, folder:"iNbOx", subject:"Árbol de limón 🍋");
        using (var c = new MailCache(path))
        {
            Page(c,h);
            c.PutBody(h.Key,"  texto realista 🍋\r\n2 < 3  ");
            Page(c,h with { Unread=true, Sender="nuevo", Subject="Actualizado" });
        }
        using var reopened = new MailCache(path);
        var stored = Find(reopened, A, "inBoX", unread:true).Single();
        Check(stored.Key == h.Key with { Folder="INBOX" } && stored.Date.EqualsExact(h.Date)
              && stored.Sender=="nuevo" && stored.Subject=="Actualizado", "upsert and date");
        Check(reopened.GetBody(h.Key) == "  texto realista 🍋\r\n2 < 3  ", "exact body roundtrip");
        reopened.PutBody(h.Key,"");
        Check(reopened.GetBody(h.Key) == "", "empty is not missing");
    }

    private static void RepeatedPage(string path)
    {
        var rows = Enumerable.Range(1,50).Select(i => H(0) with { Key = new(A,"INBOX",1,0,$"m{i}") }).ToArray();
        using (var cache = new MailCache(path))
        {
            Page(cache, rows);
            cache.PutBody(rows[0].Key,"cached");
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path, Pooling=false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE updates(id INTEGER);
            CREATE TRIGGER count_changes AFTER UPDATE ON headers BEGIN INSERT INTO updates VALUES(NEW.id); END;
            """;
        cmd.ExecuteNonQuery();
        db.Close();
        using (var cache = new MailCache(path))
        {
            Page(cache, rows);
            rows[0] = rows[0] with { Unread = true };
            rows[1] = rows[1] with { Date = rows[1].Date.ToUniversalTime() };
            rows[2] = rows[2] with { Subject = "S" };
            Page(cache, rows);
            Page(cache, rows);
            var found = Find(cache).ToDictionary(h => h.Key);
            Check(rows.All(h => found[h.Key] == h && found[h.Key].Date.EqualsExact(h.Date)), "changed fields");
            Check(cache.GetBody(rows[0].Key) == "cached", "body survived refresh");
        }
        db.Open();
        cmd.CommandText = "SELECT count(*) FROM updates";
        var updates = (long)cmd.ExecuteScalar()!;
        Check(updates == 3, $"expected 3 changed headers, got {updates} updates");
    }

    private static void Isolation(string path)
    {
        using var c = new MailCache(path);
        var hs = new[]{ H(5), H(5,B), H(5,A,"Archive"), H(5,A,"archive"), H(5,B,"Archive") };
        for (int i=0;i<hs.Length;i++) { Page(c,hs[i]); c.PutBody(hs[i].Key,$"texto {i}"); }
        Check(Find(c).Count == 2 && Find(c,null,"Archive").Count==2 && Find(c,null,"archive").Count==1,"scope counts");
        var next = H(5,A,"INBOX",2);
        Page(c,next);
        Check(c.GetBody(hs[0].Key) is null && c.GetBody(next.Key) is null,"old and reused UID");
        Throws<InvalidOperationException>(()=>c.PutBody(hs[0].Key,"obsoleto"));
        for(int i=1;i<hs.Length;i++) Check(c.GetBody(hs[i].Key)==$"texto {i}","cross-scope deletion");
        c.RemoveAccount(A);
        Check(Find(c,null,"Archive").Single().Key==hs[4].Key && Find(c).Single().Key==hs[1].Key,"account deletion");
        Check(c.GetBody(hs[2].Key) is null && c.GetBody(hs[4].Key)=="texto 4","account body cleanup");
        c.RemoveAccount(A);
    }

    private static void EmptyValidity(string path)
    {
        var h = H(uint.MaxValue,validity:uint.MaxValue-1);
        using (var c=new MailCache(path))
        {
            Page(c,h); c.PutBody(h.Key,"old");
            c.StorePage(A,"inbox",h.Key.Validity,[]);
            Check(c.GetBody(h.Key)=="old","empty unchanged generation");
            c.StorePage(A,"inbox",uint.MaxValue,[]);
            Check(Find(c,A).Count==0,"empty replacement generation");
        }
        using var r=new MailCache(path);
        Check(r.GetBody(h.Key) is null,"invalidated persistently");
        Throws<InvalidOperationException>(()=>r.PutBody(h.Key,"stale"));
        var n=H(uint.MaxValue,validity:uint.MaxValue); Page(r,n);
        r.PutBody(n.Key,"new");
        Check(r.GetBody(n.Key)=="new","max unsigned UID and validity");
    }

    private static void LiteralAndOrder(string path)
    {
        using var c=new MailCache(path);
        var one=H(1,sender:"a%z",subject:"Árbol",date:Epoch);
        var two=H(2,subject:"b_z",unread:true,date:Epoch.ToOffset(TimeSpan.FromHours(2)));
        var three=H(3,B,subject:"comma ' % 🍋  ",unread:true,date:Epoch.ToOffset(TimeSpan.Zero));
        Page(c,one,two);
        Page(c,three);
        Check(Find(c,query:"%").Select(h=>h.Key).SequenceEqual(new[]{one.Key,three.Key}),"literal percent");
        Check(Find(c,query:"_").Single().Key==two.Key && Find(c,query:"_%").Count==0,"literal underscore");
        Check(Find(c,query:"áRBOL").Single().Key==one.Key && Find(c,query:"A%Z").Single().Key==one.Key && Find(c,query:"🍋  ").Single().Key==three.Key,"sender/Unicode/space");
        Check(Find(c,query:"' OR 1=1 --").Count==0,"bound literal");
        Check(Find(c,A,unread:true).Single().Key==two.Key && Find(c,unread:true).Count==2,"filters");
        var expected=new[]{two.Key,one.Key,three.Key};
        Check(Find(c).Select(h=>h.Key).SequenceEqual(expected),"deterministic tied ordering");
        for(int i=0;i<3;i++) Check(Find(c,limit:1,skip:i).Single().Key==expected[i],"offset page");
        Check(Find(c,limit:1,skip:3).Count==0 && Find(c,limit:0).Count==0,"page edges");
        Throws<ArgumentOutOfRangeException>(()=>Find(c,limit:-1));
        Throws<ArgumentOutOfRangeException>(()=>Find(c,skip:-1));
    }

    private static void Rollback(string path)
    {
        using var c=new MailCache(path);
        var old=H(1); Page(c,old); c.PutBody(old.Key,"original");
        var next=H(2,validity:2);
        var bad=H(7,B,validity:2);
        Throws<ArgumentException>(()=>c.StorePage(A,"INBOX",2,[next,bad]));
        Check(Find(c,A).Single()==old && c.GetBody(old.Key)=="original" && c.GetBody(next.Key) is null,"rollback across generation");
        Throws<ArgumentException>(()=>c.StorePage(A,"INBOX",1,[old with { Unread=true }, H(3, folder:"inBoX",subject:"bad\0")]));
        Check(!Find(c,A).Single().Unread,"rollback within generation");
        Throws<ArgumentException>(()=>c.StorePage(A,"INBOX",1,[H(3,folder:"Archive")]));
        Throws<ArgumentException>(()=>c.StorePage(A,"INBOX",1,[H(3,validity:2)]));
        Throws<ArgumentException>(()=>c.StorePage(A,"INBOX",1,[H(0)]));
        Throws<ArgumentOutOfRangeException>(()=>c.StorePage(A,"INBOX",0,[]));
    }

    private static void BodiesAndLru(string path)
    {
        // Each header costs 103 logical bytes, each 64-byte body costs another 80.
        var a=H(1);var b=H(2);var d=H(3);
        using (var c=new MailCache(path,469))
        {
            Page(c,a,b,d);
            c.PutBody(a.Key,new('a',64)); c.PutBody(b.Key,new('b',64));
            Check(c.GetBody(a.Key)==new string('a',64),"touch before reopen");
        }
        using (var c=new MailCache(path,469))
        {
            c.PutBody(d.Key,new('d',64));
            Check(c.GetBody(b.Key) is null && c.GetBody(a.Key)==new string('a',64) &&
                  c.GetBody(d.Key)==new string('d',64) && Find(c).Count==3,"persistent LRU, headers survive");
            Throws<InvalidOperationException>(()=>c.PutBody(H(4).Key,"orphan"));
            Throws<InvalidOperationException>(()=>c.PutBody(H(1,validity:2).Key,"wrong generation"));
        }
        using var smaller=new MailCache(path,206);
        Check(Find(smaller).Select(h=>h.Key.Uid).SequenceEqual(new uint[]{3,2}),"evict oldest after body eviction");
        Check(smaller.GetBody(d.Key) is null,"bodies before headers");
        Check(new FileInfo(path).Length>206,"file size is not the logical budget");
    }

    private static void OversizedAndZero(string path)
    {
        var a=H(1); var b=H(2);
        using (var c=new MailCache(path,250))
        {
            Page(c,a,b); c.PutBody(a.Key,"keep");
            c.PutBody(b.Key,new string('ñ',70)); // 140 bytes + 16 + 103 > 250.
            Check(c.GetBody(b.Key) is null && c.GetBody(a.Key)=="keep","uncacheable body must not evict neighbors");
            Page(c,b with { Subject=new string('ñ',100) });
            Check(Find(c).Single()==a && c.GetBody(a.Key)=="keep","uncacheable header");
        }
        using var zero=new MailCache(path,0);
        Check(Find(zero).Count==0,"zero budget reopen");
        Page(zero,H(10));
        Check(Find(zero).Count==0,"zero budget insert");
    }

    private static void BudgetAccounting(string path)
    {
        const int cap=1450;
        using (var c=new MailCache(path,cap))
        {
            for (uint i=0;i<48;i++)
            {
                Guid account=i%2==0?A:B;
                var h=H(i%11+1,account,folder:"bandeja ñ",validity:i/24+1,
                    sender:"Á",subject:new string('ñ',(int)(i%5+1)),date:Epoch.AddSeconds(i));
                Page(c,h);
                c.PutBody(h.Key,new string('é',(int)(i%10)+1));
                if (i%7==0) Page(c,h with { Subject="🍋🍋" });
                if (i==15) c.RemoveAccount(B);
            }
        }
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=path,Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT bytes,
                  (SELECT coalesce(sum(96+length(CAST(folder AS BLOB))+length(CAST(sender AS BLOB))
                                          +length(CAST(subject AS BLOB))),0) FROM headers)
                + (SELECT coalesce(sum(16+length(CAST(text AS BLOB))),0) FROM bodies)
            FROM usage WHERE singleton=1
            """;
        using var result=cmd.ExecuteReader();
        Check(result.Read() && result.GetInt64(0)==result.GetInt64(1)
              && result.GetInt64(1)>0 && result.GetInt64(1)<=cap,"independent UTF-8 charge after mutations");
    }

    private static void PlainText(string path)
    {
        using var c=new MailCache(path);
        var h=H(1);Page(c,h);c.PutBody(h.Key,"a > b; a < b, Nombre <local+tag@example.test>");
        Throws<ArgumentException>(()=>c.PutBody(h.Key,"<strong>body</strong>"));
        Throws<ArgumentException>(()=>c.PutBody(h.Key,"prefix\0suffix"));
        Throws<ArgumentException>(()=>c.PutBody(h.Key,"invalid\uD800"));
        Check(c.GetBody(h.Key)=="a > b; a < b, Nombre <local+tag@example.test>","invalid replacements leave prior body");
        const string text = "Info <https://redirect.invalid/go?id=abc&track=1>";
        c.PutBody(h.Key, text);
        foreach (var invalid in new[] { "<https://example.invalid/ onclick=x>", "<https://example.invalid/<b>>",
            "<https://example.invalid/><img src='x'>", "<javascript:x>", "<https://example.invalid/\"x>" })
            Throws<ArgumentException>(() => c.PutBody(h.Key, invalid));
        Check(c.GetBody(h.Key)==text, "literal URL survives, markup still rejected");
    }

    private static void OpaqueIds(string path)
    {
        var rows = new[] { "1", "001", "a+/=", "A+/=", new string('x', 2048) }.Select(id =>
            H(0) with { Key = new(A,"INBOX",1,0,id) }).Append(H(1)).ToArray();
        using (var cache = new MailCache(path))
        {
            Page(cache, rows);
            foreach (var h in rows) cache.PutBody(h.Key, h.Key.RemoteId ?? "IMAP");
            Throws<ArgumentException>(() => cache.StoreWindow(A, "INBOX", 1, rows, true, false));
            Throws<ArgumentException>(() => cache.GetBody(rows[0].Key with { Uid = 1 }));
        }
        using var reopened = new MailCache(path);
        Check(Find(reopened).ToHashSet().SetEquals(rows), "opaque ID persistence");
        foreach (var h in rows) Check(reopened.GetBody(h.Key) == (h.Key.RemoteId ?? "IMAP"), "opaque ID collision");
        reopened.RemoveAccount(A);
        Check(Find(reopened).Count == 0, "opaque ID cleanup");
    }

    private static void OwnerAndPhysical(string path)
    {
        using (var c=new MailCache(path))
        {
            Page(c,H(1));
            Throws<SqliteException>(()=>{using var second=new MailCache(path);});
            Check(Find(c).Count==1,"owner still usable");
        }
        using (var r=new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path, Pooling=false }.ToString()))
        {
            r.Open();
            using var cmd=r.CreateCommand();cmd.CommandText="PRAGMA journal_mode";
            Check((string?)cmd.ExecuteScalar()=="delete","rollback journal mode");
            cmd.CommandText="PRAGMA auto_vacuum";Check((long)cmd.ExecuteScalar()! == 1,"full auto vacuum");
            cmd.CommandText="PRAGMA integrity_check";Check((string?)cmd.ExecuteScalar()=="ok","sqlite integrity");
            cmd.CommandText="PRAGMA foreign_key_check";Check(cmd.ExecuteScalar() is null,"FK integrity");
        }
        var other=path+".foreign";
        using (var foreign=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=other, Pooling=false}.ToString()))
        {
            foreign.Open();using var cmd=foreign.CreateCommand();cmd.CommandText="CREATE TABLE unrelated(v INTEGER)";cmd.ExecuteNonQuery();
        }
        Throws<InvalidDataException>(()=>{using var invalid=new MailCache(other);});
    }

    private static int Main()
    {
        var checks=new (string Name,Action<string> Run)[]{
            ("reopen, upsert, Unicode, exact date/body",PersistAndFlags),
            ("opaque provider IDs and legacy IMAP UIDs",OpaqueIds),
            ("unchanged page skips updates; flag, offset and case changes persist",RepeatedPage),
            ("account/folder isolation, INBOX, account removal",Isolation),
            ("UIDVALIDITY, empty page, unsigned extremes",EmptyValidity),
            ("literal search, filters and stable tied pagination",LiteralAndOrder),
            ("atomic batch and generation rollback",Rollback),
            ("body LRU persists, oldest header eviction, orphan rejection",BodiesAndLru),
            ("UTF-8 budget, oversized values and zero quota",OversizedAndZero),
            ("quota accounting through replacements, cascades and eviction",BudgetAccounting),
            ("plain text boundary and failed replacement",PlainText),
            ("single owner, database identity and journal",OwnerAndPhysical)};
        var root=Directory.CreateTempSubdirectory("mailcache-tests-");
        int passed=0;
        try
        {
            foreach(var check in checks)
            {
                try { check.Run(Path.Combine(root.FullName,$"{passed}.sqlite")); }
                catch(Exception e) {Console.Error.WriteLine($"FAIL: {check.Name}: {e}");return 1;}
                Console.WriteLine($"PASS: {check.Name}");passed++;
            }
            Console.WriteLine($"{passed}/{checks.Length} groups passed");
            return 0;
        }
        finally { root.Delete(true); }
    }
}
