using Finloop.Application.DTOs;
using Finloop.Domain.Entities;
namespace Finloop.Application.Mapping;

public static class EntityMapper
{
    public static UserProfileDto ToUserProfile(this ApplicationUser user, IList<string> roles, IList<string> permissions) =>
        new(user.Id, user.FullName, user.Email ?? string.Empty, user.EmailConfirmed, user.DefaultCurrency, user.AvatarUrl, user.IsActive, roles, permissions, user.CreatedAt, user.PhoneNumber, user.ReferralCode);
}