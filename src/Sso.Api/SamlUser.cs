namespace Sso.Api
{
    // The identity the broker vouches for, and the whole of what redemption returns.
    // Membership and authorization stay in each application's own records,
    // so nothing here decides what the user may do - only who they are.
    public class SamlUser
    {
        public string? NameId { get; set; }
        public string? Email { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? DisplayName { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
    }
}
