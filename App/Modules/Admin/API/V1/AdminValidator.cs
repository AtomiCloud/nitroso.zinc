using App.Utility;
using Domain.Payment;
using FluentValidation;

namespace App.Modules.Admin.API.V1;

public class TransferReqValidator : AbstractValidator<TransferReq>
{
  public TransferReqValidator()
  {
    this.RuleFor(x => x.Amount).NotNull().Must(x => x > 0);
    this.RuleFor(x => x.Desc).NotNull().TransactionDescriptionValid();
  }
}

public class ResyncPaymentsReqValidator : AbstractValidator<ResyncPaymentsReq>
{
  public ResyncPaymentsReqValidator()
  {
    this.RuleFor(x => x.Scope).NotEmpty().MaximumLength(128);
    // applying is never implicit: it must echo a dry run's token
    this.RuleFor(x => x.Confirm)
      .NotEmpty()
      .When(x => !x.DryRun)
      .WithMessage("Confirm is required when dryRun is false");
    this.RuleFor(x => x.Confirm).MaximumLength(1024);
    this.RuleFor(x => x.PageSize).InclusiveBetween(1, 200);
    this.RuleFor(x => x.Cursor)
      .MaximumLength(64)
      .Must(c => string.IsNullOrEmpty(c) || ResyncCursor.TryDecode(c, out _))
      .WithMessage("Cursor is not a valid page cursor");
  }
}

public class BackfillPaymentMethodsReqValidator : AbstractValidator<BackfillPaymentMethodsReq>
{
  public BackfillPaymentMethodsReqValidator()
  {
    this.RuleFor(x => x.Scope).NotEmpty().MaximumLength(128);
    // applying is never implicit: it must echo a dry run's token
    this.RuleFor(x => x.Confirm)
      .NotEmpty()
      .When(x => !x.DryRun)
      .WithMessage("Confirm is required when dryRun is false");
    this.RuleFor(x => x.Confirm).MaximumLength(1024);
    this.RuleFor(x => x.PageSize).InclusiveBetween(1, 200);
    this.RuleFor(x => x.Cursor)
      .MaximumLength(64)
      .Must(c => string.IsNullOrEmpty(c) || ResyncCursor.TryDecode(c, out _))
      .WithMessage("Cursor is not a valid page cursor");
  }
}
