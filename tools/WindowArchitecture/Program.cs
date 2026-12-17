using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = Path.GetFullPath("src-winui");
var budgetPath = "tools/WindowArchitecture/limits.json";
var windowLines = 0;
var parts = 0;
var smoke = 0;
var shapeTests = 0;
var longMethods = new SortedDictionary<string, int>(StringComparer.Ordinal);
var unguarded = new SortedSet<string>(StringComparer.Ordinal);
var warnings = new List<string>();
var errors = new List<string>();
var release = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: ["NET10_0", "WINDOWS", "TRACE"]);

if (args is ["--self-test"])
{
    var tree = CSharpSyntaxTree.ParseText("class Other {}\npartial class MainWindow\n{\n#if DEBUG\n int probe;\n#endif\n void Go() {}\n}", release);
    var part = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Last();
    if (ActiveLines(part) != 4) throw new InvalidOperationException("Release declaration check failed.");
    CheckGuard(true, "=> await RunUiActionAsync(\"Go\", async () => await Go());");
    CheckGuard(true, "{ await _uiActions.RunAsync(\"Go\", Go); await this.RunUiActionAsync(\"Go\", Go); }");
    CheckGuard(true, "{ try { await Go(); } catch (Exception e) { Log(e); } }");
    CheckGuard(true, "{ try { try { await Go(); } finally { await Clean(); } } catch { } }");
    CheckGuard(false, "{ await RunUiActionAsync(\"Go\", Go); await Lost(); }");
    CheckGuard(false, "{ await Lost(); try { await Go(); } catch { } }");
    CheckGuard(false, "{ try { await Go(); } catch (Exception) { await Lost(); } }");
    CheckGuard(false, "{ try { await Go(); } catch { } finally { await Lost(); } }");
    CheckGuard(false, "{ try { await Go(); } catch (Exception e) when (Known(e)) { } }");
    CheckGuard(false, "{ try { await Go(); } catch (IOException) { } }");
    CheckGuard(false, "{ try { await Go(); } catch { throw; } }");
    CheckGuard(false, "{ async Task Nested() { try { await Go(); } catch { } } await Lost(); }");
    CheckGuard(false, "{ await Other(async () => await RunUiActionAsync(\"Go\", Go)); }");
    CheckGuard(false, "{ await RunUiActionAsync(await Lost(), Go); }");
    CheckGuard(false, "{ await using var stream = Open(); await RunUiActionAsync(\"Go\", Go); }");
    CheckGuard(false, "{ await foreach (var item in Items()) await RunUiActionAsync(\"Go\", Go); }");
    return 0;
}

