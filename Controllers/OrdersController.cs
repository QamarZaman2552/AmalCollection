using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;

namespace ShoppingApp.Controllers
{
    public class OrdersController : Controller
    {
        private readonly AppDbContext _db;
        private readonly CheckoutService _checkout;
        private readonly GuestCartService _guestCart;
        private readonly CouponService _coupon;
        private readonly IEmailSender _emailSender;
        private readonly EmailSettings _emailSettings;
        private readonly ILogger<OrdersController> _logger;

        public OrdersController(
            AppDbContext db,
            CheckoutService checkout,
            GuestCartService guestCart,
            CouponService coupon,
            IEmailSender emailSender,
            EmailSettings emailSettings,
            ILogger<OrdersController> logger)
        {
            _db = db;
            _checkout = checkout;
            _guestCart = guestCart;
            _coupon = coupon;
            _emailSender = emailSender;
            _emailSettings = emailSettings;
            _logger = logger;
        }

        private int? UserId => HttpContext.Session.GetInt32("UserId");

        private string SiteUrl =>
            $"{Request.Scheme}://{Request.Host}";

        private string Logo => EmailTemplates.GetLogoUrl(SiteUrl);

        private List<CartItem> GetCheckoutItems()
        {
            if (UserId == null)
            {
                var guest = _guestCart.Get(HttpContext.Session);
                var productIds = guest.Select(g => g.ProductId).Distinct().ToList();
                var products = _db.Products.Where(p => productIds.Contains(p.Id)).ToList();
                var items = new List<CartItem>();
                for (int i = 0; i < guest.Count; i++)
                {
                    var g = guest[i];
                    var p = products.FirstOrDefault(x => x.Id == g.ProductId);
                    if (p == null) continue;
                    items.Add(new CartItem
                    {
                        Id = -(i + 1),
                        ProductId = g.ProductId,
                        Quantity = g.Quantity,
                        Size = g.Size,
                        Color = g.Color,
                        Product = p
                    });
                }
                return items;
            }

            return _db.CartItems
                .Include(c => c.Product)
                .Where(c => c.UserId == UserId)
                .ToList();
        }

        // ─── Checkout GET ─────────────────────────────────────────
        [HttpGet]
        public IActionResult Checkout()
        {
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                TempData["Error"] = "Admins cannot place orders.";
                return RedirectToAction("Index", "Products");
            }

            var items = GetCheckoutItems();
            if (!items.Any()) return RedirectToAction("Index", "Cart");

            var cartTotal = CheckoutService.ComputeCartTotal(items);
            var settings = _db.SiteSettings.FirstOrDefault(s => s.Id == 1);
            var delivery = CheckoutService.ComputeDeliveryCharge(items, settings);

            // Re-validate the coupon on every visit: the cart or the coupon may have changed.
            var couponCode = HttpContext.Session.GetString("CouponCode");
            var couponEval = CouponService.Evaluate(_coupon.Find(couponCode), cartTotal);
            if (!string.IsNullOrWhiteSpace(couponCode) && !couponEval.IsValid)
            {
                HttpContext.Session.Remove("CouponCode");
                ViewBag.CouponError = couponEval.Error;
                couponCode = null;
            }

            var discount = couponEval.IsValid ? couponEval.Discount : 0m;

            ViewBag.Total = cartTotal;
            ViewBag.DeliveryCharge = delivery;
            ViewBag.Discount = discount;
            ViewBag.CouponCode = couponEval.IsValid ? couponEval.Coupon!.Code : null;
            ViewBag.CouponDescription = couponEval.IsValid ? couponEval.Coupon!.Description : null;
            ViewBag.GrandTotal = Math.Max(0m, cartTotal + delivery - discount);
            ViewBag.IsGuest = UserId == null;
            ViewBag.CodEnabled = settings?.CodEnabled ?? true;
            ViewBag.FreeDeliveryThreshold = settings?.FreeDeliveryThreshold ?? 0m;

            ViewBag.Address = "";
            ViewBag.City = "";
            ViewBag.PostalCode = "";
            ViewBag.Country = "Pakistan";

