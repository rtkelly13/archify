// Facts about an F# tree for Archify's code analysis: files, file-to-file dependencies, function complexity.
// usage: dotnet fsi --quiet extract.fsx < sources.json > facts.json      sources.json is {"path/in/tree.fs": "text", ...}
// Source text is all it reads: nothing is restored, built or run, and it opens no file of the analyzed tree.
//
// Each stage is a function of the one before it:
//   sources -> projects (files in compile order) -> checked projects -> dependencies, functions -> facts
#nowarn "57" // DocumentSource.Custom is marked experimental; it is what lets the compiler read sources from memory
#r "nuget: FSharp.Compiler.Service, 43.10.100"
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml
open System.Xml.Linq
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

type Project = { Path: string; Dir: string; Name: string; Frameworks: string; Files: string list; References: string list; Packages: string list; Test: bool; Defines: string list }
type Use = { From: string; To: string; Line: int; Specifier: string; Name: string }
type Score = { Branches: int; Nesting: int; DeepestLine: int }

let texts = JsonSerializer.Deserialize<Dictionary<string, string>>(Console.OpenStandardInput()) |> Seq.map (fun kv -> kv.Key, kv.Value) |> Seq.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)) |> Map.ofSeq
let slashes (path: string) = path.Replace('\\', '/')
let dirOf (path: string) = match path.LastIndexOf '/' with -1 -> "" | i -> path[.. i - 1]
let rec ancestors dir = if dir = "" then [ "" ] else dir :: ancestors (dirOf dir)
// The tree lives under a root that exists only as a name, never as a directory: relative paths resolve against it,
// and one that leaves it names no source.
let root = Path.Combine(Path.GetTempPath(), "archify-fs-" + Guid.NewGuid().ToString "N")
let absolute (file: string) = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar))
let relative (path: string) = slashes (Path.GetRelativePath(root, path))
let isSource (file: string) = file.EndsWith ".fs" || file.EndsWith ".fsi"

// ---- Projects, read as XML: the project file, then each Directory.Build.props above it. MSBuild is not evaluated.
// A project file is untrusted input: a document type declaration is refused, so no entity is expanded or fetched.
let xml path =
    try Some (XDocument.Load(XmlReader.Create(new StringReader(texts[path]), XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null))).Root)
    with :? XmlException -> None
// One target framework per project: the highest netN.M, else the running runtime's.
let defines (frameworks: string) =
    let net = Regex.Matches(frameworks, @"\bnet(\d+)\.\d") |> Seq.map (fun m -> int m.Groups[1].Value) |> Seq.fold max 0
    if net = 0 && frameworks.Contains "netstandard" then [ "NETSTANDARD"; "NETSTANDARD2_0"; "NETSTANDARD2_0_OR_GREATER" ]
    else
        let major = if net = 0 then Environment.Version.Major else net
        [ for v in 5..major -> $"NET{v}_0_OR_GREATER" ] @ [ "NET"; "NETCOREAPP"; $"NET{major}_0" ]
