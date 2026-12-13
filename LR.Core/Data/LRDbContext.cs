using Microsoft.EntityFrameworkCore;

namespace LR.Core.Data;

/// <summary>
/// EF Core DbContext for the LLM Router application.
/// Manages SQLite persistence for servers, presets, routing rules, and model statistics.
/// </summary>
public class LRDbContext : DbContext
{
    public DbSet<Models.ServerInstance> ServerInstances => Set<Models.ServerInstance>();
    public DbSet<Models.BackendConfig> BackendConfigs => Set<Models.BackendConfig>();
    public DbSet<Models.ModelPreset> ModelPresets => Set<Models.ModelPreset>();
    public DbSet<Models.ModelMapping> ModelMappings => Set<Models.ModelMapping>();
    public DbSet<Models.RoutingRule> RoutingRules => Set<Models.RoutingRule>();
    public DbSet<Models.ModelStatistics> ModelStatistics => Set<Models.ModelStatistics>();
    public DbSet<Models.ServerLog> ServerLogs => Set<Models.ServerLog>();
    public DbSet<Models.ApiRequestLog> ApiRequestLogs => Set<Models.ApiRequestLog>();
    public DbSet<Models.StoredResponse> StoredResponses => Set<Models.StoredResponse>();
    public DbSet<Models.LocalModel> LocalModels => Set<Models.LocalModel>();
    public DbSet<Models.ModelLibrarySettings> ModelLibrarySettings => Set<Models.ModelLibrarySettings>();
    public DbSet<Models.ApiKey> ApiKeys => Set<Models.ApiKey>();
    public DbSet<Models.ApiKeyModelPreset> ApiKeyModelPresets => Set<Models.ApiKeyModelPreset>();
    public DbSet<Models.ApiKeyUsageHourly> ApiKeyUsageHourly => Set<Models.ApiKeyUsageHourly>();
    public DbSet<Models.EngineBuild> EngineBuilds => Set<Models.EngineBuild>();
    public DbSet<Models.LlamaCppBuildRecipe> LlamaCppBuildRecipes => Set<Models.LlamaCppBuildRecipe>();
    public DbSet<Models.EngineBuildSettings> EngineBuildSettings => Set<Models.EngineBuildSettings>();
    public DbSet<Models.PlaygroundRun> PlaygroundRuns => Set<Models.PlaygroundRun>();
    public DbSet<Models.MemoryGroup> MemoryGroups => Set<Models.MemoryGroup>();
    public DbSet<Models.RemoteAgent> RemoteAgents => Set<Models.RemoteAgent>();
    public DbSet<Models.AgentSettings> AgentSettings => Set<Models.AgentSettings>();
    public DbSet<Models.VllmModel> VllmModels => Set<Models.VllmModel>();
    public DbSet<Models.VllmRecipe> VllmRecipes => Set<Models.VllmRecipe>();
    public DbSet<Models.DiscoveryExclusion> DiscoveryExclusions => Set<Models.DiscoveryExclusion>();
    public DbSet<Models.SyclKeepAliveSettings> SyclKeepAliveSettings => Set<Models.SyclKeepAliveSettings>();
    public DbSet<Models.AssistantSettings> AssistantSettings => Set<Models.AssistantSettings>();

