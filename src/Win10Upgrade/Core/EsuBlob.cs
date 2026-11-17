using System;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace Win10Upgrade.Core
{
    [DataContract]
    public sealed class EsuBlobFile
    {
        [DataMember(Order = 1)] public int Version { get; set; } = 1;
        [DataMember(Order = 2)] public int Year { get; set; }
        [DataMember(Order = 3)] public string ActivationId { get; set; }
        [DataMember(Order = 4)] public string Iv { get; set; }
        [DataMember(Order = 5)] public string Data { get; set; }
        [DataMember(Order = 6)] public string Mac { get; set; }
    }

    public sealed class EsuKey
    {
        public string Mak { get; set; }
        public int Year { get; set; }
        public string ActivationId { get; set; }
    }

    /// <summary>
    /// Scrambles the ESU MAK stored on the media (Win10Upgrade\esu.dat). The keys are compiled into the exe,
    /// so this hides the MAK from browsing and pattern searches only; anyone with the media and the exe can recover it.
    /// </summary>
    public static class EsuBlob
    {
        private static readonly byte[] EncKey = Derive("Win10Upgrade/esu/enc/v1");
        private static readonly byte[] MacKey = Derive("Win10Upgrade/esu/mac/v1");

        public static string Protect(string mak, int year)
        {
            var key = Keys.Normalize(mak);
            if (!Keys.IsWellFormed(key)) throw new ArgumentException("ESU key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.", nameof(mak));
            var activationId = Keys.EsuActivationId(year);

            byte[] iv = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);

            byte[] cipher;
            using (var aes = Aes.Create())
            {
                aes.Key = EncKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (var enc = aes.CreateEncryptor())
                {
                    var plain = Encoding.UTF8.GetBytes(key);
                    cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                }
            }

            var file = new EsuBlobFile
            {
                Year = year,
                ActivationId = activationId,
                Iv = Convert.ToBase64String(iv),
                Data = Convert.ToBase64String(cipher),
                Mac = Convert.ToBase64String(ComputeMac(year, activationId, iv, cipher)),
            };
            return Json.Serialize(file);
        }

        public static EsuKey Unprotect(string json)
        {
            var file = Json.Deserialize<EsuBlobFile>(json);
            if (file.Version != 1) throw new FormatException($"Unsupported esu.dat version {file.Version}.");
            var iv = Convert.FromBase64String(file.Iv);
            var cipher = Convert.FromBase64String(file.Data);
            var expected = ComputeMac(file.Year, file.ActivationId, iv, cipher);
            if (!FixedTimeEquals(expected, Convert.FromBase64String(file.Mac)))
                throw new CryptographicException("esu.dat failed its integrity check.");

            using (var aes = Aes.Create())
            {
                aes.Key = EncKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (var dec = aes.CreateDecryptor())
                {
                    var plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                    return new EsuKey { Mak = Encoding.UTF8.GetString(plain), Year = file.Year, ActivationId = file.ActivationId };
                }
            }
        }

        private static byte[] ComputeMac(int year, string activationId, byte[] iv, byte[] cipher)
        {
            using (var hmac = new HMACSHA256(MacKey))
            {
                var header = Encoding.UTF8.GetBytes(year + "|" + activationId + "|");
                var buffer = new byte[header.Length + iv.Length + cipher.Length];
                Buffer.BlockCopy(header, 0, buffer, 0, header.Length);
                Buffer.BlockCopy(iv, 0, buffer, header.Length, iv.Length);
                Buffer.BlockCopy(cipher, 0, buffer, header.Length + iv.Length, cipher.Length);
                return hmac.ComputeHash(buffer);
            }
        }

        private static byte[] Derive(string label)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(Encoding.UTF8.GetBytes("MEM.Zone-Windows-10-22H2-Upgrade:" + label));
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