let readProject (path: string) =
    let dir = dirOf path
    let props = ancestors dir |> List.map (fun d -> if d = "" then "Directory.Build.props" else d + "/Directory.Build.props") |> List.filter texts.ContainsKey
    let documents = path :: props |> List.choose xml
    let all name = documents |> Seq.collect (fun x -> x.Descendants() |> Seq.filter (fun e -> e.Name.LocalName = name))
    let property name = all name |> Seq.map (fun e -> e.Value.Trim()) |> Seq.tryFind (fun v -> v <> "" && not (v.Contains "$("))
    let items name = all name |> Seq.choose (fun e -> e.Attribute(XName.Get "Include") |> Option.ofObj) |> Seq.collect (fun a -> a.Value.Split(';', StringSplitOptions.TrimEntries)) |> List.ofSeq
    let inTree item = items item |> List.map (fun r -> relative (Path.GetFullPath(Path.Combine(root, dir, slashes r)))) |> List.filter texts.ContainsKey |> List.distinct
    let name = property "AssemblyName" |> Option.defaultValue (Path.GetFileNameWithoutExtension path)
    let frameworks = property "TargetFrameworks" |> Option.orElse (property "TargetFramework") |> Option.defaultValue ""
    let packages = items "PackageReference" |> List.distinct
    // What the project says wins. Otherwise a test framework's own package or the name decides.
    let test =
        match property "IsTestProject" with
        | Some declared -> declared.Equals("true", StringComparison.OrdinalIgnoreCase)
        | None -> packages |> List.exists (fun p -> Regex.IsMatch(p, @"^(Microsoft\.NET\.Test\.Sdk|xunit|xunit\.core|xunit\.v3|NUnit|MSTest|MSTest\.TestFramework|TUnit|Expecto|FsUnit|FsUnit\.xUnit|Unquote)$", RegexOptions.IgnoreCase)) || Regex.IsMatch(name, @"(^|[._])Tests?$", RegexOptions.IgnoreCase)
    // F# compiles the files a project lists, in the order it lists them: there is no default globbing.
    { Path = path; Dir = dir; Name = name; Frameworks = frameworks; Files = inTree "Compile" |> List.filter isSource; References = inTree "ProjectReference" |> List.filter (fun r -> r.EndsWith ".fsproj")
      Packages = packages; Test = test; Defines = defines frameworks }
let declared = texts.Keys |> Seq.filter (fun p -> p.EndsWith ".fsproj") |> Seq.map readProject |> List.ofSeq
let sourceFiles = texts.Keys |> Seq.filter isSource |> List.ofSeq
// Without any project file the sources are one project, in path order.
let projects = if declared.IsEmpty && not sourceFiles.IsEmpty then [ { Path = ""; Dir = ""; Name = "(no project)"; Frameworks = ""; Files = sourceFiles; References = []; Packages = []; Test = false; Defines = defines "" } ] else declared
let byPath = projects |> List.map (fun p -> p.Path, p) |> Map.ofList
// A file listed by several projects belongs to the first; one no project lists is not compiled.
let owner = projects |> List.collect (fun p -> p.Files |> List.map (fun f -> f, p)) |> List.distinctBy fst |> Map.ofList
let excluded = sourceFiles |> List.filter (owner.ContainsKey >> not) |> List.map (fun f -> {| file = f; reason = "not-in-a-project" |})
let files = sourceFiles |> List.filter owner.ContainsKey

// ---- Checking: one project at a time, referenced projects first, sources served from memory. Packages are not loaded.
let checker = FSharpChecker.Create(keepAssemblyContents = false, documentSource = DocumentSource.Custom(fun path -> async { return texts.TryFind(relative path) |> Option.map SourceText.ofString }))
let framework =
    (AppContext.GetData "TRUSTED_PLATFORM_ASSEMBLIES" :?> string).Split Path.PathSeparator
    |> Array.filter (fun p -> Regex.IsMatch(Path.GetFileName p, @"^(System\.|mscorlib|netstandard|Microsoft\.CSharp)"))
let output (project: Project) = Path.Combine(root, ".out", string (List.findIndex ((=) project) projects) + "-" + project.Name + ".dll")
let options =
    let built = Dictionary<string, FSharpProjectOptions option>()
    let rec build (project: Project) : FSharpProjectOptions option =
        match built.TryGetValue project.Path with
        | true, known -> known   // None while in progress: a reference cycle, which MSBuild would refuse
        | _ ->
            built[project.Path] <- None
            let rec closure seen (p: Project) = p.References |> List.filter (fun r -> byPath.ContainsKey r && not (Set.contains r seen)) |> List.collect (fun r -> byPath[r] :: closure (Set.add r seen) byPath[r])
            let references = closure (Set.singleton project.Path) project |> List.distinct |> List.choose (fun p -> build p |> Option.map (fun o -> p, o))
            let made =
                { ProjectFileName = absolute (if project.Path = "" then "loose.fsproj" else project.Path); ProjectId = None
                  SourceFiles = project.Files |> List.map absolute |> Array.ofList
                  OtherOptions = [| yield! [ "--noframework"; "--targetprofile:netcore"; "--nowarn:3186"; "-o:" + output project; "-r:" + typeof<list<int>>.Assembly.Location ]
                                    for d in project.Defines -> "--define:" + d
                                    for r in framework -> "-r:" + r
                                    for (p, _) in references -> "-r:" + output p |]
                  ReferencedProjects = [| for (p, o) in references -> FSharpReferencedProject.FSharpReference(output p, o) |]
                  IsIncompleteTypeCheckEnvironment = false; UseScriptResolutionRules = false; LoadTime = DateTime(2000, 1, 1)
                  UnresolvedReferences = None; OriginalLoadReferences = []; Stamp = Some 1L }
            built[project.Path] <- Some made
            Some made
    projects |> List.choose (fun p -> build p |> Option.map (fun o -> p, o))
