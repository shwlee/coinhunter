using System.Text.Json.Nodes;

namespace CoinHunter.Execution.Host.Services;

public static class JournalRecovery
{
    public sealed record Recovery(JsonObject Recording, JsonObject? Finished);

    public static async Task<JsonObject> Recover(string root, Guid id) =>
        (await Scan(root, id)).Recording;

    public static async Task<Recovery> Scan(string root, Guid id, string journalDirectory = "journals")
    {
        var complete = Path.Combine(root, journalDirectory, id + ".jsonl");
        var partial = Path.Combine(root, journalDirectory, id + ".partial.jsonl");
        var path = File.Exists(complete) ? complete : partial;
        long seq = 0, validBytes = 0;
        JsonObject? finished = null;
        bool sawFinish = false;
        if (File.Exists(path))
        {
            // Stream lines with a bounded event size. Preserve partial records for operator inspection.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var line = new List<byte>(); var buffer = new byte[65536]; var bad = false;
            while (!bad)
            {
                var count = await stream.ReadAsync(buffer); if (count == 0) break;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] != 10) { line.Add(buffer[i]); if (line.Count > 4 * 1024 * 1024) { bad = true; break; } continue; }
                    try
                    {
                        if (JsonNode.Parse(line.ToArray()) is not JsonObject item ||
                            item["seq"] is not JsonValue sequence || !sequence.TryGetValue<long>(out var next) || next != seq + 1)
                        { bad = true; break; }
                        var type = item["type"] is JsonValue tag && tag.TryGetValue<string>(out var eventType) ? eventType : null;
                        if (type == "finished")
                        {
                            finished = !sawFinish && item["payload"] is JsonObject payload &&
                                payload["reason"] is JsonValue reason && reason.TryGetValue<string>(out var endReason) &&
                                endReason == "coins-collected" ? payload : null;
                            sawFinish = true;
                        }
                        else if (finished is not null && (type is "late-result" or "late-failure") &&
                            item["payload"] is JsonObject late && late["officialTiming"] is JsonArray timing)
                            finished["officialTiming"] = timing.DeepClone();
                        seq++; validBytes += line.Count + 1; line.Clear();
                    }
                    catch (System.Text.Json.JsonException) { bad = true; break; }
                }
            }
            if (path == partial) { stream.SetLength(validBytes); stream.Flush(true); }
            else if (bad || line.Count != 0) throw new InvalidDataException("Completed journal is corrupt.");
            else stream.Flush(true);
        }
        return new(new JsonObject { ["status"] = File.Exists(complete) ? "complete" : "partial", ["key"] = id.ToString(), ["durableThroughSeq"] = seq }, finished);
    }
}
