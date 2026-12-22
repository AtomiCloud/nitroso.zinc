using System.Text.Json;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// GET admin/withdrawals/{id}/card-refund-preview on real Postgres: the preview is exactly what Approve then
// plans, stores and sends, and it leaves no trace. The gateway is a fake; synthetic rows only.
public partial class LegacyWithdrawalLiveTests
{
  // everything a preview could have touched
  private async Task<string> Trace(Rig rig, Guid id)
  {
    await using var db = postgres.Context();
    return JsonSerializer.Serialize(new
    {
      Books = (await rig.Books()).ToString(),
      Row = await db.Withdrawals.AsNoTracking().Where(w => w.Id == id)
        .Select(w => new { w.Status, w.Fee, w.PayoutAttempt, w.PayoutRequestedAt, w.ConfirmationNumber }).SingleAsync(),
      Fragments = await db.WithdrawalRefunds.CountAsync(f => f.WithdrawalId == id),
      Ledger = await db.Transactions.CountAsync(t => t.WalletId == rig.Wallet),
      Audit = await db.AdminAuditEvents.CountAsync(a => a.WithdrawalId == id),
    });
  }

  private static async Task<CSharp_Result.Result<CardRefundPreview>> Preview(Rig rig, Guid id)
  {
    var (svc, db) = rig.Build();
    await using MainDbContext _ = db;
    return await svc.PreviewCardRefund(id);
  }

  [LocalPostgresFact]
  public async Task Preview_equals_the_plan_approve_then_stores_and_sends()
  {
    var rig = await NewRig();
    var first = await rig.Card(20);
    var second = await rig.Card(30);
    await rig.Card(25);
    var w = await rig.CreateCard(60); // fee 1.50, net 58.50
    // refunded by hand on the dashboard: only the gateway knows, and both the preview and approve must see it
    rig.Gateway.Refunds["rfd_by_hand"] = new RefundRequest { RequestId = "by-hand", PaymentIntentId = first, Amount = 5m };
    rig.UseListing();
    var before = await Trace(rig, w.Id);

    var preview = (await Preview(rig, w.Id)).Get();

    (await Trace(rig, w.Id)).Should().Be(before, "the preview writes nothing");
    rig.Gateway.RefundCalls.Should().BeEmpty("the preview sends nothing");
    (preview.Gross, preview.Fee, preview.Net).Should().Be((60m, 1.5m, 58.5m));
    preview.Fragments.Select(f => f.Amount).Should().Equal(15m, 30m, 13.5m);

    var approved = Rig.Ok(await rig.Run(s => s.Approve(w.Id)));

    approved.Payout!.Fee.Should().Be(preview.Fee);
    (await rig.Fragments(w.Id)).Select(f => (f.PaymentId, f.PaymentIntentId, f.Amount)).Should()
      .Equal(preview.Fragments.Select(f => (f.Payment.PaymentId, f.Payment.PaymentIntentId, f.Amount)));
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should()
      .Equal(preview.Fragments.Select(f => (f.Payment.PaymentIntentId, f.Amount)));
    preview.Fragments[1].Payment.PaymentIntentId.Should().Be(second);

    // the wire shape argon reads
    var json = JsonSerializer.SerializeToElement(preview.ToRes(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    json.EnumerateObject().Select(x => x.Name).Should().Equal("withdrawalId", "gross", "fee", "net", "fragments");
    var fragment = json.GetProperty("fragments")[0];
    fragment.EnumerateObject().Select(x => x.Name).Should().Equal("paymentId", "paymentRef", "topUpAt", "amount", "card", "via", "source");
    fragment.GetProperty("source").GetString().Should().Be("card");
    fragment.GetProperty("card").GetRawText().Should().Be("{\"brand\":\"visa\",\"last4\":\"4242\"}");
    fragment.GetProperty("paymentRef").GetString().Should().Be(preview.Fragments[0].Payment.PaymentId.ToString("N")[..8].ToUpperInvariant());
    fragment.GetProperty("topUpAt").GetString().Should().EndWith("Z");
    output.WriteLine(json.GetRawText());

    // once approved there is nothing left to preview
    (await Preview(rig, w.Id)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
  }

  [LocalPostgresFact]
  public async Task Preview_of_a_short_pool_is_the_error_approve_raises()
  {
    var rig = await NewRig();
    var intent = await rig.Card(50);
    var w = await rig.CreateCard(40); // net 39
    rig.Gateway.Refunds["rfd_by_hand"] = new RefundRequest { RequestId = "by-hand", PaymentIntentId = intent, Amount = 30m };
    rig.UseListing();
    var before = await Trace(rig, w.Id);

    var preview = (await Preview(rig, w.Id)).FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;

    (await Trace(rig, w.Id)).Should().Be(before);
    (preview.Required, preview.Available).Should().Be((39m, 20m));
    var approve = (await rig.Run(s => s.Approve(w.Id))).FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;
    (approve.Required, approve.Available, approve.Message).Should().Be((preview.Required, preview.Available, preview.Message));
    rig.Gateway.RefundCalls.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Preview_never_waits_for_the_send_lock()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    await using var holder = postgres.Context();
    await using (await new WithdrawalPayoutDeliveryRepository(holder).Lock(w.Id))
      (await Preview(rig, w.Id).WaitAsync(TimeSpan.FromSeconds(20))).Get().Fragments.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Preview_of_an_unknown_withdrawal_is_not_found()
  {
    var rig = await NewRig();
    (await Preview(rig, Guid.NewGuid())).FailureOrDefault().Should().BeOfType<NotFoundException>();
  }
}
