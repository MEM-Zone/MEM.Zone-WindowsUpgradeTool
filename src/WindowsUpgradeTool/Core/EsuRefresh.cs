using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    /// <summary>update-iso's choices about a built Windows 10 ISO's ESU updates, apart from the files.</summary>
    public static class EsuRefresh
    {
        /// <summary>
        /// The updates devices install once ESU is activated, in groups that are swapped whole: the newest cumulative update
        /// with its checkpoints, and the newest .NET update.
        /// </summary>
        private static readonly string[][] Groups =
        {
            new[] { PackageRoles.LatestLcu, PackageRoles.Checkpoint },
            new[] { PackageRoles.LatestDotNet },
        };

        public static bool IsEsuUpdate(PackageEntry entry) => Groups.Any(g => g.Contains(entry.Role));

        /// <summary>The downloads of the updates the ISO dropped, less any file it still carries.</summary>
        public static List<string> ReplacedFiles(IEnumerable<PackageEntry> dropped, PackageIndex kept)
        {
            var keep = new HashSet<string>(kept.Packages.Where(p => p.File != null).Select(p => p.File), System.StringComparer.OrdinalIgnoreCase);
            return dropped.Select(p => p.File).Where(f => f != null && !keep.Contains(f)).Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// The ISO's packages with each ESU update <paramref name="found"/> has a newer one of swapped for it; the others stay.
        /// A cumulative update counts as newer when its level is higher (or either level is unknown) and its KB differs; a .NET
        /// update when its KB differs. What was swapped out comes back in <paramref name="dropped"/>.
        /// </summary>
        public static PackageIndex Swap(PackageIndex onMedia, PackageIndex found, out List<PackageEntry> dropped)
        {
            var result = new PackageIndex { Packages = onMedia.Packages.ToList() };
            dropped = new List<PackageEntry>();
            foreach (var group in Groups)
            {
                var newer = found.Find(group[0]);
                var current = onMedia.Find(group[0]);
                if (newer == null || (current != null && (current.Kb == newer.Kb || (current.Ubr > 0 && newer.Ubr > 0 && newer.Ubr <= current.Ubr))))
                    continue;
                dropped.AddRange(result.Packages.Where(p => group.Contains(p.Role)));
                result.Packages.RemoveAll(p => group.Contains(p.Role));
                result.Packages.AddRange(found.Packages.Where(p => group.Contains(p.Role)));
            }
            return result;
        }

        /// <summary>The ESU updates an ISO carries, for the window: "KB5068781 (19045.6575) and .NET KB5066129"; "None on the ISO" when it carries none.</summary>
        public static string Describe(IEnumerable<PackageEntry> carried)
        {
            var list = carried?.ToList() ?? new List<PackageEntry>();
            var parts = new List<string>();
            var lcu = list.FirstOrDefault(p => p.Role == PackageRoles.LatestLcu);
            if (lcu != null) parts.Add($"KB{lcu.Kb}" + (lcu.Ubr > 0 ? $" (19045.{lcu.Ubr})" : ""));
            var dotNet = list.FirstOrDefault(p => p.Role == PackageRoles.LatestDotNet);
            if (dotNet != null) parts.Add($".NET KB{dotNet.Kb}");
            return parts.Count == 0 ? "None on the ISO" : string.Join(" and ", parts);
        }

        /// <summary>
        /// "Up to date", or the newer ESU updates Microsoft has (by KB; the Catalog's newest of this month or the last). A null
        /// newest means the Catalog has none, which counts as nothing newer.
        /// </summary>
        public static string Status(IEnumerable<PackageEntry> carried, string newestLcuKb, string newestDotNetKb)
        {
            var list = carried?.ToList() ?? new List<PackageEntry>();
            var newer = new List<string>();
            if (newestLcuKb != null && list.FirstOrDefault(p => p.Role == PackageRoles.LatestLcu)?.Kb != newestLcuKb) newer.Add($"KB{newestLcuKb}");
            if (newestDotNetKb != null && list.FirstOrDefault(p => p.Role == PackageRoles.LatestDotNet)?.Kb != newestDotNetKb) newer.Add($".NET KB{newestDotNetKb}");
            return newer.Count == 0 ? "Up to date" : "Newer from Microsoft: " + string.Join(" and ", newer);
        }

        /// <summary>
        /// What's wrong with the keys beside an ISO, or null: a key repeated for another year, or a key for a year that hasn't
        /// started (<paramref name="yearNow"/> is the year in effect). They need replacing, not adding to.
        /// </summary>
        public static string KeysProblem(IList<string> stored, int yearNow)
        {
            if (stored.Count == 0) return null;
            return EsuBlob.Problem(stored)
                   ?? (stored.Count > yearNow ? $"There's a Year {stored.Count} key, but Year {yearNow + 1} hasn't started: a key is in the wrong year." : null);
        }

        /// <summary>
        /// The ESU keys after adding years: the stored ones, Year 1 first, then <paramref name="added"/>. Problems are
        /// <see cref="EsuBlob.Problem"/>'s, plus nothing to add.
        /// </summary>
        public static List<string> AddKeys(IList<string> stored, IList<string> added, out string problem)
        {
            var all = stored.Concat(added.Select(Keys.Normalize)).ToList();
            problem = added.Count == 0 ? $"The keys beside the ISO already cover Year 1–{stored.Count}." : EsuBlob.Problem(all);
            return all;
        }
    }
}
