#:package Microsoft.CodeAnalysis.CSharp@5.12.0
#:package Microsoft.Extensions.FileSystemGlobbing@10.0.16
#:property PublishAot=false
// Facts about a C# tree for Archify's code analysis: files, file-to-file dependencies, function complexity.
// usage: dotnet run extract.cs < sources.json > facts.json          sources.json is {"path/in/tree.cs": "text", ...}
//        dotnet run extract.cs -- <directory> > facts.json         reads the tree itself
// Source text is all it reads: nothing is restored, built or run, and with sources on stdin it opens no file.
//
// Each stage is a function of the one before it:
//   inventory -> projects -> placements (which project owns which file) -> compilations -> dependencies, functions -> facts
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.FileSystemGlobbing;

if (args.Length > 1 || (args.Length == 1 && !Directory.Exists(args[0]))) { Console.Error.WriteLine("usage: dotnet run extract.cs [-- <directory>]"); return 2; }
var ord = StringComparer.Ordinal;
// With sources on stdin the root is only a base for resolving relative paths; a path that leaves it names no source.
var root = Path.GetFullPath(args.Length == 1 ? args[0] : Path.DirectorySeparatorChar + "tree");
string Dir(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";
IEnumerable<string> Ancestors(string dir) => dir == "" ? [""] : Ancestors(Dir(dir)).Prepend(dir);
string Slashes(string path) => path.Replace('\\', '/');

// ---- Inventory: source, project files and Directory.Build.props. obj is read only for emitted generator output.
// Archify captures the sources itself and sends them on stdin; the directory walk is for running this file alone.
IEnumerable<(string Path, string Text)> Inventory(DirectoryInfo dir) => dir.EnumerateFileSystemInfos().Where(e => e.LinkTarget is null).SelectMany(entry =>
    (entry, Path: Slashes(Path.GetRelativePath(root, entry.FullName))) switch
    {
        (DirectoryInfo sub, _) => sub.Name is ".git" or "bin" or "node_modules" or ".vs" or ".idea" or "TestResults" or "artifacts" ? [] : Inventory(sub),
        (_, var path) when Regex.IsMatch(path, @"\.cs(proj)?$|(^|/)Directory\.Build\.props$") && (!Regex.IsMatch(path, "(^|/)obj/") || Regex.IsMatch(path, @"/generated/.*\.cs$"))
            => [(path, File.ReadAllText(entry.FullName))],
        _ => [],
    });
var texts = (args.Length == 1 ? Inventory(new DirectoryInfo(root)) : JsonSerializer.Deserialize<Dictionary<string, string>>(Console.OpenStandardInput())!.Select(f => (Path: f.Key, Text: f.Value)))
    .ToImmutableSortedDictionary(f => f.Path, f => f.Text, ord);

// ---- Projects, read as XML: the project file, then each Directory.Build.props above it. MSBuild is not evaluated.
// A project file is untrusted input: a document type declaration is refused, so no entity is expanded or fetched.
XElement? Xml(string path)
{
    try { return XDocument.Load(XmlReader.Create(new StringReader(texts[path]), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })).Root; }
    catch (XmlException) { return null; }
}
ProjectFile ReadProject(string path)
{
    var dir = Dir(path);
    var xml = Ancestors(dir).Select(d => d == "" ? "Directory.Build.props" : d + "/Directory.Build.props").Where(texts.ContainsKey).Prepend(path).Select(Xml).OfType<XElement>().ToList();
    IEnumerable<XElement> All(string name) => xml.SelectMany(x => x.Descendants().Where(e => e.Name.LocalName == name));
    string? Property(string name) => All(name).Select(e => e.Value.Trim()).FirstOrDefault(v => v != "" && !v.Contains("$("));
    IEnumerable<string> Items(string name, string attribute) => All(name).Select(e => e.Attribute(attribute)?.Value).OfType<string>().SelectMany(v => v.Split(';', StringSplitOptions.TrimEntries));
    ImmutableArray<string> InTree(string item) => [.. Items(item, "Include").Select(r => Slashes(Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(root, dir, Slashes(r)))))).Where(texts.ContainsKey)];
    var name = Property("AssemblyName") ?? Path.GetFileNameWithoutExtension(path);
    var frameworks = Property("TargetFrameworks") ?? Property("TargetFramework") ?? "";
    var packages = Items("PackageReference", "Include").Distinct().ToImmutableArray();
    var removed = new Matcher(StringComparison.OrdinalIgnoreCase);
    foreach (var pattern in Items("Compile", "Remove").Where(p => p != "" && !p.Contains("$(")).Select(Slashes))
        try { removed.AddInclude(pattern); } catch (ArgumentException) { }   // a pattern the matcher refuses removes nothing
    return new(path, dir, name, frameworks, InTree("ProjectReference"), InTree("Compile"), packages, Property("ImplicitUsings") is "enable" or "true",
        // What the project says wins. Otherwise a test framework's own package or the name decides; a package that merely
        // starts with a framework's name (an analyzer shared through Directory.Build.props) does not.
        Test: Property("IsTestProject") is { } declared ? declared.Equals("true", StringComparison.OrdinalIgnoreCase)
            : packages.Any(p => Regex.IsMatch(p, @"^(Microsoft\.NET\.Test\.Sdk|xunit|xunit\.core|xunit\.v3|NUnit|MSTest|MSTest\.TestFramework|TUnit)$", RegexOptions.IgnoreCase)) || Regex.IsMatch(name, @"(^|[._])Tests?$", RegexOptions.IgnoreCase),
        Symbols(frameworks), file => removed.Match("/" + dir, "/" + file).HasMatches);
}
// One target framework per project: the highest netN.M, else netstandard2.0, else the running runtime's.
ImmutableArray<string> Symbols(string frameworks)
{
    var net = Regex.Matches(frameworks, @"\bnet(\d+)\.\d").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
    if (net == 0 && frameworks.Contains("netstandard")) return ["NETSTANDARD", "NETSTANDARD2_0", "NETSTANDARD2_0_OR_GREATER"];
    var major = net == 0 ? Environment.Version.Major : net;
    return [.. Enumerable.Range(5, Math.Max(0, major - 4)).Select(v => $"NET{v}_0_OR_GREATER"), "NET", "NETCOREAPP", $"NET{major}_0"];
}
var read = texts.Keys.Where(p => p.EndsWith(".csproj")).Select(ReadProject).ToList();
var byDir = read.GroupBy(p => p.Dir).ToDictionary(g => g.Key, g => g.First());
var loose = new ProjectFile("", "", "(no project)", "", [], [], [], false, false, ["NET"], _ => false);

