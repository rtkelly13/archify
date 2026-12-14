# F# adapter: regression runs

Environment: .NET SDK 10.0.116, Node v22.23.5, linux-x64. Run with `node benchmarks/code-analysis-fsharp/run.mjs`.
Framework types are bound against the running .NET runtime, so the type-error counts and digests belong to this SDK.

## Projects

| Project | Licence | Commit | Why it is in the set |
| --- | --- | --- | --- |
| [Argu](https://github.com/fsprojects/Argu) | MIT | `8dcad5bab1` | Small library built on reflection over union types: a quick run with few package dependencies. |
| [Giraffe](https://github.com/giraffe-fsharp/Giraffe) | Apache-2.0 | `9cc0ae3d3a` | Web framework over ASP.NET Core, whose framework types are not loaded: shows what is left when most names are unresolved. |
| [Thoth.Json](https://github.com/thoth-org/Thoth.Json) | MIT | `1c6fe75848` | One core shared by several runtime packages through linked files, with Fable-specific conditional code. |
| [Saturn](https://github.com/SaturnFramework/Saturn) | MIT | `4ae4d6126a` | Computation-expression builders throughout, and many small sample projects. |
| [Expecto](https://github.com/haf/expecto) | Apache-2.0 | `ead5230dfc` | Test framework: the product must not be classified as tests, and its own tests must be. |
| [FsUnit](https://github.com/fsprojects/FsUnit) | MIT | `5451271b2a` | The same sources built against three test frameworks: projects that differ only in packages. |
| [Fantomas](https://github.com/fsprojects/fantomas) | Apache-2.0 | `401a79d400` | Formatter with signature files beside implementations, very large pattern-matching functions, and thousands of F# files that are test data, not compiled sources. |
| [FsAutoComplete](https://github.com/ionide/FsAutoComplete) | Apache-2.0 | `ea644c1633` | Language server with many test-case projects and a deep project-reference chain. |
| [Paket](https://github.com/fsprojects/Paket) | MIT | `3cee2be9e5` | Large application with long modules and the densest file-to-file dependencies in the set. |
| [FSharp.Data](https://github.com/fsprojects/FSharp.Data) | Apache-2.0 | `639c9c37cb` | Type providers, which are not run, with design-time and runtime projects sharing files. Marked slow. |

Not in the set:

- [FSharpPlus](https://github.com/fsprojects/FSharpPlus) (Apache-2.0): Type checking its statically resolved type parameters did not finish within 25 minutes.
- [FAKE](https://github.com/fsprojects/FAKE) (Apache-2.0): Did not finish within 8 minutes while another check was running; not yet timed alone.

## Runs

| Project | Result | Files | Lines | Projects (test) | Modules / edges | File dependencies | Functions | Max complexity | Type errors | Parse errors | Findings | Extract s | Evaluate s |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Argu | recorded | 28 | 5608 | 8 (1) | 7 / 6 | 88 | 534 | 66 | 584 | 0 | 16 | 7.6 | 0.0 |
| Giraffe | recorded | 46 | 14109 | 7 (1) | 6 / 5 | 135 | 838 | 31 | 3624 | 0 | 5 | 9.5 | 0.0 |
| Thoth.Json | recorded | 54 | 29259 | 16 (1) | 15 / 16 | 145 | 866 | 51 | 341 | 0 | 12 | 16.7 | 0.0 |
| Saturn | recorded | 53 | 7133 | 24 (0) | 24 / 9 | 44 | 579 | 43 | 1639 | 0 | 11 | 7.4 | 0.0 |
| Expecto | recorded | 40 | 10133 | 15 (6) | 8 / 7 | 123 | 932 | 34 | 310 | 0 | 9 | 14.1 | 0.0 |
| FsUnit | recorded | 132 | 6379 | 6 (5) | 2 / 1 | 131 | 1167 | 8 | 2474 | 0 | 0 | 8.5 | 0.0 |
| Fantomas | recorded | 185 | 49806 | 13 (5) | 8 / 7 | 504 | 2522 | 171 | 8873 | 0 | 41 | 26.6 | 0.0 |
| FsAutoComplete | recorded | 191 | 55356 | 53 (16) | 37 / 13 | 368 | 2553 | 61 | 9402 | 2 | 58 | 26.2 | 0.0 |
| Paket | recorded | 259 | 83744 | 34 (4) | 21 / 3 | 1694 | 4289 | 193 | 5536 | 0 | 124 | 33.5 | 0.1 |
| FSharp.Data | recorded | 119 | 38780 | 14 (4) | 10 / 21 | 297 | 2769 | 57 | 8673 | 0 | 53 | 109.9 | 0.0 |


## Findings by rule

- **Argu:** complexity/function:info 10, complexity/function:warning 4, coupling/concentration:warning 1, coupling/internal-leak:info 1
- **Giraffe:** complexity/function:info 2, complexity/function:warning 1, coupling/concentration:warning 1, coupling/internal-leak:info 1
- **Thoth.Json:** complexity/function:info 2, complexity/function:warning 4, coupling/concentration:info 1, coupling/concentration:warning 3, coupling/internal-leak:info 2
- **Saturn:** complexity/function:info 3, complexity/function:warning 6, coupling/concentration:warning 1, coupling/internal-leak:info 1
- **Expecto:** complexity/function:info 4, complexity/function:warning 3, coupling/concentration:warning 1, coupling/internal-leak:info 1
- **FsUnit:** none
- **Fantomas:** complexity/function:info 20, complexity/function:warning 15, coupling/concentration:info 1, coupling/concentration:warning 4, coupling/internal-leak:info 1
- **FsAutoComplete:** complexity/function:info 29, complexity/function:warning 23, coupling/concentration:warning 5, coupling/internal-leak:info 1
- **Paket:** complexity/function:info 63, complexity/function:warning 51, coupling/concentration:warning 9, coupling/internal-leak:info 1
- **FSharp.Data:** complexity/function:info 29, complexity/function:warning 15, coupling/concentration:info 1, coupling/concentration:warning 4, coupling/internal-leak:info 4
