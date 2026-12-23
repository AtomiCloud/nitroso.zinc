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
    p = await rig.ApproveOk(p.Id);
    var cardLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var paynowLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    await rig.Do(s => s.ObserveRefund(p.Id, cardLeg.LegNo, cardLeg.Attempt,
      LegGateway.RefundId(cardLeg.GetRequestId()), PayoutOutcome.Failed, "FAILED"));
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(cardLeg.GetRequestId()));
    p = await rig.Do(s => s.SwitchToPayNow(p.Id, cardLeg.Id, true, "owner switches the card money"));
    p = await rig.ApproveOk(p.Id);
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
      pdf.RequestIds[leg.Payout.ConfirmationNumber!].Should().Be(leg.GetRequestId(), "a leg receipt names its own Airwallex request id");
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
    await rig.ApproveOk(p.Id);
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
    p = await rig.ApproveOk(p.Id);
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

  [LocalPostgresFact]
  public async Task A_sibling_renderer_failure_does_not_block_other_paid_receipts_and_retry_repairs_only_the_missing_one()
  {
    var (rig, p) = await TwoPaid();
    var before = await Ledger(rig.Wallet);
    var storage = new MemoryStorage(); var pdf = new CapturePdf(); var notices = new Notices();
    pdf.FailTransfer = p.Legs.First(l => l.Rail == WithdrawalLegRail.PayNow).Payout!.ConfirmationNumber;
    await using var db = pg.Context();
    var effects = Effects(db, storage, pdf, notices);
    (await effects.Regenerate(p.Id)).IsFailure().Should().BeTrue();
    pdf.Receipts.Should().ContainSingle(); storage.Pdfs.Should().ContainSingle();
    (await rig.Read(p.Id)).Legs.Count(l => l.PayoutReceipt != null).Should().Be(1);
    notices.Deliveries.Should().BeEmpty("completion waits for both PDFs");
    pdf.FailTransfer = null;
    (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    pdf.Receipts.Should().HaveCount(2); storage.Pdfs.Should().HaveCount(2);
    notices.Deliveries.Should().ContainSingle().Which.Receipts.Should().Be(2);
    (await Ledger(rig.Wallet)).Should().Be(before); await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Confirmed_missing_or_invalid_stored_PDFs_are_repaired_using_the_same_transfer_key()
  {
    foreach (var invalid in new[] { false, true })
    {
      var (rig, p) = await TwoPaid();
      var before = await Ledger(rig.Wallet);
      var storage = new MemoryStorage(); var pdf = new CapturePdf(); var notices = new Notices();
      await using var db = pg.Context();
      var effects = Effects(db, storage, pdf, notices);
      (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
      var keys = (await rig.Read(p.Id)).Legs.Where(l => l.PayoutReceipt != null).Select(l => l.PayoutReceipt!).ToArray();
      var damaged = keys[0];
      if (invalid) storage.Pdfs[damaged] = "invalid artifact"u8.ToArray();
      else storage.Pdfs.Remove(damaged);
      (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
      pdf.Receipts.Should().HaveCount(3, "only the damaged object is rendered again");
      storage.Pdfs.Keys.Should().BeEquivalentTo(keys);
      storage.Pdfs[damaged].AsSpan().StartsWith("%PDF-"u8).Should().BeTrue();
      (await rig.Read(p.Id)).Legs.Where(l => l.PayoutReceipt != null).Select(l => l.PayoutReceipt!).Should().BeEquivalentTo(keys);
      (await Ledger(rig.Wallet)).Should().Be(before); await kit.AssertInvariant(rig.Wallet);
    }
  }

  [LocalPostgresFact]
  public async Task A_transient_stored_receipt_read_error_preserves_the_artifact_and_does_not_stop_a_sibling()
  {
    var (rig, p) = await TwoPaid();
    var storage = new MemoryStorage(); var pdf = new CapturePdf(); var notices = new Notices();
    await using var db = pg.Context();
    var effects = Effects(db, storage, pdf, notices);
    (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    var first = (await rig.Read(p.Id)).Legs.First(l => l.PayoutReceipt != null);
    var second = (await rig.Read(p.Id)).Legs.Last(l => l.PayoutReceipt != null);
    var original = storage.Pdfs[first.PayoutReceipt!];
    storage.ReadErrors[first.PayoutReceipt!] = new TimeoutException("synthetic storage outage");
    storage.Pdfs.Remove(second.PayoutReceipt!);
    notices.Deliveries.Clear();
    (await effects.Regenerate(p.Id)).IsFailure().Should().BeTrue();
    pdf.Receipts.Should().HaveCount(3, "the missing sibling is repaired despite the first read timeout");
    storage.Pdfs[first.PayoutReceipt!].Should().BeSameAs(original);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == first.Id).PayoutReceipt.Should().Be(first.PayoutReceipt);
    notices.Deliveries.Should().BeEmpty();
    storage.ReadErrors.Clear();
    (await effects.Regenerate(p.Id)).IsSuccess().Should().BeTrue();
    pdf.Receipts.Should().HaveCount(3); notices.Deliveries.Should().ContainSingle();
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_synchronous_paid_leg_gets_its_PDF_even_when_a_sibling_submission_returns_an_error()
  {
    var rig = await NewRig();
    var card = await rig.Card(10); var paynow = await rig.PayNow(10);
    var p = await rig.Create((card, 10), (paynow, 10));
    var storage = new MemoryStorage(); var pdf = new CapturePdf(); var notices = new Notices();
    rig.EffectsFactory = db => Effects(db, storage, pdf, notices);
    var primary = new InvalidOperationException("synthetic card create error");
    rig.Gateway.RefundBehavior = _ => primary;
    rig.Gateway.PayoutBehavior = r => new PayoutConfirmation { Id = LegGateway.TransferId(r.RequestId), GatewayStatus = "PAID" };
    var result = await rig.Approve(p.Id);
    result.FailureOrDefault().Should().BeSameAs(primary);
    var fresh = await rig.Read(p.Id);
    fresh.Status.Status.Should().Be(WithdrawStatus.Processing);
    fresh.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).PayoutReceipt.Should().NotBeNull();
    storage.Pdfs.Should().ContainSingle(); pdf.Receipts.Should().ContainSingle();
    var books = await Ledger(rig.Wallet); books.Completes.Should().Be(0); books.Fees.Should().Be(0);
    await kit.AssertInvariant(rig.Wallet);
  }

  private async Task<(Rig Rig, WithdrawalPrincipal Principal)> TwoPaid()
  {
    var rig = await NewRig();
    var card = await rig.Card(20); var paynow = await rig.PayNow(10);
    var p = await rig.Create((card, 20), (paynow, 10));
    p = await rig.ApproveOk(p.Id);
    var failed = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    await rig.Do(s => s.ObserveRefund(p.Id, failed.LegNo, failed.Attempt,
      LegGateway.RefundId(failed.GetRequestId()), PayoutOutcome.Failed, "FAILED"));
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(failed.GetRequestId()));
    p = await rig.Do(s => s.SwitchToPayNow(p.Id, failed.Id, true, "owner switches the card money"));
    p = await rig.ApproveOk(p.Id);
    foreach (var leg in p.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow)) await rig.Settle(p.Id, leg.LegNo);
    return (rig, await rig.Read(p.Id));
  }

  private WithdrawalLegEffects Effects(App.StartUp.Database.MainDbContext db, MemoryStorage storage, CapturePdf pdf, Notices notices) =>
    new(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), kit.Legs(db), kit.Manager,
      new WithdrawalPayoutDeliveryRepository(db), storage, pdf,
      new Monitor(new WithdrawalOption { SenderBusinessName = "Synthetic Business" }),
      NullLogger<WithdrawalLegEffects>.Instance, notices);

  private sealed class CapturePdf : IPayNowPayoutReceipt
  {
    public bool Fail { get; init; }
    public string? FailTransfer { get; set; }
    public List<Withdrawal> Receipts { get; } = [];
    public Dictionary<string, string?> RequestIds { get; } = [];
    public byte[] Render(Withdrawal withdrawal, string senderBusinessName, string? requestId = null)
    {
      if (Fail || withdrawal.Principal.Payout?.ConfirmationNumber == FailTransfer && FailTransfer != null)
        throw new InvalidOperationException("Synthetic PDF failure");
      senderBusinessName.Should().Be("Synthetic Business");
      RequestIds[withdrawal.Principal.Payout!.ConfirmationNumber!] = requestId;
      Receipts.Add(withdrawal);
      return "%PDF-synthetic-leg-receipt"u8.ToArray();
    }
  }

  private sealed class MemoryStorage : IWithdrawalStorage
  {
    public Dictionary<string, byte[]> Pdfs { get; } = [];
    public Dictionary<string, Exception> ReadErrors { get; } = [];
    public Task<Result<string>> Save(Stream stream) => throw new NotSupportedException();
    public async Task<Result<string>> SavePayoutReceipt(string transferId, Stream stream)
    {
      using var output = new MemoryStream(); await stream.CopyToAsync(output);
      var key = $"payout/{transferId}.pdf"; Pdfs[key] = output.ToArray(); return key;
    }
    public Task<Result<byte[]>> ReadPayoutReceipt(string key) => Task.FromResult<Result<byte[]>>(
      ReadErrors.TryGetValue(key, out var error) ? error
        : Pdfs.TryGetValue(key, out var bytes) ? bytes : new FileNotFoundException("Synthetic missing receipt", key));
    public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>($"https://synthetic.invalid/{key}");
    public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
  }

  private sealed class Notices : IWithdrawalLegNotifications
  {
    public List<(WithdrawStatus Status, int Receipts)> Deliveries { get; } = [];
    public Task TryNotify(Withdrawal withdrawal, IReadOnlyDictionary<Guid, byte[]> receipts, WithdrawalEmailKey? only = null)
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
