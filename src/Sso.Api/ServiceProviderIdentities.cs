using Microsoft.Extensions.Configuration;

namespace Sso.Api
{
    // The SAML identity the broker claims for each company. It is the Identifier the
    // company registered in its Entra application, and {identity}/acs is the Reply URL.
    //
    // Most companies take the template, such as https://sso.example.com/saml/{company}. A
    // company registered under an earlier host name keeps that identity until its Entra
    // administrator adds the new one, through a pin in Sso:Saml:ServiceProviderUrls. If
    // contoso registered https://old-sso.example.com/saml/contoso, a broker that answers
    // to both host names serves contoso under the old one and every other company under
    // the new one. Moving contoso is then a change in its Entra application and one
    // setting here, with no outage: Entra holds several Identifiers for one application.
    public sealed class ServiceProviderIdentities
    {
        private readonly string _template;
        private readonly Dictionary<string, string> _pinned;

        public ServiceProviderIdentities(string template, IDictionary<string, string> pinned)
        {
            _template = template;
            _pinned = new Dictionary<string, string>(pinned, StringComparer.OrdinalIgnoreCase);
        }

        public static ServiceProviderIdentities FromConfiguration(IConfiguration config)
        {
            var template = config["Sso:Saml:ServiceProviderUrlTemplate"];
            if (string.IsNullOrWhiteSpace(template))
                throw new InvalidOperationException(
                    "Sso:Saml:ServiceProviderUrlTemplate is not configured. It is the SAML issuer "
                    + "and must match the Identifier registered in the company's Entra application exactly.");

            if (!template.Contains("{company}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Sso:Saml:ServiceProviderUrlTemplate must contain the {company} placeholder. "
                    + "Without it every company would claim one identity and assertions could not be told apart.");

            // Checked with a sample handle, because the rule is about the URL the template
            // produces, not about the template's own text.
            RequireBrokerPath("Sso:Saml:ServiceProviderUrlTemplate", CompanyTemplate.Apply(template, "sample"), "sample");

            // A list of slots, each with a Company and a Url, for the same reason as
            // Sso:Audiences: the committed settings declare every key a deployment fills,
            // and keyed by company they would name the companies each deployment serves.
            var pinned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in config.GetSection("Sso:Saml:ServiceProviderUrls").GetChildren())
            {
                var slot = $"Sso:Saml:ServiceProviderUrls:{child.Key}";
                var company = child["Company"];
                var url = child["Url"];

                // A slot without a Url is a placeholder that a deployment did not fill,
                // and its company, if it names one, takes the template.
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                if (string.IsNullOrWhiteSpace(company))
                    throw new InvalidOperationException(
                        $"{slot}:Company is not configured, so the identity '{url}' belongs to nobody. "
                        + "Give the handle of the company that registered it.");

                if (pinned.ContainsKey(company))
                    throw new InvalidOperationException(
                        $"{slot}:Company '{company}' is pinned by another slot as well. A company has one identity.");

                RequireBrokerPath($"{slot}:Url", url, company);
                pinned[company] = url;
            }

            return new ServiceProviderIdentities(template, pinned);
        }

        // The identity the broker claims for this company.
        public string For(string company)
            => _pinned.TryGetValue(company, out var identity) ? identity : CompanyTemplate.Apply(_template, company);

        // An identity must be https://<host>/saml/<handle>, with nothing after the handle.
        // Entra posts the assertion to {identity}/acs, and that address has to reach this
        // company's /saml/{company}/acs on this broker. An identity naming another company,
        // or with a trailing slash or a query, sends the assertion somewhere that refuses it,
        // and nobody finds out until the first person signs in.
        private static void RequireBrokerPath(string key, string url, string company)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.IsFile)
                throw new InvalidOperationException($"{key} is not an absolute URL: '{url}'.");

            if (uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"{key} must be https, not '{uri.Scheme}': '{url}'.");

            var expectedPath = $"/saml/{company}";
            if (!string.Equals(uri.AbsolutePath, expectedPath, StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException(
                    $"{key} must be https://<host>{expectedPath} with nothing after it, not '{url}'. "
                    + $"Entra posts the assertion to that address followed by /acs, so any other path "
                    + "would never reach this broker's assertion consumer service for the company.");
        }
    }

    public static class CompanyTemplate
    {
        // Fills the {company} placeholder of a settings template with a company's handle.
        public static string Apply(string template, string company) => template
            .Replace("{company}", company, StringComparison.OrdinalIgnoreCase);
    }
}
