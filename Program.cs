using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Serilog;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

#region Serilog Configuration
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "AmalCollection")
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File("logs/shopai-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .CreateLogger();

builder.Host.UseSerilog();
#endregion

#region Services
builder.Services.AddControllersWithViews();

// Response compression (Brotli + Gzip) — shrinks HTML/CSS/JS/JSON on the wire
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[] { "image/svg+xml" });
});

// Rate Limiting - Global IP-based
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        // Resized images are fetched in bursts by every page load — never throttle them.
        ctx.Request.Path.StartsWithSegments("/img", StringComparison.OrdinalIgnoreCase)
            ? RateLimitPartition.GetNoLimiter("img")
            : RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 100,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 10
                }));

    // Stricter per-IP limit for auth endpoints. A named fixed-window limiter
    // would be shared by every caller, so partition it by client IP.
    options.AddPolicy("AuthPolicy", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 2
            }));

    options.AddFixedWindowLimiter("CheckoutPolicy", opt =>
    {
        opt.PermitLimit = 10;
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 5;
    });

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.Headers["Retry-After"] = "60";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            error = "Too many requests. Please try again later.",
            retryAfter = 60
        }, cancellationToken: token);
    };
});

// Database
var connectionString = builder.Configuration.GetConnectionString("dbcs")
    ?? "Server=localhost;Database=AmalCollectionDb;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true;";

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString,
        sql => sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)));

// Health Checks
builder.Services.AddHealthChecks()
    .AddDbContextCheck<AppDbContext>("Database", HealthStatus.Degraded, tags: new[] { "db" })
    .AddCheck("Self", () => HealthCheckResult.Healthy("API is running"), tags: new[] { "self" });

// Email Settings
var emailSettings = builder.Configuration.GetSection("Email").Get<EmailSettings>() ?? new EmailSettings();
builder.Services.AddSingleton(emailSettings);
var emailTransport = emailSettings.Transport.Trim().ToLowerInvariant();
if (emailTransport != "smtp" && !string.IsNullOrWhiteSpace(emailSettings.ApiKey))
{
    // HTTPS email API (Brevo etc.) - works on hosts that block SMTP (Railway free/trial)
    builder.Services.AddHttpClient<IEmailSender, HttpEmailSender>();
}
else if (emailTransport != "api" && emailSettings.Enabled && !string.IsNullOrWhiteSpace(emailSettings.Host))
{
    // SMTP supports inline (cid:) logo attachments, which Brevo's API does not.
    builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
}
else
{
    builder.Services.AddScoped<IEmailSender, DevEmailSender>();
}

// Google sign-in (optional). Credentials come from user-secrets in
// development and environment variables in production; never from the repo.
var googleAuth = builder.Configuration.GetSection("Authentication:Google").Get<GoogleAuthOptions>()
    ?? new GoogleAuthOptions();
googleAuth.Enabled = !string.IsNullOrWhiteSpace(googleAuth.ClientId)
    && !string.IsNullOrWhiteSpace(googleAuth.ClientSecret);
builder.Services.AddSingleton(googleAuth);

const string ExternalAuthScheme = "External";
var authBuilder = builder.Services.AddAuthentication();
authBuilder.AddCookie(ExternalAuthScheme, options =>
{
    options.Cookie.Name = ".Amal.External";
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.None
        : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
    options.SlidingExpiration = false;
});

