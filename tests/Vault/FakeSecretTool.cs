internal static class FakeSecretTool
{
    internal static async Task<int> RunAsync(string[] args)
    {
        // This fake never opens a bus, keyring or network connection.
        if (!File.Exists(".fixture") || File.ReadAllText(".fixture") != "vault-fake-only") return 80;
        if (args.Length == 0) return 81;
        var verb = args[0];
        var index = verb == "store" ? 2 : 1;
        if (verb is not ("store" or "lookup" or "clear") || args.Length != index + 4 ||
            (verb == "store" && args[1] != "--label=Bundle Mail") ||
            args[index] != "application" || args[index + 1] != "MultiMail" ||
            args[index + 2] != "account" || !Guid.TryParseExact(args[index + 3], "D", out var id) ||
            id.ToString("D") != args[index + 3]) return 82;

        var mode = Environment.GetEnvironmentVariable("VAULT_FIXTURE_MODE");
        if (mode == "hang")
        {
            File.WriteAllText($"ready-{Environment.ProcessId}", "");
            await Task.Delay(TimeSpan.FromSeconds(25)); // Fail safe even when testing broken cleanup.
            return 84;
        }
        if (mode == "error")
        {
            Console.Error.Write("private fixture data");
            Console.Write("private fixture data");
            return 23;
        }
        if (mode == "flood")
        {
            var noise = new byte[256 * 1024];
            await Console.OpenStandardError().WriteAsync(noise);
            if (verb != "lookup") await Console.OpenStandardOutput().WriteAsync(noise);
        }

        var key = id.ToString("D") + ".fixture";
        using var input = Console.OpenStandardInput();
        if (verb == "store")
        {
            await using var file = File.Create(key);
            await input.CopyToAsync(file);
            return 0;
        }
        if (input.ReadByte() != -1) return 83;
        if (!File.Exists(key)) return 1;
        if (verb == "clear") File.Delete(key);
        else await Console.OpenStandardOutput().WriteAsync(await File.ReadAllBytesAsync(key));
        return 0;
    }
}
