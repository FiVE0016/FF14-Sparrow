using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Lumina;
using Lumina.Data;
using Sparrow;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var path = args.FirstOrDefault(a => !a.StartsWith("--")) ?? Environment.GetEnvironmentVariable("FFXIV_SQPACK")
    ?? throw new ArgumentException("Provide the CN sqpack folder or set FFXIV_SQPACK.");
var dataOnly = args.Contains("--data");
var sample = args.Contains("--sample");
var strict = args.Contains("--strict");
var wanted = args.Where(a => a.StartsWith("--zone=")).SelectMany(a => a[7..].Split(',')).Select(uint.Parse).ToHashSet();
var output = args.SingleOrDefault(a => a.StartsWith("--out="))?[6..];
var randomCount = int.Parse(args.SingleOrDefault(a => a.StartsWith("--random="))?[9..] ?? "0");
if (randomCount is < 0 or > 840) throw new ArgumentException("--random must be 0 to 840 per division");
if (args.Contains("--lines") && (output == null || dataOnly))
    throw new ArgumentException("--lines requires --out=folder and a mesh test");
var reference = args.SingleOrDefault(a => a.StartsWith("--baseline="))?[11..];
if (reference != null && (dataOnly || output != null && Path.GetFullPath(reference)
    .Equals(Path.GetFullPath(Path.Combine(output, "cases.csv")), StringComparison.OrdinalIgnoreCase)))
    throw new ArgumentException("Use a separate baseline cases.csv with full mesh tests.");