if (googleAuth.Enabled)
{
    authBuilder.AddGoogle(options =>
    {
        options.ClientId = googleAuth.ClientId!;
        options.ClientSecret = googleAuth.ClientSecret!;
        options.CallbackPath = "/signin-google";
        options.SignInScheme = ExternalAuthScheme;
        options.UsePkce = true;
        options.SaveTokens = false;

        options.CorrelationCookie.Name = ".Amal.Google.Correlation";
        options.CorrelationCookie.HttpOnly = true;
        options.CorrelationCookie.IsEssential = true;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.None
            : CookieSecurePolicy.Always;

        options.Events.OnCreatingTicket = context =>
        {
            // Google returns email_verified in the userinfo document. Add it
            // explicitly so account linking can require a verified address.
            if (context.User.ValueKind == JsonValueKind.Object &&
                context.User.TryGetProperty("email_verified", out var verified))
            {
                var value = verified.ValueKind switch
                {
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => verified.ToString()
                };
                context.Identity?.AddClaim(new Claim("email_verified", value));
            }
            return Task.CompletedTask;
        };

        options.Events.OnRemoteFailure = context =>
        {
            // A cancelled connect attempt should return to the profile page,
            // while a normal sign-in failure goes back to the login page.
            if (context.Properties?.Items.ContainsKey("linkUserId") == true)
            {
                context.Response.Redirect(context.Request.PathBase + "/Profile?googleLinkError=1");
                context.HandleResponse();
                return Task.CompletedTask;
            }

            // Cancelled consent or an invalid state should return to the
            // login page, not a raw 401. Keep a local returnUrl when present.
            var returnUrl = "";
            if (context.Properties?.Items.TryGetValue("returnUrl", out var ru) == true &&
                !string.IsNullOrWhiteSpace(ru) &&
                ru.StartsWith("/", StringComparison.Ordinal) &&
                !ru.StartsWith("//", StringComparison.Ordinal))
            {
                returnUrl = "&returnUrl=" + Uri.EscapeDataString(ru);
            }

            context.Response.Redirect(
                context.Request.PathBase + "/Auth/Login?googleError=1" + returnUrl);
            context.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

// Application Services
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<GuestAccountMergeService>();
builder.Services.AddScoped<CheckoutService>();
builder.Services.AddScoped<CouponService>();
builder.Services.AddScoped<ChatbotService>();
builder.Services.AddScoped<RecommendationService>();
builder.Services.AddScoped<ReviewSummaryService>();
builder.Services.AddSingleton<IImageResizer, ImageResizer>();

// Image Storage — Cloudinary (free) or local fallback
var cloudinarySettings = builder.Configuration.GetSection("Cloudinary").Get<CloudinarySettings>() ?? new CloudinarySettings();
builder.Services.AddSingleton(cloudinarySettings);
if (!string.IsNullOrWhiteSpace(cloudinarySettings.CloudName) && !string.IsNullOrWhiteSpace(cloudinarySettings.UploadPreset))
{
    builder.Services.AddHttpClient<IImageService, CloudinaryImageService>();
}
else
{
    builder.Services.AddScoped<IImageService, LocalImageService>();
}

// Gemini Chatbot Service
builder.Services.Configure<GeminiSettings>(builder.Configuration.GetSection("GeminiSettings"));
builder.Services.AddHttpClient<IGeminiChatService, GeminiChatService>();
builder.Services.AddScoped<SiteContextService>();
    builder.Services.AddSingleton<GuestCartService>();
    builder.Services.AddSingleton<GuestWishlistService>();

// Session - Environment-aware
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(2);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    
    if (builder.Environment.IsDevelopment())
    {
        // Development: Allow HTTP, Lax SameSite
        options.Cookie.SecurePolicy = CookieSecurePolicy.None;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.Name = "Session";
    }
    else
    {
        // Production: HTTPS only, Strict SameSite, __Host- prefix
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.Name = "__Host-Session";
    }
});

// Antiforgery - Environment-aware
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    
    if (builder.Environment.IsDevelopment())
    {
        options.Cookie.Name = "XSRF-TOKEN";
        options.Cookie.SecurePolicy = CookieSecurePolicy.None;
        options.Cookie.SameSite = SameSiteMode.Lax;
    }
    else
    {
        options.Cookie.Name = "__Host-XSRF-TOKEN";
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
    }
    
    options.Cookie.HttpOnly = true;
    options.SuppressXFrameOptionsHeader = false;
});

// Security Headers via custom middleware (added in pipeline)
#endregion

var app = builder.Build();

// Compress responses — must run before anything that writes to the response.
// Dev only: VS Browser Link / hot-reload script injection + compression race
// corrupts the stream (ERR_CONTENT_DECODING_FAILED). Production keeps compression.
if (!app.Environment.IsDevelopment())
{
    app.UseResponseCompression();
}