let checkedProjects = options |> List.map (fun (p, o) -> p, o, checker.ParseAndCheckProject o |> Async.RunSynchronously)
let trees =
    options |> List.collect (fun (p, o) ->
        let parsing = fst (checker.GetParsingOptionsFromProjectOptions o)
        p.Files |> List.filter (fun f -> owner[f] = p) |> List.map (fun f -> f, checker.ParseFile(absolute f, SourceText.ofString texts[f], parsing) |> Async.RunSynchronously))
    |> Map.ofList

// ---- Dependencies: a file depends on another when it names a module, type, case, field, function or member the other declares.
let fullName (symbol: FSharpSymbol) =
    match symbol with
    | :? FSharpEntity as e -> e.TryFullName |> Option.defaultWith (fun () -> (try e.AccessPath + "." with _ -> "") + e.DisplayName)
    | _ -> (try symbol.FullName with _ -> symbol.DisplayName)
// Where a signature file declares a name, the dependency is on the implementation file beside it.
let implementation (file: string) = if file.EndsWith ".fsi" && texts.ContainsKey(file.Substring(0, file.Length - 1)) then file.Substring(0, file.Length - 1) else file
let declaration (symbol: FSharpSymbol) =
    let located =
        match symbol with
        | :? FSharpEntity as e when not e.IsNamespace -> Some (fullName e)
        | :? FSharpMemberOrFunctionOrValue as v when v.IsModuleValueOrMember -> v.DeclaringEntity |> Option.map fullName
        | :? FSharpUnionCase as c -> Some (fullName c.ReturnType.TypeDefinition)
        | :? FSharpField as f -> f.DeclaringEntity |> Option.map fullName
        | :? FSharpActivePatternCase as a -> Some a.Group.DeclaringEntity.Value.FullName
        | _ -> None
    match located, (try symbol.ImplementationLocation |> Option.orElse symbol.DeclarationLocation with _ -> None) with
    | Some specifier, Some range when texts.ContainsKey(relative range.FileName) -> Some (implementation (relative range.FileName), specifier)
    | _ -> None
let uses =
    checkedProjects |> List.collect (fun (_, _, results) ->
        results.GetAllUsesOfAllSymbols() |> Seq.filter (fun u -> not u.IsFromDefinition) |> Seq.choose (fun u ->
            let from = relative u.FileName
            match (try declaration u.Symbol with _ -> None) with
            | Some (target, specifier) when target <> implementation from && owner.ContainsKey from && owner.ContainsKey target -> Some { From = from; To = target; Line = u.Range.StartLine; Specifier = specifier; Name = u.Symbol.DisplayName }
            | _ -> None) |> List.ofSeq)
// An open of a namespace or module that nothing in the tree declares is an external dependency.
let longName (ids: LongIdent) = ids |> List.map (fun i -> i.idText) |> String.concat "."
let nodes (tree: FSharpParseFileResults) = ParsedInput.fold (fun acc path node -> (path, node) :: acc) [] tree.ParseTree |> List.rev
let allNodes = trees |> Map.map (fun _ tree -> nodes tree)
let declaredNames =
    allNodes |> Map.toSeq |> Seq.collect (fun (_, ns) -> ns |> Seq.collect (fun (path, node) ->
        match node with
        | SyntaxNode.SynModuleOrNamespace(SynModuleOrNamespace(longId = ids)) -> [ for n in 1 .. ids.Length -> longName (List.take n ids) ]
        | SyntaxNode.SynModule(SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = ids))) -> [ longName ids ]
        | _ -> [])) |> Set.ofSeq
