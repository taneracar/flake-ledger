using FlakeLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace FlakeLedger.Api.Data;

public sealed class Run
{
    /// <summary>Server-assigned, strictly increasing. Orders results without trusting CI clocks.</summary>
    public long Seq { get; set; }
    public required string ExternalRunId { get; set; }
    public int Attempt { get; set; }
    public required string Commit { get; set; }
    public required string Branch { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public List<Result> Results { get; set; } = [];
}

public sealed class Result
{
    public long Id { get; set; }
    public long RunSeq { get; set; }
    public Run Run { get; set; } = null!;
    public required string TestId { get; set; }
    public required string Suite { get; set; }
    public required string Name { get; set; }
    public Outcome Outcome { get; set; }
    public double DurationSec { get; set; }
    public bool FlakyInRun { get; set; }
    public string? Message { get; set; }
    public string? Fingerprint { get; set; }
}

public sealed class Quarantine
{
    public required string TestId { get; set; }
    public required string Reason { get; set; }
    public required string Owner { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Last run seq at the moment of quarantine; release counting starts after it.</summary>
    public long SinceRunSeq { get; set; }
}

public sealed class LedgerDb(DbContextOptions<LedgerDb> options) : DbContext(options)
{
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<Result> Results => Set<Result>();
    public DbSet<Quarantine> Quarantines => Set<Quarantine>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Run>(e =>
        {
            e.HasKey(r => r.Seq);
            e.Property(r => r.Seq).ValueGeneratedOnAdd();
            // One CI job attempt is ingested once; re-uploads are idempotent.
            e.HasIndex(r => new { r.ExternalRunId, r.Attempt }).IsUnique();
            e.HasIndex(r => r.Branch);
            e.Property(r => r.ExternalRunId).HasMaxLength(100);
            e.Property(r => r.Commit).HasMaxLength(40);
            e.Property(r => r.Branch).HasMaxLength(200);
        });

        b.Entity<Result>(e =>
        {
            e.HasOne(r => r.Run).WithMany(r => r.Results).HasForeignKey(r => r.RunSeq);
            e.HasIndex(r => new { r.TestId, r.RunSeq });
            e.HasIndex(r => new { r.RunSeq, r.TestId }).IsUnique();
            e.Property(r => r.Outcome).HasConversion<string>().HasMaxLength(10);
        });

        b.Entity<Quarantine>(e =>
        {
            e.HasKey(q => q.TestId);
            e.Property(q => q.Reason).HasMaxLength(500);
            e.Property(q => q.Owner).HasMaxLength(100);
        });
    }
}
