using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShoppingApp.Data;
using ShoppingApp.Models;
using ShoppingApp.Services;

namespace ShoppingApp.Controllers
{
    public class ChatController : Controller
    {
        private readonly IGeminiChatService _geminiService;
        private readonly SiteContextService _siteContext;
        private readonly ChatbotService _fallback;
        private readonly AppDbContext _db;

        public ChatController(IGeminiChatService geminiService, SiteContextService siteContext,
            ChatbotService fallback, AppDbContext db)
        {
            _geminiService = geminiService;
            _siteContext = siteContext;
            _fallback = fallback;
            _db = db;
        }

        [HttpPost]
        public async Task<IActionResult> SendMessage([FromBody] ChatRequest req)
        {
            var message = req?.Message ?? string.Empty;
            if (string.IsNullOrWhiteSpace(message))
                return Json(new { reply = "Please type a message." });

            var userId = HttpContext.Session.GetInt32("UserId");

            // Create this request's log row once and keep a direct reference to it,
            // so a same-text query from another visitor can never be overwritten.
            ChatbotLog? logEntry = null;
            try
            {
                logEntry = new ChatbotLog
                {
                    UserId = userId,
                    Query = message,
                    Response = "..."
                };
                _db.ChatbotLogs.Add(logEntry);
                await _db.SaveChangesAsync();
            }
            catch
            {
                if (logEntry != null)
                {
                    try { _db.Entry(logEntry).State = EntityState.Detached; } catch { }
                    logEntry = null;
                }
                // logging must never break chat
            }

            string reply;
            try
            {
                var siteContext = await _siteContext.BuildSiteContextAsync(message);
                reply = await _geminiService.GetReplyAsync(message, siteContext);

                // If Gemini returned an error-ish/empty reply, fall back to rule-based
                if (string.IsNullOrWhiteSpace(reply) ||
                    reply.StartsWith("Sorry, I'm having trouble") ||
                    reply.StartsWith("The request timed out") ||
                    reply.StartsWith("Sorry, something went wrong") ||
                    reply.StartsWith("Authentication failed") ||
                    reply.StartsWith("Rate limit reached") ||
                    reply.StartsWith("The AI service is busy") ||
                    reply.StartsWith("The AI model is not available") ||
                    reply.StartsWith("I'm having trouble right now") ||
                    reply == "I received a response but couldn't process it. Please try again." ||
                    reply == "Please type a message.")
                {
                    // ChatController owns logging for this request, so suppress the
                    // fallback service's own log row and avoid duplicate entries.
                    reply = _fallback.GetResponse(message, userId, log: false);
                }
            }
            catch (Exception)
            {
                reply = _fallback.GetResponse(message, userId, log: false);
            }

            // Update this request's own log with the final reply (Gemini or fallback).
            if (logEntry != null)
            {
                try
                {
                    logEntry.Response = reply;
                    await _db.SaveChangesAsync();
                }
                catch { /* best effort */ }
            }

            return Json(new { reply });
        }
    }
}