let isDeclared (name: string) = declaredNames.Contains name || declaredNames |> Set.exists (fun d -> d.EndsWith("." + name) || name.EndsWith("." + d))
let externals =
    allNodes |> Map.toList |> List.collect (fun (file, ns) -> ns |> List.choose (fun (_, node) ->
        match node with
        | SyntaxNode.SynModule(SynModuleDecl.Open(target = SynOpenDeclTarget.ModuleOrNamespace(longId = SynLongIdent(id = ids)); range = range)) when not (isDeclared (longName ids)) -> Some (file, longName ids, range.StartLine)
        | _ -> None)) |> List.distinctBy (fun (file, name, _) -> file, name)
let imports =
    [ for ((from, target), group) in uses |> List.groupBy (fun u -> u.From, u.To) ->
        let first = group |> List.minBy (fun u -> u.Line, u.Specifier)   // the checker's order of uses is not fixed
        {| from = from; ``to`` = target; specifier = first.Specifier; kind = "static"; line = first.Line; resolved = true
           names = group |> List.map (fun u -> u.Name) |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> List.truncate 24 |}
      for (file, name, line) in externals -> {| from = file; ``to`` = null; specifier = name; kind = "static"; line = line; resolved = false; names = Unchecked.defaultof<string list> |} ]
    |> List.sortWith (fun a b -> compare (a.from, a.line, (if isNull a.``to`` then a.specifier else a.``to``)) (b.from, b.line, (if isNull b.``to`` then b.specifier else b.``to``)))

// ---- Functions. One record per function or member, on the scale of Archify's other adapters: 1, then each if, loop,
// match or handler case that is not a wildcard, guard and &&/||. Lambdas count towards their container; named local functions do not.
let functionName (binding: SynBinding) =
    let (SynBinding(valData = SynValData(memberFlags = flags); headPat = pattern; expr = body)) = binding
    let rec named pattern =
        match pattern with
        | SynPat.LongIdent(longDotId = SynLongIdent(id = ids); argPats = args) ->
            let hasArguments = match args with SynArgPats.Pats [] -> false | _ -> true
            if hasArguments || flags.IsSome then Some ((if flags.IsSome && ids.Length > 1 then List.tail ids else ids) |> longName) else None
        | SynPat.Named(ident = SynIdent(ident, _)) -> (match body with SynExpr.Lambda _ | SynExpr.MatchLambda _ -> Some ident.idText | _ when flags.IsSome -> Some ident.idText | _ -> None)
        | SynPat.Paren(pat = inner) | SynPat.Typed(pat = inner) | SynPat.Attrib(pat = inner) -> named inner
        | _ -> None
    named pattern
let isFunction node = match node with SyntaxNode.SynBinding b -> (functionName b).IsSome | _ -> false
let isNesting node =
    match node with
    | SyntaxNode.SynExpr(SynExpr.IfThenElse _ | SynExpr.Match _ | SynExpr.MatchBang _ | SynExpr.MatchLambda _ | SynExpr.TryWith _ | SynExpr.TryFinally _) -> true
    | SyntaxNode.SynExpr(SynExpr.While _ | SynExpr.WhileBang _ | SynExpr.For _ | SynExpr.ForEach _) -> true
    | _ -> false
// An elif arrives as an if in its parent's else branch; it stays at that if's depth.
let continuesIf (path: SyntaxNode list) node =
    match node, path with
    | SyntaxNode.SynExpr(SynExpr.IfThenElse(range = range)), SyntaxNode.SynExpr(SynExpr.IfThenElse(elseExpr = Some other)) :: _ -> other.Range = range
    | _ -> false
let branches node =
    match node with
    | SyntaxNode.SynExpr(SynExpr.IfThenElse _ | SynExpr.While _ | SynExpr.WhileBang _ | SynExpr.For _ | SynExpr.ForEach _) -> 1
    | SyntaxNode.SynExpr(SynExpr.LongIdent(longDotId = SynLongIdent(id = [ op ]))) when op.idText = "op_BooleanAnd" || op.idText = "op_BooleanOr" -> 1
    | SyntaxNode.SynMatchClause(SynMatchClause(pat = pattern; whenExpr = guard)) -> (match pattern with SynPat.Wild _ -> 0 | _ -> 1) + (if guard.IsSome then 1 else 0)
    | _ -> 0
