# F# scope and tooling

Select the adapter with `--language fs`. It needs the .NET 10 SDK or later on `PATH` (or `ARCHIFY_DOTNET`): the
helper, `extract/fs/extract.fsx`, is an F# script run by the SDK's F# Interactive, which fetches its one dependency,
`FSharp.Compiler.Service`, from NuGet on first use. The analyzed projects are never restored, built or run, and
MSBuild is not evaluated.

Archify captures the sources itself, through the same inventory as the other adapters, and sends their text to the
helper on standard input. The F# type checker is given that text from memory, under a root directory that does not
exist, so the helper opens no file of the analyzed tree; it runs from its own directory so that a `global.json` in
the tree cannot choose the SDK. Captured are `*.fs`, `*.fsi`, `*.fsproj` and `Directory.Build.props` that the
configuration's `exclude` leaves in, without `bin`, `obj`, `.ionide`, `.fake`, `paket-files`, `.vs`, `.idea`,
`TestResults` and `artifacts` directories. A project file with a document type declaration is not read, and a
reference or listed file outside the captured tree is dropped.

F# is not detected automatically. The shared default `include` is unchanged, so existing findings stay comparable;
add `**/*.fs` to the configuration's `include` to have an F# tree detected without the option.

## What is recorded

- **Dependencies.** An edge records that one file names a module, type, union case, record field, function or member
  that another file declares, as resolved by the F# type checker. Where a signature file (`.fsi`) declares the name,
  the edge goes to the implementation file beside it. An `open` of a namespace or module that no analyzed file
  declares is an unresolved external dependency. F# compiles files in order, so a file can only depend on files
  before it in its project: file cycles appear only through `namespace rec`, `module rec` or across projects.
- **Functions.** One record per `let` function, member and named local function, on the scale of the other adapters:
  1, then each `if` and `elif`, loop, `match` or handler case that is not a wildcard, `when` guard and `&&`/`||`.
  Lambdas count towards their container. A value that is not a function has no record.
- **Roles.** A project is `test` when it sets `IsTestProject`, references a test framework's own package
  (`Microsoft.NET.Test.Sdk`, `xunit`, `NUnit`, `MSTest`, `Expecto`, `FsUnit`, `Unquote`) or is named `*.Tests`.
- **Modules.** Projects, when the tree has more than one non-test project; otherwise namespaces and top-level modules.

File and module cycles are reported as `info`.

## Limits

`languageScope.limitations` repeats these in every result, and `languageScope.typing` counts the symbol uses the
type checker resolved and the errors it reported.

- Project files are read as XML. Conditions are ignored; properties come from the project file, then from each
  `Directory.Build.props` above it. A project is the files it lists with `Compile Include`, in that order. Wildcards
  and files added by imported targets are not seen, and a file no project lists is left out and named in
  `languageScope.excludedFiles`. A tree with no project file is read as one project in path order.
- NuGet packages are not loaded. The type checker reports an error where a package type is named, and inference
  that depends on it yields no edge. F# inference carries further than C# binding does, so one missing package can
  hide more.
- References to C# projects are not followed. Type providers are not run.
- One target framework is analyzed per project: the highest `netN.M`, without `DefineConstants`.
- Type checking is the F# compiler's own, at the compiler's speed: code that leans on statically resolved type
  parameters can take minutes.
- Script files (`.fsx`) are not read. Calls are not recorded, so question orientation and duplicate detection are
  unavailable.

## Tests and regression runs

`test/fs-extract.test.mjs` skips without the .NET 10 SDK. CI installs the SDK and sets `ARCHIFY_FS_REQUIRED=1`,
which turns a missing SDK into a failure. `benchmarks/code-analysis-fsharp/` runs the adapter over pinned public
projects and compares the measurements with recorded ones:

```sh
node benchmarks/code-analysis-fsharp/run.mjs --skip-slow
```
