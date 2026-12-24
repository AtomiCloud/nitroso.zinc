using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnitTest.Telemetry;

// Every log call in the source of the app, with the type of each value as the compiler sees it.
public static class LogCalls
{
  // Text: the expression and what it names. Values: the constants it can be, and "= ..." for what is made at run time.
  public sealed record Arg(string Name, ITypeSymbol? Type, object? Constant, string Text, string[] Values)
  {
    public string TypeName => this.Type?.ToDisplayString(NullableFlowState.None) ?? "?";
  }

  public sealed record Call(string File, int Line, string Level, string? Template, Arg[] Args, bool Error)
  {
    public string Class => Path.GetFileNameWithoutExtension(this.File);
    public override string ToString() => $"{this.Class}:{this.Line} {this.Level} \"{this.Template}\"";
  }

  // {Name} in a template
  public static List<string> Names(string template) =>
    [.. System.Text.RegularExpressions.Regex.Matches(template.Replace("{{", "").Replace("}}", ""), @"\{([^{}:,]+)[^{}]*\}").Select(x => x.Groups[1].Value)];

  private static readonly string[] Levels = ["LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical", "Log", "BeginScope"];

  // What the calls in a file give to a parameter of this name. A tuple gives each of its parts.
  public static string[] Given(string type, string parameter)
  {
    var (tree, model) = Sources.Value.Single(x => Path.GetFileNameWithoutExtension(x.Tree.FilePath) == type);
    var given = new List<string>();
    foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
      if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method || method.Parameters.FirstOrDefault(x => x.Name == parameter) is not { } at) continue;
      var arg = call.ArgumentList.Arguments.FirstOrDefault(x => x.NameColon?.Name.Identifier.Text == parameter)
        ?? call.ArgumentList.Arguments.Where((x, i) => i == at.Ordinal && x.NameColon == null).FirstOrDefault();
      if (arg == null) given.Add("= (not given)");
      else given.AddRange((arg.Expression is TupleExpressionSyntax tuple ? tuple.Arguments.Select(x => x.Expression) : [arg.Expression]).SelectMany(x => ValuesOf(x, model)));
    }

    return [.. given.Distinct()];
  }

  private static IEnumerable<string> ValuesOf(ExpressionSyntax value, SemanticModel model) => value switch
  {
    _ when model.GetConstantValue(value) is { HasValue: true, Value: string text } => [text],
    ParenthesizedExpressionSyntax x => ValuesOf(x.Expression, model),
    ConditionalExpressionSyntax x => ValuesOf(x.WhenTrue, model).Concat(ValuesOf(x.WhenFalse, model)),
    _ => [$"= {value}"],
  };

  // a name alone does not say which variable it is
  private static string Origin(ExpressionSyntax value, SemanticModel model) => model.GetSymbolInfo(value).Symbol switch
  {
    IParameterSymbol x => $" (parameter of {Owner(x)})",
    ILocalSymbol x => $" (local of {Owner(x)})",
    { ContainingType: { } type } when value is MemberAccessExpressionSyntax or IdentifierNameSyntax => $" (of {type.Name})",
    _ => "",
  };

  private static string Owner(ISymbol x) => x.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } method ? method.ContainingType.Name : x.ContainingSymbol.Name;

  private static readonly Lazy<(SyntaxTree Tree, SemanticModel Model)[]> Sources = new(() => [.. new[] { "Domain", "App" }.SelectMany(Compile)]);

  private static readonly Lazy<Call[]> Found = new(() => [.. Sources.Value.SelectMany(x => Read(x.Tree, x.Model))]);

  public static Call[] All => Found.Value;

  public static string Root()
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(root.FullName, "App.sln"))) root = root.Parent ?? throw new DirectoryNotFoundException("App.sln");
    return root.FullName;
  }

  private static IEnumerable<(SyntaxTree, SemanticModel)> Compile(string project)
  {
    var folder = Path.Combine(Root(), project);
    var files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
      .Where(x => !Path.GetRelativePath(folder, x).StartsWith("obj") && !Path.GetRelativePath(folder, x).StartsWith("bin") && !x.Contains("Migrations"));
    var options = new CSharpParseOptions(LanguageVersion.CSharp12);
    string[] usings = ["System", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks", "System.Collections.Generic",
      "System.Net.Http.Json", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing",
      "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging"];
    var trees = files.Select(x => CSharpSyntaxTree.ParseText(File.ReadAllText(x), options, x))
      .Append(CSharpSyntaxTree.ParseText(string.Concat(usings.Select(x => $"global using global::{x};\n")), options, "usings")).ToArray();
    // the assemblies this test runs with, without the one that is read
    var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
      .Where(x => Path.GetFileNameWithoutExtension(x) != project).Select(x => MetadataReference.CreateFromFile(x));
    var compilation = CSharpCompilation.Create(project, trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    return trees.Select(x => (x, compilation.GetSemanticModel(x)));
  }

  private static IEnumerable<Call> Read(SyntaxTree tree, SemanticModel model)
  {
    foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
    {
      var name = call.Expression switch
      {
        MemberAccessExpressionSyntax x => x.Name.Identifier.Text,
        MemberBindingExpressionSyntax x => x.Name.Identifier.Text,
        _ => null,
      };
      if (name == null || !Levels.Contains(name)) continue;
      if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol { ContainingNamespace: var space } method || space.ToDisplayString() != "Microsoft.Extensions.Logging") continue;
      var args = call.ArgumentList.Arguments;
      var at = method.Parameters.ToList().FindIndex(x => x.Name is "message" or "messageFormat");
      if (at < 0) { yield return New(null, [], false); continue; }
      var template = model.GetConstantValue(args[at].Expression).Value as string;
      var names = template == null ? [] : Names(template);
      var values = args.Skip(at + 1).ToArray();
      yield return New(template, [.. names.Select((x, i) => i < values.Length ? Value(x, values[i].Expression) : new Arg(x, null, null, "missing", []))],
        at > 0 && method.Parameters.Any(x => x.Name == "exception"));

      Call New(string? text, Arg[] list, bool error) =>
        new(Path.GetRelativePath(Root(), tree.FilePath), tree.GetLineSpan(call.Span).StartLinePosition.Line + 1, name, text, list, error);

      Arg Value(string key, ExpressionSyntax value)
      {
        var type = model.GetTypeInfo(value).Type;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) type = nullable.TypeArguments[0];
        return new Arg(key, type, model.GetConstantValue(value).Value, $"{value}{Origin(value, model)}", [.. ValuesOf(value, model)]);
      }
    }
  }
}
