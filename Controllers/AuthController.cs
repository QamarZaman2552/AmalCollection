using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ShoppingApp.Models;
using ShoppingApp.Services;
using System.Security.Claims;
using System.Text.Json;

namespace ShoppingApp.Controllers
{
    public class AuthController : Controller
    {
        private const string ExternalScheme = "External";
        private const string PendingGoogleLinkKey = "GoogleLinkPending";

        private readonly AuthService _auth;
        private readonly IEmailSender _emailSender;
        private readonly EmailSettings _emailSettings;
        private readonly GoogleAuthOptions _googleAuth;
        private readonly GuestCartService _guestCart;
        private readonly GuestWishlistService _guestWishlist;
        private readonly GuestAccountMergeService _guestMerge;

        public AuthController(
            AuthService auth,
            IEmailSender emailSender,
            EmailSettings emailSettings,
            GoogleAuthOptions googleAuth,
            GuestCartService guestCart,
            GuestWishlistService guestWishlist,
            GuestAccountMergeService guestMerge)
        {
            _auth = auth;
            _emailSender = emailSender;
            _emailSettings = emailSettings;
            _googleAuth = googleAuth;
            _guestCart = guestCart;
            _guestWishlist = guestWishlist;
            _guestMerge = guestMerge;
        }

        private string SiteUrl =>
            $"{Request.Scheme}://{Request.Host}";

        private string Logo => EmailTemplates.GetLogoUrl(SiteUrl);

        // ─── Register ───────────────────────────────────────────
        [HttpGet]
        public IActionResult Register(string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(string fullName, string email, string password, string confirmPassword, string? phone, string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            { ViewBag.Error = "All required fields must be filled."; return View(); }

            if (password != confirmPassword)
            { ViewBag.Error = "Passwords do not match."; return View(); }

            if (!IsStrongPassword(password))
            { ViewBag.Error = "Password must be at least 8 characters and include an uppercase letter, a lowercase letter, a number, and a symbol (e.g. !@#$%)."; return View(); }

            var user = _auth.Register(fullName, email, password, phone);
            if (user == null)
            { ViewBag.Error = "An account with this email already exists."; return View(); }

            try
            {
                await _emailSender.SendAsync(
                    user.Email,
                    "Amal Collection Welcome!",
                    EmailTemplates.Welcome(user.FullName, Logo, SiteUrl)
                );
            }
            catch
            {
                // Never block registration if email fails
            }

            // Notify admin about the new registration
            var adminEmail = string.IsNullOrWhiteSpace(_emailSettings.AdminEmail) ? _emailSettings.FromEmail : _emailSettings.AdminEmail;
            if (!string.IsNullOrWhiteSpace(adminEmail))
            {
                try
                {
                    await _emailSender.SendAsync(
                        adminEmail,
                        "Amal Collection - New User Registered",
                        EmailTemplates.NewRegistration(user.FullName, user.Email, Logo, SiteUrl)
                    );
                }
                catch
                {
                    // Never block registration if admin email fails
                }
            }

            await SignInUserAsync(user);

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);

            return RedirectToAction("Index", "Products");
        }

