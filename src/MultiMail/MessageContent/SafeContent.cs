using System.Globalization;
using System.Text;
using MimeKit;
using MimeKit.IO;
using MimeKit.Text;

namespace MultiMail.MessageContent;

public static class SafeContent
{
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxPreviewChars = 100_000;
    private const int ChunkSize = 16 * 1024;
    private const string Unnamed = "adjunto";

    private static bool IsBody(TextPart part) =>
        !part.IsAttachment && part.FileName is null && (part.IsPlain || part.IsHtml);

    // A second parser for a bounded, text-only RFC 5322 message. Keep all data in memory,
    // reject unexpected parts and never descend into forwarded messages.
    public static string ReadOriginal(byte[] original, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (original.Length is 0 or > MaxBodyBytes) throw new InvalidDataException();
        var options = new ParserOptions { MaxMimeDepth = 12, MaxHeaderLength = 32768 };
        using var source = new MemoryStream(original, writable: false);
        using var message = MimeMessage.Load(options, source, MimeContentStorage.Source, ct);
        int remaining = 256;
        TextPart? plain = null, html = null;
        bool Visit(MimeEntity entity)
        {
            ct.ThrowIfCancellationRequested();
            if (--remaining < 0 || entity.Headers.Count > 512 || entity.IsAttachment || entity.ContentType.Name != null ||
                entity.Headers.Count(h => h.Id == HeaderId.ContentType) != 1 ||
                entity.Headers.Count(h => h.Id == HeaderId.ContentDisposition) > 1 ||
                entity.Headers.Any(h => h.Id == HeaderId.ContentDisposition &&
                    !h.Value.Trim().Equals("inline", StringComparison.OrdinalIgnoreCase))) return false;
            if (entity is Multipart group)
            {
                foreach (var child in group) if (!Visit(child)) return false;
                return true;
            }
            if (entity is not TextPart text || !IsBody(text)) return false;
            if (text.Content == null) return true;
            if (text.IsPlain) plain ??= text;
            else html ??= text;
            return true;
        }
        if (message.Body == null || !Visit(message.Body)) return string.Empty;
        Span<byte> buffer = stackalloc byte[4096];
        foreach (var part in new[] { plain, html })
        {
            if (part?.Content is not { } content) continue;
            ct.ThrowIfCancellationRequested();
            using var decoded = content.Open();
            int total = 0, n;
            while ((n = decoded.Read(buffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                if ((total += n) > 512 * 1024) break;
            }
            if (total > 512 * 1024) continue;
            var rendered = ReadText(part);
            if (!string.IsNullOrWhiteSpace(rendered)) return rendered;
        }
        return string.Empty;
    }

    /// <summary>Prefers a supplied text/plain body; otherwise reads the supplied text/html body.</summary>
    public static string ReadPreferredText(TextPart? plain, TextPart? html)
    {
        if (plain is { IsPlain: true, Content: not null } && IsBody(plain))
            return ReadText(plain);
        return html is { IsHtml: true } && IsBody(html) ? ReadText(html) : string.Empty;
    }

    /// <summary>Reads one inline MIME body, never an attachment, and returns plain text only.</summary>
    /// <remarks>The 1 MiB input limit is measured on the part's transfer-encoded bytes, not a header.
    /// Oversized input is rejected. The preview stops at 100,000 UTF-16 units without splitting a pair.</remarks>
    public static string ReadText(TextPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (!IsBody(part) || part.Content is not { } content)
            return string.Empty;

        // Work on a bounded snapshot. Do not call part.Text on an unchecked or growing stream.
        var source = content.Stream ?? throw new InvalidDataException("No hay contenido disponible.");
        if (!source.CanSeek || !source.CanRead)
            throw new InvalidDataException("No se puede comprobar el tamaño del cuerpo.");
        var length = source.Length;
        if (length is < 0 or > MaxBodyBytes)
            throw new InvalidDataException("El cuerpo supera el límite de 1 MiB.");
        var bytes = new byte[(int)length];
        var savedPosition = source.Position;
        try
        {
            source.Position = 0;
            source.ReadExactly(bytes);
            if (source.ReadByte() != -1)
                throw new InvalidDataException("Cambió el tamaño del cuerpo.");
        }
        finally { source.Position = savedPosition; }

        using var snapshot = new TextPart(part.IsPlain ? "plain" : "html");
        snapshot.ContentType.Charset = part.ContentType.Charset;
        snapshot.Content = new MimeContent(new MemoryStream(bytes, writable: false), content.Encoding);
        return Render(snapshot.Text, part.IsHtml);
    }

    public static string Preview(string text, bool html)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxBodyBytes) throw new InvalidDataException();
        return Render(text, html);
    }

