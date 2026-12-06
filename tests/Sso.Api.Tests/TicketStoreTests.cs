using Sso.Api;
using Sso.Api.Tickets;

namespace Sso.Api.Tests
{
    // The four properties the README's decisions call security-critical. Three of them
    // live here; the fourth (the return URL allowlist) is in AudienceRegistryTests.
    public class TicketStoreTests
    {
        private static SamlUser User() => new() { NameId = "u1", Email = "user@contoso.test" };

        private static TicketStore StoreAt(DateTimeOffset now, TimeSpan? lifetime = null)
            => new(lifetime ?? TimeSpan.FromSeconds(60), () => now);

        [Fact]
        public void Redeem_returns_the_identity_once()
        {
            var store = StoreAt(DateTimeOffset.UnixEpoch);
            var ticket = store.Issue("contoso", "test", User());

            var first = store.Redeem(ticket.Id, "test");

            Assert.True(first.Succeeded);
            Assert.Equal("contoso", first.Ticket!.Company);
            Assert.Equal("user@contoso.test", first.Ticket.User.Email);
        }

        [Fact]
        public void A_redeemed_ticket_is_dead()
        {
            var store = StoreAt(DateTimeOffset.UnixEpoch);
            var ticket = store.Issue("contoso", "test", User());

            store.Redeem(ticket.Id, "test");
            var replay = store.Redeem(ticket.Id, "test");

            Assert.False(replay.Succeeded);
            Assert.Equal(RedeemFailure.NotFound, replay.Failure);
        }

        [Fact]
        public void Only_one_of_two_concurrent_redemptions_wins()
        {
            // The property a Redeemed flag would not give: with a read-then-write there
            // is a window where both callers see an unredeemed ticket and both proceed.
            var store = new TicketStore(TimeSpan.FromMinutes(5));
            var ids = Enumerable.Range(0, 200)
                .Select(_ => store.Issue("contoso", "test", User()).Id)
                .ToList();

            var wins = 0;
            Parallel.ForEach(ids, id =>
            {
                Parallel.For(0, 8, _ =>
                {
                    if (store.Redeem(id, "test").Succeeded) Interlocked.Increment(ref wins);
                });
            });

            Assert.Equal(ids.Count, wins);
        }

        [Fact]
        public void An_expired_ticket_is_refused()
        {
            var now = DateTimeOffset.UnixEpoch;
            var store = new TicketStore(TimeSpan.FromSeconds(60), () => now);
            var ticket = store.Issue("contoso", "test", User());

            now = now.AddSeconds(61);

            var result = store.Redeem(ticket.Id, "test");

            Assert.False(result.Succeeded);
            Assert.Equal(RedeemFailure.Expired, result.Failure);
        }

        [Fact]
        public void A_ticket_is_still_valid_one_second_before_expiry()
        {
            var now = DateTimeOffset.UnixEpoch;
            var store = new TicketStore(TimeSpan.FromSeconds(60), () => now);
            var ticket = store.Issue("contoso", "test", User());

            now = now.AddSeconds(59);

            Assert.True(store.Redeem(ticket.Id, "test").Succeeded);
        }

        [Fact]
        public void A_ticket_issued_for_one_environment_is_refused_to_another()
        {
            var store = StoreAt(DateTimeOffset.UnixEpoch);
            var ticket = store.Issue("contoso", "test", User());

            var result = store.Redeem(ticket.Id, "live");

            Assert.False(result.Succeeded);
            Assert.Equal(RedeemFailure.WrongAudience, result.Failure);
        }

        [Fact]
        public void A_wrong_audience_attempt_does_not_burn_the_ticket()
        {
            // Otherwise anyone who learns a handle can cancel someone's sign-in by
            // presenting it to the wrong environment.
            var store = StoreAt(DateTimeOffset.UnixEpoch);
            var ticket = store.Issue("contoso", "test", User());

            store.Redeem(ticket.Id, "live");

            Assert.True(store.Redeem(ticket.Id, "test").Succeeded);
        }

        [Fact]
        public void An_unknown_handle_is_refused()
        {
            var store = StoreAt(DateTimeOffset.UnixEpoch);

            Assert.Equal(RedeemFailure.NotFound, store.Redeem("nope", "test").Failure);
            Assert.Equal(RedeemFailure.NotFound, store.Redeem("", "test").Failure);
        }

        [Fact]
        public void Handles_are_unguessable_and_distinct()
        {
            var handles = Enumerable.Range(0, 1000).Select(_ => TicketStore.NewHandle()).ToList();

            Assert.Equal(handles.Count, handles.Distinct(StringComparer.Ordinal).Count());

            // 32 bytes base64url with the padding removed.
            Assert.All(handles, h => Assert.Equal(43, h.Length));
            Assert.All(handles, h => Assert.DoesNotContain('+', h));
            Assert.All(handles, h => Assert.DoesNotContain('/', h));
            Assert.All(handles, h => Assert.DoesNotContain('=', h));
        }

        [Fact]
        public void Abandoned_tickets_do_not_accumulate()
        {
            // Most tickets are never redeemed - a user starts a sign-in and closes the
            // tab - so without the sweep the dictionary grows for the life of the process.
            var now = DateTimeOffset.UnixEpoch;
            var store = new TicketStore(TimeSpan.FromSeconds(60), () => now);

            for (var i = 0; i < 50; i++) store.Issue("contoso", "test", User());
            Assert.Equal(50, store.Count);

            now = now.AddSeconds(61);
            store.Issue("contoso", "test", User());

            Assert.Equal(1, store.Count);
        }
    }
}
