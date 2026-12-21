namespace MultiMail.MessageContent;

// Presentation only. The cache and the expanded view keep the complete plain text.
public static class ReadingText
{
    public enum Style { Normal, Heading, Address, Shortened }
    public readonly record struct Segment(string Text, Style Style);

    public static List<Segment> Format(string text, string subject)
    {
        var result = new List<Segment>();
        int plain = 0;
        void Emit(int start, int end, string value, Style style)
        {
            if (plain < start) result.Add(new(text[plain..start], Style.Normal));
            result.Add(new(value, style));
            plain = end;
        }

        // Keep the number of Avalonia runs bounded, even for adversarial messages.
        for (int start = 0; start < text.Length && result.Count < 256;)
        {
            int offset = text.AsSpan(start).IndexOfAny('\r', '\n');
            int end = offset < 0 ? text.Length : start + offset;
            var line = text.AsSpan(start, end - start).Trim();
            if (line.Length is > 1 and <= 120 && (line.SequenceEqual(subject.AsSpan().Trim()) ||
                (line[^1] == ':' && line.Length <= 72 && !line.Contains("://", StringComparison.Ordinal))))
                Emit(start, end, text[start..end], Style.Heading);
            else
            {
                for (int i = start; i < end && result.Count < 256; i++)
                {
                    if (text[i] is not ('h' or 'H') || i > start && !char.IsWhiteSpace(text[i-1]) &&
                        text[i-1] is not ('<' or '(' or '[')) continue;
                    var rest = text.AsSpan(i, end-i);
                    if (!rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        !rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
                    int stop = i;
                    while (stop < end && !char.IsWhiteSpace(text[stop]) && text[stop] is not ('<' or '>' or '"' or '\'')) stop++;
                    int last = stop;
                    while (last > i && text[last-1] is '.' or ',' or ';' or ')' or ']') last--;
                    string address = text[i..last];
                    if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
                        uri.UserInfo.Length == 0 && !address.Contains('\\') && !address.Any(char.IsControl))
                    {
                        string label = address;
                        if (address.Length > 72)
                        {
                            // Keep the actual authority visible, even for a redirect after another URL.
                            int suffix = address.IndexOfAny(['/', '?', '#'], uri.Scheme.Length + 3);
                            if (suffix >= 0 && suffix + 2 < address.Length)
                            {
                                int query = address.IndexOfAny(['?', '#'], suffix);
                                label = query >= 0 && query <= 64 ? address[..query] + "…" : address[..suffix] + "/…";
                            }
                        }
                        Emit(i, last, label, label == address ? Style.Address : Style.Shortened);
                    }
                    i = stop - 1;
                }
            }
            start = end + 1;
        }
        if (plain < text.Length) result.Add(new(text[plain..], Style.Normal));
        return result;
    }
}
