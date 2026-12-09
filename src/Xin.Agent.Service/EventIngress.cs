using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xin.Agent.Service;

public sealed class EventIngress(string source, string[] secrets, byte[]? apiToken)
{
    public async Task<IResult> Receive(HttpContext context, RunStore store)
    {
        var headers = context.Request.Headers;
        var timestamp = headers["Xin-Timestamp"].ToString();
        var id = headers["Xin-Event-Id"].ToString();
        var signature = headers["Xin-Signature"].ToString();
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            Math.Abs((decimal)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300 ||
            !Guid.TryParseExact(id, "N", out _))
            throw new ApiError(401, "invalid_signature");
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        var bytes = body.ToArray();
        if (bytes.Length > 16384) throw new ApiError(413, "event_too_large");
        var verified = false;
        if (headers.ContainsKey("Authorization"))
        {
            var header = headers.Authorization.ToString();
            if (apiToken != null && signature.Length == 0 && header.StartsWith("Bearer ", StringComparison.Ordinal))
                verified = CryptographicOperations.FixedTimeEquals(apiToken, SHA256.HashData(Encoding.UTF8.GetBytes(header[7..])));
        }
        else if (signature.Length == 64)
        {
            byte[] supplied;
            try { supplied = Convert.FromHexString(signature); }
            catch (FormatException) { throw new ApiError(401, "invalid_signature"); }
            foreach (var secret in secrets)
            {
                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
                hmac.AppendData(Encoding.UTF8.GetBytes(timestamp + "." + id + "."));
                hmac.AppendData(bytes);
                verified |= CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), supplied);
            }
        }
        if (!verified) throw new ApiError(401, "invalid_signature");
        using var doc = JsonDocument.Parse(bytes);
        var value = doc.RootElement;
        Fields.Object(value, "schemaVersion", "eventId", "source", "type", "runId", "timestamp", "payload");
        if (Fields.Number(value, "schemaVersion", 0) != 1 || Fields.Text(value, "eventId", 64) != id ||
            Fields.Text(value, "source", 64) != source || Fields.Text(value, "type", 64) is not ("input.available" or "task.changed") ||
            Fields.Number(value, "timestamp", -1) != seconds)
            throw new ApiError(422, "invalid_event_envelope");
        var run = Fields.Text(value, "runId", 64) ?? throw new ApiError(422, "missing_run");
        if (!value.TryGetProperty("payload", out var payload)) throw new ApiError(422, "missing_payload");
        if (Fields.Text(value, "type", 64) == "task.changed")
        {
            Fields.Object(payload);
            store.WakeExternal(source + "/" + id, run, Convert.ToHexString(SHA256.HashData(bytes)));
            return Results.Accepted(value: new { eventId = id, runId = run });
        }
        Fields.Object(payload, "value");
        var result = Fields.Text(payload, "value", 2048) ?? throw new ApiError(422, "missing_value");
        ProtectedValues.Reject(result);
        store.ReceiveEvent(source + "/" + id, run, result, Convert.ToHexString(SHA256.HashData(bytes)));
        return Results.Accepted(value: new { eventId = id, runId = run });
    }
}

public sealed partial class RunStore
{
    public void WakeExternal(string id, string run, string digest) => Write(() =>
    {
        if (Scalar("SELECT digest FROM callbacks WHERE event=$0 UNION ALL SELECT digest FROM inbox WHERE event=$0", id) is string old)
        {
            if (digest != old) throw new ApiError(409, "event_conflict");
            return 0;
        }
        if (Scalar("SELECT workflow FROM runs WHERE id=$0", run) as string != "delegate") throw new ApiError(404, "unknown_event_target");
        if (Convert.ToInt64(Scalar("SELECT count(*) FROM callbacks WHERE run=$0", run)) >= 128) throw new ApiError(429, "callback_capacity");
        Exec("INSERT INTO callbacks VALUES($0,$1,$2)", id, run, digest);
        Exec("UPDATE external SET due=$1 WHERE run=$0", run, Now());
        Append(run, "external.status_requested");
        return 0;
    });

    public void ReceiveEvent(string id, string run, string value, string digest) => Write(() =>
    {
        if (Scalar("SELECT digest FROM inbox WHERE event=$0 UNION ALL SELECT digest FROM callbacks WHERE event=$0", id) is string previous)
        {
            if (digest != previous) throw new ApiError(409, "event_conflict");
            return 0;
        }
        var state = Scalar("SELECT state FROM runs WHERE id=$0 AND version='xin-wait-event-v1'", run) as string;
        if (state == null) throw new ApiError(404, "unknown_event_target");
        if (state is not ("queued" or "running" or "suspended") || Scalar("SELECT event FROM inbox WHERE run=$0", run) != null)
            throw new ApiError(409, "event_target_closed");
        Exec("INSERT INTO inbox VALUES($0,$1,$2,$3)", id, run, value, digest);
        Append(run, "event.received");
        if (state == "suspended") Change(run, "resuming");
        return 0;
    });

    public string EventValue(string run)
    {
        lock (sync) return Scalar("SELECT value FROM inbox WHERE run=$0", run) as string
            ?? throw new InvalidOperationException("Missing event receipt");
    }
}
