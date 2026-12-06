using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Web;
using System.Xml;

using ITfoxtec.Identity.Saml2.Schemas;

namespace Sso.Api.Tests
{
    /// <summary>
    /// The success path, end to end: sign-in, a signed assertion, a ticket, and the
    /// identity that comes back when the ticket is redeemed.
    /// <para>
    /// Every other test in this project covers a refusal. So did the whole
    /// production rehearsal, because the fixed service provider identity means no
    /// real assertion can reach the broker until the cutover. This is the only place
    /// the thing actually works before it has to.
    /// </para>
    /// </summary>
    public class AssertionFlowTests : IDisposable
    {
        private readonly TestIdentityProvider _idp;
        private readonly BrokerFactory _factory;

        public AssertionFlowTests()
        {
            _idp = new TestIdentityProvider(BrokerFactory.Company);
            _factory = new BrokerFactory(_idp);
        }

        public void Dispose()
        {
            _factory.Dispose();
            _idp.Dispose();
        }

        private static IEnumerable<Claim> Claims(
            string email = "worker@contoso.example",
            string? givenName = "Pat",
            string? surname = "Worker",
            string? name = "Pat Worker")
        {
            var claims = new List<Claim>();
            if (email is not null) claims.Add(new Claim(ClaimTypes.Email, email));
            if (givenName is not null) claims.Add(new Claim(ClaimTypes.GivenName, givenName));
            if (surname is not null) claims.Add(new Claim(ClaimTypes.Surname, surname));
            if (name is not null) claims.Add(new Claim(ClaimTypes.Name, name));
            claims.Add(new Claim(ClaimTypes.Role, "operator"));
            return claims;
        }

        /// <summary>Starts a sign-in and returns the redirect to the identity provider.</summary>
        private static async Task<HttpResponseMessage> StartSignIn(
            HttpClient client, string? returnUrl = null, string? company = null)
        {
            var target = returnUrl ?? BrokerFactory.ReturnUrlPrefix;
            var response = await client.GetAsync(
                $"/saml/{company ?? BrokerFactory.Company}/login?return={Uri.EscapeDataString(target)}");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            return response;
        }

        /// <summary>Starts a sign-in and returns the RelayState the broker minted.</summary>
        private static async Task<string> BeginSignIn(
            HttpClient client, string? returnUrl = null, string? company = null)
        {
            var response = await StartSignIn(client, returnUrl, company);

            var query = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
            var relayState = query["RelayState"];
            Assert.False(string.IsNullOrEmpty(relayState), "the broker issued no RelayState.");
            return relayState!;
        }

        /// <summary>
        /// The issuer and the reply address in the AuthnRequest the broker sent to the
        /// identity provider. They are what Entra compares with the Identifier and the
        /// Reply URL registered in the company's application.
        /// </summary>
        private static (string Issuer, string ReplyUrl) SignInRequestIdentity(HttpResponseMessage redirect)
        {
            // The redirect binding carries the request deflated and then base64 encoded.
            var encoded = HttpUtility.ParseQueryString(redirect.Headers.Location!.Query)["SAMLRequest"];
            Assert.False(string.IsNullOrEmpty(encoded), "the redirect carried no SAMLRequest.");

            using var compressed = new MemoryStream(Convert.FromBase64String(encoded!));
            using var inflated = new DeflateStream(compressed, CompressionMode.Decompress);
            using var reader = new StreamReader(inflated);

            var request = new XmlDocument();
            request.LoadXml(reader.ReadToEnd());

            var issuer = request.GetElementsByTagName("Issuer", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!.InnerText;
            var replyUrl = request.DocumentElement!.GetAttribute("AssertionConsumerServiceURL");
            return (issuer, replyUrl);
        }

        private async Task<HttpResponseMessage> PostAssertion(
            HttpClient client, string relayState, string samlResponse, string? company = null)
        {
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["SAMLResponse"] = samlResponse,
                ["RelayState"] = relayState,
            });

            return await client.PostAsync($"/saml/{company ?? BrokerFactory.Company}/acs", form);
        }