// ---- Placement: a file belongs to the project in its nearest ancestor directory, as the SDK's default globbing has it.
Placement Place(string file)
{
    var owner = Ancestors(Dir(file)).Select(byDir.GetValueOrDefault).FirstOrDefault(p => p is not null) ?? loose;
    var generated = file.Contains("/obj/") || file.StartsWith("obj/");
    var excluded = generated ? null : Regex.IsMatch(file, @"\.(verified|received)\.cs$") ? "snapshot-file" : owner.Removes(file) ? "compile-remove" : null;
    return new(file, owner, generated, excluded);
}
string Flavour(string file) => file[..file.IndexOf("/generated/")];
var placed = texts.Keys.Where(p => p.EndsWith(".cs")).Select(Place).ToList();
// obj/<configuration>/<framework>/generated/ can exist once per build flavour: keep the last.
var flavour = placed.Where(p => p.Generated).GroupBy(p => p.Owner).ToDictionary(g => g.Key, g => g.Select(p => Flavour(p.File)).Max(ord));
var placements = placed.Select(p => p.Generated && Flavour(p.File) != flavour[p.Owner] ? p with { Excluded = "other-build-flavour" } : p).ToList();
var excluded = placements.Where(p => p.Excluded is not null).Select(p => (p.File, Reason: p.Excluded!))
    .Concat(read.Where(p => byDir[p.Dir] != p).Select(p => (File: p.Path, Reason: "second-project-in-directory"))).OrderBy(e => e.File, ord).ToList();
var kept = placements.Where(p => p.Excluded is null).OrderBy(p => p.Generated).ToList();
var filesOf = kept.ToLookup(p => p.Owner, p => p.File);
var generatedOf = kept.Where(p => p.Generated).ToLookup(p => p.Owner, p => p.File);
var projects = byDir.Values.Concat(filesOf[loose].Any() ? [loose] : []).ToList();
var byPath = projects.ToDictionary(p => p.Path);

