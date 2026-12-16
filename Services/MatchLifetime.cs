using Google.Cloud.Firestore;

namespace CarnifallRecoveryBackend.Services;

public static class MatchLifetime
{
    public static DateTime Expiry(DocumentSnapshot document)
    {
        if (document.TryGetValue("expiresAt", out Timestamp expiry)) return expiry.ToDateTime();
        // Checkpoints created before expiry support still have a Firestore update timestamp.
        if (document.UpdateTime.HasValue) return document.UpdateTime.Value.ToDateTime().AddHours(24);
        return DateTime.MinValue;
    }

    public static bool IsUnavailable(DocumentSnapshot document)
    {
        if (!document.Exists) return true;
        if (document.TryGetValue("closed", out bool closed) && closed) return true;
        return Expiry(document) <= DateTime.UtcNow;
    }

    public static Timestamp NextExpiry() => NextExpiry(DateTime.UtcNow);

    public static Timestamp NextExpiry(DateTime utcNow) => Timestamp.FromDateTime(utcNow.AddHours(24));
}
