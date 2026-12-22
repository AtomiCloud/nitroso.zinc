using System.Text.Json;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using App.StartUp.Options;
using Microsoft.EntityFrameworkCore;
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
    await using var db = new ReadOnlyDb(ConnectionString(Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_PG")!, Environment.GetEnvironmentVariable));
    var started = DateTime.UtcNow;
    // ZINC_PIECES_COUNT_ALL=1: replay every wallet, those that already have pieces too (both replays)
    var report = await new WalletPiecesConversionCount(db).Run(progress: output.WriteLine,
      replayAll: Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_ALL") == "1");
    var json = JsonSerializer.Serialize(new { report, seconds = (int)(DateTime.UtcNow - started).TotalSeconds },
      new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    var path = Environment.GetEnvironmentVariable("ZINC_PIECES_COUNT_OUT") ?? "pieces-conversion-count.json";
    await File.WriteAllTextAsync(path, json);
    output.WriteLine(json);
  }

  // ZINC_PIECES_COUNT_PG is a connection string, or "pgenv": built here from PGHOST / PGPORT / PGDATABASE /
  // PGUSER / PGPASSWORD by NpgsqlConnectionStringBuilder, so a password with ';' or quotes is kept intact
  // (the script no longer concatenates it). Either way the session itself is read-only as a backstop:
  // every transaction starts READ ONLY (default_transaction_read_only), whatever the code asks for.
  internal static string ConnectionString(string value, Func<string, string?> env)
  {
    string Required(string name) => env(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is not set");
    var cs = value == "pgenv"
      ? new NpgsqlConnectionStringBuilder
      {
        Host = Required("PGHOST"), Port = int.Parse(env("PGPORT") is { Length: > 0 } p ? p : "5432"),
        Database = Required("PGDATABASE"), Username = Required("PGUSER"), Password = Required("PGPASSWORD"),
      }
      : new NpgsqlConnectionStringBuilder(value);
    const string readOnly = "-c default_transaction_read_only=on";
    cs.Options = string.IsNullOrWhiteSpace(cs.Options) ? readOnly : $"{cs.Options} {readOnly}";
    return cs.ConnectionString;
  }

  // the app's model on a fixed connection string (the app builds its own from DatabaseOption, which
  // cannot carry Options)
  private sealed class ReadOnlyDb(string connectionString)
    : MainDbContext(new Fixed(new DatabaseOption()), NullLoggerFactory.Instance)
  {
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      optionsBuilder.UseLoggerFactory(NullLoggerFactory.Instance).UseNpgsql(connectionString);
  }

  private sealed class Fixed(DatabaseOption option) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new() { [MainDbContext.Key] = option };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}

public class PiecesConversionCountConnectionTests
{
  [Fact]
  public void A_libpq_password_with_separators_survives_and_the_session_is_read_only()
  {
    var env = new Dictionary<string, string?>
    {
      ["PGHOST"] = "db.example", ["PGDATABASE"] = "copy", ["PGUSER"] = "reader", ["PGPASSWORD"] = "p;w'd\"=x",
    };
    var cs = new NpgsqlConnectionStringBuilder(PiecesConversionCountCommand.ConnectionString("pgenv", n => env.GetValueOrDefault(n)));
    (cs.Host, cs.Port, cs.Database, cs.Username, cs.Password).Should().Be(("db.example", 5432, "copy", "reader", "p;w'd\"=x"));
    cs.Options.Should().Be("-c default_transaction_read_only=on");
  }

  [Fact]
  public void An_explicit_connection_string_keeps_its_own_options_and_gains_the_read_only_backstop()
  {
    var cs = new NpgsqlConnectionStringBuilder(PiecesConversionCountCommand.ConnectionString(
      "Host=h;Port=6543;Database=d;Username=u;Password=pw;Options='-c statement_timeout=0'", _ => null));
    cs.Port.Should().Be(6543);
    cs.Options.Should().Be("-c statement_timeout=0 -c default_transaction_read_only=on");
  }

  [Fact]
  public void The_libpq_form_refuses_a_missing_variable()
  {
    var act = () => PiecesConversionCountCommand.ConnectionString("pgenv", _ => null);
    act.Should().Throw<InvalidOperationException>().WithMessage("PGHOST is not set");
  }
}
