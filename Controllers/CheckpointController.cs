using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using CarnifallRecoveryBackend.Services;

namespace CarnifallRecoveryBackend.Controllers;

[ApiController]
public sealed class CheckpointController : ControllerBase
{
    private readonly FirestoreDb _database;
    private readonly ILogger<CheckpointController> _logger;

    private const int HostLeaseSeconds = 30; 
    private const int PreferredHostGraceSeconds = 4;

    // The API trusts the supplied player ID. Membership and departures are checked here.
    private IActionResult? CheckParticipant(DocumentSnapshot match, string playerId, bool rejectDeparted = false)
    {
        if (!ReadParticipantIds(match).Contains(playerId))
            return StatusCode(403, new { error = "Player is not part of this match" });

        if (rejectDeparted && match.TryGetValue("departedPlayerIds", out List<string> departed)
            && departed.Contains(playerId))
            return StatusCode(403, new { error = "Player has left this match" });

        return null;
    }

    private DocumentReference MatchDocument(Guid matchId) =>
        _database.Collection("recovery_matches").Document(matchId.ToString("N").ToUpperInvariant());

    // These are coordination credentials, not Steam/account authentication.
    private static string ReadString(DocumentSnapshot document, string field)
    {
        if (document.Exists && document.TryGetValue(field, out string value))
            return value;

        return string.Empty;
    }

    private static DateTime ReadLeaseExpiry(DocumentSnapshot document)
    {
        if (document.Exists && document.TryGetValue("hostLeaseUntil", out Timestamp expiry))
            return expiry.ToDateTime();

        return DateTime.MinValue;
    }

    private object HostReply(DocumentSnapshot document, bool granted, DateTime expiry, DateTime now)
    {
        return new
        {
            granted,
            matchId = document.Id,
            hostPlayerId = ReadString(document, "hostPlayerId"),
            attempt = ReadString(document, "hostAttempt"),
            sessionId = ReadString(document, "hostSessionId"),
            leaseSeconds = Math.Max(0, (expiry - now).TotalSeconds)
        };
    }

    #region /matches/{matchId}/host/claim

