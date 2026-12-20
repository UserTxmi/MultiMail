using MultiMail.Core;

namespace MultiMail.InboxTests;

internal static class Program
{
    private static readonly Filter All = new(Folder.Inbox);

    private static int Main()
    {
        (string Name, Action<string> Run)[] cases =
        [
            ("rollback", BatchRollback), ("cursor", CursorPages),
            ("accounts", SeparateAccounts), ("persistence", Reopen),
            ("restore", Restore), ("literal-filter", LiteralFilter), ("bounds", PageBounds)
        ];

        var directory = Directory.CreateTempSubdirectory("multimail-inbox-");
        int failed = 0;
        try
        {
            foreach (var (name, run) in cases)
            {
                try
                {
                    run(Path.Combine(directory.FullName, name + ".sqlite"));
                    Console.WriteLine($"PASS {name}");
                }
                catch (Exception ex)
                {
                    ++failed;
                    Console.Error.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
        Console.WriteLine($"{cases.Length - failed}/{cases.Length} PASS");
        return failed == 0 ? 0 : 1;
    }

    private static Header Mail(int account, string id, long received, string sender = "Prueba",
        string subject = "Mensaje simulado", bool unread = true)
        => new(new(account, id), received, sender, subject, unread);

    private static void Rows(IEnumerable<Header> actual, params Header[] expected)
    {
        var rows = actual.ToArray();
        if (!rows.SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Esperado: [{string.Join("; ", expected.AsEnumerable())}]. " +
                $"Obtenido: [{string.Join("; ", rows.AsEnumerable())}].");
    }

    private static void BatchRollback(string path)
    {
        using var db = new Inbox(path);
        var seed = Mail(1, "base", 1);
        var next = Mail(1, "despues", 4);
        db.Insert([seed]);

        var interrupted = new InvalidOperationException("Fin simulado del lote");
        IEnumerable<Header> BrokenBatch()
        {
            yield return Mail(1, "primero", 2);
            yield return Mail(1, "segundo", 3);
            throw interrupted;
        }

        bool observed = false;
        try { db.Insert(BrokenBatch()); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, interrupted)) { observed = true; }
        if (!observed) throw new InvalidOperationException("No se propagó la interrupción del lote.");
        Rows(db.Page(All), seed);

        db.Insert([next]);
        Rows(db.Page(All), next, seed);
    }

    private static void CursorPages(string path)
    {
        using var db = new Inbox(path);
        var first = Mail(1, "inicio", 30);
        var z3 = Mail(3, "z", 20);
        var m3 = Mail(3, "m", 20);
        var a3 = Mail(3, "a", 20);
        var z2 = Mail(2, "z", 20);
        var b2 = Mail(2, "b", 20);
        var last = Mail(3, "fin", 10);
        db.Insert([z2, last, a3, first, m3, b2, z3]);

        var page = db.Page(All, size: 2);
        Rows(page, first, z3);
        var arrival = Mail(2, "nuevo", 40);
        db.Insert([arrival]);

        page = db.Page(All, page[^1], 2);
        Rows(page, m3, a3);
        page = db.Page(All, page[^1], 2);
        Rows(page, z2, b2);
        page = db.Page(All, page[^1], 2);
        Rows(page, last);
        Rows(db.Page(All, page[^1], 2));
        Rows(db.Page(All, size: 2), arrival, first);
    }

    private static void SeparateAccounts(string path)
    {
        using var db = new Inbox(path);
        var a = Mail(1, "compartido", 5, "Uno", "Primera cuenta");
        var b = Mail(2, "compartido", 8, "Dos", "Segunda cuenta", false);
        db.Insert([a, b]);
        Rows(db.Page(All), b, a);
        Rows(db.Page(All with { Account = 1 }), a);
        Rows(db.Page(All with { Account = 2 }), b);

        db.Update(a.Key, Folder.Archive, false);
        Rows(db.Page(All), b);
        Rows(db.Page(new(Folder.Archive)), a with { Unread = false });
    }

    private static void Reopen(string path)
    {
        var kept = Mail(4, "seguido", 24, "Inicial", "Sigue en la bandeja");
        var moved = Mail(4, "movido", 48, "Otro", "Archivado");
        using (var writer = new Inbox(path))
        {
            writer.Insert([kept, moved]);
            writer.Update(moved.Key, Folder.Archive, false);
        }

        using var reopened = new Inbox(path);
        Rows(reopened.Page(All), kept);
        Rows(reopened.Page(new(Folder.Archive)), moved with { Unread = false });
        Rows(reopened.Page(new(Folder.Trash)));
    }

    private static void Restore(string path)
    {
        using var db = new Inbox(path);
        var target = Mail(1, "restaurar", 12);
        var other = Mail(1, "otro", 1, unread: false);
        db.Insert([target, other]);
        db.Update(other.Key, Folder.Trash, false);

        db.Update(target.Key, Folder.Archive, false);
        Rows(db.Page(All));
        Rows(db.Page(new(Folder.Archive)), target with { Unread = false });
        db.Update(target.Key, Folder.Inbox, false);
        Rows(db.Page(All), target with { Unread = false });
        Rows(db.Page(new(Folder.Archive)));

        db.Update(target.Key, Folder.Trash, true);
        Rows(db.Page(All));
        Rows(db.Page(new(Folder.Trash)), target, other);
        db.Update(target.Key, Folder.Inbox, true);
        Rows(db.Page(All), target);
        Rows(db.Page(new(Folder.Trash)), other);
    }

    private static void LiteralFilter(string path)
    {
        using var db = new Inbox(path);
        var percent = Mail(1, "porcentaje", 4, subject: "Pedido 100% listo");
        var under = Mail(1, "guion", 3, sender: "Alias_A_B");
        var quote = Mail(1, "comilla", 2, sender: "O'Brien");
        var near = Mail(1, "parecido", 1, sender: "AliasXAYB", subject: "Pedido 1000 listo; OBrien");
        db.Insert([near, percent, quote, under]);

        Rows(db.Page(All with { Text = "  100%  " }), percent);
        Rows(db.Page(All with { Text = "_a_" }), under);
        Rows(db.Page(All with { Text = "o'brien" }), quote);
        Rows(db.Page(All with { Text = "99%" }));
    }

    private static void PageBounds(string path)
    {
        using var db = new Inbox(path);
        var one = Mail(1, "unico", 1);
        db.Insert([one]);
        foreach (int size in new[] { int.MinValue, -1, 0, 101, int.MaxValue })
        {
            try { db.Page(All, size: size); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new InvalidOperationException($"Se aceptó el tamaño inválido {size}.");
        }
        Rows(db.Page(All, size: 1), one);
        Rows(db.Page(All, size: 100), one);
    }
}
