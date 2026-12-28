using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;

namespace ShoppingApp.Services
{
    public class CheckoutService
    {
        private readonly AppDbContext _db;

        public CheckoutService(AppDbContext db) => _db = db;

        public static decimal ComputeCartTotal(IEnumerable<CartItem> items) =>
            items.Sum(i => (i.Product?.FinalPrice ?? 0m) * i.Quantity);

        // Stock is tracked per product, not per size/color row, so cart rows for the
        // same product must be summed before comparing against Product.Stock.
        public static string? FindStockError(IEnumerable<CartItem> items)
        {
            var list = items.ToList();
            if (list.Any(i => i.Product == null))
                return "A product in your cart is no longer available.";

            foreach (var group in list.GroupBy(i => i.ProductId))
            {
                var product = group.First().Product!;
                var cartQty = group.Sum(i => i.Quantity);
                if (cartQty > product.Stock)
                    return $"Not enough stock for \"{product.Name}\". Available: {product.Stock}, in cart: {cartQty}.";
            }

            return null;
        }

        /// <summary>Total discount amount the customer is saving versus list price.</summary>
        public static decimal ComputeSavings(IEnumerable<CartItem> items) =>
            items.Sum(i => i.Product == null
                ? 0m
                : Math.Max(0m, i.Product.Price - i.Product.FinalPrice) * i.Quantity);

        public static decimal ComputeDeliveryCharge(IEnumerable<CartItem> items, SiteSettings? settings)
        {
            var subtotal = ComputeCartTotal(items);
            var anyPaid = items.Any(i => i.Product != null && !i.Product.IsFreeDelivery);

            if (settings != null)
            {
                if (settings.FreeDeliveryThreshold > 0 && subtotal >= settings.FreeDeliveryThreshold)
                    return 0m;
                if (!settings.IsFreeDelivery)
                    return settings.DeliveryCharge;
            }

            if (!anyPaid)
                return 0m;

            // Max product-level charge among paid-delivery items
            return items
                .Where(i => i.Product != null && !i.Product.IsFreeDelivery)
                .Max(i => i.Product!.DeliveryCharge ?? 0m);
        }

        public CheckoutValidation Validate(
            User user,
            IReadOnlyList<CartItem> items,
            string? deliveryAddress,
            string? paymentMethod)
        {
            var cartTotal = ComputeCartTotal(items);

            if (!items.Any() || cartTotal <= 0)
                return CheckoutValidation.Fail("Your cart is empty. Add items before checkout.");

            if (string.IsNullOrWhiteSpace(deliveryAddress))
                return CheckoutValidation.Fail("Delivery address is required.");

            if (string.IsNullOrWhiteSpace(paymentMethod))
                return CheckoutValidation.Fail("Please select a payment method.");

            var stockError = FindStockError(items);
            if (stockError != null)
                return CheckoutValidation.Fail(stockError);

            return CheckoutValidation.Ok(cartTotal);
        }

        public async Task<CheckoutResult> ProcessAsync(
            int userId,
            string deliveryAddress,
            string paymentMethod,
            Coupon? coupon = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var strategy = _db.Database.CreateExecutionStrategy();
                var attempt = 0;

                return await strategy.ExecuteAsync(async ct =>
                {
                    if (attempt++ > 0)
                        _db.ChangeTracker.Clear();

                    await using var tx = await _db.Database.BeginTransactionAsync(ct);

                    var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
                    if (user == null)
                        return CheckoutResult.Fail("User not found.");

                    var items = await _db.CartItems
                        .Include(c => c.Product)
                        .Where(c => c.UserId == userId)
                        .ToListAsync(ct);

                    var validation = Validate(user, items, deliveryAddress, paymentMethod);
                    if (!validation.IsValid)
                        return CheckoutResult.Fail(validation.Error!);

                    var cartTotal = validation.CartTotal!.Value;
                    var settings = await _db.SiteSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    var deliveryCharge = ComputeDeliveryCharge(items, settings);
                    var discount = CouponService.CalculateDiscount(coupon, cartTotal);
                    var grandTotal = Math.Max(0m, cartTotal + deliveryCharge - discount);

                    // Conditional updates inside the transaction guarantee that two
                    // concurrent checkouts can never push stock below zero.
                    var stockChanges = GroupStockChanges(items);
                    var stockError = await DecrementStockAsync(stockChanges, ct);
                    if (stockError != null)
                        return CheckoutResult.Fail(stockError);

                    var order = new Order
                    {
                        UserId = userId,
                        Subtotal = cartTotal,
                        DeliveryCharge = deliveryCharge,
                        DiscountAmount = discount,
                        CouponCode = discount > 0 ? coupon?.Code : null,
                        TotalAmount = grandTotal,
                        DeliveryAddress = deliveryAddress.Trim(),
                        PaymentMethod = paymentMethod.Trim(),
                        Status = "pending",
                        CreatedAt = DateTime.UtcNow
                    };

                    foreach (var item in items)
                    {
                        order.OrderItems.Add(new OrderItem
                        {
                            ProductId = item.ProductId,
                            Quantity = item.Quantity,
                            UnitPrice = item.Product!.FinalPrice,
                            Size = item.Size ?? "",
                            Color = item.Color ?? ""
                        });
                    }

                    order.StatusEvents.Add(new OrderStatusEvent
                    {
                        Status = "pending",
                        CreatedAt = order.CreatedAt
                    });

                    _db.Orders.Add(order);
                    _db.CartItems.RemoveRange(items);
                    var usedCouponId = await IncrementCouponUsageAsync(discount, coupon, ct);
                    SyncTrackedStock(stockChanges);
                    if (usedCouponId.HasValue)
                        SyncTrackedCouponUsage(usedCouponId.Value);
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    return CheckoutResult.Ok(order.Id, order.TotalAmount);
                }, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return CheckoutResult.Fail("Your cart changed while checking out. Please review your cart and try again.");
            }
            catch (Exception ex)
            {
                return CheckoutResult.Fail($"Checkout failed: {ex.Message}");
            }
        }

