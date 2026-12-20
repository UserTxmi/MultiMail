namespace MultiMail;

internal sealed partial class MainWindow
{
    // Local-only preview. No sample account is registered with the scheduler or vault.
    private void LoadSamples()
    {
        string[] aliases = ["personal", "estudio", "proyectos", "equipo", "compras", "viajes", "trabajo", "eventos", "fotos", "cursos", "noticias", "archivo"];
        string[] senders = ["Clara Mendoza", "Estudio Norte", "Tomás Vidal", "Lucía Herrera", "Club de montaña", "Casa del Libro", "Mara Ríos", "Nicolás Santos"];
        string[] subjects = ["Itinerario del fin de semana", "Nueva propuesta de diseño", "Reunión del viernes", "Fotos del viaje al sur", "Próximas salidas de otoño", "Llegó tu pedido", "Notas de la presentación", "Presupuesto actualizado"];
        var now = DateTimeOffset.Now;
        samples = aliases.Select((name, i) => new Account(new Guid(i, 0, 0, new byte[8]), name + "@example.org", "imap.example.org", 993)).ToArray();
        for (int i = 0; i < samples.Count; i++)
        {
            var a = samples[i];
            cache[a.Id] = Enumerable.Range(0, 8).Select(j => new Letter(a, 1, (uint)j + 1,
                now.AddMinutes(-j * 48 - i * 7 - 3), senders[(i + j) % 8], subjects[(i + j) % 8], j < (3 + 5 * i) % 9)).ToArray();
            states[a.Id] = "Vista previa local · Sin conexión";
        }
    }

    private static string SampleText(Letter letter) => letter.Subject == "Itinerario del fin de semana"
        ? "Hola,\n\nYa tenemos todo listo para la escapada. Salimos el sábado a las 8 desde la plaza y seguimos el sendero hasta la laguna.\n\nSi el tiempo acompaña, podemos quedarnos a ver el atardecer desde el mirador. Llevá algo de abrigo y la cámara.\n\n¡Nos vemos!\nClara"
        : $"Hola,\n\nTe escribo por el tema de hoy: {letter.Subject.ToLowerInvariant()}. ¿Podemos revisar los detalles esta tarde?\n\nGracias,\n{letter.Sender}";
}
