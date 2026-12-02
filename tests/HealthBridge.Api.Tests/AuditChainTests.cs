using HealthBridge.Audit;

namespace HealthBridge.Api.Tests;

public class AuditChainTests
{
    private static List<AuditEntry> Chain(int count)
    {
        var list = new List<AuditEntry>();
        var previous = AuditChain.Genesis;
        for (var i = 1; i <= count; i++)
        {
            var e = new AuditEntry
            {
                Id = i, TimestampUtc = new DateTime(2026, 3, 1, 10, 0, i, DateTimeKind.Utc), UserId = "biller",
                Action = AuditAction.Read, ResourceType = "Patient", ResourceId = $"p{i}", HttpMethod = "GET",
                Path = $"/api/patients/p{i}", StatusCode = 200, PreviousHash = previous,
            };
            e.Hash = AuditChain.ComputeHash(e);
            previous = e.Hash;
            list.Add(e);
        }
        return list;
    }

    [Fact]
    public void Untouched_chain_verifies() => Assert.Null(AuditChain.FindFirstBroken(Chain(5)));

    [Fact]
    public void Edited_record_is_detected()
    {
        var chain = Chain(5);
        chain[2].UserId = "someone-else";
        Assert.Equal(3, AuditChain.FindFirstBroken(chain));
    }

    [Fact]
    public void Deleted_record_is_detected()
    {
        var chain = Chain(5);
        chain.RemoveAt(1);
        Assert.Equal(3, AuditChain.FindFirstBroken(chain));
    }

    [Fact]
    public void Timestamp_kind_does_not_affect_the_hash()
    {
        var chain = Chain(1);
        chain[0].TimestampUtc = DateTime.SpecifyKind(chain[0].TimestampUtc, DateTimeKind.Unspecified);
        Assert.Null(AuditChain.FindFirstBroken(chain));
    }
}
