using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;

namespace ShoppingApp.Controllers
{
    public class WishlistController : Controller
    {
        private readonly AppDbContext _db;
        private readonly GuestWishlistService _guestWish;
        private readonly GuestCartService _guestCart;
        private readonly ReviewSummaryService _reviews;
        private readonly RecommendationService _rec;

        public WishlistController(AppDbContext db, GuestWishlistService guestWish, GuestCartService guestCart,
            ReviewSummaryService reviews, RecommendationService rec)
        {
            _db = db;
            _guestWish = guestWish;
            _guestCart = guestCart;
            _reviews = reviews;
            _rec = rec;
        }

        private int? UserId => HttpContext.Session.GetInt32("UserId");
        private bool IsAdmin => HttpContext.Session.GetString("UserRole") == "admin";

        private List<WishlistItem> HydrateGuest(List<GuestWishlistEntry> entries)
        {
            if (entries.Count == 0) return new List<WishlistItem>();
            var productIds = entries.Select(e => e.ProductId).Distinct().ToList();
            var products = _db.Products.Where(p => productIds.Contains(p.Id)).ToList();
            var items = new List<WishlistItem>();
            foreach (var entry in entries)
            {
                var p = products.FirstOrDefault(x => x.Id == entry.ProductId);
                if (p == null) continue;
                items.Add(new WishlistItem
                {
                    Id = -entry.ProductId,
                    UserId = -1,
                    ProductId = entry.ProductId,
                    AddedAt = entry.AddedAt,
                    Product = p
                });
            }
            return items;
        }

        // ─── View Wishlist ────────────────────────────────────
        public async Task<IActionResult> Index()
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                return RedirectToAction("Index", "Products");
            }

            if (UserId == null)
            {
                var guest = _guestWish.Get(HttpContext.Session);
                var guestItems = HydrateGuest(guest);
                ViewBag.RatingSummaries = await _reviews.GetAsync(
                    guestItems.Where(i => i.Product != null).Select(i => i.ProductId));
                if (guestItems.Count == 0)
                    await LoadRecommendationsAsync();
                return View(guestItems);
            }

            var uid = UserId.Value;
            var items = _db.WishlistItems
                .Include(w => w.Product)
                .Where(w => w.UserId == uid)
                .OrderByDescending(w => w.AddedAt)
                .ToList();

            ViewBag.RatingSummaries = await _reviews.GetAsync(
                items.Where(i => i.Product != null).Select(i => i.ProductId));

            if (items.Count == 0)
                await LoadRecommendationsAsync();