// Enable request buffering so body can be read multiple times
app.Use(async (context, next) =>
{
    context.Request.EnableBuffering();
    await next();
});

#region Pipeline - Security First
// Trust proxy headers (Render/Railway terminate TLS at their edge)
var forwardedOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
        | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
};
// Trust all proxies: Railway/Render edge IPs are dynamic
forwardedOptions.KnownIPNetworks.Clear();
forwardedOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedOptions);

// Serilog request logging
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000}ms";
    options.GetLevel = (httpContext, elapsed, ex) => ex != null ? Serilog.Events.LogEventLevel.Error :
        httpContext.Response.StatusCode > 499 ? Serilog.Events.LogEventLevel.Warning :
        Serilog.Events.LogEventLevel.Information;
});

// HTTPS Enforcement
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Security Headers Middleware (environment-aware)
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["X-XSS-Protection"] = "1; mode=block";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    // COOP only on trustworthy origins (https/localhost) - browsers ignore it on http://IP
    // anyway and log a console warning ("untrustworthy origin"), so skip it there.
    var reqHost = context.Request.Host.Host;
    if (context.Request.IsHttps || reqHost == "localhost" || reqHost == "127.0.0.1")
    {
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
    }
    context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

    // CSP: Different for Development vs Production
    if (app.Environment.IsDevelopment())
    {
        // Development: Allow VS Browser Link, Hot Reload, WebSockets
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; " +
            "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://fonts.googleapis.com; " +
            "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
            "font-src 'self' https://fonts.gstatic.com data:; " +
            "img-src 'self' data: https:; " +
            "connect-src 'self' http://localhost:* https://localhost:* ws://localhost:* wss://localhost:*; " +
            "frame-ancestors 'none'; " +
            "base-uri 'self'; " +
            "form-action 'self';";
    }
    else
    {
        // Production: Strict
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; " +
            "script-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
            "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
            "font-src 'self' https://fonts.gstatic.com data:; " +
            "img-src 'self' data: https:; " +
            "connect-src 'self'; " +
            "frame-ancestors 'none'; " +
            "base-uri 'self'; " +
            "form-action 'self';";
    }
    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
}

// Friendly 404/403 pages in every environment: development used to answer with an
// empty body. File requests are skipped so a missing .css/.jpg stays a plain 404.
app.UseWhen(
    ctx => !System.IO.Path.HasExtension(ctx.Request.Path),
    branch => branch.UseStatusCodePagesWithReExecute("/Home/Error", "?statusCode={0}"));

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Cache static assets for 1 year, except the files that must be able to
        // change: a service worker, the manifest and the offline page.
        var path = ctx.Context.Request.Path.Value ?? "";
        var mustRevalidate = path.EndsWith("/sw.js", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/offline.html", StringComparison.OrdinalIgnoreCase);

        ctx.Context.Response.Headers["Cache-Control"] = mustRevalidate
            ? "no-cache"
            : "public, max-age=31536000, immutable";
    }
});

app.UseRouting();
app.UseRateLimiter();
app.UseSession();
app.UseAuthentication();
app.UseAntiforgery();
app.UseAuthorization();

#endregion

#region Health Check Endpoints
app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";
        var response = new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                duration = e.Value.Duration.TotalMilliseconds
            }),
            totalDuration = report.TotalDuration.TotalMilliseconds
        };
        await context.Response.WriteAsJsonAsync(response);
    }
});

app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("db")
});

app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false
});
#endregion

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Products}/{action=Index}/{id?}");

