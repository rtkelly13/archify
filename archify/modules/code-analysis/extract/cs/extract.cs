#:package Microsoft.CodeAnalysis.CSharp@5.12.0
#:property PublishAot=false
// Facts about a C# tree for Archify's code analysis: files, file-to-file dependencies, function complexity.
// usage: dotnet run CSharpFacts.cs -- <directory> > facts.json      (reads source only; nothing is built or restored)
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

if (args.Length != 1 || !Directory.Exists(args[0])) { Console.Error.WriteLine("usage: dotnet run CSharpFacts.cs -- <directory>"); return 2; }
var ord = StringComparer.Ordinal;
var root = Path.GetFullPath(args[0]);
var texts = new SortedDictionary<string, string>(ord);
var excluded = new SortedDictionary<string, string>(ord);
string Dir(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";
IEnumerable<string> Up(string dir) { for (; ; dir = Dir(dir)) { yield return dir; if (dir == "") yield break; } }

// Inventory. obj is read only for emitted generator output (EmitCompilerGeneratedFiles).
void Read(DirectoryInfo dir)
{
    foreach (var entry in dir.EnumerateFileSystemInfos().Where(e => e.LinkTarget is null))
    {
        var path = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
        if (entry is DirectoryInfo sub) { if (sub.Name is not (".git" or "bin" or "node_modules" or ".vs" or ".idea" or "TestResults" or "artifacts")) Read(sub); }
        else if (Regex.IsMatch(path, @"\.cs(proj)?$|(^|/)Directory\.Build\.props$") && (!Regex.IsMatch(path, "(^|/)obj/") || Regex.IsMatch(path, @"/generated/.*\.cs$")))
            texts[path] = File.ReadAllText(entry.FullName);
    }
}
Read(new DirectoryInfo(root));

// Projects, read as XML: the project file, then each Directory.Build.props above it. MSBuild is not evaluated.
XElement? Xml(string path) { try { return XDocument.Parse(texts[path]).Root; } catch (System.Xml.XmlException) { return null; } }
var projects = new Dictionary<string, Project>();
foreach (var path in texts.Keys.Where(p => p.EndsWith(".csproj")))
{
    var xml = Up(Dir(path)).Select(d => d == "" ? "Directory.Build.props" : d + "/Directory.Build.props").Where(texts.ContainsKey).Prepend(path).Select(Xml).OfType<XElement>().ToList();
    IEnumerable<XElement> All(string name) => xml.SelectMany(x => x.Descendants().Where(e => e.Name.LocalName == name));
    string? Prop(string name) => All(name).Select(e => e.Value.Trim()).FirstOrDefault(v => v != "" && !v.Contains("$("));
    IEnumerable<string> Items(string name, string attribute) => All(name).Select(e => e.Attribute(attribute)?.Value).OfType<string>().SelectMany(v => v.Split(';', StringSplitOptions.TrimEntries));
    var name = Prop("AssemblyName") ?? Path.GetFileNameWithoutExtension(path);
    var frameworks = Prop("TargetFrameworks") ?? Prop("TargetFramework") ?? "";
    var net = Regex.Matches(frameworks, @"\bnet(\d+)\.\d").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
    string Full(string r) => Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(root, Dir(path), r.Replace('\\', '/')))).Replace('\\', '/');
    var packages = Items("PackageReference", "Include").Distinct().ToList();
    var project = new Project(path, Dir(path), name, frameworks,
        [.. Items("ProjectReference", "Include").Select(Full).Where(texts.ContainsKey)], [.. Items("Compile", "Include").Select(Full).Where(texts.ContainsKey)],
        packages, Prop("ImplicitUsings") is "enable" or "true",
        Prop("IsTestProject") is "true" || packages.Any(p => Regex.IsMatch(p, "^(Microsoft.NET.Test.Sdk|xunit|NUnit|MSTest|TUnit)", RegexOptions.IgnoreCase)) || Regex.IsMatch(name, @"(^|[._])Tests?$"),
        net == 0 && frameworks.Contains("netstandard") ? ["NETSTANDARD", "NETSTANDARD2_0", "NETSTANDARD2_0_OR_GREATER"]
            : [.. Enumerable.Range(5, Math.Max(0, (net == 0 ? Environment.Version.Major : net) - 4)).Select(v => $"NET{v}_0_OR_GREATER"), "NET", "NETCOREAPP", $"NET{(net == 0 ? Environment.Version.Major : net)}_0"],
        [.. Items("Compile", "Remove").Where(p => !p.Contains("$(")).Select(p => new Regex("^" + Regex.Escape((Dir(path) + "/").TrimStart('/') + p.Replace('\\', '/')).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*") + "$", RegexOptions.IgnoreCase))]);
    if (!projects.TryAdd(project.Dir, project)) excluded[path] = "second-project-in-directory";
}
// A file belongs to the project in its nearest ancestor directory, as the SDK's default globbing has it.
var loose = new Project("", "", "(no project)", "", [], [], [], false, false, ["NET"], []);
foreach (var file in texts.Keys.Where(p => p.EndsWith(".cs")))
{
    var owner = Up(Dir(file)).Select(projects.GetValueOrDefault).FirstOrDefault(p => p is not null) ?? loose;
    if (file.Contains("/obj/") || file.StartsWith("obj/")) owner.Generated.Add(file);
    else if (Regex.IsMatch(file, @"\.(verified|received)\.cs$")) excluded[file] = "snapshot-file";
    else if (owner.Remove.Any(r => r.IsMatch(file))) excluded[file] = "compile-remove";
    else owner.Files.Add(file);
}
if (loose.Files.Count > 0) projects["\0"] = loose;
foreach (var project in projects.Values)
{   // obj/<configuration>/<framework>/generated/ can exist once per build flavour: keep the last.
    var flavours = project.Generated.ToLookup(f => f[..f.IndexOf("/generated/")]);
    foreach (var file in flavours.OrderBy(g => g.Key, ord).SkipLast(1).SelectMany(g => g)) { project.Generated.Remove(file); excluded[file] = "other-build-flavour"; }
    project.Files.AddRange(project.Generated);
}

// One compilation per project, referenced projects first. Packages are not loaded, so their types stay unbound.
var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Where(p => Regex.IsMatch(Path.GetFileName(p), @"^(System\.|mscorlib|netstandard|Microsoft\.CSharp)")).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
var byPath = projects.Values.ToDictionary(p => p.Path);
var trees = new SortedDictionary<string, SyntaxTree>(ord);
var models = new List<(CSharpCompilation Compilation, List<SyntaxTree> Trees)>();
CSharpCompilation Compile(Project project)
{
    if (project.Compilation is not null) return project.Compilation;
    var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithPreprocessorSymbols(project.Symbols).WithFeatures([new("FileBasedProgram", "true")]);
    SyntaxTree Parse(string f) => CSharpSyntaxTree.ParseText(SourceText.From(texts[f], Encoding.UTF8), options, f);
    var own = project.Files.Select(f => trees[f] = Parse(f)).ToList();
    var usings = project.ImplicitUsings ? "System;System.Collections.Generic;System.IO;System.Linq;System.Net.Http;System.Threading;System.Threading.Tasks" : "";
    project.Compilation = CSharpCompilation.Create(project.Name, [.. own, .. project.Links.Except(project.Files).Select(Parse), CSharpSyntaxTree.ParseText(string.Concat(usings.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(u => $"global using {u};")), options)],
        framework, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    var seen = new HashSet<string> { project.Path };
    void Reference(Project from)
    {   // SDK-style projects also see what their references reference.
        foreach (var target in from.References.Where(seen.Add).Select(r => byPath[r])) { project.Compilation = project.Compilation!.AddReferences(Compile(target).ToMetadataReference()); Reference(target); }
    }
    Reference(project);
    models.Add((project.Compilation!, own));
    return project.Compilation!;
}
foreach (var project in projects.Values) Compile(project);

// C# has no file-level import: a file depends on another when it names a type or member the other declares.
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
int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
long names = 0, unbound = 0;
var references = models.SelectMany(m => m.Trees.AsParallel().AsOrdered().SelectMany(tree =>
{
    var model = m.Compilation.GetSemanticModel(tree);
    var found = new List<(string From, string? To, int Line, string Specifier, string Name)>();
    foreach (var node in tree.GetRoot().DescendantNodes())
    {
        if (node is UsingDirectiveSyntax { Name: { } target })
        {   // A namespace that nothing in the tree declares is an external dependency.
            if (model.GetSymbolInfo(target).Symbol is not { } imported || !imported.Locations.Any(l => l.IsInSource && trees.ContainsKey(l.SourceTree!.FilePath)))
                found.Add((tree.FilePath, null, Line(node), target.ToString(), ""));
            continue;
        }
        var named = node is SimpleNameSyntax { IsVar: false } && !node.Ancestors().Any(a => a is UsingDirectiveSyntax || (a is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(node.Span)));
        // The other kinds refer to a declaration without a name token of their own.
        if (!named && node is not (ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or ElementAccessExpressionSyntax
            or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax)) continue;
        var symbol = Pick(model.GetSymbolInfo(node));
        if (named) { Interlocked.Increment(ref names); if (symbol is null) Interlocked.Increment(ref unbound); }
        if (FileOf(symbol) is not { } to || to == tree.FilePath) continue;
        var type = (symbol as INamedTypeSymbol ?? symbol!.ContainingType)!.OriginalDefinition;
        found.Add((tree.FilePath, to, Line(node), type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None)),
            symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? type.Name : symbol!.Name));
    }
    return found;
})).ToList();
var imports = references.GroupBy(r => (r.From, r.To, Specifier: r.To is null ? r.Specifier : ""))
    .Select(g => new { from = g.Key.From, to = g.Key.To, specifier = g.First().Specifier, kind = "static", line = g.First().Line, resolved = g.Key.To is not null,
        names = g.Key.To is null ? null : g.Select(r => r.Name).Distinct().Order(ord).Take(24).ToList() })
    .OrderBy(i => i.from, ord).ThenBy(i => i.line).ThenBy(i => i.to ?? i.specifier, ord).ToList();

// One record per body, on the scale of Archify's other adapters: 1, then each if, loop, catch, ternary, non-default
// case, switch-expression arm, guard and &&/||. Lambdas count towards their container; local functions do not.
var functions = new List<object>();
foreach (var (file, tree) in trees)
{
    var text = tree.GetText();
    object Range(TextSpan span, LinePosition a, LinePosition b) => new { line = a.Line + 1, column = a.Character + 1, endLine = b.Line + 1, endColumn = b.Character + 1,
        sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString(span)))) };
    void Record(TextSpan span, SyntaxNode body, string name, string[] owners, string kind)
    {
        int complexity = 1, nesting = 0, deepest = text.Lines.GetLinePosition(span.Start).Line + 1;
        void Visit(SyntaxNode node, int depth)
        {
            if (node is LocalFunctionStatementSyntax or BaseTypeDeclarationSyntax) return;
            if (node is IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax or CatchClauseSyntax or ConditionalExpressionSyntax
                or CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax or WhenClauseSyntax or CatchFilterClauseSyntax or SwitchExpressionArmSyntax { Pattern: not DiscardPatternSyntax }
                || node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression) complexity++;
            if (node is IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax
                or TryStatementSyntax or LockStatementSyntax && ++depth > nesting) (nesting, deepest) = (depth, Line(node));
            // An else clause arrives one level inside its if; else-if returns to that if's depth.
            foreach (var child in node.ChildNodes()) Visit(child, node is ElseClauseSyntax && child is IfStatementSyntax ? depth - 1 : depth);
        }
        Visit(body, 0);
        var (a, b) = (text.Lines.GetLinePosition(span.Start), text.Lines.GetLinePosition(span.End));
        functions.Add(new { file, name = name.Split('(')[0], qualname = string.Join('.', [.. owners, name]), syntaxKind = kind, line = a.Line + 1, endLine = b.Line + 1,
            complexity, nesting, deepestLine = deepest, sourceRange = Range(span, a, b) });
    }
    string Parameters(BaseParameterListSyntax? list) => "(" + string.Join(',', (list?.Parameters ?? []).Select(p => Regex.Replace(p.Type?.ToString() ?? "?", @"\s", ""))) + ")";
    string Member(SyntaxNode? node) => node switch { PropertyDeclarationSyntax p => p.Identifier.ValueText, EventDeclarationSyntax e => e.Identifier.ValueText, IndexerDeclarationSyntax i => "this" + Parameters(i.ParameterList), _ => "?" };
    void Walk(SyntaxNode node, string[] owners)
    {
        if (node is BaseTypeDeclarationSyntax type) owners = [.. owners, type.Identifier.ValueText + ((type as TypeDeclarationSyntax)?.TypeParameterList is { } t ? $"`{t.Parameters.Count}" : "")];
        if (node is GlobalStatementSyntax) owners = ["<top-level>", "<locals>"];
        (string? name, SyntaxNode? body) = node switch
        {
            MethodDeclarationSyntax m => (m.ExplicitInterfaceSpecifier?.ToString() + m.Identifier.ValueText + (m.TypeParameterList is { } t ? $"`{t.Parameters.Count}" : "") + Parameters(m.ParameterList), (SyntaxNode?)m.Body ?? m.ExpressionBody),
            ConstructorDeclarationSyntax c => (c.Identifier.ValueText + Parameters(c.ParameterList), (SyntaxNode?)c.Body ?? c.ExpressionBody),
            DestructorDeclarationSyntax d => ("~" + d.Identifier.ValueText + "()", (SyntaxNode?)d.Body ?? d.ExpressionBody),
            OperatorDeclarationSyntax o => ("operator " + o.OperatorToken.ValueText + Parameters(o.ParameterList), (SyntaxNode?)o.Body ?? o.ExpressionBody),
            ConversionOperatorDeclarationSyntax c => ($"{c.ImplicitOrExplicitKeyword.ValueText} operator {c.Type}" + Parameters(c.ParameterList), (SyntaxNode?)c.Body ?? c.ExpressionBody),
            LocalFunctionStatementSyntax l => (l.Identifier.ValueText + Parameters(l.ParameterList), (SyntaxNode?)l.Body ?? l.ExpressionBody),
            PropertyDeclarationSyntax or IndexerDeclarationSyntax => (Member(node) + ".get", node.ChildNodes().OfType<ArrowExpressionClauseSyntax>().FirstOrDefault()),
            AccessorDeclarationSyntax a => (Member(a.Parent?.Parent) + "." + a.Keyword.ValueText, (SyntaxNode?)a.Body ?? a.ExpressionBody),
            _ => (null, null),
        };
        if (body is not null) { Record(node.Span, body, name!, owners, node.Kind().ToString()); owners = [.. owners, name!, "<locals>"]; }
        foreach (var child in node.ChildNodes()) Walk(child, owners);
    }
    // Top-level statements form one synthesized entry point.
    if (tree.GetRoot().ChildNodes().OfType<GlobalStatementSyntax>().ToList() is { Count: > 0 } top)
        Record(TextSpan.FromBounds(top[0].SpanStart, top[^1].Span.End), tree.GetRoot(), "<top-level>", [], "GlobalStatements");
    Walk(tree.GetRoot(), []);
}

