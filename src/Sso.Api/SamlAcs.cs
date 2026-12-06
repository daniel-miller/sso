using System.Security.Claims;
using System.Xml;

using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Cryptography;
using ITfoxtec.Identity.Saml2.MvcCore;
using ITfoxtec.Identity.Saml2.Schemas;

using Microsoft.IdentityModel.Tokens;

using Sso.Api.Tickets;

namespace Sso.Api
{
    public static class SamlAcs
    {
        // POST /saml/{company}/acs
        //
        // The broker sets no session cookie here. It issues a ticket and hands the
        // browser back to the environment that started the sign-in, which then mints
        // its own cookie with its own secret under its own name.
        public static IResult Handle(
            HttpContext context,
            Saml2Configuration config,
            string company,
            PendingRequestStore pending,
            TicketStore tickets,
            ILogger logger)
        {
            // Not an assertion at all. Checked before the library sees the request,
            // because reading the form of a non-form body throws InvalidOperationException,
            // a type too broad to treat as a rejection below without hiding real faults.
            if (!context.Request.HasFormContentType)
            {
                logger.LogWarning("SAML assertion for {Company} was not a form post.", company);
                return Results.Problem(
                    title: "Authentication failed.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var binding = new Saml2PostBinding();
                var response = new Saml2AuthnResponse(config);

                binding.ReadSamlResponse(context.Request.ToGenericHttpRequest(), response);

                if (response.Status != Saml2StatusCodes.Success)
                {
                    logger.LogWarning("SAML assertion for {Company} carried status {Status}.", company, response.Status);
                    return Results.Problem(
                        title: "Authentication failed.",
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                binding.Unbind(context.Request.ToGenericHttpRequest(), response);

                // Taken, not read: a RelayState handle is good for one assertion. This
                // is also the only place the destination comes from, so a tampered
                // RelayState resolves to nothing rather than to somewhere new.
                var request = pending.Take(binding.RelayState);
                if (request is null)
                {
                    logger.LogWarning("SAML assertion for {Company} had no matching pending request.", company);
                    return Results.Problem(
                        title: "This sign-in has expired.",
                        detail: "Start again from the application you were signing in to.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                // The company is re-checked rather than trusted from the path. The
                // caller supplies the path segment, and the broker wrote the pending
                // record itself.
                if (!string.Equals(request.Company, company, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning(
                        "SAML assertion arrived on {Company} for a sign-in started on {Started}.",
                        company, request.Company);
                    return Results.Problem(
                        title: "This sign-in does not match.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var user = MapClaimsToUser(response.ClaimsIdentity.Claims.ToList());
                var ticket = tickets.Issue(request.Company, request.Audience, user);

                logger.LogInformation(
                    "Issued ticket for {Company} to {Audience}, expiring {ExpiresAt:O}.",
                    ticket.Company, ticket.Audience, ticket.ExpiresAt);

                var separator = request.ReturnUrl.Contains('?') ? '&' : '?';
                return Results.Redirect($"{request.ReturnUrl}{separator}ticket={Uri.EscapeDataString(ticket.Id)}");
            }
            catch (Exception ex) when (
                ex is Saml2RequestException or SecurityTokenException or InvalidSignatureException
                    or Saml2BindingException or FormatException or XmlException)
            {
                // A rejected assertion is the library working, not the server failing:
                // a bad signature, an audience that belongs to another company, an
                // expired token, or a SAMLResponse that does not decode. Answering 500
                // would file every one of those as a fault on our side, which is exactly
                // the wrong signal to be reading during a cutover. It is a warning rather
                // than an error for the same reason: anyone can post one, and an error
                // is a Bump report that emails someone.
                logger.LogWarning(ex, "SAML assertion for {Company} did not validate.", company);
                return Results.Problem(
                    title: "Authentication failed.",
                    statusCode: StatusCodes.Status401Unauthorized);
            }
            catch (Exception ex)
            {
                // The old handler returned the exception text to the browser. That is a
                // stack trace on an unauthenticated endpoint, so it goes to the log and
                // the caller gets a status.
                logger.LogError(ex, "SAML assertion processing failed for {Company}.", company);
                return Results.Problem(
                    title: "Authentication failed.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        internal static SamlUser MapClaimsToUser(List<Claim> claims)
        {
            var user = new SamlUser
            {
                NameId = claims.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier)?.Value,

                Email = claims.FirstOrDefault(c =>
                    c.Type == ClaimTypes.Email ||
                    c.Type == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")?.Value,

                FirstName = claims.FirstOrDefault(c =>
                    c.Type == ClaimTypes.GivenName ||
                    c.Type == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname")?.Value,

                LastName = claims.FirstOrDefault(c =>
                    c.Type == ClaimTypes.Surname ||
                    c.Type == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname")?.Value,

                DisplayName = claims.FirstOrDefault(c => c.Type == ClaimTypes.Name)?.Value,

                Roles = claims
                    .Where(c => c.Type == ClaimTypes.Role ||
                                c.Type == "http://schemas.microsoft.com/ws/2008/06/identity/claims/role")
                    .Select(c => c.Value)
                    .ToList(),
            };

            // Entra does not always send an email claim, and every consumer downstream
            // keys on email, so the name identifier stands in for a missing one.
            if (string.IsNullOrEmpty(user.Email)) user.Email = user.NameId;

            return user;
        }
    }
}