#region Startup Logging (Auto-Migrate on Production)
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        logger.LogInformation("Database migrated and seeded");

        // Seed default hero slides only when the table is empty — never touch or duplicate existing slides
        if (!await db.HeroSlides.AnyAsync())
        {
            db.HeroSlides.AddRange(
                new ShoppingApp.Models.HeroSlide { Tagline = "FRESH FABRICS FOR EVERY SEASON", Title = "SUMMER LAWN SUITS", CategoryLabel = "SUMMER COLLECTION", Hashtag = "#StayCool", LinkUrl = "/?season=Summer", ImagePath = "/images/suit-hero-summer.jpg", SortOrder = 1, IsActive = true, CreatedAt = DateTime.UtcNow },
                new ShoppingApp.Models.HeroSlide { Tagline = "WARM, ELEGANT, WINTER-READY", Title = "KHADDAR & WOOL", CategoryLabel = "WINTER COLLECTION", Hashtag = "#StayWarm", LinkUrl = "/?season=Winter", ImagePath = "/images/suit-hero-winter.jpg", SortOrder = 2, IsActive = true, CreatedAt = DateTime.UtcNow },
                new ShoppingApp.Models.HeroSlide { Tagline = "UNSTITCHED TO STITCHED", Title = "CUSTOM FIT", CategoryLabel = "LAWN · COTTON · CHIFFON", Hashtag = "#YourStyle", LinkUrl = "/", ImagePath = "/images/suit-hero-unstitched.jpg", SortOrder = 3, IsActive = true, CreatedAt = DateTime.UtcNow },
                new ShoppingApp.Models.HeroSlide { Tagline = "ORDER IN MINUTES", Title = "NO LOGIN NEEDED", CategoryLabel = "COD AVAILABLE", Hashtag = "#EasyOrder", LinkUrl = "/", ImagePath = "/images/suit-hero-cod.jpg", SortOrder = 4, IsActive = true, CreatedAt = DateTime.UtcNow }
            );
            await db.SaveChangesAsync();
            logger.LogInformation("Seeded default Amal Collection hero slides");
        }

        // Seed homepage promo swipe deck if empty
        if (!await db.PromotionalCards.AnyAsync())
        {
            db.PromotionalCards.AddRange(
                new ShoppingApp.Models.PromotionalCard { BrandName = "AMAL LAWN", DiscountPercent = 20, CurrentPrice = 1999, OriginalPrice = 2499, AvailableOnText = "AVAILABLE ON", PlatformName = "AMAL", ImagePath = "/images/suit-summer-1.jpg", BackgroundColor = "#7B4F52", SortOrder = 0, IsActive = true },
                new ShoppingApp.Models.PromotionalCard { BrandName = "KHADDAR EDIT", DiscountPercent = 15, CurrentPrice = 2999, OriginalPrice = 3499, AvailableOnText = "AVAILABLE ON", PlatformName = "AMAL", ImagePath = "/images/suit-winter-1.jpg", BackgroundColor = "#4A5D78", SortOrder = 1, IsActive = true },
                new ShoppingApp.Models.PromotionalCard { BrandName = "CHIFFON FORMALS", DiscountPercent = 25, CurrentPrice = 3749, OriginalPrice = 4999, AvailableOnText = "AVAILABLE ON", PlatformName = "AMAL", ImagePath = "/images/suit-summer-3.jpg", BackgroundColor = "#5C4A6B", SortOrder = 2, IsActive = true },
                new ShoppingApp.Models.PromotionalCard { BrandName = "JACQUARD FESTIVE", DiscountPercent = 20, CurrentPrice = 5199, OriginalPrice = 6499, AvailableOnText = "AVAILABLE ON", PlatformName = "AMAL", ImagePath = "/images/suit-winter-4.jpg", BackgroundColor = "#6B5A3A", SortOrder = 3, IsActive = true },
                new ShoppingApp.Models.PromotionalCard { BrandName = "UNSTITCHED LAWN", DiscountPercent = 10, CurrentPrice = 1799, OriginalPrice = 1999, AvailableOnText = "AVAILABLE ON", PlatformName = "AMAL", ImagePath = "/images/suit-summer-5.jpg", BackgroundColor = "#3D6B5A", SortOrder = 4, IsActive = true }
            );
            await db.SaveChangesAsync();
            logger.LogInformation("Seeded default PromotionalCards for swipe deck");
        }

        var canConnect = await db.Database.CanConnectAsync();
        logger.LogInformation("Database connectivity: {Status}", canConnect ? "OK" : "FAILED");
        logger.LogInformation("Application starting in {Environment} mode", app.Environment.EnvironmentName);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Startup database check failed");
    }
}
#endregion

try
{
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}