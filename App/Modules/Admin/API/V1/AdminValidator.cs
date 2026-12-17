using App.Utility;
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
    this.RuleFor(x => x.Confirm).MaximumLength(128);
  }
}