        private static string TicketFrom(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            var location = response.Headers.Location!.ToString();
            Assert.StartsWith(BrokerFactory.ReturnUrlPrefix, location);

            var ticket = HttpUtility.ParseQueryString(new Uri(location).Query)["ticket"];
            Assert.False(string.IsNullOrEmpty(ticket), "no ticket on the redirect.");
            return ticket!;
        }

        private async Task<HttpResponseMessage> Redeem(
            HttpClient client, string ticket, string? secret = null, string? audience = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/tickets/redeem")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { ticket }), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("X-Audience", audience ?? BrokerFactory.Audience);
            request.Headers.TryAddWithoutValidation("X-Api-Key", secret ?? BrokerFactory.ClientSecret);

            return await client.SendAsync(request);
        }

        [Fact]
        public async Task A_signed_assertion_produces_a_ticket_that_redeems_to_the_identity()
        {
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var acs = await PostAssertion(client, relayState, assertion);
            var ticket = TicketFrom(acs);

            var redeemed = await Redeem(client, ticket);
            Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);

            using var body = JsonDocument.Parse(await redeemed.Content.ReadAsStringAsync());
            Assert.Equal(BrokerFactory.Company, body.RootElement.GetProperty("company").GetString());

            var user = body.RootElement.GetProperty("user");
            Assert.Equal("worker@contoso.example", user.GetProperty("email").GetString());
            Assert.Equal("Pat", user.GetProperty("firstName").GetString());
            Assert.Equal("Worker", user.GetProperty("lastName").GetString());
            Assert.Equal("Pat Worker", user.GetProperty("displayName").GetString());
            Assert.Contains("operator", user.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        }

        [Fact]
        public async Task The_ticket_lands_on_the_return_url_the_sign_in_asked_for()
        {
            // Not the audience's prefix, but the specific URL under it, so a deep
            // link survives the round trip through the identity provider.
            var client = _factory.CreateNonRedirectingClient();
            var deepLink = $"{BrokerFactory.ReturnUrlPrefix}?next=%2Fcontoso%2Fintegrations";

            var relayState = await BeginSignIn(client, deepLink);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var acs = await PostAssertion(client, relayState, assertion);

            Assert.Equal(HttpStatusCode.Found, acs.StatusCode);
            var location = acs.Headers.Location!.ToString();
            Assert.StartsWith(deepLink, location);
            // Appended with & rather than ?, since the return URL already had a query.
            Assert.Contains("&ticket=", location);
        }

        [Fact]
        public async Task A_sign_in_with_no_return_url_uses_the_configured_default()
        {
            // Contoso publishes the bare /saml/{company}/login across their enterprise,
            // so the link carries no ?return= and never will. It has to work anyway.
            var client = _factory.CreateNonRedirectingClient();

            var begin = await client.GetAsync($"/saml/{BrokerFactory.Company}/login");
            Assert.Equal(HttpStatusCode.Found, begin.StatusCode);

            var relayState = HttpUtility.ParseQueryString(begin.Headers.Location!.Query)["RelayState"];
            Assert.False(string.IsNullOrEmpty(relayState), "the broker issued no RelayState.");

            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());
            var acs = await PostAssertion(client, relayState!, assertion);

