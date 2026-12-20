namespace MultiMail.Lab;

// Discrete-event model, in seconds. No network or wall-clock timers.
internal static class Schedule
{
    private sealed record Job(int Account, int Group, double Due, double Service);

    public static void Simulate(int count, int slow, int seconds, int groups)
    {
        const int period = 240, rounds = 15, workers = 6, perGroup = 3;
        var available = new double[workers];
        var providers = Enumerable.Range(0, groups).Select(_ => new double[perGroup]).ToArray();
        var jobs = new List<Job>();
        for (var round = 0; round < rounds; round++)
            for (var i = 0; i < count; i++)
                jobs.Add(new(i, i % groups, period * (round + i / (double)count), i < slow ? seconds : 1));

        var previous = new double[count];
        var gaps = new List<double>();
        double maxDelay = 0;
        while (jobs.Count > 0)
        {
            var worker = Array.IndexOf(available, available.Min());
            double Start(Job j) => Math.Max(Math.Max(j.Due, previous[j.Account]),
                Math.Max(available[worker], providers[j.Group].Min()));
            // A saturated provider must not occupy a worker while waiting for its slot.
            var job = jobs.MinBy(Start)!;
            jobs.Remove(job);
            var slots = providers[job.Group];
            var slot = Array.IndexOf(slots, slots.Min());
            var end = Start(job) + job.Service;
            if (previous[job.Account] > 0) gaps.Add(end - previous[job.Account]);
            previous[job.Account] = slots[slot] = available[worker] = end;
            maxDelay = Math.Max(maxDelay, end - job.Due);
        }
        gaps.Sort();
        Console.WriteLine($"Simulación | buzones: {count}, grupos: {groups}, lentos: {slow} ({seconds} s) | intervalo p95 {gaps[(int)Math.Ceiling(.95*gaps.Count)-1]:F1} s | demora máxima desde turno {maxDelay:F1} s");
        if (gaps.Count != (rounds-1)*count || (slow == 0 && maxDelay > 1.01))
            throw new InvalidOperationException("Planificación incorrecta");
    }
}
