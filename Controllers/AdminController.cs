using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;

namespace ShoppingApp.Controllers
{
    public class AdminController : Controller
    {
        private readonly AppDbContext _db;
        private readonly IImageService _imageService;
        private readonly IEmailSender _emailSender;
        private readonly EmailSettings _emailSettings;
        private readonly ILogger<AdminController> _logger;

        public AdminController(AppDbContext db, IImageService imageService, IEmailSender emailSender, EmailSettings emailSettings, ILogger<AdminController> logger)
        {
            _db = db;
            _imageService = imageService;
            _emailSender = emailSender;
            _emailSettings = emailSettings;
            _logger = logger;
        }

        private string SiteUrl => $"{Request.Scheme}://{Request.Host}";

        private string Logo => EmailTemplates.GetLogoUrl(SiteUrl);

        private bool IsAdmin => HttpContext.Session.GetString("UserRole") == "admin";

        private void EnsureCategoriesViewBag()
        {
            ViewBag.Categories = _db.Categories.OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToList();
        }

        private static readonly string[] AllSizes = { "XS", "S", "M", "L", "XL", "XXL", "Unstitched" };

        // Products at or below this stock level are surfaced on the products page.
        private const int LowStockThreshold = 5;

        private void EnsurePromoLinkViewBag()
        {
            var products = _db.Products.OrderBy(p => p.Name).ToList();
            ViewBag.PromoProducts = products
                .Select(p => new Microsoft.AspNetCore.Mvc.Rendering.SelectListItem
                {
                    Value = p.Id.ToString(),
                    Text = $"{p.Name} — PKR {p.FinalPrice:N0}"
                })
                .ToList();
            ViewBag.PromoCategories = _db.Products
                .Where(p => p.Category != null && p.Category != "")
                .Select(p => p.Category!)
                .Distinct()
                .OrderBy(c => c)
                .ToList();
        }

        // ─── Product List ─────────────────────────────────────────
        public IActionResult Products()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var products = _db.Products.OrderByDescending(p => p.CreatedAt).ToList();
            // Anything at five units or fewer needs a restock decision; zero goes red.
            ViewBag.LowStock = products
                .Where(p => p.Stock <= LowStockThreshold)
                .OrderBy(p => p.Stock)
                .ThenBy(p => p.Name)
                .ToList();
            return View(products);
        }

        // ─── Add Product ──────────────────────────────────────────
        [HttpGet]
        public IActionResult Add()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            EnsureCategoriesViewBag();
            return View(new Product());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Add(Product product, IFormFileCollection? imageFiles, bool IsFreeDelivery = true, decimal? DeliveryCharge = null)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            EnsureCategoriesViewBag();

            product.IsFreeDelivery = IsFreeDelivery;
            product.DeliveryCharge = IsFreeDelivery ? null : DeliveryCharge;

            var files = (imageFiles ?? new FormFileCollection())
                .Where(f => f != null && f.Length > 0)
                .Take(5)
                .ToList();

            if (files.Count > 0)
            {
                var first = await _imageService.UploadAsync(files[0]);
                product.ImagePath = first;
                for (int i = 0; i < files.Count; i++)
                {
                    var path = i == 0 ? first : await _imageService.UploadAsync(files[i]);
                    product.Images.Add(new ProductImage { ImagePath = path, SortOrder = i });
                }
            }

