using Microsoft.Extensions.Configuration;

namespace Sso.Api.Audiences
{
    // The allowlist. The broker redirects a browser to a URL it was handed in a
    // query string, which is an open redirect unless something decides which URLs
    // are legitimate - and an open redirect here does not just send a user
    // somewhere unexpected, it hands that somewhere a usable ticket.
    public sealed class AudienceRegistry
    {
        private readonly Dictionary<string, Audience> _byKey;

        public AudienceRegistry(IEnumerable<Audience> audiences)
        {
            _byKey = audiences.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);
        }

        // Sso:Audiences is a list of slots, each with a Handle, a ReturnUrlPrefix and a
        // ClientSecret, rather than an object keyed by handle. A deployment tool that
        // fills keys but does not add them needs every key in the committed settings,
        // and keyed by handle that would put each deployment's environment names in the
        // repo. Numbered slots name nobody.
        public static AudienceRegistry FromConfiguration(IConfiguration config)
        {
            var section = config.GetSection("Sso:Audiences");
            var audiences = new List<Audience>();

            foreach (var child in section.GetChildren())
            {
                var slot = $"Sso:Audiences:{child.Key}";
                var handle = child["Handle"];
                var prefix = child["ReturnUrlPrefix"];
                var secret = child["ClientSecret"];

                // A slot without a prefix and a secret is a placeholder, not a mistake:
                // the committed settings hold more slots than most deployments fill,
                // and a deployment can name an environment before it has a prefix and a
                // secret for it. Skipping it matters because one broker serves several
                // environments: throwing on an environment nobody has configured yet
                // would refuse to start and take SAML down for the ones that work.
                //
                // Half-configured still throws below, and must. A prefix without a
                // secret is an allowlist entry that anyone can redeem against.
                if (string.IsNullOrWhiteSpace(prefix) && string.IsNullOrWhiteSpace(secret))
                    continue;

                if (string.IsNullOrWhiteSpace(handle))
                    throw new InvalidOperationException(
                        $"{slot}:Handle is not configured. It is what the environment presents as "
                        + "X-Audience to redeem, and the audience every ticket for it is issued to.");

                if (!handle.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                    throw new InvalidOperationException(
                        $"{slot}:Handle must be letters, digits and hyphens, not '{handle}'.");

                if (audiences.Any(a => string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(
                        $"{slot}:Handle '{handle}' is already used by another slot. Each environment "
                        + "needs a handle of its own, or a ticket issued to one could be redeemed by the other.");

                if (string.IsNullOrWhiteSpace(prefix))
                    throw new InvalidOperationException(
                        $"{slot}:ReturnUrlPrefix is not configured for '{handle}'. It is the allowlist "
                        + "entry for that environment, and without it no ticket can be issued to it.");

                // IsFile is not redundant. A rooted path like "/contoso" fails to parse as an
                // absolute URI on Windows but succeeds on Unix, where it is a valid file path -
                // so without this the same misconfiguration is reported as a bad scheme on one
                // platform and a bad URL on the other, and a test asserting either one fails on
                // the other.
                if (!Uri.TryCreate(prefix, UriKind.Absolute, out var prefixUri) || prefixUri.IsFile)
                    throw new InvalidOperationException(
                        $"{slot}:ReturnUrlPrefix for '{handle}' is not an absolute URL: '{prefix}'.");

                // A relative or scheme-less prefix would make the origin comparison below
                // meaningless, and http would put the ticket on the wire in clear text.
                if (prefixUri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException(
                        $"{slot}:ReturnUrlPrefix for '{handle}' must be https, not '{prefixUri.Scheme}'. "
                        + "A ticket in a query string over http is readable by anything on the path.");

                if (string.IsNullOrWhiteSpace(secret))
                    throw new InvalidOperationException(
                        $"{slot}:ClientSecret is not configured for '{handle}'. Redemption would be "
                        + "unauthenticated, so anyone holding a ticket could exchange it for an identity.");

                audiences.Add(new Audience
                {
                    Key = handle,
                    ReturnUrlPrefix = prefixUri,
                    ClientSecret = secret,
                });
            }

            if (audiences.Count == 0)
                throw new InvalidOperationException(
                    "Sso:Audiences is empty. The broker authenticates on behalf of application "
                    + "environments and has nothing to do without at least one.");

            return new AudienceRegistry(audiences);
        }

        public Audience? Find(string key)
            => _byKey.TryGetValue(key, out var audience) ? audience : null;

        public IReadOnlyCollection<Audience> All => _byKey.Values;

        // Resolves a return URL to the environment that owns it. Deriving the audience
        // from the URL rather than accepting it as a second parameter removes the case
        // where the two disagree, which is the case an attacker would aim for.
        public Audience? ResolveByReturnUrl(string? returnUrl)
        {
            if (string.IsNullOrWhiteSpace(returnUrl)) return null;
            if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var url)) return null;

            return _byKey.Values.FirstOrDefault(a => IsUnder(url, a.ReturnUrlPrefix));
        }

        // Origin compared component by component, deliberately not as a string prefix.
        // "https://test.example.com" is a prefix of "https://test.example.com.evil.test",
        // and a host an attacker registers should not be able to inherit trust by
        // starting with the same characters.
        internal static bool IsUnder(Uri candidate, Uri prefix)
        {
            if (candidate.Scheme != prefix.Scheme) return false;
            if (!string.Equals(candidate.Host, prefix.Host, StringComparison.OrdinalIgnoreCase)) return false;
            if (candidate.Port != prefix.Port) return false;

            var allowedPath = prefix.AbsolutePath;
            if (!allowedPath.EndsWith('/')) allowedPath += "/";

            var candidatePath = candidate.AbsolutePath;
            if (!candidatePath.EndsWith('/')) candidatePath += "/";

            return candidatePath.StartsWith(allowedPath, StringComparison.Ordinal);
        }
    }
}
