using Harness.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ControlPlane.Host.Persistence;

public sealed class HarnessDbContext(DbContextOptions<HarnessDbContext> options) : DbContext(options)
{
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<EvalRunReport> EvalRunReports => Set<EvalRunReport>();
    public DbSet<EvalScenarioResult> EvalScenarioResults => Set<EvalScenarioResult>();
    public DbSet<ControlPlaneState> ControlPlaneStates => Set<ControlPlaneState>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<DateTimeOffsetToBinaryConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Incident>(entity =>
        {
            entity.ToTable("incidents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Repository).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Signature).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Source).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.ServiceName).HasMaxLength(128).IsRequired();
            entity.Property(x => x.RequestName).HasMaxLength(160).IsRequired();
            entity.Property(x => x.ExceptionType).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(240).IsRequired();
            entity.Property(x => x.Summary).HasMaxLength(4000).IsRequired();
            entity.Property(x => x.SampleTraceId).HasMaxLength(128);
            entity.HasIndex(x => x.Signature);
            entity.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<AgentRun>(entity =>
        {
            entity.ToTable("agent_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Repository).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Mode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.TriggeredBy).HasMaxLength(128).IsRequired();
            entity.Property(x => x.BranchName).HasMaxLength(180);
            entity.Property(x => x.ModelUsed).HasMaxLength(120).IsRequired();
            entity.Property(x => x.DiagnosticSummary).HasMaxLength(4000);
            entity.HasIndex(x => new { x.Repository, x.IssueNumber });
            entity.HasIndex(x => x.CreatedAtUtc);
        });

        modelBuilder.Entity<EvalRunReport>(entity =>
        {
            entity.ToTable("eval_run_reports");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Repository).HasMaxLength(160).IsRequired();
            entity.Property(x => x.TargetEnvironmentUrl).HasMaxLength(300).IsRequired();
            entity.Property(x => x.ModelName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.SummaryMarkdown).HasMaxLength(8000).IsRequired();

            entity.HasMany(x => x.Scenarios)
                .WithOne()
                .HasForeignKey(x => x.EvalRunReportId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Scenarios).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<EvalScenarioResult>(entity =>
        {
            entity.ToTable("eval_scenario_results");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.ScenarioName).HasMaxLength(200).IsRequired();
            entity.Property(x => x.FailureReason).HasMaxLength(2000);
            entity.HasIndex(x => x.EvalRunReportId);
        });

        modelBuilder.Entity<ControlPlaneState>(entity =>
        {
            entity.ToTable("control_plane_state");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.KillSwitchReason).HasMaxLength(500);
            entity.Property(x => x.UpdatedBy).HasMaxLength(128).IsRequired();
        });
    }
}

public sealed class HarnessDbContextFactory : IDesignTimeDbContextFactory<HarnessDbContext>
{
    public HarnessDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<HarnessDbContext>();
        optionsBuilder.UseSqlite("Data Source=harness.db");
        return new HarnessDbContext(optionsBuilder.Options);
    }
}
