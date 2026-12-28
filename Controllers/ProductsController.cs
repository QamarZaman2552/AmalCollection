using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;

namespace ShoppingApp.Controllers
{
    public class ProductsController : Controller
    {
        private readonly AppDbContext _db;
        private readonly RecommendationService _rec;
        private readonly ReviewSummaryService _reviews;

        public ProductsController(AppDbContext db, RecommendationService rec, ReviewSummaryService reviews)
        {
            _db = db;
            _rec = rec;
            _reviews = reviews;
        }

        // ─── Homepage / Product List ──────────────────────────────────────
        private const int PageSize = 24;

        public async Task<IActionResult> Index(string? category, string? season, string? fabric, string? size, string? sort,
            decimal? minPrice = null, decimal? maxPrice = null, bool inStock = false, bool onSale = false, int page = 1)
        {
            var query = _db.Products.AsNoTracking();
            if (!string.IsNullOrEmpty(category)) query = query.Where(p => p.Category != null && p.Category.ToLower() == category.ToLower());
            if (!string.IsNullOrEmpty(season))  query = query.Where(p => p.Season != null && p.Season.ToLower() == season.ToLower());
            if (!string.IsNullOrEmpty(fabric))  query = query.Where(p => p.Fabric != null && p.Fabric.ToLower() == fabric.ToLower());
             if (!string.IsNullOrEmpty(size))
             {
                 var s = size.Trim();
                 query = query.Where(p => p.Sizes != null && (
                     p.Sizes == s ||
                     p.Sizes.StartsWith(s + ",") ||
                     p.Sizes.EndsWith("," + s) ||
                     p.Sizes.Contains("," + s + ",")
                 ));
             }

            // Price range (uses the discounted final price)
            if (minPrice.HasValue && minPrice.Value > 0)
                query = query.Where(p => p.Price - (p.Price * p.Discount / 100m) >= minPrice.Value);
            if (maxPrice.HasValue && maxPrice.Value > 0)
                query = query.Where(p => p.Price - (p.Price * p.Discount / 100m) <= maxPrice.Value);

            // Availability / offers
            if (inStock) query = query.Where(p => p.Stock > 0);
            if (onSale)  query = query.Where(p => p.Discount > 0);

            // Sort by price
            query = sort switch
            {
                "price_asc"  => query.OrderBy(p => p.Price * (1 - p.Discount / 100m)),
                "price_desc" => query.OrderByDescending(p => p.Price * (1 - p.Discount / 100m)),
                _            => query.OrderByDescending(p => p.CreatedAt)
            };

            // Count + paginate (24 per page) — only one page of rows is transferred
            var totalCount = await query.CountAsync();
            var pageCount = Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));
            if (page < 1) page = 1;
            if (page > pageCount) page = pageCount;
            var products = await query
                .Skip((page - 1) * PageSize)
                .Take(PageSize)
                .ToListAsync();

            var userId = HttpContext.Session.GetInt32("UserId");
            var recommendations = await _rec.GetRecommendationsAsync(userId, 4);
            ViewBag.Recommendations = recommendations;

            ViewBag.RatingSummaries = await _reviews.GetAsync(
                products.Select(p => p.Id).Concat(recommendations.Select(p => p.Id)));

            ViewBag.HeroSlides = await _db.HeroSlides
                .AsNoTracking()
                .Where(s => s.IsActive)
                .OrderBy(s => s.SortOrder)
                .ToListAsync();

