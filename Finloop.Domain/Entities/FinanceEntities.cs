using System.ComponentModel.DataAnnotations.Schema;
using Finloop.Domain.Common;
namespace Finloop.Domain.Entities;

public class Group : BaseAuditableEntity
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "trip";
    public DateTime? SettleUpDate { get; set; }
    public bool SimplifyDebts { get; set; } = false;
    public bool IsLocked { get; set; } = false;
    public string? Whiteboard { get; set; }
    public string? ShareToken { get; set; }
    public long? BudgetPaise { get; set; }
    public string? BudgetCurrency { get; set; }
    public bool BudgetAlert80Sent { get; set; } = false;
    public bool BudgetAlert100Sent { get; set; } = false;
    public ICollection<GroupMember> Members { get; set; } = new List<GroupMember>();
    public ICollection<Expense> Expenses { get; set; } = new List<Expense>();
    public ICollection<GroupWhiteboardHistory> WhiteboardHistories { get; set; } = new List<GroupWhiteboardHistory>();
}

public class GroupMember
{
    public Guid GroupId { get; set; }
    public Group Group { get; set; } = null!;
    public Guid UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;
    public string Role { get; set; } = "member";
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
}

public class Expense : BaseAuditableEntity
{
    public Guid? GroupId { get; set; }
    public Group? Group { get; set; }
    public Guid PaidByUserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "Other";
    public long AmountPaise { get; set; }
    public string Currency { get; set; } = "INR";
    public DateTime ExpenseDate { get; set; } = DateTime.UtcNow;
    public string? Notes { get; set; }
    [NotMapped]
    public List<string>? ReceiptUris { get; set; }
    public List<ExpenseReceipt> Receipts { get; set; } = new();
    [NotMapped]
    public int ReceiptCount { get; set; }
    public ICollection<ExpenseSplit> Splits { get; set; } = new List<ExpenseSplit>();
}

public class ExpenseSplit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExpenseId { get; set; }
    public Expense Expense { get; set; } = null!;
    public Guid UserId { get; set; }
    public long OwedPaise { get; set; }
    public long PaidPaise { get; set; }
}

public class ExpenseComment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExpenseId { get; set; }
    public Expense Expense { get; set; } = null!;
    public Guid UserId { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public bool IsDeleted { get; set; } = false;
}

public class RecurringPayment : BaseAuditableEntity
{
    public Guid UserId { get; set; }
    public Guid? GroupId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "Bills & Utilities";
    public long AmountPaise { get; set; }
    public string Currency { get; set; } = "INR";
    public bool IsVariableAmount { get; set; } = false;
    public string Frequency { get; set; } = "monthly";
    public DateTime NextDueDate { get; set; }
    public int? TotalInstallments { get; set; }
    public int PaidInstallments { get; set; } = 0;
    public bool IsActive { get; set; } = true;
}

public class Settlement : BaseAuditableEntity
{
    public Guid? GroupId { get; set; }
    public Guid FromUserId { get; set; }
    public Guid ToUserId { get; set; }
    public long AmountPaise { get; set; }
    public string Currency { get; set; } = "INR";
    public string Method { get; set; } = "UPI";
    public string Status { get; set; } = "pending";
    public Guid CreatedByUserId { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime SettledAt { get; set; } = DateTime.UtcNow;
}

public class ActivityLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid? GroupId { get; set; }
    public Guid? ExpenseId { get; set; }
    public Guid? SettlementId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public long? AmountPaise { get; set; }
    public string Currency { get; set; } = "INR";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class IdempotencyRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string IdempotencyKey { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public string RequestPath { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public string ResponseBody { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
}
public class ExpenseReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExpenseId { get; set; }
    public Expense Expense { get; set; } = null!;
    public string Uri { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class GroupWhiteboardHistory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GroupId { get; set; }
    public Group Group { get; set; } = null!;
    public string? PreviousContent { get; set; }
    public string? NewContent { get; set; }
    public Guid ChangedByUserId { get; set; }
    public string ChangedByName { get; set; } = string.Empty;
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "api";
}

public class UserEmailSettings
{
    public Guid UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;
    public bool AddedToGroup { get; set; } = false;
    public bool AddedAsFriend { get; set; } = true;
    public bool ExpenseAdded { get; set; } = false;
    public bool ExpenseEditedOrDeleted { get; set; } = false;
    public bool ExpenseCommented { get; set; } = false;
    public bool ExpenseDue { get; set; } = true;
    public bool SomeonePaysMe { get; set; } = true;
    public bool MonthlySummary { get; set; } = true;
    public bool MajorProductUpdates { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class SettlementApprovalPreference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GroupId { get; set; }
    public Guid ReceiverUserId { get; set; }
    public Guid? PayerUserId { get; set; }
    public bool AutoApprove { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AdminBroadcast
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SentByUserId { get; set; }
    public string SentByEmail { get; set; } = string.Empty;
    public string NotificationType { get; set; } = "system_announcement";
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool SendPush { get; set; }
    public bool SendEmail { get; set; }
    public int MatchedUsers { get; set; }
    public int PushRecipients { get; set; }
    public int PushFailed { get; set; }
    public int EmailRecipients { get; set; }
    public string Status { get; set; } = "sent";
    public DateTime? ScheduledForUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}