    private static string Render(string text, bool html)
    {
        if (!html)
            return Prefix(text, Math.Min(text.Length, MaxPreviewChars));

        var converter = new HtmlToText { OutputLinkUrls = false, MaxInputLength = MaxBodyBytes };
        using var reader = new StringReader(text);
        using var preview = new PreviewWriter();
        try { converter.Convert(reader, preview); }
        catch (PreviewFull) { /* Reached our own output boundary, not a parser failure. */ }
        return preview.Result();
    }

    private static string Prefix(string text, int end)
    {
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
            end--;
        return end == text.Length ? text : text[..end];
    }

    // Stop the conversion itself at the boundary; never materialize a large HTML expansion.
    private sealed class PreviewFull : Exception { }

    private sealed class PreviewWriter : TextWriter
    {
        private readonly StringBuilder buffer = new();
        public override Encoding Encoding => Encoding.UTF8;
        public PreviewWriter() => NewLine = "\n";
        public override void Write(char value)
        {
            if (buffer.Length == MaxPreviewChars) throw new PreviewFull();
            buffer.Append(value);
        }
        public override void Write(string? value) => Write(value.AsSpan());
        public override void Write(ReadOnlySpan<char> value)
        {
            var take = Math.Min(value.Length, MaxPreviewChars - buffer.Length);
            buffer.Append(value[..take]);
            if (take != value.Length) throw new PreviewFull();
        }
        public string Result() => Prefix(buffer.ToString(), buffer.Length);
    }

    /// <summary>Returns a single portable leaf name, not a path or permission to overwrite a file.</summary>
    public static string SafeFileName(string? suggested)
    {
        if (string.IsNullOrWhiteSpace(suggested)) return Unnamed;
        var name = suggested.AsSpan();
        name = name[(name.LastIndexOfAny('/', '\\') + 1)..].Trim();
        if (name.Length >= 2 && char.IsAsciiLetter(name[0]) && name[1] == ':')
            name = name[2..]; // drive-relative path, even when running on Unix
        var result = new StringBuilder();
        var utf8Bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (rune.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*') continue;
            if (utf8Bytes + rune.Utf8SequenceLength > 240) break;
            result.Append(rune);
            utf8Bytes += rune.Utf8SequenceLength;
        }

        var clean = result.ToString();
        var first = 0;
        var end = clean.Length;
        while (first < end && (clean[first] == '.' || char.IsWhiteSpace(clean[first]))) first++;
        while (end > first && (clean[end - 1] == '.' || char.IsWhiteSpace(clean[end - 1]))) end--;
        if (first == end) return Unnamed;
        var leaf = clean[first..end];
        var dot = leaf.IndexOf('.');
        var stem = (dot < 0 ? leaf : leaf[..dot]).TrimEnd().ToUpperInvariant();
        return IsDevice(stem) ? "_" + leaf : leaf;
    }

    private static bool IsDevice(string stem) =>
        stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$"
        || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
            || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));

    /// <summary>Copies transfer-decoded bytes without taking ownership of the destination.</summary>
    /// <remarks>Oversize or cancellation while validating causes no writes. The eligible bytes are
    /// staged in memory up to maxBytes; the caller must choose an appropriate limit. Once writing
    /// begins, output I/O errors or cancellation can leave a partial copy on an arbitrary stream.</remarks>
    public static async Task<long> CopyAttachmentAsync(MimePart part, Stream destination, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ct.ThrowIfCancellationRequested();
        if (!destination.CanWrite)
            throw new ArgumentException("El destino no admite escritura.", nameof(destination));
        // MimeKit represents a legitimate zero-octet body parsed from the wire with null Content.
        if (part.Content is not { } content) return 0;
        using var decoded = content.Open();
        using var staged = new MemoryBlockStream();
        var buffer = new byte[ChunkSize];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var left = maxBytes - staged.Length;
            var request = left >= buffer.Length ? buffer.Length : (int)left + 1;
            var read = await decoded.ReadAsync(buffer, 0, request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0) break;
            if (read > left) throw new InvalidDataException("El adjunto supera el límite permitido.");
            staged.Write(buffer, 0, read);
        }

        staged.Position = 0;
        int count;
        while ((count = staged.Read(buffer, 0, buffer.Length)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        return staged.Length;
    }
}
