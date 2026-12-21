using System.Text.Json;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using App.StartUp.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit.Abstractions;

namespace UnitTest.Wallets;

public class PiecesConversionCountFactAttribute : FactAttribute
{
  public PiecesConversionCountFactAttribute()
  {
    if (Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_PG") == null)
      Skip = "Operator command (D1): set ZINC_PIECES_COUNT_PG; run scripts/local/pieces-conversion-count.sh";
  }
}

// D1 operator command, not a test: the read-only wallet-pieces conversion count (before vs after the
// Bookings-table linking) against the database in ZINC_PIECES_COUNT_PG. Run it through
// scripts/local/pieces-conversion-count.sh. Writes JSON (counts and money totals only) to
// ZINC_PIECES_COUNT_OUT. Every read runs in a READ ONLY transaction that is rolled back.
public class PiecesConversionCountCommand(ITestOutputHelper output)
{
  [PiecesConversionCountFact]
  public async Task Count()
  {
    var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_PG"));
    var option = new DatabaseOption
    {
      Host = cs.Host ?? "", Port = cs.Port, Database = cs.Database ?? "", User = cs.Username ?? "", Password = cs.Password ?? "",
    };
    await using var db = new MainDbContext(new Fixed(option), NullLoggerFactory.Instance);
    var started = DateTime.UtcNow;
    var report = await new WalletPiecesConversionCount(db).Run(progress: output.WriteLine);
    var json = JsonSerializer.Serialize(new { report, seconds = (int)(DateTime.UtcNow - started).TotalSeconds },
      new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    var path = Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_OUT") ?? "pieces-conversion-count.json";
    await File.WriteAllTextAsync(path, json);
    output.WriteLine(json);
  }

  private sealed class Fixed(DatabaseOption option) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new() { [MainDbContext.Key] = option };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