// ---- Compilations: one per project, referenced projects first. Packages are not loaded, so their types stay unbound.
var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Where(p => Regex.IsMatch(Path.GetFileName(p), @"^(System\.|mscorlib|netstandard|Microsoft\.CSharp)")).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
// SDK-style projects also see what their references reference. A reference to a project left out (a second one in its directory) is dropped.
IEnumerable<ProjectFile> Closure(ProjectFile project, ImmutableHashSet<string> seen) => project.References.Where(r => !seen.Contains(r) && byPath.ContainsKey(r)).Select(r => byPath[r])
    .Aggregate((Found: Enumerable.Empty<ProjectFile>(), Seen: seen.Union(project.References)), (acc, p) => (acc.Found.Append(p).Concat(Closure(p, acc.Seen)), acc.Seen)).Found;
var built = new Dictionary<ProjectFile, Built>();   // memo: a project is compiled once, whoever references it
Built Compile(ProjectFile project)
{
    if (built.TryGetValue(project, out var done)) return done;
    var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithPreprocessorSymbols(project.Symbols).WithFeatures([new("FileBasedProgram", "true")]);
    SyntaxTree Parse(string file) => CSharpSyntaxTree.ParseText(SourceText.From(texts[file], Encoding.UTF8), options, file);
    var own = filesOf[project].Select(Parse).ToImmutableArray();
    var usings = project.ImplicitUsings ? "System;System.Collections.Generic;System.IO;System.Linq;System.Net.Http;System.Threading;System.Threading.Tasks" : "";
    var implicitUsings = CSharpSyntaxTree.ParseText(string.Concat(usings.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(u => $"global using {u};")), options);
    var bare = CSharpCompilation.Create(project.Name, [.. own, .. project.Links.Except(filesOf[project]).Select(Parse), implicitUsings], framework,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    built[project] = new(bare, own);   // visible to a reference cycle, which MSBuild would refuse
    return built[project] = new(bare.AddReferences(Closure(project, [project.Path]).Distinct().Select(p => Compile(p).Compilation.ToMetadataReference())), own);
}
var compilations = projects.Select(Compile).ToList();
var trees = compilations.SelectMany(c => c.Trees).ToImmutableSortedDictionary(t => t.FilePath, t => t, ord);
int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

// ---- Dependencies. C# has no file-level import: a file depends on another when it names a type or member the other declares.
string? FileOf(ISymbol? symbol)
{
    if (symbol is IMethodSymbol method) symbol = (method.ReducedFrom ?? method).PartialImplementationPart ?? method.ReducedFrom ?? method;
    if (symbol?.OriginalDefinition is not (INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol) || symbol.OriginalDefinition is not { } definition) return null;
    var files = definition.DeclaringSyntaxReferences.Select(r => r.SyntaxTree.FilePath).Where(trees.ContainsKey).Distinct().Order(ord).ToList();
    // A member is in the file that declares it. A partial type named without a member is in the file named after it.
    return files.Count == 0 ? definition is INamedTypeSymbol ? null : FileOf(definition.ContainingType)
        : files.FirstOrDefault(f => f.EndsWith("/" + definition.Name + ".cs") || f == definition.Name + ".cs") ?? files[0];
}
ISymbol? Pick(SymbolInfo info) => info.Symbol ?? (info.CandidateSymbols.Select(c => c.ContainingType).Distinct(SymbolEqualityComparer.Default).Count() == 1 ? info.CandidateSymbols[0] : null);
bool IsName(SyntaxNode node) => node is SimpleNameSyntax { IsVar: false } && !node.Ancestors().Any(a => a is UsingDirectiveSyntax || (a is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(node.Span)));
// These refer to a declaration without a name token of their own.
bool IsUnnamedUse(SyntaxNode node) => node is ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or ElementAccessExpressionSyntax
    or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax;
// What one node contributes: a use of another file, an external namespace, a name that did not bind, or nothing.
Use? UseAt(SemanticModel model, SyntaxNode node, string from)
{
    if (node is UsingDirectiveSyntax { Name: { } target })   // a namespace that nothing in the tree declares is an external dependency
        return model.GetSymbolInfo(target).Symbol is { } imported && imported.Locations.Any(l => l.IsInSource && trees.ContainsKey(l.SourceTree!.FilePath)) ? null
            : new(from, null, Line(node), target.ToString(), "", Named: false, Bound: true);
    var named = IsName(node);
    if (!named && !IsUnnamedUse(node)) return null;
    var symbol = Pick(model.GetSymbolInfo(node));
    if (FileOf(symbol) is not { } to || to == from) return named ? new(from, from, 0, "", "", named, symbol is not null) : null;
    var type = (symbol as INamedTypeSymbol ?? symbol!.ContainingType)!.OriginalDefinition;
    return new(from, to, Line(node), type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None)),
        symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? type.Name : symbol!.Name, named, Bound: true);
}
bool InsideUsing(SyntaxNode node) => node.Parent is { } parent && parent.AncestorsAndSelf().Any(a => a is UsingDirectiveSyntax);
var uses = compilations.SelectMany(c => c.Trees.AsParallel().AsOrdered().SelectMany(tree =>
    c.Compilation.GetSemanticModel(tree) is var model ? tree.GetRoot().DescendantNodes().Where(n => !InsideUsing(n)).Select(n => UseAt(model, n, tree.FilePath)).OfType<Use>().ToList() : [])).ToList();
