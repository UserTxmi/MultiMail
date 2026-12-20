using System.Diagnostics;
using System.Text;

namespace MultiMail.Core.Accounts;

/// <summary>Stores per-account secrets in the current Linux user's Secret Service.</summary>
public sealed class SecretToolVault
{
    private const string ToolPath = "/usr/bin/secret-tool";
    // secret-tool's read_password_stdin buffer is 8192 bytes; do not let it store a prefix.
    private const int MaxStoreUtf8Bytes = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<ProcessStartInfo, Process?> start;
    private readonly TimeSpan timeout;

    public SecretToolVault() : this(Process.Start, TimeSpan.FromSeconds(15)) { }

    // The production constructor never consults PATH or accepts a command override.
    internal SecretToolVault(Func<ProcessStartInfo, Process?> start, TimeSpan timeout)
    {
        this.start = start;
        this.timeout = timeout;
    }

    public Task StoreAsync(Guid id, string secret, CancellationToken ct) =>
        ExecuteAsync("store", id, secret, ct);

    public Task<string> ReadAsync(Guid id, CancellationToken ct) =>
        ExecuteAsync("lookup", id, null, ct);

    public Task DeleteAsync(Guid id, CancellationToken ct) =>
        ExecuteAsync("clear", id, null, ct);

    private static InvalidOperationException Failure() =>
        new("The secret service operation could not be completed.");

    private static bool Valid(string? value) =>
        !string.IsNullOrEmpty(value) && !value.AsSpan().ContainsAny('\r', '\n', '\0');

    private async Task<string> ExecuteAsync(string command, Guid id, string? secret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!OperatingSystem.IsLinux()) throw Failure();
            if (command == "store")
            {
                if (!Valid(secret) || Utf8.GetByteCount(secret!) > MaxStoreUtf8Bytes) throw Failure();
            }

            var info = new ProcessStartInfo(ToolPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8,
                CreateNoWindow = true
            };
            info.ArgumentList.Add(command);
            if (command == "store") info.ArgumentList.Add("--label=Bundle Mail");
            // Existing profiles look up credentials by these stable attributes.
            info.ArgumentList.Add("application");
            info.ArgumentList.Add("MultiMail");
            info.ArgumentList.Add("account");
            info.ArgumentList.Add(id.ToString("D"));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var token = deadline.Token;
            using var child = start(info) ?? throw Failure();
            // Process does not dispose redirected streams once the caller has accessed them.
            using var stdin = child.StandardInput.BaseStream;
            using var stdout = child.StandardOutput.BaseStream;
            using var stderr = child.StandardError.BaseStream;
            Task? exchange = null;
            try
            {
                // Drain both output pipes while feeding stdin; never capture stderr in a diagnostic.
                var output = ReceiveAsync(stdout, command == "lookup", token);
                exchange = Task.WhenAll(output,
                    stderr.CopyToAsync(Stream.Null, token),
                    SendAsync(stdin, secret, token),
                    child.WaitForExitAsync(token));
                await exchange.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (child.ExitCode != 0) throw Failure();
                var value = await output.ConfigureAwait(false);
                if (command == "lookup" && !Valid(value)) throw Failure();
                return value;
            }
            catch
            {
                // Canceling WaitForExitAsync does not terminate the subprocess.
                Terminate(child);
                if (exchange is not null)
                    _ = exchange.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                throw;
            }
        }
        catch (Exception)
        {
            // A child, decoder, or pipe exception can contain sensitive data. Do not retain it.
            ct.ThrowIfCancellationRequested();
            throw Failure();
        }
    }

    private static async Task SendAsync(Stream input, string? secret, CancellationToken token)
    {
        try
        {
            if (secret is not null)
            {
                var bytes = Utf8.GetBytes(secret);
                try { await input.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false); }
                finally { Array.Clear(bytes); }
            }
        }
        finally { input.Close(); } // EOF; no terminator or BOM.
    }

    private static async Task<string> ReceiveAsync(Stream stream, bool readSecret, CancellationToken token)
    {
        if (!readSecret)
        {
            await stream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
            return string.Empty;
        }
        // secret-tool adds a newline only for a TTY. Preserve every redirected UTF-8 character.
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024, leaveOpen: true);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static void Terminate(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (System.ComponentModel.Win32Exception)
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
        }
        catch (InvalidOperationException) { } // May have exited between the check and the signal.
        try { child.WaitForExit(1000); }
        catch (InvalidOperationException) { }
    }
}
