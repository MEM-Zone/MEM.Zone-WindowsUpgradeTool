using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace WindowsUpgradeTool.Core
{
    [DataContract]
    public sealed class EsuBlobFile
    {
        [DataMember(Order = 1)] public int Version { get; set; } = 2;
        /// <summary>Years of the keys inside, in clear so the checks can report them; covered by the MAC.</summary>
        [DataMember(Order = 2)] public List<int> Years { get; set; } = new List<int>();
        [DataMember(Order = 3)] public string Iv { get; set; }
        [DataMember(Order = 4)] public string Data { get; set; }
        [DataMember(Order = 5)] public string Mac { get; set; }
    }

    public sealed class EsuKey
    {
        public string Mak { get; set; }
        public int Year { get; set; }
        public string ActivationId { get; set; }
    }

    /// <summary>
    /// Scrambles the ESU MAKs stored beside the ISO (<iso>.esu.dat). ESU is cumulative, so the file holds Year 1 up to
    /// the last year bought. The keys are compiled into the exe, so this hides the MAKs from browsing and pattern searches
    /// only; anyone with the media and the exe can recover them.
    /// </summary>
    public static class EsuBlob
    {
        // Key-derivation labels, not names: they stay as they are so esu.dat files already written keep decrypting.
        private static readonly byte[] EncKey = Derive("Win10Upgrade/esu/enc/v2");
        private static readonly byte[] MacKey = Derive("Win10Upgrade/esu/mac/v2");

        /// <summary>Why the keys can't be stored, or null. <paramref name="maks"/> is Year 1 first.</summary>
        public static string Problem(IList<string> maks)
        {
            if (maks == null || maks.Count == 0) return "Enter the ESU MAK for Year 1.";
            if (maks.Count > 3) return "ESU has three years.";
            for (int i = 0; i < maks.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(maks[i]))
                    return $"ESU is cumulative: Year {maks.Count} needs the Year {i + 1} key too.";
                if (!Keys.IsWellFormed(maks[i])) return $"The Year {i + 1} ESU key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.";
                // Each year is bought as its own key: the same one twice means a year was typed in the wrong place.
                int same = maks.Take(i).Select(Keys.Normalize).ToList().IndexOf(Keys.Normalize(maks[i]));
                if (same >= 0) return $"The Year {i + 1} key is the same as Year {same + 1}'s: each year has its own key.";
            }
            return null;
        }

        public static string Protect(IList<string> maks)
        {
            var problem = Problem(maks);
            if (problem != null) throw new ArgumentException(problem, nameof(maks));
            var years = Enumerable.Range(1, maks.Count).ToList();

            byte[] iv = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
            byte[] cipher;
            using (var aes = Cipher(iv))
            using (var enc = aes.CreateEncryptor())
            {
                var plain = Encoding.UTF8.GetBytes(string.Join("|", maks.Select(Keys.Normalize)));
                cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
            }

            return Json.Serialize(new EsuBlobFile
            {
                Years = years,
                Iv = Convert.ToBase64String(iv),
                Data = Convert.ToBase64String(cipher),
                Mac = Convert.ToBase64String(ComputeMac(years, iv, cipher)),
            });
        }

        /// <summary>The keys, Year 1 first: activate them in this order.</summary>
        public static List<EsuKey> Unprotect(string json)
        {
            var file = Read(json);
            if (string.IsNullOrEmpty(file.Iv) || string.IsNullOrEmpty(file.Data) || string.IsNullOrEmpty(file.Mac))
                throw new FormatException("esu.dat is incomplete.");
            var iv = Convert.FromBase64String(file.Iv);
            var cipher = Convert.FromBase64String(file.Data);
            if (!FixedTimeEquals(ComputeMac(file.Years, iv, cipher), Convert.FromBase64String(file.Mac)))
                throw new CryptographicException("esu.dat failed its integrity check.");

            string[] maks;
            using (var aes = Cipher(iv))
            using (var dec = aes.CreateDecryptor())
                maks = Encoding.UTF8.GetString(dec.TransformFinalBlock(cipher, 0, cipher.Length)).Split('|');
            if (maks.Length != file.Years.Count) throw new CryptographicException("esu.dat holds a different number of keys than years.");
            return file.Years.Select((year, i) => new EsuKey { Mak = maks[i], Year = year, ActivationId = Keys.EsuActivationId(year) }).ToList();
        }

        /// <summary>The years on the media without decrypting, for the checks. Unverified: Unprotect checks the MAC.</summary>
        public static List<int> Years(string json) => Read(json).Years;

        private static EsuBlobFile Read(string json)
        {
            var file = Json.Deserialize<EsuBlobFile>(json);
            if (file == null) throw new FormatException("esu.dat is empty.");
            if (file.Version != 2) throw new FormatException($"Unsupported esu.dat version {file.Version}; build the ISO again.");
            if (file.Years == null) throw new FormatException("esu.dat has no years.");
            return file;
        }

        private static Aes Cipher(byte[] iv)
        {
#if NETFRAMEWORK
            var aes = new AesCryptoServiceProvider();
#else
            var aes = Aes.Create();
#endif
            aes.Key = EncKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            return aes;
        }

        private static byte[] ComputeMac(IEnumerable<int> years, byte[] iv, byte[] cipher)
        {
            using (var hmac = new HMACSHA256(MacKey))
            {
                var header = Encoding.UTF8.GetBytes(string.Join(",", years) + "|");
                var buffer = new byte[header.Length + iv.Length + cipher.Length];
                Buffer.BlockCopy(header, 0, buffer, 0, header.Length);
                Buffer.BlockCopy(iv, 0, buffer, header.Length, iv.Length);
                Buffer.BlockCopy(cipher, 0, buffer, header.Length + iv.Length, cipher.Length);
                return hmac.ComputeHash(buffer);
            }
        }

        private static byte[] Derive(string label)
        {
#if NETFRAMEWORK
            using (var sha = new SHA256CryptoServiceProvider()) return sha.ComputeHash(Encoding.UTF8.GetBytes("MEM.Zone-Windows-10-22H2-Upgrade:" + label));
#else
            using (var sha = SHA256.Create()) return sha.ComputeHash(Encoding.UTF8.GetBytes("MEM.Zone-Windows-10-22H2-Upgrade:" + label));
#endif
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
