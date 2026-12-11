using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        private static UpdateManifest Release(string version = "3.41.0") => new UpdateManifest
        {
            Product = Updates.Product, Version = version, Sha256 = new string('a', 64), Size = 1200000, Commit = "0123abc", PublishedUtc = "2026-12-10T10:00:00Z", Notes = "Fixes",
        };

        private static string Sign(RSA key, string payload)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            return Json.Serialize(new SignedManifest
            {
                Payload = Convert.ToBase64String(bytes), Signature = Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
            });
        }

        private static string Modulus(RSA key) => Convert.ToBase64String(key.ExportParameters(false).Modulus);

        private static string Refused(Action open)
        {
            try
            {
                open();
            }
            catch (UpdateException ex)
            {
                return ex.Message;
            }
            throw new Exception("accepted");
        }

        public static void UpdateNeedsTheReleaseKeysSignature()
        {
            using (var key = RSA.Create(3072))
            using (var other = RSA.Create(3072))
            {
                var signed = Sign(key, Json.Serialize(Release()));
                Assert.Equal("3.41.0", Updates.Open(signed, new[] { Modulus(key) }).Version, "signed with the release key");
                Assert.Equal("3.41.0", Updates.Open(signed, new[] { Modulus(other), Modulus(key) }).Version, "while the key changes, either one");
                Assert.True(Refused(() => Updates.Open(signed, new[] { Modulus(other) })).Contains("release key"), "another key");
                Assert.True(Refused(() => Updates.Open(signed, new string[0])).Contains("release key"), "no key in this build");

                // The attack that matters: the exe and its hash swapped together.
                var swapped = Json.Deserialize<SignedManifest>(signed);
                var evil = Release();
                evil.Sha256 = new string('b', 64);
                swapped.Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(Json.Serialize(evil)));
                Refused(() => Updates.Open(Json.Serialize(swapped), new[] { Modulus(key) }));
                swapped.Signature = "";
                Refused(() => Updates.Open(Json.Serialize(swapped), new[] { Modulus(key) }));
                foreach (var junk in new[] { "", "{}", "<html>", "{\"payload\":\"%%\",\"signature\":\"AA==\"}" })
                    Refused(() => Updates.Open(junk, new[] { Modulus(key) }));
            }
        }

        public static void UpdateChecksEveryFieldItReliesOn()
        {
            using (var key = RSA.Create(3072))
            {
                void Bad(string what, Action<UpdateManifest> change)
                {
                    var release = Release();
                    change(release);
                    Refused(() => Updates.Open(Sign(key, Json.Serialize(release)), new[] { Modulus(key) }));
                }
                Bad("another product", r => r.Product = "Other");
                Bad("a version that would change the address", r => r.Version = "3.41.0/../../evil");
                Bad("no hash", r => r.Sha256 = null);
                Bad("a short hash", r => r.Sha256 = "abc");
                Bad("no size", r => r.Size = 0);
                Bad("a huge size", r => r.Size = Updates.MaxExeBytes + 1);
            }
        }

        public static void UpdateOnlyGoesForward()
        {
            Assert.True(Updates.Newer("3.41.0", "3.40.9"), "newer");
            Assert.True(Updates.Newer("3.100.0", "3.99.0"), "as numbers, not text");
            Assert.True(!Updates.Newer("3.40.0", "3.40.0"), "the same");
            Assert.True(!Updates.Newer("3.39.5", "3.40.0"), "an old release, even a genuine one");
            Assert.True(!Updates.Newer("latest", "3.40.0") && !Updates.Newer(null, "3.40.0"), "not a version");
            Assert.Equal(Updates.Repository + "/releases/download/v3.41.0/WindowsUpgradeTool.exe", Updates.ExeUrl("3.41.0"));
            Assert.True(Updates.ManifestUrl.StartsWith("https://github.com/MEM-Zone/", StringComparison.Ordinal), "from the project's own releases");
        }

        public static void UpdateNeverLosesItsWindowsSignature()
        {
            var signed = Release();
            signed.Signer = "SignPath Foundation";
            Assert.Equal(null, Updates.SignerProblem(Release(), false, null, null), "neither is signed");
            Assert.Equal(null, Updates.SignerProblem(signed, true, "SignPath Foundation", null), "the first signed release");
            Assert.True(Updates.SignerProblem(signed, false, "SignPath Foundation", null) != null, "a signature that isn't valid");
            Assert.True(Updates.SignerProblem(signed, true, "Someone Else", null) != null, "another publisher");
            Assert.True(Updates.SignerProblem(Release(), false, null, "SignPath Foundation") != null, "from signed to unsigned");
            Assert.Equal("SignPath Foundation", Updates.CommonName("CN=SignPath Foundation, O=SignPath Foundation, L=Lewes, S=Delaware, C=US"));
            Assert.Equal("Contoso, Ltd.", Updates.CommonName("CN=\"Contoso, Ltd.\", C=US"), "quoted");
            Assert.Equal(null, Updates.CommonName(""), "unsigned");
        }

        public static void BrandingRefusesWhatCantBeShown()
        {
            Assert.Equal(null, new Branding().Problem(), "nothing set");
            Assert.True(new Branding().IsDefault, "nothing set is the default");
            Branding With(Action<Branding> set)
            {
                var b = new Branding { Company = "Contoso IT" };
                set(b);
                return b;
            }
            Assert.Equal(null, With(b => { b.Phone = "555 0100"; b.Email = "it@contoso.example"; b.Chat = "Slack #it-help"; b.Link = "https://help.contoso.example"; b.Accent = "#0F766E"; }).Problem());
            Assert.True(With(b => b.Company = "Contoso \" /t 0 \"").Problem() != null, "a quote would end shutdown.exe's comment");
            Assert.True(With(b => b.ToolName = "Line\nbreak").Problem() != null, "line break");
            Assert.True(With(b => b.Company = new string('x', 41)).Problem() != null, "too long");
            Assert.True(With(b => b.Email = "it").Problem() != null, "not an address");
            Assert.True(With(b => b.Link = "http://contoso.example").Problem() != null, "not encrypted");
            Assert.True(With(b => b.Link = "file:///c:/windows/system32/cmd.exe").Problem() != null, "not the web");
            Assert.True(With(b => b.Chat = "javascript://x").Problem() != null, "not the web either");
            Assert.Equal(null, With(b => b.Accent = "#F2C200").Problem(), "yellow is fine: its text is dark");
            Assert.True(With(b => b.Accent = "#F5F5F5").Problem().Contains("white"), "near white isn't");
            Assert.True(With(b => b.Accent = "teal").Problem() != null, "not a hex colour");
            Assert.True(With(b => b.Logo = Convert.ToBase64String(Encoding.ASCII.GetBytes("GIF89a" + new string(' ', 40)))).Problem() != null, "not a PNG");
        }

        /// <summary>A PNG's header alone: what the checks read before anything decodes it.</summary>
        private static byte[] Png(int width, int height)
        {
            var png = new byte[64];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(png, 0);
            for (int i = 0; i < 4; i++)
            {
                png[16 + i] = (byte)(width >> (24 - 8 * i));
                png[20 + i] = (byte)(height >> (24 - 8 * i));
            }
            return png;
        }

        public static void BrandingReadsThePngsSizeBeforeDecodingIt()
        {
            Assert.Equal(null, Branding.LogoProblem(Png(256, 256)));
            Assert.True(Branding.LogoProblem(Png(60000, 60000)) != null, "a small file that unpacks to gigabytes");
            Assert.True(Branding.LogoProblem(Png(0, 10)) != null, "no width");
            Assert.True(Branding.LogoProblem(new byte[Branding.MaxLogoBytes + 1]) != null, "too large");
        }

        public static void BrandingShowsTheContactsThatAreSet()
        {
            Assert.Equal(0, new Branding { Company = "Contoso IT" }.Contacts().Count, "all optional");
            var b = new Branding { Company = "Contoso IT", Email = "it@contoso.example", Chat = "https://teams.microsoft.com/l/channel/abc" };
            Assert.Equal("Email it@contoso.example|Teams Open the chat", string.Join("|", b.Contacts().Select(c => c.Label + " " + c.Text)), "labelled, a link by its name");
            Assert.Equal("mailto:it@contoso.example", b.Contacts()[0].Opens);
            Assert.Equal(" Contact: it@contoso.example.", b.ContactLine(), "a link can't be clicked in a restart notice");
            b.Chat = "ra-rndbe-lmwservices@jnj.com";
            Assert.True(b.Contacts()[1].Label == "Teams" && b.Contacts()[1].Opens == null, "an address in the Teams field: shown, not made into a link");
            Assert.Equal(" Contact: it@contoso.example.", b.ContactLine(), "the email before a chat address");
            b.Email = null;
            b.Chat = "Slack #it-help";
            Assert.Equal(" Contact: Slack #it-help.", b.ContactLine(), "a channel's name can be read");
            Assert.Equal("Slack", b.Contacts()[0].Label);
            b.Phone = "555 0100";
            Assert.Equal(" Contact: 555 0100.", b.ContactLine(), "the phone first");
            b.Chat = "https://contoso.slack.com/archives/C01";
            Assert.True(b.Contacts().Any(c => c.Label == "Slack"), "Slack by its address");
            b = Json.Deserialize<Branding>(Json.Serialize(b));
            Assert.Equal("Contoso IT", b.By, "survives the file");
            Assert.True(new Branding { Company = "Contoso\\" }.Problem() != null, "a backslash would end shutdown.exe's quoted comment");

            var full = new Branding { Company = new string('W', 40), Phone = new string('5', 40) };
            Assert.True(RestartWords.Comment("restarting in 2 minutes to finish the upgrade", full).Length <= 512, "shutdown.exe refuses a longer comment");
            Assert.True(RestartWords.Comment("finish the upgrade", new Branding()).StartsWith("Windows Upgrade Tool: "), "unbranded as before");
        }

        public static void BrandingColoursAndIcon()
        {
            Assert.Equal("#14F0C5", new Branding().Palette().Fill, "MEM.Zone's turquoise by default");
            Assert.Equal("#0D211D", new Branding().Palette().OnFill, "with its dark turquoise text");
            Assert.Equal(null, Branding.AccentProblem("#14F0C5"), "a light colour is fine now: its text is dark");
            Assert.True(Branding.AccentProblem("#FAFAFA") != null, "near white can't be seen on the window");
            Assert.True(Branding.DarkProblem("#888888") != null && Branding.DarkProblem("#312C2A") == null, "the dark colour must hold text");
            var old = Json.Deserialize<Branding>("{\"Company\":\"Contoso\",\"Accent\":\"#0063D1\"}");
            Assert.True(old.Problem() == null && old.Palette().Fill == "#0063D1" && old.Palette().OnFill == "#FFFFFF", "a file from 3.42 works as it was");
            Assert.True(Branding.IconProblem(Png(300, 200)) != null, "an icon is square");
            Assert.True(Branding.IconProblem(Png(32, 32)) != null && Branding.IconProblem(Png(256, 256)) == null, "and large enough");
            Assert.True(Math.Abs(Branding.Aspect(Convert.ToBase64String(Png(800, 74))) - 10.8) < 0.1, "a wordmark's shape");
            Assert.Equal(0.0, Branding.Aspect(null), "no logo");
        }
    }
}
