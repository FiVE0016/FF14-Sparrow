namespace Sparrow;

internal sealed record Coverage(uint Zone, int Division, string Kind, string Reason, string Key, uint Airship, float Ratio)
{
    internal const string Header = "scope,total,ok,missing,disconnected,search,build,invalid,over3x,maximumRatio,previousOk,gained,lost";

    // This CSV has no quoted text. Require an exact match on territory,
    // sample kind, division, both source identifiers and all six coordinates.
    internal static Dictionary<string, bool> Load(string path)
    {
        using var input = File.OpenText(path);
        if (input.ReadLine()?.StartsWith("zone,kind,division,from,to,startX,startY,startZ,endX,endY,endZ,line,reason,",
            StringComparison.Ordinal) != true) throw new InvalidDataException("Unexpected baseline header");
        Dictionary<string, bool> rows = [];
        while (input.ReadLine() is { } line)
        {
            var parts = line.Split(',');
            if (parts.Length < 13 || parts[12] == "data" ||
                !rows.TryAdd(string.Join(',', parts, 0, 11), parts[12] == "ok"))
                throw new InvalidDataException("Invalid or duplicate baseline case");
        }
        return rows;
    }

    internal static bool Summarize(List<Coverage> cases, Dictionary<string, bool>? baseline, StreamWriter? output)
    {
        if (baseline != null && (cases.Count != baseline.Count || cases.Any(c => !baseline.ContainsKey(c.Key))))
            throw new InvalidDataException("Baseline case set differs. Check territory, sampling and game version.");
        var lost = Write("all", cases);
        if (cases.Any(c => c.Kind.StartsWith("random-", StringComparison.Ordinal)))
        {
            Write("original", cases.Where(c => !c.Kind.StartsWith("random-", StringComparison.Ordinal)).ToArray());
            Write("random", cases.Where(c => c.Kind.StartsWith("random-", StringComparison.Ordinal)).ToArray());
        }
        // These overlap the totals above. Airship landings are still ordinary
        // test cases and must not be dropped from coverage or baseline comparisons.
        Write("airship", cases.Where(c => c.Airship != 0).ToArray());
        Write("other", cases.Where(c => c.Airship == 0).ToArray());
        foreach (var row in cases.GroupBy(c => c.Kind))
            Write(row.Key, row.ToArray());
        foreach (var area in cases.GroupBy(c => (c.Zone, c.Division)))
            Write($"{area.Key.Zone}/{area.Key.Division}", area.ToArray(), false);
        return lost > 0;

        int Write(string label, IReadOnlyCollection<Coverage> rows, bool print = true)
        {
            int ok = rows.Count(c => c.Reason == "ok");
            int missing = rows.Count(c => c.Reason is "no-start" or "no-goal" or "no-both");
            int split = rows.Count(c => c.Reason == "disconnected");
            int search = rows.Count(c => c.Reason == "search");
            int build = rows.Count(c => c.Reason == "build");
            int invalid = rows.Count - ok - missing - split - search - build;
            int before = rows.Count(c => baseline?[c.Key] == true);
            int gained = rows.Count(c => baseline?[c.Key] == false && c.Reason == "ok");
            int lost = rows.Count(c => baseline?[c.Key] == true && c.Reason != "ok");
            var changes = baseline == null ? ",," : $"{before},{gained},{lost}";
            int over = rows.Count(c => c.Reason == "ok" && c.Ratio > 3);
            float max = rows.Where(c => c.Reason == "ok").Select(c => c.Ratio).DefaultIfEmpty().Max();
            output?.WriteLine($"{label},{rows.Count},{ok},{missing},{split},{search},{build},{invalid},{over},{max:F3},{changes}");
            if (print && rows.Count > 0)
                Console.WriteLine($"{label} ok={ok}/{rows.Count} over3x={over} maximum={max:F3}" +
                    (baseline == null ? "" : $" before={before} gained={gained} lost={lost}"));
            return lost;
        }
    }
}