            if (UserId != null)
            {
                var user = _db.Users.FirstOrDefault(u => u.Id == UserId);
                if (user == null) return RedirectToAction("Login", "Auth");

                var savedAddresses = _db.SavedAddresses
                    .AsNoTracking()
                    .Where(a => a.UserId == UserId)
                    .OrderByDescending(a => a.IsDefault)
                    .ThenByDescending(a => a.UpdatedAt)
                    .ToList();
                ViewBag.SavedAddresses = savedAddresses;

                var preferred = savedAddresses.FirstOrDefault();
                var nameParts = (preferred?.FullName ?? user.FullName ?? "").Trim()
                    .Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

                ViewBag.Email = user.Email;
                ViewBag.Phone = preferred?.Phone ?? user.Phone ?? "";
                ViewBag.FirstName = nameParts.Length > 0 ? nameParts[0] : "";
                ViewBag.LastName = nameParts.Length > 1 ? nameParts[1] : "";

                if (preferred != null)
                {
                    ViewBag.Address = preferred.Address;
                    ViewBag.City = preferred.City;
                    ViewBag.PostalCode = preferred.PostalCode ?? "";
                    ViewBag.Country = preferred.Country;
                }
            }
            else
            {
                ViewBag.SavedAddresses = new List<SavedAddress>();
                ViewBag.Email = "";
                ViewBag.Phone = "";
                ViewBag.FirstName = "";
                ViewBag.LastName = "";
            }

            return View(items);
        }