        // ─── Login ──────────────────────────────────────────────
        [HttpGet]
        public IActionResult Login(string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;

            if (TempData["AuthError"] is string authError)
                ViewBag.Error = authError;
            else if (Request.Query.ContainsKey("googleError"))
                ViewBag.Error = "Google sign-in was cancelled or could not be completed. Please try again.";

            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(string email, string password, string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;

            // Rate limiting: check IP-based lockout
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var lockoutKey = $"LoginLockout_{ip}";
            var attemptKey = $"LoginAttempts_{ip}";
            var lockoutUntil = HttpContext.Session.GetString(lockoutKey);
            if (lockoutUntil != null && DateTime.TryParse(lockoutUntil, out var until) && until > DateTime.UtcNow)
            {
                var remainingSec = (int)(until - DateTime.UtcNow).TotalSeconds;
                ViewBag.Error = $"Too many failed attempts. Please try again in {remainingSec} seconds.";
                return View();
            }

            var (user, error) = _auth.Login(email, password);
            if (user == null)
            {
                // Google-only accounts should be pointed at the Google button,
                // but that is not a password-guessing attempt.
                if (error?.Contains("Continue with Google", StringComparison.OrdinalIgnoreCase) == true)
                {
                    ViewBag.Error = error;
                    return View();
                }

                // Track failed attempts per IP
                var attemptsStr = HttpContext.Session.GetString(attemptKey) ?? "0";
                int attempts = int.TryParse(attemptsStr, out var a) ? a : 0;
                attempts++;
                HttpContext.Session.SetString(attemptKey, attempts.ToString());

                if (attempts >= 5)
                {
                    HttpContext.Session.SetString(lockoutKey, DateTime.UtcNow.AddMinutes(5).ToString("o"));
                    HttpContext.Session.SetString(attemptKey, "0");
                    ViewBag.Error = "Too many failed attempts. Locked out for 5 minutes.";
                }
                else
                {
                    int remaining = 5 - attempts;
                    ViewBag.Error = $"{error} ({remaining} attempt(s) remaining)";
                }
                return View();
            }

            // Success - clear lockout tracking and old session data
            HttpContext.Session.Remove(lockoutKey);
            HttpContext.Session.Remove(attemptKey);
            await SignInUserAsync(user);

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);

            if (user.Role == "admin")
                return RedirectToAction("Products", "Admin");

            return RedirectToAction("Index", "Products");
        }

        // ─── Google Sign-In ─────────────────────────────────────
        [HttpGet]
        [EnableRateLimiting("AuthPolicy")]
        public IActionResult GoogleLogin(string? returnUrl = null, bool link = false)
        {
            if (!_googleAuth.Enabled)
            {
                if (link)
                {
                    TempData["Error"] = "Google sign-in is not configured.";
                    return RedirectToAction("Index", "Profile");
                }

                TempData["AuthError"] = "Google sign-in is not configured.";
                return RedirectToAction(nameof(Login), new { returnUrl = SafeReturnUrl(returnUrl) });
            }

            int? linkUserId = null;
            if (link)
            {
                linkUserId = HttpContext.Session.GetInt32("UserId");
                if (linkUserId == null)
                {
                    TempData["AuthError"] = "Please sign in before connecting Google.";
                    return RedirectToAction(nameof(Login), new { returnUrl = "/Profile" });
                }

                var user = _auth.GetById(linkUserId.Value);
                if (user == null || user.Role == "admin" || user.IsLocked)
                {
                    TempData["Error"] = "This account cannot connect Google.";
                    return RedirectToAction("Index", "Profile");
                }
            }

            var properties = new AuthenticationProperties
            {
                RedirectUri = Url.Action(nameof(GoogleCallback), "Auth")
            };
            properties.Items["returnUrl"] = SafeReturnUrl(returnUrl) ?? (link ? "/Profile" : "");
            if (linkUserId != null)
                properties.Items["linkUserId"] = linkUserId.Value.ToString();

            return Challenge(properties, GoogleDefaults.AuthenticationScheme);
        }

