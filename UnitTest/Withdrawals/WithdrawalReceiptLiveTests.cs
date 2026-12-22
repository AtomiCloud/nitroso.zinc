using System.Text.RegularExpressions;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The receipt of a withdrawal that really went through the pieces engine and a real Postgres: the repository
// read (legs, slices, refund fragment) feeds the PDF, the ARN the gateway reported shows up, and a stranger
// gets NotFound. Needs ZINC_TEST_POSTGRES_BIN like the other live tests.
public class WithdrawalReceiptLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class Opts : IOptionsMonitor<WithdrawalOption>
  {
    public WithdrawalOption CurrentValue { get; } = new();
    public WithdrawalOption Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<WithdrawalOption, string?> listener) => null;
  }

  private WithdrawalReceiptService Service(App.StartUp.Database.MainDbContext db) => new(
    new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), new ReceiptCardReader(db),
    new WithdrawalReceiptPdf(), new Opts(), NullLogger<WithdrawalReceiptService>.Instance);

  private static string Text(byte[] pdf)
  {
    using var doc = PdfDocument.Open(pdf);
    return Regex.Replace(string.Join(" ", doc.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)), @"\s+", " ");
  }

  [LocalPostgresFact]
  public async Task A_settled_card_and_paynow_withdrawal_has_one_receipt_with_both_legs_and_the_arn()
  {
    var rig = await NewRig();
    var card = await rig.Card(20);
    var paynow = await rig.PayNow(10);
    var p = await rig.Create((card, 20), (paynow, 10));
    p = await rig.ApproveOk(p.Id);
    foreach (var leg in p.Legs) await rig.Settle(p.Id, leg.LegNo);

    await using var db = pg.Context();
    var service = Service(db);

    var own = await service.Get(p.Id, rig.User);
    own.IsSuccess().Should().BeTrue(own.FailureOrDefault()?.ToString());
    var text = Text(own.Get().Pdf);
    text.Should().Contain("Withdrawal receipt").And.Contain("COMPLETED");
    text.Should().Contain("ARN-1", "the ARN the gateway reported when the refund settled");
    text.Should().Contain("PayNow payout").And.Contain("Airwallex transfer ID");
    text.Should().Contain("Total paid out");

    (await service.Get(p.Id, null)).IsSuccess().Should().BeTrue("staff read any withdrawal");
    var stranger = await service.Get(p.Id, "someone-else");
    stranger.IsFailure().Should().BeTrue();
    stranger.FailureOrDefault().Should().BeOfType<NotFoundException>();
  }

  [LocalPostgresFact]
  public async Task A_withdrawal_that_is_still_processing_has_no_receipt_yet()
  {
    var rig = await NewRig();
    var paynow = await rig.PayNow(10);
    var p = await rig.Create((paynow, 10));
    p = await rig.ApproveOk(p.Id);
    await using var db = pg.Context();
    var r = await Service(db).Get(p.Id, rig.User);
    r.IsFailure().Should().BeTrue();
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Message.Should().Contain("not final");
  }
}
