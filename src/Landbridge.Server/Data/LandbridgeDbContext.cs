using Microsoft.EntityFrameworkCore;

namespace Landbridge.Server.Data;

public sealed class LandbridgeDbContext(DbContextOptions<LandbridgeDbContext> options) : DbContext(options)
{
    public DbSet<CredentialEntity> Credentials => Set<CredentialEntity>();
    public DbSet<DeviceAuthorizationEntity> DeviceAuthorizations => Set<DeviceAuthorizationEntity>();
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
    public DbSet<OAuthAuthorizationCodeEntity> OAuthCodes => Set<OAuthAuthorizationCodeEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CredentialEntity>(b =>
        {
            b.ToTable("credentials");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.Kind, x.SubjectId });
        });

        modelBuilder.Entity<DeviceAuthorizationEntity>(b =>
        {
            b.ToTable("device_authorizations");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.DeviceCodeHash).IsUnique();
            b.HasIndex(x => x.UserCode).IsUnique();
            b.Property(x => x.Metadata).HasColumnType("jsonb");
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

        modelBuilder.Entity<OAuthAuthorizationCodeEntity>(b =>
        {
            b.ToTable("oauth_codes");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.CodeHash).IsUnique();
        });
    }

    public static async Task InitializeSchemaAsync(LandbridgeDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);

        // Ensure mutable tables replicated via ElectricSQL emit full rows on UPDATE/DELETE.
        const string sql = """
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
