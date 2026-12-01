namespace ShoppingApp.Models
{
    /// <summary>One status update in an order's tracking history.</summary>
    public class OrderStatusEvent
    {
        public int Id { get; set; }

        public int OrderId { get; set; }
        public Order? Order { get; set; }

        // "pending" | "confirmed" | "shipped" | "delivered" | "cancelled"
        public string Status { get; set; } = "pending";
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
