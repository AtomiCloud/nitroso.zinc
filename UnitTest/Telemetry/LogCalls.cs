using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnitTest.Telemetry;

// Every log call in the source of the app, with the type of each value as the compiler sees it.
public static class LogCalls
{
  public sealed record Arg(string Name, ITypeSymbol? Type, object? Constant, string Text)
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

  // the constant texts that a file gives to a method of its own, by the position of the argument
  public static string[] Texts(string file, string method, int position)
  {
    var path = Directory.EnumerateFiles(Path.Combine(Root(), "App"), file, SearchOption.AllDirectories).Single(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
    var calls = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
      .Where(x => x.Expression is IdentifierNameSyntax { Identifier.Text: var a } && a == method
        || x.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: var b } && b == method);
    return [.. calls.Where(x => x.ArgumentList.Arguments.Count > position).SelectMany(x => x.ArgumentList.Arguments[position].DescendantNodesAndSelf())
      .OfType<LiteralExpressionSyntax>().Where(x => x.IsKind(SyntaxKind.StringLiteralExpression)).Select(x => x.Token.ValueText).Distinct()];
  }

  private static readonly Lazy<Call[]> Found = new(() => [.. new[] { "Domain", "App" }.SelectMany(Read)]);

  public static Call[] All => Found.Value;

  public static string Root()
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(root.FullName, "App.sln"))) root = root.Parent ?? throw new DirectoryNotFoundException("App.sln");
    return root.FullName;
  }

  private static IEnumerable<Call> Read(string project)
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

    foreach (var tree in trees)
    {
      var model = compilation.GetSemanticModel(tree);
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
        yield return New(template, [.. names.Select((x, i) => i < values.Length ? Value(x, values[i].Expression) : new Arg(x, null, null, "missing"))],
          at > 0 && method.Parameters.Any(x => x.Name == "exception"));

        Call New(string? text, Arg[] list, bool error) =>
          new(Path.GetRelativePath(Root(), tree.FilePath), tree.GetLineSpan(call.Span).StartLinePosition.Line + 1, name, text, list, error);

        Arg Value(string key, ExpressionSyntax value)
        {
          var type = model.GetTypeInfo(value).Type;
          if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) type = nullable.TypeArguments[0];
          return new Arg(key, type, model.GetConstantValue(value).Value, value.ToString());
        }
      }
    }
  }
}
