using App.StartUp.Options;
using FluentAssertions;
using Xunit;

namespace UnitTest.StartUp;

public class AirwallexEnvironmentGuardTests
{
  private const string Live = "https://api.airwallex.com";
  private const string Demo = "https://api-demo.airwallex.com";

  [Theory]
  [InlineData("raichu", "raichu", Live, Live, true)]
  [InlineData("RAICHU", "raichu", Live, Live, true)]
  [InlineData("raichu", "raichu", Demo, Demo, true)]
  [InlineData("raichu", "pikachu", Live, Demo, false)]
  [InlineData("raichu", null, Live, Demo, false)]
  [InlineData("pikachu", "raichu", Live, Demo, false)]
  [InlineData("pikachu", "pikachu", Live, Live, false)]
  [InlineData("pikachu", "pikachu", Demo, Live, false)]
  [InlineData("pikachu", "pikachu", Live, Demo, false)]
  [InlineData("pikachu", "pikachu", Demo, Demo, true)]
  [InlineData("pichu", "pichu", "https://API.AIRWALLEX.COM/", Demo, false)]
  [InlineData("pichu", "pichu", "https://api.airwallex.com./", Demo, false)]
  [InlineData("pichu", "pichu", "https://files.airwallex.com", Demo, false)]
  [InlineData("pichu", "pichu", "https://API-DEMO.airwallex.com.", Demo, true)]
  [InlineData("lapras", "lapras", Demo, null, true)]
  [InlineData("lapras", "lapras", "http://localhost:8080", null, true)]
  [InlineData("", "", Live, Demo, false)]
  [InlineData(null, null, Live, Demo, false)]
  public void Live_airwallex_is_only_allowed_in_production(string? config, string? env, string? payment, string? http, bool allowed) =>
    AirwallexEnvironmentGuard.IsAllowed(config, env, payment, http).Should().Be(allowed);

  [Theory]
  [InlineData("lapras")]
  [InlineData("pichu")]
  [InlineData("pikachu")]
  [InlineData("tauros")]
  public void Every_non_production_landscape_config_points_at_demo(string landscape)
  {
    var dir = AppContext.BaseDirectory;
    while (dir != null && !File.Exists(Path.Combine(dir, "App", "Config", "settings.yaml")))
      dir = Path.GetDirectoryName(dir);
    dir.Should().NotBeNull("the repo root must be found from the test output folder");
    var yaml = File.ReadAllText(Path.Combine(dir!, "App", "Config", $"settings.{landscape}.yaml"));
    yaml.Should().Contain("BaseAddress: https://api-demo.airwallex.com");
    yaml.Should().NotContain("https://api.airwallex.com");
  }
}