            _db.Products.Add(product);
            _db.SaveChanges();
            TempData["Success"] = "Product added successfully!";
            return RedirectToAction("Products");
        }

        // ─── Edit Product ─────────────────────────────────────────
        [HttpGet]
        public IActionResult Edit(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            EnsureCategoriesViewBag();
            var product = _db.Products.Include(p => p.Images).FirstOrDefault(p => p.Id == id);
            if (product == null) return NotFound();
            return View(product);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(Product updated, IFormFileCollection? imageFiles, bool IsFreeDelivery = true, decimal? DeliveryCharge = null)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            EnsureCategoriesViewBag();
            var product = _db.Products.Include(p => p.Images).FirstOrDefault(p => p.Id == updated.Id);
            if (product == null) return NotFound();

            product.Name = updated.Name;
            product.Description = updated.Description;
            product.Price = updated.Price;
            product.Discount = updated.Discount;
            product.Stock = updated.Stock;
            product.Category = updated.Category;
            product.Brand = updated.Brand;
            product.Season = updated.Season;
            product.Fabric = updated.Fabric;
            product.Sizes = updated.Sizes;
            product.Colors = updated.Colors;
            product.StitchedType = updated.StitchedType;
            product.Pieces = updated.Pieces;
            product.IsFreeDelivery = IsFreeDelivery;
            product.DeliveryCharge = IsFreeDelivery ? null : DeliveryCharge;

            var files = (imageFiles ?? new FormFileCollection())
                .Where(f => f != null && f.Length > 0)
                .ToList();

            var remaining = 5 - product.Images.Count;
            if (files.Count > 0 && remaining > 0)
            {
                var toUpload = files.Take(remaining).ToList();
                for (int i = 0; i < toUpload.Count; i++)
                {
                    var path = await _imageService.UploadAsync(toUpload[i]);
                    var sort = product.Images.Count == 0 && i == 0
                        ? 0
                        : (product.Images.Any() ? product.Images.Max(x => x.SortOrder) + 1 + i : i);
                    // normalize if no cover yet
                    if (!product.Images.Any(x => x.SortOrder == 0))
                        sort = 0;
                    product.Images.Add(new ProductImage { ImagePath = path, SortOrder = sort });
                }

                var cover = product.Images.OrderBy(i => i.SortOrder).FirstOrDefault();
                if (cover != null)
                    product.ImagePath = cover.ImagePath;
            }

            _db.SaveChanges();
            TempData["Success"] = "Product updated!";
            return RedirectToAction("Products");
        }

        // ─── Delete Product Image ─────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteProductImage(int imageId)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var img = _db.ProductImages.Include(i => i.Product).FirstOrDefault(i => i.Id == imageId);
            if (img == null || img.Product == null) return RedirectToAction("Products");

            var productId = img.ProductId;
            var wasCover = img.SortOrder == 0 || img.Product.ImagePath == img.ImagePath;

            _db.ProductImages.Remove(img);
            _db.SaveChanges();

            var product = _db.Products.Include(p => p.Images).First(p => p.Id == productId);
            var remaining = product.Images.OrderBy(i => i.SortOrder).ToList();
            if (wasCover)
            {
                product.ImagePath = remaining.FirstOrDefault()?.ImagePath;
                // promote first remaining to cover
                if (remaining.Any())
                {
                    foreach (var im in remaining)
                        if (im.Id != remaining[0].Id && im.SortOrder == 0) im.SortOrder = 1;
                    remaining[0].SortOrder = 0;
                }
            }
            _db.SaveChanges();

            TempData["Success"] = "Image removed.";
            return RedirectToAction("Edit", new { id = productId });
        }

        // ─── Delete Product ───────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Delete(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var product = _db.Products.Include(p => p.Images).FirstOrDefault(p => p.Id == id);
            if (product == null)
            {
                TempData["Error"] = "That product no longer exists.";
                return RedirectToAction("Products");
            }
            // OrderItems cascade with the product, which would erase items from past orders.
            if (_db.OrderItems.Any(oi => oi.ProductId == id))
            {
                TempData["Error"] = $"\"{product.Name}\" is part of existing orders and cannot be deleted. Set its stock to 0 to stop selling it.";
                return RedirectToAction("Products");
            }
            _db.ProductImages.RemoveRange(product.Images);
            _db.Products.Remove(product);
            _db.SaveChanges();
            TempData["Success"] = "Product deleted.";
            return RedirectToAction("Products");
        }

        // ─── Categories CRUD ──────────────────────────────────────
        public IActionResult Categories()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var cats = _db.Categories.OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToList();
            ViewBag.ProductCounts = _db.Products
                .Where(p => p.Category != null)
                .GroupBy(p => p.Category!)
                .ToDictionary(g => g.Key, g => g.Count());
            return View(cats);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AddCategory(string name, int sortOrder = 0)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            name = (name ?? "").Trim();
            if (string.IsNullOrEmpty(name))
            {
                TempData["Error"] = "Category name is required.";
                return RedirectToAction("Categories");
            }
            if (_db.Categories.Any(c => c.Name.ToLower() == name.ToLower()))
            {
                TempData["Error"] = "Category already exists.";
                return RedirectToAction("Categories");
            }
            _db.Categories.Add(new Category { Name = name, SortOrder = sortOrder, IsActive = true });
            _db.SaveChanges();
            TempData["Success"] = "Category added.";
            return RedirectToAction("Categories");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult EditCategory(int id, string name, int sortOrder = 0, bool isActive = true)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var cat = _db.Categories.FirstOrDefault(c => c.Id == id);
            if (cat == null) return RedirectToAction("Categories");

            var newName = (name ?? "").Trim();
            if (string.IsNullOrEmpty(newName))
            {
                TempData["Error"] = "Name required.";
                return RedirectToAction("Categories");
            }
            if (_db.Categories.Any(c => c.Id != id && c.Name.ToLower() == newName.ToLower()))
            {
                TempData["Error"] = "A category with that name already exists.";
                return RedirectToAction("Categories");
            }

            // If renaming (including case-only changes), update products that used old name
            if (!string.Equals(cat.Name, newName, StringComparison.Ordinal))
            {
                var old = cat.Name;
                var products = _db.Products.Where(p => p.Category == old).ToList();
                foreach (var p in products) p.Category = newName;
            }

            cat.Name = newName;
            cat.SortOrder = sortOrder;
            cat.IsActive = isActive;
            _db.SaveChanges();
            TempData["Success"] = "Category updated.";
            return RedirectToAction("Categories");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteCategory(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var cat = _db.Categories.FirstOrDefault(c => c.Id == id);
            if (cat != null)
            {
                // Clear category from products using it
                var products = _db.Products.Where(p => p.Category == cat.Name).ToList();
                foreach (var p in products) p.Category = null;
                _db.Categories.Remove(cat);
                _db.SaveChanges();
                TempData["Success"] = "Category deleted.";
            }
            return RedirectToAction("Categories");
        }

        // ─── Site Settings ────────────────────────────────────────
        public IActionResult Settings()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var s = _db.SiteSettings.FirstOrDefault(x => x.Id == 1);
            if (s == null)
            {
                s = new SiteSettings { Id = 1 };
                _db.SiteSettings.Add(s);
                _db.SaveChanges();
            }
            return View(s);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Settings(SiteSettings model)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var s = _db.SiteSettings.FirstOrDefault(x => x.Id == 1);
            if (s == null)
            {
                s = new SiteSettings { Id = 1 };
                _db.SiteSettings.Add(s);
            }
            s.IsFreeDelivery = model.IsFreeDelivery;
            s.DeliveryCharge = model.DeliveryCharge;
            s.FreeDeliveryThreshold = model.FreeDeliveryThreshold;
            s.CodEnabled = model.CodEnabled;
            s.ContactPhone = model.ContactPhone;
            s.ContactWhatsapp = model.ContactWhatsapp;
            s.ContactEmail = model.ContactEmail;
            s.InstagramUrl = model.InstagramUrl;
            s.FacebookUrl = model.FacebookUrl;
            s.TikTokUrl = model.TikTokUrl;
            _db.SaveChanges();
            TempData["Success"] = "Settings saved.";
            return RedirectToAction("Settings");
        }

        // ─── View Chatbot Logs ────────────────────────────────────
        public IActionResult ChatLogs()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var logs = _db.ChatbotLogs.OrderByDescending(l => l.Timestamp).Take(200).ToList();
            return View(logs);
        }

        // ─── Orders Management (Shipping Details) ─────────────────
        public IActionResult Orders()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var orders = _db.Orders
                .Include(o => o.User)
                .Include(o => o.OrderItems)
                    .ThenInclude(oi => oi.Product)
                .OrderByDescending(o => o.CreatedAt)
                .ToList();

            return View(orders);
        }

        // ─── Export orders as CSV ─────────────────────────────────────────
        [HttpGet]
        public IActionResult ExportOrders()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var orders = _db.Orders
                .Include(o => o.User)
                .Include(o => o.OrderItems)
                    .ThenInclude(oi => oi.Product)
                .OrderByDescending(o => o.CreatedAt)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine("Order #,Date (PKT),Customer,Email,Phone,Address,Payment,Items,Quantity,Subtotal,Delivery,Discount,Coupon,Total,Status");

            foreach (var o in orders)
            {
                var items = string.Join("; ", o.OrderItems.Select(oi =>
                {
                    var variant = string.Join(" / ", new[] { oi.Size, oi.Color }.Where(v => !string.IsNullOrWhiteSpace(v)));
                    var name = oi.Product?.Name ?? "Product";
                    return variant.Length > 0 ? $"{name} ({variant}) x{oi.Quantity}" : $"{name} x{oi.Quantity}";
                }));
                var customer = o.User?.FullName ?? o.GuestName ?? "Guest";
                var email = o.User?.Email ?? o.GuestEmail;
                var phone = o.User?.Phone ?? o.GuestPhone;

                sb.Append(Cell(o.Id.ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.CreatedAt.AddHours(5).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(customer)).Append(',')
                  .Append(Cell(email)).Append(',')
                  .Append(Cell(phone)).Append(',')
                  .Append(Cell(o.DeliveryAddress)).Append(',')
                  .Append(Cell(o.PaymentMethod)).Append(',')
                  .Append(Cell(items)).Append(',')
                  .Append(Cell(o.OrderItems.Sum(oi => oi.Quantity).ToString(CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.Subtotal.ToString("0.00", CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.DeliveryCharge.ToString("0.00", CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.DiscountAmount.ToString("0.00", CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.CouponCode)).Append(',')
                  .Append(Cell(o.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture))).Append(',')
                  .Append(Cell(o.Status))
                  .AppendLine();
            }

            // BOM keeps Excel from reading the file as the system code page.
            var bytes = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(sb.ToString()))
                .ToArray();
            var fileName = $"amal-orders-{DateTime.UtcNow.AddHours(5):yyyy-MM-dd}.csv";
            return File(bytes, "text/csv; charset=utf-8", fileName);
        }

        /// <summary>
        /// Quotes one CSV cell and neutralises spreadsheet formulas and bidi text.
        /// </summary>
        private static string Cell(string? value)
        {
            value ??= "";

            // Spreadsheet apps execute cells that start with any of these.
            if (value.Length > 0 && (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'))
                value = "'" + value;

            // Anchor right-to-left text so Excel keeps the columns left to right.
            if (value.Length > 0 && ((value[0] >= '\u0590' && value[0] <= '\u08FF') || value[0] is '\u200F' or '\u061C'))
                value = "\u200E" + value;

            value = value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        // ─── Newsletter subscribers ───────────────────────────────────────
        public IActionResult Subscribers()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var subscribers = _db.NewsletterSubscribers
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
            return View(subscribers);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteSubscriber(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var subscriber = _db.NewsletterSubscribers.Find(id);
            if (subscriber != null)
            {
                _db.NewsletterSubscribers.Remove(subscriber);
                _db.SaveChanges();
                TempData["Success"] = "Subscriber removed.";
            }
            return RedirectToAction("Subscribers");
        }

        [HttpGet]
        public IActionResult ExportSubscribers()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var subscribers = _db.NewsletterSubscribers
                .OrderByDescending(s => s.CreatedAt)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine("Email,Subscribed (PKT)");
            foreach (var s in subscribers)
            {
                sb.Append(Cell(s.Email)).Append(',')
                  .Append(Cell(s.CreatedAt.AddHours(5).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
                  .AppendLine();
            }

            var bytes = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(sb.ToString()))
                .ToArray();
            var fileName = $"amal-subscribers-{DateTime.UtcNow.AddHours(5):yyyy-MM-dd}.csv";
            return File(bytes, "text/csv; charset=utf-8", fileName);
        }

        // Update Order Status
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateStatus(int id, string status)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var allowed = new[] { "pending", "confirmed", "shipped", "delivered", "cancelled" };
            if (!allowed.Contains(status))
            {
                TempData["Error"] = "Invalid status.";
                return RedirectToAction("Orders");
            }

            var order = _db.Orders
                .Include(o => o.User)
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .FirstOrDefault(o => o.Id == id);

            if (order == null)
            {
                TempData["Error"] = $"Order #{id} was not found.";
                return RedirectToAction("Orders");
            }

            if (string.Equals(order.Status, status, StringComparison.OrdinalIgnoreCase))
            {
                TempData["Success"] = $"Order #{id} is already {status}.";
                return RedirectToAction("Orders");
            }

            order.Status = status;
            _db.OrderStatusEvents.Add(new OrderStatusEvent
            {
                OrderId = order.Id,
                Status = status,
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            TempData["Success"] = $"Order #{id} status updated to {status}.";

            if (status != "pending")
            {
                var toEmail = !string.IsNullOrWhiteSpace(order.GuestEmail) ? order.GuestEmail : order.User?.Email;
                var customerName = !string.IsNullOrWhiteSpace(order.GuestName) ? order.GuestName : order.User?.FullName ?? "Customer";

                if (!string.IsNullOrWhiteSpace(toEmail))
                {
                    var statusWord = char.ToUpperInvariant(status[0]) + status[1..];
                    try
                    {
                        await _emailSender.SendAsync(
                            toEmail.Trim(),
                            $"Amal Collection Order #{order.Id} — {statusWord}",
                            EmailTemplates.OrderStatusUpdate(customerName, order, Logo, SiteUrl));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Order status email ({Status}) failed for order #{OrderId}", status, order.Id);
                    }
                }
            }
            return RedirectToAction("Orders");
        }

        // ─── Shop Analytics ───────────────────────────────────────
        public IActionResult Analytics()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var allOrders = _db.Orders.AsNoTracking().ToList();
            // Cancelled orders stay in order counts but must not inflate revenue.
            var revenueOrders = allOrders
                .Where(o => !string.Equals(o.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Buckets follow Pakistan time like the rest of the admin panel.
            var nowPkt = DateTime.UtcNow.AddHours(5);

            // ── Monthly (last 12 months) ──────────────────────────
            var monthlyLabels  = new List<string>();
            var monthlySales   = new List<decimal>();
            var monthlyOrders  = new List<int>();

            var currentMonth = new DateTime(nowPkt.Year, nowPkt.Month, 1);
            for (int i = 11; i >= 0; i--)
            {
                var month = currentMonth.AddMonths(-i);
                var label = month.ToString("MMM yyyy", CultureInfo.InvariantCulture);
                var sales = revenueOrders
                    .Where(o =>
                    {
                        var pkt = o.CreatedAt.AddHours(5);
                        return pkt.Year == month.Year && pkt.Month == month.Month;
                    })
                    .Sum(o => o.TotalAmount);
                var count = allOrders
                    .Count(o =>
                    {
                        var pkt = o.CreatedAt.AddHours(5);
                        return pkt.Year == month.Year && pkt.Month == month.Month;
                    });

                monthlyLabels.Add(label);
                monthlySales.Add(sales);
                monthlyOrders.Add(count);
            }

            // ── Weekly (last 8 weeks) ─────────────────────────────
            var weeklyLabels  = new List<string>();
            var weeklySales   = new List<decimal>();
            var weeklyOrders  = new List<int>();

            for (int w = 7; w >= 0; w--)
            {
                var weekStart = nowPkt.Date.AddDays(-(w * 7) - (int)nowPkt.DayOfWeek);
                var weekEnd   = weekStart.AddDays(7);
                var label     = $"Week of {weekStart.ToString("dd MMM", CultureInfo.InvariantCulture)}";

                var sales = revenueOrders
                    .Where(o =>
                    {
                        var pkt = o.CreatedAt.AddHours(5);
                        return pkt >= weekStart && pkt < weekEnd;
                    })
                    .Sum(o => o.TotalAmount);
                var count = allOrders
                    .Count(o =>
                    {
                        var pkt = o.CreatedAt.AddHours(5);
                        return pkt >= weekStart && pkt < weekEnd;
                    });

                weeklyLabels.Add(label);
                weeklySales.Add(sales);
                weeklyOrders.Add(count);
            }

            // ── Summary Stats ─────────────────────────────────────
            ViewBag.TotalRevenue    = revenueOrders.Sum(o => o.TotalAmount);
            ViewBag.TotalOrders     = allOrders.Count;
            ViewBag.PendingOrders   = allOrders.Count(o => string.Equals(o.Status, "pending", StringComparison.OrdinalIgnoreCase));
            ViewBag.DeliveredOrders = allOrders.Count(o => string.Equals(o.Status, "delivered", StringComparison.OrdinalIgnoreCase));

            ViewBag.MonthlyLabels  = monthlyLabels;
            ViewBag.MonthlySales   = monthlySales;
            ViewBag.MonthlyOrders  = monthlyOrders;

            ViewBag.WeeklyLabels  = weeklyLabels;
            ViewBag.WeeklySales   = weeklySales;
            ViewBag.WeeklyOrders  = weeklyOrders;

            return View();
        }

        // ─── Hero Slides List ─────────────────────────────────────
        public IActionResult HeroSlides()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var slides = _db.HeroSlides.OrderBy(s => s.SortOrder).ToList();
            return View(slides);
        }

        // ─── Add Hero Slide ───────────────────────────────────────
        [HttpGet]
        public IActionResult AddSlide()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            ViewBag.Products = _db.Products.OrderBy(p => p.Name).ToList();
            return View(new HeroSlide());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddSlide(HeroSlide slide, IFormFile? imageFile)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            slide.Tagline = slide.Tagline ?? string.Empty;
            slide.Title = slide.Title ?? string.Empty;
            slide.CategoryLabel = slide.CategoryLabel ?? string.Empty;

            if (imageFile != null && imageFile.Length > 0)
            {
                slide.ImagePath = await _imageService.UploadAsync(imageFile, "hero");
            }

            // If a product is linked, auto-fill price from that product
            if (slide.ProductId.HasValue && !slide.DisplayPrice.HasValue)
            {
                var prod = _db.Products.FirstOrDefault(p => p.Id == slide.ProductId.Value);
                if (prod != null)
                    slide.DisplayPrice = prod.Price * (1 - prod.Discount / 100m);
            }

            _db.HeroSlides.Add(slide);
            _db.SaveChanges();
            TempData["Success"] = "Hero slide added!";
            return RedirectToAction("HeroSlides");
        }

        // ─── Edit Hero Slide ──────────────────────────────────────
        [HttpGet]
        public IActionResult EditSlide(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var slide = _db.HeroSlides.FirstOrDefault(s => s.Id == id);
            if (slide == null) return NotFound();
            ViewBag.Products = _db.Products.OrderBy(p => p.Name).ToList();
            return View(slide);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditSlide(HeroSlide updated, IFormFile? imageFile)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var slide = _db.HeroSlides.FirstOrDefault(s => s.Id == updated.Id);
            if (slide == null) return NotFound();

            slide.Tagline       = updated.Tagline ?? string.Empty;
            slide.Title         = updated.Title ?? string.Empty;
            slide.CategoryLabel = updated.CategoryLabel ?? string.Empty;
            slide.Hashtag       = updated.Hashtag;
            slide.LinkUrl       = updated.LinkUrl;
            slide.SortOrder     = updated.SortOrder;
            slide.IsActive      = updated.IsActive;
            slide.ProductId     = updated.ProductId;
            slide.DisplayPrice  = updated.DisplayPrice;

            if (imageFile != null && imageFile.Length > 0)
            {
                slide.ImagePath = await _imageService.UploadAsync(imageFile, "hero");
            }

            _db.SaveChanges();
            TempData["Success"] = "Slide updated!";
            return RedirectToAction("HeroSlides");
        }

        // ─── Delete Hero Slide ────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteSlide(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var slide = _db.HeroSlides.FirstOrDefault(s => s.Id == id);
            if (slide != null) { _db.HeroSlides.Remove(slide); _db.SaveChanges(); }
            TempData["Success"] = "Slide deleted.";
            return RedirectToAction("HeroSlides");
        }

        // ─── Toggle Active ────────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ToggleSlide(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var slide = _db.HeroSlides.FirstOrDefault(s => s.Id == id);
            if (slide != null)
            {
                slide.IsActive = !slide.IsActive;
                _db.SaveChanges();
                TempData["Success"] = $"Slide #{slide.Id} is now {(slide.IsActive ? "active" : "inactive")}.";
            }
            else
            {
                TempData["Error"] = "That slide no longer exists.";
            }
            return RedirectToAction("HeroSlides");
        }

        // ─── Promo Cards (Zarr-style swipe deck) ─────────────
        public IActionResult PromoCards()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var cards = _db.PromotionalCards.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToList();
            return View(cards);
        }

        [HttpGet]
        public IActionResult AddPromo()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            EnsurePromoLinkViewBag();
            return View(new PromotionalCard { IsActive = true, BackgroundColor = "#7B4F52" });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddPromo(PromotionalCard card, IFormFile? imageFile, IFormFile? logoFile)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            if (imageFile != null && imageFile.Length > 0)
            {
                card.ImagePath = await _imageService.UploadAsync(imageFile, "promo-img");
            }

            if (logoFile != null && logoFile.Length > 0)
            {
                card.LogoPath = await _imageService.UploadAsync(logoFile, "promo-logo");
            }

            if (card.BrandName == null) card.BrandName = string.Empty;
            if (string.IsNullOrWhiteSpace(card.BackgroundColor)) card.BackgroundColor = "#7B4F52";
            if (string.IsNullOrWhiteSpace(card.CategoryName)) card.CategoryName = null;
            if (!card.ProductId.HasValue) card.ProductId = null;

            _db.PromotionalCards.Add(card);
            _db.SaveChanges();
            TempData["Success"] = "Promo card added!";
            return RedirectToAction("PromoCards");
        }

        [HttpGet]
        public IActionResult EditPromo(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var card = _db.PromotionalCards.FirstOrDefault(c => c.Id == id);
            if (card == null) return NotFound();
            EnsurePromoLinkViewBag();
            return View(card);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EditPromo(PromotionalCard updated, IFormFile? imageFile, IFormFile? logoFile, bool removeImage = false, bool removeLogo = false)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var card = _db.PromotionalCards.FirstOrDefault(c => c.Id == updated.Id);
            if (card == null) return NotFound();

            card.BrandName = updated.BrandName ?? string.Empty;
            card.DiscountPercent = updated.DiscountPercent;
            card.CurrentPrice = updated.CurrentPrice;
            card.OriginalPrice = updated.OriginalPrice;
            card.AvailableOnText = updated.AvailableOnText;
            card.PlatformName = updated.PlatformName;
            card.SortOrder = updated.SortOrder;
            card.IsActive = updated.IsActive;
            card.BackgroundColor = string.IsNullOrWhiteSpace(updated.BackgroundColor) ? "#7B4F52" : updated.BackgroundColor;
            card.ProductId = updated.ProductId;
            card.CategoryName = string.IsNullOrWhiteSpace(updated.CategoryName) ? null : updated.CategoryName;

            if (imageFile != null && imageFile.Length > 0)
            {
                card.ImagePath = await _imageService.UploadAsync(imageFile, "promo-img");
            }
            else if (removeImage)
            {
                card.ImagePath = null;
            }
            if (logoFile != null && logoFile.Length > 0)
            {
                card.LogoPath = await _imageService.UploadAsync(logoFile, "promo-logo");
            }
            else if (removeLogo)
            {
                card.LogoPath = null;
            }

            _db.SaveChanges();
            TempData["Success"] = "Promo card updated!";
            return RedirectToAction("PromoCards");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeletePromo(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var card = _db.PromotionalCards.FirstOrDefault(c => c.Id == id);
            if (card != null) { _db.PromotionalCards.Remove(card); _db.SaveChanges(); }
            TempData["Success"] = "Promo card deleted.";
            return RedirectToAction("PromoCards");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult TogglePromo(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var card = _db.PromotionalCards.FirstOrDefault(c => c.Id == id);
            if (card != null)
            {
                card.IsActive = !card.IsActive;
                _db.SaveChanges();
                TempData["Success"] = $"Promo card #{card.Id} is now {(card.IsActive ? "active" : "inactive")}.";
            }
            else
            {
                TempData["Error"] = "That promo card no longer exists.";
            }
            return RedirectToAction("PromoCards");
        }

        // Reorder: move card up (lower SortOrder) or down within the list
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MovePromo(int id, string dir)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var ordered = _db.PromotionalCards.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToList();
            var idx = ordered.FindIndex(c => c.Id == id);
            if (idx < 0)
            {
                TempData["Error"] = "That promo card no longer exists.";
                return RedirectToAction("PromoCards");
            }

            int step = dir == "up" ? -1 : dir == "down" ? 1 : 0;
            if (step == 0) return RedirectToAction("PromoCards");
            int swapIdx = idx + step;
            if (swapIdx < 0)
            {
                TempData["Success"] = "Promo card is already at the top.";
                return RedirectToAction("PromoCards");
            }
            if (swapIdx >= ordered.Count)
            {
                TempData["Success"] = "Promo card is already at the bottom.";
                return RedirectToAction("PromoCards");
            }

            for (int i = 0; i < ordered.Count; i++) ordered[i].SortOrder = i;
            (ordered[idx].SortOrder, ordered[swapIdx].SortOrder) = (ordered[swapIdx].SortOrder, ordered[idx].SortOrder);
            _db.SaveChanges();
            TempData["Success"] = $"Promo card moved {dir}.";
            return RedirectToAction("PromoCards");
        }

        // ─── Users Management (Active/Inactive) ─────────────────
        public IActionResult Users()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var users = _db.Users.OrderByDescending(u => u.Role == "admin").ThenBy(u => u.Id).ToList();
            return View(users);
        }

        // ─── Toggle User Active/Inactive ─────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ToggleUser(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var user = _db.Users.FirstOrDefault(u => u.Id == id);
            if (user == null)
            {
                TempData["Error"] = "User not found.";
                return RedirectToAction("Users");
            }

            var currentUserId = HttpContext.Session.GetInt32("UserId");
            if (currentUserId.HasValue && currentUserId.Value == id)
            {
                TempData["Error"] = "You cannot deactivate your own account.";
                return RedirectToAction("Users");
            }

            user.IsLocked = !user.IsLocked;
            user.FailedAttempts = 0;
            _db.SaveChanges();
            TempData["Success"] = user.IsLocked
                ? $"{user.FullName} has been deactivated."
                : $"{user.FullName} has been activated.";
            return RedirectToAction("Users");
        }

        // ─── Delete User (with all related data) ──────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteUser(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var user = _db.Users.FirstOrDefault(u => u.Id == id);
            if (user == null)
            {
                TempData["Error"] = "User not found.";
                return RedirectToAction("Users");
            }

            var currentUserId = HttpContext.Session.GetInt32("UserId");
            if (currentUserId.HasValue && currentUserId.Value == id)
            {
                TempData["Error"] = "You cannot delete your own account.";
                return RedirectToAction("Users");
            }

            var userId = user.Id;

            _db.PasswordResetTokens.RemoveRange(_db.PasswordResetTokens.Where(t => t.UserId == userId));
            _db.CartItems.RemoveRange(_db.CartItems.Where(c => c.UserId == userId));
            _db.WishlistItems.RemoveRange(_db.WishlistItems.Where(w => w.UserId == userId));
            _db.BrowseHistories.RemoveRange(_db.BrowseHistories.Where(b => b.UserId == userId));
            _db.Reviews.RemoveRange(_db.Reviews.Where(r => r.UserId == userId));
            _db.ChatbotLogs.RemoveRange(_db.ChatbotLogs.Where(l => l.UserId == userId));

            var orderIds = _db.Orders.Where(o => o.UserId == userId).Select(o => o.Id).ToList();
            _db.OrderItems.RemoveRange(_db.OrderItems.Where(oi => orderIds.Contains(oi.OrderId)));
            _db.Orders.RemoveRange(_db.Orders.Where(o => o.UserId == userId));

            _db.Users.Remove(user);
            _db.SaveChanges();
            TempData["Success"] = $"{user.FullName} deleted permanently.";
            return RedirectToAction("Users");
        }

        // ─── Contact Messages ─────────────────────────────────────
        public IActionResult Messages()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var messages = _db.ContactMessages.OrderByDescending(m => m.CreatedAt).ToList();
            return View(messages);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteMessage(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var message = _db.ContactMessages.FirstOrDefault(m => m.Id == id);
            if (message != null)
            {
                _db.ContactMessages.Remove(message);
                _db.SaveChanges();
                TempData["Success"] = "Message deleted successfully!";
            }
            return RedirectToAction("Messages");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MarkMessageRead(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var message = _db.ContactMessages.FirstOrDefault(m => m.Id == id);
            if (message != null)
            {
                message.IsRead = true;
                _db.SaveChanges();
                TempData["Success"] = "Message marked as read!";
            }
            return RedirectToAction("Messages");
        }

        // ─── Coupons ──────────────────────────────────────────────
        public IActionResult Coupons()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");
            var coupons = _db.Coupons
                .OrderByDescending(c => c.CreatedAt)
                .ToList();
            return View(coupons);
        }

        public IActionResult CouponUsage()
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var couponOrders = _db.Orders
                .Where(o => o.CouponCode != null && o.CouponCode != "")
                .Select(o => new { o.CouponCode, o.DiscountAmount, o.TotalAmount, o.Status, o.CreatedAt })
                .ToList();

            var descriptions = _db.Coupons
                .AsNoTracking()
                .Select(c => new { c.Code, c.Description })
                .ToList()
                .ToDictionary(c => c.Code, c => c.Description, StringComparer.OrdinalIgnoreCase);

            var totalNetRevenue = _db.Orders
                .Where(o => o.Status != "cancelled")
                .Sum(o => (decimal?)o.TotalAmount) ?? 0m;

            var report = new CouponUsageReport { TotalNetRevenue = totalNetRevenue };

            foreach (var group in couponOrders.GroupBy(o => o.CouponCode!.Trim().ToUpperInvariant()))
            {
                var orders = group.ToList();
                var completed = orders
                    .Where(o => !string.Equals(o.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                report.Rows.Add(new CouponUsageRow
                {
                    Code = group.Key,
                    Description = descriptions.TryGetValue(group.Key, out var description) ? description : null,
                    TotalRedemptions = orders.Count,
                    CompletedRedemptions = completed.Count,
                    CancelledOrderCount = orders.Count - completed.Count,
                    DiscountGiven = orders.Sum(o => o.DiscountAmount),
                    NetRevenue = completed.Sum(o => o.TotalAmount),
                    LastUsed = orders.Max(o => o.CreatedAt)
                });
            }

            report.CouponOrders = couponOrders.Count;
            report.CancelledOrders = report.Rows.Sum(r => r.CancelledOrderCount);
            report.CompletedOrders = report.CouponOrders - report.CancelledOrders;
            report.DiscountGiven = report.Rows.Sum(r => r.DiscountGiven);
            report.NetRevenue = report.Rows.Sum(r => r.NetRevenue);
            report.Rows = report.Rows
                .OrderByDescending(r => r.NetRevenue)
                .ThenByDescending(r => r.TotalRedemptions)
                .ToList();

            return View(report);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AddCoupon(
            string? code,
            string? description,
            string? discountType,
            decimal value,
            decimal minOrderAmount,
            decimal? maxDiscountAmount,
            int? maxUses,
            DateTime? startsAt,
            DateTime? endsAt,
            bool isActive = false)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var normalized = (code ?? "").Trim().ToUpperInvariant();
            var codeValid = normalized.Length is >= 3 and <= 32 &&
                normalized.All(c => (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_');
            if (!codeValid)
            {
                TempData["Error"] = "Coupon code must be 3-32 letters, numbers, hyphens or underscores.";
                return RedirectToAction("Coupons");
            }

            if (_db.Coupons.Any(c => c.Code == normalized))
            {
                TempData["Error"] = $"Coupon {normalized} already exists.";
                return RedirectToAction("Coupons");
            }

            var type = string.Equals(discountType, "fixed", StringComparison.OrdinalIgnoreCase)
                ? "fixed"
                : "percent";
            if (value <= 0)
            {
                TempData["Error"] = "Discount value must be greater than zero.";
                return RedirectToAction("Coupons");
            }
            if (type == "percent" && value > 100)
            {
                TempData["Error"] = "Percentage discount cannot be more than 100%.";
                return RedirectToAction("Coupons");
            }

            if (minOrderAmount < 0) minOrderAmount = 0;
            if (maxDiscountAmount is <= 0) maxDiscountAmount = null;
            if (maxUses is <= 0) maxUses = null;

            if (startsAt.HasValue && endsAt.HasValue && endsAt.Value.Date < startsAt.Value.Date)
            {
                TempData["Error"] = "End date cannot be before the start date.";
                return RedirectToAction("Coupons");
            }

            var cleanDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (cleanDescription is { Length: > 160 })
                cleanDescription = cleanDescription[..160];

            _db.Coupons.Add(new Coupon
            {
                Code = normalized,
                Description = cleanDescription,
                DiscountType = type,
                Value = value,
                MinOrderAmount = minOrderAmount,
                MaxDiscountAmount = maxDiscountAmount,
                MaxUses = maxUses,
                StartsAt = startsAt?.Date,
                EndsAt = endsAt?.Date,
                IsActive = isActive,
                CreatedAt = DateTime.UtcNow
            });
            _db.SaveChanges();

            TempData["Success"] = $"Coupon {normalized} created.";
            return RedirectToAction("Coupons");
        }

        public IActionResult EditCoupon(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var coupon = _db.Coupons.Find(id);
            if (coupon == null)
            {
                TempData["Error"] = "That coupon no longer exists.";
                return RedirectToAction("Coupons");
            }
            return View(coupon);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult EditCoupon(
            int id,
            string? description,
            string? discountType,
            decimal value,
            decimal minOrderAmount,
            decimal? maxDiscountAmount,
            int? maxUses,
            DateTime? startsAt,
            DateTime? endsAt,
            bool isActive = false)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var coupon = _db.Coupons.Find(id);
            if (coupon == null)
            {
                TempData["Error"] = "That coupon no longer exists.";
                return RedirectToAction("Coupons");
            }

            var type = string.Equals(discountType, "fixed", StringComparison.OrdinalIgnoreCase)
                ? "fixed"
                : "percent";
            if (value <= 0)
            {
                TempData["Error"] = "Discount value must be greater than zero.";
                return RedirectToAction("EditCoupon", new { id });
            }
            if (type == "percent" && value > 100)
            {
                TempData["Error"] = "Percentage discount cannot be more than 100%.";
                return RedirectToAction("EditCoupon", new { id });
            }

            if (minOrderAmount < 0) minOrderAmount = 0;
            if (maxDiscountAmount is <= 0) maxDiscountAmount = null;
            if (maxUses is <= 0) maxUses = null;

            if (maxUses.HasValue && maxUses.Value < coupon.UsedCount)
            {
                TempData["Error"] = $"Usage limit cannot be lower than the {coupon.UsedCount} use(s) already recorded.";
                return RedirectToAction("EditCoupon", new { id });
            }

            if (startsAt.HasValue && endsAt.HasValue && endsAt.Value.Date < startsAt.Value.Date)
            {
                TempData["Error"] = "End date cannot be before the start date.";
                return RedirectToAction("EditCoupon", new { id });
            }

            var cleanDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (cleanDescription is { Length: > 160 })
                cleanDescription = cleanDescription[..160];

            coupon.Description = cleanDescription;
            coupon.DiscountType = type;
            coupon.Value = value;
            coupon.MinOrderAmount = minOrderAmount;
            coupon.MaxDiscountAmount = maxDiscountAmount;
            coupon.MaxUses = maxUses;
            coupon.StartsAt = startsAt?.Date;
            coupon.EndsAt = endsAt?.Date;
            coupon.IsActive = isActive;
            _db.SaveChanges();

            TempData["Success"] = $"Coupon {coupon.Code} updated.";
            return RedirectToAction("Coupons");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ToggleCoupon(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var coupon = _db.Coupons.Find(id);
            if (coupon != null)
            {
                coupon.IsActive = !coupon.IsActive;
                _db.SaveChanges();
                TempData["Success"] = $"Coupon {coupon.Code} is now {(coupon.IsActive ? "active" : "inactive")}.";
            }
            return RedirectToAction("Coupons");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteCoupon(int id)
        {
            if (!IsAdmin) return RedirectToAction("Login", "Auth");

            var coupon = _db.Coupons.Find(id);
            if (coupon != null)
            {
                _db.Coupons.Remove(coupon);
                _db.SaveChanges();
                TempData["Success"] = $"Coupon {coupon.Code} deleted.";
            }
            return RedirectToAction("Coupons");
        }
    }
}
