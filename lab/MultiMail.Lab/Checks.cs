using System.Diagnostics;
using MultiMail.Core;

namespace MultiMail.Lab;

internal static class Checks
{
    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    public static int Run()
    {
        ImapChecks.Run();
        var all = new Filter(Folder.Inbox);
        using (var db = new Inbox(":memory:"))
        {
            Header a = new(new(1, "INBOX:42:17"), 999, "Sender", "Hola 100%", true);
            Header b = a with { Key = new(2, a.Key.RemoteId) };
            db.Insert([a,b,a]);
            Require(db.Page(all).SequenceEqual([b,a]), "empate de fecha y deduplicación");
            Require(db.Page(all, b, 1).Single() == a, "cursor con empate");
            Require(db.Page(all with { Text = "' OR 1=1 --" }).Count == 0, "búsqueda literal");
            Require(db.Page(all with { Text = "100%" }).Count == 2, "porcentaje literal");
            db.Update(b.Key, Folder.Archive, false);
            Require(db.Page(all).Single() == a, "aislamiento por cuenta");
            Require(db.Page(new(Folder.Archive, UnreadOnly:true)).Count == 0, "solo sin leer");
            Require(!db.Page(new(Folder.Archive, 2)).Single().Unread, "estado de lectura");
            db.Update(b.Key, Folder.Trash, true);
            Require(db.Page(new(Folder.Trash)).Single() == b, "papelera");
            db.Update(b.Key, Folder.Inbox, true);
            Require(db.Page(all).First() == b, "restauración");
            try { db.Page(all, size:101); throw new Exception("sin límite"); }
            catch (ArgumentOutOfRangeException) { }
        }
        foreach (int n in new[]{1,31,100})
        {
            using var sample = new Sample(n);
            var db = sample.Data;
            var times = new List<double>();
            Header? cursor = null;
            var seen = new HashSet<MessageKey>();
            while (true)
            {
                long t = Stopwatch.GetTimestamp();
                var rows = db.Page(all, cursor);
                if (rows.Count == 0) break;
                times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                foreach (var row in rows) Require(seen.Add(row.Key), "repetido entre páginas");
                cursor = rows.Last();
            }
            Require(seen.Count == n * Sample.PerAccount, "faltan mensajes");
            times.Sort();
            var start = Stopwatch.GetTimestamp();
            Require(db.Page(all with { Text = "inexistente" }).Count == 0, "sin coincidencias");
            Console.WriteLine($"Buzones: {n} | {seen.Count} filas | SQLite {sample.Bytes/1048576.0:F2} MiB | p95 página {times[(int)Math.Ceiling(times.Count*0.95)-1]:F3} ms | búsqueda completa {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        }
        Schedule.Simulate(31, 0, 1, 1);
        Schedule.Simulate(100, 0, 1, 1);
        Schedule.Simulate(100, 20, 10, 3);
        Schedule.Simulate(100, 100, 10, 1);
        return 0;
    }
}
