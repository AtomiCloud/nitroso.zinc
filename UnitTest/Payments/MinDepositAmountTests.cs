using App.Modules.Payments.API.V1;
using App.StartUp.Options;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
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
  public async Task GET_limits_answers_the_same_minimum_the_validator_enforces(double min)
  {
    var controller = new PaymentController(null!, null!, new SearchPaymentQueryValidator(), Validator((decimal)min), null!, null!);
    var res = (await controller.Limits(new WindDownKillSwitchTests.Snap<PaymentOption>(new PaymentOption()), new UnitTest.ServiceSwitches.FakeSwitchStore())).Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PaymentLimitsRes>().Subject;
    res.Should().Be(new PaymentLimitsRes((decimal)min, "SGD", (decimal)min, (decimal)min, true));
  }

  [Fact]
  public async Task Staging_advertises_card_and_wallets_from_5_and_PayNow_from_1()
  {
    var options = new PaymentOption { MinDepositAmount = 1m, MinDepositAmountCard = 5m, MinDepositAmountPayNow = 1m };
    var validator = new CreatePaymentReqValidator(Options.Create(options));
    var controller = new PaymentController(null!, null!, new SearchPaymentQueryValidator(), validator, null!, null!);
    var res = ((OkObjectResult)(await controller.Limits(new WindDownKillSwitchTests.Snap<PaymentOption>(new PaymentOption()), new UnitTest.ServiceSwitches.FakeSwitchStore())).Result!).Value;
    res.Should().Be(new PaymentLimitsRes(1m, "SGD", 5m, 1m, true));
    // Accepted limitation: the hosted method is chosen later in the browser.
    validator.Validate(new CreatePaymentReq(1m, "SGD")).IsValid.Should().BeTrue();
    validator.Validate(new CreatePaymentReq(0.99m, "SGD")).IsValid.Should().BeFalse();
  }

  [Theory]
  [InlineData(null, null, 5, 5)]
  [InlineData(10.00, null, 10.00, 5.00)]
  [InlineData(null, 6.00, 5.00, 6.00)]
  public void Each_missing_method_minimum_inherits_the_legacy_setting(double? card, double? payNow, double expectedCard, double expectedPayNow)
  {
    var options = new PaymentOption { MinDepositAmountCard = card is {} c ? (decimal)c : null, MinDepositAmountPayNow = payNow is {} p ? (decimal)p : null };
    options.CardMinimum().Should().Be((decimal)expectedCard);
    options.PayNowMinimum().Should().Be((decimal)expectedPayNow);
  }

  [Theory]
  [InlineData(null, null, true)]
  [InlineData(5.00, 1.00, true)]
  [InlineData(0.99, 1.00, false)]
  [InlineData(5.00, 0.99, false)]
  [InlineData(5.001, 1.00, false)]
  [InlineData(5.00, 1.001, false)]
  [InlineData(1000.00, 1.00, false)]
  [InlineData(5.00, 1000.00, false)]
  public void Method_minimums_are_whole_cents_and_cannot_undercut_the_hard_minimum(double? card, double? payNow, bool valid)
  {
    new PaymentOption { MinDepositAmount = 1m, MinDepositAmountCard = card is {} c ? (decimal)c : null, MinDepositAmountPayNow = payNow is {} p ? (decimal)p : null }
      .HasValidMethodMinimums().Should().Be(valid);
  }

  [Fact]
  public async Task Shipped_config_schema_describes_both_nullable_method_minimums()
  {
    var dir = AppContext.BaseDirectory;
    while (dir != null && !File.Exists(Path.Combine(dir, "App", "Config", "schema.json")))
      dir = Path.GetDirectoryName(dir);
    var shipped = await NJsonSchema.JsonSchema.FromFileAsync(Path.Combine(dir!, "App", "Config", "schema.json"));
    var generated = NJsonSchema.JsonSchema.FromType<PaymentOption>();
    foreach (var name in new[] { "MinDepositAmountCard", "MinDepositAmountPayNow" })
    {
      var actual = shipped.Definitions["Payment"].Properties[name];
      var expected = generated.Properties[name];
      actual.Type.Should().Be(expected.Type);
      actual.Minimum.Should().Be(expected.Minimum);
      actual.Maximum.Should().Be(expected.Maximum);
    }
  }

  // the production wiring: FluentValidation's assembly scan + MS DI must pick the IOptions
  // constructor, or staging would silently keep S$5 (or fail to start) with green unit tests
  [Theory]
  [InlineData(1.00)]
  [InlineData(5.00)]
  public void DI_builds_the_validator_from_Payment_MinDepositAmount(double min)
  {
    var services = new ServiceCollection();
    services.AddOptions<PaymentOption>().Configure(o => o.MinDepositAmount = (decimal)min);
    services.AddValidatorsFromAssemblyContaining<CreatePaymentReqValidator>();
    using var sp = services.BuildServiceProvider();
    using var scope = sp.CreateScope();

    var concrete = scope.ServiceProvider.GetRequiredService<CreatePaymentReqValidator>();
    concrete.MinDeposit.Should().Be((decimal)min);
    var generic = scope.ServiceProvider.GetRequiredService<IValidator<CreatePaymentReq>>();
    generic.Validate(new CreatePaymentReq((decimal)min, "SGD")).IsValid.Should().BeTrue();
    generic.Validate(new CreatePaymentReq((decimal)min - 0.01m, "SGD")).IsValid.Should().BeFalse();
  }

  [Theory]
  [InlineData(0.01, true)]
  [InlineData(1.00, true)]
  [InlineData(5.00, true)]
  [InlineData(999.99, true)]
  [InlineData(0, false)]
  [InlineData(1.005, false)]
  [InlineData(1000, false)]
  public void The_option_only_accepts_whole_cents_a_top_up_can_reach(double min, bool ok) =>
    PaymentOption.IsValidMinDeposit((decimal)min).Should().Be(ok);

  // production reads settings.yaml plus settings.raichu.yaml from the CHART copies
  // (scripts/local/config-sync.sh copies App/Config there), and radon's raichu values do not
  // set it: every copy pins 5.00 and no landscape file overrides it
  [Theory]
  [InlineData("App/Config")]
  [InlineData("infra/api_chart/app")]
  [InlineData("infra/migration_chart/app")]
  public void Every_settings_copy_pins_5_and_no_landscape_file_overrides_it(string folder)
  {
    var dir = AppContext.BaseDirectory;
    while (dir != null && !File.Exists(Path.Combine(dir, "App", "Config", "settings.yaml")))
      dir = Path.GetDirectoryName(dir);
    var config = Path.Combine(dir!, folder);
    File.ReadAllText(Path.Combine(config, "settings.yaml")).Should().Contain("  MinDepositAmount: 5.00", folder);
    foreach (var landscape in new[] { "lapras", "pichu", "pikachu", "raichu", "tauros" })
      File.ReadAllText(Path.Combine(config, $"settings.{landscape}.yaml")).Should().NotContain("MinDepositAmount", $"{folder} {landscape}");
  }
}