        public async Task<CheckoutResult> ProcessGuestAsync(
            string guestName,
            string guestPhone,
            string? guestEmail,
            string deliveryAddress,
            string paymentMethod,
            IReadOnlyList<CartItem> items,
            Coupon? coupon = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(guestName) || string.IsNullOrWhiteSpace(guestPhone))
                    return CheckoutResult.Fail("Name and phone are required for guest checkout.");

                guestEmail = guestEmail?.Trim();
                if (string.IsNullOrWhiteSpace(guestEmail))
                    return CheckoutResult.Fail("Email is required for guest checkout.");
                if (!IsValidEmail(guestEmail))
                    return CheckoutResult.Fail("Please enter a valid email address.");

                if (!items.Any() || items.All(i => i.Product == null))
                    return CheckoutResult.Fail("Your cart is empty. Add items before checkout.");

                var stockError = FindStockError(items);
                if (stockError != null)
                    return CheckoutResult.Fail(stockError);

                var strategy = _db.Database.CreateExecutionStrategy();
                var attempt = 0;

                return await strategy.ExecuteAsync(async ct =>
                {
                    if (attempt++ > 0)
                        _db.ChangeTracker.Clear();

                    await using var tx = await _db.Database.BeginTransactionAsync(ct);

                    var cartTotal = ComputeCartTotal(items);
                    var settings = await _db.SiteSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    var deliveryCharge = ComputeDeliveryCharge(items, settings);
                    var discount = CouponService.CalculateDiscount(coupon, cartTotal);
                    var grandTotal = Math.Max(0m, cartTotal + deliveryCharge - discount);

                    // Conditional updates inside the transaction guarantee that two
                    // concurrent checkouts can never push stock below zero.
                    var stockChanges = GroupStockChanges(items);
                    var decrementError = await DecrementStockAsync(stockChanges, ct);
                    if (decrementError != null)
                        return CheckoutResult.Fail(decrementError);

                    var order = new Order
                    {
                        UserId = null,
                        GuestName = guestName.Trim(),
                        GuestPhone = guestPhone.Trim(),
                        GuestEmail = guestEmail,
                        Subtotal = cartTotal,
                        DeliveryCharge = deliveryCharge,
                        DiscountAmount = discount,
                        CouponCode = discount > 0 ? coupon?.Code : null,
                        TotalAmount = grandTotal,
                        DeliveryAddress = deliveryAddress.Trim(),
                        PaymentMethod = paymentMethod.Trim(),
                        Status = "pending",
                        CreatedAt = DateTime.UtcNow
                    };

                    foreach (var item in items)
                    {
                        order.OrderItems.Add(new OrderItem
                        {
                            ProductId = item.ProductId,
                            Quantity = item.Quantity,
                            UnitPrice = item.Product!.FinalPrice,
                            Size = item.Size ?? "",
                            Color = item.Color ?? ""
                        });
                    }

                    order.StatusEvents.Add(new OrderStatusEvent
                    {
                        Status = "pending",
                        CreatedAt = order.CreatedAt
                    });

                    _db.Orders.Add(order);
                    var usedCouponId = await IncrementCouponUsageAsync(discount, coupon, ct);
                    SyncTrackedStock(stockChanges);
                    if (usedCouponId.HasValue)
                        SyncTrackedCouponUsage(usedCouponId.Value);
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    return CheckoutResult.Ok(order.Id, order.TotalAmount);
                }, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return CheckoutResult.Fail("Your cart changed while checking out. Please review your cart and try again.");
            }
            catch (Exception ex)
            {
                return CheckoutResult.Fail($"Checkout failed: {ex.Message}");
            }
        }

