using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BmwMcp.Core;

public sealed record ParamMeta(string Name, string? Type, List<string> Comments);

public sealed record JobMeta(string Job, List<string> Comments, List<ParamMeta> Args, List<ParamMeta> Results)
{
    public JobClass Class { get; init; }
}

public sealed record SgbdMeta(string Name, string? Comment, string? Origin, string? Revision, List<JobMeta> Jobs);

/// <summary>Reads job descriptions straight from SGBD files, without talking to the car.</summary>
public interface IJobMetadataSource
{
    /// <summary>All SGBD names available (variant .prg files, without extension).</summary>
    IEnumerable<string> ListSgbds();
    SgbdMeta? ReadMeta(string sgbd);
}

/// <summary>
/// Offline index of every job in every SGBD, so Claude can find the right job by meaning
/// ("battery voltage", "steering angle sensor calibration") among thousands of German-named jobs.
/// </summary>
public sealed class JobIndex
{
    public DateTimeOffset BuiltAt { get; set; }
    public string Source { get; set; } = "";
    public List<SgbdMeta> Sgbds { get; set; } = [];

    public int JobCount => Sgbds.Sum(s => s.Jobs.Count);

    public static JobIndex Build(IJobMetadataSource src, JobClassifier classifier, Action<string>? progress = null)
    {
        var idx = new JobIndex { BuiltAt = DateTimeOffset.Now };
        foreach (var name in src.ListSgbds())
        {
            SgbdMeta? meta;
            try { meta = src.ReadMeta(name); }
            catch (Exception ex) { progress?.Invoke($"{name}: {ex.Message}"); continue; }
            if (meta is null) continue;
            meta = meta with { Jobs = meta.Jobs.Select(j => j with { Class = classifier.Classify(j.Job) }).ToList() };
            idx.Sgbds.Add(meta);
            progress?.Invoke($"{name}: {meta.Jobs.Count} jobs");
        }
        return idx;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, BmwConfig.JsonOptions));
    }

    public static JobIndex? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<JobIndex>(File.ReadAllText(path), BmwConfig.JsonOptions) : null;

    // ------------------------------------------------------------------ search

    /// <summary>English and German search words → BMW SGBD terms (lower case, umlauts as ae/oe/ue).</summary>
    private static readonly Dictionary<string, string[]> Synonyms = new()
    {
        ["battery"] = ["ubatt", "batterie", "bordnetz", "klemme_30", "kl30"],
        ["voltage"] = ["spannung", "ubatt", "volt"],
        ["coolant"] = ["kuehlmittel", "kuehlwasser", "motortemperatur"],
        ["temperature"] = ["temperatur", "temp"],
        ["rpm"] = ["drehzahl", "motordrehzahl", "n_mot"],
        ["speed"] = ["geschwindigkeit", "drehzahl", "v_fzg"],
        ["engine"] = ["motor", "dme", "dde"],
        ["wheel"] = ["rad"],
        ["sensor"] = ["sensor", "geber", "fuehler", "sonde"],
        ["fault"] = ["fehler", "fs"],
        ["error"] = ["fehler", "fs"],
        ["clear"] = ["loeschen"],
        ["delete"] = ["loeschen"],
        ["read"] = ["lesen"],
        ["write"] = ["schreiben"],
        ["coding"] = ["codier", "codierung", "c_"],
        ["mileage"] = ["km", "kilometer", "wegstrecke", "kilometerstand"],
        ["odometer"] = ["km", "kilometerstand", "wegstrecke"],
        ["vin"] = ["fgnr", "fahrgestellnummer", "fg_nr"],
        ["idle"] = ["leerlauf", "ll"],
        ["throttle"] = ["drosselklappe", "dk", "edk"],
        ["lambda"] = ["lambda", "sonde"],
        ["o2"] = ["lambda", "sonde"],
        ["misfire"] = ["aussetzer", "laufunruhe", "verbrennungsaussetzer"],
        ["adaptation"] = ["adaption", "adaptionen", "lernwert"],
        ["reset"] = ["ruecksetzen", "reset", "loeschen"],
        ["window"] = ["fenster", "fh", "fensterheber"],
        ["sunroof"] = ["shd", "schiebedach"],
        ["steering"] = ["lenk", "lenkwinkel", "lws"],
        ["angle"] = ["winkel"],
        ["calibration"] = ["abgleich", "kalibrierung", "anlernen", "initialisierung"],
        ["light"] = ["licht", "lampe", "leuchte", "beleuchtung"],
        ["lamp"] = ["lampe", "leuchte", "birne"],
        ["bulb"] = ["lampe", "birne", "leuchtmittel"],
        ["brake"] = ["brems"],
        ["fuel"] = ["kraftstoff", "ekp", "tank"],
        ["pump"] = ["pumpe", "ekp"],
        ["injector"] = ["einspritz", "injektor", "ev"],
        ["oil"] = ["oel"],
        ["service"] = ["service", "sia", "inspektion", "oelservice"],
        ["key"] = ["schluessel"],
        ["immobilizer"] = ["ews", "wegfahrsperre"],
        ["door"] = ["tuer"],
        ["seat"] = ["sitz"],
        ["mirror"] = ["spiegel"],
        ["heater"] = ["heizung", "heiz"],
        ["fan"] = ["luefter"],
        ["air"] = ["luft"],
        ["mass"] = ["masse", "hfm", "lmm"],
        ["pressure"] = ["druck"],
        ["camshaft"] = ["nockenwelle", "vanos"],
        ["crankshaft"] = ["kurbelwelle"],
        ["actuator"] = ["stellglied", "steuern", "ansteuern"],
        ["test"] = ["test", "pruef", "selbsttest"],
        ["status"] = ["status"],
        ["ident"] = ["ident", "identifikation"],
        ["version"] = ["version", "sw", "hw"],
        ["gearbox"] = ["getriebe", "egs"],
        ["transmission"] = ["getriebe", "egs"],
        ["abs"] = ["abs", "asc", "dsc"],
        ["airbag"] = ["airbag", "mrs", "zuend"],
        ["cluster"] = ["kombi", "ike"],
        ["gauge"] = ["zeiger", "anzeige", "instrument"],
        ["display"] = ["anzeige", "display"],
        ["horn"] = ["horn", "fanfare"],
        ["wiper"] = ["wischer"],
        ["lock"] = ["verriegeln", "zv", "zentralverriegelung"],
        ["unlock"] = ["entriegeln", "zv"],
        ["alarm"] = ["dwa", "alarm"],
        ["ac"] = ["klima", "ihka", "kompressor"],
        ["climate"] = ["klima", "ihka"],
        ["memory"] = ["speicher"],
        ["counter"] = ["zaehler"],
    };

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant())
        {
            switch (ch)
            {
                case 'ä': sb.Append("ae"); break;
                case 'ö': sb.Append("oe"); break;
                case 'ü': sb.Append("ue"); break;
                case 'ß': sb.Append("ss"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    private static readonly char[] Separators = [' ', ',', ';', '.', ':', '/', '-', '(', ')', '\t'];

    public static List<string[]> ExpandQuery(string query)
    {
        var groups = new List<string[]>();
        foreach (var raw in Normalize(query).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim();
            if (t.Length < 2) continue;
            var alts = new HashSet<string> { t };
            if (Synonyms.TryGetValue(t, out var syn)) alts.UnionWith(syn);
            if (t.EndsWith('s') && Synonyms.TryGetValue(t[..^1], out var syn2)) { alts.Add(t[..^1]); alts.UnionWith(syn2); }
            groups.Add([.. alts]);
        }
        return groups;
    }

    public sealed record SearchHit(string Sgbd, string Job, JobClass Class, double Score, string? Comment, List<string> Args, List<string> MatchedResults);

    public List<SearchHit> Search(string query, string? sgbdFilter = null, JobClass? classFilter = null, int max = 20)
    {
        var groups = ExpandQuery(query);
        if (groups.Count == 0) return [];
        var hits = new List<SearchHit>();
        foreach (var s in Sgbds)
        {
            if (sgbdFilter is not null && !s.Name.Contains(sgbdFilter, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var j in s.Jobs)
            {
                if (classFilter is { } cf && j.Class != cf) continue;
                var name = Normalize(j.Job);
                var comments = Normalize(string.Join(' ', j.Comments));
                double score = 0;
                int matchedGroups = 0;
                var matchedResults = new List<string>();
                foreach (var g in groups)
                {
                    double best = 0;
                    foreach (var alt in g)
                    {
                        if (name.Contains(alt)) best = Math.Max(best, 3);
                        if (comments.Contains(alt)) best = Math.Max(best, 1.5);
                        foreach (var r in j.Results)
                        {
                            var rn = Normalize(r.Name);
                            var rc = Normalize(string.Join(' ', r.Comments));
                            if (rn.Contains(alt) || rc.Contains(alt))
                            {
                                best = Math.Max(best, rn.Contains(alt) ? 2 : 1);
                                if (!matchedResults.Contains(r.Name)) matchedResults.Add(r.Name);
                            }
                        }
                    }
                    if (best > 0) matchedGroups++;
                    score += best;
                }
                if (matchedGroups == 0) continue;
                // Strongly prefer jobs that match every word of the query.
                score *= (double)matchedGroups / groups.Count * (matchedGroups == groups.Count ? 2 : 1);
                if (j.Class == JobClass.Read) score *= 1.1;
                hits.Add(new SearchHit(s.Name, j.Job, j.Class, Math.Round(score, 2), j.Comments.FirstOrDefault(),
                    j.Args.Select(a => a.Name).ToList(), matchedResults.Take(8).ToList()));
            }
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Job, StringComparer.Ordinal).Take(Math.Clamp(max, 1, 100)).ToList();
    }

    public JobMeta? Find(string sgbd, string job) =>
        Sgbds.FirstOrDefault(s => s.Name.Equals(sgbd, StringComparison.OrdinalIgnoreCase))?.Jobs
            .FirstOrDefault(j => j.Job.Equals(job, StringComparison.OrdinalIgnoreCase));

    /// <summary>Builds <see cref="SgbdMeta"/> from the result sets of the EDIABAS meta jobs (shared by backends).</summary>
    public static SgbdMeta FromMetaJobs(string sgbd, Func<string, string, List<Dictionary<string, object?>>> run)
    {
        var version = run("_VERSIONINFO", "");
        string? Get(string key) => version.SelectMany(s => s).FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.ToString();
        var ecuComment = string.Join(' ', version.SelectMany(s => s).Where(kv => kv.Key.StartsWith("ECUCOMMENT", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Value?.ToString()));

        var jobs = new List<JobMeta>();
        foreach (var set in run("_JOBS", ""))
        {
            if (!set.TryGetValue("JOBNAME", out var jn) || jn is null) continue;
            var job = jn.ToString()!;
            var comments = run("_JOBCOMMENTS", job).SelectMany(s => s).Where(kv => kv.Key.StartsWith("JOBCOMMENT", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Value?.ToString() ?? "").Where(c => c.Length > 0).ToList();
            jobs.Add(new JobMeta(job, comments, Params(run("_ARGUMENTS", job), "ARG"), Params(run("_RESULTS", job), "RESULT")));
        }
        return new SgbdMeta(sgbd, ecuComment.Length > 0 ? ecuComment : null, Get("ORIGIN"), Get("REVISION"), jobs);
    }

    private static List<ParamMeta> Params(List<Dictionary<string, object?>> sets, string prefix)
    {
        var list = new List<ParamMeta>();
        foreach (var s in sets)
        {
            if (!s.TryGetValue(prefix, out var n) || n is null) continue;
            s.TryGetValue(prefix + "TYPE", out var t);
            var comments = s.Where(kv => kv.Key.StartsWith(prefix + "COMMENT", StringComparison.OrdinalIgnoreCase))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value?.ToString() ?? "").Where(c => c.Length > 0).ToList();
            list.Add(new ParamMeta(n.ToString()!, t?.ToString(), comments));
        }
        return list;
    }
}
