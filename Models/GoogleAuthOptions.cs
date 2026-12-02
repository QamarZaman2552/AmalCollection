namespace ShoppingApp.Models
{
    /// <summary>
    /// Google OAuth configuration. Credentials are supplied through
    /// user-secrets (development) or environment variables (production)
    /// and are never committed to the repository.
    /// </summary>
    public class GoogleAuthOptions
    {
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }

        /// <summary>True only when both the client id and secret are configured.</summary>
        public bool Enabled { get; set; }
    }
}
