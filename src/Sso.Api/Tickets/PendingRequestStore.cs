using System.Collections.Concurrent;

namespace Sso.Api.Tickets
{
    // Where the user is going, held across the round trip to Entra.
    public sealed class PendingRequest
    {
        public required string Id { get; init; }
        public required string Company { get; init; }
        public required string Audience { get; init; }
        public required string ReturnUrl { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    // The SAML spec caps RelayState at 80 bytes, and a whole return URL can be longer,
    // which Entra tolerates but is not owed. Keeping the state
    // here and passing only a handle stays inside the limit whatever the URL looks
    // like, and means the destination is never something the IdP round trip could
    // have altered on the way back.
    public sealed class PendingRequestStore
    {
        private readonly ConcurrentDictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
        private readonly TimeSpan _lifetime;
        private readonly Func<DateTimeOffset> _clock;

        public PendingRequestStore(TimeSpan lifetime, Func<DateTimeOffset>? clock = null)
        {
            _lifetime = lifetime;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public PendingRequest Create(string company, string audience, string returnUrl)
        {
            var now = _clock();
            var request = new PendingRequest
            {
                // 128 bits is plenty for a handle that only has to survive one round
                // trip, and it keeps RelayState at 22 characters.
                Id = TicketStore.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
                Company = company,
                Audience = audience,
                ReturnUrl = returnUrl,
                ExpiresAt = now.Add(_lifetime),
            };

            _pending[request.Id] = request;
            Sweep(now);
            return request;
        }

        public PendingRequest? Take(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (!_pending.TryRemove(id, out var request)) return null;
            return _clock() >= request.ExpiresAt ? null : request;
        }

        public int Count => _pending.Count;

        public void Sweep(DateTimeOffset now)
        {
            foreach (var pair in _pending)
            {
                if (now >= pair.Value.ExpiresAt) _pending.TryRemove(pair.Key, out _);
            }
        }
    }
}
