using Finloop.Application.DTOs;
using FluentValidation;
namespace Finloop.Application.Validators;

public class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.FullName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(150);
        RuleFor(x => x.Password)
            .NotEmpty().WithMessage("Password is required.")
            .MinimumLength(8).WithMessage("Password must be at least 8 characters.")
            .Matches("[A-Z]").WithMessage("Password must include at least one uppercase letter.")
            .Matches("[a-z]").WithMessage("Password must include at least one lowercase letter.")
            .Matches("[0-9]").WithMessage("Password must include at least one number.")
            .Matches("[^a-zA-Z0-9]").WithMessage("Password must include at least one special character.");
        RuleFor(x => x.DefaultCurrency).NotEmpty().Length(3);
    }
}

public class CreateExpenseValidator : AbstractValidator<CreateExpenseRequest>
{
    public CreateExpenseValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(160);
        RuleFor(x => x.Notes).MaximumLength(500).When(x => x.Notes != null);
        RuleFor(x => x.Category).NotEmpty().MaximumLength(60);
        RuleFor(x => x.AmountPaise).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x).Must(x => x.Splits == null || x.Splits.Count == 0 || x.Splits.Sum(s => s.OwedPaise) == x.AmountPaise)
            .WithMessage("Sum of split owed amounts must equal the total expense amount.");
    }
}