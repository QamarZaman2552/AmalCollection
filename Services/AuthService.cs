using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;

namespace ShoppingApp.Services
{
    public class AuthService
    {
        private readonly AppDbContext _db;

        public AuthService(AppDbContext db)
        {
            _db = db;
        }

        public User? Register(string fullName, string email, string password, string? phone)
        {
            if (_db.Users.Any(u => u.Email == email))
                return null; // Email already exists

            var user = new User
            {
                FullName = fullName,
                Email = email,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                Phone = phone,
                Role = "customer"
            };
            _db.Users.Add(user);
            _db.SaveChanges();
            return user;
        }

        public (User? user, string? error) Login(string email, string password)
        {
            var user = _db.Users.FirstOrDefault(u => u.Email == email);
            if (user == null)
                return (null, "Invalid email or password.");

            if (user.IsLocked)
                return (null, "Your account is locked due to too many failed attempts. Contact support.");

            if (string.IsNullOrWhiteSpace(user.PasswordHash))
                return (null, user.GoogleId != null
                    ? "This account uses Google sign-in. Please use Continue with Google."
                    : "Invalid email or password.");

            if (string.IsNullOrWhiteSpace(password) || !BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
            {
                user.FailedAttempts++;
                if (user.FailedAttempts >= 5)
                    user.IsLocked = true;
                _db.SaveChanges();
                int remaining = Math.Max(0, 5 - user.FailedAttempts);
                return (null, user.IsLocked
                    ? "Account locked after 5 failed attempts."
                    : $"Invalid password. {remaining} attempt(s) remaining.");
            }

            // Success - reset attempts
            user.FailedAttempts = 0;
            _db.SaveChanges();
            return (user, null);
        }

        /// <summary>
        /// Resolves a Google identity to a local user. New verified Google
        /// emails get a customer account; an existing password account with
        /// the same email must confirm its password before it is linked.
        /// </summary>
        public GoogleLoginResult LoginWithGoogle(string googleId, string email, string fullName)
        {
            if (string.IsNullOrWhiteSpace(googleId))
                return GoogleLoginResult.Failed("Google did not return an account id.");

            var normalizedEmail = (email ?? "").Trim();
            if (normalizedEmail.Length == 0)
                return GoogleLoginResult.Failed("Google did not return an email address.");

            var linked = _db.Users.FirstOrDefault(u => u.GoogleId == googleId);
            if (linked != null)
            {
                if (linked.Role == "admin")
                    return GoogleLoginResult.Failed("Admin accounts must sign in with their password.");
                if (linked.IsLocked)
                    return GoogleLoginResult.Failed("Your account is locked. Please contact support.");
                return GoogleLoginResult.Success(linked);
            }

            var existing = _db.Users.FirstOrDefault(u => u.Email == normalizedEmail);
            if (existing != null)
            {
                if (existing.Role == "admin")
                    return GoogleLoginResult.Failed("Admin accounts must sign in with their password.");

                if (existing.IsLocked)
                    return GoogleLoginResult.Failed("Your account is locked. Please contact support.");

                if (!string.IsNullOrEmpty(existing.GoogleId))
                    return GoogleLoginResult.Failed(
                        "This email is already linked to a different Google account. Please sign in with your password.");

                if (!string.IsNullOrWhiteSpace(existing.PasswordHash))
                    return GoogleLoginResult.LinkRequired(existing);

                // Defensive: a Google-only account that predates the link.
                existing.GoogleId = googleId;
                _db.SaveChanges();
                return GoogleLoginResult.Success(existing);
            }

            var name = string.IsNullOrWhiteSpace(fullName)
                ? normalizedEmail.Split('@')[0]
                : fullName.Trim();

            var user = new User
            {
                FullName = name,
                Email = normalizedEmail,
                PasswordHash = null,
                GoogleId = googleId,
                Phone = null,
                Role = "customer"
            };
            _db.Users.Add(user);

            try
            {
                _db.SaveChanges();
            }
            catch (DbUpdateException)
            {
                // A concurrent request may have created the same account.
                _db.Entry(user).State = EntityState.Detached;
                var raced = _db.Users.FirstOrDefault(u => u.GoogleId == googleId);
                if (raced != null && !raced.IsLocked)
                    return GoogleLoginResult.Success(raced);
                return GoogleLoginResult.Failed("Could not sign in with Google. Please try again.");
            }

            return GoogleLoginResult.Success(user);
        }

        /// <summary>Links Google to an existing password account after its password was confirmed.</summary>
        public (bool ok, string? error) LinkGoogle(int userId, string googleId)
        {
            if (string.IsNullOrWhiteSpace(googleId))
                return (false, "Google account id is missing.");

            var user = _db.Users.FirstOrDefault(u => u.Id == userId);
            if (user == null)
                return (false, "User not found.");
            if (user.Role == "admin")
                return (false, "Admin accounts cannot use Google sign-in.");
            if (user.IsLocked)
                return (false, "Your account is locked. Please contact support.");

            if (!string.IsNullOrEmpty(user.GoogleId))
                return user.GoogleId == googleId
                    ? (true, null)
                    : (false, "This account is already linked to a different Google account.");

            if (_db.Users.Any(u => u.Id != userId && u.GoogleId == googleId))
                return (false, "This Google account is already linked to another user.");

            user.GoogleId = googleId;
            _db.SaveChanges();
            return (true, null);
        }

        /// <summary>
        /// Disconnects Google from a password account after confirming the
        /// current password, so email/password sign-in keeps working.
        /// </summary>
        public (bool ok, string? error) UnlinkGoogle(int userId, string password)
        {
            var user = _db.Users.FirstOrDefault(u => u.Id == userId);
            if (user == null)
                return (false, "User not found.");
            if (user.Role == "admin")
                return (false, "Admin accounts cannot use Google sign-in.");
            if (string.IsNullOrEmpty(user.GoogleId))
                return (false, "Google is not connected to this account.");
            if (string.IsNullOrWhiteSpace(user.PasswordHash))
                return (false, "Set a password before disconnecting Google, so you do not lose access.");
            if (string.IsNullOrWhiteSpace(password))
                return (false, "Please enter your current password.");

            // Reuse the normal login checks so failed attempts, lockout and
            // password verification behave exactly like a password sign-in.
            var (confirmed, error) = Login(user.Email, password);
            if (confirmed == null || confirmed.Id != userId)
                return (false, error ?? "Invalid password.");

            user.GoogleId = null;
            _db.SaveChanges();
            return (true, null);
        }

        public User? GetById(int id) =>
            _db.Users.FirstOrDefault(u => u.Id == id);

        public User? GetByEmail(string email) =>
            _db.Users.FirstOrDefault(u => u.Email == email);

        public bool UpdateUser(int id, string fullName, string email, string? phone, string? newPassword)
        {
            var user = _db.Users.FirstOrDefault(u => u.Id == id);
            if (user == null) return false;

            user.FullName = fullName;
            user.Email = email;
            user.Phone = phone;
            if (!string.IsNullOrWhiteSpace(newPassword))
                user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);

            _db.SaveChanges();
            return true;
        }

