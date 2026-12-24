using App.StartUp;
using Domain.Booking;

namespace UnitTest.Telemetry;

public class ExportPolicyTests
{
  private static readonly Guid Id = new("11111111-1111-1111-1111-111111111111");

  public static TheoryData<string, object?, object?> Values => new()
  {
    { "Limit", 5, 5 },
    { "HasMore", true, true },
    { "Id", Id, $"{Id}" },
    { "id", $"{Id}", $"{Id}" },
    { "RequestId", $"{Id}-L2-1", $"{Id}-L2-1" },
    { "UserId", "U3bfj90tnUDRKlL1ZFlzhCHoVgpT", "U3bfj90tnUDRKlL1ZFlzhCHoVgpT" },
    { "IntentId", "int_hkdm5pzq9h1abcdef01", "int_hkdm5pzq9h1abcdef01" },
    { "@Status", BookStatus.Completed, "Completed" },
    { "Status", "Completed", "Completed" },
    { "Failure", "TimeoutException", "TimeoutException" },
    { "Until", new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), "2030-01-02T03:04:05.0000000Z" },
    { "Route", new Known("/things/{id}"), "/things/{id}" },
    // a name that is not listed
    { "Email", "Completed", null },
    { "Whatever", 5, null },
    { "Date", new DateOnly(2030, 1, 2), null },
    // a value that is not in a known form
    { "Name", "field-name", null },
    { "UserId", "field-user", null },
    { "UserId", "80000000", null },
    { "UserId", "field-mail@example.invalid", null },
    { "RequestId", $"{Id} field", null },
    { "RequestId", $"{Id}\n", null },
    { "Id", "a_field_name_without_number", null },
    { "Limit", 5m, null },
    { "Status", new[] { "Completed" }, null },
    { "Status", new InvalidOperationException("field-note"), null },
    { "Status", null, null },
  };

  [Theory]
  [MemberData(nameof(Values))]
  public void A_value_goes_out_under_a_listed_name_and_in_a_known_form(string name, object? value, object? sent) =>
    ExportPolicy.Value(name, value).Should().Be(sent);

  [Fact]
  public void A_file_that_cannot_be_read_gives_no_texts()
  {
    ExportPolicy.Texts("").Should().BeEmpty();
    ExportPolicy.Texts("/none/App.dll").Should().BeEmpty();
    ExportPolicy.Texts(Path.Combine(AppContext.BaseDirectory, "UnitTest.runtimeconfig.json")).Should().BeEmpty();
    ExportPolicy.Texts(typeof(ExportPolicy).Assembly.Location).Should().Contain("{Method} {Route} {Status} {Ms}ms");
  }
}
