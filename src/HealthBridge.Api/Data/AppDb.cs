using HealthBridge.Audit;
using Microsoft.EntityFrameworkCore;

namespace HealthBridge.Api.Data;

public sealed class Patient
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string FirstName { get; set; }
    public required string LastName { get; set; }
    public DateOnly DateOfBirth { get; set; }
    public required string Gender { get; set; }          // M / F / U
    public required string MemberId { get; set; }
    public required string PayerId { get; set; }
    public required string PayerName { get; set; }
    public required string AddressLine1 { get; set; }
    public required string City { get; set; }
    public required string State { get; set; }
    public required string Zip { get; set; }
}

public enum ClaimStatus { Draft, Queued, Submitted, Accepted, Rejected }

public sealed class Claim
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PatientId { get; set; }
    public Patient? Patient { get; set; }
    public required string PatientControlNumber { get; set; }
    public required string DiagnosisCodes { get; set; }   // comma separated ICD-10
    public string PlaceOfService { get; set; } = "11";
    public ClaimStatus Status { get; set; }
    public int? BatchId { get; set; }
    public string? StatusDetail { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedUtc { get; set; }
    public List<ClaimLine> Lines { get; set; } = [];
}

public sealed class ClaimLine
{
    public int Id { get; set; }
    public Guid ClaimId { get; set; }
    public required string ProcedureCode { get; set; }
    public string? Modifiers { get; set; }
    public decimal Charge { get; set; }
    public int Units { get; set; }
    public DateOnly ServiceDate { get; set; }
    public required string DiagnosisPointers { get; set; } // e.g. "1,2"
}

public enum BatchStatus { Sent, Acknowledged, Rejected }

public sealed class ClaimBatch
{
    public int Id { get; set; }                      // doubles as ISA13 / GS06 control number
    public required string FileName { get; set; }
    public int ClaimCount { get; set; }
    public BatchStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? AcknowledgedUtc { get; set; }
}

public sealed class EligibilityCheck
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PatientId { get; set; }
    public required string TraceNumber { get; set; }
    public bool IsActive { get; set; }
    public required string Request270 { get; set; }
    public required string Response271 { get; set; }
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Claim> Claims => Set<Claim>();
    public DbSet<ClaimBatch> Batches => Set<ClaimBatch>();
    public DbSet<EligibilityCheck> EligibilityChecks => Set<EligibilityCheck>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Patient>(e =>
        {
            e.HasIndex(p => new { p.PayerId, p.MemberId }).IsUnique();
            e.Property(p => p.Gender).HasMaxLength(1);
        });
        b.Entity<Claim>(e =>
        {
            e.HasIndex(c => c.PatientControlNumber).IsUnique();
            e.HasIndex(c => c.Status);
            e.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
            e.HasMany(c => c.Lines).WithOne().HasForeignKey(l => l.ClaimId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ClaimLine>().Property(l => l.Charge).HasPrecision(10, 2);
        b.Entity<ClaimBatch>().Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
        b.Entity<AuditEntry>(e =>
        {
            e.HasIndex(a => a.PatientId);
            e.HasIndex(a => a.UserId);
            e.HasIndex(a => a.TimestampUtc);
            e.Property(a => a.Action).HasConversion<string>().HasMaxLength(16);
            e.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(16);
        });
    }
}

/// <summary>EF Core implementation of the audit store.</summary>
public sealed class EfAuditStore(AppDb db) : IAuditStore
{
    public Task<string?> GetLastHashAsync(CancellationToken ct) =>
        db.AuditEntries.OrderByDescending(a => a.Id).Select(a => a.Hash).FirstOrDefaultAsync(ct);

    public async Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        db.AuditEntries.Add(entry);
        await db.SaveChangesAsync(ct);
    }
}

public static class SeedData
{
    /// <summary>Synthetic patients only. No real person or payer data is used anywhere in this repo.</summary>
    public static async Task EnsureSeededAsync(AppDb db)
    {
        await db.Database.EnsureCreatedAsync();
        if (await db.Patients.AnyAsync()) return;
        db.Patients.AddRange(
            new Patient { FirstName = "Jane", LastName = "Sample", DateOfBirth = new(1985, 4, 12), Gender = "F", MemberId = "W100200300", PayerId = "60054", PayerName = "DEMO HEALTH PLAN", AddressLine1 = "100 Main St", City = "Austin", State = "TX", Zip = "78701" },
            new Patient { FirstName = "Omar", LastName = "Example", DateOfBirth = new(1972, 11, 3), Gender = "M", MemberId = "W555666777", PayerId = "60054", PayerName = "DEMO HEALTH PLAN", AddressLine1 = "22 Oak Ave", City = "Denver", State = "CO", Zip = "80202" },
            new Patient { FirstName = "Lena", LastName = "Testcase", DateOfBirth = new(1999, 1, 30), Gender = "F", MemberId = "X000000001", PayerId = "87726", PayerName = "SAMPLE MUTUAL", AddressLine1 = "9 Pine Rd", City = "Columbus", State = "OH", Zip = "43004" });
        await db.SaveChangesAsync();
    }
}
