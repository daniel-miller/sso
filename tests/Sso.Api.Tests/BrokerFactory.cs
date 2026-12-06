using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Sso.Api.Tests
{
    /// <summary>
    /// Boots the real broker over a temporary content root holding the test IdP's
    /// metadata. Everything below is the deployed configuration shape: the same
    /// issuer template, the same audience keys, the same allowlist rules.
    /// </summary>
    public sealed class BrokerFactory : WebApplicationFactory<Program>
    {
        // Contoso is pinned to the identity it registered before the broker was renamed,
        // as a deployed broker pins such a company. Any other company takes the template.
        public const string Company = "contoso";
        public const string ServiceProviderEntityId = "https://old-sso.example.com/saml/contoso";
        public const string ServiceProviderUrlTemplate = "https://sso.example.com/saml/{company}";
        public const string ReturnUrlPrefix = "https://test.example.com/api/auth/ticket";
        public const string ClientSecret = "test-audience-secret";
        public const string Audience = "test";

        private readonly TestIdentityProvider _idp;

        public BrokerFactory(TestIdentityProvider idp) => _idp = idp;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Only the content root is set here, because it is the only thing that
            // can be. Program.cs reads its configuration eagerly, before the host is
            // built, so ConfigureAppConfiguration lands too late to change what the
            // app decided at startup. The values come from testsettings.json, which
            // the build copies over the output's appsettings.work.json - see the
            // csproj for why.
            //
            // The content root is what SamlConfig resolves IdP metadata against, so
            // pointing it at the test IdP's directory is what makes a fake company
            // possible at all.
            builder.UseContentRoot(_idp.ContentRoot);
            builder.UseEnvironment(Environments.Production);
        }

        /// <summary>
        /// A client that does not chase redirects, because the redirect is the
        /// result under test in most of these.
        /// </summary>
        public HttpClient CreateNonRedirectingClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
    }
}