    public LRDbContext(DbContextOptions<LRDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Remote agents. Deleting one removes the records of what lives on its disk (engine
        // installs, models); servers are deliberately Restrict — they must be deleted first, since
        // silently turning them into local servers would point them at paths on another machine.
        modelBuilder.Entity<Models.RemoteAgent>(entity =>
        {
            entity.ToTable("RemoteAgents");
            entity.HasIndex(e => e.MachineId);
            entity.HasMany(a => a.Servers)
                .WithOne(s => s.Agent)
                .HasForeignKey(s => s.AgentId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<Models.EngineBuild>()
            .HasOne(b => b.Agent).WithMany().HasForeignKey(b => b.AgentId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Models.LocalModel>()
            .HasOne(m => m.Agent).WithMany().HasForeignKey(m => m.AgentId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Models.DiscoveryExclusion>()
            .HasIndex(e => new { e.Kind, e.Path }).IsUnique();
        modelBuilder.Entity<Models.AgentSettings>(entity =>
        {
            entity.ToTable("AgentSettings");
            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        // ServerInstance configurations
        modelBuilder.Entity<Models.ServerInstance>(entity =>
        {
            entity.ToTable("ServerInstances");
            entity.HasIndex(e => e.Name).IsUnique();

            // Cascade delete: deleting a server cascades to its presets and stats
            entity.HasMany(s => s.Presets)
                .WithOne(p => p.ServerInstance)
                .HasForeignKey(p => p.ServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            // Cascade delete: deleting a server cascades to its logs
            entity.HasMany(s => s.Logs)
                .WithOne(l => l.ServerInstance)
                .HasForeignKey(l => l.ServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            // Cascade delete: deleting a server cascades to its logs
            entity.HasMany(s => s.Logs)
                .WithOne(l => l.ServerInstance)
                .HasForeignKey(l => l.ServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(s => s.ActivePreset)
                .WithMany()
                .HasForeignKey(s => s.ActivePresetId)
                .OnDelete(DeleteBehavior.SetNull);

            // One-to-one: ServerInstance -> BackendConfig (cascade delete)
            entity.HasOne(s => s.Config)
                .WithOne(c => c.ServerInstance)
                .HasForeignKey<Models.BackendConfig>(c => c.ServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // BackendConfig configurations
        modelBuilder.Entity<Models.BackendConfig>(entity =>
        {
            entity.ToTable("BackendConfigs");
            entity.HasIndex(e => e.ServerInstanceId).IsUnique();
            entity.Property(e => e.ExtraSettings).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v),
                v => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v) ?? new Dictionary<string, string>());

            // Optional link to a managed engine build — deleting the build just clears the link,
            // the server keeps working off its manual folder path (or falls back to none).
            entity.HasOne(c => c.EngineBuild)
                .WithMany()
                .HasForeignKey(c => c.EngineBuildId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Engine build registry configurations
        var stringListConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<List<string>, string>(
            v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
            v => System.Text.Json.JsonSerializer.Deserialize<List<string>>(v, (System.Text.Json.JsonSerializerOptions?)null) ?? new List<string>());

        modelBuilder.Entity<Models.EngineBuild>(entity =>
        {
            entity.ToTable("EngineBuilds");
            entity.HasIndex(e => e.InstallPath).IsUnique();

            // A deleted recipe leaves its builds in place, just unlinked.
            entity.HasOne(b => b.Recipe)
                .WithMany()
                .HasForeignKey(b => b.RecipeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Models.LlamaCppBuildRecipe>(entity =>
        {
            entity.ToTable("LlamaCppBuildRecipes");
            entity.Property(e => e.CMakeArgs).HasConversion(stringListConverter);
            entity.Property(e => e.ExtraArtifactGlobs).HasConversion(stringListConverter);
        });

        modelBuilder.Entity<Models.EngineBuildSettings>(entity =>
        {
            entity.ToTable("EngineBuildSettings");
        });

        modelBuilder.Entity<Models.SyclKeepAliveSettings>(entity =>
        {
            entity.ToTable("SyclKeepAliveSettings");
            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<Models.AssistantSettings>(entity =>
        {
            entity.ToTable("AssistantSettings");
            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        // ModelPreset configurations
        modelBuilder.Entity<Models.ModelPreset>(entity =>
        {
            entity.ToTable("ModelPresets");
            entity.Property(e => e.EngineSettings).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v),
                v => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v) ?? new Dictionary<string, string>(),
                new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (h, kv) => HashCode.Combine(h, kv.Key, kv.Value)),
                    v => new Dictionary<string, string>(v)));
            entity.Property(e => e.Flags).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v),
                v => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v) ?? new Dictionary<string, string>());

            // Optional link to the model registry — a deleted model just clears the link,
            // the preset's own ModelPath keeps working.
            entity.HasOne(p => p.Model)
                .WithMany(m => m.Presets)
                .HasForeignKey(p => p.ModelId)
                .OnDelete(DeleteBehavior.SetNull);

            // Same pattern for the draft model (speculative decoding) and multimodal projector
            // links — each just caches the linked model's file path, so losing the link on
            // deletion leaves the preset's own SpecDraftModel/Mmproj path working.
            entity.HasOne(p => p.SpecDraftModelRef)
                .WithMany()
                .HasForeignKey(p => p.SpecDraftModelId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(p => p.MmprojModelRef)
                .WithMany()
                .HasForeignKey(p => p.MmprojId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Model mappings: names are matched case-insensitively, so they are unique that way too.
        modelBuilder.Entity<Models.ModelMapping>(entity =>
        {
            entity.Property(e => e.Name).UseCollation("NOCASE");
            entity.HasIndex(e => e.Name).IsUnique();
        });

        // LocalModel configurations
        modelBuilder.Entity<Models.LocalModel>(entity =>
        {
            entity.ToTable("LocalModels");
            entity.HasIndex(e => e.FilePath).IsUnique();
        });

        // vLLM models and their saved recipes. A preset only copies a recipe's settings, so
        // deleting a model or recipe leaves presets made from it working.
        modelBuilder.Entity<Models.VllmModel>(entity =>
        {
            entity.ToTable("VllmModels");
            entity.HasIndex(e => e.HfId).IsUnique();
            entity.HasMany(m => m.Recipes)
                .WithOne(r => r.VllmModel)
                .HasForeignKey(r => r.VllmModelId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Models.VllmRecipe>(entity =>
        {
            entity.ToTable("VllmRecipes");
            entity.Property(e => e.Settings).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v),
                v => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v) ?? new Dictionary<string, string>(),
                new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (h, kv) => HashCode.Combine(h, kv.Key, kv.Value)),
                    v => new Dictionary<string, string>(v)));
        });

        // ModelLibrarySettings configurations
        modelBuilder.Entity<Models.ModelLibrarySettings>(entity =>
        {
            entity.ToTable("ModelLibrarySettings");
        });

        // RoutingRule configurations
        modelBuilder.Entity<Models.RoutingRule>(entity =>
        {
            entity.ToTable("RoutingRules");
            entity.HasOne(r => r.TargetServerInstance)
                .WithMany()
                .HasForeignKey(r => r.TargetServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ServerLog configurations
        modelBuilder.Entity<Models.ServerLog>(entity =>
        {
            entity.ToTable("ServerLogs");
            entity.HasIndex(e => new { e.ServerInstanceId, e.Timestamp });
        });

        // ModelStatistics configurations
        modelBuilder.Entity<Models.ModelStatistics>(entity =>
        {
            entity.ToTable("ModelStatistics");

            // DateTimeOffset → round-trip UTC TEXT ("O" format). The fixed-width, always-UTC
            // representation sorts lexicographically in the same order as chronologically, so
            // SQLite can seek/order on it and EF translates `Timestamp >= from` etc. to SQL.
            entity.Property(s => s.Timestamp).HasConversion(
                v => v.UtcDateTime.ToString("O"),
                v => DateTimeOffset.Parse(v));

            entity.HasOne(s => s.ServerInstance)
                .WithMany()
                .HasForeignKey(s => s.ServerInstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(s => s.Preset)
                .WithMany()
                .HasForeignKey(s => s.PresetId)
                .OnDelete(DeleteBehavior.SetNull);

            // Optional FK to ApiKey — stats survive key deletion
            entity.HasOne(s => s.ApiKey)
                .WithMany()
                .HasForeignKey(s => s.ApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);

            // Composite index for time-range queries per server
            entity.HasIndex(e => new { e.ServerInstanceId, e.Timestamp });

            // Index for per-key usage aggregation over a time range
            entity.HasIndex(e => new { e.ApiKeyId, e.Timestamp });

            // Index for preset-based context usage queries
            entity.HasIndex(e => new { e.PresetId, e.Timestamp });
        });

        // ApiRequestLog configurations
        modelBuilder.Entity<Models.ApiRequestLog>(entity =>
        {
            entity.ToTable("ApiRequestLogs");

            // DateTimeOffset → round-trip UTC TEXT ("O" format), matching ModelStatistics.
            // Without this the SQLite provider stores DateTimeOffset in a format it can't
            // compare or order in SQL, forcing every "recent logs" read to pull the whole
            // table into memory. The "O" format sorts lexicographically = chronologically,
            // so `ORDER BY Timestamp DESC LIMIT n` uses IX_ApiRequestLogs_Timestamp.
            entity.Property(l => l.Timestamp).HasConversion(
                v => v.UtcDateTime.ToString("O"),
                v => DateTimeOffset.Parse(v));

            // Optional FK to ServerInstance — logs survive server deletion
            entity.HasOne(l => l.ServerInstance)
                .WithMany()
                .HasForeignKey(l => l.ServerInstanceId)
                .OnDelete(DeleteBehavior.SetNull);

            // Optional FK to ModelPreset — logs survive preset deletion
            entity.HasOne(l => l.Preset)
                .WithMany()
                .HasForeignKey(l => l.PresetId)
                .OnDelete(DeleteBehavior.SetNull);

            // Optional FK to ApiKey — logs survive key deletion
            entity.HasOne(l => l.ApiKey)
                .WithMany()
                .HasForeignKey(l => l.ApiKeyId)
                .OnDelete(DeleteBehavior.SetNull);

            // Index for retention cleanup queries (delete old records by timestamp)
            entity.HasIndex(e => e.Timestamp);

            // Composite index for filtering by protocol + time range
            entity.HasIndex(e => new { e.Protocol, e.Timestamp });
        });

        // PlaygroundRun configurations (benchmark record of Playground chat turns)
        modelBuilder.Entity<Models.PlaygroundRun>(entity =>
        {
            entity.ToTable("PlaygroundRuns");

            // Round-trip UTC TEXT, matching ModelStatistics/ApiRequestLog so ORDER BY works in SQL.
            entity.Property(r => r.Timestamp).HasConversion(
                v => v.UtcDateTime.ToString("O"),
                v => DateTimeOffset.Parse(v));

            // Runs outlive their preset — the name and settings snapshot are copied onto the row.
            entity.HasOne(r => r.Preset)
                .WithMany()
                .HasForeignKey(r => r.PresetId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => e.Timestamp);
            entity.HasIndex(e => new { e.PresetId, e.Timestamp });
        });

        // StoredResponse configurations (OpenAI Responses API conversation state)
        modelBuilder.Entity<Models.StoredResponse>(entity =>
        {
            entity.ToTable("StoredResponses");
            entity.HasKey(e => e.Id);

            // Used to walk previous_response_id chains and for retention cleanup.
            entity.HasIndex(e => e.PreviousResponseId);
            entity.HasIndex(e => e.CreatedAt);
        });

        // ApiKey configurations
        modelBuilder.Entity<Models.ApiKey>(entity =>
        {
            entity.ToTable("ApiKeys");
            entity.HasIndex(e => e.KeyHash).IsUnique();
        });

        // ApiKeyUsageHourly: per key × model × UTC hour usage rollup for usage reports.
        modelBuilder.Entity<Models.ApiKeyUsageHourly>(entity =>
        {
            entity.ToTable("ApiKeyUsageHourly");

            // The composite key doubles as the ON CONFLICT target of the recording upsert
            // (see ApiKeyUsageService.RecordAsync). ApiKeyId is Guid.Empty, not NULL, for
            // keyless requests because SQLite never treats NULLs as conflicting.
            entity.HasKey(e => new { e.HourStart, e.ApiKeyId, e.ModelName });

            // Round-trip UTC TEXT, matching ModelStatistics, so range filters run in SQL.
            entity.Property(e => e.HourStart).HasConversion(
                v => v.UtcDateTime.ToString("O"),
                v => DateTimeOffset.Parse(v));

            // Per-key report filter over a time range.
            entity.HasIndex(e => new { e.ApiKeyId, e.HourStart });
        });

        // ApiKeyModelPreset configurations (many-to-many join: key <-> allowed preset)
        modelBuilder.Entity<Models.ApiKeyModelPreset>(entity =>
        {
            entity.ToTable("ApiKeyModelPresets");
            entity.HasKey(e => new { e.ApiKeyId, e.ModelPresetId });

            // Deleting a key drops its scoping rows; deleting a preset drops any rows that
            // reference it (the key itself keeps existing, just with one less allowed model).
            entity.HasOne(e => e.ApiKey)
                .WithMany(k => k.AllowedPresets)
                .HasForeignKey(e => e.ApiKeyId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ModelPreset)
                .WithMany()
                .HasForeignKey(e => e.ModelPresetId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
