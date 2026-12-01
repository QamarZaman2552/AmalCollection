namespace ShoppingApp.Models
{
    /// <summary>All-time coupon redemption and revenue report for the admin panel.</summary>
    public class CouponUsageReport
    {
        public List<CouponUsageRow> Rows { get; set; } = new();

        public int CouponOrders { get; set; }
        public int CompletedOrders { get; set; }
        public int CancelledOrders { get; set; }
        public decimal DiscountGiven { get; set; }
        public decimal NetRevenue { get; set; }
        public decimal TotalNetRevenue { get; set; }

        public decimal AverageOrder => CompletedOrders > 0 ? NetRevenue / CompletedOrders : 0m;
        public decimal RevenueShare => TotalNetRevenue > 0 ? NetRevenue * 100m / TotalNetRevenue : 0m;
    }

    public class CouponUsageRow
    {
        public string Code { get; set; } = "";
        public string? Description { get; set; }

        /// <summary>All orders that redeemed this coupon, including cancelled ones.</summary>
        public int TotalRedemptions { get; set; }
        public int CompletedRedemptions { get; set; }
        public int CancelledOrderCount { get; set; }

        /// <summary>Discount granted across every redemption.</summary>
        public decimal DiscountGiven { get; set; }

        /// <summary>Order totals after discount, excluding cancelled orders.</summary>
        public decimal NetRevenue { get; set; }
        public DateTime? LastUsed { get; set; }

        public decimal AverageOrder => CompletedRedemptions > 0 ? NetRevenue / CompletedRedemptions : 0m;
    }
}
