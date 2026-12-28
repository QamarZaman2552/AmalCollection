using System.Text.Json;

namespace ShoppingApp.Services
{
    public class GuestWishlistService
    {
        private const string Key = "GuestWishlist";

        public List<GuestWishlistEntry> Get(ISession session)
        {
            var json = session.GetString(Key);
            if (string.IsNullOrEmpty(json)) return new List<GuestWishlistEntry>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return new List<GuestWishlistEntry>();

                var entries = new List<GuestWishlistEntry>();
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Number &&
                        element.TryGetInt32(out var legacyId) && legacyId > 0)
                    {
                        // Older sessions stored a plain list of product ids.
                        entries.Add(new GuestWishlistEntry
                        {
                            ProductId = legacyId,
                            AddedAt = DateTime.UtcNow
                        });
                    }
                    else if (element.ValueKind == JsonValueKind.Object)
                    {
                        var entry = element.Deserialize<GuestWishlistEntry>();
                        if (entry == null || entry.ProductId <= 0) continue;
                        if (entry.AddedAt == default)
                            entry.AddedAt = DateTime.UtcNow;
                        else if (entry.AddedAt.Kind == DateTimeKind.Local)
                            entry.AddedAt = entry.AddedAt.ToUniversalTime();
                        else if (entry.AddedAt.Kind == DateTimeKind.Unspecified)
                            entry.AddedAt = DateTime.SpecifyKind(entry.AddedAt, DateTimeKind.Utc);
                        entries.Add(entry);
                    }
                }
                return Normalize(entries);
            }
            catch
            {
                return new List<GuestWishlistEntry>();
            }
        }

        public void Save(ISession session, IEnumerable<GuestWishlistEntry> entries)
        {
            session.SetString(Key, JsonSerializer.Serialize(Normalize(entries)));
        }

        public void Clear(ISession session) => session.Remove(Key);

        public int Count(ISession session) => Get(session).Count;

        private static List<GuestWishlistEntry> Normalize(IEnumerable<GuestWishlistEntry> entries) =>
            entries
                .Where(e => e.ProductId > 0)
                .GroupBy(e => e.ProductId)
                .Select(g => g.First())
                .ToList();
    }

    public class GuestWishlistEntry
    {
        public int ProductId { get; set; }
        public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    }
}
