namespace Sso.Api.Tickets
{
    // What the broker vouches for, held only between the assertion arriving and the
    // environment redeeming it. Deliberately not a token the environment can validate
    // offline: an opaque handle cannot be replayed against a second environment,
    // cannot outlive its record, and carries no signing key that has to be shared.
    public sealed class Ticket
    {
        public required string Id { get; init; }
        public required string Company { get; init; }
        public required string Audience { get; init; }
        public required SamlUser User { get; init; }
        public required DateTimeOffset IssuedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    public enum RedeemFailure
    {
        NotFound,
        Expired,
        WrongAudience,
    }

    public readonly record struct RedeemResult(Ticket? Ticket, RedeemFailure? Failure)
    {
        public bool Succeeded => Ticket is not null;

        public static RedeemResult Ok(Ticket ticket) => new(ticket, null);
        public static RedeemResult Fail(RedeemFailure failure) => new(null, failure);
    }
}
