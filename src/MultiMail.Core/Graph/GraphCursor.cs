using System.Globalization;

namespace MultiMail.Core.Graph;

internal static class GraphCursor
{
    private const string Inbox = "/v1.0/me/mailFolders/inbox/messages";
    private const string Origin = "https://graph.microsoft.com";

    // Graph includes the original query options in nextLink. Validate those invariants but
    // never rebuild, increment, or otherwise alter Microsoft's paging value.
    internal static Uri? Validate(string raw, int size)
    {
        if (raw.Length is 0 or > 8192 ||
            raw.Any(c => c is < '!' or > '~' or '\\' or '#' or ';')) return null;
        var q = raw.IndexOf('?');
        if (q < 0) return null;
        var target = raw.AsSpan(0, q);
        if (!(target.Equals(Origin + Inbox, StringComparison.OrdinalIgnoreCase) ||
              target.Equals(Origin + ":443" + Inbox, StringComparison.OrdinalIgnoreCase))) return null;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.IdnHost != "graph.microsoft.com" || uri.Port != 443 ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.AbsolutePath.Equals(Inbox, StringComparison.OrdinalIgnoreCase)) return null;

        var parts = raw[(q + 1)..].Split('&', 5);
        if (parts.Length != 4) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            if (eq < 1 || eq == part.Length - 1 || !ValidEscapes(part)) return null;
            var name = Uri.UnescapeDataString(part[..eq]);
            var value = Uri.UnescapeDataString(part[(eq + 1)..]);
            if (!seen.Add(name)) return null;
            switch (name)
            {
                case "$select":
                    var fields = value.Split(',');
                    if (fields.Length != 5 || !new HashSet<string>(fields, StringComparer.Ordinal)
                            .SetEquals(GraphReader.Fields.Split(','))) return null;
                    break;
                case "$orderby":
                    if (value != "receivedDateTime desc" && part[(eq + 1)..] != "receivedDateTime+desc") return null;
                    break;
                case "$top":
                    if (value != size.ToString(CultureInfo.InvariantCulture)) return null;
                    break;
                case "$skip":
                    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return null;
                    break;
                case "$skiptoken":
                    if (value.Length > 4096 || value.Any(c => c is < '!' or > '~' or '&' or ';' or '#' or '?' or '\\' or '%'))
                        return null;
                    break;
                default: return null;
            }
        }
        return seen.Contains("$select") && seen.Contains("$orderby") && seen.Contains("$top") &&
               (seen.Contains("$skip") ^ seen.Contains("$skiptoken")) ? uri : null;
    }

    private static bool ValidEscapes(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] == '%')
            {
                if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2])) return false;
                i += 2;
            }
        return true;
    }
}