var baseline = reference == null ? null : Coverage.Load(reference);
var zones = Area.Residential.Concat(Area.Cities).Concat(Area.Fields).Where(z => wanted.Count == 0 || wanted.Contains(z)).ToArray();
if (wanted.Count > 0 && zones.Length != wanted.Count) throw new ArgumentException("Unknown test territory.");
#if !MESH
if (!dataOnly) throw new ArgumentException("DataOnly builds require --data.");
#endif
if (output != null) Directory.CreateDirectory(output);
using var stream = args.Contains("--lines") ? File.Create(Path.Combine(output!, "lines.json")) : null;
using var lines = stream == null ? null : new Utf8JsonWriter(stream);
lines?.WriteStartArray();
List<(string Csv, Vector3[] Path)> extra = [];
using var cases = Csv("cases", "zone,kind,division,from,to,startX,startY,startZ,endX,endY,endZ,line,reason,nodes,length,ms,firstError,lastError,fromGroup,toGroup,fromCells,toCells,visitedCells,revisits,detour,airship");
using var plots = Csv("plots", "zone,division,plot,streetX,streetY,streetZ,doorX,doorY,doorZ,signX,signY,signZ,nearest");
using var shards = Csv("shards", "zone,division,shard,arrivalX,arrivalY,arrivalZ,objectX,objectY,objectZ");
using var game = new GameData(path, new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
var totals = new List<Coverage>();
var returned = new List<Measurement>();
var failedBuilds = 0;
var loadedPlots = 0;
var loadedShards = 0;
var clock = Stopwatch.StartNew();
foreach (var zone in zones)
{
    string bg;
    Walk[] walks;
    if (Area.Residential.Contains(zone))
    {
        var area = Area.Housing(game, zone);
        bg = area.Bg;
        walks = area.Streets(sample).Concat(area.RandomWalks(randomCount)).ToArray();
        loadedPlots += area.Plots.Length;
        loadedShards += area.Shards.Length;
        foreach (var p in area.Plots)
            plots?.WriteLine($"{zone},{p.Division},{p.Id},{XYZ(p.Street)},{XYZ(p.Door)},{XYZ(p.Sign)},{area.Nearest(p).Id}");
        foreach (var n in area.Shards)
            shards?.WriteLine($"{zone},{n.Division},{n.Id},{XYZ(n.Arrival)},{XYZ(n.Interaction)}");
        Console.WriteLine($"{zone} plots={area.Plots.Length} shards={area.Shards.Length}");
    }
    else
    {
        (bg, walks) = Area.Ordinary(game, zone);
        if (sample) walks = [walks.MinBy(w => Vector3.DistanceSquared(w.Start, w.End)),
                             walks.MaxBy(w => Vector3.DistanceSquared(w.Start, w.End))];
    }
    if (walks.Length == 0 || walks.Any(w => !float.IsFinite(Vector3.DistanceSquared(w.Start, w.End)) ||
        Vector3.Distance(w.Start, w.End) < 1) || walks.Distinct().Count() != walks.Length)
        throw new InvalidDataException($"Malformed sample {zone}");
    Console.WriteLine($"{zone} {bg} cases={walks.Length}");
    Evaluate(zone, bg, walks);
    cases?.Flush();
    plots?.Flush();
    shards?.Flush();
}
// Preserve the entire default export as a prefix without rebuilding any map.
foreach (var row in extra) Emit(row.Csv, row.Path);
lines?.WriteEndArray();
lines?.Flush();
Console.WriteLine($"CN territories={zones.Length} plots={loadedPlots} shards={loadedShards} cases={totals.Count} elapsed={clock.Elapsed.TotalSeconds:F1}s");
foreach (var byKind in totals.GroupBy(r => r.Kind))
    Console.WriteLine($"{byKind.Key} total={byKind.Count()} {Counts(byKind.Select(r => r.Reason))}");
if (dataOnly) return 0;
using var summary = Csv("summary", Coverage.Header);
var regression = Coverage.Summarize(totals, baseline, summary);
var success = totals.Count(r => r.Reason == "ok");
Report("all", returned);
Console.WriteLine($"Atlas routes={success}/{totals.Count} meshFailures={failedBuilds}");
return failedBuilds != 0 || success == 0 || regression || returned.Any(r => r.Reason != "ok") ||
    strict && success != totals.Count ? 1 : 0;

void Evaluate(uint zone, string bg, Walk[] walks)
{
    List<string> results = [];
    int previous = returned.Count;
    int shown = 0;
#if MESH
    var mesh = dataOnly ? null : Probe.Load(game, bg);
    if (!dataOnly && mesh == null) failedBuilds++;
#endif
    foreach (var w in walks)
    {
        var result = new Measurement(dataOnly ? "data" : "build");
        Vector3[] route = [];
#if MESH
        if (mesh != null) result = Probe.Measure(mesh, w, out route);
#endif
        results.Add(result.Reason);
        if (result.Nodes > 0) returned.Add(result);
        var key = $"{zone},{w.Kind},{w.Division},{w.From},{w.To},{XYZ(w.Start)},{XYZ(w.End)}";
        var ratio = result.Length / Vector3.Distance(w.Start, w.End);
        totals.Add(new(zone, w.Division, w.Kind, result.Reason, key, w.Airship, ratio));
        var row = $"{key}," +
            $"{Vector3.Distance(w.Start, w.End):F2},{result.Reason},{result.Nodes},{result.Length:F2},{result.Ms:F3}," +
            $"{result.FirstError:F4},{result.LastError:F4},{result.FromGroup},{result.ToGroup},{result.FromCells},{result.ToCells}," +
            $"{result.VisitedCells},{result.Revisits},{ratio:F5},{w.Airship}";
        if (lines == null || result.Reason != "ok") route = [];
        if (w.Kind.StartsWith("random-", StringComparison.Ordinal)) extra.Add((row, route));
        else Emit(row, route);
        if (result.Reason is not ("data" or "ok") && shown++ < 5)
            Console.WriteLine($"  {result.Reason} {w.Kind}/{w.Division} {w.From} {w.Start} -> {w.To} {w.End} " +
                $"groups={result.FromGroup},{result.ToGroup} cells={result.FromCells},{result.ToCells}");
    }
    if (!dataOnly) Console.WriteLine($"{zone} {Counts(results)}");
    Report(zone.ToString(), returned.Skip(previous).ToArray());
}

static void Report(string label, IReadOnlyCollection<Measurement> routes)
{
    if (routes.Count == 0) return;
    Console.WriteLine($"{label} paths={routes.Count} startAvgMax={routes.Average(r => r.FirstError):F3}/{routes.Max(r => r.FirstError):F3}" +
        $" goalAvgMax={routes.Average(r => r.LastError):F3}/{routes.Max(r => r.LastError):F3}" +
        $" over2m={routes.Count(r => r.LastError > 2.0001f)} revisiting={routes.Count(r => r.Revisits > 0)}" +
        $" visitedCells={routes.Sum(r => r.VisitedCells)} repeatedCells={routes.Sum(r => r.Revisits)}");
}

void Emit(string row, Vector3[] route)
{
    cases?.WriteLine(row);
    if (lines == null) return;
    lines.WriteStartArray();
    foreach (var p in route)
    {
        lines.WriteStartArray();
        lines.WriteNumberValue(p.X);
        lines.WriteNumberValue(p.Y);
        lines.WriteNumberValue(p.Z);
        lines.WriteEndArray();
    }
    lines.WriteEndArray();
}

StreamWriter? Csv(string file, string header)
{
    if (output == null) return null;
    var writer = File.CreateText(Path.Combine(output, file + ".csv"));
    writer.WriteLine(header);
    return writer;
}
static string XYZ(Vector3 p) => $"{p.X:R},{p.Y:R},{p.Z:R}";
static string Counts(IEnumerable<string> rows) => string.Join(' ', rows.GroupBy(r => r)
    .OrderByDescending(g => g.Count()).Select(g => $"{g.Key}={g.Count()}"));

internal readonly record struct Measurement(string Reason, int Nodes = 0, float Length = 0, double Ms = 0,
    float FirstError = -1, float LastError = -1, int FromGroup = -1, int ToGroup = -1,
    int FromCells = 0, int ToCells = 0, int VisitedCells = 0, int Revisits = 0);