            // All the way back to the default destination, not merely as far as the IdP.
            Assert.Equal(HttpStatusCode.Found, acs.StatusCode);
            Assert.StartsWith(BrokerFactory.ReturnUrlPrefix, acs.Headers.Location!.ToString());
            Assert.Contains("ticket=", acs.Headers.Location!.ToString());
        }

        [Fact]
        public async Task A_supplied_return_url_wins_over_the_default()
        {
            // The default is a fallback, not an override. An application's sign-in button
            // always names its environment's ticket endpoint, and on a broker serving
            // several environments that has to keep deciding where the user lands.
            var client = _factory.CreateNonRedirectingClient();
            var deepLink = $"{BrokerFactory.ReturnUrlPrefix}?next=%2Fcontoso%2Fowners";

            var relayState = await BeginSignIn(client, deepLink);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var acs = await PostAssertion(client, relayState, assertion);

            Assert.Equal(HttpStatusCode.Found, acs.StatusCode);
            Assert.StartsWith(deepLink, acs.Headers.Location!.ToString());
        }

        [Fact]
        public async Task A_ticket_is_good_once()
        {
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());
            var ticket = TicketFrom(await PostAssertion(client, relayState, assertion));

            Assert.Equal(HttpStatusCode.OK, (await Redeem(client, ticket)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Redeem(client, ticket)).StatusCode);
        }

        [Fact]
        public async Task A_ticket_cannot_be_redeemed_by_another_environment()
        {
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());
            var ticket = TicketFrom(await PostAssertion(client, relayState, assertion));

            // A real environment key the broker does not know, presented with a
            // credential it cannot check: one answer for both.
            var wrongAudience = await Redeem(client, ticket, secret: "live-secret", audience: "live");
            Assert.Equal(HttpStatusCode.Unauthorized, wrongAudience.StatusCode);

            // And the refusal did not burn the ticket.
            Assert.Equal(HttpStatusCode.OK, (await Redeem(client, ticket)).StatusCode);
        }

        [Fact]
        public async Task An_email_less_assertion_falls_back_to_the_name_id()
        {
            // Entra does not always send an email claim, and everything downstream
            // keys on email. The fallback is easy to lose in a refactor, because
            // nothing else notices.
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(
                BrokerFactory.ServiceProviderEntityId,
                Claims(email: null!),
                nameId: "fallback-name-id");

            var ticket = TicketFrom(await PostAssertion(client, relayState, assertion));
            var redeemed = await Redeem(client, ticket);

            using var body = JsonDocument.Parse(await redeemed.Content.ReadAsStringAsync());
            var user = body.RootElement.GetProperty("user");
            Assert.Equal("fallback-name-id", user.GetProperty("nameId").GetString());
            Assert.Equal("fallback-name-id", user.GetProperty("email").GetString());
        }

        [Fact]
        public async Task A_relay_state_is_good_for_one_assertion()
        {
            // Replaying a captured assertion has to fail even though the assertion
            // itself is still validly signed.
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            TicketFrom(await PostAssertion(client, relayState, assertion));

            var replay = await PostAssertion(client, relayState, assertion);
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        }

        [Fact]
        public async Task A_tampered_relay_state_resolves_to_nothing()
        {
            var client = _factory.CreateNonRedirectingClient();

            await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var response = await PostAssertion(client, "not-a-handle-the-broker-issued", assertion);

            // The destination lives only in the pending record, so an invented
            // handle cannot name a new one.
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task An_assertion_for_one_company_cannot_arrive_on_another()
        {
            using var idp = new TestIdentityProvider(BrokerFactory.Company, "fabrikam");
            using var factory = new BrokerFactory(idp);
            var client = factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            // Sign-in began on contoso; the assertion is posted to fabrikam's ACS.
            // Refused by audience validation before the handler's own company check
            // even runs, because each company's configuration only accepts assertions
            // addressed to its own entity ID.
            var response = await PostAssertion(client, relayState, assertion, company: "fabrikam");

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task A_pinned_company_signs_in_under_the_identity_it_registered()
        {
            // Contoso's Entra application knows old-sso.example.com, not sso.example.com. The request
            // has to name the identity that application holds, or Entra refuses it.
            var client = _factory.CreateNonRedirectingClient();

            var (issuer, replyUrl) = SignInRequestIdentity(await StartSignIn(client));

            Assert.Equal(BrokerFactory.ServiceProviderEntityId, issuer);
            Assert.Equal($"{BrokerFactory.ServiceProviderEntityId}/acs", replyUrl);
        }

        [Fact]
        public async Task A_company_with_no_pinned_identity_takes_the_template()
        {
            // Fabrikam's entry in the settings is blank, which is what a deployment
            // that never filled it looks like. Blank means the template.
            using var idp = new TestIdentityProvider(BrokerFactory.Company, "fabrikam");
            using var factory = new BrokerFactory(idp);
            var client = factory.CreateNonRedirectingClient();
            var identity = BrokerFactory.ServiceProviderUrlTemplate.Replace("{company}", "fabrikam");

            var (issuer, replyUrl) = SignInRequestIdentity(await StartSignIn(client, company: "fabrikam"));
            Assert.Equal(identity, issuer);
            Assert.Equal($"{identity}/acs", replyUrl);

            // And an assertion addressed to that identity is accepted, all the way to a ticket.
            var relayState = await BeginSignIn(client, company: "fabrikam");
            var assertion = idp.SignedResponse(identity, Claims());
            var ticket = TicketFrom(await PostAssertion(client, relayState, assertion, company: "fabrikam"));

            var redeemed = await Redeem(client, ticket);
            using var body = JsonDocument.Parse(await redeemed.Content.ReadAsStringAsync());
            Assert.Equal("fabrikam", body.RootElement.GetProperty("company").GetString());
        }

        [Fact]
        public async Task An_assertion_for_the_template_identity_of_a_pinned_company_is_refused()
        {
            // Contoso is pinned to old-sso.example.com, so an assertion addressed to
            // sso.example.com/saml/contoso was meant for some other registration. The
            // signature is good; the audience is not this broker's for Contoso.
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var templateIdentity = BrokerFactory.ServiceProviderUrlTemplate.Replace("{company}", BrokerFactory.Company);
            var assertion = _idp.SignedResponse(templateIdentity, Claims());

            var response = await PostAssertion(client, relayState, assertion);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task An_unsigned_assertion_is_refused()
        {
            // The signature is the whole basis for believing any of it.
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var unsigned = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(assertion));
            unsigned = System.Text.RegularExpressions.Regex.Replace(
                unsigned, "<(ds:)?Signature.*?</(ds:)?Signature>", "",
                System.Text.RegularExpressions.RegexOptions.Singleline);

            var response = await PostAssertion(
                client, relayState, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(unsigned)));

            // 401 rather than 500: a rejected assertion is the library working, and
            // filing it as a server fault would be the wrong signal to read during a
            // cutover.
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task An_assertion_signed_by_the_wrong_key_is_refused()
        {
            // A valid signature from an identity provider we do not trust.
            using var impostor = new TestIdentityProvider(BrokerFactory.Company);
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = impostor.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());

            var response = await PostAssertion(client, relayState, assertion);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task A_failed_authentication_does_not_produce_a_ticket()
        {
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var refused = _idp.SignedResponse(
                BrokerFactory.ServiceProviderEntityId, Claims(), status: Saml2StatusCodes.Responder);

            var response = await PostAssertion(client, relayState, refused);

            Assert.NotEqual(HttpStatusCode.Found, response.StatusCode);
        }

        [Fact]
        public async Task Outstanding_tickets_are_visible_on_health()
        {
            var client = _factory.CreateNonRedirectingClient();

            var relayState = await BeginSignIn(client);
            var assertion = _idp.SignedResponse(BrokerFactory.ServiceProviderEntityId, Claims());
            var ticket = TicketFrom(await PostAssertion(client, relayState, assertion));

            using (var before = JsonDocument.Parse(await client.GetStringAsync("/diagnostic/health")))
            {
                Assert.Equal(1, before.RootElement.GetProperty("ticketsOutstanding").GetInt32());
            }

            await Redeem(client, ticket);

            using var after = JsonDocument.Parse(await client.GetStringAsync("/diagnostic/health"));
            Assert.Equal(0, after.RootElement.GetProperty("ticketsOutstanding").GetInt32());
        }

        [Fact]
        public async Task Health_names_no_audience_and_no_path()
        {
            // Anyone can call it. Redemption refuses to confirm which audience handles
            // exist, and a list of them here would confirm them all.
            var client = _factory.CreateNonRedirectingClient();

            using var health = JsonDocument.Parse(await client.GetStringAsync("/diagnostic/health"));
            var names = health.RootElement.EnumerateObject().Select(p => p.Name).ToList();

            Assert.Equal(
                ["status", "environment", "version", "ticketsOutstanding", "signInsInFlight"], names);
        }
    }
}
