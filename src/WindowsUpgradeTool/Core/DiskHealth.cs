using System;
using System.Collections.Generic;
using System.Globalization;

namespace WindowsUpgradeTool.Core
{
    /// <summary>The system disk as Windows' storage stack reports it (Get-PhysicalDisk and its reliability counters).</summary>
    public sealed class DiskHealthFacts
    {
        public string Model { get; set; }
        public string Bus { get; set; }
        /// <summary>Healthy, Warning, Unhealthy or Unknown.</summary>
        public string Health { get; set; }
        /// <summary>OperationalStatus, comma-separated: OK, Predictive Failure, Degraded…</summary>
        public string Operational { get; set; }
        /// <summary>How worn an SSD is, 0–100; null when the disk doesn't say.</summary>
        public int? Wear { get; set; }
        public long? UncorrectedReadErrors { get; set; }
    }

    public static class DiskHealth
    {
        public const int WornOutPercent = 90;

        /// <summary>The probe's KEY=value lines; null when it found no disk.</summary>
        public static DiskHealthFacts Parse(string output)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (output ?? "").Replace("\r", "").Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            string Get(string key) => values.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
            if (Get("HEALTH") == null) return null;
            return new DiskHealthFacts
            {
                Model = Get("MODEL"),
                Bus = Get("BUS"),
                Health = Get("HEALTH"),
                Operational = Get("OPS"),
                Wear = int.TryParse(Get("WEAR"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wear) ? wear : (int?)null,
                UncorrectedReadErrors = long.TryParse(Get("UNCORRECTED"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var errors) ? errors : (long?)null,
            };
        }

        /// <summary>What's wrong with the disk, in words; empty when it's healthy.</summary>
        public static List<string> Problems(DiskHealthFacts f)
        {
            var problems = new List<string>();
            if (!string.Equals(f.Health, "Healthy", StringComparison.OrdinalIgnoreCase) && !string.Equals(f.Health, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                var status = string.IsNullOrEmpty(f.Operational) || string.Equals(f.Operational, "OK", StringComparison.OrdinalIgnoreCase) ? "" : $" ({f.Operational})";
                problems.Add($"its health is {f.Health}{status}");
            }
            if (f.Wear >= WornOutPercent) problems.Add($"it's {f.Wear}% worn");
            if (f.UncorrectedReadErrors > 0) problems.Add($"{f.UncorrectedReadErrors} read errors it couldn't correct");
            return problems;
        }

        /// <summary>"Samsung SSD 980 (NVMe)", or null.</summary>
        public static string Name(DiskHealthFacts f) =>
            f?.Model == null ? null : string.IsNullOrEmpty(f.Bus) ? f.Model : $"{f.Model} ({f.Bus})";
    }
}
