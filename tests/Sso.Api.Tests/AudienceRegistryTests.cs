using Microsoft.Extensions.Configuration;

using Sso.Api.Audiences;

namespace Sso.Api.Tests
{
    public class AudienceRegistryTests
    {
        private static AudienceRegistry Registry() => new(new[]
        {
            new Audience
            {
                Key = "test",
                ReturnUrlPrefix = new Uri("https://test.example.com/"),
                ClientSecret = "test-secret",
            },
            new Audience
            {
                Key = "live",
                ReturnUrlPrefix = new Uri("https://live.example.com/"),
                ClientSecret = "live-secret",
            },
        });

        [Theory]
        [InlineData("https://test.example.com/", "test")]
        [InlineData("https://test.example.com/contoso", "test")]
        [InlineData("https://test.example.com/contoso/settings/users", "test")]
        [InlineData("https://TEST.example.com/contoso", "test")]
        [InlineData("https://live.example.com/contoso", "live")]
        public void An_allowed_url_resolves_to_its_environment(string url, string expected)
        {
            Assert.Equal(expected, Registry().ResolveByReturnUrl(url)?.Key);
        }

        [Theory]
        // The one a string prefix check would wave through, and the reason the origin
        // is compared component by component.
        [InlineData("https://test.example.com.evil.test/contoso")]
        [InlineData("https://test.example.com.evil.test/")]
        // A host that merely contains the allowed one.
        [InlineData("https://evil.test/?next=https://test.example.com/")]
        // Credentials in the authority, which some parsers read as the host.
        [InlineData("https://test.example.com@evil.test/")]
        // Downgrade: a ticket in a query string over http is readable in transit.
        [InlineData("http://test.example.com/contoso")]
        // A port nobody configured.
        [InlineData("https://test.example.com:8443/contoso")]
        // Not an environment at all.
        [InlineData("https://old-sso.example.com/contoso")]
        [InlineData("/contoso")]
        [InlineData("javascript:alert(1)")]
        [InlineData("")]
        [InlineData(null)]
        public void A_url_outside_the_allowlist_resolves_to_nothing(string? url)
        {
            Assert.Null(Registry().ResolveByReturnUrl(url));
        }

        [Fact]
        public void A_path_prefix_confines_an_environment_to_its_own_subtree()
        {
            var registry = new AudienceRegistry(new[]
            {
                new Audience
                {
                    Key = "test",
                    ReturnUrlPrefix = new Uri("https://shared.example.com/test/"),
                    ClientSecret = "s",
                },
            });

            Assert.NotNull(registry.ResolveByReturnUrl("https://shared.example.com/test/contoso"));

            // Sibling path that starts with the same characters.
            Assert.Null(registry.ResolveByReturnUrl("https://shared.example.com/testing/contoso"));
            Assert.Null(registry.ResolveByReturnUrl("https://shared.example.com/live/contoso"));
        }

        [Fact]
        public void Configuration_without_an_audience_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => FromSlots());

            Assert.Contains("Sso:Audiences is empty", ex.Message);
        }

        [Fact]
        public void An_audience_without_a_client_secret_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                FromSlots(Slot(0, "test", "https://test.example.com/", "")));

            Assert.Contains("ClientSecret is not configured", ex.Message);
        }

        [Fact]
        public void A_blank_placeholder_audience_is_skipped_not_refused()
        {
            // config/appsettings.json commits more empty slots than a deployment fills,
            // and a deployment can name an environment before it has a prefix and a
            // secret for it. One broker serves them all, so an environment nobody has
            // configured yet must not stop it from starting.
            var registry = FromSlots(
                Slot(0, "test", "https://test.example.com/api/auth/ticket", "s"),
                Slot(1, "live", "", ""),
                Slot(2, "", "", ""));

            Assert.Single(registry.All);
            Assert.NotNull(registry.Find("test"));
            Assert.Null(registry.Find("live"));
        }

        [Fact]
        public void A_half_configured_audience_is_still_refused()
        {
            // The dangerous middle: an allowlist entry with no secret to authenticate
            // redemption against. Skipping this one would be a security hole.
            var ex = Assert.Throws<InvalidOperationException>(() => FromSlots(
                Slot(0, "test", "https://test.example.com/", "s"),
                Slot(1, "live", "https://live.example.com/api/auth/ticket", "")));

            Assert.Contains("ClientSecret is not configured", ex.Message);
        }

        [Fact]
        public void An_audience_without_a_handle_is_refused()
        {
            // A prefix and a secret in a slot with no handle is a slot filled in the
            // wrong place, and no environment could name it to redeem.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                FromSlots(Slot(0, "", "https://test.example.com/", "s")));

            Assert.Contains("Sso:Audiences:0:Handle is not configured", ex.Message);
        }

        [Fact]
        public void Two_slots_with_one_handle_are_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => FromSlots(
                Slot(0, "test", "https://test.example.com/", "s1"),
                Slot(1, "TEST", "https://live.example.com/", "s2")));

            Assert.Contains("Sso:Audiences:1:Handle 'TEST' is already used", ex.Message);
        }

        [Theory]
        [InlineData("test env")]
        [InlineData("test/live")]
        [InlineData("tëst")]
        public void A_handle_other_than_letters_digits_and_hyphens_is_refused(string handle)
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                FromSlots(Slot(0, handle, "https://test.example.com/", "s")));

            Assert.Contains("must be letters, digits and hyphens", ex.Message);
        }

        [Fact]
        public void An_http_prefix_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                FromSlots(Slot(0, "test", "http://test.example.com/", "s")));

            Assert.Contains("must be https", ex.Message);
        }

        [Fact]
        public void A_relative_prefix_is_refused()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                FromSlots(Slot(0, "test", "/contoso", "s")));

            Assert.Contains("not an absolute URL", ex.Message);
        }

        [Fact]
        public void A_well_formed_configuration_binds()
        {
            var registry = FromSlots(
                Slot(0, "test", "https://test.example.com/", "s1"),
                Slot(1, "live", "https://live.example.com/", "s2"));

            Assert.Equal(2, registry.All.Count);
            Assert.Equal("s1", registry.Find("test")!.ClientSecret);
            Assert.Null(registry.Find("demo"));
        }

        [Fact]
        public void Secrets_compare_without_leaking_length_or_prefix()
        {
            Assert.True(SecretComparer.Matches("correct-horse", "correct-horse"));
            Assert.False(SecretComparer.Matches("correct-hors", "correct-horse"));
            Assert.False(SecretComparer.Matches("correct-horsf", "correct-horse"));
            Assert.False(SecretComparer.Matches("", "correct-horse"));
            Assert.False(SecretComparer.Matches(null, "correct-horse"));
        }

        // One audience slot, keyed as Octopus fills it in the committed settings.
        private static KeyValuePair<string, string?>[] Slot(int index, string handle, string prefix, string secret) =>
        [
            new($"Sso:Audiences:{index}:Handle", handle),
            new($"Sso:Audiences:{index}:ReturnUrlPrefix", prefix),
            new($"Sso:Audiences:{index}:ClientSecret", secret),
        ];

        private static AudienceRegistry FromSlots(params KeyValuePair<string, string?>[][] slots)
            => AudienceRegistry.FromConfiguration(
                new ConfigurationBuilder().AddInMemoryCollection(slots.SelectMany(s => s)).Build());
    }
}
