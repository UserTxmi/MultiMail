using MultiMail.Core.Imap;
using static MultiMail.Core.Imap.FolderRole;

namespace MultiMail.Tests.Folders;

internal static class Program
{
    private sealed record Case(string Name, RemoteFolder[] Input, RemoteFolder[] Expected);

    private static readonly Case[] Cases =
    [
        new("empty listing", [], []),
        new("only INBOX is the canonical inbox",
            [new("iNbOx", Other), new("inbox", Sent), new("InBoX", Trash)],
            [new("INBOX", Inbox)]),
        new("exact duplicates and unspecified roles",
            [new("Orders", Other), new("Orders", Archive), new("Orders", Archive),
             new("Lists", Other), new("Lists", Other)],
            [new("Orders", Archive), new("Lists", Other)]),
        new("contradictory special-use roles",
            [new("Copia", Sent), new("Copia", Trash), new("Copia", Sent), new("Copia", Other)],
            [new("Copia", Other)]),
        new("server roles on translated folders",
            [new("Enviados", Sent), new("Borradores", Drafts), new("Papelera", Trash),
             new("Archivados", Archive), new("Correo no deseado", Junk)],
            [new("Enviados", Sent), new("Borradores", Drafts), new("Papelera", Trash),
             new("Archivados", Archive), new("Correo no deseado", Junk)]),
        new("labels do not imply destructive roles",
            [new("Trash", Other), new("Junk", Other), new("Papelera", Other),
             new("Eliminados", Other), new("Spam", Other), new("Basura", Archive)],
            [new("Trash", Other), new("Junk", Other), new("Papelera", Other),
             new("Eliminados", Other), new("Spam", Other), new("Basura", Archive)]),
        new("non-selectable folders cannot appear or contribute a role",
            [new("inbox", Inbox, false), new("Padre", Trash, false),
             new("Padre/Hija", Sent), new("Padre/Hija", Junk, false)],
            [new("Padre/Hija", Sent)]),
        new("case-sensitive names outside INBOX",
            [new("Notas", Archive), new("notas", Sent), new("NOTAS", Other)],
            [new("Notas", Archive), new("notas", Sent), new("NOTAS", Other)])
    ];

    private static string Describe(IEnumerable<RemoteFolder> folders) =>
        string.Join(", ", folders.Select(f => $"{f.Name}:{f.Role}:{f.Selectable}"));

    private static bool Check(Case test, IEnumerable<RemoteFolder> input, string order)
    {
        // The catalog does not promise a presentation order. Compare every entry, including duplicates.
        var expected = test.Expected.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var actual = FolderCatalog.Normalize(input).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        if (actual.SequenceEqual(expected))
            return true;

        Console.Error.WriteLine($"FAIL {test.Name} ({order}): expected [{Describe(expected)}]; got [{Describe(actual)}]");
        return false;
    }

    private static int Main()
    {
        var failures = 0;
        foreach (var test in Cases)
        {
            if (!Check(test, test.Input, "original")) failures++;
            if (!Check(test, test.Input.Reverse(), "reversed")) failures++;
        }

        Console.WriteLine($"FolderCatalog.Normalize: {Cases.Length * 2 - failures}/{Cases.Length * 2} checks passed.");
        return failures == 0 ? 0 : 1;
    }
}