    [HttpPost("/matches/{matchId}/host/claim")]
    public Task<IActionResult> ClaimHost(string matchId, [FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        return ChangeHostPermission(matchId, body, "claim", cancellationToken);
    }

    #endregion

    #region /matches/{matchId}/host/renew

    [HttpPost("/matches/{matchId}/host/renew")]
    public Task<IActionResult> RenewHost(string matchId, [FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        return ChangeHostPermission(matchId, body, "renew", cancellationToken);
    }

    #endregion

    #region /matches/{matchId}/host/release

    [HttpPost("/matches/{matchId}/host/release")]
    public Task<IActionResult> ReleaseHost(string matchId, [FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        return ChangeHostPermission(matchId, body, "release", cancellationToken);
    }

    #endregion

    private async Task<IActionResult> ChangeHostPermission(
        string matchId, JsonElement body, string operation, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(matchId, out Guid parsedMatchId) || parsedMatchId == Guid.Empty
            || body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("playerId", out JsonElement player)
            || player.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(player.GetString())
            || !body.TryGetProperty("token", out JsonElement tokenElement)
            || tokenElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(tokenElement.GetString(), out Guid parsedToken) || parsedToken == Guid.Empty)
        {
            return BadRequest(new { error = "Valid MatchId, playerId and token are required" });
        }

        string playerId = player.GetString()!;
        string token = parsedToken.ToString("N");
        string attempt = string.Empty;
        if (body.TryGetProperty("attempt", out JsonElement attemptElement)
            && attemptElement.ValueKind == JsonValueKind.String
            && Guid.TryParse(attemptElement.GetString(), out Guid parsedAttempt))
            attempt = parsedAttempt.ToString("N");

        string sessionId = string.Empty;
        if (body.TryGetProperty("sessionId", out JsonElement sessionElement)
            && sessionElement.ValueKind == JsonValueKind.String)
            sessionId = sessionElement.GetString() ?? string.Empty;

        DocumentReference reference = MatchDocument(parsedMatchId);

        try
        {
            return await _database.RunTransactionAsync<IActionResult>(async transaction =>
            {
                DocumentSnapshot document = await transaction.GetSnapshotAsync(reference, cancellationToken);
                if (MatchLifetime.IsUnavailable(document))
                    return NotFound(new { error = "Match checkpoint not found" });

                IActionResult? participantError = CheckParticipant(document, playerId, rejectDeparted: true);
                if (participantError != null)
                    return participantError;

                DateTime now = DateTime.UtcNow; // Re-evaluate on each transaction retry.
                DateTime expiry = ReadLeaseExpiry(document);
                bool ownsPermission = ReadString(document, "hostPlayerId") == playerId
                    && ReadString(document, "hostToken") == token;

                if (operation == "release")
                {
                    // A delayed release from an expired attempt must not revoke a
                    // later permission, even if the caller reused its process token.
                    if (ownsPermission && ReadString(document, "hostAttempt") == attempt)
                        transaction.Update(reference, new Dictionary<string, object>
                        {
                            ["hostLeaseUntil"] = Timestamp.FromDateTime(now),
                            ["hostToken"] = string.Empty,
                            ["hostSessionId"] = string.Empty
                        });

                    return NoContent();
                }

                if (operation == "renew")
                {
                    if (!ownsPermission || expiry <= now || ReadString(document, "hostAttempt") != attempt)
                        return Conflict(new { error = "Hosting permission expired or replaced" });

                    DateTime renewedUntil = now.AddSeconds(HostLeaseSeconds);
                    Dictionary<string, object> changes = new()
                    {
                        ["hostLeaseUntil"] = Timestamp.FromDateTime(renewedUntil),
                        ["expiresAt"] = MatchLifetime.NextExpiry(now)
                    };
                    if (!string.IsNullOrEmpty(sessionId))
                        changes["hostSessionId"] = sessionId;

                    transaction.Update(reference, changes);

                    return Ok(new { granted = true, matchId = reference.Id, hostPlayerId = playerId, attempt, sessionId,
                        leaseSeconds = HostLeaseSeconds });
                }

                if (expiry > now)
                {
                    // Retrying a successful claim must return the same permission.
                    return Ok(HostReply(document, ownsPermission, expiry, now));
                }

                string preferred = ReadString(document, "preferredBackupId");
                if (!string.IsNullOrEmpty(preferred) && preferred != playerId
                    && now < expiry.AddSeconds(PreferredHostGraceSeconds))
                    return Ok(HostReply(document, false, expiry, now));

                string newAttempt = Guid.NewGuid().ToString("N");
                transaction.Update(reference, new Dictionary<string, object>
                {
                    ["hostPlayerId"] = playerId,
                    ["hostToken"] = token,
                    ["hostAttempt"] = newAttempt,
                    ["hostSessionId"] = string.Empty,
                    ["hostLeaseUntil"] = Timestamp.FromDateTime(now.AddSeconds(HostLeaseSeconds)),
                    ["expiresAt"] = MatchLifetime.NextExpiry(now)
                });

                return Ok(new { granted = true, matchId = reference.Id, hostPlayerId = playerId, attempt = newAttempt,
                    sessionId = string.Empty, leaseSeconds = HostLeaseSeconds });
            }, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Host permission operation {Operation} failed for {MatchId}.", operation, matchId);
            return StatusCode(503, new { error = "Host permission service unavailable" });
        }
    }

    public CheckpointController(FirestoreDb database, ILogger<CheckpointController> logger)
    {
        _database = database;
        _logger = logger;
    }

    #region /players/{playerId}/unfinished-match

    [HttpGet("/players/{playerId}/unfinished-match")]
    public async Task<IActionResult> FindUnfinishedMatch(string playerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(playerId) || playerId.Length > 256)
            return BadRequest(new { error = "A valid playerId is required" });

        try
        {
            QuerySnapshot matches = await _database.Collection("recovery_matches")
                .WhereArrayContains("participantIds", playerId).GetSnapshotAsync(cancellationToken);

            DocumentSnapshot? newest = null;
            foreach (DocumentSnapshot match in matches.Documents)
            {
                if (MatchLifetime.IsUnavailable(match))
                    continue;

                if (match.TryGetValue("departedPlayerIds", out List<string> departed) && departed.Contains(playerId))
                    continue;

                if (newest == null || MatchLifetime.Expiry(match) > MatchLifetime.Expiry(newest))
                    newest = match;
            }

            if (newest == null)
                return NoContent();

            using JsonDocument checkpoint = JsonDocument.Parse(newest.GetValue<string>("checkpointJson"));
            JsonElement data = checkpoint.RootElement;

            return Ok(new { matchId = newest.Id, checkpointVersion = data.GetProperty("checkpointVersion").GetInt32(),
                levelIndex = data.GetProperty("levelIndex").GetInt32(), expiresAt = MatchLifetime.Expiry(newest) });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unfinished match lookup unavailable.");
            return StatusCode(503, new { error = "Unfinished match lookup unavailable" });
        }
    }

    #endregion

    #region /matches/{matchId}/checkpoint

    [HttpPut("/matches/{matchId}/checkpoint")]
    [RequestSizeLimit(900_000)] // Leave room for Firestore's document metadata.
    public async Task<IActionResult> UpdateMatchCheckpoint(
        string matchId, [FromBody] JsonElement checkpoint, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(matchId, out Guid parsedMatchId) || parsedMatchId == Guid.Empty)
        {
            return BadRequest(new { error = "MatchId must be a non-empty GUID" });
        }

        if (checkpoint.ValueKind != JsonValueKind.Object
            || !checkpoint.TryGetProperty("matchId", out JsonElement bodyMatchId)
            || bodyMatchId.ValueKind != JsonValueKind.String
            || !Guid.TryParse(bodyMatchId.GetString(), out Guid parsedBodyMatchId)
            || parsedBodyMatchId != parsedMatchId
            || !checkpoint.TryGetProperty("checkpointVersion", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int checkpointVersion) || checkpointVersion < 1
            || !checkpoint.TryGetProperty("levelIndex", out JsonElement level)
            || level.ValueKind != JsonValueKind.Number
            || !level.TryGetInt32(out int levelIndex) || levelIndex < 0
            || !checkpoint.TryGetProperty("players", out JsonElement players)
            || players.ValueKind != JsonValueKind.Array || players.GetArrayLength() == 0
            || !checkpoint.TryGetProperty("objective", out JsonElement objective)
            || objective.ValueKind != JsonValueKind.Object
            || !checkpoint.TryGetProperty("cure", out JsonElement cure)
            || cure.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(new { error = "Missing or invalid checkpoint fields, or MatchId does not match the route" });
        }

        HashSet<string> incomingParticipants = new(StringComparer.Ordinal);
        foreach (JsonElement player in players.EnumerateArray())
        {
            if (player.ValueKind != JsonValueKind.Object
                || !player.TryGetProperty("playerId", out JsonElement playerId)
                || playerId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(playerId.GetString())
                || playerId.GetString() == "INVALID")
            {
                return BadRequest(new { error = "Every checkpoint player must have a valid playerId" });
            }

            incomingParticipants.Add(playerId.GetString()!);
        }

        DocumentReference checkpointDocument = MatchDocument(parsedMatchId);
        string documentId = checkpointDocument.Id;
        string checkpointJson = checkpoint.GetRawText();

        string uploadingPlayer = Request.Headers["X-Recovery-Player"].ToString();
        string uploadingToken = Request.Headers["X-Recovery-Token"].ToString();
        string uploadingAttempt = Request.Headers["X-Recovery-Attempt"].ToString();
        if (!incomingParticipants.Contains(uploadingPlayer)
            || !Guid.TryParse(uploadingToken, out Guid tokenId) || tokenId == Guid.Empty
            || !Guid.TryParse(uploadingAttempt, out Guid attemptId) || attemptId == Guid.Empty)
            return BadRequest(new { error = "Checkpoint requires host coordination headers" });

        uploadingToken = tokenId.ToString("N");
        uploadingAttempt = attemptId.ToString("N");

        try
        {
            // The read and write are atomic, including when uploads arrive out of order.
            async Task<IActionResult> SaveIfNewer(Transaction transaction)
            {
                DocumentSnapshot existing = await transaction.GetSnapshotAsync(checkpointDocument, cancellationToken);
                if (existing.Exists && MatchLifetime.IsUnavailable(existing))
                    return StatusCode(410, new { error = "This match is closed" });

                if (existing.Exists)
                {
                    IActionResult? participantError = CheckParticipant(existing, uploadingPlayer);
                    if (participantError != null)
                        return participantError;
                }

                DateTime now = DateTime.UtcNow;
                bool hasHost = !string.IsNullOrEmpty(ReadString(existing, "hostAttempt"));
                if (hasHost && (ReadString(existing, "hostPlayerId") != uploadingPlayer
                    || ReadString(existing, "hostToken") != uploadingToken
                    || ReadString(existing, "hostAttempt") != uploadingAttempt
                    || ReadLeaseExpiry(existing) <= now))
                    return Conflict(new { error = "Checkpoint rejected: hosting permission expired or replaced" });

                HashSet<string> participants = new(StringComparer.Ordinal);
                List<string> departedPlayers = new();
                if (existing.Exists)
                {
                    long savedVersion = existing.GetValue<long>("checkpointVersion");
                    if (checkpointVersion < savedVersion)
                    {
                        return Conflict(new { error = "Older checkpoint rejected", checkpointVersion = savedVersion });
                    }

                    if (checkpointVersion == savedVersion)
                    {
                        return Ok(new { status = "already_saved", matchId = documentId, checkpointVersion });
                    }

                    participants = ReadParticipantIds(existing);
                    if (existing.TryGetValue("departedPlayerIds", out List<string> savedDepartures))
                    {
                        departedPlayers = savedDepartures;
                    }
                }

                // Keep disconnected players until they deliberately leave or the match ends.
                participants.UnionWith(incomingParticipants);

                // Keep Unreal's full JSON unchanged; no duplicate C# model for every gameplay struct.
                Dictionary<string, object> checkpointFields = new()
                {
                    ["matchId"] = documentId,
                    ["checkpointVersion"] = checkpointVersion,
                    ["checkpointJson"] = checkpointJson,
                    ["participantIds"] = participants.ToArray(),
                    ["departedPlayerIds"] = departedPlayers,
                    ["preferredBackupId"] = Request.Headers["X-Recovery-Preferred"].ToString(),
                    ["expiresAt"] = MatchLifetime.NextExpiry(now)
                };
                if (!hasHost)
                {
                    checkpointFields["hostPlayerId"] = uploadingPlayer;
                    checkpointFields["hostToken"] = uploadingToken;
                    checkpointFields["hostAttempt"] = uploadingAttempt;
                    checkpointFields["hostSessionId"] = string.Empty;
                    checkpointFields["hostLeaseUntil"] = Timestamp.FromDateTime(now.AddSeconds(HostLeaseSeconds));
                }

                transaction.Set(checkpointDocument, checkpointFields, SetOptions.MergeAll);

                return Ok(new { status = "saved", matchId = documentId, checkpointVersion,
                    attempt = uploadingAttempt });
            }

            return await _database.RunTransactionAsync(SaveIfNewer, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Checkpoint update failed for match {MatchId}.", documentId);
            return StatusCode(500, new { error = "Could not save match checkpoint" });
        }
    }

    #endregion

    #region /matches/{matchId}/checkpoint

    [HttpGet("/matches/{matchId}/checkpoint")]
    public async Task<IActionResult> GetMatchCheckpoint(string matchId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(matchId, out Guid parsedMatchId) || parsedMatchId == Guid.Empty)
        {
            return BadRequest(new { error = "MatchId must be a non-empty GUID" });
        }

        string requester = Request.Headers["X-Recovery-Player"].ToString();
        if (string.IsNullOrWhiteSpace(requester))
            return BadRequest(new { error = "playerId is required" });

        DocumentReference reference = MatchDocument(parsedMatchId);
        string documentId = reference.Id;

        try
        {
            DocumentSnapshot checkpoint = await reference.GetSnapshotAsync(cancellationToken);
            if (MatchLifetime.IsUnavailable(checkpoint))
            {
                return NotFound(new { error = "Match checkpoint not found" });
            }

            IActionResult? participantError = CheckParticipant(checkpoint, requester, rejectDeparted: true);
            if (participantError != null)
                return participantError;

            return Content(checkpoint.GetValue<string>("checkpointJson"), "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Checkpoint read failed for match {MatchId}.", documentId);
            return StatusCode(500, new { error = "Could not read match checkpoint" });
        }
    }

    #endregion

    #region /matches/{matchId}

    [HttpDelete("/matches/{matchId}")]
    public async Task<IActionResult> DeleteMatch(string matchId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(matchId, out Guid parsedMatchId) || parsedMatchId == Guid.Empty)
        {
            return BadRequest(new { error = "MatchId must be a non-empty GUID" });
        }

        string requester = Request.Headers["X-Recovery-Player"].ToString();
        if (string.IsNullOrWhiteSpace(requester))
            return BadRequest(new { error = "playerId is required" });

        if (!Guid.TryParse(Request.Headers["X-Recovery-Token"].ToString(), out Guid token)
            || !Guid.TryParse(Request.Headers["X-Recovery-Attempt"].ToString(), out Guid attempt))
            return BadRequest(new { error = "Host coordination headers are required" });

        DocumentReference reference = MatchDocument(parsedMatchId);
        string documentId = reference.Id;

        try
        {
            return await _database.RunTransactionAsync<IActionResult>(async transaction =>
            {
                DocumentSnapshot document = await transaction.GetSnapshotAsync(reference, cancellationToken);
                if (!document.Exists)
                    return NoContent();

                IActionResult? participantError = CheckParticipant(document, requester);
                if (participantError != null)
                    return participantError;

                if (MatchLifetime.IsUnavailable(document))
                {
                    transaction.Delete(reference);
                    return NoContent();
                }

                if (ReadString(document, "hostPlayerId") != requester
                    || ReadString(document, "hostToken") != token.ToString("N")
                    || ReadString(document, "hostAttempt") != attempt.ToString("N")
                    || ReadLeaseExpiry(document) <= DateTime.UtcNow)
                    return Conflict(new { error = "Only the current host can delete this match" });

                transaction.Delete(reference);
                return NoContent();
            }, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Checkpoint deletion failed for match {MatchId}.", documentId);
            return StatusCode(500, new { error = "Could not delete match checkpoint" });
        }
    }

    #endregion

    #region /matches/{matchId}/leave

    [HttpPost("/matches/{matchId}/leave")]
    public async Task<IActionResult> LeaveMatch(
        string matchId, [FromBody] JsonElement departure, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(matchId, out Guid parsedMatchId) || parsedMatchId == Guid.Empty
            || departure.ValueKind != JsonValueKind.Object
            || !departure.TryGetProperty("playerId", out JsonElement playerId)
            || playerId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(playerId.GetString()))
        {
            return BadRequest(new { error = "A valid MatchId and playerId are required" });
        }

        DocumentReference checkpointDocument = MatchDocument(parsedMatchId);
        string documentId = checkpointDocument.Id;
        string leavingPlayerId = playerId.GetString()!;

        try
        {
            async Task<IActionResult> RecordDeparture(Transaction transaction)
            {
                DocumentSnapshot checkpoint = await transaction.GetSnapshotAsync(checkpointDocument, cancellationToken);
                if (MatchLifetime.IsUnavailable(checkpoint))
                {
                    return NoContent();
                }

                HashSet<string> participants = ReadParticipantIds(checkpoint);
                if (!participants.Contains(leavingPlayerId))
                    return StatusCode(403, new { error = "Player is not part of this match" });

                HashSet<string> departedPlayers = new(StringComparer.Ordinal);
                if (checkpoint.TryGetValue("departedPlayerIds", out List<string> savedDepartures))
                {
                    departedPlayers.UnionWith(savedDepartures);
                }

                departedPlayers.Add(leavingPlayerId);

                if (participants.IsSubsetOf(departedPlayers))
                {
                    transaction.Delete(checkpointDocument);
                    return Ok(new { status = "deleted", matchId = documentId });
                }

                Dictionary<string, object> departureFields = new()
                {
                    ["participantIds"] = participants.ToArray(),
                    ["departedPlayerIds"] = departedPlayers.ToArray()
                };
                if (ReadString(checkpoint, "hostPlayerId") == leavingPlayerId)
                {
                    departureFields["hostLeaseUntil"] = Timestamp.FromDateTime(DateTime.UtcNow);
                    departureFields["hostToken"] = string.Empty;
                    departureFields["hostSessionId"] = string.Empty;
                }

                transaction.Update(checkpointDocument, departureFields);

                return Ok(new { status = "player_left", matchId = documentId });
            }

            return await _database.RunTransactionAsync(RecordDeparture, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not record departure for match {MatchId}.", documentId);
            return StatusCode(500, new { error = "Could not record intentional leave" });
        }
    }

    #endregion

    private static HashSet<string> ReadParticipantIds(DocumentSnapshot checkpoint)
    {
        if (checkpoint.TryGetValue("participantIds", out List<string> savedParticipants))
        {
            return new HashSet<string>(savedParticipants, StringComparer.Ordinal);
        }

        // Existing checkpoints from before participant tracking still work.
        using JsonDocument storedCheckpoint = JsonDocument.Parse(checkpoint.GetValue<string>("checkpointJson"));
        HashSet<string> participants = new(StringComparer.Ordinal);
        foreach (JsonElement player in storedCheckpoint.RootElement.GetProperty("players").EnumerateArray())
        {
            string? participantId = player.GetProperty("playerId").GetString();
            if (!string.IsNullOrWhiteSpace(participantId))
            {
                participants.Add(participantId);
            }
        }

        return participants;
    }
}
