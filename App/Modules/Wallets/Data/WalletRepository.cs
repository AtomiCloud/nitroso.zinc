using App.Error.V1;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Wallets.Data;

public class WalletRepository(MainDbContext db, ILogger<WalletRepository> logger, IOptions<AppOption>? options = null)
  : IWalletRepository
{
  private bool PiecesEnabled => options?.Value.WalletPiecesEnabled == true;
  private readonly WalletPiecesWriter pieces = new(db, logger);

  private async Task<WalletData?> LoadForMoney(Guid id)
  {
    if (!PiecesEnabled) return await db.Wallets.SingleOrDefaultAsync(w => w.Id == id);
    var fresh = await db.Wallets.FromSqlInterpolated($"SELECT * FROM \"Wallets\" WHERE \"Id\" = {id} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync();
    if (fresh == null) return null;
    var tracked = db.Wallets.Local.SingleOrDefault(w => w.Id == id);
    if (tracked == null) { db.Attach(fresh); tracked = fresh; }
    else db.Entry(tracked).CurrentValues.SetValues(fresh);
    return tracked;
  }

  private async Task<LotState?> BeforeMoney(WalletData wallet)
  {
    if (!PiecesEnabled)
    {
      if (PiecesStrictMode.Active)
        throw new PiecesStrictViolationException("Strict piece mode requires App:WalletPiecesEnabled");
      return null;
    }
    if (PiecesStrictMode.Active && wallet.PiecesBroken)
      throw new PiecesStrictViolationException($"Wallet {wallet.Id} pieces are already broken; reconcile before moving money");
    if (global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null)
    {
      pieces.Broken(wallet, "Money operation has no enclosing transaction");
      return null;
    }
    return await pieces.EnsureLots(wallet);
  }

  private void GuardExact(WalletMutation? mutation)
  {
    if (mutation?.Strict != true && mutation?.Picks == null && mutation?.Slices == null) return;
    if (!PiecesEnabled)
      throw new Domain.Exceptions.WithdrawalPiecesException("pieces_not_enabled", 400,
        "An exact piece operation requires wallet pieces to be enabled.");
    if (global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null)
      throw new Domain.Exceptions.WithdrawalPiecesException("pieces_unavailable", 409,
        "An exact piece operation requires an enclosing money transaction.");
  }

  private async Task FinishMoney(WalletData wallet, LotState? state, WalletMutation? mutation, string operation, decimal amount, decimal collect = 0)
  {
    if (PiecesEnabled && PiecesStrictMode.Active && state == null)
      throw new PiecesStrictViolationException($"Wallet {wallet.Id} has no piece state for {operation}");
    if (PiecesEnabled) await pieces.Apply(wallet, state, mutation, operation, amount, collect);
    // A contextual operation is flushed by TransactionRepository.Create so the
    // ledger FK and every wallet/piece change commit in the same transaction.
    if (!PiecesEnabled || mutation == null || (global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null))
      await db.SaveChangesAsync();
  }

  public async Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search)
  {
    try
    {
      logger.LogInformation("Searching for Wallet '{Id}', Limit {Limit}, Skip {Skip}", search.Id, search.Limit, search.Skip);

      var query = db.Wallets.AsQueryable();
      if (!string.IsNullOrWhiteSpace(search.UserId))
        query = query.Where(x => search.UserId == x.UserId);
      if (search.Id is not null)
        query = query.Where(x => search.Id == x.Id);
      var result = await query.Skip(search.Skip).Take(search.Limit).ToArrayAsync();

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Wallet '{Id}', Limit {Limit}, Skip {Skip}", search.Id, search.Limit, search.Skip);
      throw;
    }
  }

  public async Task<Result<Wallet?>> Get(Guid id, string? userId)
  {
    try
    {
      logger.LogInformation(
        "Retrieving Wallet with Id '{Id}' under optional user '{UserId}'",
        id,
        userId
      );
      var wallet = await db
        .Wallets.Include(x => x.User)
        .Where(x => x.Id == id && (userId == null || userId == x.UserId))
        .FirstOrDefaultAsync();
      return wallet?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Wallet with Id: {Id}", id);
      throw;
    }
  }

  public async Task<Result<Wallet?>> GetByUserId(string userId)
  {
    try
    {
      logger.LogInformation("Retrieving Wallet with UserId '{UserId}'", userId);
      var wallet = await db
        .Wallets.Include(x => x.User)
        .Where(x => x.UserId == userId)
        .FirstOrDefaultAsync();
      return wallet?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Wallet with UserId: {UserId}", userId);
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Preparing withdrawal wallet with Id '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      var state = await BeforeMoney(wallet);

      if (wallet.Usable < amount)
        return new InsufficientBalance(
          "Insufficient balance to reserve withdraw",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.Usable.Id
        ).ToException();

      if (state != null && state.Lots.Where(LotEngine.Withdrawable).Sum(l => l.Usable) < amount)
        return new InsufficientBalance(
          "Insufficient withdrawable balance (promotional credit cannot be withdrawn)",
          wallet.UserId, wallet.Id, amount, Accounts.Usable.Id).ToException();

      wallet.Usable -= amount;
      wallet.WithdrawReserve += amount;
      await FinishMoney(wallet, state, mutation, nameof(PrepareWithdraw), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to reserve for withdrawal in wallet with Id: {id} with {amount}",
        id,
        amount
      );
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Withdrawing from wallet with Id '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      // Refresh a possibly stale tracked row BEFORE the pieces upgrade: a
      // reload after it would discard PiecesVersion/PiecesBroken in memory.
      await db.Entry(wallet).ReloadAsync();
      var state = await BeforeMoney(wallet);

      if (wallet.WithdrawReserve < amount)
        return new InsufficientBalance(
          "Insufficient balance to withdraw",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.WithdrawReserve.Id
        ).ToException();

      wallet.WithdrawReserve -= amount;
      await FinishMoney(wallet, state, mutation, nameof(Withdraw), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to withdrawal from wallet with Id: {id} with {amount}",
        id,
        amount
      );
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Reverting withdraw from wallet '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      // Refresh a possibly stale tracked row BEFORE the pieces upgrade: a
      // reload after it would discard PiecesVersion/PiecesBroken in memory.
      await db.Entry(wallet).ReloadAsync();
      var state = await BeforeMoney(wallet);

      if (wallet.WithdrawReserve < amount)
        return new InsufficientBalance(
          "Insufficient balance in withdraw reserve to perform this action",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.WithdrawReserve.Id
        ).ToException();

      wallet.WithdrawReserve -= amount;
      wallet.Usable += amount;
      await FinishMoney(wallet, state, mutation, nameof(CancelWithdraw), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Reverting withdraw from wallet {id} with {amount}", id, amount);
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Depositing into wallet with Id '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      var state = await BeforeMoney(wallet);
      wallet.Usable += amount;
      await FinishMoney(wallet, state, mutation, nameof(Deposit), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to deposit into wallet with Id: {id} with {amount}", id, amount);
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Collecting from wallet with Id '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      var state = await BeforeMoney(wallet);

      if (wallet.Usable < amount)
        return new InsufficientBalance(
          "Insufficient balance to collect",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.Usable.Id
        ).ToException();
      wallet.Usable -= amount;

      await FinishMoney(wallet, state, mutation, nameof(Collect), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Collecting from wallet with Id: {id} with {amount}", id, amount);
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) amount = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);

      logger.LogInformation("Start Booking with wallet '{id}' with {amount}", id, amount);
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      var state = await BeforeMoney(wallet);

      if (wallet.Usable < amount)
        return new InsufficientBalance(
          "Insufficient balance to start booking",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.Usable.Id
        ).ToException();

      wallet.Usable -= amount;
      wallet.BookingReserve += amount;

      await FinishMoney(wallet, state, mutation, nameof(BookStart), amount);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to deposit into wallet with Id: {id} with {amount}", id, amount);
      throw;
    }
  }

  public async Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? mutation = null)
  {
    try
    {
      if (PiecesEnabled) { revert = decimal.Round(revert, 8, MidpointRounding.AwayFromZero); collect = decimal.Round(collect, 8, MidpointRounding.AwayFromZero); }

      logger.LogInformation(
        "End booking with wallet '{id}' with {revert} reverted and {collect} collected",
        id,
        revert,
        collect
      );
      GuardExact(mutation);
      var wallet = await LoadForMoney(id);
      if (wallet is null)
        return wallet?.ToPrincipal();
      var state = await BeforeMoney(wallet);

      var amount = revert + collect;

      if (wallet.BookingReserve < amount)
        return new InsufficientBalance(
          "Insufficient balance to end booking",
          wallet.UserId,
          wallet.Id,
          amount,
          Accounts.BookingReserve.Id
        ).ToException();
      wallet.BookingReserve -= amount;
      wallet.Usable += revert;

      await FinishMoney(wallet, state, mutation, nameof(BookEnd), revert, collect);
      return wallet.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to end booking with wallet '{id}' {revert} reverted and {collect} collected",
        id,
        revert,
        collect
      );
      throw;
    }
  }
}
