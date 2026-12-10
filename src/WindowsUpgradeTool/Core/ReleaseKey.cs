namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// The public half of the key releases are signed with: RSA moduli, base64, exponent 65537. tools/new-release-key.sh
    /// writes it. To change the key, release once with both here, signed with the old one; drop the old one after that.
    /// Empty: this build can't verify a release, so it offers no updates.
    /// </summary>
    public static class ReleaseKey
    {
        public static readonly string[] Moduli =
        {
        };
    }
}
