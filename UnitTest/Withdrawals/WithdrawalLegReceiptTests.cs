using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

public class WithdrawalLegReceiptTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Each_paid_paynow_leg_gets_its_own_amount_beneficiary_and_transfer_key_and_reuses_its_pdf()
  {
    var rig = await NewRig();
    var card = await rig.Card(20);
    var paynow = await rig.PayNow(10);
    var p = await rig.Create((card, 20), (paynow, 10));
    p = await rig.Do(s => s.Approve(p.Id));
    var cardLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var paynowLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    await rig.Do(s => s.ObserveRefund(p.Id, cardLeg.LegNo, cardLeg.Attempt,
      LegGateway.RefundId(cardLeg.GetRequestId()), PayoutOutcome.Failed, "FAILED"));
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(cardLeg.GetRequestId()));
    p = await rig.Do(s => s.SwitchToPayNow(p.Id, cardLeg.Id));
    p = await rig.Do(s => s.Approve(p.Id));
    await rig.Settle(p.Id, paynowLeg.LegNo);
    var second = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow && l.Id != paynowLeg.Id);
    await rig.Settle(p.Id, second.LegNo);
    var booksBefore = await Ledger(rig.Wallet);
    var storage = new MemoryStorage(); var pdf = new CapturePdf(); var notices = new Notices();
    await using var db = pg.Context();
    var effects = Effects(db, storage, pdf, notices);
    (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    pdf.Receipts.Should().HaveCount(2);
    storage.Pdfs.Should().HaveCount(2);
    foreach (var view in pdf.Receipts)
    {
      var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Payout?.ConfirmationNumber == view.Principal.Payout!.ConfirmationNumber);
      view.Principal.Record.Amount.Should().Be(leg.Gross);
      view.Principal.Payout!.Fee.Should().Be(leg.Fee);
      view.Principal.Record.PayeeName.Should().Be(leg.PayNowFullName);
      view.Principal.Record.PayNowNumber.Should().Be(leg.PayNowPhone);
      leg.PayoutReceipt.Should().Be($"payout/{leg.Payout!.ConfirmationNumber}.pdf");
      leg.Receipt.Should().BeNull("a generated PDF does not attest a manual payment");
    }
    (await rig.Read(p.Id)).PayoutReceipt.Should().BeNull();
    notices.Deliveries.Should().HaveCount(2);
    notices.Deliveries.Should().OnlyContain(x => x.Receipts == 2 && x.Status == WithdrawStatus.Completed);
    (await Ledger(rig.Wallet)).Should().Be(booksBefore, "delivery replay cannot move money");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Receipt_failure_is_contained_after_settlement_and_cannot_undo_the_ledger()
  {
    var rig = await NewRig();
    var fund = await rig.PayNow(10);
    var p = await rig.Create((fund, 10));
    await rig.Do(s => s.Approve(p.Id));
    await rig.Settle(p.Id, 1);
    var before = await Ledger(rig.Wallet);
    await using var db = pg.Context();
    var pdf = new CapturePdf { Fail = true }; var notices = new Notices();
    await Effects(db, new MemoryStorage(), pdf, notices).TryDeliver(p.Id);
    var fresh = await rig.Read(p.Id);
    fresh.Status.Status.Should().Be(WithdrawStatus.Completed);
    fresh.ReserveCollectedAt.Should().NotBeNull();
    fresh.Legs.Single().PayoutReceipt.Should().BeNull();
    notices.Deliveries.Should().BeEmpty();
    (await Ledger(rig.Wallet)).Should().Be(before);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_post_settlement_failure_suppresses_generated_receipts_and_preserves_accounting()
  {
    var rig = await NewRig();
    var fund = await rig.PayNow(10);
    var p = await rig.Create((fund, 10));
    p = await rig.Do(s => s.Approve(p.Id));
    await rig.Settle(p.Id, 1);
    var before = await Ledger(rig.Wallet);
    var leg = p.Legs.Single();
    await rig.Do(s => s.ObservePayout(p.Id, 1, leg.Attempt, leg.Payout!.ConfirmationNumber!, PayoutOutcome.Failed, "RETURNED"));
    await using var db = pg.Context();
    var pdf = new CapturePdf(); var storage = new MemoryStorage();
    (await Effects(db, storage, pdf, new Notices()).Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    pdf.Receipts.Should().BeEmpty(); storage.Pdfs.Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Single().PayoutReceipt.Should().BeNull();
    (await Ledger(rig.Wallet)).Should().Be(before);
    await kit.AssertInvariant(rig.Wallet);
  }

  private WithdrawalLegEffects Effects(App.StartUp.Database.MainDbContext db, MemoryStorage storage, CapturePdf pdf, Notices notices) =>
    new(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), kit.Legs(db), kit.Manager,
      new WithdrawalPayoutDeliveryRepository(db), storage, pdf,
      new Monitor(new WithdrawalOption { SenderBusinessName = "Synthetic Business" }),
      NullLogger<WithdrawalLegEffects>.Instance, notices);

  private sealed class CapturePdf : IPayNowPayoutReceipt
  {
    public bool Fail { get; init; }
    public List<Withdrawal> Receipts { get; } = [];
    public byte[] Render(Withdrawal withdrawal, string senderBusinessName)
    {
      if (Fail) throw new InvalidOperationException("Synthetic PDF failure");
      senderBusinessName.Should().Be("Synthetic Business");
      Receipts.Add(withdrawal);
      return "%PDF-synthetic-leg-receipt"u8.ToArray();
    }
  }

  private sealed class MemoryStorage : IWithdrawalStorage
  {
    public Dictionary<string, byte[]> Pdfs { get; } = [];
    public Task<Result<string>> Save(Stream stream) => throw new NotSupportedException();
    public async Task<Result<string>> SavePayoutReceipt(string transferId, Stream stream)
    {
      using var output = new MemoryStream(); await stream.CopyToAsync(output);
      var key = $"payout/{transferId}.pdf"; Pdfs[key] = output.ToArray(); return key;
    }
    public Task<Result<byte[]>> ReadPayoutReceipt(string key) => Task.FromResult<Result<byte[]>>(Pdfs[key]);
    public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>($"https://synthetic.invalid/{key}");
    public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
  }

  private sealed class Notices : IWithdrawalLegNotifications
  {
    public List<(WithdrawStatus Status, int Receipts)> Deliveries { get; } = [];
    public Task TryNotify(Withdrawal withdrawal, IReadOnlyDictionary<Guid, byte[]> receipts)
    {
      Deliveries.Add((withdrawal.Principal.Status.Status, receipts.Count)); return Task.CompletedTask;
    }
  }

  private sealed class Monitor(WithdrawalOption value) : IOptionsMonitor<WithdrawalOption>
  {
    public WithdrawalOption CurrentValue => value;
    public WithdrawalOption Get(string? name) => value;
    public IDisposable? OnChange(Action<WithdrawalOption, string?> listener) => null;
  }
}
