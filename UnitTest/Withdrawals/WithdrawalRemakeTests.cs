using System.Reflection;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;

namespace UnitTest.Withdrawals;

// The remake tool without a database: the pure card-part rule, the plan hash and confirm token, the
// eligibility matrix, the order of the steps, the outcomes and the notice text.
public class WithdrawalRemakeTests
{
  private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
  private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
  private static readonly Guid Missing = Guid.Parse("00000000-0000-0000-0000-0000000000ff");

  // ----------------------------------------------------------------- Uuid5

  [Fact]
  public void Uuid5_matches_the_RFC_4122_vector_and_is_stable()
  {
    var dns = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
    Uuid5.Create(dns, "python.org").Should().Be(Guid.Parse("886313e1-3b8a-5372-9b90-0c9aee199e5d"));
    WithdrawalRemakeService.CardRequestId(A).Should().Be(WithdrawalRemakeService.CardRequestId(A));
    WithdrawalRemakeService.CardRequestId(A).Should().NotBe(WithdrawalRemakeService.CardRequestId(B));
    WithdrawalRemakeService.CardRequestId(A).ToString()[14].Should().Be('5');
  }

  // ----------------------------------------------------------------- the card-part rule

  private static readonly DateTime T0 = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

  private static WithdrawablePiece Piece(Guid lot, int day, decimal card, decimal payNow = 0m, string? payNowReason = null,
    string? blocked = null, decimal blockedAmount = 0m, bool isCard = true) => new()
  {
    LotId = lot, Source = isCard ? LotSource.Card : LotSource.PayNow, CreatedAt = T0.AddDays(day), Original = card + payNow + blockedAmount,
    Available = card + payNow + blockedAmount, CardAmount = card, PayNowAmount = payNow, BlockedAmount = blockedAmount,
    PayNowReason = payNowReason, BlockedReason = blocked, Verified = true,
    CardSourceKey = isCard ? "card:" + lot : null, Card = isCard ? new PieceCard("visa", "4242") : null,
  };

  private static readonly Guid L1 = Guid.Parse("10000000-0000-0000-0000-000000000001");
  private static readonly Guid L2 = Guid.Parse("10000000-0000-0000-0000-000000000002");
  private static readonly Guid L3 = Guid.Parse("10000000-0000-0000-0000-000000000003");

  [Fact]
  public void Every_card_slice_goes_back_to_its_card_up_to_the_original_amount()
  {
    var chain = RemakeSplit.Chain([Piece(L1, 1, 30), Piece(L2, 2, 40)], [new(L1, 30), new(L2, 40)], 70);
    chain.CardAmount.Should().Be(70);
    chain.Remainder.Should().BeEmpty();
  }

  [Fact]
  public void The_paynow_part_and_a_closed_card_window_stay_in_the_wallet_with_their_reason()
  {
    var chain = RemakeSplit.Chain(
      [Piece(L1, 1, 0, payNow: 30, payNowReason: PieceReason.TooOld), Piece(L2, 2, 40), Piece(L3, 3, 0, payNow: 10, payNowReason: PieceReason.PayNowDeposit, isCard: false)],
      [new(L1, 30), new(L2, 40), new(L3, 10)], 80);
    chain.CardAmount.Should().Be(40);
    chain.Remainder.Should().BeEquivalentTo([new RemakeRemainderPart(L1, 30, PieceReason.TooOld, true), new RemakeRemainderPart(L3, 10, PieceReason.PayNowDeposit, true)]);
  }

  [Fact]
  public void Older_card_money_that_is_not_this_withdrawals_comes_first_so_nothing_is_taken()
  {
    // L1 is older card money the withdrawal never reserved: the card source would draw it first
    var chain = RemakeSplit.Chain([Piece(L1, 1, 50), Piece(L2, 2, 40)], [new(L2, 40)], 40);
    chain.CardAmount.Should().Be(0);
    chain.Remainder.Should().BeEquivalentTo([new RemakeRemainderPart(L2, 40, RemakeReasons.OtherCardMoneyFirst, false)]);
  }

  [Fact]
  public void A_piece_that_holds_more_card_money_than_the_withdrawals_share_ends_the_run_after_the_share()
  {
    // L1 holds 50 of card money but the withdrawal only reserved 20 of it: take 20 and stop (L2 would need the other 30 first)
    var chain = RemakeSplit.Chain([Piece(L1, 1, 50), Piece(L2, 2, 40)], [new(L1, 20), new(L2, 40)], 60);
    chain.CardAmount.Should().Be(20);
    chain.Remainder.Should().BeEquivalentTo([new RemakeRemainderPart(L2, 40, RemakeReasons.OtherCardMoneyFirst, false)]);
  }

  [Fact]
  public void It_never_takes_more_than_the_original_amount()
  {
    // slices add up to 60 but the amount is 50 (a defensive cap)
    var chain = RemakeSplit.Chain([Piece(L1, 1, 30), Piece(L2, 2, 30)], [new(L1, 30), new(L2, 30)], 50);
    chain.CardAmount.Should().Be(50);
  }

  [Fact]
  public void A_blocked_or_unknown_piece_stays_with_its_reason_and_a_missing_piece_is_not_withdrawable()
  {
    var chain = RemakeSplit.Chain([Piece(L1, 1, 0, blocked: PieceReason.FundingUnverified, blockedAmount: 25)], [new(L1, 25), new(L2, 5)], 30);
    chain.CardAmount.Should().Be(0);
    chain.Remainder.Select(r => r.Reason).Should().BeEquivalentTo([PieceReason.FundingUnverified, RemakeReasons.NotWithdrawable]);
  }

  [Fact]
  public void The_rail_flag_follows_what_the_PayNow_rail_of_the_piece_holds_whatever_the_reason_says()
  {
    // the same reason code "unknown_source" on two pieces: an old one PayNow can pay, a young one it cannot
    var oldUnknown = Piece(L1, 1, 0, payNow: 30, payNowReason: PieceReason.UnknownSource);
    var youngUnknown = Piece(L2, 2, 0, blocked: PieceReason.UnknownSource, blockedAmount: 30);
    var chain = RemakeSplit.Chain([oldUnknown, youngUnknown], [new(L1, 30), new(L2, 30)], 60);
    chain.Remainder.Select(r => (r.LotId, r.Reason, r.PayNowable)).Should().Equal(
      (L1, PieceReason.UnknownSource, true), (L2, PieceReason.UnknownSource, false));

    // PayNow switched off: the piece holds nothing on the PayNow rail
    RemakeSplit.Chain([Piece(L1, 1, 0, blocked: PieceReason.PayNowDisabled, blockedAmount: 30)], [new(L1, 30)], 30)
      .Remainder.Should().ContainSingle().Which.PayNowable.Should().BeFalse();
    // a piece missing from the wallet (not withdrawable) is never PayNow-able
    RemakeSplit.Chain([], [new(L1, 30)], 30).Remainder.Should().ContainSingle().Which.PayNowable.Should().BeFalse();
    // PayNow holds less of the piece than the withdrawal's share of it
    RemakeSplit.Chain([Piece(L1, 1, 0, payNow: 10, payNowReason: PieceReason.TooOld, blocked: PieceReason.FundingFrozen, blockedAmount: 20)], [new(L1, 30)], 30)
      .Remainder.Should().ContainSingle().Which.PayNowable.Should().BeFalse();
  }

