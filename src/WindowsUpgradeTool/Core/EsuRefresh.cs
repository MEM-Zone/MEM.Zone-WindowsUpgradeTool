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