        private sealed record StockChange(int ProductId, int Quantity, string ProductName);

        private static List<StockChange> GroupStockChanges(IReadOnlyList<CartItem> items) =>
            items
                .GroupBy(i => i.ProductId)
                .Select(g => new StockChange(
                    g.Key,
                    g.Sum(i => i.Quantity),
                    g.First().Product?.Name ?? "Product"))
                .OrderBy(c => c.ProductId)
                .ToList();

        private async Task<string?> DecrementStockAsync(
            IReadOnlyList<StockChange> changes,
            CancellationToken cancellationToken)
        {
            foreach (var change in changes)
            {
                var productId = change.ProductId;
                var quantity = change.Quantity;

                var affected = await _db.Products
                    .Where(p => p.Id == productId && p.Stock >= quantity)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock - quantity), cancellationToken);

                if (affected == 0)
                {
                    var current = await _db.Products
                        .AsNoTracking()
                        .Where(p => p.Id == productId)
                        .Select(p => new { p.Stock })
                        .FirstOrDefaultAsync(cancellationToken);

                    if (current == null)
                        return $"\"{change.ProductName}\" is no longer available.";

                    return $"Not enough stock for \"{change.ProductName}\". Available: {Math.Max(0, current.Stock)}, in cart: {quantity}.";
                }
            }

            return null;
        }

        private async Task<int?> IncrementCouponUsageAsync(
            decimal discount,
            Coupon? coupon,
            CancellationToken cancellationToken)
        {
            if (discount <= 0 || coupon == null) return null;

            var couponId = coupon.Id;
            var affected = await _db.Coupons
                .Where(c => c.Id == couponId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedCount, c => c.UsedCount + 1), cancellationToken);

            return affected > 0 ? couponId : null;
        }

        private void SyncTrackedStock(IReadOnlyList<StockChange> changes)
        {
            var entries = _db.ChangeTracker.Entries<Product>().ToList();
            foreach (var entry in entries)
            {
                var change = changes.FirstOrDefault(c => c.ProductId == entry.Entity.Id);
                if (change == null) continue;

                var stock = entry.Property(p => p.Stock);
                var newStock = entry.Entity.Stock - change.Quantity;
                stock.CurrentValue = newStock;
                stock.OriginalValue = newStock;
                stock.IsModified = false;
            }
        }

        private void SyncTrackedCouponUsage(int couponId)
        {
            var entries = _db.ChangeTracker.Entries<Coupon>().ToList();
            foreach (var entry in entries)
            {
                if (entry.Entity.Id != couponId) continue;

                var usedCount = entry.Property(c => c.UsedCount);
                var newCount = entry.Entity.UsedCount + 1;
                usedCount.CurrentValue = newCount;
                usedCount.OriginalValue = newCount;
                usedCount.IsModified = false;
            }
        }

        private static bool IsValidEmail(string email)
        {
            if (email.Length > 254) return false;

            var at = email.IndexOf('@');
            if (at < 1 || at != email.LastIndexOf('@')) return false;

            var domain = email[(at + 1)..];
            if (domain.Length < 3 || !domain.Contains('.') ||
                domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains(".."))
                return false;

            var tld = domain[(domain.LastIndexOf('.') + 1)..];
            if (tld.Length < 2) return false;

            try
            {
                var addr = new System.Net.Mail.MailAddress(email);
                return addr.Address == email;
            }
            catch
            {
                return false;
            }
        }
    }

    public sealed class CheckoutValidation
    {
        public bool IsValid { get; init; }
        public string? Error { get; init; }
        public decimal? CartTotal { get; init; }

        public static CheckoutValidation Ok(decimal cartTotal) =>
            new() { IsValid = true, CartTotal = cartTotal };

        public static CheckoutValidation Fail(string error) =>
            new() { IsValid = false, Error = error };
    }

    public sealed class CheckoutResult
    {
        public bool Success { get; init; }
        public string? Error { get; init; }
        public int? OrderId { get; init; }
        public decimal? OrderTotal { get; init; }

        public static CheckoutResult Ok(int orderId, decimal orderTotal) =>
            new() { Success = true, OrderId = orderId, OrderTotal = orderTotal };

        public static CheckoutResult Fail(string error) =>
            new() { Success = false, Error = error };
    }
}
