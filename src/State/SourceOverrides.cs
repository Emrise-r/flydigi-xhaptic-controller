using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FlydigiHapticsGuard
{
    // A profile the guard switched for source switching: its enabled flag before the guard touched it, and the
    // flag the guard last gave it (null in files written before v1.0.10).
    class SourceOverride
    {
        public bool Original;
        public bool? Set;

        // The flag to restore once the app has exited, or null to leave the profile alone: unchanged since the
        // guard set it back, or changed outside the guard (Space Station) since, which is the user's choice.
        public bool? RestoreTo(bool current)
        {
            if (Set.HasValue && current != Set.Value) return null;
            return current != Original ? Original : (bool?)null;
        }
    }

    // Audio source overrides (data\sources.txt): one "scope=original,set" line per switched profile
    static class SourceOverrides
    {
        static readonly string FilePath = Path.Combine(Log.Dir, "sources.txt");

        public static Dictionary<string, SourceOverride> Load()
        {
            var d = new Dictionary<string, SourceOverride>();
            try
            {
                if (File.Exists(FilePath))
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        var flags = line.Substring(eq + 1).Split(',').Select(f => f.Trim()).ToArray();
                        d[line.Substring(0, eq).Trim()] = new SourceOverride
                        {
                            Original = flags[0] == "true",
                            Set = flags.Length > 1 ? flags[1] == "true" : (bool?)null,
                        };
                    }
            }
            catch { }
            return d;
        }

        public static void Save(Dictionary<string, SourceOverride> d)
        {
            try
            {
                Directory.CreateDirectory(Log.Dir);
                File.WriteAllLines(FilePath, d.Select(kv => kv.Key + "=" + Flag(kv.Value.Original) +
                                                            (kv.Value.Set.HasValue ? "," + Flag(kv.Value.Set.Value) : "")));
            }
            catch (Exception ex) { Log.Write("cannot save sources.txt: " + ex.Message); }
        }

        static string Flag(bool b) { return b ? "true" : "false"; }
    }
}
