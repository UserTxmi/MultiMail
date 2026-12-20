namespace MultiMail.Core.Imap;

public enum FolderRole { Other, Inbox, Sent, Drafts, Trash, Archive, Junk }
public sealed record RemoteFolder(string Name, FolderRole Role, bool Selectable = true);

public static class FolderCatalog
{
    // Only INBOX is case-insensitive. Do not guess special-use roles from translated names.
    public static IReadOnlyList<RemoteFolder> Normalize(IEnumerable<RemoteFolder> folders)
    {
        var result = new List<RemoteFolder>();
        foreach (var group in folders.Where(f => f.Selectable && !string.IsNullOrEmpty(f.Name))
                     .GroupBy(f => f.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : f.Name))
        {
            var roles = group.Select(f => f.Role).Where(r => r != FolderRole.Other).Distinct().ToArray();
            var role = group.Key == "INBOX" ? FolderRole.Inbox :
                roles.Length == 1 && roles[0] != FolderRole.Inbox ? roles[0] : FolderRole.Other;
            result.Add(new(group.Key, role));
        }
        return result;
    }
}