        public (bool ok, string? error) ResetPasswordByEmail(string email, string newPassword)
        {
            if (string.IsNullOrWhiteSpace(email))
                return (false, "Email is required.");
            if (string.IsNullOrWhiteSpace(newPassword))
                return (false, "New password is required.");
            if (newPassword.Length < 6)
                return (false, "Password must be at least 6 characters.");

            var user = _db.Users.FirstOrDefault(u => u.Email == email);
            if (user == null)
                return (false, "No account found with this email.");

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.FailedAttempts = 0;
            user.IsLocked = false;
            _db.SaveChanges();

            return (true, null);
        }

        // ─── OTP Verification Flow ────────────────────────────────

        /// <summary>
        /// Creates a 6-digit OTP for the given email, stored hashed in DB,
        /// valid for 10 minutes. Old unused tokens are invalidated.
        /// Returns the plain-text OTP (to be emailed) or an error.
        /// </summary>
        public (string? otp, string? error) CreateResetOtp(string email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return (null, "Email is required.");

            var user = _db.Users.FirstOrDefault(u => u.Email == email);
            if (user == null)
                return (null, "No account found with this email.");

            // Invalidate previous unused tokens for this user
            var oldTokens = _db.PasswordResetTokens
                .Where(t => t.UserId == user.Id && !t.IsUsed)
                .ToList();
            foreach (var t in oldTokens)
                t.IsUsed = true;

            var otp = new Random().Next(100000, 999999).ToString();

            _db.PasswordResetTokens.Add(new PasswordResetToken
            {
                UserId = user.Id,
                Token = BCrypt.Net.BCrypt.HashPassword(otp),
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
                IsUsed = false,
                CreatedAt = DateTime.UtcNow
            });

            _db.SaveChanges();
            return (otp, null);
        }

        /// <summary>
        /// Validates the OTP. On success marks it used and returns the user.
        /// </summary>
        public (User? user, string? error) VerifyResetOtp(string email, string otp)
        {
            if (string.IsNullOrWhiteSpace(otp))
                return (null, "Please enter the verification code.");

            var user = _db.Users.FirstOrDefault(u => u.Email == email);
            if (user == null)
                return (null, "No account found with this email.");

            var token = _db.PasswordResetTokens
                .Where(t => t.UserId == user.Id && !t.IsUsed)
                .OrderByDescending(t => t.CreatedAt)
                .FirstOrDefault();

            if (token == null)
                return (null, "No verification code found. Please request a new one.");

            if (token.ExpiresAt < DateTime.UtcNow)
                return (null, "Verification code has expired. Please request a new one.");

            if (!BCrypt.Net.BCrypt.Verify(otp, token.Token))
                return (null, "Invalid verification code. Please try again.");

            token.IsUsed = true;
            _db.SaveChanges();
            return (user, null);
        }

        public (bool ok, string? error) ResetPasswordForUser(int userId, string newPassword)
        {
            var user = _db.Users.FirstOrDefault(u => u.Id == userId);
            if (user == null)
                return (false, "User not found.");

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.FailedAttempts = 0;
            user.IsLocked = false;
            _db.SaveChanges();

            return (true, null);
        }
    }

    public enum GoogleLoginStatus
    {
        Success,
        LinkRequired,
        Failed
    }

    public sealed record GoogleLoginResult(GoogleLoginStatus Status, User? User, string? Error)
    {
        public static GoogleLoginResult Success(User user) => new(GoogleLoginStatus.Success, user, null);
        public static GoogleLoginResult LinkRequired(User user) => new(GoogleLoginStatus.LinkRequired, user, null);
        public static GoogleLoginResult Failed(string error) => new(GoogleLoginStatus.Failed, null, error);
    }
}
