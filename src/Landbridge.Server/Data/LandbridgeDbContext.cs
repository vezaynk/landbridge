using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Data;

public sealed class LandbridgeDbContext(DbContextOptions<LandbridgeDbContext> options) : DbContext(options)
{
    public DbSet<CredentialEntity> Credentials => Set<CredentialEntity>();
    public DbSet<RunnerEntity> Runners => Set<RunnerEntity>();
    public DbSet<ScopeEntity> Scopes => Set<ScopeEntity>();
    public DbSet<RunnerEnvelopeEntity> RunnerEnvelopes => Set<RunnerEnvelopeEntity>();
    public DbSet<SessionEntity> Sessions => Set<SessionEntity>();
    public DbSet<SessionMessageEntity> SessionMessages => Set<SessionMessageEntity>();
    public DbSet<AttentionItemEntity> AttentionItems => Set<AttentionItemEntity>();
    public DbSet<PreviewEntity> Previews => Set<PreviewEntity>();
    public DbSet<TunnelEntity> Tunnels => Set<TunnelEntity>();
    public DbSet<TelemetrySpanEntity> TelemetrySpans => Set<TelemetrySpanEntity>();
    public DbSet<SystemSettingEntity> SystemSettings => Set<SystemSettingEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.UseOpenIddict();

        modelBuilder.Entity<CredentialEntity>(b =>
        {
            b.ToTable("credentials");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.Kind, x.SubjectId });
        });

        modelBuilder.Entity<RunnerEntity>(b =>
        {
            b.ToTable("runners");
            b.HasKey(x => x.Id);
            b.Property(x => x.Capabilities).HasColumnType("jsonb");
        });

        modelBuilder.Entity<ScopeEntity>(b =>
        {
            b.ToTable("scopes");
            b.HasKey(x => x.Id);
        });

        modelBuilder.Entity<RunnerEnvelopeEntity>(b =>
        {
            b.ToTable("runner_envelopes");
            b.HasKey(x => x.Seq);
            b.Property(x => x.Seq).UseIdentityAlwaysColumn();
            b.HasIndex(x => x.Id).IsUnique();
            b.HasIndex(x => new { x.RunnerId, x.Direction, x.Seq });
            b.Property(x => x.Payload).HasColumnType("jsonb");
        });

        modelBuilder.Entity<SessionEntity>(b =>
        {
            b.ToTable("sessions");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.ScopeId);
            b.HasIndex(x => x.RunnerId);
        });

        modelBuilder.Entity<SessionMessageEntity>(b =>
        {
            b.ToTable("session_messages");
            b.HasKey(x => x.Id);
            b.Property(x => x.Seq).UseIdentityAlwaysColumn();
            b.HasIndex(x => x.Seq).IsUnique();
            b.HasIndex(x => new { x.SessionId, x.Seq });
            b.Property(x => x.Structured).HasColumnType("jsonb");
        });

        modelBuilder.Entity<AttentionItemEntity>(b =>
        {
            b.ToTable("attention_items");
            b.HasKey(x => x.Id);
            b.HasIndex(x => new { x.Status, x.CreatedAt });
            b.HasIndex(x => new { x.ScopeId, x.Status });
            b.Property(x => x.Payload).HasColumnType("jsonb");
            b.Property(x => x.Resolution).HasColumnType("jsonb");
        });

        modelBuilder.Entity<PreviewEntity>(b =>
        {
            b.ToTable("previews");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.Slug).IsUnique();
        });

        modelBuilder.Entity<TunnelEntity>(b =>
        {
            b.ToTable("tunnels");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.GrantHash).IsUnique();
            b.HasIndex(x => x.RunnerId);
        });

        modelBuilder.Entity<TelemetrySpanEntity>(b =>
        {
            b.ToTable("telemetry_spans");
            b.HasKey(x => x.SpanId);
            b.HasIndex(x => x.SessionId);
            b.HasIndex(x => x.StartTime);
            b.Property(x => x.Attributes).HasColumnType("jsonb");
        });

        modelBuilder.Entity<SystemSettingEntity>(b =>
        {
            b.ToTable("system_settings");
            b.HasKey(x => x.Key);
        });
    }

    public static async Task InitializeSchemaAsync(LandbridgeDbContext db, CancellationToken ct = default)
    {
        var createdFresh = await db.Database.EnsureCreatedAsync(ct);
        if (!createdFresh)
        {
            var openIddictTables = db.Model.GetEntityTypes()
                .Where(e => e.Name.Contains("OpenIddict", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.GetTableName())
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var missingAny = false;
            foreach (var table in openIddictTables)
            {
                var regclassArg = $"public.\"{table}\"";
                var exists = await db.Database
                    .SqlQuery<bool>($"SELECT to_regclass({regclassArg}) IS NOT NULL AS \"Value\"")
                    .SingleAsync(ct);
                if (!exists)
                {
                    missingAny = true;
                    break;
                }
            }

            if (missingAny)
            {
                // Upgrade pre-existing databases (where EnsureCreatedAsync is a no-op) with OpenIddict's EF Core tables.
                var script = db.Database.GenerateCreateScript()
                    .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal)
                    .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ", StringComparison.Ordinal)
                    .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal);
                await db.Database.ExecuteSqlRawAsync(script, ct);
            }
        }

        const string sql = """
            DROP TABLE IF EXISTS oauth_clients;
            DROP TABLE IF EXISTS device_authorizations;
            DROP TABLE IF EXISTS oauth_codes;

            ALTER TABLE runners REPLICA IDENTITY FULL;
            ALTER TABLE scopes REPLICA IDENTITY FULL;
            ALTER TABLE sessions REPLICA IDENTITY FULL;
            ALTER TABLE session_messages REPLICA IDENTITY FULL;
            ALTER TABLE attention_items REPLICA IDENTITY FULL;
            ALTER TABLE previews REPLICA IDENTITY FULL;
            ALTER TABLE tunnels REPLICA IDENTITY FULL;
            ALTER TABLE telemetry_spans REPLICA IDENTITY FULL;
            ALTER TABLE system_settings REPLICA IDENTITY FULL;
            """;
        await db.Database.ExecuteSqlRawAsync(sql, ct);
    }
}
