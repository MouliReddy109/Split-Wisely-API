using Finloop.Domain.Common;
using Microsoft.AspNetCore.Identity;

namespace Finloop.Domain.Entities;

public class ApplicationUser : IdentityUser<Guid>
{
    public string FullName { get; set; } = string.Empty;
    public string DefaultCurrency { get; set; } = "INR";
    public string? AvatarUrl { get; set; }
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; } = false;
    public int TokenVersion { get; set; } = 1;
    public bool IsRegistered { get; set; } = true;
    public string? InviteToken { get; set; }
    public DateTime? InviteTokenExpiresAt { get; set; }
    public string? ExpoPushToken { get; set; }
    public Guid? ReferredByUserId { get; set; }
    public string? ReferralCode { get; set; }

    // Audit & Soft Delete
 



   public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public Guid? DeletedBy { get; set; }
    public DateTime? DeletedAt { get; set; }





    public bool IsDeleted { get; set; } = false;

    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
}

public class ApplicationRole : IdentityRole<Guid>
{







    public string Description { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<RolePermission> RolePermissions { get; set; } = new List<RolePermission>();
}





public class Permission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Code { get; set; } = string.Empty; // e.g., "users.read", "expenses.create"
 



   public string Module { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public ICollection<RolePermission> RolePermissions { get; set; } = new List<

RolePermission>();
}

public class RolePermission
{




    public Guid RoleId { get; set; }
    public ApplicationRole Role { get; set; } = null!;


    public Guid PermissionId { get; set; }
    public Permission Permission { get; set; } = null!;
}




public class RefreshToken
{
 



   public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;



    public string TokenHash { get; set; } = string.Empty;
    public string FamilyId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceInfo { get; set; } = "Unknown";



    public string IpAddress { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
 

   public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
 

   public string? RevokedReason { get; set; }
    public string? ReplacedByTokenHash { get; set; }
    public bool IsActive => RevokedAt == null && DateTime.UtcNow < ExpiresAt;
}



public class OtpCode : BaseAuditableEntity
{


    public Guid UserId { get; set; }
    public string Purpose { get; set; } = string.Empty; // EmailVerification, PasswordReset, LoginOtp, EmailChange
    public string CodeHash { get; set; } = string.Empty;
 

   public string? TargetValue { get; set; } // e.g. new email address
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; } = 0

;
    public bool IsUsed { get; set; } = false;
}



public class LoginAttemptLog



{
    public Guid Id { get; set; } = Guid.NewGuid();
 

   public string Email { get; set; } = string.Empty;
    public Guid? UserId { get; set; }
 

   public bool Succeeded { get; set; }
    public string? FailureReason { get; set; }
 

   public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; }
 = string.Empty;
    public DateTime AttemptedAt { get; set; } = DateTime.UtcNow;
}


