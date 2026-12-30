using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;

namespace ShoppingApp.Services
{
    /// <summary>
    /// Moves guest cart and wishlist data into a customer's account after sign-in.
    /// Never exceeds current stock and keeps existing account rows intact.
    /// </summary>
    public class GuestAccountMergeService
    {
        private readonly AppDbContext _db;

        public GuestAccountMergeService(AppDbContext db) => _db = db;

        public async Task<(int CartQuantityAdded, int WishlistItemsAdded)> MergeAsync(
            int userId,
            IEnumerable<GuestCartItem>? guestCart,
            IEnumerable<GuestWishlistEntry>? guestWishlist,
            CancellationToken cancellationToken = default)
        {
            if (userId <= 0) return (0, 0);

            var cartLines = (guestCart ?? Enumerable.Empty<GuestCartItem>())
                .Where(i => i.ProductId > 0 && i.Quantity > 0)
                .Select(i => new
                {
                    i.ProductId,
                    i.Quantity,
                    Size = (i.Size ?? "").Trim(),
                    Color = (i.Color ?? "").Trim()
                })
                .GroupBy(i => (i.ProductId, i.Size.ToUpperInvariant(), i.Color.ToUpperInvariant()))
                .Select(g => new CartLine(
                    g.Key.ProductId,
                    g.First().Size,
                    g.First().Color,
                    g.Sum(i => i.Quantity)))
                .OrderBy(i => i.ProductId)
                .ThenBy(i => i.Size)
                .ThenBy(i => i.Color)
                .ToList();

            var wishEntries = (guestWishlist ?? Enumerable.Empty<GuestWishlistEntry>())
                .Where(e => e.ProductId > 0)
                .GroupBy(e => e.ProductId)
                .Select(g => new WishLine(g.Key, g.First().AddedAt))
                .OrderBy(e => e.ProductId)
                .ToList();

            if (cartLines.Count == 0 && wishEntries.Count == 0)
                return (0, 0);

            var productIds = cartLines.Select(i => i.ProductId)
                .Concat(wishEntries.Select(e => e.ProductId))
                .Distinct()
                .ToList();

            var products = await _db.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            var cartQuantityAdded = await MergeCartAsync(userId, cartLines, products, cancellationToken);
            var wishlistItemsAdded = await MergeWishlistAsync(userId, wishEntries, products, cancellationToken);

            if (cartQuantityAdded > 0 || wishlistItemsAdded > 0)
                await _db.SaveChangesAsync(cancellationToken);

            return (cartQuantityAdded, wishlistItemsAdded);
        }

        private async Task<int> MergeCartAsync(
            int userId,
            List<CartLine> lines,
            Dictionary<int, Product> products,
            CancellationToken cancellationToken)
        {
            if (lines.Count == 0) return 0;

            var productIds = lines.Select(l => l.ProductId).Distinct().ToList();
            var existingRows = await _db.CartItems
                .Where(c => c.UserId == userId && productIds.Contains(c.ProductId))
                .ToListAsync(cancellationToken);

            var productQuantities = existingRows
                .GroupBy(c => c.ProductId)
                .ToDictionary(g => g.Key, g => g.Sum(c => c.Quantity));

            var quantityAdded = 0;
            foreach (var line in lines)
            {
                if (!products.TryGetValue(line.ProductId, out var product))
                    continue;

                var currentQuantity = productQuantities.GetValueOrDefault(line.ProductId);
                var available = Math.Max(0, product.Stock - currentQuantity);
                if (available <= 0) continue;

                var take = Math.Min(line.Quantity, available);
                if (take <= 0) continue;

                var existing = existingRows.FirstOrDefault(c =>
                    c.ProductId == line.ProductId &&
                    string.Equals((c.Size ?? "").Trim(), line.Size, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals((c.Color ?? "").Trim(), line.Color, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.Quantity += take;
                }
                else
                {
                    existing = new CartItem
                    {
                        UserId = userId,
                        ProductId = line.ProductId,
                        Quantity = take,
                        Size = line.Size,
                        Color = line.Color
                    };
                    _db.CartItems.Add(existing);
                    existingRows.Add(existing);
                }

                productQuantities[line.ProductId] = currentQuantity + take;
                quantityAdded += take;
            }

            return quantityAdded;
        }

        private async Task<int> MergeWishlistAsync(
            int userId,
            List<WishLine> entries,
            Dictionary<int, Product> products,
            CancellationToken cancellationToken)
        {
            if (entries.Count == 0) return 0;

            var productIds = entries.Select(e => e.ProductId).Distinct().ToList();
            var existingProductIds = await _db.WishlistItems
                .Where(w => w.UserId == userId && productIds.Contains(w.ProductId))
                .Select(w => w.ProductId)
                .ToListAsync(cancellationToken);

            var seen = existingProductIds.ToHashSet();
            var added = 0;
            foreach (var entry in entries)
            {
                if (!products.ContainsKey(entry.ProductId) || !seen.Add(entry.ProductId))
                    continue;

                _db.WishlistItems.Add(new WishlistItem
                {
                    UserId = userId,
                    ProductId = entry.ProductId,
                    AddedAt = NormalizeUtc(entry.AddedAt)
                });
                added++;
            }

            return added;
        }

        private static DateTime NormalizeUtc(DateTime value)
        {
            if (value == default) return DateTime.UtcNow;
            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
            };
        }

        private sealed record CartLine(int ProductId, string Size, string Color, int Quantity);

        private sealed record WishLine(int ProductId, DateTime AddedAt);
    }
}
