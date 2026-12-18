namespace App.Modules.Wallets.Data.Lots;

// Ambient opt-in for money operations that must NOT degrade silently. The
// normal fail-soft rule (a piece problem marks the wallet PiecesBroken and the
// money operation still commits) is right for ordinary traffic, but the
// one-off upgrade cancel moves reserved money back to its exact pieces or does
// nothing at all: in strict mode any condition that would mark the wallet
// broken, skip the piece update (pieces off, wallet already broken) or leave
// container sums different from the wallet throws, so the surrounding database
// transaction rolls back instead of committing wallet/ledger without pieces.
public static class PiecesStrictMode
{
  private static readonly AsyncLocal<int> Depth = new();

  public static bool Active => Depth.Value > 0;

  public static IDisposable Enter()
  {
    Depth.Value++;
    return new Exit();
  }

  private sealed class Exit : IDisposable
  {
    private bool done;
    public void Dispose()
    {
      if (done) return;
      done = true;
      Depth.Value--;
    }
  }
}

public class PiecesStrictViolationException(string message) : Exception(message);
