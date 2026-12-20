using MultiMail.Core;

namespace MultiMail.Lab;

internal sealed class Sample : IDisposable
{
    public const int PerAccount = 500;
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("multimail-demo-");
    private string FileName => Path.Combine(temp.FullName, "demo.db");
    public long Bytes => temp.GetFiles().Sum(f => f.Length);
    public Inbox Data { get; }
    public int Accounts { get; }

    public Sample(int accounts)
    {
        Accounts = accounts;
        using (var seed = new Inbox(FileName))
            for (var first = 1; first <= accounts; first += 5)
                seed.Insert(Enumerable.Range(first, Math.Min(5, accounts - first + 1)).SelectMany(Messages));
        Data = new Inbox(FileName);
    }

    public static string Address(int account) => $"cuenta{account:000}@example.org";
    private static readonly string[] Senders = ["Biblioteca", "Estudio Sur", "Club de lectura", "Tienda Central", "Lucía Ramos", "Agenda"];
    private static readonly string[] Titles = ["Está disponible tu reserva", "Nueva propuesta para revisar", "La lectura de este mes", "Confirmación de pedido", "Fotos del viaje", "Recordatorio de la reunión"];

    private static IEnumerable<Header> Messages(int account)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (int i = 0; i < PerAccount; i++)
        {
            var k = (account + 5 * i) % Senders.Length;
            yield return new(new(account, $"INBOX:1:{PerAccount-i}"), now - 21600L*i - 60*account,
                Senders[k], $"{Titles[k]} · {account:000}-{PerAccount-i:000}", (i + account) % 3 == 1);
        }
    }

    public void Dispose()
    {
        Data.Dispose();
        temp.Delete(true);
    }
}
