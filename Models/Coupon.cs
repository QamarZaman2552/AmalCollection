namespace ShoppingApp.Models
{
    public class Coupon
    {
        public int Id { get; set; }

        /// <summary>Stored uppercase, e.g. "EID10".</summary>
        public string Code { get; set; } = "";

        public string? Description { get; set; }

        // "percent" or "fixed"
        public string DiscountType { get; set; } = "percent";

        /// <summary>Percentage (0-100) or a flat PKR amount, depending on DiscountType.</summary>
        public decimal Value { get; set; }

        public decimal MinOrderAmount { get; set; }

        /// <summary>Optional cap for percentage coupons.</summary>
        public decimal? MaxDiscountAmount { get; set; }

        /// <summary>Null means unlimited redemptions.</summary>
        public int? MaxUses { get; set; }

        public int UsedCount { get; set; }

        // Date-only values, compared in Pakistan time (UTC+5).
        public DateTime? StartsAt { get; set; }
        public DateTime? EndsAt { get; set; }

        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
