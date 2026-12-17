using CSharp_Result;

namespace Domain.Wallet;

public interface IWalletRepository
{
  Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search);

  Task<Result<Wallet?>> Get(Guid id, string? userId);

  Task<Result<Wallet?>> GetByUserId(string userId);

  // usable -> withdraw reserve
  Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? mutation = null);

  // deduce withdraw reserve
  Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? mutation = null);

  // withdraw reserve -> usable
  Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? mutation = null);

  // increase usable
  Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? mutation = null);

  // decrease usable
  Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? mutation = null);

  // usable -> booking reserve
  Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? mutation = null);

  // revert: booking reserve -> usable
  // collect: deduct booking reserve
  Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? mutation = null);
}