        [HttpGet]
        public async Task<IActionResult> GoogleCallback()
        {
            var result = await HttpContext.AuthenticateAsync(ExternalScheme);
            if (!result.Succeeded || result.Principal == null)
            {
                TempData["AuthError"] = "Google sign-in could not be completed. Please try again.";
                return RedirectToAction(nameof(Login));
            }

            var principal = result.Principal;
            var googleId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = principal.FindFirstValue(ClaimTypes.Email)
                ?? principal.FindFirstValue("email");
            var fullName = principal.FindFirstValue(ClaimTypes.Name) ?? "";
            var emailVerified = principal.FindFirstValue("email_verified");
            var returnUrl = SafeReturnUrl(GetItem(result.Properties, "returnUrl"));
            var linkUserIdRaw = GetItem(result.Properties, "linkUserId");
            var isLink = int.TryParse(linkUserIdRaw, out var linkUserId) && linkUserId > 0;

            await HttpContext.SignOutAsync(ExternalScheme);

            if (string.IsNullOrWhiteSpace(googleId) || string.IsNullOrWhiteSpace(email))
            {
                if (isLink)
                {
                    TempData["Error"] = "Google did not return the required account information.";
                    return RedirectToAction("Index", "Profile");
                }

                TempData["AuthError"] = "Google did not return the required account information.";
                return RedirectToAction(nameof(Login), new { returnUrl });
            }

            if (!string.Equals(emailVerified, "true", StringComparison.OrdinalIgnoreCase))
            {
                if (isLink)
                {
                    TempData["Error"] = "Your Google email address is not verified, so it was not connected.";
                    return RedirectToAction("Index", "Profile");
                }

                TempData["AuthError"] = "Your Google email address is not verified, so sign-in was stopped.";
                return RedirectToAction(nameof(Login), new { returnUrl });
            }

            if (isLink)
                return HandleGoogleLink(linkUserId, googleId, email);

            var outcome = _auth.LoginWithGoogle(googleId, email, fullName);
            if (outcome.Status == GoogleLoginStatus.Failed || outcome.User == null)
            {
                TempData["AuthError"] = outcome.Error ?? "Google sign-in failed. Please try again.";
                return RedirectToAction(nameof(Login), new { returnUrl });
            }

            if (outcome.Status == GoogleLoginStatus.LinkRequired)
            {
                var pending = new PendingGoogleLink(
                    outcome.User.Id,
                    googleId,
                    outcome.User.Email,
                    returnUrl,
                    DateTime.UtcNow);
                HttpContext.Session.SetString(PendingGoogleLinkKey, JsonSerializer.Serialize(pending));
                return RedirectToAction(nameof(LinkGoogle));
            }

            await SignInUserAsync(outcome.User);
            return RedirectAfterLogin(returnUrl, outcome.User);
        }

        /// <summary>
        /// Connects a Google identity to the signed-in customer's account.
        /// The Google email must match the account email so a different
        /// Google user cannot be attached to someone else's profile.
        /// </summary>
        private IActionResult HandleGoogleLink(int linkUserId, string googleId, string email)
        {
            if (HttpContext.Session.GetInt32("UserId") != linkUserId)
            {
                TempData["AuthError"] = "Your session expired. Please sign in again.";
                return RedirectToAction(nameof(Login), new { returnUrl = "/Profile" });
            }

            var user = _auth.GetById(linkUserId);
            if (user == null)
            {
                TempData["Error"] = "Account not found.";
                return RedirectToAction("Index", "Profile");
            }
            if (user.Role == "admin")
            {
                TempData["Error"] = "Admin accounts cannot use Google sign-in.";
                return RedirectToAction("Index", "Profile");
            }
            if (user.IsLocked)
            {
                TempData["Error"] = "Your account is locked. Please contact support.";
                return RedirectToAction("Index", "Profile");
            }
            if (!string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase))
            {
                TempData["Error"] = $"Use the Google account for {user.Email} to connect it to this profile.";
                return RedirectToAction("Index", "Profile");
            }

            if (!string.IsNullOrEmpty(user.GoogleId))
            {
                TempData[user.GoogleId == googleId ? "Success" : "Error"] =
                    user.GoogleId == googleId
                        ? "Google is already connected to this account."
                        : "This account is already connected to a different Google account.";
                return RedirectToAction("Index", "Profile");
            }

            var (ok, error) = _auth.LinkGoogle(user.Id, googleId);
            TempData[ok ? "Success" : "Error"] = ok
                ? "Google account connected. You can now sign in with Google."
                : error ?? "Could not connect Google to this account.";

            return RedirectToAction("Index", "Profile");
        }