let rangeOf node = match node with SyntaxNode.SynExpr e -> e.Range | SyntaxNode.SynMatchClause c -> c.Range | SyntaxNode.SynBinding b -> b.RangeOfBindingWithRhs | _ -> Range.range0
let lineBreak = Regex(@"\r\n?|\n")
let span (range: Range) = range.StartLine, range.StartColumn, range.EndLine, range.EndColumn
let functionsIn (file: string) =
    let text = texts[file]
    let starts = 0 :: [ for m in lineBreak.Matches text -> m.Index + m.Length ] |> Array.ofList
    let withPaths = allNodes[file]
    // The path of a node lists its ancestors, nearest first.
    let enclosing (path: SyntaxNode list) = path |> List.tryPick (fun n -> match n with SyntaxNode.SynBinding b when isFunction n -> Some (span b.RangeOfBindingWithRhs) | _ -> None)
    let depth (path: SyntaxNode list) node =
        let chain = (node, path) :: (path |> List.mapi (fun i n -> n, List.skip (i + 1) path))
        chain |> List.takeWhile (fun (n, _) -> not (isFunction n) || obj.ReferenceEquals(n, node)) |> List.filter (fun (n, p) -> isNesting n && not (continuesIf p n)) |> List.length
    let scores =
        withPaths |> List.fold (fun (scores: Map<int * int * int * int, Score>) (path, node) ->
            match enclosing path with
            | Some key ->
                let score = scores |> Map.tryFind key |> Option.defaultValue { Branches = 0; Nesting = 0; DeepestLine = 0 }
                let reached = if isNesting node then depth path node else 0
                scores.Add(key, { Branches = score.Branches + branches node; Nesting = max score.Nesting reached; DeepestLine = (if reached > score.Nesting then (rangeOf node).StartLine else score.DeepestLine) })
            | None -> scores) Map.empty
    let owners (path: SyntaxNode list) =
        List.rev path |> List.collect (fun n ->
            match n with
            | SyntaxNode.SynModuleOrNamespace(SynModuleOrNamespace(longId = ids; kind = kind)) -> (if kind = SynModuleOrNamespaceKind.AnonModule then [] else [ longName ids ])
            | SyntaxNode.SynModule(SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = ids))) -> [ longName ids ]
            | SyntaxNode.SynTypeDefn(SynTypeDefn(typeInfo = SynComponentInfo(longId = ids))) -> [ longName ids ]
            | SyntaxNode.SynBinding b -> (match functionName b with Some name -> [ name; "<locals>" ] | None -> [])
            | _ -> [])
    [ for (path, node) in withPaths do
        match node with
        | SyntaxNode.SynBinding binding when isFunction node ->
            let range, name = binding.RangeOfBindingWithRhs, (functionName binding).Value
            let score = scores |> Map.tryFind (span range) |> Option.defaultValue { Branches = 0; Nesting = 0; DeepestLine = 0 }
            let slice = text.Substring(starts[range.StartLine - 1] + range.StartColumn, starts[range.EndLine - 1] + range.EndColumn - starts[range.StartLine - 1] - range.StartColumn)
            let isMember = match binding with SynBinding(valData = SynValData(memberFlags = Some _)) -> true | _ -> false
            yield {| file = file; name = name; qualname = String.concat "." (owners path @ [ name ]); syntaxKind = (if isMember then "Member" else "LetBinding")
                     line = range.StartLine; endLine = range.EndLine; complexity = 1 + score.Branches; nesting = score.Nesting
                     deepestLine = (if score.Nesting = 0 then range.StartLine else score.DeepestLine)
                     sourceRange = {| line = range.StartLine; column = range.StartColumn + 1; endLine = range.EndLine; endColumn = range.EndColumn + 1
                                      sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes slice)) |} |}
        | _ -> () ]
