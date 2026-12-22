using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public record ParsedCliScenarioSample(
    string ScenarioId,
    double MeanNsPerOp,
    double? CyclesPerOp = null,
    double? AllocatedBytesPerOp = null,
    double? ReferenceMeanNsPerOp = null);

public static class CliBenchmarkParser
{
    private static readonly Regex HeuristicLineRegex = new(
        @"^\s*(?<scenario>[A-Za-z0-9_.\-/]+)\s*[:|,\t=]\s*(?<val>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>ns|us|µs|μs|ms|s)(?:/op)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));

    public static IReadOnlyList<ParsedCliScenarioSample> Parse(string stdout, string? format = null, string? outputRegex = null)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return [];

        string mode = (format ?? "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "jsonl" or "json" or "csv" or "regex"))
            throw new LabException("invalid_request", $"Invalid output_format '{format}'. Allowed values: auto, jsonl, json, csv, regex.");

        if (mode == "regex")
        {
            if (string.IsNullOrWhiteSpace(outputRegex))
                throw new LabException("invalid_request", "output_format='regex' requires a non-empty 'output_regex' with named groups 'scenario' and 'ns' (or 'us'/'ms').");
            return ParseRegex(stdout, outputRegex);
        }

        if (mode == "json") return ParseJson(stdout);
        if (mode == "jsonl") return ParseJsonLines(stdout);
        if (mode == "csv") return ParseCsv(stdout);

        // Auto detection: try JSON/JSONL -> CSV -> regex (if supplied) -> heuristic lines.
        if (!string.IsNullOrWhiteSpace(outputRegex))
        {
            var rx = ParseRegex(stdout, outputRegex);
            if (rx.Count > 0) return rx;
        }
        var json = TryParseJsonOrJsonl(stdout);
        if (json.Count > 0) return json;
        var csv = TryParseCsv(stdout);
        if (csv.Count > 0) return csv;
        return ParseHeuristicLines(stdout);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> TryParseJsonOrJsonl(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                var doc = ParseJson(trimmed);
                if (doc.Count > 0) return doc;
            }
            catch (JsonException) { }
        }
        return ParseJsonLines(text);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> ParseJson(string text)
    {
        var results = new List<ParsedCliScenarioSample>();
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
                if (TryExtractJsonSample(item, out var sample)) results.Add(sample);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (doc.RootElement.TryGetProperty("scenarios", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (TryExtractJsonSample(item, out var sample)) results.Add(sample);
            }
            else if (doc.RootElement.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resArr.EnumerateArray())
                    if (TryExtractJsonSample(item, out var sample)) results.Add(sample);
            }
            else if (TryExtractJsonSample(doc.RootElement, out var single))
            {
                results.Add(single);
            }
        }
        return Deduplicate(results);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> ParseJsonLines(string text)
    {
        var results = new List<ParsedCliScenarioSample>();
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) continue;
            try
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 16 });
                if (TryExtractJsonSample(doc.RootElement, out var sample))
                    results.Add(sample);
            }
            catch (JsonException) { }
        }
        return Deduplicate(results);
    }

    private static bool TryExtractJsonSample(JsonElement obj, out ParsedCliScenarioSample sample)
    {
        sample = default!;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        string? scenario = GetStringProp(obj, "scenario", "scenario_id", "name", "id", "benchmark");
        if (string.IsNullOrWhiteSpace(scenario)) return false;

        double? ns = null;
        if (TryGetNumberProp(obj, out double vNs, "ns_per_op", "mean_ns", "ns", "elapsed_ns", "median_ns"))
            ns = vNs;
        else if (TryGetNumberProp(obj, out double vUs, "us_per_op", "mean_us", "us", "microseconds"))
            ns = vUs * 1_000.0;
        else if (TryGetNumberProp(obj, out double vMs, "ms_per_op", "mean_ms", "ms", "elapsed_ms", "milliseconds"))
            ns = vMs * 1_000_000.0;
        else if (TryGetNumberProp(obj, out double vSec, "s_per_op", "seconds", "elapsed_s"))
            ns = vSec * 1_000_000_000.0;

        if (ns is null || !double.IsFinite(ns.Value) || ns.Value <= 0) return false;

        double? cycles = TryGetNumberProp(obj, out double cyc, "cycles_per_op", "thread_cycles_per_op", "cycles", "thread_cycles") && double.IsFinite(cyc) && cyc >= 0 ? cyc : null;
        double? allocBytes = TryGetNumberProp(obj, out double alloc, "allocated_bytes_per_op", "bytes_per_op", "alloc_bytes", "allocated_bytes") && double.IsFinite(alloc) && alloc >= 0 ? alloc : null;
        double? refNs = null;
        if (TryGetNumberProp(obj, out double rNs, "reference_ns_per_op", "native_ns_per_op", "ref_ns", "reference_mean_ns") && double.IsFinite(rNs) && rNs > 0)
            refNs = rNs;
        else if (TryGetNumberProp(obj, out double rUs, "reference_us_per_op", "native_us_per_op", "ref_us") && double.IsFinite(rUs) && rUs > 0)
            refNs = rUs * 1_000.0;
        else if (TryGetNumberProp(obj, out double rMs, "reference_ms_per_op", "native_ms_per_op", "ref_ms") && double.IsFinite(rMs) && rMs > 0)
            refNs = rMs * 1_000_000.0;

        sample = new ParsedCliScenarioSample(scenario.Trim(), ns.Value, cycles, allocBytes, refNs);
        return true;
    }

    private static IReadOnlyList<ParsedCliScenarioSample> ParseCsv(string text) => TryParseCsv(text);

    private static IReadOnlyList<ParsedCliScenarioSample> TryParseCsv(string text)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return [];

        int headerIndex = -1;
        string[]? headers = null;
        char delim = ',';
        for (int i = 0; i < Math.Min(lines.Length, 10); i++)
        {
            char candidateDelim = lines[i].Contains('\t') ? '\t' : ',';
            var cols = lines[i].Split(candidateDelim).Select(c => c.Trim().Trim('"').ToLowerInvariant()).ToArray();
            if (cols.Length >= 2 &&
                cols.Any(c => c is "scenario" or "scenario_id" or "name" or "id" or "benchmark") &&
                cols.Any(c => c is "ns_per_op" or "mean_ns" or "ns" or "us_per_op" or "mean_us" or "us" or "ms_per_op" or "mean_ms" or "ms"))
            {
                headerIndex = i;
                headers = cols;
                delim = candidateDelim;
                break;
            }
        }
        if (headerIndex < 0 || headers is null) return [];

        int colScenario = FindCol(headers, "scenario", "scenario_id", "name", "id", "benchmark");
        int colNs = FindCol(headers, "ns_per_op", "mean_ns", "ns");
        int colUs = FindCol(headers, "us_per_op", "mean_us", "us");
        int colMs = FindCol(headers, "ms_per_op", "mean_ms", "ms");
        int colCycles = FindCol(headers, "cycles_per_op", "thread_cycles_per_op", "cycles");
        int colBytes = FindCol(headers, "allocated_bytes_per_op", "bytes_per_op", "alloc_bytes");
        int colRefNs = FindCol(headers, "reference_ns_per_op", "native_ns_per_op", "ref_ns");

        var results = new List<ParsedCliScenarioSample>();
        for (int i = headerIndex + 1; i < lines.Length; i++)
        {
            var cells = lines[i].Split(delim).Select(c => c.Trim().Trim('"')).ToArray();
            if (colScenario < 0 || colScenario >= cells.Length) continue;
            string name = cells[colScenario];
            if (string.IsNullOrWhiteSpace(name)) continue;

            double? ns = null;
            if (colNs >= 0 && colNs < cells.Length && TryParseDouble(cells[colNs], out double vNs)) ns = vNs;
            else if (colUs >= 0 && colUs < cells.Length && TryParseDouble(cells[colUs], out double vUs)) ns = vUs * 1_000.0;
            else if (colMs >= 0 && colMs < cells.Length && TryParseDouble(cells[colMs], out double vMs)) ns = vMs * 1_000_000.0;
            if (ns is null or <= 0 || !double.IsFinite(ns.Value)) continue;

            double? cycles = colCycles >= 0 && colCycles < cells.Length && TryParseDouble(cells[colCycles], out double cyc) ? cyc : null;
            double? bytes = colBytes >= 0 && colBytes < cells.Length && TryParseDouble(cells[colBytes], out double b) ? b : null;
            double? refNs = colRefNs >= 0 && colRefNs < cells.Length && TryParseDouble(cells[colRefNs], out double r) && r > 0 ? r : null;
            results.Add(new ParsedCliScenarioSample(name, ns.Value, cycles, bytes, refNs));
        }
        return Deduplicate(results);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> ParseRegex(string text, string pattern)
    {
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.Multiline, TimeSpan.FromMilliseconds(250)); }
        catch (ArgumentException e) { throw new LabException("invalid_request", $"Invalid output_regex: {e.Message}"); }

        var results = new List<ParsedCliScenarioSample>();
        foreach (Match match in regex.Matches(text))
        {
            if (!match.Success) continue;
            string scenario = match.Groups["scenario"].Success ? match.Groups["scenario"].Value.Trim() : "";
            if (string.IsNullOrWhiteSpace(scenario)) continue;

            double? ns = null;
            if (match.Groups["ns"].Success && TryParseDouble(match.Groups["ns"].Value, out double vNs)) ns = vNs;
            else if (match.Groups["us"].Success && TryParseDouble(match.Groups["us"].Value, out double vUs)) ns = vUs * 1_000.0;
            else if (match.Groups["ms"].Success && TryParseDouble(match.Groups["ms"].Value, out double vMs)) ns = vMs * 1_000_000.0;
            if (ns is null or <= 0 || !double.IsFinite(ns.Value)) continue;

            double? cycles = match.Groups["cycles"].Success && TryParseDouble(match.Groups["cycles"].Value, out double cyc) ? cyc : null;
            double? bytes = match.Groups["bytes"].Success && TryParseDouble(match.Groups["bytes"].Value, out double b) ? b : null;
            double? refNs = match.Groups["ref_ns"].Success && TryParseDouble(match.Groups["ref_ns"].Value, out double r) && r > 0 ? r : null;
            results.Add(new ParsedCliScenarioSample(scenario, ns.Value, cycles, bytes, refNs));
        }
        return Deduplicate(results);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> ParseHeuristicLines(string text)
    {
        var results = new List<ParsedCliScenarioSample>();
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var m = HeuristicLineRegex.Match(line);
            if (!m.Success) continue;
            string scenario = m.Groups["scenario"].Value.Trim();
            if (!TryParseDouble(m.Groups["val"].Value, out double val) || val <= 0) continue;
            string unit = m.Groups["unit"].Value.ToLowerInvariant();
            double ns = unit switch
            {
                "ns" => val,
                "us" or "µs" or "μs" => val * 1_000.0,
                "ms" => val * 1_000_000.0,
                "s" => val * 1_000_000_000.0,
                _ => val
            };
            results.Add(new ParsedCliScenarioSample(scenario, ns));
        }
        return Deduplicate(results);
    }

    private static IReadOnlyList<ParsedCliScenarioSample> Deduplicate(List<ParsedCliScenarioSample> list)
    {
        if (list.Count <= 1) return list;
        var map = new Dictionary<string, ParsedCliScenarioSample>(StringComparer.Ordinal);
        var order = new List<string>(list.Count);
        foreach (var item in list)
        {
            if (!map.ContainsKey(item.ScenarioId)) order.Add(item.ScenarioId);
            map[item.ScenarioId] = item;
        }
        return order.Select(k => map[k]).ToArray();
    }

    private static int FindCol(string[] headers, params string[] names)
    {
        foreach (string n in names)
        {
            int idx = Array.IndexOf(headers, n);
            if (idx >= 0) return idx;
        }
        return -1;
    }

    private static string? GetStringProp(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    return prop.Value.GetString();
            }
        }
        return null;
    }

    private static bool TryGetNumberProp(JsonElement obj, out double value, params string[] names)
    {
        foreach (string name in names)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (!prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out value)) return true;
                if (prop.Value.ValueKind == JsonValueKind.String && TryParseDouble(prop.Value.GetString(), out value)) return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryParseDouble(string? s, out double value) =>
        double.TryParse(s?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);
}