        [HttpGet]
        public IActionResult LinkGoogle()
        {
            var pending = ReadPendingGoogleLink();
            if (pending == null)
            {
                TempData["AuthError"] = "The Google link request expired. Please sign in again.";
                return RedirectToAction(nameof(Login));
            }

            ViewBag.Email = pending.Email;
            ViewBag.ReturnUrl = pending.ReturnUrl;
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("AuthPolicy")]
        public async Task<IActionResult> LinkGoogle(string password)
        {
            var pending = ReadPendingGoogleLink();
            if (pending == null)
            {
                TempData["AuthError"] = "The Google link request expired. Please sign in again.";
                return RedirectToAction(nameof(Login));
            }

            ViewBag.Email = pending.Email;
            ViewBag.ReturnUrl = pending.ReturnUrl;

            if (string.IsNullOrWhiteSpace(password))
            {
                ViewBag.Error = "Please enter your existing password.";
                return View();
            }

            var (user, error) = _auth.Login(pending.Email, password);
            if (user == null)
            {
                ViewBag.Error = error;
                return View();
            }

            if (user.Id != pending.UserId || user.Role == "admin")
            {
                ClearPendingGoogleLink();
                TempData["AuthError"] = "This account cannot be linked with Google.";
                return RedirectToAction(nameof(Login));
            }

            var (ok, linkError) = _auth.LinkGoogle(user.Id, pending.GoogleId);
            if (!ok)
            {
                ClearPendingGoogleLink();
                TempData["AuthError"] = linkError ?? "Could not link Google to this account.";
                return RedirectToAction(nameof(Login));
            }

            ClearPendingGoogleLink();
            await SignInUserAsync(user);
            return RedirectAfterLogin(pending.ReturnUrl, user);
        }

        // ─── Logout ─────────────────────────────────────────────
        public IActionResult Logout()
        {
            HttpContext.Session.Clear();
            return RedirectToAction("Login");
        }