  // ----------------------------------------------------------------- the notice text

  private static RemakeLeg Leg(decimal gross, decimal fee, string brand = "visa", string last4 = "4242", string? via = null, bool absorbed = false) =>
    new(brand, last4, via, gross, fee, gross - fee, T0, absorbed);

  [Fact]
  public void Notice_text_golden_card_legs_fee_and_money_that_stayed()
  {
    var m = RemadeEmailModel.From(100m, [Leg(40m, 1m), Leg(20m, 0.5m, "mastercard", "5555")], 40m, NewId);
    m.Lines().Should().Equal(
      "We've upgraded your withdrawal of SGD 100.00. Part of it goes back to your card and the rest is back in your wallet.",
      "You do not need to do anything for the card part.",
      "SGD 39.00 goes back to Visa •••• 4242. (SGD 40.00 less a SGD 1.00 fee)",
      "SGD 19.50 goes back to Mastercard •••• 5555. (SGD 20.00 less a SGD 0.50 fee)",
      "Card refunds can take up to 10 days.",
      "SGD 40.00 is back in your wallet: add your PayNow name and mobile number to withdraw it.",
      $"New withdrawal ID: {NewId}");
    m.Fee.Should().Be("1.50");
  }

  [Fact]
  public void Notice_text_golden_without_a_fee_and_wallet_only()
  {
    RemadeEmailModel.From(25m, [Leg(25m, 0m, via: "googlepay")], 0m, NewId).Lines().Should().Equal(
      "We've upgraded your withdrawal of SGD 25.00.",
      "You do not need to do anything for the card part.",
      "SGD 25.00 goes back to Visa via Google Pay.",
      "Card refunds can take up to 10 days.",
      $"New withdrawal ID: {NewId}");
    RemadeEmailModel.From(25m, [], 25m, null).Lines().Should().Equal(
      "We cancelled your withdrawal of SGD 25.00 and put the money back in your wallet. To get it out by PayNow, add your PayNow details and request a withdrawal again.",
      "Add your PayNow name and mobile number, then request a withdrawal again.");
  }

  private static readonly Guid NewId = Guid.Parse("11111111-2222-3333-4444-555555555555");

  // the three variants: subject, first line and which ids the customer is given (the subject and first line
  // are what the customer reads first; the wallet_only one must not say "upgraded")
  [Fact]
  public void A_card_only_notice_is_an_upgrade_and_names_the_new_withdrawal()
  {
    var m = RemadeEmailModel.From(100m, [Leg(100m, 2m)], 0m, NewId);
    m.Subject.Should().Be("BunnyBooker - Your withdrawal was upgraded");
    m.FirstLine.Should().Be("We've upgraded your withdrawal of SGD 100.00.");
    m.WalletOnly.Should().BeFalse();
    m.NewWithdrawalId.Should().Be(NewId);
    m.Lines().Should().Contain($"New withdrawal ID: {NewId}");
  }

  [Fact]
  public void A_split_notice_is_an_upgrade_says_part_goes_to_the_card_and_names_the_new_withdrawal()
  {
    var m = RemadeEmailModel.From(100m, [Leg(60m, 1m)], 40m, NewId);
    m.Subject.Should().Be("BunnyBooker - Your withdrawal was upgraded");
    m.FirstLine.Should().Be("We've upgraded your withdrawal of SGD 100.00. Part of it goes back to your card and the rest is back in your wallet.");
    m.WalletOnly.Should().BeFalse();
    m.Lines().Should().Contain($"New withdrawal ID: {NewId}");
  }

  [Fact]
  public void A_wallet_only_notice_says_cancelled_not_upgraded_and_has_no_new_withdrawal()
  {
    var m = RemadeEmailModel.From(50m, [], 50m, null);
    m.Subject.Should().Be("BunnyBooker - Your withdrawal was cancelled and the money is back in your wallet");
    m.FirstLine.Should().Be("We cancelled your withdrawal of SGD 50.00 and put the money back in your wallet. To get it out by PayNow, add your PayNow details and request a withdrawal again.");
    m.WalletOnly.Should().BeTrue();
    m.NewWithdrawalId.Should().BeNull();
    m.Lines().Should().NotContain(l => l.Contains("upgraded") || l.StartsWith("New withdrawal ID"));
  }

  [Fact]
  public void A_leg_the_fee_swallowed_is_not_listed_but_its_fee_is_counted()
  {
    var m = RemadeEmailModel.From(10m, [Leg(0.5m, 0.5m, absorbed: true), Leg(9.5m, 0m)], 0m, NewId);
    m.CardLegs.Should().ContainSingle().Which.Net.Should().Be("9.50");
    m.Fee.Should().Be("0.50");
  }

  // ----------------------------------------------------------------- the service

