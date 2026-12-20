using System.Globalization;
using App.StartUp.Options;
using App.Utility;
using FluentValidation;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments.API.V1;

public class SearchPaymentQueryValidator : AbstractValidator<SearchPaymentQuery>
{
  public SearchPaymentQueryValidator()
  {
    this.RuleFor(x => x.Min).GreaterThanOrEqualTo(0);

    this.RuleFor(x => x.Max).GreaterThan(0);

    this.RuleFor(x => x.CreatedBefore).NullableDateValid();
    this.RuleFor(x => x.CreatedAfter).NullableDateValid();
    this.RuleFor(x => x.LastUpdatedBefore).NullableDateValid();
    this.RuleFor(x => x.LastUpdatedAfter).NullableDateValid();
  }
}

public class CapturedPaymentsQueryReqValidator : AbstractValidator<CapturedPaymentsQueryReq>
{
  public CapturedPaymentsQueryReqValidator()
  {
    this.RuleFor(x => x.After).NullableDateValid();
    this.RuleFor(x => x.Before).NullableDateValid();
    this.RuleFor(x => x.Limit).Limit();
  }
}

public class GatewayFeeSyncQueryReqValidator : AbstractValidator<GatewayFeeSyncQueryReq>
{
  public GatewayFeeSyncQueryReqValidator()
  {
    this.RuleFor(x => x.After).NullableDateValid();
    this.RuleFor(x => x.Before).NullableDateValid();
  }
}

public class CreatePaymentReqValidator : AbstractValidator<CreatePaymentReq>
{
  // without options (tests, old call sites): the historical S$5.00 minimum
  public CreatePaymentReqValidator() : this(new PaymentOption()) { }

  // DI picks this one: Payment:MinDepositAmount (default 5.00; staging lowers it)
  public CreatePaymentReqValidator(IOptions<PaymentOption> options) : this(options.Value) { }

  private CreatePaymentReqValidator(PaymentOption options)
  {
    var minDeposit = options.MinDepositAmount;
    this.MinDeposit = minDeposit;
    this.MinDepositCard = options.CardMinimum();
    this.MinDepositPayNow = options.PayNowMinimum();
    this.RuleFor(x => x.Currency).NotNull().ValidEnum(["SGD"]);

    this.RuleFor(x => x.Amount).NotNull()
      .GreaterThanOrEqualTo(minDeposit)
      .WithMessage($"Top up must be at least S${minDeposit.ToString("0.00", CultureInfo.InvariantCulture)}")
      .PrecisionScale(5, 2, true);
  }

  public decimal MinDeposit { get; }
  public decimal MinDepositCard { get; }
  public decimal MinDepositPayNow { get; }
}
