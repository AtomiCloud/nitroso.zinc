using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using WalletAggregate = Domain.Wallet.Wallet;

namespace Domain.Withdrawal;

public class WithdrawalService(
  IWithdrawalRepository repo,
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepository,
  ITransactionGenerator generator,
  IWithdrawalStorage withdrawalStorage,
  ITransactionManager transactionManager,
  IFeeCalculator feeCalculator,
  IPayoutGateway payoutGateway,
  IWithdrawalRefundRepository refundRepo,
  IRefundGateway refundGateway,
  IWithdrawalSettingsRepository settingsRepo,
  IPayNowRoomReader roomReader,
  IWithdrawalSettlementEffects? settlementEffects = null,
  IWithdrawalPayoutLock? payoutLock = null,
  IWithdrawalLegService? legService = null,
  Domain.Withdrawal.Pieces.IWithdrawalPiecesConfig? piecesConfig = null,
  Domain.Payment.IFundingLossRepository? fundingLoss = null,
  Domain.Audit.IAdminAuditLog? audit = null,
  ICardRefundRefusalRepository? refusals = null,
  IWithdrawalCardRefusalNotifier? refusalNotifier = null,
  Domain.Withdrawal.Pieces.IWalletPiecesFallback? piecesFallback = null
) : IWithdrawalService
{
  // Review #3: a wallet with an unresolved refund / dispute zinc did not make on its deposits is frozen: no
  // legacy withdrawal is created or approved for it until an admin resolves the loss.
  private async Task<Exception?> Frozen(Guid walletId)
  {
    if (fundingLoss == null) return null;
    var frozen = await fundingLoss.IsWalletFrozen(walletId);
    if (frozen.IsFailure()) return frozen.FailureOrDefault();
    return frozen.Get()
      ? new WithdrawalPiecesException(Domain.Withdrawal.Pieces.PieceReason.FundingFrozen, 409,
        "A refund or dispute zinc did not make is recorded on this wallet's funding. An admin must resolve it before money can leave.")
      : null;
  }

  private const int DefaultRefundWindowDays = IWithdrawalService.DefaultRefundWindowDays;

  public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<Withdrawal?>> Get(Guid id, string? userId)
  {
    return repo.Get(id, userId);
  }

  public Task<Result<decimal>> RefundablePool(
    string userId,
    int refundWindowDays = DefaultRefundWindowDays
  )
  {
    return walletRepo
      .GetByUserId(userId)
      .NullToError(userId)
      .ThenAwait(w => this.ComputePool(w.Principal.Id, refundWindowDays))
      .Then(pool => pool.Sum(x => x.Refundable), Errors.MapNone);
  }

  // "refundRejectedByCard": money a card refused (CardRefundRefusal) that is
  // back in the wallet and not yet carried by a PayNow withdrawal, capped at
  // what the wallet can spend now. PayNow may carry up to this much even under
  // PayNowMode.FallbackOnly (GuardMethodPolicy).
  public Task<Result<decimal>> RefundRejectedByCard(string userId) =>
    walletRepo
      .GetByUserId(userId)
      .NullToError(userId)
      .ThenAwait(w => this.RefusalAllowance(w));

  private async Task<Result<List<CardRefundRefusal>>> Refusals(Guid walletId) =>
    refusals == null ? new List<CardRefundRefusal>() : await refusals.ListByWallet(walletId);

  private async Task<Result<decimal>> RefusalAllowance(WalletAggregate w)
  {
    if (refusals == null)
      return 0m;
    var listed = await refusals.ListByWallet(w.Principal.Id);
    if (listed.IsFailure())
      return listed.FailureOrDefault();
    var facts = listed.SuccessOrDefault();
    if (facts.Count == 0)
      return 0m;
    var shares = await refusals.AllowanceShares(w.Principal.Id);
    if (shares.IsFailure())
      return shares.FailureOrDefault();
    // every Usable move since shortly before the first refusal was proven
    // (an auto-return's ledger row lands just after its proof)
    var moves = await refusals.ListUsableMoves(w.Principal.Id, facts.Min(f => f.ProvenAt).AddHours(-1));
    if (moves.IsFailure())
      return moves.FailureOrDefault();
    return CardRefundRefusalRules.Allowance(w.Principal.Record.Usable, facts, moves.SuccessOrDefault(), shares.SuccessOrDefault());
  }

  public Task<Result<WithdrawalPrincipal>> Create(
    string userId,
    WithdrawalRecord record,
    int refundWindowDays = DefaultRefundWindowDays
  )
  {
    // D1: with pieces ON the classic form is refused, except for a wallet whose pieces cannot be built
    // exactly (IWalletPiecesFallback, checked below once the wallet is loaded): that customer keeps
    // withdrawing the old way and the withdrawal is flagged for admins (audit withdrawal.pieces_fallback)
    var piecesOn = piecesConfig?.Enabled == true;
    if (record.Method == WithdrawalMethod.Pieces || (piecesOn && piecesFallback == null))
      return Task.FromResult<Result<WithdrawalPrincipal>>(FlowUpgraded());
    // whole cents, > 0, not absurdly large (abuse review #16): refused BEFORE anything is read or
    // reserved. The minimum withdrawal (#10) is checked below, once the wallet is loaded, because
    // the whole usable balance may be withdrawn even when it is under the minimum
    var amountCheck = Pieces.WithdrawalSources.CheckAmount(record.Amount);
    if (amountCheck.IsFailure())
      return Task.FromResult<Result<WithdrawalPrincipal>>(amountCheck.FailureOrDefault()!);
    // PayNow pays a named account holder: the customer must give the payee's
    // full legal name up front (stored, then used at approval unless an admin
    // overrides it). Card refunds return to the funding cards, so any name is
    // ignored there.
    if (record.Method == WithdrawalMethod.PayNow)
    {
      var name = PayNowTransferFields.NormalizePayeeName(record.PayeeName);
      if (name is null)
        return Task.FromResult((Result<WithdrawalPrincipal>)PayeeNameException.RequiredOnRequest());
      if (!PayNowTransferFields.ValidCustomerPayeeName(name))
        return Task.FromResult((Result<WithdrawalPrincipal>)PayeeNameException.InvalidOnRequest());
      record = record with { PayeeName = name };
    }
    else
      record = record with { PayeeName = null };

    var withdrawalId = Guid.NewGuid();
    // how much of this PayNow withdrawal the card-refusal allowance carries
    // (decided by GuardMethodPolicy inside this transaction, before the reserve
    // moves; the reserve write on the wallet row serializes concurrent creates)
    var refusalShare = 0m;
    return transactionManager.Start(
      () =>
        walletRepo
          .GetByUserId(userId)
          .NullToError(userId)
          .ThenAwait(async Task<Result<WalletAggregate>> (w) =>
          {
            if (!piecesOn) return w;
            var allowed = await piecesFallback!.LegacyWithdrawalAllowed(w.Principal.Id);
            if (allowed.IsFailure()) return allowed.FailureOrDefault()!;
            return allowed.Get() ? w : FlowUpgraded();
          })
          // at least the minimum withdrawal (abuse review #10), unless this is the wallet's WHOLE
          // usable balance (a leftover under the minimum is never stranded). Still BEFORE the
          // reserve moves, so a refused request locks nothing
          .ThenAwait(w =>
          {
            var min = Pieces.WithdrawalSources.CheckAmount(
              record.Amount,
              piecesConfig?.MinWithdrawalAmount ?? Pieces.WithdrawalSources.DefaultMinimum,
              w.Principal.Record.Usable
            );
            return Task.FromResult<Result<WalletAggregate>>(min.IsFailure() ? min.FailureOrDefault()! : w);
          })
          .ThenAwait(async w => (await this.Frozen(w.Principal.Id)) is { } frozen ? (Result<WalletAggregate>)frozen : (Result<WalletAggregate>)w)
          // method policy: the admin-configured withdrawal settings decide
          // which rails accept NEW withdrawals right now (existing
          // withdrawals are unaffected — approve/webhooks run regardless)
          .ThenAwait(async Task<Result<WalletAggregate>> (w) =>
          {
            var policy = await this.GuardMethodPolicy(w, record, refundWindowDays);
            if (policy.IsFailure())
              return (Result<WalletAggregate>)policy.FailureOrDefault();
            refusalShare = policy.SuccessOrDefault();
            return w;
          })
          // a card-refund withdrawal is only accepted when the refundable
          // pool covers the net amount — checked BEFORE the reserve moves so
          // a hopeless request never locks the user's funds. The pool is
          // re-checked at approval; this uses the fee rate current now.
          .ThenAwait(async w =>
          {
            if (record.Method != WithdrawalMethod.CardRefund)
              return (Result<WalletAggregate>)w;
            var feeR = await feeCalculator.Compute(FeeType.Withdrawal, record.Amount);
            if (feeR.IsFailure())
              return (Result<WalletAggregate>)feeR.FailureOrDefault();
            var net = record.Amount - feeR.SuccessOrDefault();
            var poolR = await this.ComputePool(w.Principal.Id, refundWindowDays);
            if (poolR.IsFailure())
              return (Result<WalletAggregate>)poolR.FailureOrDefault();
            var pool = poolR.SuccessOrDefault().Sum(x => x.Refundable);
            if (pool < net)
              return (Result<WalletAggregate>)
                new InsufficientRefundablePoolException(
                  $"The refundable pool (SGD {pool:0.00}) does not cover the net withdrawal amount (SGD {net:0.00})",
                  net,
                  pool
                );
            return (Result<WalletAggregate>)w;
          })
          // promotional credit is never withdrawable, on either rail
          .ThenAwait(w => this.GuardLegacyPromoCreate(w, record.Amount))
          // Reserve under the wallet lock before inserting the withdrawal FK.
          // Preallocating its identity avoids KEY SHARE lock-upgrade deadlocks.
          .ThenAwait(w =>
          {
            var ledger = generator.CreateWithdrawalRequest(record) with { WithdrawalId = withdrawalId };
            return walletRepo.PrepareWithdraw(w.Principal.Id, record.Amount, new WalletMutation(ledger))
              .NullToError(w.Principal.Id.ToString())
              .ThenAwait(_ => transactionRepository.Create(w.Principal.Id, ledger))
              .ThenAwait(t => repo.Create(w.Principal.Id, record, withdrawalId)
                // an admin creating a withdrawal FOR a user reserves that user's money (and may name the
                // payee): audited; the owner requesting their own is self-service
                .ThenAwait(p => audit.Pass(p, new AdminAuditEntry
                {
                  Type = AdminAuditTypes.WithdrawalCreateForUser, Outcome = "created", WithdrawalId = withdrawalId,
                  WalletId = w.Principal.Id, UserId = w.Principal.UserId, Amount = record.Amount, LedgerTransactionId = t.Id,
                  StaffOnly = true, SelfServiceUserId = w.Principal.UserId,
                  Details = new Dictionary<string, string?> { ["method"] = record.Method.ToString(), ["flow"] = WithdrawalFlow.Legacy.ToString() },
                  Beneficiaries = record.Method == WithdrawalMethod.PayNow ? [new PayNowBeneficiary(record.PayeeName, record.PayNowNumber)] : [],
                }))
                // D1: a classic withdrawal made while pieces are ON (the wallet's pieces could not be built):
                // always recorded, whoever made it, so admins see every fallback in the audit trail
                .ThenAwait(p => !piecesOn ? Task.FromResult<Result<WithdrawalPrincipal>>(p) : audit.Pass(p, new AdminAuditEntry
                {
                  Type = AdminAuditTypes.WithdrawalPiecesFallback, Outcome = "created", WithdrawalId = withdrawalId,
                  WalletId = w.Principal.Id, UserId = w.Principal.UserId, Amount = record.Amount, LedgerTransactionId = t.Id,
                  Direction = AdminAuditDirections.None,
                  Details = new Dictionary<string, string?> { ["method"] = record.Method.ToString(), ["flow"] = WithdrawalFlow.Legacy.ToString() },
                })))
              .ThenAwait(async Task<Result<WithdrawalPrincipal>> (created) =>
              {
                if (refusalShare <= 0m || refusals == null)
                  return (Result<WithdrawalPrincipal>)created;
                var stamped = await refusals.ConsumeAllowance(created.Id, refusalShare);
                return stamped.IsFailure() ? stamped.FailureOrDefault() : created;
              });
          })
    );
  }

  private static WithdrawalPiecesException FlowUpgraded() =>
    new("withdrawal_flow_upgraded", 400, "Choose where the money should go and request a quote.");

  // A legacy reserve has no per-piece provenance: LegacyPromoRule keeps every
  // legacy withdrawal reserve of the wallet inside its non-promotional money.
  private async Task<Result<WalletAggregate>> GuardLegacyPromoCreate(WalletAggregate w, decimal amount)
  {
    var fundingR = await repo.LegacyFunding(w.Principal.Id, null);
    if (fundingR.IsFailure())
      return fundingR.FailureOrDefault();
    var funding = fundingR.SuccessOrDefault()!;
    if (LegacyPromoRule.CanCreate(funding, amount))
      return w;
    var max = LegacyPromoRule.MaxNewReserve(funding);
    return new InvalidWithdrawalOperationException(
      $"Promotional credit (SGD {funding.Promotional:0.00}) cannot be withdrawn — at most SGD {Math.Floor(max * 100) / 100:0.00} of this balance can be withdrawn",
      WithdrawStatus.Pending,
      WithdrawalOperations.Create
    );
  }

  // One outbound send / money decision per legacy withdrawal at a time, across
  // replicas (a PostgreSQL advisory lock, the same one the pieces flow and the
  // payout failure path use). Held OUTSIDE the money transactions; every
  // follow-up that takes it again (RecordPayoutProgress on a failure,
  // FailPayout) runs only after it is released.
  private async Task<IAsyncDisposable?> SendLock(Guid id) =>
    payoutLock == null ? null : await payoutLock.Lock(id);

  // Method policy for NEW withdrawals, from the admin-configured settings
  // (defaults when never configured): CardRefund requires the rail to be
  // enabled; PayNow is accepted when Enabled, or under FallbackOnly only up
  // to the money the card rail cannot take (LegacyPayNowRoom: computed only when
  // FallbackOnly makes it relevant). Rejections are
  // distinguishable invalid-operation errors so the UI can explain why.
  // Returns how much of a PayNow withdrawal the card-refusal allowance
  // carries (0 for card refunds): any PayNow withdrawal uses the allowance
  // first, so refused money is never PayNow-able twice.
  private async Task<Result<decimal>> GuardMethodPolicy(
    WalletAggregate w,
    WithdrawalRecord record,
    int refundWindowDays
  )
  {
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault();
    var settings = settingsR.SuccessOrDefault()?.Record ?? WithdrawalSettingsRecord.Default;

    if (record.Method == WithdrawalMethod.CardRefund)
    {
      if (!settings.CardRefundEnabled)
        return new InvalidWithdrawalOperationException(
          "Card-refund withdrawals are currently disabled — use PayNow instead",
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
      return 0m;
    }

    var allowanceR = await this.RefusalAllowance(w);
    if (allowanceR.IsFailure())
      return allowanceR.FailureOrDefault();
    var allowance = allowanceR.SuccessOrDefault();
    var share = CardRefundRefusalRules.Consumed(record.Amount, allowance);

    switch (settings.PayNowMode)
    {
      case PayNowMode.Enabled:
        return share;
      case PayNowMode.Disabled:
        return new InvalidWithdrawalOperationException(
          "PayNow withdrawals are currently disabled — use a card refund instead",
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
      default:
        // FallbackOnly: PayNow only carries what the card rail cannot cover —
        // and, always, money a card already refused (owner ruling), up to the
        // allowance; no other card money is unlocked by it
        if (record.Amount <= allowance)
          return share;
        var roomR = await this.PayNowRoom(w.Principal.Id, refundWindowDays, null, 0m);
        if (roomR.IsFailure())
          return roomR.FailureOrDefault();
        var room = roomR.SuccessOrDefault();
        // PayNow may carry only the money the cards cannot take (refused money is part of that room: the pool
        // no longer holds it); no other card money is unlocked by a small non-card top-up
        if (LegacyPayNowRoom.Fits(record.Amount, room.Room))
          return share;
        return new InvalidWithdrawalOperationException(
          PayNowRoomMessage(room, allowance, forApprove: false),
          WithdrawStatus.Pending,
          WithdrawalOperations.Create
        );
    }
  }

  // What a classic PayNow withdrawal may take under FallbackOnly (see LegacyPayNowRoom for the arithmetic).
  // CardPart: what the cards can still take of the wallet's money (never more than it holds); Unconfirmed: money
  // whose payment method is not confirmed yet (it may be card money, so it cannot go by PayNow yet).
  // Pool: the refundable card pool of the same read (what GET refundable shows), so one call serves both numbers
  private record PayNowRoomInfo(decimal Room, decimal CardPart, decimal Unconfirmed, decimal Cash, decimal Pool);

  private static string PayNowRoomMessage(PayNowRoomInfo room, decimal allowance, bool forApprove)
  {
    var up = Math.Floor(room.Room * 100) / 100;
    var text = forApprove
      ? $"PayNow can no longer carry this amount: only SGD {up:0.00} of this wallet is money card refunds cannot take. Card refunds can still take SGD {room.CardPart:0.00} of it."
      : $"PayNow can carry up to SGD {up:0.00} of this wallet (the money card refunds cannot take). Card refunds can still take SGD {room.CardPart:0.00} of it.";
    if (room.Unconfirmed > 0m)
      text += $" SGD {room.Unconfirmed:0.00} comes from top-ups whose payment method is not confirmed yet: it may be card money, so it cannot go by PayNow yet.";
    if (forApprove)
      return text + " The money stays reserved; reject the withdrawal to release it";
    return allowance > 0m
      ? text + $" PayNow is also available for up to SGD {Math.Floor(allowance * 100) / 100:0.00} of card refunds that could not be completed — use a card refund for the rest"
      : text + " PayNow is available only as a fallback when card refunds cannot cover the withdrawal";
  }

  private TimeSpan CardRailWindow => new Pieces.PieceSettings
  {
    CardRefundMaxAgeDays = piecesConfig?.CardRefundMaxAgeDays ?? new Pieces.PieceSettings().CardRefundMaxAgeDays,
    CardRefundSafetyDays = piecesConfig?.CardRefundSafetyDays ?? new Pieces.PieceSettings().CardRefundSafetyDays,
  }.CardRailWindow;

  // The room of a wallet. Order matters: the slow gateway reads (the pool) come first and OUTSIDE any snapshot; then the
  // funding, the open card refunds and the held unknown money are read together in one RepeatableRead snapshot
  // (IPayNowRoomReader), so they describe one instant. `addBack` is the amount of the PayNow withdrawal being
  // approved: its own reserve is out of the usable money.
  private async Task<Result<PayNowRoomInfo>> PayNowRoom(Guid walletId, int refundWindowDays, Guid? withdrawalId, decimal addBack)
  {
    var now = DateTime.UtcNow;
    var cardWindow = this.CardRailWindow;
    // one payments read serves both windows: the refund window can be shorter than the card rail (configurable)
    var widest = refundWindowDays > cardWindow.TotalDays ? TimeSpan.FromDays(refundWindowDays) : cardWindow;
    var paymentsR = await refundRepo.ListFundingPayments(walletId, now - widest);
    if (paymentsR.IsFailure())
      return paymentsR.FailureOrDefault();
    var payments = paymentsR.SuccessOrDefault();
    var poolR = await this.ComputePool(walletId, refundWindowDays, default,
      payments.Where(p => p.CreatedAt >= now.AddDays(-refundWindowDays)).ToList());
    if (poolR.IsFailure())
      return poolR.FailureOrDefault();
    var pooled = poolR.SuccessOrDefault().ToList();
    var pool = pooled.Sum(x => x.Refundable);
    // The card payments INSIDE THE REFUND WINDOW, not only the ones with money left in the pool: a card refund that
    // emptied an older top-up took that top-up's share of its fee with it, so that share must be subtracted too
    // (third review F1). The fee is then subtracted once in full for refunds whose top-ups are all in the window.
    var windowCardIds = payments
      .Where(p => p.CreatedAt >= now.AddDays(-refundWindowDays) && Pieces.WithdrawalSources.IsCardRefundable(p.Method))
      .Select(p => p.PaymentId).ToHashSet();

    var readR = await roomReader.Read(walletId, withdrawalId, cardWindow, now);
    if (readR.IsFailure())
      return readR.FailureOrDefault();
    var (funding, candidates, unknownHeld) = readR.SuccessOrDefault()!;

    // F2 (third review): list the payments AGAIN after the snapshot. A card top-up credited during the gateway reads is in
    // the wallet money just read but not in the pool, so it would count as PayNow-able money. Its captured amount joins
    // the pool (nothing of it can have been refunded yet); the unknown-method fallback below uses the fresh list too.
    var freshR = await refundRepo.ListFundingPayments(walletId, now - widest);
    if (freshR.IsFailure())
      return freshR.FailureOrDefault();
    var seen = payments.Select(p => p.PaymentId).ToHashSet();
    var arrived = freshR.SuccessOrDefault().Where(p => !seen.Contains(p.PaymentId)).ToList();
    var arrivedCards = arrived
      .Where(p => p.CreatedAt >= now.AddDays(-refundWindowDays) && Pieces.WithdrawalSources.IsCardRefundable(p.Method))
      .ToList();
    pool += arrivedCards.Sum(p => p.CapturedAmount);
    foreach (var p in arrivedCards)
      windowCardIds.Add(p.PaymentId);
    payments = [.. payments, .. arrived];

    // Unknown-method money (no / unrecognised method) younger than the card rail may be card money, so it is not
    // PayNow-able yet. Only money STILL HELD counts (M2 of the #145 review): top-ups already spent or paid out must not
    // block real PayNow money, as in the pieces engine, which blocks only unknown money still in the wallet. The held
    // amount comes from the ledger replay; when the replay cannot be trusted it falls back to the captured amount of
    // those payments (the conservative bound).
    var young = unknownHeld ?? payments
      .Where(p => Pieces.WithdrawalSources.PaymentSourceOf(p.Method) == Pieces.WithdrawalSources.PaymentSourceUnknown
        && now < p.CreatedAt + cardWindow)
      .Sum(p => p.CapturedAmount);

    // Card money that has left the wallet but is still counted by the pool (N2 of the second #145 review: the fee
    // stays behind as phantom card capacity otherwise, and a customer who empties a mixed wallet gets a fair PayNow
    // refused at approve):
    //  - open card refunds (Pending / Processing / RequireManualIntervention): their GROSS amount already left the usable
    //    money, the pool has not shrunk by it yet; fragments already attached are out of the pool, so only the rest counts
    //    (net still to be planned PLUS the fee, which is paid with that card money too)
    //  - finished card refunds inside the refund window: the pool shrank by their net, but their fee was paid with card
    //    money that is gone, so the fee is no capacity either
    var cardRefundHeld = 0m;
    var windowStart = now.AddDays(-refundWindowDays);
    foreach (var c in candidates.Where(c => c.Method == WithdrawalMethod.CardRefund))
    {
      if (c.Status is WithdrawStatus.Pending or WithdrawStatus.Processing or WithdrawStatus.RequireManualIntervention)
      {
        // no fragment yet: the whole gross will be drawn from the current pool. With fragments: the net still to be planned
        // is drawn from the pool, but the fee (still part of Amount - Attached) belongs to the payments of the fragments
        if (c.FragmentsByPayment.Count == 0)
          cardRefundHeld += Math.Max(0m, c.Amount - c.AttachedRefundTotal);
        else
          cardRefundHeld += Math.Max(0m, c.Amount - Math.Max(0m, c.Fee ?? 0m) - c.AttachedRefundTotal) + FeeOnWindowPayments(c, windowCardIds);
      }
      else if (c.Status == WithdrawStatus.Completed && (c.CompletedAt ?? c.CreatedAt) >= windowStart)
        cardRefundHeld += FeeOnWindowPayments(c, windowCardIds);
    }

    var cash = LegacyPromoRule.MaxNewReserve(funding) + addBack;
    var capacity = LegacyPayNowRoom.CardCapacity(pool, cardRefundHeld, young);
    var cardPart = Math.Min(Math.Max(0m, pool - cardRefundHeld), cash);
    var unconfirmed = Math.Min(Math.Max(0m, young), Math.Max(0m, cash - cardPart));
    return new PayNowRoomInfo(LegacyPayNowRoom.Room(cash, capacity), cardPart, unconfirmed, cash, pool);
  }

  // GET Withdrawal/refundable/{userId}: the exact room a classic PayNow request is checked against at create.
  // Enabled: the usable money that is not promotional credit. Disabled: 0. FallbackOnly: LegacyPayNowRoom.
  public async Task<Result<decimal>> PayNowRoom(string userId, int refundWindowDays = DefaultRefundWindowDays)
  {
    var walletR = await walletRepo.GetByUserId(userId).NullToError(userId);
    if (walletR.IsFailure())
      return walletR.FailureOrDefault();
    var w = walletR.SuccessOrDefault()!;
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault();
    var mode = (settingsR.SuccessOrDefault()?.Record ?? WithdrawalSettingsRecord.Default).PayNowMode;
    if (mode == PayNowMode.Disabled)
      return 0m;
    if (mode == PayNowMode.Enabled)
    {
      var fundingR = await repo.LegacyFunding(w.Principal.Id, null);
      if (fundingR.IsFailure())
        return fundingR.FailureOrDefault();
      return LegacyPromoRule.MaxNewReserve(fundingR.SuccessOrDefault()!);
    }
    var roomR = await this.PayNowRoom(w.Principal.Id, refundWindowDays, null, 0m);
    if (roomR.IsFailure())
      return roomR.FailureOrDefault();
    return roomR.SuccessOrDefault().Room;
  }

  // The part of a card refund's fee that belongs to card payments inside the refund window (even ones the refund emptied: the
  // fee sits on the last top-up as phantom capacity either way). A payment that aged out of the window is not in the pool, so its
  // fee must not shrink the capacity of newer card payments. Pro rata to what the fragments took from each payment; a refund with no fragment
  // on record has no known source, so it counts nothing (the safe direction: the room stays smaller).
  private static decimal FeeOnWindowPayments(WithdrawalCandidate c, HashSet<Guid> windowIds)
  {
    var fee = Math.Max(0m, c.Fee ?? 0m);
    var total = c.FragmentsByPayment.Sum(f => f.Amount);
    if (fee == 0m || total <= 0m)
      return 0m;
    return fee * c.FragmentsByPayment.Where(f => windowIds.Contains(f.PaymentId)).Sum(f => f.Amount) / total;
  }

  // GET Withdrawal/refundable/{userId}: the pool and the PayNow room from ONE computation (the pool reads the gateway
  // once per card top-up, so asking for both separately doubled the Airwallex calls), both describing the same moment.
  public async Task<Result<RefundableOverview>> RefundableOverview(string userId, int refundWindowDays = DefaultRefundWindowDays)
  {
    var walletR = await walletRepo.GetByUserId(userId).NullToError(userId);
    if (walletR.IsFailure())
      return walletR.FailureOrDefault();
    var w = walletR.SuccessOrDefault()!;
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault();
    var mode = (settingsR.SuccessOrDefault()?.Record ?? WithdrawalSettingsRecord.Default).PayNowMode;
    if (mode == PayNowMode.FallbackOnly)
    {
      var roomR = await this.PayNowRoom(w.Principal.Id, refundWindowDays, null, 0m);
      if (roomR.IsFailure())
        return roomR.FailureOrDefault();
      var info = roomR.SuccessOrDefault();
      return new RefundableOverview(info.Pool, info.Room);
    }
    var poolR = await this.ComputePool(w.Principal.Id, refundWindowDays);
    if (poolR.IsFailure())
      return poolR.FailureOrDefault();
    var pool = poolR.SuccessOrDefault().Sum(x => x.Refundable);
    if (mode == PayNowMode.Disabled)
      return new RefundableOverview(pool, 0m);
    var fundingR = await repo.LegacyFunding(w.Principal.Id, null);
    if (fundingR.IsFailure())
      return fundingR.FailureOrDefault();
    return new RefundableOverview(pool, LegacyPromoRule.MaxNewReserve(fundingR.SuccessOrDefault()!));
  }

  // Approve of a classic PayNow withdrawal (first send only; a re-drive resends an approved payout): under
  // FallbackOnly the rule of create must still hold, or nothing is claimed or sent. The money stays reserved and the
  // withdrawal stays Pending, so an admin can reject it (releasing the reserve) or reconsider once the card refunds
  // ahead of it are done. Enabled / Disabled are not looked at here (unchanged). Like create, money a card already
  // refused passes: this withdrawal's stamped allowance share covers it.
  private async Task<Result<bool>> GuardLegacyPayNowApprove(Guid id, int refundWindowDays)
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var w = read.SuccessOrDefault()!;
    var p = w.Principal;
    if (p.Flow != WithdrawalFlow.Legacy || p.Record.Method != WithdrawalMethod.PayNow || p.Status.Status != WithdrawStatus.Pending)
      return true;
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault();
    if ((settingsR.SuccessOrDefault()?.Record ?? WithdrawalSettingsRecord.Default).PayNowMode != PayNowMode.FallbackOnly)
      return true;
    if (refusals != null)
    {
      var sharesR = await refusals.AllowanceShares(w.Wallet.Id);
      if (sharesR.IsFailure())
        return sharesR.FailureOrDefault();
      if (sharesR.SuccessOrDefault().TryGetValue(id, out var share) && share >= p.Record.Amount)
        return true;
    }
    var roomR = await this.PayNowRoom(w.Wallet.Id, refundWindowDays, id, p.Record.Amount);
    if (roomR.IsFailure())
      return roomR.FailureOrDefault();
    var room = roomR.SuccessOrDefault();
    if (LegacyPayNowRoom.Fits(p.Record.Amount, room.Room))
      return true;
    return new InvalidWithdrawalOperationException(
      PayNowRoomMessage(room, 0m, forApprove: true),
      p.Status.Status,
      WithdrawalOperations.Approve
    );
  }

  // The wallet's refundable pool: captured Airwallex CARD payments (card / Google Pay /
  // Apple Pay; never PayNow or an unknown method) inside the
  // window, oldest first, each minus what has already gone back to that card
  // — the gateway's own refund record (which includes refunds an admin issued
  // by hand on the dashboard) plus any active zinc fragment the gateway does
  // not list yet; see RefundPool for the no-double-count rule. Only Failed
  // fragments and failed gateway refunds release their claim on the intent.
  // The gateway is asked for EVERY intent: if it cannot answer, the pool
  // fails rather than falling back to zinc's partial view — planning against
  // a number that ignores hand-issued refunds is how a withdrawal ends up
  // carving a refund the gateway can never create.
  // `listed`: the window's payments when the caller already read them (one read serves the pool and the PayNow room)
  private Task<Result<List<RefundablePayment>>> ComputePool(
    Guid walletId, int refundWindowDays, CancellationToken ct = default, List<FundingPayment>? listed = null)
  {
    var since = DateTime.UtcNow.AddDays(-refundWindowDays);
    return (listed != null
        ? Task.FromResult<Result<List<FundingPayment>>>(listed)
        : refundRepo.ListFundingPayments(walletId, since))
      // card payments only (WithdrawalSources.IsCardRefundable): PayNow and no-method payments are not
      // refundable to a card, so they are neither planned nor counted in the pool
      .Then(all => all.Where(p => Pieces.WithdrawalSources.IsCardRefundable(p.Method)).ToList(), Errors.MapNone)
      .ThenAwait(async Task<Result<List<RefundablePayment>>> (payments) =>
      {
        var fragmentsR = await refundRepo.ListActiveRefundsByPayment(
          payments.Select(p => p.PaymentId)
        );
        if (fragmentsR.IsFailure())
          return (Result<List<RefundablePayment>>)fragmentsR.FailureOrDefault();
        var gatewayR = await this.GatewayRefundsByIntent(payments.Select(p => p.PaymentIntentId), ct);
        if (gatewayR.IsFailure())
          return (Result<List<RefundablePayment>>)gatewayR.FailureOrDefault();
        var refusedR = await this.Refusals(walletId);
        if (refusedR.IsFailure())
          return (Result<List<RefundablePayment>>)refusedR.FailureOrDefault();
        return RefundPool.Compute(payments, fragmentsR.SuccessOrDefault(), gatewayR.SuccessOrDefault(),
          CardRefundRefusalRules.RefusedByIntent(refusedR.SuccessOrDefault()));
      });
  }

  // How many per-intent refund listings run at once: a wallet can hold a few
  // dozen funding payments inside the window, so a small fan-out keeps the
  // pool quick without bursting the gateway
  private const int GatewayRefundLookupConcurrency = 4;

  private async Task<Result<Dictionary<string, List<GatewayRefund>>>> GatewayRefundsByIntent(
    IEnumerable<string> paymentIntentIds,
    CancellationToken ct = default
  )
  {
    var intents = paymentIntentIds.Distinct(StringComparer.Ordinal);
    var byIntent = new Dictionary<string, List<GatewayRefund>>(StringComparer.Ordinal);
    foreach (var batch in intents.Chunk(GatewayRefundLookupConcurrency))
    {
      // the preview passes the request token: an admin who closed the dialog stops the fan-out. Approve passes none.
      ct.ThrowIfCancellationRequested();
      var results = await Task.WhenAll(
        batch.Select(async intent =>
          (Intent: intent, Refunds: await refundGateway.ListRefundsByPaymentIntent(intent))
        )
      );
      foreach (var (intent, refunds) in results)
      {
        if (refunds.IsFailure())
          return new RefundGatewayUnavailableException(
            $"Could not read the existing refunds of payment intent '{intent}' from Airwallex, so the refundable pool cannot be trusted — try again later",
            refunds.FailureOrDefault()
          );
        byIntent[intent] = refunds.SuccessOrDefault();
      }
    }
    return byIntent;
  }

  public async Task<Result<WithdrawalPrincipal>> Cancel(Guid id, string userId, string note)
  {
    var routed = await RouteLegs(id, s => s.Cancel(id, userId, note));
    if (routed != null) return routed.Value;
    // never while an approve of this withdrawal is planning or sending
    await using var held = await this.SendLock(id);
    return await transactionManager.Start(
      () =>
        repo.Get(id, userId)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, w => GuardStatus(w, WithdrawalOperations.Cancel))
          // never release the reserve while an earlier PayNow transfer may still exist
          .DoAwait(DoType.MapErrors, w => GuardEarlierAttempts(w, WithdrawalOperations.Cancel))
          // a Pending card withdrawal owns no live refund; refuse if one exists
          .DoAwait(DoType.MapErrors, w => this.GuardNoOpenFragments(w, WithdrawalOperations.Cancel))
          // Restore only this withdrawal's reserved slices.
          .DoAwait(
            DoType.MapErrors,
            w => this.RestoreReserve(w, generator.CancelWithdrawalRequest(w.Principal.Record))
          )
          .ThenAwait(w =>
            repo.Update(
                userId,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Cancel },
                new WithdrawalComplete
                {
                  Note = note,
                  Receipt = null,
                  CompletedAt = DateTime.UtcNow,
                  CompleterId = userId,
                }
              )
              .NullToError(id.ToString())
              // an admin cancelling (e.g. cancel-for-upgrade) is audited; the owner cancelling is not
              .ThenAwait(p => audit.Pass(p, AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalCancel, "cancelled")
                with { Reason = note, StaffOnly = true, SelfServiceUserId = w.Wallet.UserId }))
          )
    );
  }

  // only admin. Also allowed from RequireManualIntervention, but never on the
  // admin's word alone: releasing the WHOLE reserve is only safe when zinc
  // proves no money of this withdrawal left or can still leave. PayNow: the
  // current attempt's transfer is authoritatively failed. Card refund: every
  // fragment of every attempt is proven dead at the gateway and none settled
  // (GuardCardRelease) — a partly refunded withdrawal is resolved by manual
  // completion instead, never by releasing money that already reached the card.
  // Serialized with approve/re-drive by the per-withdrawal send lock, so a
  // refund POST that is in flight finishes (and is seen) before this decides.
  public async Task<Result<WithdrawalPrincipal>> Reject(Guid id, string completerId, string note)
  {
    var routed = await RouteLegs(id, s => s.Reject(id, completerId, note));
    if (routed != null) return routed.Value;
    await using var held = await this.SendLock(id);
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure()) return read.FailureOrDefault();
    var current = read.SuccessOrDefault();
    var early = await GuardStatus(current, WithdrawalOperations.Reject, WithdrawStatus.Pending, WithdrawStatus.RequireManualIntervention);
    if (early.IsFailure()) return early.FailureOrDefault();
    if (current.Principal.Record.Method == WithdrawalMethod.PayNow && current.Principal.Payout != null
        && current.Principal.Status.Status == WithdrawStatus.RequireManualIntervention)
    {
      var proof = await this.GuardPayNowManualComplete(current, WithdrawalOperations.Reject);
      if (proof.IsFailure()) return proof.FailureOrDefault();
    }
    List<WithdrawalRefundFragment>? release = null;
    if (current.Principal.Record.Method == WithdrawalMethod.CardRefund)
    {
      var guard = await this.GuardCardRelease(current, WithdrawalOperations.Reject);
      if (guard.IsFailure()) return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              GuardStatus(
                w,
                WithdrawalOperations.Reject,
                WithdrawStatus.Pending,
                WithdrawStatus.RequireManualIntervention
              )
          )
          // a Pending PayNow row whose earlier transfer may still exist is never released (legacy stuck-Pending)
          .DoAwait(DoType.MapErrors, w => GuardEarlierAttempts(w, WithdrawalOperations.Reject))
          .DoAwait(DoType.MapErrors, w => Task.FromResult<Result<int>>(
            w.Principal.Payout?.Attempt == current.Principal.Payout?.Attempt ? 0
              : new InvalidWithdrawalOperationException("The payout changed; reload and retry.", w.Principal.Status.Status, WithdrawalOperations.Reject)))
          // the fragments must still be exactly the ones proven dead above;
          // they stop claiming the refundable pool in the same transaction
          .DoAwait(DoType.MapErrors, w => this.ReleaseProvenFragments(w, release, WithdrawalOperations.Reject))
          // Restore only this withdrawal's reserved slices.
          .DoAwait(
            DoType.MapErrors,
            w => this.RestoreReserve(w, generator.RejectWithdrawalRequest(w.Principal.Record))
          )
          // reject the withdrawal request
          .ThenAwait(w =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Rejected },
                new WithdrawalComplete
                {
                  Note = note,
                  Receipt = null,
                  CompletedAt = DateTime.UtcNow,
                  CompleterId = completerId,
                }
              )
              .NullToError(id.ToString())
              .ThenAwait(p => audit.Pass(p, AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalReject, "rejected",
                new Dictionary<string, string?> { ["releasedFragments"] = (release?.Count ?? 0).ToString() }) with { Reason = note }))
          )
    );
  }

  // Admin only: the admin paid the net amount out by hand and uploads the
  // receipt as evidence. From Pending as always; also from
  // RequireManualIntervention, where the automated payout is dead or
  // unresolvable and the admin finished it by hand (e.g. a card refund
  // partly refunded on the Airwallex dashboard, the rest sent by PayNow).
  // A parked card-refund withdrawal must not keep phantom claims on the
  // refundable pool, so its open fragments are released (marked Failed) in
  // the same transaction — but only after the gateway proved them dead: see
  // GuardCardManualComplete, which runs before anything is written.
  public async Task<Result<WithdrawalPrincipal>> Complete(
    Guid id,
    string completerId,
    string note,
    Stream receipt,
    HandPayment? cashOut = null
  )
  {
    var routed = await RouteLegs(id, _ => RefuseWholePieces("Use mark-paid on the definitively failed leg."));
    if (routed != null) return routed.Value;
    // never while an approve of this withdrawal is sending
    await using var held = await this.SendLock(id);
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var current = read.SuccessOrDefault();
    // a back-to-card withdrawal holds CARD money: paying it by hand is a cash-out, owner only (+ the acknowledgement and a reason)
    var cardCashOut = current.Principal.Record.Method == WithdrawalMethod.CardRefund;
    if (cardCashOut)
    {
      if (WithdrawalLegService.CashOutRefusal(cashOut?.IsOwner == true, cashOut?.AcknowledgeCardCashOut == true, cashOut?.Note) is { } notAllowed)
        return notAllowed;
      note = cashOut!.Note!.Trim();
    }

    // a stored amount that is not whole positive cents cannot be paid out: reject it instead,
    // before any gateway read or fragment release (the amount of a withdrawal never changes)
    var storedAmount = Pieces.WithdrawalSources.CheckAmount(current.Principal.Record.Amount);
    if (storedAmount.IsFailure())
      return storedAmount.FailureOrDefault()!;

    // null = no card fragments were vetted (not a parked card withdrawal)
    List<WithdrawalRefundFragment>? release = null;
    if (IsParkedCardRefund(current))
    {
      var guard = await this.GuardCardManualComplete(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }
    else if (current.Principal.Status.Status == WithdrawStatus.RequireManualIntervention)
    {
      var guard = await this.GuardPayNowManualComplete(current);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
    }

    // a legacy card refund completed by hand owes the customer the same completion email as an automatic
    // one: the completing transaction stamps CardRefundEmailDueAt (like SettleRefundFragment) and the email
    // goes out after the commit. `deliver` is set inside the closure and read only after the commit.
    var deliver = false;
    var completed = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              GuardStatus(
                w,
                WithdrawalOperations.Complete,
                WithdrawStatus.Pending,
                WithdrawStatus.RequireManualIntervention
              )
          )
          // paying by hand while an earlier transfer may still land would pay the user twice
          .DoAwait(DoType.MapErrors, w => GuardEarlierAttempts(w, WithdrawalOperations.Complete))
          .DoAwait(DoType.MapErrors, w => Task.FromResult<Result<int>>(
            w.Principal.Payout?.Attempt == current.Principal.Payout?.Attempt ? 0
              : new InvalidWithdrawalOperationException("The payout changed; reload and retry.", w.Principal.Status.Status, WithdrawalOperations.Complete)))
          .DoAwait(DoType.MapErrors, w => this.ReleaseVettedFragments(w, release))
          .ThenAwait(async w =>
          {
            // manual completion charges the same fee as the automated payout:
            // the admin pays out the net amount and the fee is collected into
            // the fee account, so both paths produce an identical ledger
            var feeR =
              w.Principal.Payout != null
                ? (Result<decimal>)w.Principal.Payout.Fee
                : await feeCalculator.Compute(FeeType.Withdrawal, w.Principal.Record.Amount);
            if (feeR.IsFailure())
              return (Result<WithdrawalPrincipal>)feeR.FailureOrDefault();
            var fee = feeR.SuccessOrDefault();
            // a flat fee can swallow a small withdrawal whole; paying out
            // SGD 0 while collecting the full amount as fee is never right —
            // the admin should reject the withdrawal instead
            if (w.Principal.Payout == null && fee >= w.Principal.Record.Amount)
              return (Result<WithdrawalPrincipal>)
                new InvalidWithdrawalOperationException(
                  $"The fee (SGD {fee:0.00}) equals or exceeds the withdrawal amount, leaving nothing to pay out — reject the withdrawal instead",
                  w.Principal.Status.Status,
                  WithdrawalOperations.Complete
                );
            return await (CollectReserve(w, fee)
              .ThenAwait(_ => withdrawalStorage.Save(receipt))
              .ThenAwait(link =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note = note,
                      Receipt = link,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = completerId,
                    },
                    (w.Principal.Payout ?? new WithdrawalPayout
                    {
                      ConfirmationNumber = null,
                      Fee = fee,
                      Attempt = 0,
                    }) with { Fee = fee }
                  )
                  .NullToError(id.ToString())
              )
              .ThenAwait(p => audit.Pass(p, AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalManualComplete, "completed",
                new Dictionary<string, string?> { ["releasedFragments"] = (release?.Count ?? 0).ToString() }
                  .Concat(cardCashOut ? new Dictionary<string, string?> { ["cardCashOutAcknowledged"] = "true", ["actorRole"] = "owner" } : new Dictionary<string, string?>())
                  .ToDictionary(x => x.Key, x => x.Value)) with
                {
                  Fee = fee, Direction = AdminAuditDirections.Debit, Reason = string.IsNullOrEmpty(note) ? null : note,
                  Beneficiaries = w.Principal.Record.Method == WithdrawalMethod.PayNow
                    ? [new PayNowBeneficiary(w.Principal.Record.PayeeName, w.Principal.Record.PayNowNumber)] : [],
                }))
              .ThenAwait(async p =>
              {
                if (w.Principal.Record.Method != WithdrawalMethod.CardRefund || w.Principal.Flow != WithdrawalFlow.Legacy)
                  return (Result<WithdrawalPrincipal>)p;
                var marked = await repo.MarkCardRefundEmailDue(id);
                if (marked.IsFailure())
                  return (Result<WithdrawalPrincipal>)marked.FailureOrDefault();
                deliver = marked.SuccessOrDefault() == 1;
                return (Result<WithdrawalPrincipal>)p;
              }));
          })
    );
    // After commit, outside the money transaction: a failed email can only be logged.
    if (completed.IsSuccess() && deliver && settlementEffects != null)
    {
      await settlementEffects.TryDeliver(id);
      var refreshed = await repo.Get(id, null);
      if (refreshed.IsSuccess() && refreshed.SuccessOrDefault() is { } fresh) return fresh.Principal;
    }
    return completed;
  }

  public async Task<Result<WithdrawalPrincipal>> Approve(Guid id, int refundWindowDays, string? payeeName,
    IReadOnlyList<ExpectedWithdrawalLeg>? expectedLegs, bool byMachine = false)
  {
    var routed = await RouteLegs(id, s => s.Approve(id, payeeName, expectedLegs));
    if (routed != null) return routed.Value;
    // a legacy withdrawal keeps the owner rule: the machine identity (tin)
    // may not approve a PayNow payout
    return await Approve(id, refundWindowDays, payeeName, byMachine);
  }

  public async Task<Result<WithdrawalPrincipal>> Approve(
    Guid id,
    int refundWindowDays = DefaultRefundWindowDays,
    string? payeeName = null,
    bool byMachine = false
  )
  {
    var routed = await RouteLegs(id, s => s.Approve(id, payeeName));
    if (routed != null) return routed.Value;
    // fails closed: a read error here is returned, never skipped
    var owner = await repo.Get(id, null);
    if (owner.IsFailure()) return owner.FailureOrDefault();
    if (owner.Get() is { } existing && await this.Frozen(existing.Wallet.Id) is { } frozenWallet)
      return frozenWallet;
    // Phase 1 (claim): Pending -> Processing with a fresh attempt number, in
    // ONE transaction so two concurrent approves can never both claim the
    // withdrawal. A withdrawal already Processing WITHOUT a confirmation
    // number may be re-driven: it keeps its attempt — and therefore its
    // gateway request id — so the gateway's idempotency collapses the retry
    // into the original transfer instead of paying twice. No money moves
    // here; the reserve is collected only when the gateway confirms via
    // webhook.
    //
    // The whole claim -> plan -> send sequence runs under the per-withdrawal
    // send lock: a second approve (admin or tin's sweep) waits and then sees
    // the committed state, so it can neither re-plan nor re-send concurrently
    // nor roll a claim back after another request created refunds.
    Result<(Withdrawal, WithdrawalPayout, bool)> claim;
    Result<PayoutConfirmation> created;
    Withdrawal withdrawal;
    WithdrawalPayout claimed;
    bool redrive;
    await using (var held = await this.SendLock(id))
    {
      // a machine caller never approves PayNow (its 403 is decided before any gateway read of the guard below)
      if (byMachine && (await repo.Get(id, null)) is { } machineRead && machineRead.IsSuccess() && machineRead.SuccessOrDefault()?.Principal.Record.Method == WithdrawalMethod.PayNow)
        return new PayNowApprovalRequiresAdminException();
      // a classic PayNow withdrawal is approved only while it is still money the cards cannot take (FallbackOnly)
      var stillNonCard = await this.GuardLegacyPayNowApprove(id, refundWindowDays);
      if (stillNonCard.IsFailure())
        return stillNonCard.FailureOrDefault();
      claim = await transactionManager.Start(
        () =>
          repo.Get(id, null)
            .NullToError(id.ToString())
            // promotional credit never leaves as money (LegacyPromoRule)
            .DoAwait(DoType.MapErrors, this.GuardLegacyPromoApprove)
            .ThenAwait(w =>
            {
              var status = w.Principal.Status.Status;
              // Owner rule: a human admin approves every PayNow payout (first
              // send and re-drive). The machine identity (tin's sweep) may only
              // approve card refunds.
              if (byMachine && w.Principal.Record.Method == WithdrawalMethod.PayNow)
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new PayNowApprovalRequiresAdminException());
              var redrive =
                (status == WithdrawStatus.Processing
                  || (status == WithdrawStatus.RequireManualIntervention && w.Principal.Record.Method == WithdrawalMethod.PayNow))
                && w.Principal.Payout is { ConfirmationNumber: null, PostSettlementFailure: false } p
                && p.GatewayStatus is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED");
              if (status != WithdrawStatus.Pending && !redrive)
              {
                var r = new InvalidWithdrawalOperationException(
                  "Approve requires the withdrawal to be 'Pending', or 'Processing' without a confirmation number (re-drive)",
                  status,
                  WithdrawalOperations.Approve
                );
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)r);
              }
              // a fresh attempt mints a NEW request id, so it would never collapse into an earlier
              // transfer that may still exist: refused until that payout is definitively failed
              if (!redrive && EarlierAttemptRefusal(w, WithdrawalOperations.Approve) is { } earlier)
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)earlier);
              // never send a stored amount that is not whole positive cents (a historic row from
              // before the strict create guard); the admin rejects it, releasing the exact reserve.
              // The minimum is NOT re-applied: it gates new requests, not money already reserved
              var storedAmount = Pieces.WithdrawalSources.CheckAmount(w.Principal.Record.Amount);
              if (storedAmount.IsFailure())
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)storedAmount.FailureOrDefault()!);
              if (w.Principal.Payout?.PostSettlementFailure == true)
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new InvalidWithdrawalOperationException(
                  "This payout failed after settlement and requires manual finance reconciliation.", status, WithdrawalOperations.Approve));
              // Request-id deduplication is bounded (seven days for transfers;
              // refunds were not independently verified). Never re-send beyond
              // the window, on either rail: reconcile or resolve manually.
              // https://www.airwallex.com/docs/api/payouts/transfers/create
              if (redrive && !LegacyRedrive.InsideWindow(w.Principal, DateTime.UtcNow))
                return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new InvalidWithdrawalOperationException(
                  "This attempt is too old to safely resend. Reconcile the payout or resolve it manually.", status, WithdrawalOperations.Approve));
              if (w.Principal.Record.Method == WithdrawalMethod.PayNow)
              {
                // A blank override falls back to the stored (customer) name; a
                // given one is cleaned up exactly like the customer's.
                var name = PayNowTransferFields.NormalizePayeeName(payeeName) ?? w.Principal.Record.PayeeName;
                if (string.IsNullOrWhiteSpace(name))
                  return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new PayeeNameException(true));
                if (!PayNowTransferFields.ValidPayeeName(name))
                  return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new PayeeNameException(false));
                // The complete request must remain unchanged on a re-drive.
                if (redrive && name != w.Principal.Record.PayeeName)
                  return Task.FromResult((Result<(Withdrawal, WithdrawalPayout, bool)>)new InvalidWithdrawalOperationException(
                    "The payee name cannot change while a transfer may be in flight.", status, WithdrawalOperations.Approve));
                w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = name } } };
              }
              var payoutR = redrive
                ? Task.FromResult((Result<WithdrawalPayout>)(w.Principal.Payout! with { ReconcileAttempts = 0 }))
                : this.ApprovalFee(w.Principal)
                  .ThenAwait(fee => Task.FromResult<Result<WithdrawalPayout>>(
                    new WithdrawalPayout
                    {
                      ConfirmationNumber = null,
                      Reference = PayNowTransferFields.Build(id, w.Principal.Record.Amount, fee).Reference,
                      Remarks = PayNowTransferFields.Build(id, w.Principal.Record.Amount, fee).Remarks,
                      RequestedAt = DateTime.UtcNow,
                      Fee = fee,
                      Attempt = (w.Principal.Payout?.Attempt ?? 0) + 1,
                    }
                  ));
              return payoutR.ThenAwait(payout =>
                repo.Update(
                    null,
                    id,
                    w.Principal.Record,
                    new WithdrawalStatus { Status = WithdrawStatus.Processing },
                    null,
                    payout
                  )
                  .NullToError(id.ToString())
                  // the approval decision, committed with the claim (before any gateway call)
                  .ThenAwait(_ => audit.Pass((w, payout, redrive), AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalApprove,
                    redrive ? "redrive" : "approved", new Dictionary<string, string?>
                    {
                      ["attempt"] = payout.Attempt.ToString(),
                      ["byMachine"] = byMachine ? "true" : "false",
                    }) with
                  {
                    Fee = payout.Fee,
                    Beneficiaries = w.Principal.Record.Method == WithdrawalMethod.PayNow
                      ? [new PayNowBeneficiary(w.Principal.Record.PayeeName, w.Principal.Record.PayNowNumber)] : [],
                  }))
              );
            })
      );
      if (claim.IsFailure())
        return claim.FailureOrDefault();

      (withdrawal, claimed, redrive) = claim.SuccessOrDefault();

      // Phase 2 branches on the withdrawal method: PayNow creates a single
      // transfer, CardRefund fans out into refund fragments against the
      // payments that funded the wallet
      if (withdrawal.Principal.Record.Method == WithdrawalMethod.CardRefund)
        return await this.ApproveCardRefund(id, withdrawal, claimed, refundWindowDays);

      // PayNow: create the payout at the gateway, outside any DB transaction.
      // The request id is deterministic per attempt, so a re-send of the same
      // attempt can never create a second payout.
      created = await payoutGateway.CreatePayout(
        new PayoutRequest
        {
          PayeeName = withdrawal.Principal.Record.PayeeName!,
          Reference = claimed.Reference!,
          Remarks = claimed.Remarks!,
          RequestId = $"{id}-{claimed.Attempt}",
          Amount = withdrawal.Principal.Record.Amount - claimed.Fee,
          PayNowNumber = withdrawal.Principal.Record.PayNowNumber
            ?? throw new InvalidOperationException(
              $"PayNow withdrawal '{id}' has no PayNow number — inconsistent state"
            ),
        }
      );
    }

    if (created.IsFailure())
    {
      var failure = created.FailureOrDefault();
      // Only a definitive gateway rejection of a FIRST send proves no
      // transfer exists — that alone may return the withdrawal to Pending
      // (whose next approve mints a fresh attempt). Everything else is
      // ambiguous — timeout, 5xx, or any failure of a re-send (a 4xx there
      // may just be the gateway deduplicating the original request id) — so
      // the withdrawal stays Processing and is re-driven later with the SAME
      // request id, or resolved by the original transfer's webhook.
      await this.RecordPayoutProgress(id, claimed.Attempt, null,
        !redrive && failure is PayoutRejectedException ? "REJECTED" : null,
        "Airwallex could not confirm this payout. " + failure.Message);
      if (!redrive && failure is PayoutRejectedException)
      {
        await using var relock = await this.SendLock(id);
        var release = await transactionManager.Start(
          () => repo.Get(id, null).NullToError(id.ToString()).ThenAwait(current =>
          {
            if (current.Principal.Status.Status != WithdrawStatus.Processing
                || current.Principal.Payout?.Attempt != claimed.Attempt
                || current.Principal.Payout.ConfirmationNumber != null)
              return Task.FromResult((Result<WithdrawalPrincipal>)current.Principal);
            return repo.Update(null, id, null, new WithdrawalStatus { Status = WithdrawStatus.Pending }, null)
              .NullToError(id.ToString());
          })
        );
        if (release.IsFailure())
          return release.FailureOrDefault();
      }
      return failure is PayoutRejectedException ? failure : new PayoutUnconfirmedException(failure);
    }

    // Phase 3: persist the confirmation number — conditionally. The claim may
    // have been legitimately released or superseded while the gateway call
    // was in flight (e.g. a fast transfer.failed webhook already returned the
    // withdrawal to Pending, or a re-approve minted a newer attempt); writing
    // the stale phase-1 snapshot over that state would resurrect a dead
    // confirmation or strand the live attempt. If the write is skipped or
    // lost (e.g. the pod dies), the webhook normally resolves the withdrawal
    // via the request id; should the webhook ALSO be lost permanently, the
    // admin force-complete endpoint is the escape hatch (ForceCompletePayout).
    var persisted = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var payout = w.Principal.Payout;
            if (
              w.Principal.Status.Status != WithdrawStatus.Processing
              || payout == null
              || payout.Attempt != claimed.Attempt
              || payout.ConfirmationNumber != null
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);
            return repo.Update(
                null,
                id,
                null,
                null,
                null,
                payout with
                {
                  ConfirmationNumber = created.SuccessOrDefault().Id,
                  GatewayStatus = created.SuccessOrDefault().GatewayStatus,
                  GatewayCheckedAt = DateTime.UtcNow,
                  LastError = created.SuccessOrDefault().LastError,
                }
              )
              .NullToError(id.ToString());
          })
    );
    if (persisted.IsFailure()) return persisted.FailureOrDefault();
    var raw = created.SuccessOrDefault().GatewayStatus?.ToUpperInvariant();
    if (raw is "PAID" or "SETTLED")
      return await this.CompletePayout(id, created.SuccessOrDefault().Id, claimed.Attempt);
    if (raw is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED")
      return await this.FailPayout(id, $"Airwallex reports {raw}: {created.SuccessOrDefault().LastError}. Requeue to retry or mark paid with a receipt.", claimed.Attempt);
    return persisted;
  }

  // The fee a FIRST approval charges. A flat fee can swallow a small withdrawal
  // whole; never send a zero-net transfer to the gateway — the admin should
  // reject the withdrawal instead. Shared by Approve and PreviewCardRefund.
  private async Task<Result<decimal>> ApprovalFee(WithdrawalPrincipal p)
  {
    var feeR = await feeCalculator.Compute(FeeType.Withdrawal, p.Record.Amount);
    if (feeR.IsFailure())
      return feeR.FailureOrDefault();
    var fee = feeR.SuccessOrDefault();
    if (fee >= p.Record.Amount)
      return new InvalidWithdrawalOperationException(
        $"The fee (SGD {fee:0.00}) equals or exceeds the withdrawal amount, leaving nothing to pay out — reject the withdrawal instead",
        p.Status.Status,
        WithdrawalOperations.Approve
      );
    return fee;
  }

  // Which funding payments a legacy card withdrawal's net is refunded to, right
  // now. The ONE planning step: Approve persists and sends exactly this,
  // PreviewCardRefund only shows it. Reads the database and the gateway's
  // refund list; writes nothing.
  private async Task<Result<List<(RefundablePayment Payment, decimal Amount)>>> PlanCardRefund(
    Withdrawal withdrawal,
    decimal fee,
    int refundWindowDays,
    CancellationToken ct = default
  )
  {
    var net = withdrawal.Principal.Record.Amount - fee;
    var poolR = await this.ComputePool(withdrawal.Wallet.Id, refundWindowDays, ct);
    return poolR.Then(pool => RefundPlanner.Plan(net, pool));
  }

  // Read-only: no transaction, no send lock, no audit row, no gateway write.
  // The refusals an admin would meet on Approve (frozen wallet, promotional
  // credit, odd stored amount, fee, short pool) come back as the same errors.
  public async Task<Result<CardRefundPreview>> PreviewCardRefund(
    Guid id,
    int refundWindowDays = DefaultRefundWindowDays,
    CancellationToken ct = default
  )
  {
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var w = read.SuccessOrDefault()!;
    var p = w.Principal;
    if (p.Flow != WithdrawalFlow.Legacy || p.Record.Method != WithdrawalMethod.CardRefund)
      return new InvalidWithdrawalOperationException(
        "Only an old-style back-to-card withdrawal has a card refund preview",
        p.Status.Status,
        WithdrawalOperations.PreviewCardRefund
      );
    if (p.Status.Status != WithdrawStatus.Pending)
      return new InvalidWithdrawalOperationException(
        "The card refund preview requires the withdrawal to be 'Pending' — once approved, its refunds are listed on the withdrawal",
        p.Status.Status,
        WithdrawalOperations.PreviewCardRefund
      );
    if (await this.Frozen(w.Wallet.Id) is { } frozen)
      return frozen;
    var promo = await this.GuardLegacyPromoApprove(w);
    if (promo.IsFailure())
      return promo.FailureOrDefault();
    var storedAmount = Pieces.WithdrawalSources.CheckAmount(p.Record.Amount);
    if (storedAmount.IsFailure())
      return storedAmount.FailureOrDefault()!;
    var feeR = await this.ApprovalFee(p);
    if (feeR.IsFailure())
      return feeR.FailureOrDefault();
    var fee = feeR.SuccessOrDefault();
    var planR = await this.PlanCardRefund(w, fee, refundWindowDays, ct);
    if (planR.IsFailure())
      return planR.FailureOrDefault();
    return new CardRefundPreview(id, p.Record.Amount, fee, p.Record.Amount - fee, planR.SuccessOrDefault());
  }

  // Card-refund phase 2: plan the net amount into refund fragments against
  // the wallet's funding payments (oldest first), persist the evidence rows,
  // then create one gateway refund per fragment. Request ids are
  // deterministic ("{id}-{attempt}-{index}"), so a partial failure leaves the
  // withdrawal Processing and a re-drive re-sends the SAME ids — the
  // gateway's idempotency collapses them into the original refunds.
  // (No redrive flag needed here, unlike the PayNow rail: the fragment rows
  // themselves distinguish a first send from a re-drive.)
  // Runs under the per-withdrawal send lock (taken by Approve). Fragments this
  // call did not plan may already exist at the gateway with a lost create
  // response: each is first looked up by its exact request key, intent and
  // amount (RecoverLostRefundId) and bound instead of re-sent. Immediately
  // before every POST the withdrawal, attempt and fragment are re-read
  // (StillSendable): a parked, decided, re-claimed or aged-out attempt sends
  // nothing more.
  private async Task<Result<WithdrawalPrincipal>> ApproveCardRefund(
    Guid id,
    Withdrawal withdrawal,
    WithdrawalPayout claimed,
    int refundWindowDays
  )
  {
    var prefix = $"{id}-{claimed.Attempt}-";

    // A re-drive may already own fragment rows for this attempt — reuse them
    // verbatim. Re-planning would double-subtract them from the pool, and the
    // rows are the source of truth for the request ids already (possibly)
    // sent to the gateway: rows are committed BEFORE any gateway call, so
    // no rows means no refunds exist for this attempt.
    var existingR = await refundRepo.ListByWithdrawal(id);
    if (existingR.IsFailure())
      return existingR.FailureOrDefault();
    var fragments = existingR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();

    // fragments planned by THIS call cannot have reached the gateway yet
    var plannedNow = false;
    if (fragments.Count == 0)
    {
      // plan fresh: the pool may have shrunk since creation (other card
      // withdrawals settled against the same payments), so re-check before
      // any money-adjacent action
      var planR = await this.PlanCardRefund(withdrawal, claimed.Fee, refundWindowDays);
      if (planR.IsFailure())
      {
        // Insufficient pool, or a pool that could not be computed (e.g. the
        // gateway could not list the intents' existing refunds): no refund
        // was created (rows precede gateway calls), so releasing the claim
        // back to Pending is safe — but only after proving it under the send
        // lock: still this Processing attempt, unconfirmed, and no fragment
        // row of this withdrawal that is not Failed (ReleaseUnsentClaim).
        // Left in Processing it would sit with no fragments for the
        // reconcile sweep to look at and park silently. The distinguishable
        // error tells the admin why; a sweep sees a failure and moves on
        // instead of hot-looping.
        var release = await this.ReleaseUnsentClaim(id, claimed);
        if (release.IsFailure())
          return release.FailureOrDefault();
        return planR.FailureOrDefault();
      }

      var now = DateTime.UtcNow;
      var planned = planR
        .SuccessOrDefault()
        .Select(
          (x, idx) =>
            new WithdrawalRefundFragment
            {
              Id = Guid.NewGuid(),
              WithdrawalId = id,
              PaymentId = x.Payment.PaymentId,
              PaymentIntentId = x.Payment.PaymentIntentId,
              AirwallexRefundId = null,
              RequestId = $"{prefix}{idx}",
              Amount = x.Amount,
              Status = RefundFragmentStatus.Created,
              CreatedAt = now,
              SettledAt = null,
            }
        )
        .ToList();
      var createdR = await transactionManager.Start(() => refundRepo.CreateMany(planned));
      if (createdR.IsFailure())
        return createdR.FailureOrDefault();
      fragments = createdR.SuccessOrDefault();
      plannedNow = true;
    }

    // create the refunds at the gateway, outside any DB transaction; refunds
    // already created (re-drive) are skipped by their stored refund id
    foreach (var fragment in fragments)
    {
      if (fragment.AirwallexRefundId != null || fragment.Status != RefundFragmentStatus.Created)
        continue;
      if (!plannedNow)
      {
        var recovered = await this.RecoverLostRefundId(id, fragment, WithdrawalOperations.Approve);
        if (recovered.IsFailure())
          return recovered.FailureOrDefault();
        if (recovered.SuccessOrDefault())
          continue;
      }
      var fence = await this.StillSendable(id, claimed, fragment);
      if (fence.IsFailure())
        return fence.FailureOrDefault();
      if (fence.SuccessOrDefault() is { } blocked)
        return new InvalidWithdrawalOperationException(
          "The withdrawal changed while its refunds were being sent (parked, decided, re-claimed or past the safe resend window) — the remaining refunds were not sent; reload it",
          blocked,
          WithdrawalOperations.Approve
        );
      var created = await refundGateway.CreateRefund(
        new RefundRequest
        {
          RequestId = fragment.RequestId,
          PaymentIntentId = fragment.PaymentIntentId,
          Amount = fragment.Amount,
        }
      );
      if (created.IsFailure())
      {
        // ANY failure mid-fragmenting is treated as ambiguous: fragments
        // already created at the gateway stand, so the withdrawal must stay
        // Processing and be re-driven with the same request ids (or resolved
        // by webhooks/reconciliation) — never bounced to Pending, which
        // would mint a fresh attempt and double-refund.
        // The gateway's answer is kept on the fragment: reconciliation skips
        // fragments without a refund id, so without it the withdrawal would
        // sit silently in Processing until the reconcile cap parks it, with
        // the reason only in the API logs. Only a controlled diagnostic is
        // stored (the user can read their own withdrawal), never a raw
        // gateway body or arbitrary exception text. Best-effort — failing to
        // record the reason must not mask the gateway failure itself.
        var failure = created.FailureOrDefault();
        var diagnostic =
          failure is RefundCreateFailedException rcfe
            ? rcfe.Diagnostic
            : "Airwallex refund creation failed (see API logs)";
        await refundRepo.RecordCreateError(fragment.Id, diagnostic);
        return failure;
      }
      // no ARN at create time: the network issues one only on settlement
      var stored = await refundRepo.Update(
        fragment.Id,
        null,
        created.SuccessOrDefault().Id,
        null,
        null
      );
      if (stored.IsFailure())
        return stored.FailureOrDefault();
    }

    // Phase 3 (conditional, like the PayNow rail): the confirmation number of
    // a card withdrawal is the FIRST fragment's gateway refund id — the
    // remaining ids live on the fragment evidence rows. Written only once all
    // fragments hold a refund id, so Approve's re-drive (which keys on a null
    // confirmation) stays available until fragmenting genuinely finished.
    var confirmationsR = await refundRepo.ListByWithdrawal(id);
    if (confirmationsR.IsFailure())
      return confirmationsR.FailureOrDefault();
    var confirmed = confirmationsR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();
    if (confirmed.Count == 0 || confirmed.Any(f => f.AirwallexRefundId == null))
      return await repo.Get(id, null).NullToError(id.ToString()).Then(w => w.Principal, Errors.MapNone);
    var confirmation = confirmed[0].AirwallexRefundId!;

    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var payout = w.Principal.Payout;
            if (
              w.Principal.Status.Status != WithdrawStatus.Processing
              || payout == null
              || payout.Attempt != claimed.Attempt
              || payout.ConfirmationNumber != null
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);
            return repo.Update(
                null,
                id,
                null,
                null,
                null,
                payout with
                {
                  ConfirmationNumber = confirmation,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }

  public async Task<Result<WithdrawalPrincipal>> SettleRefundFragment(
    Guid id,
    string requestId,
    string refundId,
    int? attempt,
    string? acquirerReferenceNumber = null
  )
  {
    var routed = await RouteLegs(id, s =>
      WithdrawalLegRequestId.TryParse(requestId, out var withdrawalId, out var legNo, out var legAttempt) && withdrawalId == id
        ? s.ObserveRefund(id, legNo, legAttempt, refundId, PayoutOutcome.Settled, "SETTLED", acquirerReferenceNumber)
        : RefuseWholePieces("A valid leg request identifier is required to settle this refund."));
    if (routed != null) return routed.Value;
    // Step 1 (own transaction): record the evidence. The settlement is real
    // money regardless of any staleness fencing below — committing it first
    // means a stale event's rollback can never erase what actually happened,
    // and the fragment keeps counting against the refundable pool.
    var recorded = await transactionManager.Start(
      () =>
        refundRepo
          .GetByRequestId(requestId)
          .ThenAwait(fragment =>
          {
            if (fragment == null)
              return Task.FromResult(
                (Result<WithdrawalRefundFragment?>)(WithdrawalRefundFragment?)null
              );
            if (fragment.Status == RefundFragmentStatus.Settled)
            {
              // Redelivery is otherwise a no-op, but NOT for the ARN: the
              // network publishes it after settlement, so a later event (or
              // a reconcile sweep) is often the first carrier of it. Fill an
              // empty slot; never overwrite a captured value.
              if (acquirerReferenceNumber == null || fragment.AcquirerReferenceNumber != null)
                return Task.FromResult((Result<WithdrawalRefundFragment?>)fragment);
              return refundRepo.Update(fragment.Id, null, null, null, acquirerReferenceNumber);
            }
            return refundRepo.Update(
              fragment.Id,
              RefundFragmentStatus.Settled,
              refundId,
              DateTime.UtcNow,
              acquirerReferenceNumber
            );
          })
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    if (recorded.SuccessOrDefault() == null)
      return new StalePayoutEventException(
        $"settled event for unknown refund fragment '{requestId}' of withdrawal '{id}'"
      );

    // Step 2 (guarded transition): when ALL fragments of the current attempt
    // are settled, collect the reserve exactly once and complete — identical
    // ledger to the PayNow rail. Concurrent last-fragment webhooks are safe:
    // both may see all-settled, but the RepeatableRead write on the
    // withdrawal row aborts one of them.
    //
    // The customer's completion email is owed ONLY by this transition: the
    // same transaction stamps CardRefundEmailDueAt (committing with the
    // completion, never for a row completed earlier). `deliver` is set
    // inside the closure and read only after the commit.
    var deliver = false;
    var result = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(async w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            // idempotent redelivery: the withdrawal already completed. A redelivery
            // never completes anything again; it only re-offers an email that THIS
            // transition owed (marker set) and that no one has claimed yet (a render
            // failure leaves the claim free). Rows completed before the marker existed
            // have no marker, so they can never be emailed from here.
            if (status == WithdrawStatus.Completed)
            {
              deliver =
                w.Principal.CardRefundEmailDueAt != null && w.Principal.PayoutEmailClaimedAt == null;
              return (Result<WithdrawalPrincipal>)w.Principal;
            }

            if (status != WithdrawStatus.Processing)
              return await Stale(
                $"settled refund event for fragment '{requestId}' but withdrawal '{id}' is '{status}'"
              );

            if (payout == null)
              return (Result<WithdrawalPrincipal>)
                new InvalidWithdrawalOperationException(
                  "Refund settlement requires an approved withdrawal with payout bookkeeping",
                  status,
                  WithdrawalOperations.SettleRefund
                );

            // an event for a superseded attempt must never settle the
            // current one — its refunds are not the money in flight now (the
            // evidence recorded above stands either way)
            if (attempt != null && attempt != payout.Attempt)
              return await Stale(
                $"settled refund event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            var allR = await refundRepo.ListByWithdrawal(id);
            if (allR.IsFailure())
              return (Result<WithdrawalPrincipal>)allR.FailureOrDefault();
            var prefix = $"{id}-{payout.Attempt}-";
            var siblings = allR
              .SuccessOrDefault()
              .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
              .OrderBy(f => f.RequestId, StringComparer.Ordinal)
              .ToList();
            if (siblings.Count == 0)
              return await Stale(
                $"settled refund event for withdrawal '{id}' with no fragments for attempt {payout.Attempt}"
              );
            if (siblings.Any(f => f.Status != RefundFragmentStatus.Settled))
              // partial settlement: acknowledge and wait for the remaining
              // fragments' events
              return (Result<WithdrawalPrincipal>)w.Principal;

            var confirmation = payout.ConfirmationNumber ?? siblings[0].AirwallexRefundId!;
            deliver = false;
            return await CollectReserve(w, payout.Fee)
              .ThenAwait(_ =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note =
                        $"Automatically paid out via {siblings.Count} Airwallex card refund(s), first refund '{confirmation}'",
                      Receipt = null,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = null,
                    },
                    payout with
                    {
                      ConfirmationNumber = confirmation,
                    }
                  )
                  .NullToError(id.ToString())
              )
              .ThenAwait(async completed =>
              {
                var marked = await repo.MarkCardRefundEmailDue(id);
                if (marked.IsFailure())
                  return (Result<WithdrawalPrincipal>)marked.FailureOrDefault();
                deliver = marked.SuccessOrDefault() == 1;
                return (Result<WithdrawalPrincipal>)completed;
              });
          })
    );
    // After commit, outside the money transaction: a failed email can only be logged.
    if (result.IsSuccess() && deliver && settlementEffects != null)
    {
      await settlementEffects.TryDeliver(id);
      var refreshed = await repo.Get(id, null);
      if (refreshed.IsSuccess() && refreshed.SuccessOrDefault() is { } fresh) return fresh.Principal;
    }
    return result;
  }

  public async Task<Result<Unit>> RecordRefundProgress(
    string requestId,
    string refundId,
    string gatewayStatus,
    string? acquirerReferenceNumber
  )
  {
    if (WithdrawalLegRequestId.TryParse(requestId, out var legWithdrawal, out var legNo, out var legAttempt))
    {
      if (legService == null) return new WithdrawalPiecesException("pieces_not_enabled", 400, "Withdrawal leg handling is unavailable.");
      return await legService.ObserveRefund(legWithdrawal, legNo, legAttempt, refundId,
        PayoutOutcome.InFlight, gatewayStatus, acquirerReferenceNumber).Then(_ => new Unit(), Errors.MapNone);
    }
    var read = await refundRepo.GetByRequestId(requestId);
    if (read.IsFailure())
      return read.FailureOrDefault();
    var fragment = read.SuccessOrDefault();
    // only an undecided fragment of OUR refund: a late "accepted" must never
    // overwrite what a settled/failed fragment already says
    if (
      fragment == null
      || fragment.Status != RefundFragmentStatus.Created
      || (fragment.AirwallexRefundId != null && fragment.AirwallexRefundId != refundId)
    )
      return new Unit();
    var recorded = await refundRepo.RecordGatewayProgress(
      fragment.Id,
      gatewayStatus.ToUpperInvariant(),
      DateTime.UtcNow,
      acquirerReferenceNumber
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    return new Unit();
  }

  // ------------------------------------------------------------ refund rejected by card
  //
  // Owner ruling: "if this happens, move the money to 'rejected' and it can be
  // withdrawn by PayNow". When EVERY refund of a legacy card withdrawal's
  // current attempt was refused at the gateway, zinc itself returns the whole
  // reserve (ledger "Refund rejected by card", type WithdrawRejected), records
  // the refusal facts (CardRefundRefusal: the pool stops offering that money to
  // the same card and PayNow may carry it) and ends the withdrawal Rejected with
  // a customer-facing note. Proof is the admin Reject proof (#110,
  // GuardCardRelease: nothing of this withdrawal live at the gateway, no
  // foreign refund after it, none settled) PLUS a fresh GET of each refund of
  // the attempt answering FAILED / CANCELLED, all under the per-withdrawal send
  // lock. Anything else — a sibling refund settled (partial), a refund never
  // sent, in flight, unreadable — leaves the withdrawal exactly as it is
  // (RequireManualIntervention) for a human.

  // The webhook path: record the failure (park), then try the auto-return
  // without waiting on an in-flight send. A failed or skipped try is not the
  // webhook's failure: the parked withdrawal is returned as before.
  public async Task<Result<WithdrawalPrincipal>> FailRefundFragment(
    Guid id,
    string requestId,
    string refundId,
    string reason,
    int? attempt
  )
  {
    var parked = await this.FailRefundFragmentCore(id, requestId, refundId, reason, attempt);
    if (!IsParkedLegacyCard(parked))
      return parked;
    var returned = await this.TryReturnRefused(id, wait: false);
    return returned is { } r && r.IsSuccess() ? r : parked;
  }

  private static bool IsParkedLegacyCard(Result<WithdrawalPrincipal> r) =>
    r.IsSuccess()
    && r.Get() is { Flow: WithdrawalFlow.Legacy } p
    && p.Record.Method == WithdrawalMethod.CardRefund
    && p.Status.Status == WithdrawStatus.RequireManualIntervention;

  // null = not attempted (feature not wired, or the send lock is busy and the
  // caller must not wait). Otherwise the outcome: Rejected on success, or the
  // reason it stays parked.
  private async Task<Result<WithdrawalPrincipal>?> TryReturnRefused(Guid id, bool wait)
  {
    if (refusals == null)
      return null;
    IAsyncDisposable? held = null;
    if (payoutLock != null)
    {
      held = wait ? await payoutLock.Lock(id) : await payoutLock.TryLock(id);
      if (held == null)
        return null;
    }
    Result<WithdrawalPrincipal> result;
    await using (held)
    {
      (result, _) = await this.ReturnRefusedLocked(id);
    }
    if (result.IsSuccess() && refusalNotifier != null)
      await refusalNotifier.TryNotify(id);
    return result;
  }

  private async Task<(Result<WithdrawalPrincipal> Result, List<CardRefundRefusal> Recorded)> ReturnRefusedLocked(Guid id)
  {
    const string op = WithdrawalOperations.Reject;
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return (read.FailureOrDefault(), []);
    var current = read.SuccessOrDefault();
    var p = current.Principal;
    (Result<WithdrawalPrincipal>, List<CardRefundRefusal>) Keep(string why) =>
      (new InvalidWithdrawalOperationException($"The withdrawal stays for manual review: {why}", p.Status.Status, op), []);
    if (p.Flow != WithdrawalFlow.Legacy || p.Record.Method != WithdrawalMethod.CardRefund)
      return Keep("only a legacy card-refund withdrawal is returned automatically");
    var early = await GuardStatus(current, op, WithdrawStatus.RequireManualIntervention);
    if (early.IsFailure())
      return (early.FailureOrDefault(), []);
    if (p.Payout is not { } payout)
      return Keep("it was never sent");
    // only a row a refund failure parked in THIS attempt (after this feature
    // shipped): a row parked before it, or by the reconcile cap, may already
    // be in a human's hands (e.g. paid out by hand) and is never touched
    var parkedR = await refusals!.ParkedByRefusalAttempt(id);
    if (parkedR.IsFailure())
      return (parkedR.FailureOrDefault(), []);
    if (parkedR.SuccessOrDefault() != payout.Attempt)
      return Keep("it was not parked by a refund failure of its current attempt; resolve it by hand (reject, then record the refusal)");

    var fragmentsR = await refundRepo.ListByWithdrawal(id);
    if (fragmentsR.IsFailure())
      return (fragmentsR.FailureOrDefault(), []);
    var fragments = fragmentsR.SuccessOrDefault();
    if (fragments.Any(f => f.Status == RefundFragmentStatus.Settled))
      // partial: money already reached a card. Returning only the refused part
      // (plus a fair-share fee adjustment) is not done for the legacy flow
      return Keep("a refund of this withdrawal settled, so only part of it was refused; resolve it by hand");
    var attempt = AttemptFragments(fragments, id, payout.Attempt);
    if (attempt.Count == 0)
      return Keep("its current attempt has no refunds");
    if (attempt.Any(f => f.AirwallexRefundId == null))
      return Keep("a refund of its current attempt was never confirmed by Airwallex");

    // proof 1 (#110): nothing of this withdrawal is live at the gateway
    var guard = await this.GuardCardRelease(current, op);
    if (guard.IsFailure())
      return (guard.FailureOrDefault(), []);
    // proof 2: every refund of the attempt, fetched fresh, is refused
    var proven = await this.ProveRefused(current, attempt, CardRefundRefusalSource.Auto);
    if (proven.IsFailure())
      return (proven.FailureOrDefault(), []);
    var facts = proven.SuccessOrDefault();
    var returned = p.Record.Amount;

    List<CardRefundRefusal> recorded = [];
    Guid? ledgerId = null;
    var done = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(DoType.MapErrors, w => GuardStatus(w, op, WithdrawStatus.RequireManualIntervention))
          .DoAwait(DoType.MapErrors, w => Task.FromResult<Result<int>>(
            w.Principal.Payout?.Attempt == payout.Attempt ? 0
              : new InvalidWithdrawalOperationException("The payout changed; reload and retry.", w.Principal.Status.Status, op)))
          // exactly the fragments proven dead above, none settled since; they
          // stop claiming the pool in this same transaction
          .DoAwait(DoType.MapErrors, w => this.ReleaseProvenFragments(w, guard.SuccessOrDefault(), op))
          .DoAwait(DoType.MapErrors, async w =>
          {
            var ledger = await this.RestoreReserve(w, generator.RefundRejectedByCard(w.Principal.Record));
            if (ledger.IsSuccess())
              ledgerId = ledger.SuccessOrDefault().Id;
            return ledger;
          })
          .DoAwait(DoType.MapErrors, async _ =>
          {
            var inserted = await refusals!.Record(facts);
            if (inserted.IsSuccess())
              recorded = inserted.SuccessOrDefault();
            return inserted;
          })
          // audit rows in the same transaction (#112): the return, then each refusal
          .DoAwait(DoType.MapErrors, w => audit.Pass(0, AdminAuditPass.ForWithdrawal(w,
              AdminAuditTypes.WithdrawalRefundRejectedByCard, "returned") with
            {
              Direction = AdminAuditDirections.Credit,
              LedgerTransactionId = ledgerId,
              Reason = CardRefundRefusalRules.CustomerNote(returned),
            }))
          .DoAwait(DoType.MapErrors, _ => this.AuditRefusals(recorded))
          .ThenAwait(_ =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Rejected },
                new WithdrawalComplete
                {
                  Note = CardRefundRefusalRules.CustomerNote(returned),
                  Receipt = null,
                  CompletedAt = DateTime.UtcNow,
                  CompleterId = null,
                }
              )
              .NullToError(id.ToString())
          )
    );
    return (done, done.IsSuccess() ? recorded : []);
  }

  private static List<WithdrawalRefundFragment> AttemptFragments(
    IEnumerable<WithdrawalRefundFragment> fragments, Guid id, int attempt)
  {
    var prefix = $"{id}-{attempt}-";
    return [.. fragments
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)];
  }

  // A refusal is only ever a fresh gateway GET of that exact refund answering
  // FAILED / CANCELLED, for the fragment's own intent and amount. Any lookup
  // failure or other answer refuses the whole set: nothing is recorded.
  private async Task<Result<List<CardRefundRefusal>>> ProveRefused(
    Withdrawal w, IReadOnlyList<WithdrawalRefundFragment> fragments, string source)
  {
    var facts = new List<CardRefundRefusal>();
    var now = DateTime.UtcNow;
    // the whole reserve went (or goes) back to the wallet: spread its gross
    var shares = CardRefundRefusalRules.ReturnedShares(fragments.Select(f => f.Amount).ToList(), w.Principal.Record.Amount);
    for (var i = 0; i < fragments.Count; i++)
    {
      var f = fragments[i];
      Result<List<CardRefundRefusal>> Refuse(string why) =>
        new InvalidWithdrawalOperationException(
          $"Refund '{f.AirwallexRefundId ?? f.RequestId}' (SGD {f.Amount:0.00} to payment intent '{f.PaymentIntentId}') is not proven refused: {why}",
          w.Principal.Status.Status, WithdrawalOperations.Reject);
      if (f.AirwallexRefundId is not { } refundId)
        return Refuse("it has no Airwallex refund id");
      Result<RefundStatus> lookup;
      try { lookup = await refundGateway.GetRefundStatus(refundId); }
      catch (Exception e) { lookup = e; }
      if (lookup.IsFailure())
        return new RefundGatewayUnavailableException(
          $"Could not read refund '{refundId}' from Airwallex to prove the card refused it — nothing was changed; try again later",
          lookup.FailureOrDefault());
      var s = lookup.SuccessOrDefault();
      if (s.Outcome != PayoutOutcome.Failed)
        return Refuse($"Airwallex reports it as '{s.GatewayStatus ?? s.Outcome.ToString()}', not FAILED / CANCELLED");
      if (s.ConfirmationNumber != refundId || s.PaymentIntentId != f.PaymentIntentId || s.Amount != f.Amount)
        return Refuse("Airwallex did not confirm this exact refund, payment intent and amount");
      facts.Add(new CardRefundRefusal
      {
        Id = Guid.NewGuid(),
        PaymentIntentId = f.PaymentIntentId,
        PaymentId = f.PaymentId,
        WalletId = w.Wallet.Id,
        WithdrawalId = w.Principal.Id,
        FragmentId = f.Id,
        Amount = f.Amount,
        ReturnedAmount = shares[i],
        GatewayRefundId = refundId,
        ProvenAt = now,
        Source = source,
      });
    }
    return facts;
  }

  private async Task<Result<int>> AuditRefusals(IEnumerable<CardRefundRefusal> recorded)
  {
    foreach (var r in recorded)
    {
      var written = await audit.RecordOrSkip(new AdminAuditEntry
      {
        Type = AdminAuditTypes.WithdrawalCardRefundRefusal,
        Outcome = "recorded",
        WithdrawalId = r.WithdrawalId,
        WalletId = r.WalletId,
        SubjectId = r.Id,
        SubjectKind = "CardRefundRefusal",
        Amount = r.ReturnedAmount,
        Details = new Dictionary<string, string?>
        {
          ["source"] = r.Source,
          ["paymentIntentId"] = r.PaymentIntentId,
          ["gatewayRefundId"] = r.GatewayRefundId,
          ["fragmentId"] = r.FragmentId.ToString(),
          ["refused"] = AdminAuditEntry.Money(r.Amount),
        },
      });
      if (written.IsFailure())
        return written.FailureOrDefault()!;
    }
    return 0;
  }

  // Owner only (POST admin/card-refund-refusals): for a legacy card withdrawal
  // that was ALREADY rejected / cancelled by hand after its refund failed (its
  // reserve is back in the wallet), re-GET every failed refund of its last
  // attempt at the gateway and record the refusal facts. No money moves.
  // All-or-nothing: if any failed refund is not proven refused, nothing is
  // written. Idempotent: proving it again records nothing new.
  public async Task<Result<CardRefundRefusalOutcome>> RecordCardRefundRefusals(
    Guid id, string actorId, bool notifyCustomer)
  {
    if (refusals == null)
      return new InvalidWithdrawalOperationException(
        "Card refusal recording is unavailable", WithdrawStatus.Rejected, WithdrawalOperations.Reject);
    List<CardRefundRefusal> recorded;
    Withdrawal current;
    await using (await this.SendLock(id))
    {
      var read = await repo.Get(id, null).NullToError(id.ToString());
      if (read.IsFailure())
        return read.FailureOrDefault();
      current = read.SuccessOrDefault();
      var p = current.Principal;
      Result<CardRefundRefusalOutcome> Refuse(string why) =>
        new InvalidWithdrawalOperationException(why, p.Status.Status, WithdrawalOperations.Reject);
      if (p.Flow != WithdrawalFlow.Legacy || p.Record.Method != WithdrawalMethod.CardRefund)
        return Refuse("Only a legacy card-refund withdrawal can carry card refusals");
      if (p.Status.Status is not (WithdrawStatus.Rejected or WithdrawStatus.Cancel))
        return Refuse("Only a Rejected or Cancelled withdrawal (its reserve is back in the wallet) can be recorded here; a parked one is returned by reconcile once every refund is proven refused");
      if (p.Payout is not { } payout)
        return Refuse("This withdrawal was never sent, so no card refused it");
      var fragmentsR = await refundRepo.ListByWithdrawal(id);
      if (fragmentsR.IsFailure())
        return fragmentsR.FailureOrDefault();
      var fragments = fragmentsR.SuccessOrDefault();
      if (fragments.Any(f => f.Status == RefundFragmentStatus.Settled))
        return Refuse("A refund of this withdrawal settled: money reached a card, so its refusals are not recorded automatically; resolve it by hand");
      // only the last attempt: earlier attempts' money was re-planned, and
      // counting it again would make more money PayNow-able than came back
      // every refund of the last attempt must be a failed one Airwallex
      // created: the whole gross is spread over them, so one that never
      // reached the gateway would make money PayNow-able that no card refused
      var failed = AttemptFragments(fragments, id, payout.Attempt);
      if (failed.Count == 0)
        return Refuse("This withdrawal has no refund in its last attempt");
      if (failed.Any(f => f.Status != RefundFragmentStatus.Failed || f.AirwallexRefundId == null))
        return Refuse("Not every refund of this withdrawal's last attempt is a failed refund Airwallex created; resolve it by hand");
      var proven = await this.ProveRefused(current, failed, CardRefundRefusalSource.Admin);
      if (proven.IsFailure())
        return proven.FailureOrDefault();
      // the refusal rows and their audit rows commit together (#112)
      var inserted = await transactionManager.Start(() => refusals.Record(proven.SuccessOrDefault())
        .ThenAwait(rows => this.AuditRefusals(rows).Then(_ => rows, Errors.MapNone)));
      if (inserted.IsFailure())
        return inserted.FailureOrDefault();
      recorded = inserted.SuccessOrDefault();
    }
    if (notifyCustomer && refusalNotifier != null)
      await refusalNotifier.TryNotify(id);
    var all = await refusals.ListByWithdrawal(id);
    if (all.IsFailure())
      return all.FailureOrDefault();
    return new CardRefundRefusalOutcome
    {
      Withdrawal = current.Principal,
      Refusals = all.SuccessOrDefault(),
      Recorded = recorded.Count,
      NotificationRequested = notifyCustomer,
    };
  }

  private async Task<Result<WithdrawalPrincipal>> FailRefundFragmentCore(
    Guid id,
    string requestId,
    string refundId,
    string reason,
    int? attempt
  )
  {
    var routed = await RouteLegs(id, s =>
      WithdrawalLegRequestId.TryParse(requestId, out var withdrawalId, out var legNo, out var legAttempt) && withdrawalId == id
        ? s.ObserveRefund(id, legNo, legAttempt, refundId, PayoutOutcome.Failed, "FAILED")
        : RefuseWholePieces("A valid leg request identifier is required to fail this refund."));
    if (routed != null) return routed.Value;
    // Step 1 (own transaction): record the terminal failure. The fragment
    // releases its claim on the funding payment's refundable amount, and the
    // evidence survives any staleness fencing below.
    var recorded = await transactionManager.Start(
      () =>
        refundRepo
          .GetByRequestId(requestId)
          .ThenAwait(fragment =>
          {
            if (fragment == null)
              return Task.FromResult(
                (Result<WithdrawalRefundFragment?>)(WithdrawalRefundFragment?)null
              );
            if (fragment.Status == RefundFragmentStatus.Failed)
              return Task.FromResult((Result<WithdrawalRefundFragment?>)fragment);
            // a failed refund never reaches the card network, so no ARN
            return refundRepo.Update(
              fragment.Id,
              RefundFragmentStatus.Failed,
              refundId,
              null,
              null
            );
          })
    );
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    if (recorded.SuccessOrDefault() == null)
      return new StalePayoutEventException(
        $"failure event for unknown refund fragment '{requestId}' of withdrawal '{id}': {reason}"
      );

    // Step 2: park the withdrawal. Unlike a failed PayNow transfer, a failed
    // fragment can NOT bounce the withdrawal back to Pending: sibling
    // fragments may already be settled — money has partially left — and a
    // fresh attempt would refund it again. A human resolves it with the
    // fragment evidence showing exactly which refunds settled, failed, or
    // are still in flight.
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            // idempotent redelivery: an earlier failure event already parked it
            if (status == WithdrawStatus.RequireManualIntervention)
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);

            if (status != WithdrawStatus.Processing)
              return Stale($"refund failure event for withdrawal '{id}' in '{status}': {reason}");

            // a failure of a superseded attempt must not park the attempt
            // currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return Stale(
                $"refund failure event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            return repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention },
                null,
                null
              )
              .NullToError(id.ToString())
              // remember WHY it is parked: only such a row is auto-returned
              .DoAwait(DoType.MapErrors, parked =>
                refusals == null || parked.Flow != WithdrawalFlow.Legacy || parked.Record.Method != WithdrawalMethod.CardRefund
                  || parked.Payout is not { } parkedPayout
                  ? Task.FromResult<Result<int>>(0)
                  : refusals.MarkParkedByRefusal(id, parkedPayout.Attempt));
          })
    );
  }

  public async Task<Result<WithdrawalPrincipal>> CompletePayout(
    Guid id,
    string confirmationNumber,
    int? attempt,
    string? completerId = null
  )
  {
    var routed = await RouteLegs(id, _ => RefuseWholePieces("A leg identifier is required to settle a pieces withdrawal."));
    if (routed != null) return routed.Value;
    var result = await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var payout = w.Principal.Payout;
            var status = w.Principal.Status.Status;
            if (payout?.PostSettlementFailure == true
                || payout?.GatewayStatus is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"
                || w.Principal.Complete?.Receipt != null
                || (attempt == null && payout?.ConfirmationNumber != confirmationNumber)
                || w.Principal.Record.Method != WithdrawalMethod.PayNow
                || (payout?.ConfirmationNumber != null && payout.ConfirmationNumber != confirmationNumber))
              return Stale("The settled transfer does not match this withdrawal's PayNow attempt.");

            // idempotent redelivery: this exact transfer already completed
            // the withdrawal, acknowledge without moving money again
            if (
              status == WithdrawStatus.Completed
              && payout?.ConfirmationNumber == confirmationNumber
            )
              return repo.Update(null, id, null, null, null, payout! with {
                GatewayStatus = payout!.GatewayStatus is "PAID" or "SETTLED" ? payout.GatewayStatus : "PAID",
                GatewayCheckedAt = DateTime.UtcNow,
                LastError = null,
              }).NullToError(id.ToString());

            // A verified settlement also resolves a parked attempt: a late
            // webhook can arrive after reconciliation required manual review.
            var allowed =
              status == WithdrawStatus.Processing
              || status == WithdrawStatus.RequireManualIntervention;
            if (!allowed)
              return Stale(
                $"settled event for transfer '{confirmationNumber}' but withdrawal '{id}' is '{status}'"
              );

            if (payout == null)
              return Task.FromResult(
                (Result<WithdrawalPrincipal>)
                  new InvalidWithdrawalOperationException(
                    "Payout completion requires an approved withdrawal with payout bookkeeping",
                    status,
                    WithdrawalOperations.CompletePayout
                  )
              );

            // an event for a superseded attempt must never settle the current
            // one — its transfer is not the money that is in flight now
            if (attempt != null && attempt != payout.Attempt)
              return Stale(
                $"settled event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            return CollectReserve(w, payout.Fee)
              .ThenAwait(_ =>
                repo.Update(
                    null,
                    id,
                    null,
                    new WithdrawalStatus { Status = WithdrawStatus.Completed },
                    new WithdrawalComplete
                    {
                      Note =
                        completerId == null
                          ? $"Automatically paid out via Airwallex transfer '{confirmationNumber}'"
                          : $"Force-completed against Airwallex transfer '{confirmationNumber}' after webhook loss",
                      Receipt = null,
                      CompletedAt = DateTime.UtcNow,
                      CompleterId = completerId,
                    },
                    payout with
                    {
                      ConfirmationNumber = confirmationNumber,
                      GatewayStatus = payout.GatewayStatus is "PAID" or "SETTLED" ? payout.GatewayStatus : "PAID",
                      GatewayCheckedAt = DateTime.UtcNow,
                      LastError = null,
                    }
                  )
                  .NullToError(id.ToString())
              )
              // only the admin force-completion is an admin action; the webhook path is not audited
              .ThenAwait(p => completerId == null
                ? Task.FromResult<Result<WithdrawalPrincipal>>(p)
                : audit.Pass(p, AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalForceCompletePayout, "completed",
                  new Dictionary<string, string?> { ["attempt"] = payout.Attempt.ToString() }) with
                  {
                    Fee = payout.Fee, Direction = AdminAuditDirections.Debit,
                    Beneficiaries = [new PayNowBeneficiary(w.Principal.Record.PayeeName, w.Principal.Record.PayNowNumber)],
                  }));
          })
    );
    if (result.IsSuccess() && settlementEffects != null)
    {
      await settlementEffects.TryDeliver(id);
      var refreshed = await repo.Get(id, null);
      if (refreshed.IsSuccess() && refreshed.SuccessOrDefault() is { } fresh) return fresh.Principal;
    }
    return result;
  }

  // Admin escape hatch for a confirmed Processing (or parked) withdrawal
  // whose settled webhook was permanently lost: after verifying the transfer
  // on the Airwallex dashboard, an admin finalizes it through the same
  // idempotent path the webhook would have taken (the transactional guard
  // still prevents any race with a late webhook).
  public async Task<Result<WithdrawalPrincipal>> ForceCompletePayout(Guid id, string completerId)
  {
    var routed = await RouteLegs(id, s => s.Reconcile(id));
    if (routed != null) return routed.Value;
    return await repo.Get(id, null)
      .NullToError(id.ToString())
      .ThenAwait(w =>
      {
        var status = w.Principal.Status.Status;
        var payout = w.Principal.Payout;
        var allowed =
          status is WithdrawStatus.Processing or WithdrawStatus.RequireManualIntervention;
        if (!allowed || payout?.ConfirmationNumber == null)
          return Task.FromResult(
            (Result<WithdrawalPrincipal>)
              new InvalidWithdrawalOperationException(
                "Force-completion requires a 'Processing' or 'RequireManualIntervention' withdrawal with a confirmed transfer",
                status,
                WithdrawalOperations.CompletePayout
              )
          );
        if (payout.PostSettlementFailure)
          return Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidWithdrawalOperationException(
            "This payout failed after settlement and requires manual finance reconciliation.", status, WithdrawalOperations.CompletePayout));
        return payoutGateway.GetPayoutStatus($"{id}-{payout.Attempt}", payout.ConfirmationNumber)
          .ThenAwait(gateway => gateway.Outcome == PayoutOutcome.Settled
            && gateway.ConfirmationNumber == payout.ConfirmationNumber
            ? this.CompletePayout(id, payout.ConfirmationNumber, payout.Attempt, completerId)
            : Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidWithdrawalOperationException(
              "Force completion requires Airwallex to confirm this exact transfer is paid. Use manual completion with a receipt for a payment made by hand.",
              status, WithdrawalOperations.CompletePayout)));
      });
  }

  // The number of inconclusive reconciliation sweeps tolerated before a
  // Processing withdrawal is parked for a human (8 sweeps at 6h ≈ 2 days)
  public const int MaxReconcileAttempts = 8;

  // How long a card refund may sit HEALTHILY in flight — the gateway answers
  // and says RECEIVED / ACCEPTED — before reconciliation stops treating the
  // wait as normal. Card networks settle refunds on their own clock: across
  // our history the median is ~5 days and the slowest ~15, far past the
  // sweep cap above. Inside this window a confirmed in-flight answer is NOT
  // an inconclusive sweep and never counts toward parking; past it the old
  // counting resumes so a refund the network sat on for a month still
  // reaches a human.
  public static readonly TimeSpan MaxCardRefundInFlight = TimeSpan.FromDays(30);

  // The gateway states that positively confirm a refund is alive and moving.
  // Only these earn the healthy-wait exemption: a blank or unrecognized
  // status also classifies as in flight, but it is not a confirmation, so it
  // keeps counting toward the cap like any other inconclusive answer.
  private static readonly string[] ConfirmedInFlightStatuses = ["RECEIVED", "ACCEPTED"];

  public Task<Result<Guid?>> FindIdByTransferId(string transferId) =>
    repo.FindIdByTransferId(transferId);

  public Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit) =>
    repo.OpenPayoutIds(limit);

  // The automatic reconcile worker's entry (see IWithdrawalService.AutoReconcile): this
  // reconcile with the webhook poke's rules (never counts strikes); pieces also
  // re-check card legs.
  public async Task<Result<WithdrawalPrincipal>> AutoReconcile(Guid id)
  {
    var routed = await RouteLegs(id, s => s.Reconcile(id, countInconclusive: false, allRails: true));
    if (routed != null) return routed.Value;
    return await this.Reconcile(id, countInconclusive: false, openPayoutSweep: true);
  }

  // Reconciliation: asks the gateway what actually happened to a Processing
  // withdrawal's payout — the PayNow transfer, or each still-pending refund
  // fragment of a card withdrawal. Settled/failed outcomes are delegated to
  // the same guarded transitions the webhooks use; anything inconclusive
  // (still in flight, not found, or the lookup itself failing) increments
  // the attempt counter and parks the withdrawal at the cap (unless
  // countInconclusive is false: webhook pokes never count or park). Never
  // moves money itself.
  public async Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool countInconclusive = true, bool openPayoutSweep = false)
  {
    var routed = await RouteLegs(id, s => s.Reconcile(id, countInconclusive));
    if (routed != null) return routed.Value;
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var w = read.SuccessOrDefault();
    var payout = w.Principal.Payout;
    // A parked legacy card withdrawal (sweep / admin only, never a poke): try
    // the refused-by-card return again — e.g. the gateway could not be read
    // when the failure arrived. Not proven: it stays parked, with the reason.
    if (countInconclusive && refusals != null
        && w.Principal.Record.Method == WithdrawalMethod.CardRefund
        && w.Principal.Status.Status == WithdrawStatus.RequireManualIntervention)
      return await this.TryReturnRefused(id, wait: true) ?? w.Principal;
    // Legacy stuck-Pending (admin / tin refresh only; a webhook poke never proves
    // anything): prove, GET-only, that no earlier transfer is alive or paid.
    if (countInconclusive && LegacyPayoutProof.Applies(w.Principal))
      return await this.ProveLegacyPayout(id);
    if ((w.Principal.Status.Status != WithdrawStatus.Processing
          && !(w.Principal.Status.Status is WithdrawStatus.Completed or WithdrawStatus.RequireManualIntervention && w.Principal.Record.Method == WithdrawalMethod.PayNow))
        || payout == null)
      return new InvalidWithdrawalOperationException(
        "Reconcile requires a 'Processing' withdrawal with payout bookkeeping",
        w.Principal.Status.Status,
        WithdrawalOperations.Reconcile
      );

    // A payout event poke only concerns PayNow transfers; card refunds are
    // driven by refund.* events, the sweep, and the poke's open-payout sweep
    // (OpenPayoutIds lists legacy card refunds too). A poke never counts or parks.
    if (!countInconclusive && w.Principal.Record.Method != WithdrawalMethod.PayNow
        && !(openPayoutSweep && w.Principal.Record.Method == WithdrawalMethod.CardRefund))
      return new InvalidWithdrawalOperationException(
        "A payout poke only re-checks PayNow withdrawals",
        w.Principal.Status.Status,
        WithdrawalOperations.Reconcile
      );

    if (w.Principal.Record.Method == WithdrawalMethod.CardRefund)
    {
      // Under the send lock: a recovered refund id is never bound while an
      // approve of this withdrawal is mid-send (none of the transitions below
      // takes the lock again). A webhook poke never waits for it: when an
      // approve is sending, the poke skips and the next sweep looks again.
      Result<WithdrawalPrincipal>? resolved;
      bool healthyWait;
      IAsyncDisposable? held = null;
      if (payoutLock != null)
      {
        held = countInconclusive ? await payoutLock.Lock(id) : await payoutLock.TryLock(id);
        if (held == null)
          return w.Principal;
      }
      await using (held)
      {
        (resolved, healthyWait) = await this.ReconcileCardRefund(id, payout);
        // stamped on every look that did not settle the row, failed ones too,
        // so a row whose lookups keep failing rotates to the back of the sweep
        if (resolved == null || resolved.Value.IsFailure())
          await this.StampCardCheck(id, payout.Attempt);
      }
      // the sweep proved a refund failed and parked the withdrawal: once the
      // lock is released, return it if every refund is proven refused
      if (resolved is { } decided && IsParkedLegacyCard(decided))
      {
        var returned = await this.TryReturnRefused(id, wait: countInconclusive);
        if (returned is { } r && r.IsSuccess())
          return r;
      }
      if (resolved != null)
        return resolved.Value;
      // the gateway confirmed every pending refund is alive and on its way:
      // that is a known, healthy state, not an inconclusive sweep — counting
      // it would park perfectly normal refunds after ~8 looks
      // A confirmed-alive answer also clears earlier strikes (e.g. a lookup
      // that timed out last week): the cap is meant to catch CONSECUTIVE
      // inconclusive sweeps, not scattered blips across a long, healthy wait.
      if (healthyWait)
        return payout.ReconcileAttempts == 0 || !countInconclusive
          ? await repo.Get(id, null).NullToError(id.ToString()).Then(x => x.Principal, Errors.MapNone)
          : await this.ResetReconcileAttempts(id, payout);
      // fall through: inconclusive, count the sweep below
    }
    else
    {
      Result<PayoutStatus> lookup;
      try
      {
        lookup = await payoutGateway.GetPayoutStatus(
          $"{id}-{payout.Attempt}",
          payout.ConfirmationNumber
        );
      }
      catch (Exception e)
      {
        // a lookup that throws is a failed lookup (inconclusive), never a
        // reason to abort the reconcile half way
        lookup = e;
      }

      if (lookup.IsSuccess())
      {
        var gateway = lookup.SuccessOrDefault();
        // a blank transfer id is no id: never persist it over the real one
        var gatewayTransferId = string.IsNullOrWhiteSpace(gateway.ConfirmationNumber)
          ? null
          : gateway.ConfirmationNumber;
        var observed = await this.RecordPayoutProgress(id, payout.Attempt, gatewayTransferId,
          gateway.GatewayStatus, gateway.Outcome == PayoutOutcome.Failed ? $"Airwallex reports the transfer failed: {gateway.LastError}. Requeue to retry or mark paid with a receipt." : null);
        if (observed.IsFailure()) return observed.FailureOrDefault();
        switch (gateway.Outcome)
        {
          // a PAID answer with no transfer id is not proof of anything we can
          // record: treat it as inconclusive rather than collect
          case PayoutOutcome.Settled when !string.IsNullOrWhiteSpace(gateway.ConfirmationNumber):
            return await this.CompletePayout(id, gateway.ConfirmationNumber!, payout.Attempt);
          case PayoutOutcome.Failed:
            return await this.FailPayout(
              id,
              $"Airwallex transfer {gateway.GatewayStatus}: {gateway.LastError}. Requeue to retry or mark paid with a receipt.",
              payout.Attempt
            );
        }
        if (gateway.Outcome == PayoutOutcome.InFlight && gateway.ConfirmationNumber != null
            && new[] { "IN_APPROVAL", "SCHEDULED", "PROCESSING", "SENT" }.Contains(gateway.GatewayStatus?.ToUpperInvariant()))
          return observed;
      }
      else if (!countInconclusive)
      {
        // A poke that could not look the transfer up writes nothing. For a
        // Processing withdrawal the 6-hourly tin sweep is the safety net; for
        // Completed / parked ones (a late RETURNED, a late PAID) nothing else
        // would ever look, so surface the failure and let the gateway redeliver.
        // Not where no later GET could still transition the row (a
        // receipt-backed manual completion, a payout already flagged for
        // post-settlement finance review) and not for a permanent identity
        // mismatch (PayoutIdentityMismatchException from the gateway mapping),
        // which every retry would hit again.
        // Decide from the CURRENT row, not the snapshot taken before the GET:
        // a concurrent reconcile may have just completed it.
        var fresh = await repo.Get(id, null);
        var current = fresh.IsSuccess() ? fresh.SuccessOrDefault() : null;
        // unreadable row: our own DB trouble, let the gateway redeliver
        if (fresh.IsFailure())
          return fresh.FailureOrDefault();
        var cur = current?.Principal;
        if (
          cur?.Payout != null
          && cur.Status.Status != WithdrawStatus.Processing
          && cur.Complete?.Receipt == null
          && !cur.Payout.PostSettlementFailure
          && !IsPermanentLookupFailure(lookup.FailureOrDefault())
        )
          return lookup.FailureOrDefault();
      }
      else
        // sweep / admin refresh: record the failed refresh for the admin page
        await this.RecordPayoutProgress(id, payout.Attempt, null, null, "Could not refresh Airwallex transfer status. Try reconcile again.");
    }

    // A webhook poke is only a nudge to look: whatever it could not conclude
    // is left exactly as it was (the 6-hourly sweep still counts and parks).
    if (!countInconclusive)
      return await repo.Get(id, null).NullToError(id.ToString()).Then(x => x.Principal, Errors.MapNone);

    // Inconclusive: count the sweep; at the cap, park for a human. The write
    // is conditional on the state being unchanged so a concurrent webhook or
    // admin action is never clobbered.
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w2 =>
          {
            var p2 = w2.Principal.Payout;
            if (
              w2.Principal.Status.Status != WithdrawStatus.Processing
              || p2 == null
              || p2.Attempt != payout.Attempt
            )
              return Task.FromResult((Result<WithdrawalPrincipal>)w2.Principal);
            var attempts = p2.ReconcileAttempts + 1;
            return repo.Update(
                null,
                id,
                null,
                attempts >= MaxReconcileAttempts
                  ? new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }
                  : null,
                null,
                p2 with
                {
                  ReconcileAttempts = attempts,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }

  // Legacy stuck-Pending proof (see LegacyPayoutProof). Runs entirely under the
  // per-withdrawal send lock, so no approve can claim or send between the
  // gateway lookups and the write; the write re-reads the row in its own
  // transaction and changes nothing unless it is still exactly the row that
  // was proven. Never moves money: a Retired verdict only records the proof
  // (GatewayStatus becomes a terminal failure word, which is what makes the
  // payout "definitively failed" for argon and for the Approve / Reject /
  // Cancel guards); the reserve is then released, or re-sent, only through
  // those existing paths, which re-check under the same lock.
  private async Task<Result<WithdrawalPrincipal>> ProveLegacyPayout(Guid id)
  {
    GatewayPayout? paid = null;
    WithdrawalPayout proven;
    await using (var held = await this.SendLock(id))
    {
      var read = await repo.Get(id, null).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.SuccessOrDefault();
      // changed while waiting for the lock (an approve claimed it, a reject decided it): nothing to prove
      if (!LegacyPayoutProof.Applies(w.Principal) || LegacyPayoutProof.IsRetired(w.Principal.Payout!))
        return w.Principal;
      proven = w.Principal.Payout!;
      var now = DateTime.UtcNow;
      if (LegacyPayoutProof.Refusal(w.Principal, now) is { } refusal)
        return new InvalidWithdrawalOperationException(refusal, WithdrawStatus.Pending, WithdrawalOperations.Reconcile);

      var candidates = LegacyPayoutProof.CandidateRequestIds(id, proven.Attempt);
      var listings = new Dictionary<string, IReadOnlyList<GatewayPayout>?>();
      var allDefinite = true;
      foreach (var candidate in candidates)
      {
        var listed = await WithinLookupTimeout(() =>
          payoutGateway.ListPayoutsByRequestId(candidate, id.ToString("D"), LegacyPayoutProof.ListingFrom(w.Principal)));
        listings[candidate] = listed.IsSuccess() ? listed.SuccessOrDefault() : null;
        // one unknown id already makes the proof impossible: stop asking
        if (listed.IsFailure()) { allDefinite = false; break; }
      }
      (bool Asked, bool Failed, GatewayPayout? Found) byTransferId = (false, false, null);
      if (allDefinite && proven.ConfirmationNumber is { } stored)
      {
        var looked = await WithinLookupTimeout(() => payoutGateway.GetPayoutByTransferId(stored));
        byTransferId = (true, looked.IsFailure(), looked.IsSuccess() ? looked.SuccessOrDefault() : null);
      }
      var evidence = LegacyPayoutProof.Decide(id, candidates, listings, proven.ConfirmationNumber, byTransferId);
      var checkedIds = string.Join(", ", candidates);
      var storedNote = proven.ConfirmationNumber == null ? "" : $" and stored transfer {proven.ConfirmationNumber}";
      var current = $"{id:D}-{proven.Attempt}";
      switch (evidence.Verdict)
      {
        case LegacyPayoutProof.Verdict.Retired:
        {
          var word = (evidence.Found.FirstOrDefault(t => t.RequestId == current)?.GatewayStatus
            ?? evidence.Found.FirstOrDefault()?.GatewayStatus ?? "FAILED").ToUpperInvariant();
          var proof = $"Proven at {now:yyyy-MM-ddTHH:mm:ssZ}: Airwallex has no live or paid zinc-created transfer for this withdrawal. "
            + $"Checked request ids {checkedIds}{storedNote}; transfers found: {LegacyPayoutProof.Describe(evidence.Found)}. "
            + "A payout made by hand on the Airwallex dashboard is not visible to this check: confirm there was none before rejecting.";
          return await this.RecordLegacyProof(id, proven, now, payout => payout with
          {
            GatewayStatus = word, GatewayCheckedAt = now, LastError = proof, ProvenAttempt = proven.Attempt,
          }, (w2, p2) => audit.Pass(p2, AdminAuditPass.ForWithdrawal(w2, AdminAuditTypes.WithdrawalPayoutProvenRetired,
            evidence.Found.Count == 0 ? "no_transfer" : "all_failed", new Dictionary<string, string?>
            {
              ["checkedRequestIds"] = checkedIds,
              ["storedTransferId"] = proven.ConfirmationNumber,
              ["foundTransfers"] = LegacyPayoutProof.Describe(evidence.Found),
              ["checkedAt"] = now.ToString("O"),
              ["gatewayStatus"] = word,
            })));
        }
        case LegacyPayoutProof.Verdict.Paid:
        {
          var settled = evidence.Found.Where(t => t.Outcome == PayoutOutcome.Settled).ToArray();
          // the normal completion path, only when it is unambiguous: exactly one
          // paid transfer, it is the CURRENT attempt, and nothing else is alive
          if (settled.Length == 1 && settled[0].RequestId == current
              && evidence.Found.All(t => t.Id == settled[0].Id || t.Outcome == PayoutOutcome.Failed)
              && (proven.ConfirmationNumber == null || proven.ConfirmationNumber == settled[0].Id))
          {
            var found = settled[0];
            var claimed = await this.RecordLegacyProof(id, proven, now, payout => payout with
            {
              ConfirmationNumber = found.Id, GatewayStatus = found.GatewayStatus?.ToUpperInvariant(), GatewayCheckedAt = now,
              LastError = null, ReconcileAttempts = 0,
            }, (w2, p2) => audit.Pass(p2, AdminAuditPass.ForWithdrawal(w2, AdminAuditTypes.WithdrawalPayoutProvenRetired,
              "found_paid", new Dictionary<string, string?>
              {
                ["checkedRequestIds"] = checkedIds,
                ["storedTransferId"] = proven.ConfirmationNumber,
                ["foundTransfers"] = LegacyPayoutProof.Describe(evidence.Found),
                ["checkedAt"] = now.ToString("O"),
              })), WithdrawStatus.Processing);
            if (claimed.IsFailure() || claimed.SuccessOrDefault().Status.Status != WithdrawStatus.Processing
                || claimed.SuccessOrDefault().Payout?.ConfirmationNumber != found.Id)
              return claimed;
            paid = found;
            break;
          }
          return await this.NoteLegacyProof(id, proven, now,
            $"NOT safe: Airwallex shows a PAID transfer for this withdrawal ({LegacyPayoutProof.Describe(settled)}). The user was already paid: do not reject, cancel or approve; resolve manually.");
        }
        case LegacyPayoutProof.Verdict.Live:
          return await this.NoteLegacyProof(id, proven, now,
            $"NOT safe: Airwallex still has a transfer in flight for this withdrawal ({LegacyPayoutProof.Describe(evidence.Found.Where(t => t.Outcome == PayoutOutcome.InFlight).ToArray())}). Wait for it to settle or fail, then refresh again.");
        default:
          return await this.NoteLegacyProof(id, proven, now,
            $"Could not prove this withdrawal safe: {evidence.Problem} Nothing was changed; refresh again later.");
      }
    }
    // outside the send lock (CompletePayout and its settlement effects are the webhook's own path)
    return await this.CompletePayout(id, paid!.Id, proven.Attempt);
  }

  // The conditional write of a proof: in one transaction, only if the row is
  // still exactly the stuck-Pending row that was looked up (same attempt, same
  // stored transfer id, same gateway word, still not retired). Otherwise the
  // current row is returned unchanged.
  private Task<Result<WithdrawalPrincipal>> RecordLegacyProof(Guid id, WithdrawalPayout proven, DateTime now,
    Func<WithdrawalPayout, WithdrawalPayout> change,
    Func<Withdrawal, WithdrawalPrincipal, Task<Result<WithdrawalPrincipal>>>? audited = null,
    WithdrawStatus? status = null) =>
    transactionManager.Start(() => repo.Get(id, null).NullToError(id.ToString()).ThenAwait(w =>
    {
      var p = w.Principal.Payout;
      if (!LegacyPayoutProof.Applies(w.Principal) || p == null
          || p.Attempt != proven.Attempt || p.ConfirmationNumber != proven.ConfirmationNumber
          || p.GatewayStatus != proven.GatewayStatus || LegacyPayoutProof.IsRetired(p)
          || LegacyPayoutProof.Refusal(w.Principal, now) != null)
        return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);
      var written = repo.Update(null, id, null, status == null ? null : new WithdrawalStatus { Status = status.Value }, null, change(p))
        .NullToError(id.ToString());
      return audited == null ? written : written.ThenAwait(p2 => audited(w, p2));
    }));

  // An inconclusive or unsafe answer: only the diagnostic (what was seen, when)
  // is written, so the admin page explains why nothing changed.
  private Task<Result<WithdrawalPrincipal>> NoteLegacyProof(Guid id, WithdrawalPayout proven, DateTime now, string message) =>
    this.RecordLegacyProof(id, proven, now, p => p with
    {
      GatewayCheckedAt = now, LastError = message.Length > 4096 ? message[..4096] : message,
    });

  // Approve, Reject and Cancel of a Pending legacy PayNow withdrawal that
  // carries payout bookkeeping: an earlier attempt's transfer may still exist
  // (older zinc returned the row to Pending on ANY create failure), so the
  // reserve may not be released or a new attempt sent until that payout is
  // definitively failed — by the gateway, or by the legacy proof above.
  private static Exception? EarlierAttemptRefusal(Withdrawal w, string operation)
  {
    var p = w.Principal;
    if (!LegacyPayoutProof.Applies(p) || p.Payout is not { } payout) return null;
    if (payout.Attempt <= 0 && payout.ConfirmationNumber == null) return null;
    if (LegacyPayoutProof.IsRetired(payout)) return null;
    return new InvalidWithdrawalOperationException(
      $"An earlier PayNow transfer of this withdrawal may still exist at Airwallex. An admin must refresh its status first: zinc has to prove no transfer of it is alive or paid before it can {operation.ToLowerInvariant()} it.",
      p.Status.Status, operation);
  }

  // A gateway call made while holding the send lock never holds it for long: a
  // call cut off at LookupTimeout (or one that throws) is an unknown answer.
  private static async Task<Result<T>> WithinLookupTimeout<T>(Func<Task<Result<T>>> call)
  {
    try
    {
      var task = call();
      var done = await Task.WhenAny(task, Task.Delay(LegacyPayoutProof.LookupTimeout));
      if (done != task)
        return new TimeoutException("The Airwallex lookup did not answer in time.");
      return await task;
    }
    catch (Exception e)
    {
      return e;
    }
  }

  private static Task<Result<int>> GuardEarlierAttempts(Withdrawal w, string operation) =>
    Task.FromResult<Result<int>>(EarlierAttemptRefusal(w, operation) is { } refused ? (Result<int>)refused : 0);

  // A lookup failure that is PERMANENT (every retry fails the same way) is not
  // worth a redelivery: a deterministic 4xx (other than 401/408/429) or a
  // gateway identity mismatch. Everything else — transport errors, timeouts,
  // 5xx, and failures on OUR side of the lookup (token cache, config) — may
  // clear on a retry, and losing a late RETURNED/PAID is worse than a bounded
  // redelivery.
  private static bool IsPermanentLookupFailure(Exception e) =>
    e switch
    {
      PayoutIdentityMismatchException => true,
      HttpRequestException { StatusCode: { } code } =>
        (int)code is >= 400 and < 500
        && code is not (
          System.Net.HttpStatusCode.Unauthorized // expired bearer token: a retry mints a new one
          or System.Net.HttpStatusCode.RequestTimeout
          or System.Net.HttpStatusCode.TooManyRequests
        ),
      _ => false,
    };

  // Clear the strike counter after a confirmed-healthy sweep. Delegated to
  // one conditional single-column UPDATE (still Processing, same attempt) so
  // a webhook that completed or failed the withdrawal during this sweep's
  // gateway lookups is never overwritten by a stale whole-row save; never
  // changes the withdrawal's status.
  private async Task<Result<WithdrawalPrincipal>> ResetReconcileAttempts(
    Guid id,
    WithdrawalPayout payout
  )
  {
    var cleared = await repo.ClearReconcileAttempts(id, payout.Attempt);
    if (cleared.IsFailure())
      return cleared.FailureOrDefault();
    return await repo.Get(id, null).NullToError(id.ToString()).Then(w => w.Principal, Errors.MapNone);
  }

  // Card-refund reconciliation: poll each undecided fragment of the current
  // attempt at the gateway. Settlements/failures are delegated to the same
  // guarded webhook transitions (idempotent). Returns the resulting
  // principal when a decisive transition fired; otherwise null plus
  // HealthyWait — true only when EVERY undecided fragment was looked up and
  // the gateway confirmed it in flight within MaxCardRefundInFlight (caller
  // does not count the sweep), false when anything is genuinely unknown
  // (lookup failed, not found, no refund id, or in flight too long — caller
  // counts the sweep). In-flight answers are recorded on the fragment (raw
  // status, ARN) for the admin page.
  private async Task<(
    Result<WithdrawalPrincipal>? Decisive,
    bool HealthyWait
  )> ReconcileCardRefund(Guid id, WithdrawalPayout payout)
  {
    var allR = await refundRepo.ListByWithdrawal(id);
    if (allR.IsFailure())
      return (allR.FailureOrDefault(), false);
    var prefix = $"{id}-{payout.Attempt}-";
    var fragments = allR
      .SuccessOrDefault()
      .Where(f => f.RequestId.StartsWith(prefix, StringComparison.Ordinal))
      .OrderBy(f => f.RequestId, StringComparer.Ordinal)
      .ToList();

    Result<WithdrawalPrincipal>? decisive = null;
    var now = DateTime.UtcNow;
    var pending = 0;
    var healthy = 0;
    foreach (var fragment in fragments)
    {
      if (fragment.Status != RefundFragmentStatus.Created)
        continue;
      pending++;
      RefundStatus status;
      var refundId = fragment.AirwallexRefundId;
      if (refundId == null)
      {
        // The create response was lost (or the create never landed). Re-drive
        // is bounded to the resend window, so reconciliation must recover it:
        // the COMPLETE fresh list of the intent, matched on the exact request
        // key, intent and amount. A unique match is bound and its listed
        // outcome processed like a callback; nothing listed or an unreadable
        // list is inconclusive; ambiguous evidence is inconclusive too and the
        // strike cap hands it to a human. Never sends anything.
        var listed = await refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId);
        if (listed.IsFailure())
          continue;
        var match = ExactRefund(listed.SuccessOrDefault(), fragment);
        if (match.IsFailure())
          continue;
        if (match.SuccessOrDefault() is not { } found)
        {
          // display-only: when the sweep last looked (rotates the open-payout list)
          await refundRepo.RecordGatewayProgress(fragment.Id, "NOT_FOUND", now, null);
          continue;
        }
        var bound = await this.BindRecoveredRefund(id, fragment, found.Id, WithdrawalOperations.Reconcile);
        if (bound.IsFailure())
          continue;
        refundId = found.Id;
        status = new RefundStatus
        {
          Outcome = found.Outcome,
          ConfirmationNumber = found.Id,
          AcquirerReferenceNumber = found.AcquirerReferenceNumber,
        };
      }
      else
      {
        var lookup = await refundGateway.GetRefundStatus(refundId);
        if (lookup.IsFailure())
          continue;
        status = lookup.SuccessOrDefault();
      }
      switch (status.Outcome)
      {
        case PayoutOutcome.InFlight:
          // display-only bookkeeping; a failed write must not change the
          // decision, the next look records it again
          if (status.GatewayStatus != null || status.AcquirerReferenceNumber != null)
            await refundRepo.RecordGatewayProgress(
              fragment.Id,
              status.GatewayStatus ?? "IN_FLIGHT",
              now,
              status.AcquirerReferenceNumber
            );
          if (
            status.GatewayStatus != null
            && ConfirmedInFlightStatuses.Contains(status.GatewayStatus)
            && now - fragment.CreatedAt <= MaxCardRefundInFlight
          )
            healthy++;
          break;
        case PayoutOutcome.Settled:
          // the same lookup that proves settlement also carries the ARN, so
          // the sweep captures it in one call rather than costing a second
          decisive = await this.SettleRefundFragment(
            id,
            fragment.RequestId,
            refundId,
            payout.Attempt,
            status.AcquirerReferenceNumber
          );
          break;
        case PayoutOutcome.Failed:
          // parking is terminal for this sweep: the remaining fragments'
          // evidence keeps flowing in via webhooks or later sweeps
          return (
            await this.FailRefundFragmentCore(
              id,
              fragment.RequestId,
              refundId,
              "reconciliation: gateway reports the refund terminally failed",
              payout.Attempt
            ),
            false
          );
      }
    }

    return (decisive, decisive == null && pending > 0 && healthy == pending);
  }

  // Admin only: return a parked withdrawal to Pending for another automated
  // attempt. The admin must have verified at the gateway that no live
  // transfer exists — the next approve mints a fresh request id, so
  // requeueing a withdrawal whose transfer is actually alive would double-pay.
  // For the card rail that verification is not left to the admin alone: see
  // GuardCardRequeue, which asks the gateway before anything is written.
  public async Task<Result<WithdrawalPrincipal>> Requeue(Guid id)
  {
    var routed = await RouteLegs(id, _ => RefuseWholePieces("Resolve the individual failed leg; whole-withdrawal requeue is unsafe."));
    if (routed != null) return routed.Value;
    // never while an approve of this withdrawal is sending
    await using var held = await this.SendLock(id);
    var read = await repo.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure())
      return read.FailureOrDefault();
    var current = read.SuccessOrDefault();
    // fail fast on the wrong status before any gateway call; re-checked
    // inside the transaction below against a concurrent change
    var early = await GuardStatus(
      current,
      WithdrawalOperations.Requeue,
      WithdrawStatus.RequireManualIntervention
    );
    if (early.IsFailure())
      return early.FailureOrDefault();

    // the dead slices of the failed attempt(s), released below so the next
    // approve re-plans against a pool they no longer shrink
    List<WithdrawalRefundFragment> release = [];
    if (current.Principal.Record.Method == WithdrawalMethod.CardRefund)
    {
      var guard = await this.GuardCardRelease(current, WithdrawalOperations.Requeue);
      if (guard.IsFailure())
        return guard.FailureOrDefault();
      release = guard.SuccessOrDefault();
    }
    else
    {
      var guard = await this.GuardPayNowManualComplete(current, WithdrawalOperations.Requeue);
      if (guard.IsFailure()) return guard.FailureOrDefault();
    }

    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .DoAwait(
            DoType.MapErrors,
            w =>
              GuardStatus(
                w,
                WithdrawalOperations.Requeue,
                WithdrawStatus.RequireManualIntervention
              )
          )
          .DoAwait(DoType.MapErrors, w => Task.FromResult<Result<int>>(
            w.Principal.Payout?.Attempt == current.Principal.Payout?.Attempt ? 0
              : new InvalidWithdrawalOperationException("The payout attempt changed; reload and retry.",
                w.Principal.Status.Status, WithdrawalOperations.Requeue)))
          .DoAwait(
            DoType.MapErrors,
            w => current.Principal.Record.Method == WithdrawalMethod.CardRefund
              ? this.ReleaseProvenFragments(w, release, WithdrawalOperations.Requeue)
              : Task.FromResult<Result<int>>(0)
          )
          .ThenAwait(w =>
            repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.Pending },
                null,
                w.Principal.Payout == null
                  ? null
                  : w.Principal.Payout with
                  {
                    ConfirmationNumber = null,
                    ReconcileAttempts = 0,
                  }
              )
              .NullToError(id.ToString())
              .ThenAwait(p => audit.Pass(p, AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalRequeue, "requeued",
                new Dictionary<string, string?> { ["releasedFragments"] = release.Count.ToString() })))
          )
    );
  }

  // Money safety for releasing or re-planning a card-refund withdrawal's
  // WHOLE reserve: Reject (the reserve returns to the wallet) and Requeue (the
  // next approve re-plans the FULL net from scratch). Both are only safe when
  // provably no money of this withdrawal has reached (or is on its way to) the
  // user's card. Read-only — it decides, and returns the non-failed fragments
  // to release (mark Failed) so they stop claiming the pool. Every fragment of
  // every attempt is checked against a FRESH, complete gateway listing of its
  // intent. Refused when:
  //   - the gateway cannot be asked (never guess on money);
  //   - a fragment is Settled in zinc: money partially reached the card, but
  //     the reserve was never collected (that only happens when ALL settle) —
  //     an exact partial release needs a fee decision, so a human resolves it
  //     (manual completion with a receipt for the rest);
  //   - any fragment (even one zinc marked Failed) is live at the gateway (a
  //     non-failed refund carries its refund id or request id): its money is
  //     moving, releasing or re-planning pays twice;
  //   - an open fragment holds a refund id the gateway does not list at all:
  //     zinc cannot prove it dead;
  //   - one of the withdrawal's cards carries a non-failed refund that is NOT
  //     a zinc fragment and was created after the withdrawal: almost
  //     certainly an admin paying this withdrawal out by hand on the
  //     dashboard, and releasing or re-planning would pay it again.
  private async Task<Result<List<WithdrawalRefundFragment>>> GuardCardRelease(Withdrawal w, string operation)
  {
    var id = w.Principal.Id;
    var status = w.Principal.Status.Status;
    var verb = operation == WithdrawalOperations.Reject ? "rejecting" : "requeueing";
    Result<List<WithdrawalRefundFragment>> Refuse(string message) =>
      new InvalidWithdrawalOperationException(message, status, operation);

    var fragmentsR = await refundRepo.ListByWithdrawal(id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var fragments = fragmentsR.SuccessOrDefault();
    if (fragments.Any(f => f.Status == RefundFragmentStatus.Settled))
      return Refuse(
        $"This card-refund withdrawal has settled refund fragments — money has partially reached the user's card, so {verb} it (which releases or re-plans the whole amount) would pay twice; resolve it manually"
      );

    var pending = fragments.Where(f => f.Status != RefundFragmentStatus.Failed).ToList();
    var intents = fragments
      .Select(f => f.PaymentIntentId)
      .Distinct(StringComparer.Ordinal)
      .ToList();
    var gatewayR = await this.GatewayRefundsByIntent(intents);
    if (gatewayR.IsFailure())
      return gatewayR.FailureOrDefault();
    var gateway = gatewayR.SuccessOrDefault().Values.SelectMany(x => x).ToList();

    foreach (var f in fragments)
    {
      var atGateway = gateway
        .Where(r =>
          (f.AirwallexRefundId != null && r.Id == f.AirwallexRefundId) || r.RequestId == f.RequestId
        )
        .ToList();
      if (atGateway.Any(r => r.Outcome != PayoutOutcome.Failed))
        return Refuse(
          $"Refund fragment '{f.RequestId}' (SGD {f.Amount:0.00} to payment intent '{f.PaymentIntentId}') exists at Airwallex and has not failed — {verb} would pay it a second time; wait for it to settle or fail, or resolve it manually"
        );
      if (f.Status != RefundFragmentStatus.Failed && f.AirwallexRefundId != null && atGateway.Count == 0)
        return Refuse(
          $"Refund fragment '{f.RequestId}' holds Airwallex refund '{f.AirwallexRefundId}', which Airwallex does not list — zinc cannot prove it dead; resolve it manually"
        );
    }

    // gateway refunds on these cards that no zinc fragment (of ANY
    // withdrawal) accounts for, by refund id or request id
    var live = gateway.Where(r => r.Outcome != PayoutOutcome.Failed).ToList();
    var knownR = await refundRepo.ListByAirwallexRefundIds(live.Select(r => r.Id));
    if (knownR.IsFailure())
      return knownR.FailureOrDefault();
    var knownIds = knownR
      .SuccessOrDefault()
      .Select(f => f.AirwallexRefundId!)
      .ToHashSet(StringComparer.Ordinal);
    foreach (var r in live.Where(r => !knownIds.Contains(r.Id)))
    {
      if (r.RequestId != null)
      {
        var byRequestR = await refundRepo.GetByRequestId(r.RequestId);
        if (byRequestR.IsFailure())
          return byRequestR.FailureOrDefault();
        if (byRequestR.SuccessOrDefault() != null)
          continue;
      }
      // a refund with no creation time cannot be placed before the
      // withdrawal, so it is treated as after it
      if (r.CreatedAt == null || r.CreatedAt >= w.Principal.CreatedAt)
        return Refuse(
          $"Payment intent '{r.PaymentIntentId}' carries Airwallex refund '{r.Id}' (SGD {r.Amount:0.00}) that zinc did not issue, created after this withdrawal — it was most likely paid out by hand on the dashboard, and {verb} would pay it again; resolve it manually"
        );
    }

    return pending;
  }

  // Inside the Reject / Requeue transaction: the fragments GuardCardRelease
  // proved dead must still be the whole story — none settled since, and no
  // non-failed fragment it did not see — then they are marked Failed so they
  // stop claiming the refundable pool. `vetted` null = not a card withdrawal.
  private async Task<Result<int>> ReleaseProvenFragments(
    Withdrawal w,
    List<WithdrawalRefundFragment>? vetted,
    string operation
  )
  {
    if (vetted == null)
      return 0;
    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var fragments = fragmentsR.SuccessOrDefault();
    var vettedIds = vetted.Select(f => f.Id).ToHashSet();
    var open = fragments.Where(f => f.Status != RefundFragmentStatus.Failed).ToList();
    if (open.Any(f => f.Status == RefundFragmentStatus.Settled || !vettedIds.Contains(f.Id)))
      return new InvalidWithdrawalOperationException(
        "The withdrawal's refunds changed while it was being decided — reload it and try again",
        w.Principal.Status.Status,
        operation
      );
    foreach (var fragment in open)
    {
      var failed = await refundRepo.Update(fragment.Id, RefundFragmentStatus.Failed, null, null, null);
      if (failed.IsFailure())
        return failed.FailureOrDefault();
    }
    return open.Count;
  }

  // A Pending card-refund withdrawal owns no live refund (requeue and the
  // failed-plan release only return it to Pending once none is left). If one
  // exists anyway, restoring its reserve could pay twice: refuse, no gateway call.
  private async Task<Result<int>> GuardNoOpenFragments(Withdrawal w, string operation)
  {
    if (w.Principal.Record.Method != WithdrawalMethod.CardRefund)
      return 0;
    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    if (fragmentsR.SuccessOrDefault().Any(f => f.Status != RefundFragmentStatus.Failed))
      return new InvalidWithdrawalOperationException(
        "This card-refund withdrawal still has refunds that are not proven failed; it cannot be cancelled",
        w.Principal.Status.Status,
        operation
      );
    return 0;
  }

  // #8: a legacy reserve promotional credit may back is never approved, on
  // either rail, by an admin or by tin (see LegacyPromoRule). Read inside the
  // claim transaction.
  private async Task<Result<int>> GuardLegacyPromoApprove(Withdrawal w)
  {
    // only a FIRST approval: a re-drive resends a payout already approved, and
    // refusing it (after ordinary spending moved Usable) would strand money in flight
    if (w.Principal.Status.Status != WithdrawStatus.Pending)
      return 0;
    var fundingR = await repo.LegacyFunding(w.Wallet.Id, w.Principal.Id);
    if (fundingR.IsFailure())
      return fundingR.FailureOrDefault();
    var funding = fundingR.SuccessOrDefault()!;
    if (LegacyPromoRule.CanApprove(funding))
      return 0;
    return new InvalidWithdrawalOperationException(
      funding.ReservedFromPromo is { } promo && promo > 0m
        ? $"SGD {promo:0.00} of this withdrawal's reserve is promotional credit, which is never paid out — reject it (the reserve returns to the wallet) or resolve it by hand"
        : $"This wallet holds promotional credit (SGD {funding.Promotional:0.00}) that may fund this withdrawal's reserve; promotional credit is never paid out — reject it (the reserve returns to the wallet) or resolve it by hand",
      w.Principal.Status.Status,
      WithdrawalOperations.Approve
    );
  }

  // Under the send lock: a claim whose plan failed returns to Pending only
  // when it is provably unsent — still this Processing attempt, unconfirmed,
  // with no fragment row of this attempt and no non-failed fragment at all.
  // Anything else (a concurrent request planned or sent meanwhile) keeps it.
  private Task<Result<WithdrawalPrincipal>> ReleaseUnsentClaim(Guid id, WithdrawalPayout claimed) =>
    transactionManager.Start<WithdrawalPrincipal>(async () =>
    {
      var read = await repo.Get(id, null).NullToError(id.ToString());
      if (read.IsFailure())
        return (Result<WithdrawalPrincipal>)read.FailureOrDefault();
      var w = read.SuccessOrDefault();
      var payout = w.Principal.Payout;
      if (w.Principal.Status.Status != WithdrawStatus.Processing || payout == null
          || payout.Attempt != claimed.Attempt || payout.ConfirmationNumber != null)
        return w.Principal;
      var fragmentsR = await refundRepo.ListByWithdrawal(id);
      if (fragmentsR.IsFailure())
        return fragmentsR.FailureOrDefault();
      var prefix = $"{id}-{claimed.Attempt}-";
      if (fragmentsR.SuccessOrDefault().Any(f =>
            f.Status != RefundFragmentStatus.Failed || f.RequestId.StartsWith(prefix, StringComparison.Ordinal)))
        return w.Principal;
      return await repo.Update(null, id, null, new WithdrawalStatus { Status = WithdrawStatus.Pending }, null, null)
        .NullToError(id.ToString());
    });

  // Best-effort: when the open-payout sweep last looked at this card
  // withdrawal (it orders by it, so a row whose fragments cannot be looked up
  // never hogs the head of the list). A conditional single-column update
  // (still this Processing attempt): never flushes other tracked state.
  private async Task StampCardCheck(Guid id, int attempt) =>
    await repo.TouchGatewayCheckedAt(id, attempt);

  // The final send fence, re-read immediately before a refund POST: the
  // withdrawal must still be this Processing, unconfirmed attempt inside the
  // safe resend window, and the fragment must still be the same Created row
  // with no refund id. Returns null when the POST may go, else the status
  // that stopped it. Webhook parks (FailRefundFragment) and the sweep's strike
  // park do not take the send lock, so one POST may still leave in the gap
  // after this read; that refund is live at the gateway, and Reject / Requeue /
  // Complete wait on the lock and see it (GuardCardRelease) before deciding.
  private Task<Result<WithdrawStatus?>> StillSendable(Guid id, WithdrawalPayout claimed, WithdrawalRefundFragment fragment) =>
    transactionManager.Start<WithdrawStatus?>(async () =>
    {
      var read = await repo.Get(id, null).NullToError(id.ToString());
      if (read.IsFailure())
        return (Result<WithdrawStatus?>)read.FailureOrDefault();
      var p = read.SuccessOrDefault().Principal;
      var status = p.Status.Status;
      if (status != WithdrawStatus.Processing || p.Payout is not { } payout || payout.Attempt != claimed.Attempt
          || payout.ConfirmationNumber != null || payout.PostSettlementFailure
          || !LegacyRedrive.InsideWindow(p, DateTime.UtcNow))
        return (WithdrawStatus?)status;
      var current = await refundRepo.GetByRequestId(fragment.RequestId);
      if (current.IsFailure())
        return current.FailureOrDefault();
      var f = current.SuccessOrDefault();
      if (f == null || f.Id != fragment.Id || f.WithdrawalId != id || f.Status != RefundFragmentStatus.Created
          || f.AirwallexRefundId != null || f.Amount != fragment.Amount || f.PaymentIntentId != fragment.PaymentIntentId)
        return (WithdrawStatus?)status;
      return (Result<WithdrawStatus?>)(WithdrawStatus?)null;
    });

  // The unique refund the gateway lists under this fragment's exact request
  // key, with the fragment's own intent and amount. null = none listed (the
  // create never landed). Several, or one that disagrees, is ambiguous
  // evidence: never bound, never a reason to send again.
  private static Result<GatewayRefund?> ExactRefund(List<GatewayRefund> listed, WithdrawalRefundFragment fragment)
  {
    var matches = listed.Where(r => string.Equals(r.RequestId, fragment.RequestId, StringComparison.Ordinal)).ToArray();
    if (matches.Length == 0)
      return (GatewayRefund?)null;
    if (matches.Length > 1 || string.IsNullOrWhiteSpace(matches[0].Id)
        || matches[0].PaymentIntentId != fragment.PaymentIntentId || matches[0].Amount != fragment.Amount)
      return new InvalidWithdrawalOperationException(
        $"Airwallex lists refund key '{fragment.RequestId}' ambiguously or with a different payment intent / amount — nothing was re-sent; resolve it manually",
        WithdrawStatus.Processing,
        WithdrawalOperations.Approve
      );
    return matches[0];
  }

  // A fragment this call did not plan may already exist at the gateway with
  // its create response lost. Look it up in the COMPLETE fresh list of its
  // payment intent: a unique exact match is bound (true = do not send); none
  // listed may be re-sent (false); an unreadable list or ambiguous evidence
  // refuses — nothing is sent blind.
  private async Task<Result<bool>> RecoverLostRefundId(Guid id, WithdrawalRefundFragment fragment, string operation)
  {
    var listed = await refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId);
    if (listed.IsFailure())
      return new RefundGatewayUnavailableException(
        $"Could not list the refunds of payment intent '{fragment.PaymentIntentId}' from Airwallex to check whether refund '{fragment.RequestId}' already exists — nothing was re-sent; try again later",
        listed.FailureOrDefault()
      );
    var match = ExactRefund(listed.SuccessOrDefault(), fragment);
    if (match.IsFailure())
      return match.FailureOrDefault();
    if (match.SuccessOrDefault() is not { } found)
      return false;
    var bound = await this.BindRecoveredRefund(id, fragment, found.Id, operation);
    return bound.IsFailure() ? bound.FailureOrDefault() : true;
  }

  // Store a recovered gateway refund id on its fragment, conditionally: the
  // same Created row of this withdrawal with no (or the same) refund id. A
  // fragment decided meanwhile is left alone — nothing to send either way.
  private Task<Result<int>> BindRecoveredRefund(Guid id, WithdrawalRefundFragment fragment, string refundId, string operation) =>
    transactionManager.Start<int>(async () =>
    {
      var read = await refundRepo.GetByRequestId(fragment.RequestId);
      if (read.IsFailure())
        return (Result<int>)read.FailureOrDefault();
      var f = read.SuccessOrDefault();
      if (f == null || f.Id != fragment.Id || f.WithdrawalId != id
          || (f.AirwallexRefundId != null && f.AirwallexRefundId != refundId))
        return new InvalidWithdrawalOperationException(
          $"Refund fragment '{fragment.RequestId}' changed while its lost refund id was being recovered — nothing was re-sent; reload and retry",
          WithdrawStatus.Processing,
          operation
        );
      if (f.AirwallexRefundId == refundId || f.Status != RefundFragmentStatus.Created)
        return 0;
      var stored = await refundRepo.Update(f.Id, null, refundId, null, null);
      return stored.IsFailure() ? stored.FailureOrDefault() : 1;
    });

  private static bool IsParkedCardRefund(Withdrawal w) =>
    w.Principal.Record.Method == WithdrawalMethod.CardRefund
    && w.Principal.Status.Status == WithdrawStatus.RequireManualIntervention;

  // Money safety for manually completing a parked card-refund withdrawal.
  // The admin attests the full net reached the user by hand; zinc must not
  // let a refund of this withdrawal still be moving at the gateway, or the
  // user is paid twice. Read-only — returns the open (Created) fragments to
  // release. Settled fragments stay Settled: that money genuinely went back
  // to the card and is part of what the admin attests to. Refused when:
  //   - the gateway cannot be asked (never guess on money);
  //   - an open fragment is live at the gateway (a non-failed refund carries
  //     its refund id or request id): its money is moving;
  //   - an open fragment holds a refund id the gateway does not list at all:
  //     zinc cannot prove it dead.
  // Unlike GuardCardRequeue, a hand refund on the dashboard is no reason to
  // refuse — it is usually exactly how the admin paid this withdrawal out.
  private async Task<Result<List<WithdrawalRefundFragment>>> GuardCardManualComplete(
    Withdrawal w
  )
  {
    var status = w.Principal.Status.Status;
    Result<List<WithdrawalRefundFragment>> Refuse(string message) =>
      new InvalidWithdrawalOperationException(message, status, WithdrawalOperations.Complete);

    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var open = fragmentsR
      .SuccessOrDefault()
      .Where(f => f.Status == RefundFragmentStatus.Created)
      .ToList();
    if (open.Count == 0)
      return open;

    var intents = open.Select(f => f.PaymentIntentId).Distinct(StringComparer.Ordinal).ToList();
    var gatewayR = await this.GatewayRefundsByIntent(intents);
    if (gatewayR.IsFailure())
      return gatewayR.FailureOrDefault();
    var gateway = gatewayR.SuccessOrDefault().Values.SelectMany(x => x).ToList();

    foreach (var f in open)
    {
      var atGateway = gateway
        .Where(r =>
          (f.AirwallexRefundId != null && r.Id == f.AirwallexRefundId) || r.RequestId == f.RequestId
        )
        .ToList();
      if (atGateway.Any(r => r.Outcome != PayoutOutcome.Failed))
        return Refuse(
          $"Refund fragment '{f.RequestId}' (SGD {f.Amount:0.00} to payment intent '{f.PaymentIntentId}') exists at Airwallex and has not failed — its money may still be moving, so completing by hand could pay the user twice; wait for it to settle or fail"
        );
      if (f.AirwallexRefundId != null && atGateway.Count == 0)
        return Refuse(
          $"Refund fragment '{f.RequestId}' holds Airwallex refund '{f.AirwallexRefundId}', which Airwallex does not list — zinc cannot prove it dead; resolve it on the Airwallex dashboard first"
        );
    }
    return open;
  }

  // Money safety for manually completing a parked PayNow withdrawal: the
  // current attempt's transfer must be provably not moving money. Settled
  // means it already paid — that is Force complete, not a second payout by
  // hand; in flight means it still may. Refused too when the gateway cannot
  // be asked. Only an authoritative Failed result proves retirement; NotFound
  // may mean a previously submitted create is still being accepted.
  private async Task<Result<int>> GuardPayNowManualComplete(Withdrawal w, string operation = WithdrawalOperations.Complete)
  {
    var payout = w.Principal.Payout;
    if (payout == null)
      return 0;
    var lookup = await payoutGateway.GetPayoutStatus(
      $"{w.Principal.Id}-{payout.Attempt}",
      payout.ConfirmationNumber
    );
    if (lookup.IsFailure())
      return new InvalidWithdrawalOperationException(
        "Could not read this withdrawal's PayNow transfer from Airwallex, so zinc cannot prove it is not moving money — try again later",
        w.Principal.Status.Status,
        operation
      );
    var outcome = lookup.SuccessOrDefault().Outcome;
    if (outcome == PayoutOutcome.Failed)
      return 0;
    return new InvalidWithdrawalOperationException(
      outcome == PayoutOutcome.NotFound
        ? "Airwallex has not found this submitted attempt yet; a delayed create may still succeed. Keep the attempt and reconcile again; do not requeue or pay by hand."
      : outcome == PayoutOutcome.Settled
        ? "Airwallex reports this withdrawal's PayNow transfer as settled — the user was already paid; use Force complete instead"
        : "This withdrawal's PayNow transfer is still in flight at Airwallex — completing by hand could pay the user twice; wait for it to settle or fail",
      w.Principal.Status.Status,
      operation
    );
  }

  // Inside the Complete transaction: mark the fragments GuardCardManualComplete
  // proved dead as Failed. The guard ran outside the transaction, so the
  // fresh read must still be the parked card withdrawal it vetted, with no
  // open fragment the guard did not see — otherwise refuse and let the admin
  // retry against the new state.
  private async Task<Result<int>> ReleaseVettedFragments(
    Withdrawal w,
    List<WithdrawalRefundFragment>? vetted
  )
  {
    var parked = IsParkedCardRefund(w);
    if (!parked && vetted == null)
      return 0;
    Result<int> Changed() =>
      new InvalidWithdrawalOperationException(
        "The withdrawal changed while it was being completed — reload it and try again",
        w.Principal.Status.Status,
        WithdrawalOperations.Complete
      );
    if (!parked || vetted == null)
      return Changed();

    var fragmentsR = await refundRepo.ListByWithdrawal(w.Principal.Id);
    if (fragmentsR.IsFailure())
      return fragmentsR.FailureOrDefault();
    var vettedIds = vetted.Select(f => f.Id).ToHashSet();
    var open = fragmentsR
      .SuccessOrDefault()
      .Where(f => f.Status == RefundFragmentStatus.Created)
      .ToList();
    if (open.Any(f => !vettedIds.Contains(f.Id)))
      return Changed();

    foreach (var fragment in open)
    {
      var failed = await refundRepo.Update(
        fragment.Id,
        RefundFragmentStatus.Failed,
        null,
        null,
        null
      );
      if (failed.IsFailure())
        return failed.FailureOrDefault();
    }
    return open.Count;
  }

  public async Task<Result<WithdrawalPrincipal>> RecordPayoutProgress(
    Guid id, int? attempt, string? transferId, string? gatewayStatus, string? lastError = null)
  {
    var routed = await RouteLegs(id, _ => RefuseWholePieces("A leg identifier is required to update a pieces payout."));
    if (routed != null) return routed.Value;
    await using var held = payoutLock != null && gatewayStatus is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"
      ? await payoutLock.Lock(id) : null;
    return await transactionManager.Start(() => repo.Get(id, null).NullToError(id.ToString()).ThenAwait(w =>
    {
      var p = w.Principal.Payout;
      if (w.Principal.Record.Method != WithdrawalMethod.PayNow || p == null
          || (attempt != null && p.Attempt != attempt)
          || (attempt == null && (transferId == null || p.ConfirmationNumber != transferId))
          || (p.ConfirmationNumber != null && transferId != null && p.ConfirmationNumber != transferId)
          || (p.PostSettlementFailure && gatewayStatus is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"))
          || w.Principal.Complete?.Receipt != null
          || (w.Principal.Status.Status == WithdrawStatus.Completed && gatewayStatus is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"))
          || w.Principal.Status.Status is WithdrawStatus.Rejected or WithdrawStatus.Cancel
          || (p.GatewayStatus is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"
              && gatewayStatus is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED")))
        return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);
      return repo.Update(null, id, null, null, null, p with
      {
        ConfirmationNumber = transferId ?? p.ConfirmationNumber,
        GatewayStatus = gatewayStatus ?? p.GatewayStatus,
        GatewayCheckedAt = DateTime.UtcNow,
        LastError = p.PostSettlementFailure ? p.LastError : lastError is { Length: > 4096 } ? lastError[..4096] : lastError,
      }).NullToError(id.ToString());
    }));
  }

  public async Task<Result<WithdrawalPrincipal>> FailPayout(Guid id, string reason, int? attempt)
  {
    var routed = await RouteLegs(id, _ => RefuseWholePieces("A leg identifier is required to fail a pieces payout."));
    if (routed != null) return routed.Value;
    // Park without collecting or releasing reserve. The admin can explicitly
    // requeue a provably dead transfer, or complete a verified manual payment.
    await using var held = payoutLock == null ? null : await payoutLock.Lock(id);
    return await transactionManager.Start(
      () =>
        repo.Get(id, null)
          .NullToError(id.ToString())
          .ThenAwait(w =>
          {
            var status = w.Principal.Status.Status;
            var payout = w.Principal.Payout;

            if (w.Principal.Complete?.Receipt != null)
              return Stale("A historical failed transfer cannot undo a verified manual payment.");
            // Idempotent failure redelivery cannot reopen a decided attempt.
            if (status is WithdrawStatus.Pending or WithdrawStatus.RequireManualIntervention)
              return Task.FromResult((Result<WithdrawalPrincipal>)w.Principal);

            if (status is not (WithdrawStatus.Processing or WithdrawStatus.Completed))
              // never embed the gateway's failure text: the transaction manager logs this
              return Stale($"failure event for withdrawal '{id}' in '{status}'");

            // a failure event for a superseded attempt must not release the
            // claim of the attempt currently in flight
            if (payout != null && attempt != null && attempt != payout.Attempt)
              return Stale(
                $"failure event for attempt {attempt} of withdrawal '{id}', current attempt is {payout.Attempt}"
              );

            // Retain transfer id and failure diagnostics as evidence for the
            // admin. Completion requires its own explicit settlement proof.
            return repo.Update(
                null,
                id,
                null,
                new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention },
                null,
                payout == null ? null : payout with
                {
                  PostSettlementFailure = status == WithdrawStatus.Completed,
                  GatewayStatus = payout.GatewayStatus is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED" ? payout.GatewayStatus : "FAILED",
                  LastError = status == WithdrawStatus.Completed
                    ? "POST-SETTLEMENT FAILURE: " + reason + " Funds and ledger require manual finance reconciliation. Automated retry and completion are blocked."
                    : reason,
                }
              )
              .NullToError(id.ToString());
          })
    );
  }

  private static Task<Result<WithdrawalPrincipal>> Stale(string message) =>
    Task.FromResult((Result<WithdrawalPrincipal>)new StalePayoutEventException(message));

  private static Task<Result<WithdrawalPrincipal>> RefuseWholePieces(string detail) =>
    Task.FromResult<Result<WithdrawalPrincipal>>(new WithdrawalPiecesException("leg_required", 409, detail));

  private async Task<Result<WithdrawalPrincipal>?> RouteLegs(Guid id,
    Func<IWithdrawalLegService, Task<Result<WithdrawalPrincipal>>> action)
  {
    var read = await repo.Get(id, null);
    if (read.IsFailure()) return (Result<WithdrawalPrincipal>)read.FailureOrDefault();
    if (read.Get()?.Principal.Flow == WithdrawalFlow.Pieces)
      return legService == null ? await RefuseWholePieces("Withdrawal leg handling is unavailable.") : await action(legService);
    return null;
  }

  // A withdrawal is financial evidence from the moment it is created (it
  // reserves wallet money; later it holds payout / refund-fragment / leg
  // history and cascades over them). It is never deleted through a generic
  // API, whatever its flow or status: reject or cancel it instead.
  public Task<Result<Unit?>> Delete(Guid id) =>
    Task.FromResult<Result<Unit?>>(
      new FinancialEvidenceProtectedException(
        "Withdrawal",
        "Withdrawals are financial evidence (reserve, payout and refund history) and cannot be deleted. Reject or cancel the withdrawal instead."
      )
    );

  public Task<Result<WithdrawalSettingsRecord>> GetCurrentSettings()
  {
    return settingsRepo
      .GetCurrent()
      .Then(s => s?.Record ?? WithdrawalSettingsRecord.Default, Errors.MapNone);
  }

  public Task<Result<WithdrawalSettingsPrincipal>> CreateSettings(
    WithdrawalSettingsRecord record
  )
  {
    // the settings row and its audit row in one transaction
    return transactionManager.Start(() => settingsRepo.Create(record)
      .ThenAwait(s => audit.Pass(s, new AdminAuditEntry
      {
        Type = AdminAuditTypes.WithdrawalSettingsCreate, SubjectId = s.Id, SubjectKind = "WithdrawalSettings",
        Details = new Dictionary<string, string?>
        {
          ["cardRefundEnabled"] = record.CardRefundEnabled ? "true" : "false",
          ["payNowMode"] = record.PayNowMode.ToString(),
          ["sweepEnabled"] = record.SweepEnabled ? "true" : "false",
        },
      })));
  }

  // Collects the full reserved amount: net to BunnyBooker (paid out to the
  // user) and fee to the withdrawal-fee account, as two ledger transactions.
  // A disabled fee (0) books only the payout: a "SGD 0.00 fee charged" row
  // would contradict the fee being hidden everywhere else.
  private Task<Result<Withdrawal>> CollectReserve(Withdrawal w, decimal fee)
  {
    var ledger = generator.CompleteWithdrawalRequest(w.Principal.Record, fee) with
    {
      WithdrawalId = w.Principal.Id,
    };
    return walletRepo
      .Withdraw(w.Wallet.Id, ledger.Amount, new WalletMutation(ledger))
      .NullToError(w.Wallet.Id.ToString())
      .ThenAwait(_ => transactionRepository.Create(w.Wallet.Id, ledger))
      .ThenAwait(t =>
      {
        if (fee <= 0)
          return Task.FromResult((Result<TransactionPrincipal>)t);
        var feeLedger = generator.WithdrawalFeeCharge(w.Principal.Record, fee) with
        {
          WithdrawalId = w.Principal.Id,
        };
        return walletRepo
          .Withdraw(w.Wallet.Id, fee, new WalletMutation(feeLedger))
          .NullToError(w.Wallet.Id.ToString())
          .ThenAwait(_ => transactionRepository.Create(w.Wallet.Id, feeLedger));
      }
      )
      .Then(_ => w, Errors.MapNone);
  }

  private Task<Result<TransactionPrincipal>> RestoreReserve(Withdrawal w, TransactionRecord generated)
  {
    var ledger = generated with { WithdrawalId = w.Principal.Id };
    return walletRepo
      .CancelWithdraw(w.Wallet.Id, w.Principal.Record.Amount, new WalletMutation(ledger))
      .NullToError(w.Wallet.Id.ToString())
      .ThenAwait(_ => transactionRepository.Create(w.Wallet.Id, ledger));
  }

  // Withdrawal state machine guard: the operation may only fire from the
  // given statuses (defaults to Pending). Runs inside the surrounding
  // RepeatableRead transaction so the read cannot go stale.
  private static Task<Result<int>> GuardStatus(
    Withdrawal w,
    string operation,
    params WithdrawStatus[] allowed
  )
  {
    if (w.Principal.Payout?.PostSettlementFailure == true)
      return Task.FromResult<Result<int>>(new InvalidWithdrawalOperationException(
        "Airwallex reported a failure after settlement. Funds and ledger need manual finance reconciliation; payout actions are blocked to prevent paying twice.",
        w.Principal.Status.Status, operation));
    if (allowed.Length == 0)
      allowed = [WithdrawStatus.Pending];
    if (allowed.Contains(w.Principal.Status.Status))
      return Task.FromResult((Result<int>)0);
    var r = new InvalidWithdrawalOperationException(
      $"{operation} requires the withdrawal to be in status(es): {string.Join(", ", allowed)}",
      w.Principal.Status.Status,
      operation
    );
    return Task.FromResult((Result<int>)r);
  }
}
