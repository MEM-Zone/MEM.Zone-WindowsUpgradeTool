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
            "p95vK5VsV6cWWvdT2EqcoVCldQoGT7MkD2QOIdCJ3W+ucZt5giQKlv9m1OY45RqlWlzxJk79CuhbfdZdhcN/aL3UWV7Udm+o1Zn71T8LsCzWUx7HC9ULE02F0yLUWjf1YJBoxbrOuhQbV1NV1eMDCKZKr6x9Hsa217QS7xf6U2e0e9xds4BfbQVVqBuGZquVy9sMQvUAJwHjNdYyK0wgeq9CQ0Ddqn8HsH8uKboRdp5KMWuVEIjmdeDcRfvMqGvyvx6/+jG7hRW7yeowDaiIiCkhbOZkpooQN9XoXoRvHW8+y6f5xmh+NBsBkzTUfQFRUhd/skGKkB3sN5jAO6ZAS9/OruTlzcIK7XJmmybXgExUgFphB7NWOFeJJ6fCnBYd0z0tchIG4fwOD4mfrf9Y3Gc32WlLYwsF+iQ4EUn9f9DnBJtK49c2H5sxO0zSBQb0KRAVk/GmA6BoXO3lIf1w/PE0Q6F8NL8q0ncDc8oy91ah/CdbiQyfUTZKumln5l/9",
        };
    }
}
