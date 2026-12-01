namespace ShoppingApp.Models
{
    public class SavedAddress
    {
        public int Id { get; set; }

        public int UserId { get; set; }
        public User? User { get; set; }

        public string FullName { get; set; } = "";
        public string Phone { get; set; } = "";
        public string Address { get; set; } = "";
        public string City { get; set; } = "";
        public string? PostalCode { get; set; }
        public string Country { get; set; } = "Pakistan";

        public bool IsDefault { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