  private static Withdrawal W(Guid id, WithdrawStatus status = WithdrawStatus.Pending, decimal? amount = null, string? email = "u@example.com",
    WithdrawalFlow flow = WithdrawalFlow.Legacy, WithdrawalMethod method = WithdrawalMethod.CardRefund, string? note = null, Guid? wallet = null) =>
    new()
    {
      Principal = new()
      {
        Id = id, CreatedAt = DateTime.UtcNow, Status = new() { Status = status }, Flow = flow, Payout = null,
        Record = new() { Amount = amount ?? 100 + id.ToByteArray()[15], Method = method, PayNowNumber = "", PayeeName = null },
        Complete = note == null ? null : new() { CompletedAt = DateTime.UtcNow, CompleterId = "u1", Note = note, Receipt = null },
      },
      User = new() { Id = "u1", Record = new() { Username = "u", Email = email, EmailNotifications = false } },
      Wallet = new() { Id = wallet ?? Guid.Parse("20000000-0000-0000-0000-000000000001"), UserId = "u1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
      Completer = null,
    };

  private sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class Harness
  {
    public Dictionary<Guid, Withdrawal> Store { get; } = [];
    public List<string> Log { get; } = [];
    public bool Gate = true;
    public bool Pieces;
    public Clock Time { get; } = new();
    public IWithdrawalRemakeService Service = null!;
    // the plan the fake planner answers for each id: before the cancel (as if) and after (real)
    public Func<Withdrawal, bool, RemakeQuote> Quote = (w, _) => PlanOf(w.Principal.Record.Amount, w.Principal.Record.Amount);
    public RemakeWalletState Wallet = new(true, false);
    public Dictionary<Guid, Withdrawal> Created { get; } = [];
    public HashSet<Guid> Claimed { get; } = [];
    // the durable "finished" marker of a wallet-only re-make that was not announced (not the notice claim)
    public HashSet<Guid> Marked { get; } = [];
    public bool CreateFails;
    public List<(string User, CreatePiecesWithdrawal Request)> Creates { get; } = [];
    public List<Guid> Notices { get; } = [];
    public List<RemadeEmailModel> Models { get; } = [];
    public Action<Guid>? BeforeCancel;
    public int Scopes;
    public string? EmailAfter;
    // for a withdrawal this tool already cancelled: the reason the customer moved the money since (null = nothing moved)
    public Func<Withdrawal, string?> Moved = _ => null;
    public bool LateSettlement;
  }

  // every step is one fresh unit of work
  private sealed class Scope(Harness h) : IRemakeScope
  {
    public async Task<T> Run<T>(Func<IRemakeUnit, Task<T>> work)
    {
      h.Scopes++;
      return await work(new Unit(h));
    }
  }

  private sealed class Unit(Harness h) : IRemakeUnit
  {
    public IWithdrawalService Withdrawals { get; } = Proxy<IWithdrawalService, WithdrawalProxy>(h);
    public IWithdrawalLegService Legs { get; } = Proxy<IWithdrawalLegService, LegProxy>(h);
    public IWithdrawalEmailService Mail { get; } = new Mail(h);
    public Task<RemakeWalletState> WalletState(Guid walletId) => Task.FromResult(h.Wallet);
    public Task<Result<RemakeQuote>> Quote(Withdrawal w, bool cancelledAlready, bool fresh)
    {
      h.Log.Add($"quote:{w.Principal.Id.ToString()[^1]}:{(cancelledAlready ? "real" : "asif")}:{(fresh ? "fresh" : "cached")}");
      return Task.FromResult<Result<RemakeQuote>>(h.Quote(w, cancelledAlready));
    }
    public Task<Withdrawal?> FindByClientRequest(Guid walletId, Guid clientRequestId) =>
      Task.FromResult(h.Created.TryGetValue(clientRequestId, out var c) ? c : null);
    public Task<bool> NoticeClaimed(Guid withdrawalId) => Task.FromResult(h.Claimed.Contains(withdrawalId) || h.Marked.Contains(withdrawalId));
    public Task MarkRemade(Guid withdrawalId) { h.Marked.Add(withdrawalId); h.Log.Add($"marked:{withdrawalId.ToString()[^1]}"); return Task.CompletedTask; }
    public Task<bool> HasOpenLateSettlement(Guid walletId) => Task.FromResult(h.LateSettlement);
    public Task<string?> MovedSinceCancel(Withdrawal cancelled) => Task.FromResult(h.Moved(cancelled));
  }

  private static TI Proxy<TI, TP>(Harness h) where TP : DispatchProxy, IHarnessProxy
  {
    var p = DispatchProxy.Create<TI, TP>();
    ((IHarnessProxy)p!).H = h;
    return p;
  }

  private interface IHarnessProxy { Harness H { get; set; } }

  private class WithdrawalProxy : DispatchProxy, IHarnessProxy
  {
    public Harness H { get; set; } = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
      switch (m!.Name)
      {
        case nameof(IWithdrawalService.Get):
          return Task.FromResult<Result<Withdrawal?>>(H.Store.TryGetValue((Guid)a![0]!, out var w) ? w : null);
        case nameof(IWithdrawalService.Cancel):
          var id = (Guid)a![0]!;
          H.Log.Add($"cancel:{id.ToString()[^1]}:{a[2]}");
          H.BeforeCancel?.Invoke(id);
          var cur = H.Store[id];
          if (cur.Principal.Status.Status != WithdrawStatus.Pending)
            return Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidWithdrawalOperationException(cur.Principal.Status.Status, "Cancel"));
          var done = cur with { Principal = cur.Principal with
          {
            Status = new() { Status = WithdrawStatus.Cancel },
            Complete = new() { CompletedAt = DateTime.UtcNow, CompleterId = (string)a[1]!, Note = (string)a[2]!, Receipt = null },
          } };
          if (H.EmailAfter != null) done = done with { User = done.User with { Record = done.User.Record with { Email = H.EmailAfter } } };
          H.Store[id] = done;
          return Task.FromResult<Result<WithdrawalPrincipal>>(done.Principal);
        case nameof(IWithdrawalService.Search):
          var s = (WithdrawalSearch)a![0]!;
          var answer = H.Store.Values.Where(x => x.User.Id == s.UserId
              && (s.Statuses == null || s.Statuses.Contains(x.Principal.Status.Status))
              && (s.Min == null || x.Principal.Record.Amount >= s.Min) && (s.Max == null || x.Principal.Record.Amount <= s.Max))
            .Select(x => x.Principal).Take(s.Limit).ToArray();
          return Task.FromResult<Result<IEnumerable<WithdrawalPrincipal>>>(answer);
        default: throw new InvalidOperationException("Unexpected withdrawal service call " + m.Name);
      }
    }
  }

  private class LegProxy : DispatchProxy, IHarnessProxy
  {
    public Harness H { get; set; } = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
      if (m!.Name is not (nameof(IWithdrawalLegService.CreateWithOutcome) or nameof(IWithdrawalLegService.Create)))
        throw new InvalidOperationException("Unexpected leg service call " + m.Name);
      var request = (CreatePiecesWithdrawal)a![1]!;
      H.Creates.Add(((string)a[0]!, request));
      H.Log.Add($"create:{request.Source}:{request.Amount:0.00}");
      if (H.CreateFails)
        return Task.FromResult<Result<CreatedPiecesWithdrawal>>(new WithdrawalPiecesException("wallet_busy", 409, "busy"));
      var key = request.ClientRequestId!.Value;
      var replay = H.Created.TryGetValue(key, out var existing);
      var made = existing ?? W(Guid.NewGuid(), WithdrawStatus.Pending, request.Amount, flow: WithdrawalFlow.Pieces, method: WithdrawalMethod.Pieces);
      if (!replay) H.Created[key] = made with { Principal = made.Principal with { Legs = LegsOf(request.Amount!.Value), ClientRequestId = key } };
      return Task.FromResult<Result<CreatedPiecesWithdrawal>>(new CreatedPiecesWithdrawal(H.Created[key].Principal, replay));
    }
  }

  private static IReadOnlyList<WithdrawalLeg> LegsOf(decimal gross) =>
    [new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1, Rail = WithdrawalLegRail.Card, Gross = gross, Fee = 0m, Net = gross, Card = new PieceCard("visa", "4242") }];

  private sealed class Mail(Harness h) : IWithdrawalEmailService
  {
    public Task<Result<EmailSendOutcome>> SendWithdrawalCompleted(Withdrawal w, IReadOnlyList<WithdrawalEmailLeg> legs) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal w) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal w) => throw new NotSupportedException("the remake tool never sends the upgrade-cancel notice");
    public Task<Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal w, WithdrawalLeg leg) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendRemade(Withdrawal w, RemadeEmailModel model)
    {
      // the real service's decisions: address, then an at-most-once claim
      if (!WithdrawalEmailPolicy.HasAddress(w.User.Record)) return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.SkippedNoEmail);
      if (!h.Claimed.Add(w.Principal.Id)) return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.SkippedAlreadySent);
      h.Notices.Add(w.Principal.Id);
      h.Models.Add(model);
      return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.Sent);
    }
  }

  private sealed class GateImpl(Harness h) : IUpgradeCancelGate { public bool Open => h.Gate; }
  private sealed class Probe(Harness h) : IWithdrawalFlowProbe { public bool IsLegacy(Withdrawal w) => w.Principal.Flow == WithdrawalFlow.Legacy && !h.Pieces; }

  private static RemakeQuote PlanOf(decimal original, decimal card, decimal fee = 0m, params string[] reasons) => PlanOf(original, card, fee, true, reasons);

  private static RemakeQuote PlanOf(decimal original, decimal card, decimal fee, bool verified, params string[] reasons)
  {
    var legs = card <= 0m ? [] : new[] { new RemakeLeg("visa", "4242", null, card, fee, card - fee, T0, false) };
    return new RemakeQuote(new RemakePlan
    {
      CardAmount = card, Legs = legs, Fee = fee, Net = card - fee, Remainder = original - card, RemainderReasons = reasons,
      Verified = verified,
    }, card > 0m ? "quote-hash" : null);
  }

  private static RemakeQuote NotPayNowable(RemakeQuote q) => q with { Plan = q.Plan with { RemainderPayNowable = false } };

  private static Harness Make(params Withdrawal[] ws)
  {
    var h = new Harness();
    foreach (var w in ws) h.Store[w.Principal.Id] = w;
    h.Service = new WithdrawalRemakeService(new Scope(h), new GateImpl(h), new Probe(h), h.Time);
    return h;
  }

  private static async Task<RemakeReport> Dry(Harness h, params Guid[] ids) => (await h.Service.Run(ids, true, null)).SuccessOrDefault()!;

  private static async Task<RemakeReport> Apply(Harness h, params Guid[] ids)
  {
    var token = (await Dry(h, ids)).ConfirmToken;
    var applied = await h.Service.Run(ids, false, token, notifyCustomers: true);
    applied.IsSuccess().Should().BeTrue(applied.FailureOrDefault()?.Message);
    return applied.SuccessOrDefault()!;
  }

  [Fact]
  public async Task Dry_run_plans_every_id_and_writes_nothing()
  {
    var h = Make(W(A, amount: 100), W(B, WithdrawStatus.Processing), W(C, email: null));
    h.Quote = (w, _) => PlanOf(w.Principal.Record.Amount, 60, 1.5m, PieceReason.PayNowDeposit);
    var r = await Dry(h, A, B, C, Missing);
    r.DryRun.Should().BeTrue();
    r.ConfirmToken.Should().NotBeEmpty();
    var byId = r.Entries.ToDictionary(e => e.WithdrawalId);
    byId[A].Outcome.Should().Be(RemakeOutcome.WouldRemake);
    byId[A].Plan!.CardAmount.Should().Be(60);
    byId[A].Plan!.Remainder.Should().Be(40);
    byId[A].Plan!.RemainderReasons.Should().Equal(PieceReason.PayNowDeposit);
    byId[A].Plan!.Legs.Should().ContainSingle().Which.Label.Should().Be("Visa •••• 4242");
    byId[B].Outcome.Should().Be(RemakeOutcome.NotEligible);
    byId[B].Reason.Should().Contain("Processing");
    byId[C].UserEmailPresent.Should().BeFalse();
    byId[Missing].Outcome.Should().Be(RemakeOutcome.NotFound);
    h.Log.Should().OnlyContain(l => l.StartsWith("quote:") && l.EndsWith(":asif:cached"), "a dry run only quotes, never cancels or creates");
    h.Creates.Should().BeEmpty();
    h.Notices.Should().BeEmpty();
    h.Store.Values.Select(x => x.Principal.Status.Status).Should().Equal(WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.Pending);
  }

  [Fact]
  public async Task Eligibility_matrix()
  {
    var h = Make(
      W(A), // eligible
      W(B, WithdrawStatus.Completed), W(C, WithdrawStatus.Cancel, note: "customer changed their mind"),
      W(Guid.Parse("00000000-0000-0000-0000-0000000000d1"), flow: WithdrawalFlow.Pieces, method: WithdrawalMethod.Pieces),
      W(Guid.Parse("00000000-0000-0000-0000-0000000000d2"), method: WithdrawalMethod.PayNow));
    var d1 = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    var d2 = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    var r = (await Dry(h, A, B, C, d1, d2)).Entries.ToDictionary(e => e.WithdrawalId);
    r[A].Outcome.Should().Be(RemakeOutcome.WouldRemake);
    r[B].Outcome.Should().Be(RemakeOutcome.NotEligible);
    r[C].Outcome.Should().Be(RemakeOutcome.NotEligible);
    r[C].Reason.Should().Contain("Cancel");
    r[d1].Reason.Should().Contain("legacy");
    r[d2].Reason.Should().Contain("card-refund");

    var broken = Make(W(A)); broken.Wallet = new(true, true);
    (await Dry(broken, A)).Entries[0].Reason.Should().Contain("broken");
    var inactive = Make(W(A)); inactive.Wallet = new(false, false);
    (await Dry(inactive, A)).Entries[0].Reason.Should().Contain("not activated");
  }

  [Fact]
  public async Task Equal_amount_pending_siblings_in_one_wallet_are_ambiguous_and_never_touched()
  {
    var h = Make(W(A, amount: 40), W(B, amount: 40), W(C, amount: 41));
    var r = await Dry(h, A, B, C);
    r.Entries.ToDictionary(e => e.WithdrawalId, e => e.Outcome).Should().BeEquivalentTo(new Dictionary<Guid, RemakeOutcome>
    {
      [A] = RemakeOutcome.AmbiguousLineage, [B] = RemakeOutcome.AmbiguousLineage, [C] = RemakeOutcome.WouldRemake,
    });
    var applied = (await h.Service.Run([A, B, C], false, r.ConfirmToken, notifyCustomers: true)).SuccessOrDefault()!;
    applied.Entries.Where(e => e.Outcome == RemakeOutcome.AmbiguousLineage).Should().HaveCount(2);
    h.Log.Where(l => l.StartsWith("cancel:")).Should().Equal($"cancel:c:{WithdrawalRemakeService.Note}");
  }

  [Fact]
  public async Task Apply_needs_a_matching_fresh_token()
  {
    var h = Make(W(A), W(B));
    var token = (await Dry(h, A, B)).ConfirmToken;
    (await h.Service.Run([A, B], false, null, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    (await h.Service.Run([A, B], false, "garbage", notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    (await h.Service.Run([A], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    (await h.Service.Run([A, C], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // the customer cancelled after the dry run: the fresh plan differs from the reviewed one, so the whole request is refused
    h.Store[B] = W(B, WithdrawStatus.Cancel, note: "customer");
    (await h.Service.Run([A, B], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // the plan moved (a gateway fact changed what the card can take)
    h.Store[B] = W(B);
    h.Quote = (w, _) => PlanOf(w.Principal.Record.Amount, 10);
    (await h.Service.Run([A, B], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // expired
    h.Quote = (w, _) => PlanOf(w.Principal.Record.Amount, w.Principal.Record.Amount);
    h.Time.Now = h.Time.Now.AddMinutes(31);
    (await h.Service.Run([A, B], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    h.Log.Should().NotContain(l => l.StartsWith("cancel:") || l.StartsWith("create:"));
    h.Notices.Should().BeEmpty();
  }

  [Theory]
  [InlineData(PieceReason.FundingFrozen)]
  [InlineData(PieceReason.FundingReversed)]
  [InlineData(PieceReason.FundingUnverified)]
  [InlineData(PieceReason.Promo)]
  public async Task Money_that_is_blocked_right_now_leaves_the_withdrawal_untouched(string reason)
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, _) => PlanOf(100, 60, 0m, reason);
    var r = await Dry(h, A);
    r.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    r.Entries.Single().Reason.Should().Contain(reason).And.Contain("nothing was changed");
    r.Entries.Single().Plan.Should().NotBeNull("the owner still sees what was planned");
    var applied = (await h.Service.Run([A], false, r.ConfirmToken, notifyCustomers: true)).SuccessOrDefault()!;
    applied.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    h.Log.Should().NotContain(l => l.StartsWith("cancel:") || l.StartsWith("create:"));
    h.Notices.Should().BeEmpty();
  }

  [Theory]
  [InlineData(PieceReason.UnknownSource)] // a source younger than 177 days: blocked, PayNow holds none
  [InlineData(PieceReason.PayNowDisabled)]
  [InlineData(RemakeReasons.OtherCardMoneyFirst)] // card money: the customer needs "Back to card", not PayNow details
  [InlineData(Domain.Withdrawal.Pieces.PiecesProblem.AmountBelowMinimum)]
  [InlineData(Domain.Withdrawal.Pieces.PiecesProblem.AmountBelowFee)]
  [InlineData(RemakeReasons.NotWithdrawable)]
  [InlineData("a_reason_nobody_has_invented_yet")]
  public async Task Money_that_PayNow_cannot_pay_leaves_the_withdrawal_untouched_whatever_the_reason(string reason)
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, _) => NotPayNowable(PlanOf(100, 60, 0m, reason));
    var r = await Dry(h, A);
    r.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    r.Entries.Single().Reason.Should().Contain(reason).And.Contain("PayNow").And.Contain("nothing was changed");
    var applied = (await h.Service.Run([A], false, r.ConfirmToken, notifyCustomers: true)).SuccessOrDefault()!;
    applied.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    h.Log.Should().NotContain(l => l.StartsWith("cancel:") || l.StartsWith("create:"));
    h.Store[A].Principal.Status.Status.Should().Be(WithdrawStatus.Pending);
    h.Notices.Should().BeEmpty();
  }

  [Fact]
  public async Task The_PayNow_rail_flag_is_part_of_the_reviewed_plan()
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, _) => PlanOf(100, 60, 0m, PieceReason.TooOld);
    var token = (await Dry(h, A)).ConfirmToken;
    h.Quote = (w, _) => NotPayNowable(PlanOf(100, 60, 0m, PieceReason.TooOld));
    (await h.Service.Run([A], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
  }

  [Fact]
  public async Task A_wallet_with_an_open_late_settlement_is_not_cancelled_and_a_resume_of_it_is_failed_not_emailed()
  {
    var h = Make(W(A, amount: 100));
    h.LateSettlement = true;
    var dry = await Dry(h, A);
    dry.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Entries.Single().Reason.Should().Contain("late settlement").And.Contain("nothing was changed");
    (await h.Service.Run([A], false, dry.ConfirmToken, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    h.Log.Should().NotContain(l => l.StartsWith("cancel:") || l.StartsWith("create:"));

    var resumed = Make(W(B, WithdrawStatus.Cancel, amount: 100, note: WithdrawalRemakeService.Note));
    resumed.LateSettlement = true;
    var e = (await Apply(resumed, B)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Failed);
    e.Reason.Should().Contain("late settlement");
    resumed.Creates.Should().BeEmpty();
    resumed.Notices.Should().BeEmpty();
  }

  [Fact]
  public async Task A_resume_after_the_customer_used_the_money_is_refused_with_no_create_and_no_email()
  {
    var h = Make(W(A, WithdrawStatus.Cancel, amount: 40, note: WithdrawalRemakeService.Note));
    h.Moved = _ => "money of this withdrawal was used after the cancel";
    var dry = (await Dry(h, A)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().Contain("used after the cancel").And.Contain("by hand");
    var applied = (await h.Service.Run([A], false, (await Dry(h, A)).ConfirmToken, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.NotEligible);
    h.Creates.Should().BeEmpty();
    h.Notices.Should().BeEmpty();
    h.Claimed.Should().BeEmpty();
  }

  [Fact]
  public async Task A_resume_whose_wallet_moves_between_the_dry_run_and_the_apply_is_changed_and_nothing_is_created()
  {
    var h = Make(W(A, WithdrawStatus.Cancel, amount: 40, note: WithdrawalRemakeService.Note));
    var token = (await Dry(h, A)).ConfirmToken;
    h.Moved = _ => "the wallet has a newer withdrawal";
    // the plan the owner reviewed (a Resume) is no longer the plan: the whole request is refused
    (await h.Service.Run([A], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    h.Creates.Should().BeEmpty();
    h.Notices.Should().BeEmpty();
  }

  [Fact]
  public async Task A_cancel_this_tool_made_but_never_heard_back_is_reported_cancelled_not_remade_never_nothing_changed()
  {
    var h = Make(W(A, amount: 100));
    var token = (await Dry(h, A)).ConfirmToken;
    // another run (or this one, with its answer lost) commits the cancel with the tool's own note, then this cancel is refused
    h.BeforeCancel = id => h.Store[id] = W(id, WithdrawStatus.Cancel, amount: 100, note: WithdrawalRemakeService.Note);
    var e = (await h.Service.Run([A], false, token, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);
    e.Reason.Should().Contain("re-run").And.NotContain("nothing was changed");
    h.Creates.Should().BeEmpty("this run does not create: a re-run (with its own dry run) finishes it");
    h.Notices.Should().BeEmpty();

    // and the re-run finishes it, once
    h.BeforeCancel = null;
    (await Apply(h, A)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    h.Notices.Should().Equal(A);
  }

  [Fact]
  public async Task A_cancel_refused_because_another_run_already_finished_it_is_changed_and_points_at_the_new_withdrawal()
  {
    var h = Make(W(A, amount: 100));
    var token = (await Dry(h, A)).ConfirmToken;
    h.BeforeCancel = id =>
    {
      h.Store[id] = W(id, WithdrawStatus.Cancel, amount: 100, note: WithdrawalRemakeService.Note);
      h.Created[WithdrawalRemakeService.CardRequestId(id)] = W(Guid.NewGuid(), WithdrawStatus.Pending, 100, flow: WithdrawalFlow.Pieces, method: WithdrawalMethod.Pieces) with
      {
        Principal = W(Guid.NewGuid(), WithdrawStatus.Pending, 100, flow: WithdrawalFlow.Pieces, method: WithdrawalMethod.Pieces).Principal with { Legs = LegsOf(100) },
      };
    };
    var e = (await h.Service.Run([A], false, token, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Changed);
    e.Reason.Should().Contain("already re-made").And.Contain("this run changed nothing");
    e.NewWithdrawalId.Should().NotBeNull();
    h.Creates.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unverified_gateway_read_leaves_the_withdrawal_untouched_and_a_blocked_resume_is_failed_not_emailed()
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, _) => PlanOf(100, 100, 0m, false);
    (await Dry(h, A)).Entries.Single().Reason.Should().Contain("not verified");

    // already cancelled by the tool, then the gateway read is blocked: nothing is created or sent until it clears
    var resumed = Make(W(B, WithdrawStatus.Cancel, amount: 100, note: WithdrawalRemakeService.Note));
    resumed.Quote = (w, _) => PlanOf(100, 0, 0m, true, PieceReason.FundingUnverified);
    var e = (await Dry(resumed, B)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Failed);
    e.Reason.Should().Contain("blocked");
    resumed.Creates.Should().BeEmpty();
    resumed.Notices.Should().BeEmpty();
  }

  [Fact]
  public void The_endpoint_is_admin_only_and_a_dry_run_by_default()
  {
    var method = typeof(WithdrawalRemakeController).GetMethod(nameof(WithdrawalRemakeController.RemakeAsPieces))!;
    method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()!.Policy.Should().Be(App.StartUp.Registry.AuthPolicies.OnlyAdmin);
    method.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpPostAttribute>()!.Template.Should().Be("remake-as-pieces");
    new RemakeAsPiecesReq().DryRun.Should().BeTrue();
    // owner rule (2026-12-22): no customer email from a migration unless asked for
    new RemakeAsPiecesReq().NotifyCustomers.Should().BeFalse();
  }

  [Fact]
  public async Task The_remake_sends_no_email_by_default_and_only_an_explicit_notifyCustomers_sends_the_notice()
  {
    var quiet = Make(W(A, amount: 100));
    var token = (await Dry(quiet, A)).ConfirmToken;
    var applied = (await quiet.Service.Run([A], false, token)).SuccessOrDefault()!.Entries.Single();
    applied.Outcome.Should().NotBe(RemakeOutcome.Failed);
    applied.Email.Should().BeNull("no notice was attempted");
    applied.EmailError.Should().BeNull();
    quiet.Models.Should().BeEmpty();
    quiet.Claimed.Should().BeEmpty("no claim is burned either: a later, approved run can still send it");

    var loud = Make(W(A, amount: 100));
    var sent = (await Apply(loud, A)).Entries.Single();
    sent.Email.Should().Be(EmailSendOutcome.Sent);
    loud.Models.Should().ContainSingle();
  }

  [Fact]
  public async Task Apply_is_refused_while_pieces_are_off_but_dry_run_works()
  {
    var h = Make(W(A));
    h.Gate = false;
    var token = (await Dry(h, A)).ConfirmToken;
    (await h.Service.Run([A], false, token, notifyCustomers: true)).FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
    h.Log.Should().NotContain(l => l.StartsWith("cancel:"));
  }

  [Fact]
  public async Task A_request_over_fifty_ids_or_empty_is_refused()
  {
    var h = Make(W(A));
    (await h.Service.Run([], true, null)).FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
    (await h.Service.Run(Enumerable.Range(1, 51).Select(i => Guid.Parse($"00000000-0000-0000-0000-{i:D12}")).ToArray(), true, null))
      .FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
  }

  [Fact]
  public async Task Apply_cancels_then_creates_the_card_withdrawal_then_sends_one_notice_in_that_order()
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, real) => PlanOf(100, 100, 2m);
    var e = (await Apply(h, A)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Remade, e.Reason);
    e.NewWithdrawalId.Should().NotBeNull();
    e.Email.Should().Be(EmailSendOutcome.Sent);
    h.Log.Where(l => !l.StartsWith("quote:")).Should().Equal($"cancel:a:{WithdrawalRemakeService.Note}", "create:card:100.00");
    var (user, request) = h.Creates.Single();
    user.Should().Be("u1");
    request.Source.Should().Be("card");
    request.Amount.Should().Be(100);
    request.QuoteHash.Should().Be("quote-hash");
    request.PayNowFullName.Should().BeNull();
    request.ClientRequestId.Should().Be(WithdrawalRemakeService.CardRequestId(A));
    request.RemadeFrom.Should().Be(A);
    // the quote that goes into the create is a fresh read of the real (already cancelled) state
    h.Log.Should().Contain("quote:a:real:fresh");
    h.Store[A].Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    h.Store[A].Principal.Complete!.Note.Should().Be("Remade as a new withdrawal");
    h.Notices.Should().Equal(A);
    var model = h.Models.Single();
    model.Subject.Should().Be("BunnyBooker - Your withdrawal was upgraded");
    model.FirstLine.Should().Be("We've upgraded your withdrawal of SGD 100.00.");
    model.Lines()[0].Should().Be("We've upgraded your withdrawal of SGD 100.00.");
    // the new Pending withdrawal the customer sees in the app, not only the cancelled one
    model.NewWithdrawalId.Should().Be(h.Created.Values.Single().Principal.Id);
  }

  [Fact]
  public async Task Money_that_stays_in_the_wallet_is_remade_card_only_and_the_card_part_is_never_more_than_the_original()
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, _) => PlanOf(100, 60, 0m, PieceReason.PayNowDeposit);
    var e = (await Apply(h, A)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.RemadeCardOnly);
    e.Plan!.Remainder.Should().Be(40);
    h.Creates.Single().Request.Amount.Should().Be(60).And.BeLessThanOrEqualTo(100);
    var model = h.Models.Single();
    model.Lines().Should().Contain("SGD 40.00 is back in your wallet: add your PayNow name and mobile number to withdraw it.");
    model.Subject.Should().Be("BunnyBooker - Your withdrawal was upgraded");
    model.FirstLine.Should().Be("We've upgraded your withdrawal of SGD 100.00. Part of it goes back to your card and the rest is back in your wallet.");
    model.NewWithdrawalId.Should().Be(e.NewWithdrawalId).And.NotBeNull();
  }

  [Fact]
  public async Task Nothing_card_eligible_cancels_creates_nothing_and_still_sends_the_notice()
  {
    var h = Make(W(A, amount: 50));
    h.Quote = (w, _) => PlanOf(50, 0, 0m, PieceReason.PayNowDeposit);
    var e = (await Apply(h, A)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.WalletOnly);
    e.NewWithdrawalId.Should().BeNull();
    h.Creates.Should().BeEmpty();
    h.Store[A].Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    h.Notices.Should().Equal(A);
    var model = h.Models.Single();
    model.Subject.Should().Be("BunnyBooker - Your withdrawal was cancelled and the money is back in your wallet");
    model.FirstLine.Should().Be("We cancelled your withdrawal of SGD 50.00 and put the money back in your wallet. To get it out by PayNow, add your PayNow details and request a withdrawal again.");
    model.NewWithdrawalId.Should().BeNull();
    model.Lines().Should().Equal(model.FirstLine, "Add your PayNow name and mobile number, then request a withdrawal again.");
  }

  [Fact]
  public async Task If_the_create_fails_after_the_cancel_the_outcome_says_so_and_no_email_is_sent()
  {
    var h = Make(W(A));
    h.CreateFails = true;
    var e = (await Apply(h, A)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);
    e.Reason.Should().Contain("wallet_busy").And.Contain("back in the wallet");
    h.Store[A].Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    h.Notices.Should().BeEmpty();
    h.Claimed.Should().BeEmpty();
  }

  [Fact]
  public async Task If_the_card_part_moved_after_the_cancel_nothing_is_created_and_no_email_is_sent()
  {
    var h = Make(W(A, amount: 100));
    h.Quote = (w, real) => real ? PlanOf(100, 70) : PlanOf(100, 100);
    var e = (await Apply(h, A)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);
    e.Reason.Should().Contain("moved after the cancel");
    h.Creates.Should().BeEmpty();
    h.Notices.Should().BeEmpty();
  }

  [Fact]
  public async Task Re_running_after_a_failed_create_retries_the_same_request_id_and_then_emails_once()
  {
    var h = Make(W(A));
    h.CreateFails = true;
    (await Apply(h, A)).Entries.Single().Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);

    h.CreateFails = false;
    var again = (await Apply(h, A)).Entries.Single();
    again.Outcome.Should().Be(RemakeOutcome.Remade);
    h.Log.Count(l => l.StartsWith("cancel:")).Should().Be(1, "the cancel is skipped on the re-run");
    h.Creates.Select(c => c.Request.ClientRequestId).Distinct().Should().ContainSingle().Which.Should().Be(WithdrawalRemakeService.CardRequestId(A));
    h.Notices.Should().Equal(A);
  }

  [Fact]
  public async Task Re_running_a_finished_one_is_already_remade_and_never_emails_or_creates_again()
  {
    var h = Make(W(A));
    (await Apply(h, A)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    var createsBefore = h.Creates.Count;

    var dry = (await Dry(h, A)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    var second = (await Apply(h, A)).Entries.Single();
    second.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    second.NewWithdrawalId.Should().NotBeNull();
    second.Email.Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Creates.Should().HaveCount(createsBefore);
    h.Log.Count(l => l.StartsWith("cancel:")).Should().Be(1);
    h.Notices.Should().Equal(A);
  }

  [Fact]
  public async Task A_wallet_only_one_that_was_already_noticed_is_already_remade_and_stays_quiet()
  {
    var h = Make(W(A, amount: 50));
    h.Quote = (w, _) => PlanOf(50, 0);
    (await Apply(h, A)).Entries.Single().Outcome.Should().Be(RemakeOutcome.WalletOnly);
    var again = (await Apply(h, A)).Entries.Single();
    again.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    h.Notices.Should().Equal(A);
    h.Creates.Should().BeEmpty();
  }

  [Fact]
  public async Task A_quiet_wallet_only_remake_reaches_done_and_a_later_run_never_remakes_it_or_creates_a_card_withdrawal()
  {
    var h = Make(W(A, amount: 50));
    h.Quote = (w, _) => PlanOf(50, 0, 0m, PieceReason.PayNowDeposit);
    var token = (await Dry(h, A)).ConfirmToken;
    var first = (await h.Service.Run([A], false, token)).SuccessOrDefault()!.Entries.Single();
    first.Outcome.Should().Be(RemakeOutcome.WalletOnly);
    h.Notices.Should().BeEmpty("nobody was emailed");
    h.Claimed.Should().BeEmpty("and no notice claim was burned");
    h.Marked.Should().Equal(A);
    // later, the card part has become available: a plain re-run must NOT plan it again, create anything or email anyone
    h.Quote = (w, _) => PlanOf(50, 50, 0m);
    foreach (var notify in new[] { false, true })
    {
      var again = (await h.Service.Run([A], true, null, notifyCustomers: notify)).SuccessOrDefault()!.Entries.Single();
      again.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
      var token2 = (await h.Service.Run([A], true, null)).SuccessOrDefault()!.ConfirmToken;
      var applied = (await h.Service.Run([A], false, token2, notifyCustomers: notify)).SuccessOrDefault()!.Entries.Single();
      applied.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    }
    h.Creates.Should().BeEmpty("no card withdrawal is ever created for it");
    h.Notices.Should().BeEmpty();
  }

  [Fact]
  public async Task A_customer_who_cancels_between_the_plan_and_the_cancel_changes_nothing()
  {
    var h = Make(W(A));
    var token = (await Dry(h, A)).ConfirmToken;
    // the customer cancels in the very instant the tool calls cancel: the normal cancel refuses (not Pending any more)
    h.BeforeCancel = id => h.Store[id] = W(id, WithdrawStatus.Cancel, note: "customer changed their mind");
    var e = (await h.Service.Run([A], false, token, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Changed);
    h.Creates.Should().BeEmpty();
    h.Notices.Should().BeEmpty();
    h.Store[A].Principal.Complete!.Note.Should().Be("customer changed their mind");
  }

  [Fact]
  public async Task A_plan_that_moves_just_before_the_cancel_is_changed_and_nothing_is_cancelled()
  {
    var h = Make(W(A, amount: 100));
    var token = (await Dry(h, A)).ConfirmToken;
    var calls = 0;
    // the first plan (token check) is the reviewed one; the re-plan right before the cancel finds a different card part
    var reviewed = h.Quote;
    h.Quote = (w, real) => ++calls <= 1 ? reviewed(w, real) : PlanOf(100, 80);
    var e = (await h.Service.Run([A], false, token, notifyCustomers: true)).SuccessOrDefault()!.Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Changed);
    h.Log.Should().NotContain(l => l.StartsWith("cancel:"));
  }

  [Fact]
  public async Task The_notice_goes_to_the_current_address_and_is_skipped_without_one()
  {
    var h = Make(W(A), W(B, email: null));
    var r = await Apply(h, A, B);
    r.Entries.Single(e => e.WithdrawalId == A).Email.Should().Be(EmailSendOutcome.Sent);
    r.Entries.Single(e => e.WithdrawalId == B).Email.Should().Be(EmailSendOutcome.SkippedNoEmail);
    r.Entries.Should().OnlyContain(e => e.Outcome == RemakeOutcome.Remade, "no address does not stop the money");
  }

  [Fact]
  public async Task One_failing_withdrawal_does_not_stop_the_others()
  {
    var h = Make(W(A), W(B), W(C));
    var calls = 0;
    h.Quote = (w, real) => w.Principal.Id == B && real && ++calls > 0 ? throw new InvalidOperationException("quote down") : PlanOf(w.Principal.Record.Amount, w.Principal.Record.Amount);
    var r = (await Apply(h, A, B, C)).Entries.ToDictionary(e => e.WithdrawalId, e => e.Outcome);
    r[A].Should().Be(RemakeOutcome.Remade);
    r[B].Should().Be(RemakeOutcome.CancelledNotRemade);
    r[C].Should().Be(RemakeOutcome.Remade);
  }

  [Fact]
  public async Task The_plan_hash_ignores_nothing_the_owner_reviewed_and_everything_else()
  {
    var h = Make(W(A));
    var t1 = (await Dry(h, A)).ConfirmToken;
    var t2 = (await Dry(h, A)).ConfirmToken;
    t2.Should().Be(t1, "same state, same plan, same token within the same second");
    h.Time.Now = h.Time.Now.AddSeconds(5);
    h.Quote = (w, _) => PlanOf(w.Principal.Record.Amount, w.Principal.Record.Amount, 1m);
    (await Dry(h, A)).ConfirmToken.Should().NotBe(t1);
  }

  [Fact]
  public void The_customer_cancel_refuses_the_reserved_remake_note()
  {
    new CancelWithdrawalReqValidator().Validate(new CancelWithdrawalReq("Remade as a new withdrawal")).IsValid.Should().BeFalse();
    new CancelWithdrawalReqValidator().Validate(new CancelWithdrawalReq("  remade as a new withdrawal, please")).IsValid.Should().BeFalse();
    new CancelWithdrawalReqValidator().Validate(new CancelWithdrawalReq("changed my mind")).IsValid.Should().BeTrue();
  }

  [Fact]
  public void The_response_uses_snake_case_outcome_words()
  {
    var report = new RemakeReport { DryRun = true, ConfirmToken = "t", Entries = [new RemakeEntry { WithdrawalId = A, Outcome = RemakeOutcome.CancelledNotRemade }] };
    report.ToRes().Entries.Single().Outcome.Should().Be("cancelled_not_remade");
  }
}

public class RemadeTemplateFactAttribute : FactAttribute
{
  public RemadeTemplateFactAttribute()
  {
    if (typeof(App.StartUp.Email.EmailRenderer).Assembly.GetManifestResourceStream("App.Templates.Email.templates.withdrawal-remade.html") == null)
      Skip = "Email templates are not exported (run `task email:build`): withdrawal-remade";
  }
}

// The real template, rendered with the real engine, says what RemadeEmailModel.Lines() says.
public class WithdrawalRemadeEmailRenderTests
{
  private static readonly Guid NewId = Guid.Parse("11111111-2222-3333-4444-555555555555");

  private static async Task<(string Html, string Text)> Render(RemadeEmailModel model)
  {
    var html = (await new App.StartUp.Email.EmailRenderer(Microsoft.Extensions.Logging.Abstractions.NullLogger<App.StartUp.Email.EmailRenderer>.Instance).RenderEmail(
      App.Modules.Withdrawals.Data.WithdrawalEmailService.RemadeTemplate,
      new Dictionary<string, object?>
      {
        ["baseUrl"] = "https://bunnybooker.example", ["whatsappUrl"] = "https://wa.example", ["telegramUrl"] = "https://t.example",
        ["supportEmail"] = "help@example.invalid", ["userName"] = "jane", ["userEmail"] = "jane@example.invalid",
        ["withdrawalId"] = "00000000-0000-0000-0000-000000000001", ["amount"] = model.Amount,
        ["hasCardLegs"] = model.HasCardLegs,
        ["cardLegs"] = model.CardLegs.Select(c => new { label = c.Label, net = c.Net, gross = c.Gross, fee = c.Fee, hasFee = c.HasFee }).ToArray(),
        ["hasFee"] = model.HasFee, ["fee"] = model.Fee, ["hasRemainder"] = model.HasRemainder, ["remainder"] = model.Remainder,
        ["refundTime"] = RemadeEmailModel.CardRefundTime,
        ["walletOnly"] = model.WalletOnly, ["title"] = model.Title, ["firstLine"] = model.FirstLine,
        ["newWithdrawalId"] = model.NewWithdrawalId,
      })).SuccessOrDefault()!;
    var text = System.Text.RegularExpressions.Regex.Replace(
      System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ");
    return (html, text);
  }

  private static readonly DateTime T0 = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

  [RemadeTemplateFact]
  public async Task Card_legs_fee_and_money_in_the_wallet_are_all_in_the_email_with_a_button_to_withdrawals()
  {
    var (html, text) = await Render(RemadeEmailModel.From(100m,
      [new RemakeLeg("visa", "4242", null, 40m, 1m, 39m, T0, false), new RemakeLeg("mastercard", "5555", null, 20m, 0.5m, 19.5m, T0, false)], 40m, NewId));
    text.Should().Contain("We've upgraded your withdrawal of SGD 100.00. Part of it goes back to your card and the rest is back in your wallet.")
      .And.Contain("You do not need to do anything for the card part.")
      .And.Contain("SGD 39.00 goes back to Visa •••• 4242")
      .And.Contain("(SGD 40.00 less a SGD 1.00 withdrawal fee)")
      .And.Contain("SGD 19.50 goes back to Mastercard •••• 5555")
      .And.Contain("Withdrawal fee in total: SGD 1.50")
      .And.Contain("Card refunds can take up to 10 days.")
      .And.Contain("SGD 40.00 is back in your wallet: add your PayNow name and mobile number to withdraw it.")
      .And.Contain("Cancelled withdrawal ID: 00000000-0000-0000-0000-000000000001")
      .And.Contain($"New withdrawal ID: {NewId}").And.Contain("We've upgraded your withdrawal, jane");
    html.Should().Contain("<title>Your withdrawal was upgraded</title>").And.Contain("https://bunnybooker.example/withdrawals\"");
    html.Should().NotContain("{{");
  }

  [RemadeTemplateFact]
  public async Task A_wallet_only_notice_has_no_card_lines_and_a_card_only_notice_has_no_wallet_line()
  {
    var (walletHtml, walletOnly) = await Render(RemadeEmailModel.From(25m, [], 25m, null));
    walletOnly.Should().Contain("We cancelled your withdrawal, jane")
      .And.Contain("We cancelled your withdrawal of SGD 25.00 and put the money back in your wallet. To get it out by PayNow, add your PayNow details and request a withdrawal again.")
      .And.Contain("Add your PayNow name and mobile number, then request a withdrawal again.")
      .And.Contain("Cancelled withdrawal ID: 00000000-0000-0000-0000-000000000001")
      .And.NotContain("upgraded").And.NotContain("New withdrawal ID")
      .And.NotContain("goes back to").And.NotContain("Card refunds can take").And.NotContain("do not need to do anything");
    walletHtml.Should().Contain("<title>Your withdrawal was cancelled and the money is back in your wallet</title>")
      .And.Contain("https://bunnybooker.example/withdrawals\"").And.NotContain("{{");
    var (html, cardOnly) = await Render(RemadeEmailModel.From(25m, [new RemakeLeg("visa", "4242", "googlepay", 25m, 0m, 25m, T0, false)], 0m, NewId));
    cardOnly.Should().Contain("SGD 25.00 goes back to Visa via Google Pay").And.Contain("Card refunds can take up to 10 days.")
      .And.Contain($"New withdrawal ID: {NewId}")
      .And.NotContain("is back in your wallet").And.NotContain("withdrawal fee");
    html.Should().NotContain("/withdrawals\"");
    html.Should().NotContain("{{");
  }
}
