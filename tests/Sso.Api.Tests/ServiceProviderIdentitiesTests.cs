using Microsoft.Extensions.Configuration;

namespace Sso.Api.Tests
{
    public class ServiceProviderIdentitiesTests
    {
        private const string Template = "https://sso.example.com/saml/{company}";

        [Fact]
        public void A_company_takes_the_template_unless_it_is_pinned()
        {
            var identities = Identities(("contoso", "https://old-sso.example.com/saml/contoso"));

            Assert.Equal("https://old-sso.example.com/saml/contoso", identities.For("contoso"));
            Assert.Equal("https://sso.example.com/saml/fabrikam", identities.For("fabrikam"));
        }

        [Fact]
        public void A_pinned_identity_is_found_whatever_the_case_of_the_handle()
        {
            // The route's {company} segment arrives as the caller typed it.
            var identities = Identities(("contoso", "https://old-sso.example.com/saml/contoso"));

            Assert.Equal("https://old-sso.example.com/saml/contoso", identities.For("Contoso"));
        }

        [Fact]
        public void A_blank_pin_means_the_template()
        {
            // The committed settings hold empty slots for Octopus to fill. A deployment
            // that names a company and leaves its Url empty has not pinned it.
            var identities = Identities(("contoso", ""), ("", ""));

            Assert.Equal("https://sso.example.com/saml/contoso", identities.For("contoso"));
        }

        [Fact]
        public void A_pin_that_names_no_company_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(
                () => Identities(("", "https://old-sso.example.com/saml/contoso")));
            Assert.Contains("Sso:Saml:ServiceProviderUrls:0:Company is not configured", ex.Message);
        }

        [Fact]
        public void A_company_pinned_twice_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Identities(
                ("contoso", "https://old-sso.example.com/saml/contoso"),
                ("Contoso", "https://older-sso.example.com/saml/contoso")));
            Assert.Contains("Sso:Saml:ServiceProviderUrls:1:Company", ex.Message);
        }

        [Theory]
        // Another company's identity: Entra would post Contoso's assertions to Fabrikam's ACS.
        [InlineData("https://old-sso.example.com/saml/fabrikam")]
        // Not under /saml, so {identity}/acs is not a route on the broker.
        [InlineData("https://old-sso.example.com/contoso")]
        // A trailing slash makes the Reply URL .../contoso//acs.
        [InlineData("https://old-sso.example.com/saml/contoso/")]
        [InlineData("https://old-sso.example.com/saml/contoso?x=1")]
        // The assertion would cross the network in clear text.
        [InlineData("http://old-sso.example.com/saml/contoso")]
        [InlineData("old-sso.example.com/saml/contoso")]
        public void A_pinned_identity_that_cannot_reach_the_company_is_refused(string identity)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Identities(("contoso", identity)));
            Assert.Contains("Sso:Saml:ServiceProviderUrls:0:Url", ex.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("https://sso.example.com/saml/contoso")]
        [InlineData("https://sso.example.com/saml/{company}/")]
        [InlineData("https://sso.example.com/{company}")]
        [InlineData("http://sso.example.com/saml/{company}")]
        public void A_template_that_cannot_reach_each_company_is_refused(string template)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Identities(template, []));
            Assert.Contains("Sso:Saml:ServiceProviderUrlTemplate", ex.Message);
        }

        private static ServiceProviderIdentities Identities(params (string Company, string Identity)[] pins)
            => Identities(Template, pins);

        private static ServiceProviderIdentities Identities(string template, (string Company, string Identity)[] pins)
        {
            var values = new Dictionary<string, string?> { ["Sso:Saml:ServiceProviderUrlTemplate"] = template };
            for (var i = 0; i < pins.Length; i++)
            {
                values[$"Sso:Saml:ServiceProviderUrls:{i}:Company"] = pins[i].Company;
                values[$"Sso:Saml:ServiceProviderUrls:{i}:Url"] = pins[i].Identity;
            }

            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            return ServiceProviderIdentities.FromConfiguration(config);
        }
    }
}