            ViewBag.PromotionalCards = await _db.PromotionalCards
                .AsNoTracking()
                .Where(c => c.IsActive)
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.Id)
                .ToListAsync();

            // Home social proof: real reviews when they exist, plus a style feed
            // built from the latest product photos.
            ViewBag.HomeReviews = await _db.Reviews
                .AsNoTracking()
                .Include(r => r.User)
                .Include(r => r.Product)
                .Where(r => r.Comment != null && r.Comment.Trim() != "")
                .OrderByDescending(r => r.IsVerified)
                .ThenByDescending(r => r.CreatedAt)
                .Take(9)
                .ToListAsync();

            var reviewStats = await _db.Reviews
                .AsNoTracking()
                .GroupBy(r => 1)
                .Select(g => new { Count = g.Count(), Average = g.Average(r => (double)r.Rating) })
                .FirstOrDefaultAsync();
            ViewBag.HomeReviewCount   = reviewStats?.Count ?? 0;
            ViewBag.HomeReviewAverage = reviewStats?.Average ?? 0d;

            ViewBag.FeedProducts = await _db.Products
                .AsNoTracking()
                .Where(p => p.ImagePath != null && p.ImagePath != "")
                .OrderByDescending(p => p.CreatedAt)
                .Take(6)
                .ToListAsync();

            ViewBag.InstagramUrl = (await _db.SiteSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == 1))?.InstagramUrl;

            ViewBag.Categories = await GetFilterValuesAsync(p => p.Category);
            ViewBag.Seasons    = await GetFilterValuesAsync(p => p.Season);
            ViewBag.Fabrics    = await GetFilterValuesAsync(p => p.Fabric);
            ViewBag.Sizes      = new List<string> { "XS", "S", "M", "L", "XL", "XXL" };

            ViewBag.SelectedCategory = category;
            ViewBag.SelectedSeason   = season;
            ViewBag.SelectedFabric   = fabric;
            ViewBag.SelectedSize     = size;
            ViewBag.SelectedSort     = sort ?? "";
            ViewBag.SelectedMinPrice = minPrice;
            ViewBag.SelectedMaxPrice = maxPrice;
            ViewBag.InStockOnly      = inStock;
            ViewBag.OnSaleOnly       = onSale;
            ViewBag.TotalCount = totalCount;
            ViewBag.PageCount  = pageCount;
            ViewBag.Page       = page;
            return View(products);
        }

        // ─── Search ─────────────────────────────────────────────
        public async Task<IActionResult> Search(string q, string? category, string? season)
        {
            if (string.IsNullOrWhiteSpace(q))
                return RedirectToAction("Index");

            var query = _db.Products.AsNoTracking();
            query = query.Where(p => p.Name.Contains(q) ||
                                     (p.Description != null && p.Description.Contains(q)));
            if (!string.IsNullOrEmpty(category)) query = query.Where(p => p.Category != null && p.Category.ToLower() == category.ToLower());
            if (!string.IsNullOrEmpty(season))   query = query.Where(p => p.Season != null && p.Season.ToLower() == season.ToLower());

            var results = await query.ToListAsync();
            ViewBag.Query = q;
            ViewBag.Categories = await GetFilterValuesAsync(p => p.Category);
            ViewBag.Seasons    = await GetFilterValuesAsync(p => p.Season);
            ViewBag.PopularTerms = await GetPopularTermsAsync();
            ViewBag.RatingSummaries = await _reviews.GetAsync(results.Select(p => p.Id));
            return View(results);
        }

        // ─── Live search suggestions (navbar autocomplete) ────────────────
        [HttpGet]
        public async Task<IActionResult> Suggest(string? q, int limit = 6)
        {
            q = (q ?? "").Trim();
            if (limit < 1) limit = 1;
            if (limit > 10) limit = 10;

            // Empty box → only popular terms (used as starter chips).
            if (q.Length < 2)
                return Json(new { products = Array.Empty<object>(), terms = await GetPopularTermsAsync(8) });

            var rows = await _db.Products
                .AsNoTracking()
                .Where(p => p.Stock > 0 && (
                    p.Name.Contains(q) ||
                    (p.Fabric != null && p.Fabric.Contains(q)) ||
                    (p.Category != null && p.Category.Contains(q)) ||
                    (p.Season != null && p.Season.Contains(q))))
                .OrderByDescending(p => p.CreatedAt)
                .Take(limit)
                .Select(p => new { p.Id, p.Name, p.Price, p.Discount, p.ImagePath })
                .ToListAsync();

            var products = rows.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                price = p.Price - (p.Price * p.Discount / 100m),
                image = string.IsNullOrWhiteSpace(p.ImagePath) ? "/images/placeholder.jpg" : p.ImagePath
            }).ToList();

            var terms = await _db.Products
                .AsNoTracking()
                .Where(p => p.Stock > 0 && p.Fabric != null && p.Fabric.Contains(q))
                .GroupBy(p => p.Fabric)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key!)
                .Take(4)
                .ToListAsync();

            return Json(new { products, terms });
        }

        // Most common fabrics — used for popular-search chips.
        private async Task<List<string>> GetPopularTermsAsync(int take = 8)
        {
            return await _db.Products
                .AsNoTracking()
                .Where(p => p.Stock > 0 && p.Fabric != null && p.Fabric != "")
                .GroupBy(p => p.Fabric)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key!)
                .Take(take)
                .ToListAsync();
        }

        // Distinct, trimmed, case-insensitive, sorted, in-stock only.
        // Runs in SQL (DISTINCT + LTRIM/RTRIM) — only the small distinct list
        // comes back, instead of every product row.
        private async Task<List<string>> GetFilterValuesAsync(Expression<Func<Product, string?>> selector)
        {
            var values = await _db.Products
                .AsNoTracking()
                .Where(p => p.Stock > 0)
                .Select(selector)
                .Where(v => v != null && v.Trim() != "")
                .Select(v => v!.Trim())
                .Distinct()
                .ToListAsync();
            return values
                .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // ─── Quick view (product card modal) ─────────────────────
        [HttpGet]
        public async Task<IActionResult> QuickView(int id)
        {
            var product = await _db.Products
                .AsNoTracking()
                .Include(p => p.Images)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (product == null)
                return NotFound(new { ok = false, message = "Product not found." });

            var ratings = await _reviews.GetAsync(new[] { id });
            var rating = ratings.GetValueOrDefault(id);

            static string[] SplitList(string? raw) => (raw ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var sizes = SplitList(product.Sizes);
            var colors = SplitList(product.Colors);

            var cover = ImageUrl.Src(product.ImagePath, 720);
            var gallery = new List<string> { cover };
            foreach (var image in product.Images.OrderBy(i => i.SortOrder).ThenBy(i => i.Id))
            {
                var src = ImageUrl.Src(image.ImagePath, 720);
                if (!gallery.Contains(src)) gallery.Add(src);
            }

            return Json(new
            {
                ok = true,
                id = product.Id,
                name = product.Name,
                description = product.Description ?? "",
                price = product.FinalPrice,
                originalPrice = product.Price,
                discount = product.Discount,
                image = cover,
                imageSrcset = ImageUrl.SrcSet(product.ImagePath, new[] { 480, 720, 960 }),
                images = gallery.Take(4),
                detailUrl = Url.Action("Detail", "Products", new { id = product.Id }),
                category = product.Category ?? "",
                season = product.Season ?? "",
                fabric = product.Fabric ?? "",
                stitchedType = product.StitchedType ?? "",
                pieces = product.Pieces,
                brand = product.Brand ?? "",
                stock = product.Stock,
                inStock = product.Stock > 0,
                sizes,
                colors,
                hasOptions = sizes.Length > 0 || colors.Length > 0,
                rating = Math.Round(rating.Average, 1),
                reviewCount = rating.Count,
                freeDelivery = product.IsFreeDelivery,
                deliveryCharge = product.DeliveryCharge ?? 0m
            });
        }

        // ─── Product Detail ──────────────────────────────────────
        public async Task<IActionResult> Detail(int id)
        {
            var product = await _db.Products
                .AsNoTracking()
                .Include(p => p.Images)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (product == null) return NotFound();

            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId.HasValue)
                await _rec.RecordViewAsync(userId.Value, id);

            // Recently viewed (session-based — works for guests too)
            var rvRaw = HttpContext.Session.GetString("RecentlyViewed") ?? "";
            var rvIds = rvRaw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var n) ? n : 0)
                .Where(n => n > 0).Distinct().ToList();
            rvIds.Remove(id);
            rvIds.Insert(0, id);
            rvIds = rvIds.Take(8).ToList();
            HttpContext.Session.SetString("RecentlyViewed", string.Join(',', rvIds));
            var rvProducts = await _db.Products.AsNoTracking()
                .Where(p => rvIds.Contains(p.Id) && p.Id != id).ToListAsync();
            var recentlyViewed = rvIds
                .Select(fid => rvProducts.FirstOrDefault(p => p.Id == fid))
                .Where(p => p != null)
                .ToList();
            ViewBag.RecentlyViewed = recentlyViewed;

            var cat = product.Category;

            // Same-season pieces, different fabric first: those become the "Complete the Look" pairing.
            var sameSeasonQuery = _db.Products
                .AsNoTracking()
                .Where(p => p.Season == product.Season && p.Id != id && p.Stock > 0);
            if (!string.IsNullOrWhiteSpace(cat))
                sameSeasonQuery = sameSeasonQuery.Where(p => p.Category == cat);

            var sameSeason = await sameSeasonQuery
                .OrderBy(p => p.Fabric == product.Fabric)
                .ThenByDescending(p => p.Discount)
                .ThenBy(p => p.Price)
                .ToListAsync();

            var completeLook = sameSeason
                .Where(p => !string.Equals(p.Fabric, product.Fabric, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToList();
            ViewBag.CompleteLook = completeLook;

            // Keep Related free of anything already shown as a pairing.
            var related = sameSeason
                .Where(p => completeLook.All(c => c.Id != p.Id))
                .Take(4)
                .ToList();
            ViewBag.Related = related;

            // Ratings for the "Complete the Look", "Related" and "Recently viewed" cards
            ViewBag.RatingSummaries = await _reviews.GetAsync(
                completeLook.Select(p => p.Id)
                    .Concat(related.Select(p => p.Id))
                    .Concat(recentlyViewed.Select(p => p!.Id)));

            // Load reviews with user names
            var reviews = await _db.Reviews
                .AsNoTracking()
                .Include(r => r.User)
                .Where(r => r.ProductId == id)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync();

            ViewBag.Reviews       = reviews;
            ViewBag.ReviewCount   = reviews.Count;
            ViewBag.AverageRating = reviews.Any() ? reviews.Average(r => r.Rating) : 0.0;

            // Has the current user already reviewed?
            ViewBag.UserReviewed = userId.HasValue &&
                reviews.Any(r => r.UserId == userId.Value);

            // Has the current user purchased this product? (cancelled orders do not count)
            ViewBag.HasPurchased = userId.HasValue && await _db.OrderItems
                .AnyAsync(oi => oi.ProductId == id && oi.Order != null && oi.Order.UserId == userId.Value
                    && oi.Order.Status.ToLower() != "cancelled");

            return View(product);
        }

        // ─── Submit Review ───────────────────────────────────────
        // Two paths:
        //  1) Logged-in buyer  → verified via their account orders (no extra fields)
        //  2) Anyone (guest)   → order verification: order number + phone/email
        //     used at checkout — no account needed (industry "verified purchase" rule)
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SubmitReview(int productId, int rating, string? comment, int? orderId, string? contact)
        {
            var userId = HttpContext.Session.GetInt32("UserId");

            if (rating < 1 || rating > 5)
            {
                TempData["Error"] = "Please select a star rating.";
                return RedirectToAction("Detail", new { id = productId });
            }

            // Path 1: logged-in buyer (verified via non-cancelled account orders)
            bool hasPurchased = userId.HasValue && _db.OrderItems
                .Any(oi => oi.ProductId == productId && oi.Order != null && oi.Order.UserId == userId.Value
                    && oi.Order.Status.ToLower() != "cancelled");

            if (hasPurchased)
            {
                if (_db.Reviews.Any(r => r.ProductId == productId && r.UserId == userId))
                {
                    TempData["Error"] = "You have already reviewed this product.";
                    return RedirectToAction("Detail", new { id = productId });
                }

                var accountOrder = _db.Orders
                    .Where(o => o.UserId == userId && o.Status.ToLower() != "cancelled"
                        && o.OrderItems.Any(oi => oi.ProductId == productId))
                    .OrderByDescending(o => o.Id)
                    .FirstOrDefault();

                _db.Reviews.Add(new Review
                {
                    ProductId = productId,
                    UserId    = userId,
                    OrderId   = accountOrder?.Id,
                    IsVerified = true,
                    Rating    = rating,
                    Comment   = comment?.Trim(),
                    CreatedAt = DateTime.UtcNow
                });
                _db.SaveChanges();
                TempData["Success"] = "Your review has been submitted. Thank you!";
                return RedirectToAction("Detail", new { id = productId });
            }

            // Path 2: order verification — no login required (guest or non-buyer)
            if (orderId == null || string.IsNullOrWhiteSpace(contact))
            {
                TempData["Error"] = "Enter your order number and the phone or email used at checkout.";
                return RedirectToAction("Detail", new { id = productId });
            }

            var order = _db.Orders
                .Include(o => o.OrderItems)
                .Include(o => o.User)
                .FirstOrDefault(o => o.Id == orderId.Value);

            if (order == null || !order.OrderItems.Any(oi => oi.ProductId == productId))
            {
                TempData["Error"] = "We couldn't find that order with this product. Check your order number.";
                return RedirectToAction("Detail", new { id = productId });
            }

            if (!ContactMatchesOrder(order, contact.Trim()))
            {
                TempData["Error"] = "The phone or email doesn't match this order.";
                return RedirectToAction("Detail", new { id = productId });
            }

            if (IsCancelledStatus(order.Status))
            {
                TempData["Error"] = "This order was cancelled, so it cannot be used to verify a review.";
                return RedirectToAction("Detail", new { id = productId });
            }

            bool alreadyReviewed = _db.Reviews.Any(r => r.OrderId == order.Id && r.ProductId == productId)
                || (userId.HasValue && _db.Reviews.Any(r => r.ProductId == productId && r.UserId == userId.Value));
            if (alreadyReviewed)
            {
                TempData["Error"] = "You have already reviewed this order.";
                return RedirectToAction("Detail", new { id = productId });
            }

            _db.Reviews.Add(new Review
            {
                ProductId = productId,
                UserId    = userId,               // null for guests
                OrderId   = order.Id,
                GuestName = order.GuestName ?? order.User?.FullName ?? "Customer",
                Contact   = contact.Trim(),
                IsVerified = true,
                Rating    = rating,
                Comment   = comment?.Trim(),
                CreatedAt = DateTime.UtcNow
            });
            _db.SaveChanges();
            TempData["Success"] = "Your review has been submitted. Thank you!";
            return RedirectToAction("Detail", new { id = productId });
        }

        // Phone or email match against the order (guest fields or account user)
        private static bool ContactMatchesOrder(Order order, string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return false;

            if (!string.IsNullOrWhiteSpace(order.GuestPhone) && PhonesEqual(order.GuestPhone, input)) return true;
            if (order.User?.Phone != null && PhonesEqual(order.User.Phone, input)) return true;

            if (!string.IsNullOrWhiteSpace(order.GuestEmail) &&
                order.GuestEmail.Trim().Equals(input, StringComparison.OrdinalIgnoreCase)) return true;
            if (order.User?.Email != null &&
                order.User.Email.Trim().Equals(input, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        private static bool PhonesEqual(string a, string b)
        {
            var da = NormalizePhone(a);
            var db = NormalizePhone(b);
            if (da.Length == 0 || db.Length == 0) return false;
            return da == db;
        }

        private static string NormalizePhone(string phone)
        {
            var digits = Digits(phone);
            if (digits.StartsWith("0092"))
                digits = digits[4..];
            else if (digits.Length > 10 && digits.StartsWith("92"))
                digits = digits[2..];
            // 3001234567 and 03001234567 are the same local mobile number.
            if (digits.StartsWith("3") && digits.Length == 10)
                digits = "0" + digits;
            return digits;
        }

        private static bool IsCancelledStatus(string? status) =>
            string.Equals(status?.Trim(), "cancelled", StringComparison.OrdinalIgnoreCase);

        private static string Digits(string s) => Regex.Replace(s, @"\D", "");
    }
}
