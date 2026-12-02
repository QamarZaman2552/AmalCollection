using System.ComponentModel.DataAnnotations;

namespace ShoppingApp.Models
{
    public class User
    {
        public int Id { get; set; }

        [Required]
        public string FullName { get; set; } = string.Empty;

        [Required, EmailAddress]
        public string Email { get; set; } = string.Empty;

        // Null for accounts that only sign in with Google.
        public string? PasswordHash { get; set; }

        // Google "sub" claim. Null for password-only accounts.
        [MaxLength(255)]
        public string? GoogleId { get; set; }

        public string? Phone { get; set; }

        // "customer" | "admin"
        public string Role { get; set; } = "customer";

        public bool IsLocked { get; set; } = false;
        public int FailedAttempts { get; set; } = 0;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        // Navigation
        public ICollection<CartItem> CartItems { get; set; } = new List<CartItem>();
        public ICollection<Order> Orders { get; set; } = new List<Order>();
        public ICollection<BrowseHistory> BrowseHistories { get; set; } = new List<BrowseHistory>();
    }
}
