namespace Finloop.Application.DTOs;

public record RegisterRequest(string FullName, string Email, string Password, string DefaultCurrency = "INR", string? Phone = null, string? InviteToken = null, Guid? ReferredByUserId = null, string? ReferralCode = null);
public record LoginRequest(string Email, string Password, string? DeviceInfo = null);
public record RefreshTokenRequest(string RefreshToken, string? DeviceInfo = null);
public record LogoutRequest(string RefreshToken);
public record VerifyEmailRequest(string Email, string Code);
public record ResendVerificationRequest(string Email);
public record ForgotPasswordRequest(string Email);
public record ResetPasswordRequest(string Email, string Code, string NewPassword);
public record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public record VerifyOtpRequest(string Email, string Purpose, string Code);

public record AuthTokensDto(string AccessToken, DateTime AccessTokenExpiresAt, string RefreshToken, DateTime RefreshTokenExpiresAt, UserProfileDto User);
public record UserProfileDto(Guid Id, string FullName, string Email, bool EmailConfirmed, string DefaultCurrency, string? AvatarUrl, bool IsActive, IList<string> Roles, IList<string> Permissions, DateTime CreatedAt, string? PhoneNumber = null, string? ReferralCode = null, string UserType = "User");
public record UpdateProfileRequest(string FullName, string DefaultCurrency, string? AvatarUrl, string? PhoneNumber = null);
public record RequestEmailChangeDto(string NewEmail, string CurrentPassword);
public record ConfirmEmailChangeDto(string Code);
public record CreateRoleRequest(string Name, string Description);
public record CreatePermissionRequest(string Code, string Module, string Description);
public record AssignRoleRequest(Guid UserId, string RoleName);
public record AssignPermissionsRequest(Guid RoleId, List<string> PermissionCodes);
public record SessionDto(Guid Id, string DeviceInfo, string IpAddress, DateTime CreatedAt, DateTime ExpiresAt, bool IsActive, bool IsCurrent = false);

public record ExpenseSplitDto(Guid UserId, long OwedPaise, long PaidPaise);
public class CreateExpenseRequest
{
    public Guid? GroupId { get; set; }
    public Guid PaidByUserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "Other";
    public long AmountPaise { get; set; }
    public string Currency { get; set; } = "INR";
    public DateTime ExpenseDate { get; set; }
    public string? Notes { get; set; }
    public List<ExpenseSplitDto>? Splits { get; set; }
    public List<string>? ReceiptUris { get; set; }
}
public record CreateRecurringRequest(Guid? GroupId, string Title, string Category, long AmountPaise, string Currency, bool IsVariableAmount, string Frequency, DateTime NextDueDate, int? TotalInstallments);
public record MarkPaidRequest(long? OverrideAmountPaise, DateTime? PaidDate);
public record CreateGroupRequest(string Name, string Type, List<Guid> MemberIds, DateTime? SettleUpDate, bool SimplifyDebts = false, bool IsLocked = false, string? Whiteboard = null, string? WhiteboardSource = null, long? BudgetPaise = null, string? BudgetCurrency = null);
public record UpdateGroupRequest(string? Name, string? Type, List<Guid>? MemberIds, DateTime? SettleUpDate, bool? SimplifyDebts, bool? IsLocked, string? Whiteboard = null, string? WhiteboardSource = null, long? BudgetPaise = null, string? BudgetCurrency = null, bool? ClearBudget = null);
public record MatchContactsRequest(List<string>? Phones, List<string>? Emails);
public record MatchedContactDto(Guid UserId, string FullName, string? Phone, string? Email, string? AvatarUrl);
public record InviteUserRequest(string FullName, string? Phone, string? Email);
public record InviteUserResponse(Guid UserId, string FullName, string? Phone, string? Email, string InviteToken, string InviteUrl, bool IsRegistered);
public record EmailSettingsDto(
    bool AddedToGroup,
    bool ExpenseAdded,
    bool ExpenseEditedOrDeleted,
    bool ExpenseDue,
    bool SomeonePaysMe,
    bool MonthlySummary,
    bool MajorProductUpdates
);