var imports = uses.Where(u => u.To != u.From).GroupBy(u => (u.From, u.To, Specifier: u.To is null ? u.Specifier : ""))
    .Select(g => new { from = g.Key.From, to = g.Key.To, specifier = g.First().Specifier, kind = "static", line = g.First().Line, resolved = g.Key.To is not null,
        names = g.Key.To is null ? null : g.Select(u => u.Name).Distinct().Order(ord).Take(24).ToList() })
    .OrderBy(i => i.from, ord).ThenBy(i => i.line).ThenBy(i => i.to ?? i.specifier, ord).ToList();

// ---- Functions. One record per body, on the scale of Archify's other adapters: 1, then each if, loop, catch, ternary,
// non-default case, switch-expression arm, guard and &&/||. Lambdas count towards their container; local functions do not.
bool IsLoopOrIf(SyntaxNode node) => node is IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax;
bool IsBranch(SyntaxNode node) => IsLoopOrIf(node) || node is CatchClauseSyntax or ConditionalExpressionSyntax or CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax or WhenClauseSyntax
    or CatchFilterClauseSyntax or SwitchExpressionArmSyntax { Pattern: not DiscardPatternSyntax } || node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression;
bool IsNesting(SyntaxNode node) => IsLoopOrIf(node) || node is SwitchStatementSyntax or SwitchExpressionSyntax or TryStatementSyntax or LockStatementSyntax;
// Branches below a node, the deepest nesting reached, and the line of the first node that reaches it.
Score Measure(SyntaxNode node, int depth)
{
    if (node is LocalFunctionStatementSyntax or BaseTypeDeclarationSyntax) return new(0, 0, 0);
    var inner = IsNesting(node) ? depth + 1 : depth;
    // An else clause arrives one level inside its if; else-if returns to that if's depth.
    return node.ChildNodes().Select(child => Measure(child, node is ElseClauseSyntax && child is IfStatementSyntax ? inner - 1 : inner))
        .Aggregate(new Score(IsBranch(node) ? 1 : 0, IsNesting(node) ? inner : 0, Line(node)),
            (sum, child) => new(sum.Branches + child.Branches, Math.Max(sum.Nesting, child.Nesting), child.Nesting > sum.Nesting ? child.DeepestLine : sum.DeepestLine));
}
string Parameters(BaseParameterListSyntax? list) => "(" + string.Join(',', (list?.Parameters ?? []).Select(p => Regex.Replace(p.Type?.ToString() ?? "?", @"\s", ""))) + ")";
string Arity(TypeParameterListSyntax? list) => list is null ? "" : $"`{list.Parameters.Count}";
string Member(SyntaxNode? node) => node switch { PropertyDeclarationSyntax p => p.Identifier.ValueText, EventDeclarationSyntax e => e.Identifier.ValueText, IndexerDeclarationSyntax i => "this" + Parameters(i.ParameterList), _ => "?" };
// The name and body of a node that is a function, or nothing.
(string Name, SyntaxNode Body)? Function(SyntaxNode node) => node switch
{
    MethodDeclarationSyntax m => (m.ExplicitInterfaceSpecifier?.ToString() + m.Identifier.ValueText + Arity(m.TypeParameterList) + Parameters(m.ParameterList), (SyntaxNode?)m.Body ?? m.ExpressionBody),
    ConstructorDeclarationSyntax c => (c.Identifier.ValueText + Parameters(c.ParameterList), (SyntaxNode?)c.Body ?? c.ExpressionBody),
    DestructorDeclarationSyntax d => ("~" + d.Identifier.ValueText + "()", (SyntaxNode?)d.Body ?? d.ExpressionBody),
    OperatorDeclarationSyntax o => ("operator " + o.OperatorToken.ValueText + Parameters(o.ParameterList), (SyntaxNode?)o.Body ?? o.ExpressionBody),
    ConversionOperatorDeclarationSyntax c => ($"{c.ImplicitOrExplicitKeyword.ValueText} operator {c.Type}" + Parameters(c.ParameterList), (SyntaxNode?)c.Body ?? c.ExpressionBody),
    LocalFunctionStatementSyntax l => (l.Identifier.ValueText + Parameters(l.ParameterList), (SyntaxNode?)l.Body ?? l.ExpressionBody),
    PropertyDeclarationSyntax or IndexerDeclarationSyntax => (Member(node) + ".get", node.ChildNodes().OfType<ArrowExpressionClauseSyntax>().FirstOrDefault()),
    AccessorDeclarationSyntax a => (Member(a.Parent?.Parent) + "." + a.Keyword.ValueText, (SyntaxNode?)a.Body ?? a.ExpressionBody),
    _ => ("", null),
} is (var name, { } body) ? (name, body) : null;
object Fact(SourceText text, string file, TextSpan span, SyntaxNode body, string name, ImmutableArray<string> owners, string kind)
{
    var (a, b, score) = (text.Lines.GetLinePosition(span.Start), text.Lines.GetLinePosition(span.End), Measure(body, 0));
    return new { file, name = name.Split('(')[0], qualname = string.Join('.', owners.Add(name)), syntaxKind = kind, line = a.Line + 1, endLine = b.Line + 1,
        complexity = 1 + score.Branches, nesting = score.Nesting, deepestLine = score.Nesting == 0 ? a.Line + 1 : score.DeepestLine,
        sourceRange = new { line = a.Line + 1, column = a.Character + 1, endLine = b.Line + 1, endColumn = b.Character + 1,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString(span)))) } };
}
IEnumerable<object> FunctionsIn(SyntaxNode node, SourceText text, string file, ImmutableArray<string> owners)
{
    if (node is BaseTypeDeclarationSyntax type) owners = owners.Add(type.Identifier.ValueText + Arity((type as TypeDeclarationSyntax)?.TypeParameterList));
    if (node is GlobalStatementSyntax) owners = ["<top-level>", "<locals>"];
    var function = Function(node);
    var below = function is var (name, _) ? owners.Add(name).Add("<locals>") : owners;
    return (function is var (n, body) ? [Fact(text, file, node.Span, body, n, owners, node.Kind().ToString())] : Enumerable.Empty<object>())
        .Concat(node.ChildNodes().SelectMany(child => FunctionsIn(child, text, file, below)));
}
// Top-level statements form one synthesized entry point.
IEnumerable<object> TopLevel(SyntaxNode unit, SourceText text, string file) => unit.ChildNodes().OfType<GlobalStatementSyntax>().ToList() is { Count: > 0 } top
    ? [Fact(text, file, TextSpan.FromBounds(top[0].SpanStart, top[^1].Span.End), unit, "<top-level>", [], "GlobalStatements")] : [];
