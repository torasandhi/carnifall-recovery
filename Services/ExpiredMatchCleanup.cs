using Google.Cloud.Firestore;

namespace CarnifallRecoveryBackend.Services;

// Ordinary Firestore reads/deletes; no paid Firestore TTL feature or cloud scheduler.
public sealed class ExpiredMatchCleanup(IServiceProvider services, ILogger<ExpiredMatchCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool legacyExpiryAdded = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                FirestoreDb database = services.GetRequiredService<FirestoreDb>();
                if (!legacyExpiryAdded)
                {
                    await AddLegacyExpiry(database, stoppingToken);
                    legacyExpiryAdded = true;
                }
                QuerySnapshot expired = await database.Collection("recovery_matches")
                    .WhereLessThanOrEqualTo("expiresAt", Timestamp.FromDateTime(DateTime.UtcNow))
                    .Limit(100).GetSnapshotAsync(stoppingToken);
                foreach (DocumentSnapshot candidate in expired.Documents)
                {
                    await database.RunTransactionAsync(async transaction =>
                    {
                        DocumentSnapshot current = await transaction.GetSnapshotAsync(candidate.Reference, stoppingToken);
                        // A live match may have renewed while this cleanup query was running.
                        if (current.Exists && MatchLifetime.IsUnavailable(current)) transaction.Delete(candidate.Reference);
                    }, cancellationToken: stoppingToken);
                }
                if (expired.Count > 0) logger.LogInformation("Recovery cleanup examined {Count} expired matches.", expired.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Recovery cleanup unavailable; gameplay can continue without it.");
            }
            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private static async Task AddLegacyExpiry(FirestoreDb database, CancellationToken cancellationToken)
    {
        DocumentSnapshot? cursor = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            Query query = database.Collection("recovery_matches").OrderBy(FieldPath.DocumentId)
                .Select("expiresAt", "closed").Limit(100);
            if (cursor != null) query = query.StartAfter(cursor);
            QuerySnapshot page = await query.GetSnapshotAsync(cancellationToken);
            foreach (DocumentSnapshot candidate in page.Documents)
            {
                if (candidate.ContainsField("expiresAt")) continue;
                await database.RunTransactionAsync(async transaction =>
                {
                    DocumentSnapshot current = await transaction.GetSnapshotAsync(candidate.Reference, cancellationToken);
                    if (!current.Exists || current.ContainsField("expiresAt")) return;
                    if (MatchLifetime.IsUnavailable(current)) transaction.Delete(candidate.Reference);
                    else transaction.Update(candidate.Reference, new Dictionary<string, object>
                    {
                        ["expiresAt"] = Timestamp.FromDateTime(MatchLifetime.Expiry(current))
                    });
                }, cancellationToken: cancellationToken);
            }
            if (page.Count < 100) return;
            cursor = page.Documents[^1];
        }
    }
}
