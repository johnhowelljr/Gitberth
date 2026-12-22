using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gitberth.Data;

public class GitberthDb(DbContextOptions<GitberthDb> options) : DbContext(options)
{
    public DbSet<AppDefinition> Apps => Set<AppDefinition>();
    public DbSet<PortMapping> Ports => Set<PortMapping>();
    public DbSet<EnvVar> EnvVars => Set<EnvVar>();
    public DbSet<VolumeMount> Volumes => Set<VolumeMount>();
    public DbSet<CustomDomain> Domains => Set<CustomDomain>();
    public DbSet<DomainRemoval> DomainRemovals => Set<DomainRemoval>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<AppNetwork> AppNetworks => Set<AppNetwork>();
    public DbSet<KeptNetwork> KeptNetworks => Set<KeptNetwork>();
    public DbSet<ContainerPortNote> ContainerPortNotes => Set<ContainerPortNote>();
    public DbSet<ContainerChangeEntry> ContainerChanges => Set<ContainerChangeEntry>();
    public DbSet<RegistryCredential> Registries => Set<RegistryCredential>();
    public DbSet<ImageCheck> ImageChecks => Set<ImageCheck>();
    public DbSet<ActivityEntry> Activity => Set<ActivityEntry>();
    public DbSet<PreviewInfo> Previews => Set<PreviewInfo>();
    public DbSet<DeployHook> DeployHooks => Set<DeployHook>();
    public DbSet<ManagedDatabase> ManagedDatabases => Set<ManagedDatabase>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<ScheduledCommand> ScheduledCommands => Set<ScheduledCommand>();
    public DbSet<CommandRun> CommandRuns => Set<CommandRun>();
    public DbSet<ConfigFile> ConfigFiles => Set<ConfigFile>();
    // [B6] Settings › Shared variables, and the apps that picked them.
    public DbSet<SharedVariable> SharedVariables => Set<SharedVariable>();
    public DbSet<SharedVariableApp> SharedVariableApps => Set<SharedVariableApp>();
    // Settings › Engines: the engines besides the home engine (Proxmox servers).
    public DbSet<EngineDefinition> Engines => Set<EngineDefinition>();
    public DbSet<SiteDefinition> Sites => Set<SiteDefinition>();
    public DbSet<SiteVersion> SiteVersions => Set<SiteVersion>();
    public DbSet<GuestPass> GuestPasses => Set<GuestPass>();
    public DbSet<ShareLink> ShareLinks => Set<ShareLink>();
    // The people who sign in (Settings › Users), and their one-time invitation and password links.
    public DbSet<GitberthUser> Users => Set<GitberthUser>();
    public DbSet<UserLink> UserLinks => Set<UserLink>();
    // Their ways to sign in besides a password: two-step's recovery codes, passkeys, and linked Google and GitHub accounts.
    public DbSet<UserRecoveryCode> UserRecoveryCodes => Set<UserRecoveryCode>();
    public DbSet<UserPasskey> UserPasskeys => Set<UserPasskey>();
    public DbSet<UserLogin> UserLogins => Set<UserLogin>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppDefinition>(e =>
        {
            e.ToTable("Apps");
            e.HasIndex(a => a.Slug).IsUnique();
            // SQLite lets any number of rows have no Container: every app Gitberth creates is gb-<slug>.
            e.HasIndex(a => a.Container).IsUnique();
            e.Property(a => a.DockerfileMode).HasConversion<string>();
            e.Property(a => a.DesiredState).HasConversion<string>();
            e.Property(a => a.Source).HasConversion<string>().HasDefaultValue(Gitberth.Apps.AppSource.Git).HasSentinel(Gitberth.Apps.AppSource.Git);
            e.Property(a => a.UpdatePolicy).HasConversion<string>().HasDefaultValue(Gitberth.Apps.UpdatePolicy.Off).HasSentinel(Gitberth.Apps.UpdatePolicy.Off);
            // Tell me unless chosen: rows from before it came get it from the column's default.
            e.Property(a => a.BaseImagePolicy).HasConversion<string>().HasDefaultValue(Gitberth.Apps.UpdatePolicy.Notify).HasSentinel(Gitberth.Apps.UpdatePolicy.Notify);
            e.Property(a => a.PreviewMode).HasConversion<string>().HasDefaultValue(PreviewMode.Off).HasSentinel(PreviewMode.Off);
            e.Property(a => a.PreviewDatabases).HasConversion<string>().HasDefaultValue(PreviewDatabaseMode.Empty).HasSentinel(PreviewDatabaseMode.Empty);
            e.Property(a => a.PasswordScope).HasConversion<string>().HasDefaultValue(PasswordScope.Off).HasSentinel(PasswordScope.Off);
            // A preview's row names its parent without a foreign key, for the same reason as RegistryId below.
            e.HasIndex(a => a.ParentAppId);
            // RegistryId names a credential without a foreign key: adding one would make EF Core rebuild Apps, which five
            // tables reference (RegistryService clears it on the apps that name a credential it removes).
            e.HasMany(a => a.Ports).WithOne().HasForeignKey(p => p.AppId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.EnvVars).WithOne().HasForeignKey(v => v.AppId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Volumes).WithOne().HasForeignKey(v => v.AppId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Domains).WithOne().HasForeignKey(d => d.AppId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Networks).WithOne().HasForeignKey(n => n.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PortMapping>().Property(p => p.Access).HasConversion<string>();
        b.Entity<AppNetwork>(e =>
        {
            e.ToTable("AppNetworks");
            e.HasIndex(n => new { n.AppId, n.Network }).IsUnique();
        });
        b.Entity<KeptNetwork>(e =>
        {
            e.ToTable("KeptNetworks");
            e.HasKey(k => new { k.ContainerName, k.Network });
        });
        b.Entity<ContainerPortNote>(e =>
        {
            e.ToTable("ContainerPortNotes");
            e.HasKey(n => new { n.ContainerName, n.Port, n.Protocol });
        });
        b.Entity<ContainerChangeEntry>(e =>
        {
            e.ToTable("ContainerChanges");
            e.HasIndex(c => c.ContainerName);
            e.Property(c => c.Step).HasConversion<string>();
            e.Property(c => c.Outcome).HasConversion<string>();
            e.Property(c => c.Kind).HasConversion<string>().HasDefaultValue(Gitberth.Apps.ChangeKind.Ports).HasSentinel(Gitberth.Apps.ChangeKind.Ports);
        });
        b.Entity<RegistryCredential>(e =>
        {
            e.ToTable("Registries");
            e.HasIndex(r => r.Host).IsUnique();
        });
        b.Entity<ImageCheck>(e =>
        {
            e.ToTable("ImageChecks");
            e.HasKey(c => c.Reference);
        });
        b.Entity<ActivityEntry>(e =>
        {
            e.ToTable("ActivityEntries");
            e.HasIndex(a => new { a.ContainerName, a.At });
            e.Property(a => a.Kind).HasConversion<string>();
            e.Property(a => a.Tone).HasConversion<string>();
            // An entry outlives its app's row: a forgotten app's history still reads by its container's name.
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(a => a.AppId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<EnvVar>(e =>
        {
            // One value per name and scope: All, Production, Preview and each environment can each have one.
            e.HasIndex(v => new { v.AppId, v.Key, v.Scope, v.Environment }).IsUnique();
            e.Property(v => v.Scope).HasConversion<string>().HasDefaultValue(EnvScope.All).HasSentinel(EnvScope.All);
            e.Property(v => v.Environment).HasDefaultValue("");
        });
        b.Entity<PreviewInfo>(e =>
        {
            e.ToTable("Previews");
            e.HasKey(p => p.AppId);
            e.HasIndex(p => p.ParentAppId);
            e.Property(p => p.Kind).HasConversion<string>();
            e.Property(p => p.Databases).HasConversion<string>();
            // Goes with the preview's own row. The table that has the key changes, not Apps.
            e.HasOne<AppDefinition>().WithOne().HasForeignKey<PreviewInfo>(p => p.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CustomDomain>(e =>
        {
            e.ToTable("Domains");
            e.HasIndex(d => d.Hostname).IsUnique();
        });
        b.Entity<DomainRemoval>(e =>
        {
            e.ToTable("DomainRemovals");
            e.HasKey(r => r.Hostname);
        });
        b.Entity<SiteDefinition>(e =>
        {
            e.ToTable("Sites");
            e.HasIndex(s => s.Name).IsUnique();
            // An app has one name at most, and it goes with the app. The table that has the key changes, not Apps.
            e.HasOne<AppDefinition>().WithOne().HasForeignKey<SiteDefinition>(s => s.AppId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.Versions).WithOne().HasForeignKey(v => v.SiteId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SiteVersion>(e => e.ToTable("SiteVersions"));
        b.Entity<Deployment>(e =>
        {
            e.HasIndex(d => d.AppId);
            e.Property(d => d.Status).HasConversion<string>();
            e.Property(d => d.Trigger).HasConversion<string>();
            e.Property(d => d.RolloutAsk).HasConversion<string>();
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(d => d.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeployHook>(e =>
        {
            e.ToTable("DeployHooks");
            e.HasIndex(h => h.TokenHash).IsUnique();
            e.HasIndex(h => h.AppId);
            // Goes with its app. The table that has the key changes, not Apps.
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(h => h.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Setting>().HasKey(s => s.Key);
        b.Entity<ManagedDatabase>(e =>
        {
            e.ToTable("ManagedDatabases");
            e.HasIndex(d => d.AppId);
            e.HasIndex(d => new { d.Server, d.Name });
            e.Property(d => d.Kind).HasConversion<string>();
            // Goes with its app (Gitberth drops what it made first, when asked). The table that has the key changes, not Apps.
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(d => d.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<GuestPass>(e =>
        {
            e.ToTable("GuestPasses");
            e.HasIndex(g => g.Label).IsUnique();
        });
        b.Entity<ShareLink>(e =>
        {
            e.ToTable("ShareLinks");
            e.HasIndex(l => l.TokenHash).IsUnique();
            e.HasIndex(l => l.AppId);
            // Goes with its app. The table that has the key changes, not Apps.
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(l => l.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ApiToken>(e =>
        {
            e.ToTable("ApiTokens");
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.Property(t => t.Access).HasConversion<string>();
            // A token is its user's: it goes with them.
            e.HasIndex(t => t.UserId);
            e.HasOne<GitberthUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<GitberthUser>(e =>
        {
            e.ToTable("Users");
            e.HasIndex(u => u.NormalizedName).IsUnique();
            e.Property(u => u.Role).HasConversion<string>();
        });
        b.Entity<UserLink>(e =>
        {
            e.ToTable("UserLinks");
            e.HasIndex(l => l.TokenHash).IsUnique();
            e.Property(l => l.Kind).HasConversion<string>();
            e.Property(l => l.Role).HasConversion<string>();
            // A reset goes with its user.
            e.HasOne<GitberthUser>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        // A user's recovery codes, passkeys and linked accounts go with them.
        b.Entity<UserRecoveryCode>(e =>
        {
            e.ToTable("UserRecoveryCodes");
            e.HasIndex(c => c.UserId);
            e.HasOne<GitberthUser>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserPasskey>(e =>
        {
            e.ToTable("UserPasskeys");
            e.HasIndex(k => k.CredentialId).IsUnique();
            e.HasIndex(k => k.UserId);
            e.HasOne<GitberthUser>().WithMany().HasForeignKey(k => k.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserLogin>(e =>
        {
            e.ToTable("UserLogins");
            // One account at a provider is one user's.
            e.HasIndex(l => new { l.Provider, l.Subject }).IsUnique();
            e.HasIndex(l => l.UserId);
            e.HasOne<GitberthUser>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        // An app's scheduled commands (its Scheduled commands card) and their runs, and its config files: each goes with its app. The
        // tables that have the keys change, not Apps.
        b.Entity<ScheduledCommand>(e =>
        {
            e.ToTable("ScheduledCommands");
            e.HasIndex(c => c.AppId);
            e.Property(c => c.Place).HasConversion<string>();
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(c => c.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CommandRun>(e =>
        {
            e.ToTable("CommandRuns");
            e.HasIndex(r => new { r.CommandId, r.Id });
            e.Property(r => r.Trigger).HasConversion<string>();
            e.Property(r => r.Status).HasConversion<string>();
            e.HasOne<ScheduledCommand>().WithMany().HasForeignKey(r => r.CommandId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ConfigFile>(e =>
        {
            e.ToTable("ConfigFiles");
            e.HasIndex(f => new { f.AppId, f.Path }).IsUnique();
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(f => f.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        // [B6] Shared variables: one value per name and scope, as an app's own; a pick goes with its app and its variable. The
        // table that has the key changes, not Apps.
        b.Entity<SharedVariable>(e =>
        {
            e.ToTable("SharedVariables");
            e.HasIndex(v => new { v.Key, v.Scope, v.Environment }).IsUnique();
            e.Property(v => v.Scope).HasConversion<string>();
            e.Property(v => v.Environment).HasDefaultValue("");
            e.HasMany(v => v.Apps).WithOne().HasForeignKey(a => a.SharedVariableId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SharedVariableApp>(e =>
        {
            e.ToTable("SharedVariableApps");
            e.HasKey(a => new { a.SharedVariableId, a.AppId });
            e.HasIndex(a => a.AppId);
            e.HasOne<AppDefinition>().WithMany().HasForeignKey(a => a.AppId).OnDelete(DeleteBehavior.Cascade);
        });
        // The engines besides the home engine: a table of their own, which nothing else references yet.
        b.Entity<EngineDefinition>(e =>
        {
            e.ToTable("Engines");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>();
        });

        // SQLite hands DateTime back as Unspecified; everything is stored as UTC.
        var utc = new ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var utcNullable = new ValueConverter<DateTime?, DateTime?>(v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                if (property.ClrType == typeof(DateTime)) property.SetValueConverter(utc);
                else if (property.ClrType == typeof(DateTime?)) property.SetValueConverter(utcNullable);
            }
        }
    }

    /// <summary>
    /// A save the database refuses throws what EF Core throws, in plain words (<see cref="SaveProblem"/>) instead of "An
    /// error occurred while saving the entity changes": pages, the agents' tools and jobs show an exception's message. A
    /// refused change is a <see cref="DbUpdateException"/> (a concurrency refusal stays one), with its entries and SQLite's
    /// exception inside; the save's own transaction, begun and committed around the changes, fails as SQLite's exception
    /// itself (the database busy or read-only, say), which keeps its codes.
    /// </summary>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateException ex)
        {
            throw SaveProblem.Plain(ex);
        }
        catch (SqliteException ex)
        {
            throw SaveProblem.Plain(ex);
        }
    }

    /// <inheritdoc cref="SaveChanges(bool)"/>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            throw SaveProblem.Plain(ex);
        }
        catch (SqliteException ex)
        {
            throw SaveProblem.Plain(ex);
        }
    }
}

/// <summary>Lets `dotnet ef` create migrations without running Program.cs.</summary>
public sealed class DesignTimeDbFactory : IDesignTimeDbContextFactory<GitberthDb>
{
    public GitberthDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<GitberthDb>().UseSqlite("Data Source=design-time.db").Options);
}
