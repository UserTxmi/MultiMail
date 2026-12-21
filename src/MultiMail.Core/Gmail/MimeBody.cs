using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MultiMail.Core.Gmail;

internal static class MimeBody
{
    private const int MaxParts = 256, MaxDepth = 12, MaxTextBytes = 512 * 1024;
    private static readonly CloudBody Unavailable = new("El cuerpo del mensaje no está disponible.", false);

    public static CloudBody Read(JsonElement root, CancellationToken ct)
    {
        // Only parsed inline text is eligible. Never resolve attachment IDs or interpret HTML.
        CloudBody? html = null;
        int remaining = MaxParts;
        return Visit(root, 0, ref remaining, ref html, ct) ?? html ?? Unavailable;
    }

    private static CloudBody? Visit(JsonElement part, int depth, ref int remaining, ref CloudBody? html, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (--remaining < 0 || depth > MaxDepth || part.ValueKind != JsonValueKind.Object)
            throw GmailReader.InvalidResponse();
        if (part.TryGetProperty("filename", out var f) && !string.IsNullOrEmpty(f.GetString())) return null;
        // An externalized part is not inline, even when its metadata also lists children.
        bool hasBody = part.TryGetProperty("body", out var body);
        if (hasBody && (body.ValueKind != JsonValueKind.Object ||
            (body.TryGetProperty("attachmentId", out var attachment) && !string.IsNullOrEmpty(attachment.GetString()))))
            return null;
        string mime = GmailReader.Field(part, "mimeType", 256);
        if (!PartHeaders(part, mime, out var charset)) return null;
        if (mime.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            if (!part.TryGetProperty("parts", out var children)) return null;
            if (children.ValueKind != JsonValueKind.Array || children.GetArrayLength() > remaining)
                throw GmailReader.InvalidResponse();
            foreach (var child in children.EnumerateArray())
            {
                var plain = Visit(child, depth + 1, ref remaining, ref html, ct);
                if (plain is not null) return plain;
            }
            return null;
        }
        bool isHtml = mime.Equals("text/html", StringComparison.OrdinalIgnoreCase);
        if (!(mime.Equals("text/plain", StringComparison.OrdinalIgnoreCase) || (isHtml && html is null)))
            return null;
        if (!hasBody) return null;
        if (!body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return null;
        if (!body.TryGetProperty("size", out var sz) || !sz.TryGetInt32(out int size) || size < 0)
            throw GmailReader.InvalidResponse();
        if (size > MaxTextBytes) return null; // Never present an incomplete prefix as the body.
        byte[] bytes = Decode(data.GetString()!, size);
        string? text = Text(bytes, charset);
        if (text is null) return null;
        var chosen = new CloudBody(text, isHtml);
        if (!isHtml) return chosen;
        html = chosen;
        return null;
    }

    // A named inline part, an attachment, or an ambiguous MIME declaration is ineligible,
    // including when it is a container. Header order and parameter spelling are immaterial.
    private static bool PartHeaders(JsonElement part, string mime, out string? charset)
    {
        charset = null;
        if (!part.TryGetProperty("headers", out var headers)) return true;
        if (headers.ValueKind != JsonValueKind.Array || headers.GetArrayLength() > 512)
            throw GmailReader.InvalidResponse();
        bool sawType = false, sawDisposition = false;
        foreach (var header in headers.EnumerateArray())
        {
            string name = GmailReader.Field(header, "name", 256);
            if (name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                string value = GmailReader.Field(header, "value", 8192);
                if (sawDisposition || !ContentDispositionHeaderValue.TryParse(value, out var disp) ||
                    !disp.DispositionType.Equals("inline", StringComparison.OrdinalIgnoreCase) ||
                    disp.Parameters.Any(IsName)) return false;
                sawDisposition = true;
            }
            else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                string value = GmailReader.Field(header, "value", 8192);
                if (sawType || !MediaTypeHeaderValue.TryParse(value, out var type) ||
                    !string.Equals(mime, type.MediaType, StringComparison.OrdinalIgnoreCase) ||
                    type.Parameters.Any(IsName)) return false;
                if (type.Parameters.Count(p => p.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)) > 1)
                    return false;
                charset = type.CharSet?.Trim('"');
                sawType = true;
            }
        }
        return true;
    }

    private static bool IsName(NameValueHeaderValue item) =>
        item.Name.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
        item.Name.StartsWith("filename*", StringComparison.OrdinalIgnoreCase) ||
        item.Name.Equals("name", StringComparison.OrdinalIgnoreCase) ||
        item.Name.StartsWith("name*", StringComparison.OrdinalIgnoreCase);

    private static byte[] Decode(string s, int size)
    {
        int padded = ((size + 2) / 3) * 4, unpadded = (size * 8 + 5) / 6;
        if (s.Length != padded && s.Length != unpadded) throw GmailReader.InvalidResponse();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (i >= unpadded ? c != '=' : !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw GmailReader.InvalidResponse();
        }
        string b64 = s.Replace('-', '+').Replace('_', '/').PadRight(padded, '=');
        byte[] bytes = Convert.FromBase64String(b64);
        if (bytes.Length != size) throw GmailReader.InvalidResponse();
        return bytes;
    }

    private static string? Text(byte[] bytes, string? charset)
    {
        string name = charset ?? "utf-8";
        if (name.Length is 0 or > 80 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return null;
        try
        {
            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (ArgumentException)
            {
                // Local provider, not a process-wide registration.
                var legacy = CodePagesEncodingProvider.Instance.GetEncoding(name,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (legacy is null) return null;
                encoding = legacy;
            }
            var span = bytes.AsSpan();
            var preamble = encoding.Preamble;
            if (!preamble.IsEmpty && span.StartsWith(preamble)) span = span[preamble.Length..];
            return encoding.GetString(span);
        }
        catch (ArgumentException) { return null; } // Unsupported charset or invalid text bytes.
        catch (NotSupportedException) { return null; }
    }
}