let functions = files |> List.filter (fun f -> f.EndsWith ".fs") |> List.collect functionsIn

// ---- Facts, in the shape of Archify's raw-facts schema.
let looksGenerated (file: string) = Regex.IsMatch(file, @"(\.(g|generated)\.fsi?|(^|/)AssemblyInfo\.fs)$", RegexOptions.IgnoreCase) || texts[file].AsSpan(0, min 600 texts[file].Length).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)
let lineCount (text: string) = text.Split('\n').Length - (if text.EndsWith '\n' || text = "" then 1 else 0)
let namespaceOf file =
    allNodes[file] |> List.tryPick (fun (_, node) -> match node with SyntaxNode.SynModuleOrNamespace(SynModuleOrNamespace(longId = ids; kind = kind)) when kind <> SynModuleOrNamespaceKind.AnonModule -> Some (longName ids) | _ -> None) |> Option.defaultValue ""
let isError (d: FSharpDiagnostic) = d.Severity = FSharpDiagnosticSeverity.Error
let parseErrors =
    files |> List.choose (fun f -> trees[f].Diagnostics |> Array.tryFind isError |> Option.map (fun d -> {| path = f; message = $"FS{d.ErrorNumber:D4} line {d.StartLine}: {d.Message}" |}))
let ordinal (items: string list) = items |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
let facts =
    {| schema_version = 1
       repository = {| language = "fs"; adapter = $"fsharp-compiler-service@{typeof<FSharpChecker>.Assembly.GetName().Version.ToString 3}"; adapterRevision = 1 |}
       files = [ for f in files -> {| path = f; sourceText = texts[f]; loc = lineCount texts[f]; role = (if looksGenerated f then "generated" elif owner[f].Test then "test" else "source") |} ]
       packageMarkers = projects |> List.map (fun p -> p.Path) |> List.filter ((<>) "")
       imports = imports; symbols = ([]: obj list); functions = functions; calls = ([]: obj list)
       unresolved = {| ``external`` = externals.Length; outside = 0; unknown = 0; opaque = 0 |}
       parse_errors = (if parseErrors.IsEmpty then Unchecked.defaultof<_> else parseErrors)
       languageScope =
        {| language = "fs"
           projects = [ for p in projects ->
                         let own = p.Files |> List.filter (fun f -> owner[f] = p)
                         {| path = (if p.Path = "" then null else p.Path); name = p.Name; directory = (if p.Dir = "" then "." else p.Dir); test = p.Test; targetFrameworks = p.Frameworks
                            references = p.References; packageReferences = p.Packages; files = own
                            namespaces = own |> List.groupBy namespaceOf |> List.sortBy fst |> List.map (fun (name, group) -> {| name = name; files = ordinal group |}) |} ]
           typing = {| symbolUses = checkedProjects |> List.sumBy (fun (_, _, r) -> r.GetAllUsesOfAllSymbols().Length); errors = checkedProjects |> List.sumBy (fun (_, _, r) -> r.Diagnostics |> Array.filter isError |> Array.length) |}
           excludedFiles = excluded
           limitations =
            [ "Project files are read as XML: MSBuild is not evaluated, nothing is restored or built, and conditions are ignored. Properties come from the project file, then from each Directory.Build.props above it."
              "A project is the files it lists with Compile Include, in that order. Wildcards, files added by imported targets and files no project lists are not compiled; the last are in excludedFiles."
              "NuGet packages are not loaded, so the type checker reports errors (typing.errors) where package types are named, and inference that depends on them produces no edge. The framework comes from the running .NET runtime."
              "References to C# projects are not followed. Type providers and source generators are not run."
              "One target framework is analyzed per project: the highest netN.M, with its preprocessor symbols and no DefineConstants."
              "An edge means that one file names a module, type, union case, field, function or member another file declares. It does not describe initialization order or reachability."
              "Script files (.fsx) are not read. Calls are not recorded." ] |} |}
let out = Console.OpenStandardOutput()   // bytes, so the console's code page cannot alter the JSON
JsonSerializer.Serialize(out, facts, JsonSerializerOptions(DefaultIgnoreCondition = Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
out.Flush()
