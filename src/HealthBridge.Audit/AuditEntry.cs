using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HealthBridge.Audit;

public enum AuditAction { Read, Create, Update, Delete, Export, Submit, Login }

public enum AuditOutcome { Success, Denied, Failed }

/// <summary>
/// One audit record. Records form a hash chain: each <see cref="Hash"/> covers the record's own
/// fields plus the previous record's hash, so editing or deleting any row breaks verification.
/// </summary>
public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public AuditAction Action { get; set; }
    public required string ResourceType { get; set; }
    public string? ResourceId { get; set; }
    public string? PatientId { get; set; }
    public required string HttpMethod { get; set; }
    public required string Path { get; set; }
    public int StatusCode { get; set; }
    public AuditOutcome Outcome { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
    public long DurationMs { get; set; }
    public string PreviousHash { get; set; } = AuditChain.Genesis;
    public string Hash { get; set; } = "";
}

public static class AuditChain
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public static string ComputeHash(AuditEntry e)
    {
        var canonical = string.Join('|',
            // Format without DateTimeKind: databases often hand back Kind=Unspecified, which must not change the hash.
            e.TimestampUtc.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture), e.UserId, e.UserName, e.Action, e.ResourceType,
            e.ResourceId, e.PatientId, e.HttpMethod, e.Path, e.StatusCode.ToString(CultureInfo.InvariantCulture),
            e.Outcome, e.IpAddress, e.CorrelationId, e.PreviousHash);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>Checks entries (in insertion order). Returns the id of the first broken record, or null.</summary>
    public static long? FindFirstBroken(IEnumerable<AuditEntry> orderedEntries)
    {
        var previous = Genesis;
        foreach (var e in orderedEntries)
        {
            if (e.PreviousHash != previous || ComputeHash(e) != e.Hash) return e.Id;
            previous = e.Hash;
        }
        return null;
    }
}
