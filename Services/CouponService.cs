using ShoppingApp.Data;
using ShoppingApp.Models;

namespace ShoppingApp.Services
{
    public class CouponService
    {
        private readonly AppDbContext _db;

        public CouponService(AppDbContext db) => _db = db;

        public static string Normalize(string? code) =>
            new string((code ?? "")
                .Trim()
                .ToUpperInvariant()
                .Where(c => (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                .ToArray());

        /// <summary>Returns the tracked coupon so a successful checkout can bump UsedCount.</summary>
        public Coupon? Find(string? code)
        {
            var normalized = Normalize(code);
            if (normalized.Length == 0) return null;
            return _db.Coupons.FirstOrDefault(c => c.Code == normalized);
        }

        public static CouponEvaluation Evaluate(Coupon? coupon, decimal subtotal, DateTime? utcNow = null)
        {
            if (coupon == null)
                return CouponEvaluation.Fail("That coupon code is not valid.");

            // Coupon dates are date-only values in Pakistan time.
            var today = (utcNow ?? DateTime.UtcNow).AddHours(5).Date;

            if (!coupon.IsActive)
                return CouponEvaluation.Fail("This coupon is not active right now.");

            if (coupon.StartsAt.HasValue && today < coupon.StartsAt.Value.Date)
                return CouponEvaluation.Fail("This coupon is not active yet.");

            if (coupon.EndsAt.HasValue && today > coupon.EndsAt.Value.Date)
                return CouponEvaluation.Fail("This coupon has expired.");

            if (coupon.MaxUses is > 0 && coupon.UsedCount >= coupon.MaxUses)
                return CouponEvaluation.Fail("This coupon has reached its usage limit.");

            if (coupon.MinOrderAmount > 0 && subtotal < coupon.MinOrderAmount)
            {
                var remaining = coupon.MinOrderAmount - subtotal;
                return CouponEvaluation.Fail(
                    $"Add PKR {remaining:N0} more to use coupon {coupon.Code}.");
            }

            var discount = CalculateDiscount(coupon, subtotal);
            if (discount <= 0)
                return CouponEvaluation.Fail("This coupon does not apply to your order.");

            return CouponEvaluation.Ok(coupon, discount);
        }

        public static decimal CalculateDiscount(Coupon? coupon, decimal subtotal)
        {
            if (coupon == null || subtotal <= 0) return 0m;

            var discount = string.Equals(coupon.DiscountType, "fixed", StringComparison.OrdinalIgnoreCase)
                ? coupon.Value
                : subtotal * coupon.Value / 100m;

            if (coupon.MaxDiscountAmount is > 0 && discount > coupon.MaxDiscountAmount.Value)
                discount = coupon.MaxDiscountAmount.Value;

            discount = Math.Round(discount, 0, MidpointRounding.AwayFromZero);
            return Math.Clamp(discount, 0m, subtotal);
        }
    }

    public sealed class CouponEvaluation
    {
        public bool IsValid { get; init; }
        public string? Error { get; init; }
        public Coupon? Coupon { get; init; }
        public decimal Discount { get; init; }

        public static CouponEvaluation Fail(string error) =>
            new() { Error = error };

        public static CouponEvaluation Ok(Coupon coupon, decimal discount) =>
            new() { IsValid = true, Coupon = coupon, Discount = discount };
    }
}
