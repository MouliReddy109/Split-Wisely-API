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
        var superAdminEmail = (Environment.GetEnvironmentVariable("SUPER_ADMIN_EMAIL") ?? "mouli.ec109@gmail.com").Trim();
        if (!string.IsNullOrWhiteSpace(superAdminEmail))
        {
            var existingSuperAdmin = await userManager.FindByEmailAsync(superAdminEmail);
            if (existingSuperAdmin != null)
            {
                if (!await userManager.IsInRoleAsync(existingSuperAdmin, "SuperAdmin"))
                    await userManager.AddToRoleAsync(existingSuperAdmin, "SuperAdmin");
                if (!await userManager.IsInRoleAsync(existingSuperAdmin, "Admin"))
                    await userManager.AddToRoleAsync(existingSuperAdmin, "Admin");
            }
        }
    }
}