        // ─── Forgot Password (Step 1: Request OTP) ──────────────
        [HttpGet]
        public IActionResult ForgotPassword(string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ForgotPassword(string email, string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;

            if (string.IsNullOrWhiteSpace(email))
            {
                ViewBag.Error = "Email is required.";
                return View();
            }

            var (otp, error) = _auth.CreateResetOtp(email.Trim());
            if (otp == null)
            {
                ViewBag.Error = error;
                return View();
            }

            var user = _auth.GetByEmail(email.Trim());
            var userName = user?.FullName ?? email.Trim();

            try
            {
                await _emailSender.SendAsync(
                    email.Trim(),
                    "Amal Collection Password Reset Verification Code",
                    EmailTemplates.ResetOtp(userName, otp, Logo, SiteUrl)
                );
            }
            catch
            {
                ViewBag.Error = "Could not send the verification email. Please try again later.";
                return View();
            }

            TempData["ResetEmail"] = email.Trim();
            TempData["Success"] = $"A 6-digit verification code has been sent to {email.Trim()}. It expires in 10 minutes.";
            return RedirectToAction("VerifyOtp", new { returnUrl });
        }

        // ─── Verify OTP (Step 2) ────────────────────────────────
        [HttpGet]
        public IActionResult VerifyOtp(string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            ViewBag.Email = TempData["ResetEmail"] as string;
            TempData.Keep("ResetEmail");
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult VerifyOtp(string email, string otp, string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            ViewBag.Email = email;

            if (string.IsNullOrWhiteSpace(email))
            {
                ViewBag.Error = "Email is required.";
                return View();
            }

            var (user, error) = _auth.VerifyResetOtp(email.Trim(), otp?.Trim() ?? "");
            if (user == null)
            {
                ViewBag.Error = error;
                return View();
            }

            TempData["ResetUserId"] = user.Id;
            TempData["Success"] = "Verification successful. Now set your new password.";
            return RedirectToAction("ResetPassword", new { returnUrl });
        }

        // ─── Set New Password (Step 3) ──────────────────────────
        [HttpGet]
        public IActionResult ResetPassword(string? returnUrl = null)
        {
            if (TempData["ResetUserId"] == null)
                return RedirectToAction("ForgotPassword", new { returnUrl });

            TempData.Keep("ResetUserId");
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(string newPassword, string confirmPassword, string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;

            var userIdObj = TempData["ResetUserId"];
            if (userIdObj == null)
                return RedirectToAction("ForgotPassword", new { returnUrl });

            var userId = Convert.ToInt32(userIdObj);

            if (newPassword != confirmPassword)
            {
                TempData.Keep("ResetUserId");
                ViewBag.Error = "Passwords do not match.";
                return View();
            }

            if (!IsStrongPassword(newPassword))
            {
                TempData.Keep("ResetUserId");
                ViewBag.Error = "Password must be at least 8 characters and include an uppercase letter, a lowercase letter, a number, and a symbol (e.g. !@#$%).";
                return View();
            }

            var (ok, error) = _auth.ResetPasswordForUser(userId, newPassword);
            if (!ok)
            {
                TempData.Keep("ResetUserId");
                ViewBag.Error = error;
                return View();
            }

            var user = _auth.GetById(userId);
            var userEmail = user?.Email ?? "";
            var userName = user?.FullName ?? userEmail;

            try
            {
                await _emailSender.SendAsync(
                    userEmail,
                    "Amal Collection Password Reset Confirmation",
                    EmailTemplates.PasswordResetConfirmation(userName, Logo, SiteUrl)
                );
            }
            catch
            {
                // Do not block user flow if email provider is down.
            }

            // Verification is complete: clear the reset state so the form
            // cannot be replayed without requesting and verifying a new OTP.
            TempData.Remove("ResetUserId");
            TempData.Remove("ResetEmail");

            TempData["Success"] = "Password updated. You can sign in now.";
            return RedirectToAction("Login", new { returnUrl });
        }

        // ─── Auth helpers ───────────────────────────────────────
        private async Task SignInUserAsync(User user)
        {
            var guestCart = _guestCart.Get(HttpContext.Session);
            var guestWishlist = _guestWishlist.Get(HttpContext.Session);

            if (user.Role != "admin" && (guestCart.Count > 0 || guestWishlist.Count > 0))
            {
                try
                {
                    var (cartAdded, wishlistAdded) = await _guestMerge.MergeAsync(user.Id, guestCart, guestWishlist);
                    if (cartAdded > 0 && wishlistAdded > 0)
                        TempData["Success"] = "Your guest cart and wishlist were saved to your account.";
                    else if (cartAdded > 0)
                        TempData["Success"] = "Your guest cart was saved to your account.";
                    else if (wishlistAdded > 0)
                        TempData["Success"] = "Your guest wishlist was saved to your account.";
                }
                catch
                {
                    // A merge problem must never block an otherwise successful sign-in.
                }
            }

            HttpContext.Session.Clear();
            HttpContext.Session.SetInt32("UserId", user.Id);
            HttpContext.Session.SetString("UserName", user.FullName);
            HttpContext.Session.SetString("UserRole", user.Role);
        }

        private string? SafeReturnUrl(string? returnUrl) =>
            !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? returnUrl
                : null;

        private IActionResult RedirectAfterLogin(string? returnUrl, User user)
        {
            if (SafeReturnUrl(returnUrl) is string local)
                return Redirect(local);

            return user.Role == "admin"
                ? RedirectToAction("Products", "Admin")
                : RedirectToAction("Index", "Products");
        }

        private static string? GetItem(AuthenticationProperties? properties, string key) =>
            properties != null && properties.Items.TryGetValue(key, out var value) ? value : null;

        private PendingGoogleLink? ReadPendingGoogleLink()
        {
            var json = HttpContext.Session.GetString(PendingGoogleLinkKey);
            if (string.IsNullOrEmpty(json))
                return null;

            try
            {
                var pending = JsonSerializer.Deserialize<PendingGoogleLink>(json);
                if (pending == null || pending.IssuedAtUtc < DateTime.UtcNow.AddMinutes(-10))
                {
                    ClearPendingGoogleLink();
                    return null;
                }
                return pending;
            }
            catch (JsonException)
            {
                ClearPendingGoogleLink();
                return null;
            }
        }

        private void ClearPendingGoogleLink() =>
            HttpContext.Session.Remove(PendingGoogleLinkKey);

        private sealed record PendingGoogleLink(
            int UserId,
            string GoogleId,
            string Email,
            string? ReturnUrl,
            DateTime IssuedAtUtc);

        private static bool IsStrongPassword(string pw)
        {
            if (string.IsNullOrWhiteSpace(pw) || pw.Length < 8) return false;
            if (!pw.Any(char.IsLower)) return false;
            if (!pw.Any(char.IsUpper)) return false;
            if (!pw.Any(char.IsDigit)) return false;
            if (!pw.Any(c => !char.IsLetterOrDigit(c))) return false;
            return true;
        }
    }
}
