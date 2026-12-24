namespace App.StartUp;

// Text that may be exported as it is. Each kind makes its own from a closed set, there is no way to wrap any string.
public abstract class SafeText
{
  private protected SafeText(string text) => this.Text = text;

  public string Text { get; }

  public override string ToString() => this.Text;
}

public sealed class RouteName : SafeText
{
  public static readonly RouteName None = new("(no route)");

  private RouteName(string text) : base(text) { }

  // the template in the code, never the path of a request
  public static RouteName Of(Endpoint? endpoint) =>
    endpoint is RouteEndpoint { RoutePattern.RawText: { } text } ? new RouteName(text) : None;
}

public sealed class MethodName : SafeText
{
  public static readonly MethodName Other = new("OTHER");

  private static readonly Dictionary<string, MethodName> All =
    new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }.ToDictionary(x => x, x => new MethodName(x));

  private MethodName(string text) : base(text) { }

  public static MethodName Of(string? method) => method != null && All.TryGetValue(method, out var known) ? known : Other;
}
