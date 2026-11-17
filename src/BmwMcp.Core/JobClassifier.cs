using System.Text.RegularExpressions;

namespace BmwMcp.Core;

/// <summary>
/// Sorts EDIABAS job names into read/write classes. Anything not recognised is <see cref="JobClass.UnknownWrite"/>:
/// the safe default, because many SGBD jobs write or move actuators.
/// </summary>
public sealed class JobClassifier
{
    private readonly List<(Regex Pattern, JobClass Class)> _rules = [];

    // Order matters: first match wins.
    private static readonly (string Pattern, JobClass Class)[] BuiltIn =
    [
        // Unambiguous reads first, so e.g. STATUS_ADAPTION_LESEN is not caught by *ADAPTION*.
        ("STATUS_*", JobClass.Read), ("*_LESEN", JobClass.Read), ("*_LESEN_*", JobClass.Read), ("LESEN_*", JobClass.Read), ("LESE_*", JobClass.Read),
        ("IDENT*", JobClass.Read),

        // Flashing / programming
        ("FLASH_*", JobClass.Flash), ("*_FLASH", JobClass.Flash), ("*PROGRAMMIER*", JobClass.Flash),
        ("PROG_*", JobClass.Flash), ("DATEN_REFERENZ_SCHREIBEN", JobClass.Flash), ("AIF_SCHREIBEN", JobClass.Flash),
        ("SG_PROGRAMMIEREN", JobClass.Flash), ("DIAGNOSE_MODE", JobClass.Flash), ("PROGRAMMIER_MODE", JobClass.Flash),

        // Fault memory
        ("FS_LOESCHEN*", JobClass.ClearFaults), ("IS_LOESCHEN*", JobClass.ClearFaults), ("HS_LOESCHEN*", JobClass.ClearFaults),
        ("FEHLER_LOESCHEN*", JobClass.ClearFaults), ("*_FS_LOESCHEN", JobClass.ClearFaults),

        // Coding
        ("C_*_AUFTRAG", JobClass.Coding), ("C_*_SCHREIBEN", JobClass.Coding), ("CODIER*SCHREIBEN*", JobClass.Coding),
        ("CODIERUNG_*", JobClass.Coding), ("*CODIER*_AUFTRAG", JobClass.Coding), ("FGNR_SCHREIBEN", JobClass.Coding),
        ("ZCS_SCHREIBEN", JobClass.Coding), ("SPEICHER_SCHREIBEN", JobClass.Coding), ("EEPROM_SCHREIBEN", JobClass.Coding),
        ("*_SCHREIBEN", JobClass.Coding),

        // Resets and adaptations
        ("*ADAPTION*", JobClass.ResetAdapt), ("*ADAPTATION*", JobClass.ResetAdapt), ("*_RESET", JobClass.ResetAdapt),
        ("*RUECKSETZEN*", JobClass.ResetAdapt), ("SIA_*", JobClass.ResetAdapt), ("*_LERNEN*", JobClass.ResetAdapt),
        ("*ANLERNEN*", JobClass.ResetAdapt), ("STEUERGERAETE_RESET", JobClass.ResetAdapt),

        // Actuators
        ("STEUERN*", JobClass.Actuator), ("*_STEUERN", JobClass.Actuator), ("*ANSTEUERN*", JobClass.Actuator),
        ("STELLGLIED*", JobClass.Actuator), ("*SELBSTTEST*", JobClass.Actuator), ("*_TEST_*", JobClass.Actuator),
        ("ENDE_*", JobClass.Actuator),

        // Read-only
        ("_JOBS", JobClass.Read), ("_JOBCOMMENTS", JobClass.Read), ("_ARGUMENTS", JobClass.Read), ("_RESULTS", JobClass.Read),
        ("_VERSIONINFO", JobClass.Read), ("_TABLES", JobClass.Read), ("_TABLE", JobClass.Read), ("INFO", JobClass.Read),
        ("INITIALISIERUNG", JobClass.Read), ("IDENT*", JobClass.Read), ("FS_LESEN*", JobClass.Read), ("IS_LESEN*", JobClass.Read),
        ("HS_LESEN*", JobClass.Read), ("FS_QUICK_LESEN", JobClass.Read), ("STATUS_*", JobClass.Read), ("*_LESEN", JobClass.Read),
        ("*_LESEN_*", JobClass.Read), ("LESEN_*", JobClass.Read), ("DIAGNOSE_ENDE", JobClass.Read), ("DIAGNOSE_ERHALTEN", JobClass.Read),
        ("TESTER_PRESENT", JobClass.Read), ("PRUEFCODE_LESEN", JobClass.Read), ("SERIENNUMMER_LESEN", JobClass.Read),
    ];

    public JobClassifier(ClassifierSettings? settings = null)
    {
        settings ??= new ClassifierSettings();
        foreach (var (p, c) in settings.Overrides) _rules.Add((Glob(p), c));
        foreach (var p in settings.ExtraReadOnly) _rules.Add((Glob(p), JobClass.Read));
        foreach (var (p, c) in BuiltIn) _rules.Add((Glob(p), c));
    }

    public JobClass Classify(string job)
    {
        var name = job.Trim().ToUpperInvariant();
        foreach (var (pattern, cls) in _rules)
            if (pattern.IsMatch(name)) return cls;
        return JobClass.UnknownWrite;
    }

    /// <summary>The read job that captures what a write job changes, used for backup and verify. Null if unknown.</summary>
    public static string? BackupReadJobFor(string job)
    {
        var j = job.Trim().ToUpperInvariant();
        if (j.StartsWith("C_") && j.EndsWith("_AUFTRAG")) return j[..^"_AUFTRAG".Length] + "_LESEN";
        if (j.EndsWith("_SCHREIBEN")) return j[..^"_SCHREIBEN".Length] + "_LESEN";
        return null;
    }

    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim().ToUpperInvariant()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