var role = projects.Values.SelectMany(p => p.Files.Select(f => (f, r: p.Generated.Contains(f) || Regex.IsMatch(f, @"\.(g|g\.i|generated|Designer)\.cs$", RegexOptions.IgnoreCase)
    || texts[f].AsSpan(0, Math.Min(600, texts[f].Length)).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase) ? "generated" : p.Test ? "test" : "source"))).ToDictionary(x => x.f, x => x.r);
var errors = trees.Select(t => (t.Key, Error: t.Value.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error))).Where(t => t.Error is not null)
    .Select(t => new { path = t.Key, message = $"{t.Error!.Id} line {t.Error.Location.GetLineSpan().StartLinePosition.Line + 1}: {t.Error.GetMessage()}" }).ToList();
Console.Out.WriteLine(JsonSerializer.Serialize(new
{
    schema_version = 1,
    repository = new { language = "cs", adapter = $"roslyn@{typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(3)}", adapterRevision = 1 },
    files = trees.Keys.Select(path => new { path, sourceText = texts[path], loc = texts[path].Split('\n').Length - (texts[path].EndsWith('\n') || texts[path] == "" ? 1 : 0), role = role[path] }),
    packageMarkers = projects.Values.Select(p => p.Path).Where(p => p != ""),
    imports, symbols = Array.Empty<object>(), functions, calls = Array.Empty<object>(),
    unresolved = new { external = imports.Count(i => !i.resolved), outside = 0, unknown = 0, opaque = 0 },
    parse_errors = errors.Count > 0 ? errors : null,
    languageScope = new
    {
        language = "cs",
        projects = projects.Values.Select(p => new { path = p.Path == "" ? null : p.Path, name = p.Name, directory = p.Dir == "" ? "." : p.Dir, test = p.Test, targetFrameworks = p.Frameworks,
            references = p.References, packageReferences = p.Packages, files = p.Files.Order(ord), generatedFiles = p.Generated,
            namespaces = p.Files.ToLookup(f => trees[f].GetRoot().DescendantNodes(n => n is not BaseTypeDeclarationSyntax).OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "")
                .OrderBy(g => g.Key, ord).Select(g => new { name = g.Key, files = g.Order(ord) }) }),
        binding = new { names, unbound },
        excludedFiles = excluded.Select(e => new { file = e.Key, reason = e.Value }),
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
}, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
return 0;

record Project(string Path, string Dir, string Name, string Frameworks, List<string> References, List<string> Links, List<string> Packages, bool ImplicitUsings, bool Test, string[] Symbols, List<Regex> Remove)
{
    public List<string> Files = [], Generated = [];
    public CSharpCompilation? Compilation;
}