foreach (var layer in new[] { "App", "Core", "Tests" })
{
    foreach (var file in Sources(Path.Combine(root, "SimpleFile." + layer)))
    {
        var source = File.ReadAllText(file);
        var tree = CSharpSyntaxTree.ParseText(source, release, file);
        var unit = tree.GetCompilationUnitRoot();
        errors.AddRange(tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
        if (layer == "Tests")
        {
            // Warn when a new test reaches into Core implementation text instead of calling it.
            shapeTests += unit.DescendantNodes().OfType<MethodDeclarationSyntax>().Count(m =>
                m.DescendantTokens().Any(t => t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText.Contains("SimpleFile.Core"))
                && m.DescendantTokens().Any(t => t.ValueText is "ReadAllText" or "ReadAllLines"));
            continue;
        }
        if (layer == "Core" && unit.DescendantNodes().Any(n => n is QualifiedNameSyntax or MemberAccessExpressionSyntax
            && n.ToString() is "Microsoft.UI" or "Windows.UI.Xaml" or "global::Microsoft.UI" or "global::Windows.UI.Xaml"))
            errors.Add($"WinUI reference in {file}");
        if (layer == "App" && Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Contains("UiSmoke"))
        {
            smoke += source.Split('\n').Length - (source.EndsWith('\n') ? 1 : 0);
            if (unit.Members.Count != 0 || unit.Usings.Count != 0 || unit.AttributeLists.Count != 0)
                errors.Add($"Debug smoke code present in Release: {file}");
        }
        foreach (var type in unit.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (layer == "App" && type.Identifier.ValueText == "MainWindow")
            {
                windowLines += ActiveLines(type);
                parts++;
            }
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var id = $"{type.Identifier.ValueText}.{method.Identifier.ValueText}({string.Join(",", method.ParameterList.Parameters.Select(p => p.Type))})";
                var span = method.GetLocation().GetLineSpan();
                var length = span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
                if (length > 250) longMethods[id] = length;
                else if (length > 150) warnings.Add($"{id} has {length} lines");
                if (layer == "App" && method.ReturnType.ToString() == "void"
                    && method.Modifiers.Any(SyntaxKind.AsyncKeyword) && !Guarded(method))
                    unguarded.Add(id);
            }
        }
    }
}
var current = new Limits(windowLines, shapeTests, longMethods, unguarded.ToArray());
if (args is ["--report"])
{
    Console.WriteLine(JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
var limit = JsonSerializer.Deserialize<Limits>(File.ReadAllText(budgetPath))!;
Console.WriteLine($"MainWindow: {windowLines}/{limit.WindowLines} handwritten Release lines across {parts} declarations. Smoke sources: {smoke} lines.");
if (parts == 0 || windowLines == 0 || windowLines > limit.WindowLines)
    errors.Add("MainWindow missing or over budget. Move new behavior to a focused owner.");
foreach (var (id, lines) in longMethods)
    if (!limit.LongMethods.TryGetValue(id, out var max) || lines > max)
        errors.Add($"{id} has {lines} lines. Split methods over 250 lines or document a reviewed exception.");
foreach (var id in unguarded.Except(limit.Unguarded))
    errors.Add($"New async void method without an error boundary: {id}");
if (shapeTests > limit.CoreSourceTests)
    warnings.Add("Additional tests read Core source. Prefer executable tests.");
foreach (var warning in warnings) Console.WriteLine($"::warning::{warning}");
foreach (var error in errors) Console.Error.WriteLine($"::error::{error}");
return errors.Count == 0 ? 0 : 1;

static void CheckGuard(bool expected, string body)
{
    var method = (MethodDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("async void Click() " + body)!;
    if (method.ContainsDiagnostics || Guarded(method) != expected)
        throw new InvalidOperationException($"Unexpected event guard result for {body}");
}

static bool InMethod(SyntaxNode node) => node is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax;

static bool Guarded(MethodDeclarationSyntax method)
{
    // Include await using and await foreach. Nested functions have their own exception boundaries.
    var found = false;
    foreach (var token in method.DescendantTokens(InMethod).Where(t => t.IsKind(SyntaxKind.AwaitKeyword)))
    {
        found = true;
        if (token.Parent is AwaitExpressionSyntax { Expression: InvocationExpressionSyntax call }
            && call.Expression.ToString() is "RunUiActionAsync" or "this.RunUiActionAsync" or "RunUi"
                or "this.RunUi" or "_uiActions.RunAsync" or "this._uiActions.RunAsync") continue;

        // A catch only covers its own try block. Recovery and cleanup awaits must
        // have a boundary of their own, which can include an outer try.
        if (!token.Parent!.AncestorsAndSelf().OfType<BlockSyntax>().Any(CatchesFailures)) return false;
    }
    return found;
}

static bool CatchesFailures(BlockSyntax block) =>
    block.Parent is TryStatementSyntax attempt && attempt.Block == block
    && attempt.Catches.Any(c => c.Filter == null && (c.Declaration == null
        || c.Declaration.Type.ToString() is "Exception" or "System.Exception" or "global::System.Exception"))
    && !attempt.Catches.Any(c => c.DescendantNodes(InMethod).Any(n => n is ThrowStatementSyntax or ThrowExpressionSyntax));

static int ActiveLines(ClassDeclarationSyntax type)
{
    var span = type.GetLocation().GetLineSpan();
    var disabled = new HashSet<int>();
    foreach (var trivia in type.DescendantTrivia().Where(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia)))
    {
        var region = trivia.GetLocation().GetLineSpan();
        for (var i = region.StartLinePosition.Line; i <= region.EndLinePosition.Line; i++)
            if (i != region.EndLinePosition.Line || region.EndLinePosition.Character > 0)
                disabled.Add(i);
    }
    return span.EndLinePosition.Line - span.StartLinePosition.Line + 1 - disabled.Count;
}

static IEnumerable<string> Sources(string dir)
{
    foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
        if (!file.EndsWith(".g.cs") && !file.EndsWith(".g.i.cs")) yield return file;
    foreach (var child in Directory.EnumerateDirectories(dir))
        if (Path.GetFileName(child) is not ("bin" or "obj"))
            foreach (var file in Sources(child)) yield return file;
}

record Limits(int WindowLines, int CoreSourceTests, SortedDictionary<string,int> LongMethods, string[] Unguarded);