            return View(items);
        }

        // Empty wishlist is a dead end — surface a few products to save.
        private async Task LoadRecommendationsAsync()
        {
            var recs = await _rec.GetRecommendationsAsync(UserId, 4);
            ViewBag.Recommendations = recs;
            var summaries = ViewBag.RatingSummaries as Dictionary<int, RatingSummary>
                ?? new Dictionary<int, RatingSummary>();
            foreach (var kv in await _reviews.GetAsync(recs.Select(p => p.Id)))
                summaries[kv.Key] = kv.Value;
            ViewBag.RatingSummaries = summaries;
        }

        // ─── Toggle (Add/Remove) ──────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Toggle(int productId, string? returnUrl = null)
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
                return RedirectToAction("Detail", "Products", new { id = productId });
            }

            if (UserId == null)
            {
                var guest = _guestWish.Get(HttpContext.Session);
                var existingEntry = guest.FirstOrDefault(e => e.ProductId == productId);
                if (existingEntry != null)
                {
                    guest.Remove(existingEntry);
                    TempData["WishlistMsg"] = "removed";
                }
                else
                {
                    guest.Add(new GuestWishlistEntry
                    {
                        ProductId = productId,
                        AddedAt = DateTime.UtcNow
                    });
                    TempData["WishlistMsg"] = "added";
                }
                _guestWish.Save(HttpContext.Session, guest);

                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                    return Redirect(returnUrl);

                return RedirectToAction("Detail", "Products", new { id = productId });
            }

            var uid = UserId.Value;
            var existing = _db.WishlistItems
                .FirstOrDefault(w => w.UserId == uid && w.ProductId == productId);

            if (existing != null)
            {
                _db.WishlistItems.Remove(existing);
                TempData["WishlistMsg"] = "removed";
            }
            else
            {
                _db.WishlistItems.Add(new WishlistItem
                {
                    UserId    = uid,
                    ProductId = productId,
                    AddedAt   = DateTime.UtcNow
                });
                TempData["WishlistMsg"] = "added";
            }

            _db.SaveChanges();

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);

            return RedirectToAction("Index");
        }

        // ─── Remove From Wishlist ─────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Remove(int productId)
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                return RedirectToAction("Index", "Products");
            }

            if (UserId == null)
            {
                var guest = _guestWish.Get(HttpContext.Session);
                guest.RemoveAll(e => e.ProductId == productId);
                _guestWish.Save(HttpContext.Session, guest);
                TempData["Success"] = "Removed from wishlist.";
                return RedirectToAction("Index");
            }

            var uid = UserId.Value;
            var item = _db.WishlistItems.FirstOrDefault(w => w.UserId == uid && w.ProductId == productId);
            if (item != null) { _db.WishlistItems.Remove(item); _db.SaveChanges(); }
            TempData["Success"] = "Removed from wishlist.";
            return RedirectToAction("Index");
        }

        // ─── Bulk Remove ──────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult BulkRemove(int[] productIds)
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                return RedirectToAction("Index", "Products");
            }

            var ids = (productIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0)
            {
                TempData["Error"] = "Select at least one item first.";
                return RedirectToAction("Index");
            }

            if (UserId == null)
            {
                var guest = _guestWish.Get(HttpContext.Session);
                var removed = guest.RemoveAll(e => ids.Contains(e.ProductId));
                _guestWish.Save(HttpContext.Session, guest);
                TempData["Success"] = removed == 1
                    ? "Removed 1 item from your wishlist."
                    : $"Removed {removed} items from your wishlist.";
                return RedirectToAction("Index");
            }

            var uid = UserId.Value;
            var items = _db.WishlistItems
                .Where(w => w.UserId == uid && ids.Contains(w.ProductId))
                .ToList();
            _db.WishlistItems.RemoveRange(items);
            _db.SaveChanges();

            TempData["Success"] = items.Count == 1
                ? "Removed 1 item from your wishlist."
                : $"Removed {items.Count} items from your wishlist.";
            return RedirectToAction("Index");
        }

        // ─── Bulk Move to Cart ────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult BulkMoveToCart(int[] productIds)
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                return RedirectToAction("Index", "Products");
            }

            var ids = (productIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0)
            {
                TempData["Error"] = "Select at least one item first.";
                return RedirectToAction("Index");
            }

            var products = _db.Products.Where(p => ids.Contains(p.Id)).ToList();

            // Variant products need an explicit size/colour choice, and sold-out items cannot move.
            var movable = products
                .Where(p => p.Stock > 0
                    && string.IsNullOrWhiteSpace(p.Sizes)
                    && string.IsNullOrWhiteSpace(p.Colors))
                .ToList();
            var needsOptions = products.Count(p => p.Stock > 0 &&
                (!string.IsNullOrWhiteSpace(p.Sizes) || !string.IsNullOrWhiteSpace(p.Colors)));
            var outOfStock = products.Count(p => p.Stock <= 0);

            if (movable.Count == 0)
            {
                TempData["Error"] = needsOptions > 0
                    ? "Those items need a size or colour — open each one to choose."
                    : outOfStock > 0
                        ? "The selected items are out of stock."
                        : "Those items are no longer available.";
                return RedirectToAction("Index");
            }

            var movedIds = new HashSet<int>();
            var cartCapped = 0;

            if (UserId == null)
            {
                var guestCart = _guestCart.Get(HttpContext.Session);
                foreach (var p in movable)
                {
                    var cartQty = guestCart.Where(g => g.ProductId == p.Id).Sum(g => g.Quantity);
                    if (cartQty >= p.Stock) { cartCapped++; continue; }

                    var existing = guestCart.FirstOrDefault(g => g.ProductId == p.Id);
                    if (existing != null) existing.Quantity++;
                    else guestCart.Add(new GuestCartItem { ProductId = p.Id, Quantity = 1, Size = "", Color = "" });
                    movedIds.Add(p.Id);
                }

                if (movedIds.Count > 0)
                {
                    _guestCart.Save(HttpContext.Session, guestCart);
                    var guestWish = _guestWish.Get(HttpContext.Session);
                    guestWish.RemoveAll(e => movedIds.Contains(e.ProductId));
                    _guestWish.Save(HttpContext.Session, guestWish);
                }
            }
            else
            {
                var uid = UserId.Value;
                foreach (var p in movable)
                {
                    var cartQty = _db.CartItems
                        .Where(c => c.UserId == uid && c.ProductId == p.Id)
                        .Sum(c => c.Quantity);
                    if (cartQty >= p.Stock) { cartCapped++; continue; }

                    var cartItem = _db.CartItems.FirstOrDefault(c =>
                        c.UserId == uid && c.ProductId == p.Id && c.Size == "" && c.Color == "");
                    if (cartItem != null) cartItem.Quantity++;
                    else
                    {
                        _db.CartItems.Add(new CartItem
                        {
                            UserId = uid,
                            ProductId = p.Id,
                            Quantity = 1,
                            Size = "",
                            Color = ""
                        });
                    }
                    movedIds.Add(p.Id);
                }

                if (movedIds.Count > 0)
                {
                    var wish = _db.WishlistItems
                        .Where(w => w.UserId == uid && movedIds.Contains(w.ProductId))
                        .ToList();
                    _db.WishlistItems.RemoveRange(wish);
                    _db.SaveChanges();
                }
            }

            if (movedIds.Count == 0)
            {
                TempData["Error"] = "These items are already at the maximum available stock in your cart.";
                return RedirectToAction("Index");
            }

            TempData["Success"] = movedIds.Count == 1
                ? "1 item moved to your cart."
                : $"{movedIds.Count} items moved to your cart.";

            var stayed = new List<string>();
            if (needsOptions > 0)
                stayed.Add(needsOptions == 1 ? "1 needs a size or colour" : $"{needsOptions} need a size or colour");
            if (outOfStock > 0)
                stayed.Add(outOfStock == 1 ? "1 is out of stock" : $"{outOfStock} are out of stock");
            if (cartCapped > 0)
                stayed.Add(cartCapped == 1
                    ? "1 is already at the maximum stock in your cart"
                    : $"{cartCapped} are already at the maximum stock in your cart");
            if (stayed.Count > 0)
                TempData["Error"] = string.Join("; ", stayed) + " — " +
                    (needsOptions + outOfStock + cartCapped == 1 ? "it stayed" : "they stayed") + " in your wishlist.";

            return RedirectToAction("Index", "Cart");
        }

        // ─── Move to Cart ─────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MoveToCart(int productId)
        {
            if (IsAdmin)
            {
                TempData["Error"] = "Admins do not use the wishlist.";
                return RedirectToAction("Index", "Products");
            }

            var product = _db.Products.FirstOrDefault(p => p.Id == productId);
            if (product == null || product.Stock <= 0)
            {
                TempData["Error"] = "Product is out of stock.";
                return RedirectToAction("Index");
            }

            // Variant products need an explicit size/color choice before they can go in the cart.
            if (!string.IsNullOrWhiteSpace(product.Sizes) || !string.IsNullOrWhiteSpace(product.Colors))
            {
                TempData["Error"] = "Please choose the available size/color options for this product first.";
                return RedirectToAction("Detail", "Products", new { id = productId });
            }

            if (UserId == null)
            {
                var guestWish = _guestWish.Get(HttpContext.Session);
                var guestCart = _guestCart.Get(HttpContext.Session);
                var cartQty = guestCart.Where(g => g.ProductId == productId).Sum(g => g.Quantity);
                if (cartQty >= product.Stock)
                {
                    TempData["Error"] = $"Not enough stock for \"{product.Name}\". Maximum: {product.Stock}.";
                    return RedirectToAction("Index", "Cart");
                }
                var existing = guestCart.FirstOrDefault(g => g.ProductId == productId);
                if (existing != null) existing.Quantity++;
                else guestCart.Add(new GuestCartItem { ProductId = productId, Quantity = 1, Size = "", Color = "" });
                guestWish.RemoveAll(e => e.ProductId == productId);
                _guestCart.Save(HttpContext.Session, guestCart);
                _guestWish.Save(HttpContext.Session, guestWish);
                TempData["Success"] = $"{product.Name} moved to cart!";
                return RedirectToAction("Index", "Cart");
            }

            var uid = UserId.Value;
            var currentQty = _db.CartItems
                .Where(c => c.UserId == uid && c.ProductId == productId)
                .Sum(c => c.Quantity);
            if (currentQty >= product.Stock)
            {
                TempData["Error"] = $"Not enough stock for \"{product.Name}\". Maximum: {product.Stock}.";
                return RedirectToAction("Index", "Cart");
            }

            var cartItem = _db.CartItems.FirstOrDefault(c => c.UserId == uid && c.ProductId == productId && c.Size == "" && c.Color == "");
            if (cartItem != null) cartItem.Quantity++;
            else _db.CartItems.Add(new CartItem { UserId = uid, ProductId = productId, Quantity = 1, Size = "", Color = "" });

            var wish = _db.WishlistItems.FirstOrDefault(w => w.UserId == uid && w.ProductId == productId);
            if (wish != null) _db.WishlistItems.Remove(wish);

            _db.SaveChanges();
            TempData["Success"] = $"{product.Name} moved to cart!";
            return RedirectToAction("Index", "Cart");
        }

        // ─── Public shared wishlist ───────────────────────────
        [HttpGet]
        public async Task<IActionResult> Shared(string? ids)
        {
            var idList = (ids ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out var n) ? n : 0)
                .Where(n => n > 0)
                .Distinct()
                .Take(50)
                .ToList();

            ViewData["Title"] = "Shared Wishlist";

            if (idList.Count == 0)
                return View(new List<Product>());

            var products = await _db.Products
                .AsNoTracking()
                .Where(p => idList.Contains(p.Id))
                .ToListAsync();

            // Preserve the order the sender saved them in.
            var ordered = idList
                .Select(fid => products.FirstOrDefault(p => p.Id == fid))
                .Where(p => p != null)
                .Select(p => p!)
                .ToList();

            ViewBag.RatingSummaries = await _reviews.GetAsync(ordered.Select(p => p.Id));
            return View(ordered);
        }

        // ─── Count (for badge) ────────────────────────────────
        public IActionResult Count()
        {
            if (UserId == null) return Json(_guestWish.Count(HttpContext.Session));
            var uid = UserId.Value;
            var count = _db.WishlistItems.Count(w => w.UserId == uid);
            return Json(count);
        }
    }
}
