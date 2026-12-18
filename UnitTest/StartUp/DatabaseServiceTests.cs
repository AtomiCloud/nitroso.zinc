using App.StartUp.Options;
using App.StartUp.Services;
using FluentAssertions;
using Npgsql;

namespace UnitTest.StartUp;

public class DatabaseServiceTests
{
  private static DatabaseOption Opts(string password = "p@ss;word=1") =>
    new()
    {
      Host = "ep-x.ap-southeast-1.aws.neon.tech",
      Port = 5432,
      Database = "zinc-main",
      User = "zinc",
      Password = password,
    };

  [Fact]
  public void Idle_pooled_connections_are_pruned_well_before_a_Neon_suspend()
  {
    var b = new NpgsqlConnectionStringBuilder(DatabaseService.ConnectionString(Opts()));
    b.ConnectionIdleLifetime.Should().Be(60);
    b.ConnectionPruningInterval.Should().Be(10);
    b.MinPoolSize.Should().Be(0);
    // an idle pool drains within ~2 x IdleLifetime (+ one pruning tick);
    // Neon suspends an idle compute after 300 s by default
    (2 * b.ConnectionIdleLifetime + b.ConnectionPruningInterval).Should().BeLessThan(300);
  }

  [Fact]
  public void Connection_details_are_kept_exactly()
  {
    var b = new NpgsqlConnectionStringBuilder(DatabaseService.ConnectionString(Opts()));
    b.Host.Should().Be("ep-x.ap-southeast-1.aws.neon.tech");
    b.Port.Should().Be(5432);
    b.Database.Should().Be("zinc-main");
    b.Username.Should().Be("zinc");
    b.Password.Should().Be("p@ss;word=1");
    b.Pooling.Should().BeTrue();
  }
}