var functions = trees.SelectMany(t => TopLevel(t.Value.GetRoot(), t.Value.GetText(), t.Key).Concat(FunctionsIn(t.Value.GetRoot(), t.Value.GetText(), t.Key, []))).ToList();

// ---- Facts, in the shape of Archify's raw-facts schema.
bool LooksGenerated(string file) => Regex.IsMatch(file, @"\.(g|g\.i|generated|Designer)\.cs$", RegexOptions.IgnoreCase)
    || texts[file].AsSpan(0, Math.Min(600, texts[file].Length)).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase);
var role = kept.ToDictionary(p => p.File, p => p.Generated || LooksGenerated(p.File) ? "generated" : p.Owner.Test ? "test" : "source");
int Lines(string text) => text.Split('\n').Length - (text.EndsWith('\n') || text == "" ? 1 : 0);
string Namespace(string file) => trees[file].GetRoot().DescendantNodes(n => n is not BaseTypeDeclarationSyntax).OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
// An #error directive is the author's message for a configuration this reading did not choose, not a syntax error.
var errors = trees.Select(t => (t.Key, Error: t.Value.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS1029"))).Where(t => t.Error is not null)
    .Select(t => new { path = t.Key, message = $"{t.Error!.Id} line {t.Error.Location.GetLineSpan().StartLinePosition.Line + 1}: {t.Error.GetMessage()}" }).ToList();
using var output = Console.OpenStandardOutput();   // bytes, so the console's code page cannot alter the JSON
JsonSerializer.Serialize(output, new
{
    schema_version = 1,
    repository = new { language = "cs", adapter = $"roslyn@{typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(3)}", adapterRevision = 1 },
    files = trees.Keys.Select(path => new { path, sourceText = texts[path], loc = Lines(texts[path]), role = role[path] }),
    packageMarkers = projects.Select(p => p.Path).Where(p => p != ""),
    imports, symbols = Array.Empty<object>(), functions, calls = Array.Empty<object>(),
    unresolved = new { external = imports.Count(i => !i.resolved), outside = 0, unknown = 0, opaque = 0 },
    parse_errors = errors.Count > 0 ? errors : null,
    languageScope = new
    {
        language = "cs",
        projects = projects.Select(p => new { path = p.Path == "" ? null : p.Path, name = p.Name, directory = p.Dir == "" ? "." : p.Dir, test = p.Test, targetFrameworks = p.Frameworks,
            references = p.References, packageReferences = p.Packages, files = filesOf[p].Order(ord), generatedFiles = generatedOf[p],
            namespaces = filesOf[p].ToLookup(Namespace).OrderBy(g => g.Key, ord).Select(g => new { name = g.Key, files = g.Order(ord) }) }),
        binding = new { names = uses.LongCount(u => u.Named), unbound = uses.LongCount(u => u.Named && !u.Bound) },
        excludedFiles = excluded.Select(e => new { file = e.File, reason = e.Reason }),
        limitations = new[]
        {
            "Project files are read as XML: MSBuild is not evaluated, nothing is restored or built, and conditions are ignored. Properties come from the project file, then from each Directory.Build.props above it.",
            "A file belongs to the project in its nearest ancestor directory. Compile Remove patterns and linked Compile Include files are honoured; EnableDefaultCompileItems=false and other item logic are not.",
            "NuGet packages are not loaded. Names that bind to package types are counted in binding.unbound and produce no edge. The framework comes from the running .NET runtime.",
            "Source generators are not run. Their output is read, with the generated role, when it is on disk under obj/**/generated/ (EmitCompilerGeneratedFiles); otherwise names it declares are unbound.",
            "One target framework is analyzed per project: the highest netN.M, with its preprocessor symbols and no DefineConstants. Code under other #if branches is not read.",
            "An edge means that one file names a type or member another file declares. It does not describe load order, runtime dispatch or reachability.",
            "Calls are not recorded.",
        },
    },
}, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
return 0;

/// <summary>What a project file says. <c>Removes</c> answers whether a Compile Remove pattern takes a file out.</summary>
record ProjectFile(string Path, string Dir, string Name, string Frameworks, ImmutableArray<string> References, ImmutableArray<string> Links, ImmutableArray<string> Packages,
    bool ImplicitUsings, bool Test, ImmutableArray<string> Symbols, Func<string, bool> Removes);
/// <summary>Where one source file goes: its owning project, whether it is emitted generator output, and why it is left out, if it is.</summary>
record Placement(string File, ProjectFile Owner, bool Generated, string? Excluded);
record Built(CSharpCompilation Compilation, ImmutableArray<SyntaxTree> Trees);
/// <summary>One reference found in a file. <c>To</c> is null for an external namespace and equal to <c>From</c> when it only counts towards binding.</summary>
record Use(string From, string? To, int Line, string Specifier, string Name, bool Named, bool Bound);
record Score(int Branches, int Nesting, int DeepestLine);
