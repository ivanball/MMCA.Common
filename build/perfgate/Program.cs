// Latency/allocation regression gate over BenchmarkDotNet results (rubric section 12).
//
// Usage: dotnet run --project build/perfgate -- <bdnResultsDir> <baselineJsonPath>
//
// Reads every *-report-full-compressed.json BenchmarkDotNet artifact in <bdnResultsDir> and applies
// the committed baseline rules:
//   - allocationCeilingsBytes: per-benchmark managed bytes per operation must not exceed the ceiling
//     (allocations are deterministic across machines, so ceilings are tight).
//   - ratioFloors: mean(slowBenchmark) / mean(fastBenchmark) must stay >= minRatio (a
//     machine-independent effectiveness invariant, e.g. the compiled-expression cache staying three
//     orders of magnitude ahead of the recompile anti-pattern).
// Every benchmark named by a rule must be present in the results (a silently-missing benchmark would
// otherwise turn the gate vacuous), and every benchmark in the results must carry a measurement:
// BenchmarkDotNet writes a null Statistics for one that produced none (its own build timed out, or the
// run crashed), which is reported here by name. Exits 1 with a violation list on any failure.

using System.Text.Json;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: perfgate <bdnResultsDir> <baselineJsonPath>");
    return 2;
}

var resultsDir = args[0];
var baselinePath = args[1];

var artifactFiles = Directory.Exists(resultsDir)
    ? Directory.GetFiles(resultsDir, "*-report-full-compressed.json", SearchOption.TopDirectoryOnly)
    : [];
if (artifactFiles.Length == 0)
{
    Console.Error.WriteLine($"FAIL: no *-report-full-compressed.json artifacts found in '{resultsDir}'. Run the benchmarks with --exporters json first.");
    return 1;
}

var violations = new List<string>();

// benchmark method name -> (mean ns, allocated bytes/op)
var measured = new Dictionary<string, (double MeanNs, double AllocatedBytes)>(StringComparer.Ordinal);

// Reported once as unmeasured, so the rules below do not report them again as missing.
var unmeasured = new HashSet<string>(StringComparer.Ordinal);
foreach (var file in artifactFiles)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(file));
    if (!doc.RootElement.TryGetProperty("Benchmarks", out var benchmarks)
        || benchmarks.ValueKind != JsonValueKind.Array
        || benchmarks.GetArrayLength() == 0)
    {
        violations.Add($"'{Path.GetFileName(file)}' lists no benchmarks; the run produced no results");
        continue;
    }

    foreach (var benchmark in benchmarks.EnumerateArray())
    {
        var method = benchmark.GetProperty("Method").GetString()!;
        if (ReadNumber(benchmark, "Statistics", "Mean") is not { } mean)
        {
            violations.Add($"benchmark '{method}' produced no measurement; look for its build or run failure in the BenchmarkDotNet log");
            unmeasured.Add(method);
            continue;
        }

        measured[method] = (mean, ReadNumber(benchmark, "Memory", "BytesAllocatedPerOperation") ?? double.NaN);
    }
}

using var baseline = JsonDocument.Parse(File.ReadAllText(baselinePath));

if (baseline.RootElement.TryGetProperty("allocationCeilingsBytes", out var ceilings))
{
    foreach (var rule in ceilings.EnumerateObject())
    {
        if (unmeasured.Contains(rule.Name))
        {
            continue;
        }

        if (!measured.TryGetValue(rule.Name, out var m))
        {
            violations.Add($"benchmark '{rule.Name}' (allocation ceiling) is missing from the results; the gate would be vacuous");
        }
        else if (double.IsNaN(m.AllocatedBytes))
        {
            violations.Add($"benchmark '{rule.Name}' reported no allocation data; keep [MemoryDiagnoser] on the suite");
        }
        else if (m.AllocatedBytes > rule.Value.GetDouble())
        {
            violations.Add($"benchmark '{rule.Name}' allocates {m.AllocatedBytes:F0} B/op, above the committed ceiling of {rule.Value.GetDouble():F0} B/op");
        }
    }
}

if (baseline.RootElement.TryGetProperty("ratioFloors", out var floors))
{
    foreach (var rule in floors.EnumerateArray())
    {
        var slow = rule.GetProperty("slowBenchmark").GetString()!;
        var fast = rule.GetProperty("fastBenchmark").GetString()!;
        var minRatio = rule.GetProperty("minRatio").GetDouble();

        if (unmeasured.Contains(slow) || unmeasured.Contains(fast))
        {
            continue;
        }

        if (!measured.TryGetValue(slow, out var s) || !measured.TryGetValue(fast, out var f))
        {
            violations.Add($"ratio floor {slow}/{fast}: one or both benchmarks missing from the results; the gate would be vacuous");
            continue;
        }

        var ratio = s.MeanNs / f.MeanNs;
        if (ratio < minRatio)
        {
            violations.Add($"ratio floor {slow}/{fast}: measured {ratio:F1}x, below the committed floor of {minRatio:F0}x (the fast path lost its edge; likely a broken cache or an accidental hot-path regression)");
        }
    }
}

foreach (var (name, m) in measured.OrderBy(kv => kv.Key, StringComparer.Ordinal))
{
    Console.WriteLine($"  {name,-36} mean = {m.MeanNs,14:F1} ns   allocated = {m.AllocatedBytes,8:F0} B/op");
}

if (violations.Count > 0)
{
    Console.Error.WriteLine($"FAIL: {violations.Count} perf-baseline violation(s):");
    foreach (var v in violations)
    {
        Console.Error.WriteLine($"  - {v}");
    }

    return 1;
}

Console.WriteLine($"OK: {measured.Count} benchmarks within the committed baseline ({Path.GetFileName(baselinePath)}).");
return 0;

// A nested number, or null when the section or the value is absent, null or not a number.
static double? ReadNumber(JsonElement benchmark, string section, string name) =>
    benchmark.TryGetProperty(section, out var parent)
    && parent.ValueKind == JsonValueKind.Object
    && parent.TryGetProperty(name, out var value)
    && value.ValueKind == JsonValueKind.Number
        ? value.GetDouble()
        : null;
