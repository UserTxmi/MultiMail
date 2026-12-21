using System.Text;
using MailKit;
using MimeKit;
using MultiMail.MessageContent;

namespace MultiMail.MessageContentTests;

internal static class Program
{
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
    }

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Se esperaba {expected}; se obtuvo {actual}.");

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Se esperaba {typeof(T).Name}.");
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Se esperaba {typeof(T).Name}.");
    }

    // Parse an actual MIME entity; its content and all attachments are completely fictitious.
    private static MimePart Parse(string headers, string body)
    {
        using var wire = new MemoryStream(Encoding.UTF8.GetBytes(headers + "\r\n\r\n" + body));
        return (MimePart)MimeEntity.Load(wire);
    }

    private static TextPart Text(string subtype, string body) =>
        (TextPart)Parse($"Content-Type: text/{subtype}; charset=utf-8", body);

    private static void PlainAndPreference()
    {
        using var plain = (TextPart)Parse("Content-Type: text/plain; charset=iso-8859-1\r\nContent-Transfer-Encoding: quoted-printable",
            "Caf=E9 <lunes>");
        using var html = Text("html", "<p>Alternativa</p>");
        Equal("Café <lunes>", SafeContent.ReadText(plain));
        Equal("Café <lunes>", SafeContent.ReadPreferredText(plain, html));
        Equal("Alternativa", SafeContent.ReadPreferredText(null, html));
        Equal(string.Empty, SafeContent.ReadPreferredText(null, null));
    }

    private static void HtmlAndMalformed()
    {
        using var html = Text("html", """
            <html><head><title>TITULO_INTERNO</title><style>ESTILO_INTERNO</style></head>
            <body><p>Limón &amp; pera</p><script>GUION_INTERNO</script>
            <div><a href="https://galeria.invalid/ficha">Etiqueta</a>
            <img src="https://galeria.invalid/foto" alt="Fruta"></div></body></html>
            """);
        var visible = SafeContent.ReadText(html);
        foreach (var marker in new[] { "Limón & pera", "Etiqueta", "Fruta" })
            Check(visible.Contains(marker, StringComparison.Ordinal), marker);
        foreach (var marker in new[] { "INTERNO", "galeria.invalid", "<p>", "<script", "&amp;" })
            Check(!visible.Contains(marker, StringComparison.Ordinal), marker);
        Check(visible.Contains('\n'), "límites de párrafo");
        using var odd = Text("html", "<p>Primero <b>visible<p>después<script>SECCION_INTERNA");
        var readable = SafeContent.ReadText(odd);
        Check(readable.Contains("Primero") && readable.Contains("después") && !readable.Contains("INTERNA"), "HTML incompleto");
    }

    private static void Original()
    {
        static string Read(string mime) => SafeContent.ReadOriginal(Encoding.UTF8.GetBytes(mime), default);
        const string plain = "Content-Type: text/plain; charset=utf-8\r\n\r\n";
        const string multipart = "Content-Type: multipart/mixed; boundary=sample\r\n\r\n--sample\r\n";
        Equal("Café", Read("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\nQ2Fmw6k="));
        Equal("Texto", Read("Content-Type: text/html\r\n\r\n<p>Texto</p><script>hidden</script><img src='https://example.invalid/track'>").Trim());
        foreach (var part in new[] { "Content-Type: text/plain; name=file.txt", "Content-Type: text/calendar",
            "Content-Type: text/html\r\nContent-Disposition: attachment", "Content-Type: text/plain\r\nContent-Disposition: inline; filename=x",
            "Content-Type: message/rfc822", "Content-Type: image/jpeg", "Content-Type: text/plain\r\nContent-Type: text/html" })
            Equal("", Read(multipart + plain + "First\r\n--sample\r\n" + part + "\r\n\r\n" + plain + "Hidden\r\n--sample--\r\n"));
        Equal("", Read(plain + new string('a', 512 * 1024 + 1)));
        Equal(100_000, Read(plain + new string('a', 512 * 1024)).Length);
        Throws<InvalidDataException>(() => SafeContent.ReadOriginal(new byte[1024 * 1024 + 1], default));
        Throws<OperationCanceledException>(() => SafeContent.ReadOriginal([], new CancellationToken(true)));
    }

    private static void ReadingView()
    {
        string query = new('b', 256);
        string message = $"Aviso de diciembre\r\n\r\nMás información:\nhttps://site.invalid/notice <https://redirect.invalid/go?id={query}>\n🍋 Fin";
        var parts = ReadingText.Format(message, "Aviso de diciembre");
        Equal(2, parts.Count(p => p.Style == ReadingText.Style.Heading));
        Equal("https://site.invalid/notice", parts.Single(p => p.Style == ReadingText.Style.Address).Text);
        Equal("https://redirect.invalid/go…", parts.Single(p => p.Style == ReadingText.Style.Shortened).Text);
        Equal(message.Replace("?id=" + query, "…"), string.Concat(parts.Select(p => p.Text)));
        foreach (string literal in new[] { "<script>texto</script>", "https://user@site.invalid/" + query,
            "Cuenta <test@example.org>", "http://", "javascript:alert(1)", "Texto con 2 < 3 y 🍋" })
            Equal(literal, string.Concat(ReadingText.Format(literal, "Title").Select(p => p.Text)));
        var many = string.Concat(Enumerable.Repeat("https://example.invalid/\n", 3000));
        var bounded = ReadingText.Format(many, "Title");
        Check(bounded.Count <= 258, "cantidad acotada de estilos");
        Equal(many, string.Concat(bounded.Select(p => p.Text)));
    }

    private static void BodiesOnly()
    {
        using var file = (TextPart)Parse("Content-Type: text/plain\r\nContent-Disposition: attachment; filename=nota.txt", "Contenido adjunto");
        using var named = (TextPart)Parse("Content-Type: text/plain; name=nota.txt", "Contenido con nombre");
        using var notBody = Text("calendar", "Calendario");
        using var html = Text("html", "<p>Vista</p>");
        foreach (var part in new[] { file, named, notBody })
            Equal(string.Empty, SafeContent.ReadText(part));
        Equal("Vista", SafeContent.ReadPreferredText(file, html));
        using var missing = new TextPart("plain") { Content = null };
        Equal(string.Empty, SafeContent.ReadText(missing));
    }

    private static void BodyLimits()
    {
        const int cap = 100_000, mib = 1 << 20;
        foreach (var subtype in new[] { "plain", "html" })
        {
            using var exact = Text(subtype, new string('x', cap));
            Equal(cap, SafeContent.ReadText(exact).Length);
            using var big = Text(subtype, new string('x', cap + 1));
            Equal(new string('x', cap), SafeContent.ReadText(big));
            using var scalar = Text(subtype, new string('x', cap - 1) + "🍋fin");
            Equal(new string('x', cap - 1), SafeContent.ReadText(scalar));
        }
        using var fits = Text("plain", new string('z', mib));
        Equal(cap, SafeContent.ReadText(fits).Length);
        using var tooBig = Text("plain", new string('z', mib + 1));
        Throws<InvalidDataException>(() => SafeContent.ReadText(tooBig));
        // An oversized transfer cannot become eligible merely because it decodes to a small body.
        using var encoded = Parse("Content-Type: text/plain\r\nContent-Transfer-Encoding: base64",
            new string(' ', mib) + "eA==");
        Throws<InvalidDataException>(() => SafeContent.ReadText((TextPart)encoded));
    }

    private static void Names()
    {
        const string leaf = "Limón 🍋.txt";
        foreach (var suggested in new[] { leaf, "../" + leaf, @"C:\tmp\" + leaf, @"tmp\uno/" + leaf,
            @"Z:" + leaf, "../\u202E" + leaf + ".. ", ". .\u00a0." + leaf + ". \u00a0." })
            Equal(leaf, SafeContent.SafeFileName(suggested));
        foreach (var suggested in new string?[] { null, "", "   ", ".", "..", "...", "dir/", @"tmp\", "\u200e\r\n" })
            Equal("adjunto", SafeContent.SafeFileName(suggested));
        foreach (var reserved in new[] { "CON", "pRn.txt", "LPT1.csv", "COM9", "NUL.note", "aux .log", "ConIn$.txt", "COM¹.bin", "lpt²" })
            Equal("_" + reserved, SafeContent.SafeFileName(reserved));
        Equal("COM10.txt", SafeContent.SafeFileName("COM10.txt"));
        Equal("aBz.txt", SafeContent.SafeFileName("aB:*?|<" + '\u0000' + "\u0085\u061c\u2067" + "z.txt"));
        var longUnicode = SafeContent.SafeFileName(string.Concat(Enumerable.Repeat("🍋界", 200)));
        Check(Encoding.UTF8.GetByteCount(longUnicode) <= 255 && !longUnicode.Contains('\ufffd'), "nombre UTF-8 válido y portable");
        Equal(longUnicode, SafeContent.SafeFileName(longUnicode));
    }

    private static void Catalog()
    {
        var root = new BodyPartMultipart(new ContentType("multipart", "mixed"), "");
        root.BodyParts.Add(new BodyPartText(new ContentType("text", "plain"), "1"));
        var nested = new BodyPartMultipart(new ContentType("multipart", "mixed"), "2");
        nested.BodyParts.Add(new BodyPartBasic(new ContentType("application", "octet-stream"), "2.1") {
            ContentDisposition = new ContentDisposition("attachment") { FileName = @"C:\docs\informe.txt" }, Octets = 16
        });
        root.BodyParts.Add(nested);
        var items = AttachmentCatalog.FromSummary(new MessageSummary(0) { Body = root }).ToArray();
        Equal(1, items.Length);
        Equal(new AttachmentInfo("2.1", "informe.txt", "application/octet-stream", 16), items[0]);
        Equal(0, AttachmentCatalog.FromSummary(new MessageSummary(0)).Count());
    }

    private static async Task Attachments()
    {
        var bytes = new byte[] { 0, 1, 2, 127, 128, 254, 255 };
        using var parsed = Parse("Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=test.bin\r\nContent-Transfer-Encoding: base64",
            Convert.ToBase64String(bytes));
        using var destination = new MemoryStream();
        destination.WriteByte(42);
        Equal((long)bytes.Length, await SafeContent.CopyAttachmentAsync(parsed, destination, bytes.Length, default));
        Check(destination.ToArray().SequenceEqual(new byte[] { 42 }.Concat(bytes)), "bytes decodificados exactos");
        destination.WriteByte(11);
        // A non-seekable destination with prior data cannot be 'rolled back': it must never be touched.
        using var log = new WriteLog();
        log.Data.WriteByte(99);
        await ThrowsAsync<InvalidDataException>(() => SafeContent.CopyAttachmentAsync(parsed, log, bytes.Length - 1, default));
        Equal(0, log.Writes);
        Check(log.Data.ToArray().SequenceEqual(new byte[] { 99 }) && !log.Closed, "se preserva el destino");
        await ThrowsAsync<ArgumentOutOfRangeException>(() => SafeContent.CopyAttachmentAsync(parsed, log, -1, default));
        using var empty = Parse("Content-Type: application/octet-stream", "");
        Equal(0L, await SafeContent.CopyAttachmentAsync(empty, log, 0, default));
        Equal(0, log.Writes);
        Equal((long)bytes.Length, await SafeContent.CopyAttachmentAsync(parsed, log, long.MaxValue, default));
        Check(!log.Closed, "el llamador conserva el stream");
        using var large = Parse("Content-Type: application/octet-stream", new string('a', 65_537));
        using var untouched = new WriteLog();
        await ThrowsAsync<InvalidDataException>(() => SafeContent.CopyAttachmentAsync(large, untouched, 65_536, default));
        Equal(0, untouched.Writes);
        using var noContent = new MimePart("application", "octet-stream") { Content = null };
        Equal(0L, await SafeContent.CopyAttachmentAsync(noContent, untouched, 10, default));
        Equal(0, untouched.Writes);
    }

    private static async Task Cancellation()
    {
        using var token = new CancellationTokenSource();
        using var input = new CancelOnRead(new byte[48_000], token);
        using var part = new MimePart("application", "octet-stream") { Content = new MimeContent(input) };
        using var dest = new WriteLog();
        await ThrowsAsync<OperationCanceledException>(() => SafeContent.CopyAttachmentAsync(part, dest, 48_000, new CancellationToken(true)));
        Equal(0, input.Reads);
        await ThrowsAsync<OperationCanceledException>(() => SafeContent.CopyAttachmentAsync(part, dest, 48_000, token.Token));
        Check(input.Reads > 0 && dest.Writes == 0 && !dest.Closed, "cancelación durante decodificación");
        using var second = new CancellationTokenSource();
        using var large = Parse("Content-Type: application/octet-stream", new string('x', 48_000));
        using var slow = new WriteLog { AfterWrite = second.Cancel };
        await ThrowsAsync<OperationCanceledException>(() => SafeContent.CopyAttachmentAsync(large, slow, 48_000, second.Token));
        Check(slow.Writes == 1 && slow.Data.Length is > 0 and < 48_000 && !slow.Closed, "cancelación durante escritura");
    }

    private sealed class CancelOnRead(byte[] bytes, CancellationTokenSource cancel) : MemoryStream(bytes)
    {
        public int Reads { get; private set; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Reads++;
            var read = base.ReadAsync(buffer, offset, count, ct);
            cancel.Cancel();
            return read;
        }
    }

    private sealed class WriteLog : Stream
    {
        public MemoryStream Data { get; } = new();
        public Action? AfterWrite { get; init; }
        public int Writes { get; private set; }
        public bool Closed { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !Closed;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int n) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] data, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Data.Write(bytes.Span);
            Writes++;
            AfterWrite?.Invoke();
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Closed = true; Data.Dispose(); }
            base.Dispose(disposing);
        }
    }

    public static async Task Main()
    {
        foreach (var (name, run) in new (string, Action)[] {
            ("MIME y preferencia de texto", PlainAndPreference), ("HTML inerte y mal formado", HtmlAndMalformed),
            ("original MIME, adjuntos inesperados, límites y cancelación", Original),
            ("vista de lectura, títulos y enlaces largos", ReadingView),
            ("exclusión de adjuntos", BodiesOnly), ("límites del cuerpo", BodyLimits), ("nombres portables", Names),
            ("metadatos BODYSTRUCTURE", Catalog) })
        {
            run();
            Console.WriteLine("PASS " + name);
        }
        await Attachments();
        Console.WriteLine("PASS copia decodificada, límites y propiedad del destino");
        await Cancellation();
        Console.WriteLine("PASS cancelación previa, durante lectura y durante escritura");
    }
}
