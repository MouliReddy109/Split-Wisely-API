using Finloop.Domain.Constants;
using Finloop.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
namespace Finloop.Infrastructure.Persistence;

public static class DatabaseSeeder
{
    public static async Task SeedAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        //await db.Database.EnsureCreatedAsync();
        await db.Database.MigrateAsync();

        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "Groups" ADD COLUMN IF NOT EXISTS "BudgetPaise" bigint NULL;
                ALTER TABLE "Groups" ADD COLUMN IF NOT EXISTS "BudgetCurrency" text NULL;
                ALTER TABLE "Groups" ADD COLUMN IF NOT EXISTS "BudgetAlert80Sent" boolean NOT NULL DEFAULT false;
                ALTER TABLE "Groups" ADD COLUMN IF NOT EXISTS "BudgetAlert100Sent" boolean NOT NULL DEFAULT false;
                CREATE TABLE IF NOT EXISTS "ExpenseComments" (
                    "Id" uuid NOT NULL PRIMARY KEY,
                    "ExpenseId" uuid NOT NULL REFERENCES "Expenses"("Id") ON DELETE CASCADE,
                    "UserId" uuid NOT NULL,
                    "AuthorName" text NOT NULL DEFAULT '',
                    "Body" text NOT NULL DEFAULT '',
                    "CreatedAt" timestamp with time zone NOT NULL DEFAULT NOW(),
                    "IsDeleted" boolean NOT NULL DEFAULT false
                );
                CREATE INDEX IF NOT EXISTS "IX_ExpenseComments_ExpenseId" ON "ExpenseComments" ("ExpenseId");
                """);
        }


        foreach (var (code, module, desc) in AppPermissions.All)
        {
            if (!await db.Permissions.AnyAsync(p => p.Code == code))
                db.Permissions.Add(new Permission { Code = code, Module = module, Description = desc });
        }
        await db.SaveChangesAsync();

        if (!await roleManager.RoleExistsAsync("SuperAdmin")) await roleManager.CreateAsync(new ApplicationRole { Name = "SuperAdmin", Description = "Super Administrator" });
        if (!await roleManager.RoleExistsAsync("Admin")) await roleManager.CreateAsync(new ApplicationRole { Name = "Admin", Description = "System Administrator" });
        if (!await roleManager.RoleExistsAsync("User")) await roleManager.CreateAsync(new ApplicationRole { Name = "User", Description = "Standard App User" });

        var superAdminRole = await roleManager.FindByNameAsync("SuperAdmin");
        var adminRole = await roleManager.FindByNameAsync("Admin");
        var userRole = await roleManager.FindByNameAsync("User");
        var allPermissions = await db.Permissions.ToListAsync();

        if (superAdminRole != null)
        {
            foreach (var perm in allPermissions)
                if (!await db.RolePermissions.AnyAsync(rp => rp.RoleId == superAdminRole.Id && rp.PermissionId == perm.Id))
                    db.RolePermissions.Add(new RolePermission { RoleId = superAdminRole.Id, PermissionId = perm.Id });
        }

        if (adminRole != null)
        {
            foreach (var perm in allPermissions)
                if (!await db.RolePermissions.AnyAsync(rp => rp.RoleId == adminRole.Id && rp.PermissionId == perm.Id))
                    db.RolePermissions.Add(new RolePermission { RoleId = adminRole.Id, PermissionId = perm.Id });
        }

        var userPermCodes = new[] { AppPermissions.ExpensesRead, AppPermissions.ExpensesWrite, AppPermissions.RecurringManage, AppPermissions.GroupsManage, AppPermissions.AuditRead };
        if (userRole != null)
        {
            foreach (var perm in allPermissions.Where(p => userPermCodes.Contains(p.Code)))
                if (!await db.RolePermissions.AnyAsync(rp => rp.RoleId == userRole.Id && rp.PermissionId == perm.Id))
                    db.RolePermissions.Add(new RolePermission { RoleId = userRole.Id, PermissionId = perm.Id });
        }
        await db.SaveChangesAsync();

                var allRegisteredUsers = await db.Users.Where(u => u.IsRegistered && !u.IsDeleted).ToListAsync();
        foreach (var existingUser in allRegisteredUsers)
        {
            var existingRoles = await userManager.GetRolesAsync(existingUser);
            if (existingRoles.Count == 0)
            {
                await userManager.AddToRoleAsync(existingUser, "User");
            }
        }
        var superAdminEmail = (Environment.GetEnvironmentVariable("SUPER_ADMIN_EMAIL") ?? "mouli.ec109@gmail.com").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(superAdminEmail))
        {
            var superAdminUser = await userManager.FindByEmailAsync(superAdminEmail);
            if (superAdminUser == null)
            {
                superAdminUser = new ApplicationUser
                {
                    UserName = superAdminEmail,
                    Email = superAdminEmail,
                    FullName = "Mouli Reddy",
                    EmailConfirmed = true,
                    IsActive = true,
                    IsRegistered = true,
                };
                var superAdminPassword = Environment.GetEnvironmentVariable("SUPER_ADMIN_PASSWORD");
                var createRes = !string.IsNullOrWhiteSpace(superAdminPassword)
                    ? await userManager.CreateAsync(superAdminUser, superAdminPassword)
                    : await userManager.CreateAsync(superAdminUser);
                if (!createRes.Succeeded)
                {
                    superAdminUser = null;
                }
            }
            if (superAdminUser != null)
            {
                if (!await userManager.IsInRoleAsync(superAdminUser, "User"))
                    await userManager.AddToRoleAsync(superAdminUser, "User");
                if (!await userManager.IsInRoleAsync(superAdminUser, "SuperAdmin"))
                    await userManager.AddToRoleAsync(superAdminUser, "SuperAdmin");
                if (!await userManager.IsInRoleAsync(superAdminUser, "Admin"))
                    await userManager.AddToRoleAsync(superAdminUser, "Admin");
            }
        }
    }
}
