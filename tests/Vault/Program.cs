using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MultiMail.Core.Accounts;

internal static class Program
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--isolated-fake", ..])
            return await FakeSecretTool.RunAsync(args[1..]);
        if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("Linux required."); return 1; }

        var root = Directory.CreateTempSubdirectory("multimail-vault-").FullName;
        try
        {
            // Also isolate the driver's session: an accidental bus lookup cannot use the desktop.
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=" + Path.Combine(root, "no-bus"));
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", root);
            Environment.SetEnvironmentVariable("DISPLAY", null);
            File.WriteAllText(Path.Combine(root, ".fixture"), "vault-fake-only");
            Console.WriteLine($"Assembly under test: {typeof(SecretToolVault).Assembly.GetName().Name}");
            var f = new Fixture(root);
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var vault = f.Create();
            var cases = new (string Name, Func<Task> Test)[]
            {
                ("public API and fixed executable", () =>
                {
                    Check(typeof(SecretToolVault).IsSealed && typeof(SecretToolVault).GetConstructors()
                        is [var c] && c.GetParameters().Length == 0);
                    _ = new SecretToolVault(); // Construction only. Never run the installed tool.
                    return Task.CompletedTask;
                }),
                ("exact UTF-8 stdin/stdout, two accounts, update and delete", async () =>
                {
                    string one = "  fictitious ' $ ; 🍋 " + Guid.NewGuid().ToString("N") + "  ";
                    const string two = "   ";
                    await vault.StoreAsync(a, one, None);
                    Check(File.ReadAllBytes(f.Payload(a)).SequenceEqual(Encoding.UTF8.GetBytes(one)));
                    await vault.StoreAsync(b, two, None);
                    Check(await vault.ReadAsync(a, None) == one && await vault.ReadAsync(b, None) == two);
                    const string updated = "\uFEFFdémo\t ";
                    await vault.StoreAsync(a, updated, None);
                    Check(await vault.ReadAsync(a, None) == updated);
                    await vault.DeleteAsync(a, None);
                    await ExpectFailure(() => vault.ReadAsync(a, None));
                    Check(await vault.ReadAsync(b, None) == two);
                }),
                ("8192 UTF-8 bytes intact; oversized input rejected before launch", async () =>
                {
                    var limit = string.Concat(Enumerable.Repeat("🍋", 2048));
                    await vault.StoreAsync(a, limit, None);
                    Check(await vault.ReadAsync(a, None) == limit);
                    var before = f.Starts;
                    await ExpectFailure(() => vault.StoreAsync(a, limit + " ", None));
                    await ExpectFailure(() => vault.StoreAsync(a, new string('a', 8193), None));
                    Check(f.Starts == before && await vault.ReadAsync(a, None) == limit);
                    await vault.DeleteAsync(a, None);
                }),
                ("reject invalid stores before starting any child", async () =>
                {
                    var before = f.Starts;
                    foreach (var bad in new[] { null!, "", "a\rb", "a\nb", "a\0b", "\uD800" })
                        await ExpectFailure(() => vault.StoreAsync(a, bad, None));
                    Check(before == f.Starts);
                }),
                ("reject missing, empty, controls and malformed UTF-8 on lookup", async () =>
                {
                    await ExpectFailure(() => vault.ReadAsync(a, None));
                    foreach (var bytes in new[] { Array.Empty<byte>(), "x\r"u8.ToArray(), "x\n"u8.ToArray(),
                                 "x\0y"u8.ToArray(), new byte[] { 0xc3, 0x28 } })
                    {
                        File.WriteAllBytes(f.Payload(a), bytes);
                        await ExpectFailure(() => vault.ReadAsync(a, None));
                    }
                }),
                ("nonzero exits and unavailable tool have one sanitized error", async () =>
                {
                    f.Mode = "error";
                    using var sink = new StringWriter();
                    var stdout = Console.Out;
                    var stderr = Console.Error;
                    try
                    {
                        Console.SetOut(sink);
                        Console.SetError(sink);
                        var error = await ExpectFailure(() => vault.StoreAsync(a, "private fixture data", None));
                        Check(!error.ToString().Contains("private fixture data", StringComparison.Ordinal));
                        foreach (var operation in new Func<Task>[] {
                                     () => vault.ReadAsync(b, None), () => vault.DeleteAsync(b, None) })
                            Check((await ExpectFailure(operation)).Message == error.Message);
                        f.Mode = "missing-binary";
                        Check((await ExpectFailure(() => vault.ReadAsync(b, None))).Message == error.Message);
                    }
                    finally { Console.SetOut(stdout); Console.SetError(stderr); f.Mode = ""; }
                    Check(sink.ToString().Length == 0);
                }),
                ("drain full pipes concurrently", async () =>
                {
                    f.Mode = "flood";
                    var longValue = new string('v', 8192);
                    await vault.StoreAsync(a, longValue, None);
                    Check(await vault.ReadAsync(a, None) == longValue);
                    await vault.DeleteAsync(a, None);
                    f.Mode = "";
                }),
                ("pre-cancel never starts a child", async () =>
                {
                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    var before = f.Starts;
                    await ExpectCanceled(() => vault.ReadAsync(b, cts.Token), cts.Token);
                    Check(f.Starts == before);
                }),
                ("cancel a pending store and terminate the child", async () =>
                {
                    using var cts = new CancellationTokenSource();
                    f.Mode = "hang";
                    var pending = vault.StoreAsync(a, new string('x', 8192), cts.Token);
                    var pid = f.LastPid;
                    await WaitReady(root, pid);
                    cts.Cancel();
                    await ExpectCanceled(() => pending.WaitAsync(TimeSpan.FromSeconds(6)), cts.Token);
                    Check(Gone(pid));
                    f.Mode = "";
                }),
                ("timeout terminates a waiting reader and fails closed", async () =>
                {
                    f.Mode = "hang";
                    var timed = f.Create(TimeSpan.FromSeconds(2));
                    var pending = timed.ReadAsync(b, None);
                    var pid = f.LastPid;
                    await WaitReady(root, pid);
                    await ExpectFailure(() => pending.WaitAsync(TimeSpan.FromSeconds(8)));
                    Check(Gone(pid));
                    f.Mode = "";
                })
            };
            foreach (var (name, test) in cases)
            {
                try { await test(); Console.WriteLine($"PASS: {name}"); }
                catch (Exception) { Console.Error.WriteLine($"FAIL: {name}"); return 1; }
            }
            Console.WriteLine($"{cases.Length}/{cases.Length} groups passed (fake process only).");
            return 0;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<InvalidOperationException> ExpectFailure(Func<Task> work)
    {
        try { await work(); }
        catch (InvalidOperationException e) when (e.GetType() == typeof(InvalidOperationException) &&
            e.InnerException is null && e.Message == "The secret service operation could not be completed.")
        { return e; }
        throw new Exception("Expected a generic failure.");
    }

    private static async Task ExpectCanceled(Func<Task> work, CancellationToken token)
    {
        try { await work(); }
        catch (OperationCanceledException e) when (e.CancellationToken == token) { return; }
        throw new Exception("Expected caller cancellation.");
    }

    private static async Task WaitReady(string root, int pid)
    {
        var start = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(root, $"ready-{pid}")))
        {
            if (start.Elapsed > TimeSpan.FromSeconds(6)) throw new Exception("Fake did not become ready.");
            await Task.Delay(10);
        }
    }

    private static bool Gone(int pid)
    {
        try { using var child = Process.GetProcessById(pid); return child.HasExited; }
        catch (ArgumentException) { return true; }
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Check failed.");
    }

    private sealed class Fixture(string root)
    {
        public string Mode { get; set; } = "";
        public int Starts { get; private set; }
        public int LastPid { get; private set; }
        public string Payload(Guid id) => Path.Combine(root, id.ToString("D") + ".fixture");

        public SecretToolVault Create(TimeSpan? timeout = null)
        {
            // Substitute only the child launcher; both standalone and built-Core runs use the
            // same public methods without an executable override or a friend assembly.
            var ctor = typeof(SecretToolVault).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(Func<ProcessStartInfo, Process>), typeof(TimeSpan)], null)
                ?? throw new Exception("Missing launcher seam.");
            return (SecretToolVault)ctor.Invoke([new Func<ProcessStartInfo, Process?>(Start),
                timeout ?? TimeSpan.FromSeconds(15)]);
        }

        private Process? Start(ProcessStartInfo info)
        {
            Check(info.FileName == "/usr/bin/secret-tool" && !info.UseShellExecute &&
                info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError &&
                info.Arguments == "");
            Starts++;
            // No invocation can reach secret-tool, even if installed. Launch only this test
            // executable, with an empty inherited environment and a private working directory.
            string self = Environment.ProcessPath ?? throw new Exception("No executable path.");
            info.FileName = Mode == "missing-binary" ? Path.Combine(root, "does-not-exist") : self;
            info.WorkingDirectory = root;
            info.ArgumentList.Insert(0, "--isolated-fake");
            if (Path.GetFileName(self) == "dotnet")
                info.ArgumentList.Insert(0, typeof(Program).Assembly.Location);
            info.Environment.Clear();
            info.Environment["DOTNET_ROOT"] =
                new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent!.Parent!.Parent!.FullName;
            info.Environment["HOME"] = root;
            info.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + Path.Combine(root, "no-bus");
            info.Environment["VAULT_FIXTURE_MODE"] = Mode;
            var child = Process.Start(info);
            LastPid = child!.Id;
            return child;
        }
    }
}
