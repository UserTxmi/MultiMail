using System.Globalization;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace MailFolders.Tests;

// A deterministic, preauthenticated IMAP dialogue in memory. No socket, credentials or provider.
internal sealed class FolderSession : IDisposable
{
    internal readonly ImapClient Client = new();
    internal readonly Transcript Wire = new();
    internal async Task ConnectAsync() =>
        await Client.ConnectAsync(Wire, "fixture.invalid", 143, SecureSocketOptions.None);
    internal async Task<IMailFolder> SelectAsync(FolderAccess access = FolderAccess.ReadOnly)
    {
        await ConnectAsync();
        var folder = Client.Inbox;
        await folder.OpenAsync(access);
        return folder;
    }
    public void Dispose()
    {
        Client.Dispose();
        Wire.Dispose();
    }
}

internal sealed class Transcript : Stream
{
    private const string Capabilities = "IMAP4rev1 NAMESPACE SPECIAL-USE LIST-EXTENDED";
    private readonly Queue<byte> replies = new();
    private readonly StringBuilder command = new();
    internal uint[] Uids = [2, 5, 8, 17, 32];
    internal uint? Validity = 42;
    internal uint? UidNext = 33;
    internal uint? ChangeValidity;
    internal bool ExtraSummary;
    internal bool UnselectableInbox;
    internal Action? OnFetch;
    internal readonly List<string> Fetches = new();

    internal Transcript() => Reply("* PREAUTH [CAPABILITY " + Capabilities + "] local fixture");

    private void Reply(string line)
    {
        foreach (byte b in Encoding.ASCII.GetBytes(line + "\r\n")) replies.Enqueue(b);
    }

    private static readonly (string Name, string Flags)[] Folders =
    [
        ("INBOX", @"\Inbox"), ("Enviados/&ZeVnLIqe-", @"\Sent"), ("Papeles", @"\Trash"),
        ("Trash", ""), ("trash", ""), ("Container", @"\Noselect"), ("Gone", @"\NonExistent"),
        ("Conflicting", @"\Archive \Junk"), ("DraftBox", @"\Drafts"), ("Historical", @"\Archive"), ("SpamBox", @"\Junk")
    ];

    private void Respond(string line)
    {
        int space = line.IndexOf(' ');
        string tag = line[..space], cmd = line[(space + 1)..];
        if (cmd == "CAPABILITY") Reply("* CAPABILITY " + Capabilities);
        else if (cmd == "NAMESPACE") Reply("* NAMESPACE ((\"\" \"/\")) NIL ((\"Shared/\" \"/\"))");
        else if (cmd.StartsWith("LIST ", StringComparison.Ordinal))
        {
            if (cmd.Contains("Shared/", StringComparison.Ordinal))
                List("Shared/Team", "");
            else if (cmd.Contains('*') || cmd.Contains('%'))
                foreach (var (name, flags) in Folders) List(name, flags);
            else if (cmd.EndsWith("\"\" \"\"", StringComparison.Ordinal)) List("", @"\Noselect");
            else
                foreach (var (name, flags) in Folders)
                    if (cmd.Contains(name, StringComparison.OrdinalIgnoreCase)) List(name, flags);
        }
        else if (cmd.StartsWith("EXAMINE ", StringComparison.Ordinal) || cmd.StartsWith("SELECT ", StringComparison.Ordinal))
        {
            Reply(@"* FLAGS (\Seen)");
            Reply($"* {Uids.Length} EXISTS");
            Reply("* 0 RECENT");
            if (Validity is uint validity) Reply($"* OK [UIDVALIDITY {validity}] fixture");
            if (UidNext is uint next) Reply($"* OK [UIDNEXT {next}] fixture");
            Reply(tag + (cmd.StartsWith("EXAMINE ") ? " OK [READ-ONLY]" : " OK [READ-WRITE]") + " selected");
            return;
        }
        else if (cmd.StartsWith("FETCH ", StringComparison.Ordinal) || cmd.StartsWith("UID FETCH ", StringComparison.Ordinal))
        {
            bool byUid = cmd.StartsWith("UID ");
            string[] pieces = cmd[(byUid ? 10 : 6)..].Split(' ', 2);
            string[] bounds = pieces[0].Split(':');
            uint first = uint.Parse(bounds[0], CultureInfo.InvariantCulture);
            uint last = uint.Parse(bounds[^1], CultureInfo.InvariantCulture);
            var fields = pieces[1].Trim('(', ')').Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (first == 0 || first > last || !fields.SetEquals(["UID", "FLAGS", "ENVELOPE", "INTERNALDATE"]))
                throw new InvalidOperationException("Unexpected range or non-header FETCH: " + cmd);
            Fetches.Add((byUid ? "UID " : "") + $"{first}:{last}");
            for (int i = 0; i < Uids.Length; i++)
            {
                uint key = byUid ? Uids[i] : (uint)i + 1;
                if (key >= first && key <= last || ExtraSummary && i == 0) Summary(i + 1, Uids[i]);
            }
            if (ChangeValidity is uint fresh) Reply($"* OK [UIDVALIDITY {fresh}] mailbox replaced");
            OnFetch?.Invoke();
        }
        else if (cmd == "LOGOUT") Reply("* BYE closing");
        else throw new InvalidOperationException("Unexpected fixture command: " + cmd);
        Reply(tag + " OK completed");
    }

    private void List(string name, string flags)
    {
        if (UnselectableInbox && name == "INBOX") flags = @"\Noselect";
        Reply($"* LIST ({flags}) \"/\" \"{name}\"");
    }

    private void Summary(int sequence, uint uid)
    {
        const string from = "((\"Fixture\" NIL \"sender\" \"example.invalid\"))";
        string env = $"(\"Sun, 20 Dec 2026 10:00:00 +0000\" \"Header {uid}\" {from} NIL NIL NIL NIL NIL NIL NIL)";
        string flags = uid % 2 == 0 ? @"\Seen" : "";
        Reply($"* {sequence} FETCH (UID {uid} FLAGS ({flags}) INTERNALDATE \"20-Dec-2026 10:00:00 +0000\" ENVELOPE {env})");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        int n = Math.Min(buffer.Length, replies.Count);
        for (int i = 0; i < n; i++) buffer[i] = replies.Dequeue();
        return n;
    }
    public override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Read(b, o, n));
    }
    public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(b.Span));
    }
    public override void Write(byte[] b, int o, int n) => Write(b.AsSpan(o, n));
    public override void Write(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b == '\r') continue;
            if (b != '\n') { command.Append((char)b); continue; }
            string line = command.ToString();
            command.Clear();
            Respond(line);
        }
    }
    public override Task WriteAsync(byte[] b, int o, int n, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Write(b, o, n);
        return Task.CompletedTask;
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Write(b.Span);
        return ValueTask.CompletedTask;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long off, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long length) => throw new NotSupportedException();
    public override void Flush() { }
}
