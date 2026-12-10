using System;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    public static class Keys
    {
        // Public KMS client setup keys (GVLK) from Microsoft's KMS client activation docs.
        public const string ProGvlk = "W269N-WFGWX-YVC9B-4J6C9-T83GX";
        public const string EnterpriseGvlk = "NPPR9-FWDCX-D2C8J-H872K-2YT43";

        // Windows 10 commercial ESU activation IDs, same for every eligible edition.
        private static readonly string[] EsuIds =
        {
            "f520e45e-7413-4a34-a497-d2765967d094",
            "1043add5-23b1-4afb-9a0f-64343c8f3f8d",
            "83d49986-add3-41d7-ba33-87c7bfb5c0fb",
        };

        private static readonly Regex KeyPattern = new Regex(@"^[A-Z0-9]{5}(-[A-Z0-9]{5}){4}$", RegexOptions.CultureInvariant);

        public static string EsuActivationId(int year)
        {
            if (year < 1 || year > 3) throw new ArgumentOutOfRangeException(nameof(year), year, "ESU year must be 1, 2 or 3.");
            return EsuIds[year - 1];
        }

        /// <summary>ESU year in effect on a date; years start mid-October after the 14 Oct 2025 end of support.</summary>
        public static int EsuYearFor(DateTime date)
        {
            if (date < new DateTime(2026, 10, 14)) return 1;
            if (date < new DateTime(2027, 10, 13)) return 2;
            return 3;
        }

        public static string Normalize(string key) => (key ?? "").Trim().ToUpperInvariant();

        public static bool IsWellFormed(string key) => KeyPattern.IsMatch(Normalize(key));

        public static bool IsGvlk(string key)
        {
            var k = Normalize(key);
            return k == ProGvlk || k == EnterpriseGvlk;
        }

        /// <summary>Only the last block ever reaches logs or the UI.</summary>
        public static string Mask(string key)
        {
            var k = Normalize(key);
            return IsWellFormed(k) ? "XXXXX-XXXXX-XXXXX-XXXXX-" + k.Substring(24) : "*****";
        }
    }
}
