using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;

using Microsoft.IdentityModel.Tokens.Saml2;

namespace Sso.Api.Tests
{
    /// <summary>
    /// A throwaway identity provider: a self-signed certificate, metadata naming it,
    /// and the ability to sign an assertion with it.
    /// <para>
    /// This exists because the one path that matters cannot be exercised against the
    /// real IdP. The service provider identity is fixed at a deployed broker's host
    /// name, such as sso.example.com, so Entra will only ever post an assertion there,
    /// and never to a build on this machine. Standing up a local IdP tests
    /// everything except Entra's own behaviour before a deploy.
    /// </para>
    /// </summary>
    public sealed class TestIdentityProvider : IDisposable
    {
        public const string EntityId = "https://idp.test/metadata";
        public const string SingleSignOnUrl = "https://idp.test/sso";
        public const string SingleLogoutUrl = "https://idp.test/slo";

        public X509Certificate2 Certificate { get; }
        public string ContentRoot { get; }

        public TestIdentityProvider(params string[] companies)
        {
            Certificate = CreateCertificate();

            ContentRoot = Path.Combine(Path.GetTempPath(), "sso-api-tests", Guid.NewGuid().ToString("N"));
            foreach (var company in companies)
            {
                var dir = Path.Combine(ContentRoot, "Idp", company);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "idp-metadata.xml"), Metadata());
            }
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=sso-api-tests", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            // The private key has to survive the round trip through export, or the
            // assertion cannot be signed on Windows.
            return X509CertificateLoader.LoadPkcs12(
                certificate.Export(X509ContentType.Pfx, "pw"), "pw",
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        }

        private string Metadata()
        {
            var publicKey = Convert.ToBase64String(Certificate.Export(X509ContentType.Cert));

            return $"""
                <EntityDescriptor xmlns="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{EntityId}">
                  <IDPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">
                    <KeyDescriptor use="signing">
                      <KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#">
                        <X509Data>
                          <X509Certificate>{publicKey}</X509Certificate>
                        </X509Data>
                      </KeyInfo>
                    </KeyDescriptor>
                    <SingleLogoutService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="{SingleLogoutUrl}" />
                    <SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="{SingleSignOnUrl}" />
                  </IDPSSODescriptor>
                </EntityDescriptor>
                """;
        }

        /// <summary>
        /// Produces the base64 SAMLResponse an identity provider would POST to the
        /// assertion consumer service, signed with this IdP's certificate.
        /// </summary>
        public string SignedResponse(
            string serviceProviderEntityId,
            IEnumerable<Claim> claims,
            string nameId = "u-123",
            Saml2StatusCodes status = Saml2StatusCodes.Success)
        {
            var config = new Saml2Configuration
            {
                Issuer = EntityId,
                SigningCertificate = Certificate,
                SignatureAlgorithm = Saml2SecurityAlgorithms.RsaSha256Signature,
            };

            var response = new Saml2AuthnResponse(config)
            {
                Status = status,
                Destination = new Uri($"{serviceProviderEntityId}/acs"),
                NameId = new Saml2NameIdentifier(nameId),
            };

            if (status == Saml2StatusCodes.Success)
            {
                response.ClaimsIdentity = new ClaimsIdentity(claims);
                response.CreateSecurityToken(
                    serviceProviderEntityId,
                    subjectConfirmationLifetime: 5,
                    issuedTokenLifetime: 60);
            }

            var binding = new Saml2PostBinding();
            binding.Bind(response);

            return Convert.ToBase64String(Encoding.UTF8.GetBytes(binding.XmlDocument.OuterXml));
        }

        public void Dispose()
        {
            Certificate.Dispose();
            try { Directory.Delete(ContentRoot, recursive: true); } catch { /* a temp directory */ }
        }
    }
}
