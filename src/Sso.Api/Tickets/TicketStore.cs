using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Sso.Api.Tickets
{
    // In-memory, which makes single-instance a design constraint rather than an
    // accident: a second instance behind a load balancer would issue tickets one
    // process knows about and redeem against another that does not, and the
    // symptom is an intermittent failed sign-in rather than an obvious outage.
    // Recorded in README.md under Decisions.
    public sealed class TicketStore
    {
        private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
        private readonly TimeSpan _lifetime;
        private readonly Func<DateTimeOffset> _clock;

        public TicketStore(TimeSpan lifetime, Func<DateTimeOffset>? clock = null)
        {
            _lifetime = lifetime;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public Ticket Issue(string company, string audience, SamlUser user)
        {
            var now = _clock();
            var ticket = new Ticket
            {
                Id = NewHandle(),
                Company = company,
                Audience = audience,
                User = user,
                IssuedAt = now,
                ExpiresAt = now.Add(_lifetime),
            };

            _tickets[ticket.Id] = ticket;
            Sweep(now);
            return ticket;
        }

        // Single use is enforced by removal, and by which caller wins the removal.
        // Two concurrent redemptions of the same handle both read the ticket, but
        // only one TryRemove returns true, so only one of them is handed an
        // identity. A Redeemed bool would leave a window between the read and the
        // write where both callers see false.
        public RedeemResult Redeem(string id, string audience)
        {
            if (string.IsNullOrEmpty(id) || !_tickets.TryGetValue(id, out var ticket))
                return RedeemResult.Fail(RedeemFailure.NotFound);

            // Checked before removal on purpose. Burning the ticket on an audience
            // mismatch would let anyone who learns a handle destroy a legitimate
            // sign-in by presenting it to the wrong environment.
            if (!string.Equals(ticket.Audience, audience, StringComparison.OrdinalIgnoreCase))
                return RedeemResult.Fail(RedeemFailure.WrongAudience);

            if (_clock() >= ticket.ExpiresAt)
            {
                _tickets.TryRemove(id, out _);
                return RedeemResult.Fail(RedeemFailure.Expired);
            }

            if (!_tickets.TryRemove(id, out var claimed))
                return RedeemResult.Fail(RedeemFailure.NotFound);

            return RedeemResult.Ok(claimed);
        }

        public int Count => _tickets.Count;

        // Nothing else removes an unredeemed ticket, and the overwhelming majority
        // are never redeemed at all (a user who starts a sign-in and closes the tab).
        // Without this the dictionary grows for the life of the process.
        public void Sweep(DateTimeOffset now)
        {
            foreach (var pair in _tickets)
            {
                if (now >= pair.Value.ExpiresAt) _tickets.TryRemove(pair.Key, out _);
            }
        }

        // 256 bits from the cryptographic generator. The handle is the entire secret
        // between the redirect and the redemption, so it has to be unguessable rather
        // than merely unique - a GUID is neither.
        internal static string NewHandle()
            => Base64Url(RandomNumberGenerator.GetBytes(32));

        internal static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
