using System.Security.Cryptography;
using System.Text;

namespace Sso.Api.Audiences
{
    // One application environment the broker is willing to authenticate for. The key
    // is its handle (test, live), which is also the ticket's audience claim.
    public sealed class Audience
    {
        public required string Key { get; init; }

        // Every return URL this environment may be sent back to must sit under this
        // absolute prefix. Compared by origin and path, never by string prefix
        // alone - see AudienceRegistry.
        public required Uri ReturnUrlPrefix { get; init; }

        // Presented as X-Api-Key when the environment redeems a ticket. Without it
        // anyone who intercepts a ticket can exchange it for an identity.
        public required string ClientSecret { get; init; }
    }

    public static class SecretComparer
    {
        // Fixed-time comparison. A plain == returns as soon as two bytes differ, and
        // the time it takes leaks how many leading characters were right, which is
        // enough to recover a secret one character at a time against an endpoint
        // that answers quickly.
        public static bool Matches(string? presented, string expected)
        {
            if (string.IsNullOrEmpty(presented)) return false;
            var a = Encoding.UTF8.GetBytes(presented);
            var b = Encoding.UTF8.GetBytes(expected);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
    }
}
