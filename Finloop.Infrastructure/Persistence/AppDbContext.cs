using System.Linq.Expressions;
using Finloop.Domain.Common;
using Finloop.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
namespace Finloop.Infrastructure.Persistence;

public class AppDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();
    public DbSet<LoginAttemptLog> LoginAttemptLogs => Set<LoginAttemptLog>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<GroupWhiteboardHistory> GroupWhiteboardHistories => Set<GroupWhiteboardHistory>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ExpenseReceipt> ExpenseReceipts => Set<ExpenseReceipt>();
    public DbSet<ExpenseSplit> ExpenseSplits => Set<ExpenseSplit>();
    public DbSet<ExpenseComment> ExpenseComments => Set<ExpenseComment>();
    public DbSet<RecurringPayment> RecurringPayments => Set<RecurringPayment>();
    public DbSet<Settlement> Settlements => Set<Settlement>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<UserEmailSettings> UserEmailSettings => Set<UserEmailSettings>();
    public DbSet<SettlementApprovalPreference> SettlementApprovalPreferences => Set<SettlementApprovalPreference>();
    public DbSet<AdminBroadcast> AdminBroadcasts => Set<AdminBroadcast>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<ApplicationUser>().ToTable("Users");
        builder.Entity<ApplicationRole>().ToTable("Roles");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("UserRoles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("RoleClaims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");
        builder.Entity<ExpenseReceipt>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).ValueGeneratedNever();
            entity.HasIndex(r => r.ExpenseId);
            entity.HasQueryFilter(r => !r.Expense.IsDeleted);
            entity.HasOne(r => r.Expense)
                  .WithMany(e => e.Receipts)
                  .HasForeignKey(r => r.ExpenseId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<GroupWhiteboardHistory>(entity =>
        {
            entity.HasKey(h => h.Id);
            entity.HasIndex(h => new { h.GroupId, h.ChangedAt });
            entity.HasQueryFilter(h => !h.Group.IsDeleted);
            entity.HasOne(h => h.Group)
                  .WithMany(g => g.WhiteboardHistories)
                  .HasForeignKey(h => h.GroupId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<UserEmailSettings>(entity =>
        {
            entity.HasKey(s => s.UserId);
            entity.HasQueryFilter(s => !s.User.IsDeleted);
            entity.HasOne(s => s.User)
                  .WithOne()
                  .HasForeignKey<UserEmailSettings>(s => s.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ApplicationUser>().HasQueryFilter(u => !u.IsDeleted);
        builder.Entity<ApplicationUser>()
            .HasIndex(u => u.ReferralCode)
            .IsUnique()
            .HasFilter("\"ReferralCode\" IS NOT NULL");
        builder.Entity<RefreshToken>().HasQueryFilter(rt => !rt.User.IsDeleted);
        builder.Entity<GroupMember>().HasQueryFilter(gm => !gm.Group.IsDeleted);
        builder.Entity<ExpenseSplit>().HasQueryFilter(es => !es.Expense.IsDeleted);
        builder.Entity<Permission>().HasIndex(p => p.Code).IsUnique();
        builder.Entity<RolePermission>().HasKey(rp => new { rp.RoleId, rp.PermissionId });
        builder.Entity<RefreshToken>().HasIndex(r => r.TokenHash).IsUnique();
        builder.Entity<RefreshToken>().HasIndex(r => new { r.UserId, r.FamilyId });
        builder.Entity<Group>().HasIndex(g => g.ShareToken).IsUnique().HasFilter("\"ShareToken\" IS NOT NULL");
        builder.Entity<GroupMember>().HasKey(gm => new { gm.GroupId, gm.UserId });
        builder.Entity<Expense>().HasIndex(e => new { e.CreatedBy, e.ExpenseDate });
        builder.Entity<RecurringPayment>().HasIndex(r => new { r.UserId, r.NextDueDate });
        builder.Entity<ActivityLog>().HasIndex(a => new { a.UserId, a.CreatedAt });
        builder.Entity<IdempotencyRecord>().HasIndex(i => new { i.UserId, i.IdempotencyKey }).IsUnique();
        builder.Entity<SettlementApprovalPreference>()
            .HasIndex(p => new { p.GroupId, p.ReceiverUserId, p.PayerUserId })
            .IsUnique()
            .AreNullsDistinct(false);

        builder.Entity<Expense>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.PaidByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<ExpenseSplit>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<RecurringPayment>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Settlement>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.FromUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Settlement>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.ToUserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<ActivityLog>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<OtpCode>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(o => o.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<IdempotencyRecord>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<GroupWhiteboardHistory>()
            .HasOne<ApplicationUser>().WithMany().HasForeignKey(h => h.ChangedByUserId).OnDelete(DeleteBehavior.Restrict);

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            if (typeof(BaseAuditableEntity).IsAssignableFrom(entityType.ClrType))
            {
                var param = Expression.Parameter(entityType.ClrType, "e");
                var prop = Expression.Property(param, nameof(BaseAuditableEntity.IsDeleted));
                var filter = Expression.Lambda(Expression.Equal(prop, Expression.Constant(false)), param);
                builder.Entity(entityType.ClrType).HasQueryFilter(filter);
            }
        }
    }
}