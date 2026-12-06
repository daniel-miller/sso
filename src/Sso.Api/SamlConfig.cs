using System.ServiceModel.Security;

using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas.Metadata;

namespace Sso.Api
{
    // The issuer it is handed is always the broker's fixed identity, such as
    // https://sso.example.com/saml/contoso, and never one derived from the environment
    // the user is signing in to.
    public static class SamlConfig
    {
        public static Saml2Configuration CreateConfiguration(
            IWebHostEnvironment env, string issuer, string idpMetadataRelativePath)
        {
            var config = new Saml2Configuration
            {
                Issuer = issuer,
                AllowedAudienceUris = { issuer },
                SignAuthnRequest = false,
                CertificateValidationMode = X509CertificateValidationMode.None,
            };

            var idpMetadataPath = Path.Combine(env.ContentRootPath, idpMetadataRelativePath);
            var metadata = new EntityDescriptor();
            metadata.ReadIdPSsoDescriptorFromFile(idpMetadataPath);

            if (metadata.IdPSsoDescriptor != null)
            {
                config.SingleSignOnDestination = metadata.IdPSsoDescriptor.SingleSignOnServices
                    .First().Location;
                config.SingleLogoutDestination = metadata.IdPSsoDescriptor.SingleLogoutServices
                    .FirstOrDefault()?.Location;
                config.SignatureValidationCertificates.AddRange(
                    metadata.IdPSsoDescriptor.SigningCertificates);
            }

            return config;
        }
    }
}