        // ─── Coupon apply / remove ────────────────────────────────
        private bool IsAjaxRequest =>
            string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest",
                StringComparison.OrdinalIgnoreCase);

        private (decimal Subtotal, decimal Delivery, decimal Total) ComputeTotals(
            List<CartItem> items, decimal discount)
        {
            var subtotal = CheckoutService.ComputeCartTotal(items);
            var settings = _db.SiteSettings.FirstOrDefault(s => s.Id == 1);
            var delivery = CheckoutService.ComputeDeliveryCharge(items, settings);
            return (subtotal, delivery, Math.Max(0m, subtotal + delivery - discount));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ApplyCoupon(string? code)
        {
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                if (IsAjaxRequest)
                    return Json(new { ok = false, message = "Admins cannot place orders." });
                TempData["Error"] = "Admins cannot place orders.";
                return RedirectToAction("Index", "Products");
            }

            var items = GetCheckoutItems();
            if (!items.Any())
            {
                if (IsAjaxRequest)
                    return Json(new { ok = false, message = "Your cart is empty." });
                return RedirectToAction("Index", "Cart");
            }

            var subtotal = CheckoutService.ComputeCartTotal(items);
            var evaluation = CouponService.Evaluate(_coupon.Find(code), subtotal);

            if (!evaluation.IsValid)
            {
                var error = evaluation.Error ?? "That coupon code is not valid.";
                if (IsAjaxRequest)
                    return Json(new { ok = false, message = error });
                TempData["Error"] = error;
                return RedirectToAction("Checkout");
            }

            HttpContext.Session.SetString("CouponCode", evaluation.Coupon!.Code);
            var totals = ComputeTotals(items, evaluation.Discount);
            var message = $"{evaluation.Coupon.Code} applied — you saved PKR {evaluation.Discount:N0}.";

            if (IsAjaxRequest)
            {
                return Json(new
                {
                    ok = true,
                    message,
                    code = evaluation.Coupon.Code,
                    discount = evaluation.Discount,
                    subtotal = totals.Subtotal,
                    delivery = totals.Delivery,
                    total = totals.Total
                });
            }

            TempData["Success"] = message;
            return RedirectToAction("Checkout");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RemoveCoupon()
        {
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                if (IsAjaxRequest)
                    return Json(new { ok = false, message = "Admins cannot place orders." });
                TempData["Error"] = "Admins cannot place orders.";
                return RedirectToAction("Index", "Products");
            }

            HttpContext.Session.Remove("CouponCode");
            var totals = ComputeTotals(GetCheckoutItems(), 0m);

            if (IsAjaxRequest)
            {
                return Json(new
                {
                    ok = true,
                    message = "Coupon removed.",
                    discount = 0m,
                    subtotal = totals.Subtotal,
                    delivery = totals.Delivery,
                    total = totals.Total
                });
            }

            TempData["Success"] = "Coupon removed.";
            return RedirectToAction("Checkout");
        }

        // ─── Checkout POST ────────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Checkout(
            string firstName,
            string lastName,
            string address,
            string city,
            string? postalCode,
            string phone,
            string country,
            string paymentMethod,
            string? email,
            bool saveAddress = false,
            CancellationToken cancellationToken = default)
        {
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                TempData["Error"] = "Admins cannot place orders.";
                return RedirectToAction("Index", "Products");
            }

            var settings = _db.SiteSettings.FirstOrDefault(s => s.Id == 1);
            if (!(settings?.CodEnabled ?? true))
            {
                TempData["Error"] = "Cash on Delivery is currently disabled. Please contact support to place an order.";
                return RedirectToAction("Checkout");
            }

            var normalizedPayment = (paymentMethod ?? "").Trim();
            if (!string.Equals(normalizedPayment, "Cash on Delivery", StringComparison.OrdinalIgnoreCase))
            {
                TempData["Error"] = "Please select a valid payment method.";
                return RedirectToAction("Checkout");
            }

            var deliveryAddress = BuildDeliveryAddress(firstName, lastName, address, city, postalCode, phone, country);
            if (deliveryAddress == null)
            {
                TempData["Error"] = "Please fill in all required delivery fields.";
                return RedirectToAction("Checkout");
            }

            // Re-validate the coupon once more before charging the customer.
            Coupon? coupon = null;
            var sessionCoupon = HttpContext.Session.GetString("CouponCode");
            if (!string.IsNullOrWhiteSpace(sessionCoupon))
            {
                var couponSubtotal = CheckoutService.ComputeCartTotal(GetCheckoutItems());
                var evaluation = CouponService.Evaluate(_coupon.Find(sessionCoupon), couponSubtotal);
                if (!evaluation.IsValid)
                {
                    // Never charge more than the customer just saw on the summary.
                    HttpContext.Session.Remove("CouponCode");
                    TempData["Error"] = $"{evaluation.Error} Please review the updated total and place your order again.";
                    return RedirectToAction("Checkout");
                }
                coupon = evaluation.Coupon;
            }

            try
            {
                if (UserId == null)
                {
                    // Guest checkout
                    var guestItems = GetCheckoutItems();
                    var result = await _checkout.ProcessGuestAsync(
                        $"{firstName} {lastName}".Trim(),
                        phone,
                        email,
                        deliveryAddress,
                        normalizedPayment,
                        guestItems,
                        coupon,
                        cancellationToken);

                    if (!result.Success)
                    {
                        TempData["Error"] = result.Error;
                        return RedirectToAction("Checkout");
                    }

                    _guestCart.Clear(HttpContext.Session);
                    HttpContext.Session.Remove("CouponCode");
                    TempData["OrderId"] = result.OrderId!.Value.ToString();
                    TempData["GuestEmail"] = email!.Trim();
                    TempData["Success"] = $"Order #{result.OrderId} placed successfully!";

                    var placedOrder = _db.Orders
                        .Include(o => o.OrderItems)
                        .ThenInclude(oi => oi.Product)
                        .FirstOrDefault(o => o.Id == result.OrderId);

                    if (placedOrder != null && !string.IsNullOrWhiteSpace(email))
                    {
                        try
                        {
                            await _emailSender.SendAsync(
                                email.Trim(),
                                $"Amal Collection Order Confirmation #{result.OrderId}",
                                EmailTemplates.OrderConfirmation(
                                    $"{firstName} {lastName}".Trim(),
                                    placedOrder,
                                    Logo,
                                    SiteUrl)
                            );
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Order confirmation email failed for order #{OrderId}", result.OrderId);
                        }
                    }

                    var guestAdminEmail = string.IsNullOrWhiteSpace(_emailSettings.AdminEmail) ? _emailSettings.FromEmail : _emailSettings.AdminEmail;
                    if (placedOrder != null && !string.IsNullOrWhiteSpace(guestAdminEmail))
                    {
                        try
                        {
                            await _emailSender.SendAsync(
                                guestAdminEmail,
                                $"Amal Collection New Order #{result.OrderId}",
                                EmailTemplates.NewOrder(
                                    $"{firstName} {lastName}".Trim(),
                                    placedOrder,
                                    Logo,
                                    SiteUrl)
                            );
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "New order admin email failed for order #{OrderId}", result.OrderId);
                        }
                    }

                    return RedirectToAction("Confirmation", new { id = result.OrderId });
                }

                // Logged-in checkout
                var user = _db.Users.FirstOrDefault(u => u.Id == UserId);
                if (user != null && !string.IsNullOrWhiteSpace(phone))
                {
                    user.Phone = phone.Trim();
                    await _db.SaveChangesAsync(cancellationToken);
                }

                var userResult = await _checkout.ProcessAsync(UserId.Value, deliveryAddress, normalizedPayment, coupon, cancellationToken);

                if (!userResult.Success)
                {
                    TempData["Error"] = userResult.Error;
                    return RedirectToAction("Checkout");
                }

                HttpContext.Session.Remove("CouponCode");

                if (saveAddress)
                {
                    try
                    {
                        SaveAddress(UserId.Value, firstName, lastName, phone, address, city, postalCode, country);
                    }
                    catch (Exception ex)
                    {
                        // The order is already placed; never fail it because of address saving.
                        _logger.LogWarning(ex, "Saving address failed for user {UserId}", UserId);
                    }
                }

                if (user != null)
                {
                    var placedOrder = _db.Orders
                        .Include(o => o.OrderItems)
                        .ThenInclude(oi => oi.Product)
                        .FirstOrDefault(o => o.Id == userResult.OrderId);

                    if (placedOrder != null)
                    {
                        try
                        {
                            await _emailSender.SendAsync(
                                user.Email,
                                $"Amal Collection Order Confirmation #{userResult.OrderId}",
                                EmailTemplates.OrderConfirmation(
                                    user.FullName,
                                    placedOrder,
                                    Logo,
                                    SiteUrl)
                            );
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Order confirmation email failed for order #{OrderId}", userResult.OrderId);
                        }

                        var adminEmail = string.IsNullOrWhiteSpace(_emailSettings.AdminEmail) ? _emailSettings.FromEmail : _emailSettings.AdminEmail;
                        if (!string.IsNullOrWhiteSpace(adminEmail))
                        {
                            try
                            {
                                await _emailSender.SendAsync(
                                    adminEmail,
                                    $"Amal Collection New Order #{userResult.OrderId}",
                                    EmailTemplates.NewOrder(
                                        user.FullName,
                                        placedOrder,
                                        Logo,
                                        SiteUrl)
                                );
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "New order admin email failed for order #{OrderId}", userResult.OrderId);
                            }
                        }
                    }
                }

                TempData["OrderId"] = userResult.OrderId!.Value.ToString();
                TempData["Success"] = $"Order #{userResult.OrderId} placed successfully!";
                return RedirectToAction("Confirmation", new { id = userResult.OrderId });
            }
            catch (Exception ex)
            {
                TempData["Error"] = $"Could not place order: {ex.Message}";
                return RedirectToAction("Checkout");
            }
        }

        // ─── Order Confirmation ──────────────────────────────────
        public IActionResult Confirmation(int? id)
        {
            var orderId = id?.ToString();
            if (string.IsNullOrEmpty(orderId))
                orderId = TempData["OrderId"] as string;
            else
                TempData.Remove("OrderId");

            ViewBag.OrderId = orderId;
            ViewBag.IsGuest = UserId == null;
            ViewBag.GuestEmail = TempData["GuestEmail"] as string ?? "";

            var settings = _db.SiteSettings.FirstOrDefault(s => s.Id == 1);
            ViewBag.SupportPhone = settings?.ContactPhone ?? "0321-6068091";
            return View();
        }

        // ─── Order Tracking (guest-friendly, no login) ───────────
        [HttpGet]
        public IActionResult Track(int? id)
        {
            ViewBag.PrefillId = id;
            return View((Order?)null);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Track(int id, string contact)
        {
            ViewBag.PrefillId = id > 0 ? (int?)id : null;

            if (id <= 0 || string.IsNullOrWhiteSpace(contact))
            {
                ViewBag.Error = "Enter your order number and the email or phone you used at checkout.";
                return View((Order?)null);
            }

            var contactTrim = contact.Trim();
            var order = _db.Orders
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .Include(o => o.User)
                .Include(o => o.StatusEvents)
                .FirstOrDefault(o => o.Id == id);

            var matched = false;
            if (order != null)
            {
                if (contactTrim.Contains('@'))
                {
                    matched = new[] { order.GuestEmail, order.User?.Email }
                        .Where(e => !string.IsNullOrWhiteSpace(e))
                        .Any(e => string.Equals(e!.Trim(), contactTrim, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    var contactPhone = NormalizePhone(contactTrim);
                    matched = new[] { order.GuestPhone, order.User?.Phone }
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Any(p => NormalizePhone(p!) == contactPhone);
                }
            }

            if (!matched)
            {
                ViewBag.Error = "No order found with those details. Please check the order number and the email or phone used at checkout.";
                return View((Order?)null);
            }

            RememberTrackedOrder(order!.Id);
            return View(order);
        }

        private const string TrackedOrdersKey = "TrackedOrderIds";

        // Keeps the orders verified on the Track page so Buy Again works without login.
        private void RememberTrackedOrder(int orderId)
        {
            var ids = (HttpContext.Session.GetString(TrackedOrdersKey) ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var n) ? n : 0)
                .Where(n => n > 0)
                .Distinct()
                .ToList();
            ids.Remove(orderId);
            ids.Insert(0, orderId);
            HttpContext.Session.SetString(TrackedOrdersKey, string.Join(',', ids.Take(10)));
        }

        private bool IsOrderTracked(int orderId)
        {
            return (HttpContext.Session.GetString(TrackedOrdersKey) ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var n) ? n : 0)
                .Contains(orderId);
        }

        private static string NormalizePhone(string phone)
        {
            var digits = new string(phone.Where(char.IsDigit).ToArray());
            if (digits.StartsWith("0092"))
                digits = digits[4..];
            else if (digits.Length > 10 && digits.StartsWith("92"))
                digits = digits[2..];
            // 3001234567 and 03001234567 are the same local mobile number.
            if (digits.StartsWith("3") && digits.Length == 10)
                digits = "0" + digits;
            return digits;
        }

        // ─── Order History ────────────────────────────────────────
        public IActionResult History()
        {
            if (UserId == null) return RedirectToAction("Login", "Auth");

            var orders = _db.Orders
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .Include(o => o.StatusEvents)
                .Where(o => o.UserId == UserId)
                .OrderByDescending(o => o.CreatedAt)
                .ToList();
            return View(orders);
        }

        // ─── Buy Again helpers ───────────────────────────────────
        private static bool HasOption(string? raw, string value) =>
            (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(o => string.Equals(o, value, StringComparison.OrdinalIgnoreCase));

        // Items from a past order that can still be bought with the same variant.
        private static List<(Product Product, int Qty, string Size, string Color)> ResolveReorderItems(
            Order order, out int skippedItems)
        {
            var pending = new List<(Product, int, string, string)>();
            skippedItems = 0;
            foreach (var item in order.OrderItems)
            {
                var product = item.Product;
                if (product == null || product.Stock <= 0)
                {
                    skippedItems++;
                    continue;
                }

                var size = (item.Size ?? "").Trim();
                var color = (item.Color ?? "").Trim();

                // The old choice must still be offered (a variant may have been removed).
                if (!string.IsNullOrWhiteSpace(product.Sizes)
                    && (size.Length == 0 || !HasOption(product.Sizes, size)))
                {
                    skippedItems++;
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(product.Colors)
                    && (color.Length == 0 || !HasOption(product.Colors, color)))
                {
                    skippedItems++;
                    continue;
                }

                pending.Add((product, item.Quantity > 0 ? item.Quantity : 1, size, color));
            }
            return pending;
        }

        private static string ReorderAddedMessage(int orderId, int addedItems, int adjustedItems, int skippedItems)
        {
            var message = $"{addedItems} item{(addedItems == 1 ? "" : "s")} from order #{orderId} added to your cart.";
            if (adjustedItems > 0)
                message += " Some quantities were adjusted to the available stock.";
            if (skippedItems > 0)
                message += $" {skippedItems} item{(skippedItems == 1 ? " was" : "s were")} unavailable.";
            return message;
        }

        private void AddReorderItemsToUserCart(
            int userId,
            List<(Product Product, int Qty, string Size, string Color)> pending,
            ref int addedItems, ref int adjustedItems, ref int skippedItems)
        {
            var cartItems = _db.CartItems.Where(c => c.UserId == userId).ToList();
            foreach (var (product, wanted, size, color) in pending)
            {
                var existing = cartItems.FirstOrDefault(c =>
                    c.ProductId == product.Id && c.Size == size && c.Color == color);
                var productQty = cartItems.Where(c => c.ProductId == product.Id).Sum(c => c.Quantity);
                var room = product.Stock - productQty;
                if (room <= 0)
                {
                    skippedItems++;
                    continue;
                }

                var addQty = Math.Min(wanted, room);
                if (addQty < wanted) adjustedItems++;

                if (existing != null)
                {
                    existing.Quantity += addQty;
                }
                else
                {
                    var newItem = new CartItem
                    {
                        UserId = userId,
                        ProductId = product.Id,
                        Quantity = addQty,
                        Size = size,
                        Color = color
                    };
                    _db.CartItems.Add(newItem);
                    cartItems.Add(newItem);
                }
                addedItems++;
            }
        }

        private void AddReorderItemsToGuestCart(
            List<(Product Product, int Qty, string Size, string Color)> pending,
            ref int addedItems, ref int adjustedItems, ref int skippedItems)
        {
            var guest = _guestCart.Get(HttpContext.Session);
            foreach (var (product, wanted, size, color) in pending)
            {
                var existing = guest.FirstOrDefault(g =>
                    g.ProductId == product.Id && g.Size == size && g.Color == color);
                var productQty = guest.Where(g => g.ProductId == product.Id).Sum(g => g.Quantity);
                var room = product.Stock - productQty;
                if (room <= 0)
                {
                    skippedItems++;
                    continue;
                }

                var addQty = Math.Min(wanted, room);
                if (addQty < wanted) adjustedItems++;

                if (existing != null)
                {
                    existing.Quantity += addQty;
                }
                else
                {
                    guest.Add(new GuestCartItem
                    {
                        ProductId = product.Id,
                        Quantity = addQty,
                        Size = size,
                        Color = color
                    });
                }
                addedItems++;
            }

            if (addedItems > 0) _guestCart.Save(HttpContext.Session, guest);
        }

        // ─── Buy Again (re-add items from a past order) ───────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Reorder(int id)
        {
            if (UserId == null) return RedirectToAction("Login", "Auth");
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                TempData["Error"] = "Admins cannot purchase products.";
                return RedirectToAction("History");
            }

            var order = _db.Orders
                .AsNoTracking()
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .FirstOrDefault(o => o.Id == id && o.UserId == UserId);
            if (order == null) return NotFound();

            var pending = ResolveReorderItems(order, out var skippedItems);
            var addedItems = 0;
            var adjustedItems = 0;
            AddReorderItemsToUserCart(UserId.Value, pending, ref addedItems, ref adjustedItems, ref skippedItems);

            if (addedItems == 0)
            {
                TempData["Error"] = "None of the items from this order are currently available.";
                return RedirectToAction("History");
            }

            _db.SaveChanges();
            TempData["Success"] = ReorderAddedMessage(order.Id, addedItems, adjustedItems, skippedItems);
            return RedirectToAction("Index", "Cart");
        }

        // ─── Buy Again from Track Order (guests + customers) ─────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ReorderTracked(int id)
        {
            if (HttpContext.Session.GetString("UserRole") == "admin")
            {
                TempData["Error"] = "Admins cannot purchase products.";
                return RedirectToAction("Track");
            }

            var order = _db.Orders
                .AsNoTracking()
                .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.Product)
                .FirstOrDefault(o => o.Id == id);

            var ownsOrder = UserId != null && order?.UserId == UserId;
            if (order == null || (!ownsOrder && !IsOrderTracked(id)))
            {
                TempData["Error"] = "Please track your order again to use Buy Again.";
                return RedirectToAction("Track");
            }

            var pending = ResolveReorderItems(order, out var skippedItems);
            var addedItems = 0;
            var adjustedItems = 0;
            if (UserId == null)
            {
                AddReorderItemsToGuestCart(pending, ref addedItems, ref adjustedItems, ref skippedItems);
            }
            else
            {
                AddReorderItemsToUserCart(UserId.Value, pending, ref addedItems, ref adjustedItems, ref skippedItems);
            }

            if (addedItems == 0)
            {
                TempData["Error"] = "None of the items from this order are currently available.";
                return RedirectToAction("Index", "Cart");
            }

            if (UserId != null) _db.SaveChanges();
            TempData["Success"] = ReorderAddedMessage(order.Id, addedItems, adjustedItems, skippedItems);
            return RedirectToAction("Index", "Cart");
        }

        private void SaveAddress(
            int userId,
            string firstName,
            string lastName,
            string phone,
            string address,
            string city,
            string? postalCode,
            string country)
        {
            static string Clean(string? value, int max)
            {
                var text = (value ?? "").Trim();
                return text.Length > max ? text[..max] : text;
            }

            var fullName = Clean($"{firstName} {lastName}".Trim(), 120);
            var cleanPhone = Clean(phone, 30);
            var cleanAddress = Clean(address, 300);
            var cleanCity = Clean(city, 100);
            var cleanPostal = string.IsNullOrWhiteSpace(postalCode) ? null : Clean(postalCode, 20);
            var cleanCountry = Clean(string.IsNullOrWhiteSpace(country) ? "Pakistan" : country, 80);

            var existing = _db.SavedAddresses.FirstOrDefault(a =>
                a.UserId == userId &&
                a.Address == cleanAddress &&
                a.City == cleanCity &&
                (a.PostalCode ?? "") == (cleanPostal ?? ""));

            if (existing != null)
            {
                existing.FullName = fullName;
                existing.Phone = cleanPhone;
                existing.Country = cleanCountry;
                existing.UpdatedAt = DateTime.UtcNow;
                _db.SaveChanges();
                return;
            }

            var hasAny = _db.SavedAddresses.Any(a => a.UserId == userId);
            if (hasAny && _db.SavedAddresses.Count(a => a.UserId == userId) >= 5)
            {
                var oldest = _db.SavedAddresses
                    .Where(a => a.UserId == userId && !a.IsDefault)
                    .OrderBy(a => a.UpdatedAt)
                    .FirstOrDefault()
                    ?? _db.SavedAddresses
                        .Where(a => a.UserId == userId)
                        .OrderBy(a => a.UpdatedAt)
                        .First();
                _db.SavedAddresses.Remove(oldest);
            }

            _db.SavedAddresses.Add(new SavedAddress
            {
                UserId = userId,
                FullName = fullName,
                Phone = cleanPhone,
                Address = cleanAddress,
                City = cleanCity,
                PostalCode = cleanPostal,
                Country = cleanCountry,
                IsDefault = !hasAny,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            _db.SaveChanges();
        }

        private static string? BuildDeliveryAddress(
            string firstName,
            string lastName,
            string address,
            string city,
            string? postalCode,
            string phone,
            string country)
        {
            firstName = firstName?.Trim() ?? "";
            lastName = lastName?.Trim() ?? "";
            address = address?.Trim() ?? "";
            city = city?.Trim() ?? "";
            phone = phone?.Trim() ?? "";
            country = string.IsNullOrWhiteSpace(country) ? "Pakistan" : country.Trim();

            if (string.IsNullOrEmpty(firstName) || string.IsNullOrEmpty(lastName) ||
                string.IsNullOrEmpty(address) || string.IsNullOrEmpty(city) || string.IsNullOrEmpty(phone))
                return null;

            var lines = new List<string>
            {
                $"{firstName} {lastName}",
                address,
                string.IsNullOrWhiteSpace(postalCode) ? city : $"{city}, {postalCode.Trim()}",
                country,
                $"Phone: {phone}"
            };

            return string.Join(Environment.NewLine, lines);
        }
    }
}
