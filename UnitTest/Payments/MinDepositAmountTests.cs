using System.Security.Claims;
using App.Modules.Payments.API.V1;
using App.StartUp.Options;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Xunit;

namespace UnitTest.Payments;

// Payment:MinDepositAmount: the smallest top-up. Production keeps the historical S$5.00
// (the option default, the base settings.yaml and no landscape file overrides it); staging
// lowers it to S$1.00 through radon values so live tests cost cents. The validator and the
// GET Payment/limits answer the Top up sheet reads come from the same value.
public class MinDepositAmountTests
{
  private static CreatePaymentReqValidator Validator(decimal? min) =>
    min is { } m
      ? new CreatePaymentReqValidator(Options.Create(new PaymentOption { MinDepositAmount = m }))
      : new CreatePaymentReqValidator();

  [Theory]
  [InlineData(null, 4.99, false)]
  [InlineData(null, 5.00, true)]
  [InlineData(5.00, 4.99, false)]
  [InlineData(5.00, 5.00, true)]
  [InlineData(1.00, 0.99, false)]
  [InlineData(1.00, 1.00, true)]
  [InlineData(1.00, 2.50, true)]
  public void A_top_up_is_accepted_from_the_configured_minimum(double? min, double amount, bool ok)
  {
    var r = Validator(min is { } m ? (decimal)m : null).Validate(new CreatePaymentReq((decimal)amount, "SGD"));
    r.IsValid.Should().Be(ok);
  }

  [Fact]
  public void The_option_default_is_the_historical_5_so_production_is_unchanged()
  {
    new PaymentOption().MinDepositAmount.Should().Be(5.00m);
    new CreatePaymentReqValidator().MinDeposit.Should().Be(5.00m);
  }

  [Theory]
  [InlineData(1.00, "Top up must be at least S$1.00")]
  [InlineData(5.00, "Top up must be at least S$5.00")]
  public void The_rejection_names_the_real_minimum(double min, string message)
  {
    var r = Validator((decimal)min).Validate(new CreatePaymentReq(0.50m, "SGD"));
    r.Errors.Select(e => e.ErrorMessage).Should().Contain(message);
  }

  [Fact]
  public void Precision_and_currency_rules_still_apply_with_a_lower_minimum()
  {
    var v = Validator(1.00m);
    v.Validate(new CreatePaymentReq(1.005m, "SGD")).IsValid.Should().BeFalse("money has two decimals");
    v.Validate(new CreatePaymentReq(1.00m, "USD")).IsValid.Should().BeFalse("SGD only");
  }

  [Theory]
  [InlineData(1.00)]
  [InlineData(5.00)]
  public void GET_limits_answers_the_same_minimum_the_validator_enforces(double min)
  {
    var controller = new PaymentController(null!, null!, new SearchPaymentQueryValidator(), Validator((decimal)min), null!, null!)
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "user-A")], "test")) },
      },
    };
    var res = controller.Limits().Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PaymentLimitsRes>().Subject;
    res.Should().Be(new PaymentLimitsRes((decimal)min, "SGD"));
  }

  // production reads the base settings.yaml plus settings.raichu.yaml (and radon's raichu
  // values, which do not set it): the base pins 5.00 and no landscape file in this repo overrides it
  [Fact]
  public void The_base_settings_pin_5_and_no_landscape_file_overrides_it()
  {
    var dir = AppContext.BaseDirectory;
    while (dir != null && !File.Exists(Path.Combine(dir, "App", "Config", "settings.yaml")))
      dir = Path.GetDirectoryName(dir);
    var config = Path.Combine(dir!, "App", "Config");
    File.ReadAllText(Path.Combine(config, "settings.yaml")).Should().Contain("  MinDepositAmount: 5.00");
    foreach (var landscape in new[] { "lapras", "pichu", "pikachu", "raichu", "tauros" })
      File.ReadAllText(Path.Combine(config, $"settings.{landscape}.yaml")).Should().NotContain("MinDepositAmount", landscape);
  }
}
