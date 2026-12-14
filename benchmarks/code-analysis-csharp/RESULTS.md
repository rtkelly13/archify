# C# adapter: regression runs

Environment: .NET SDK 10.0.116, Node v22.23.5, linux-x64. Run with `node benchmarks/code-analysis-csharp/run.mjs`.
Framework types are bound against the running .NET runtime, so the unbound counts and digests belong to this SDK.

## Projects

| Project | Licence | Commit | Why it is in the set |
| --- | --- | --- | --- |
| [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | MIT | `52fa3aef1f` | Long-lived library with heavy conditional compilation across many target frameworks, and old-style project layouts. |
| [Dapper](https://github.com/DapperLib/Dapper) | Apache-2.0 | `050288cf5c` | One large partial class split across many files: the partial-type file attribution case. |
| [Polly](https://github.com/App-vNext/Polly) | BSD-3-Clause | `e85e8919f6` | Several packages with layered project references, generics throughout, and Directory.Build.props inheritance. |
| [Serilog](https://github.com/serilog/serilog) | Apache-2.0 | `09cc8b7a08` | Small core with almost no package dependencies: binding should be close to complete. |
| [FluentValidation](https://github.com/FluentValidation/FluentValidation) | Apache-2.0 | `5903fa6586` | Expression-heavy fluent API with extension methods and lambdas. |
| [xunit](https://github.com/xunit/xunit) | Apache-2.0 | `223689559a` | Many projects sharing linked source files (Compile Include), and test projects that are the product. |
| [NUnit](https://github.com/nunit/nunit) | MIT | `f8c047c64e` | Large framework with deep inheritance and a big test tree: role classification at scale. |
| [System.CommandLine](https://github.com/dotnet/command-line-api) | MIT | `3e1964c8b1` | dotnet-org repository conventions (eng/, Arcade props) and modern language features. |
| [Spectre.Console](https://github.com/spectreconsole/spectre.console) | MIT | `04b5dac639` | Source generators and analyzers beside the library, with snapshot (.verified) files in tests. |
| [Humanizer](https://github.com/Humanizr/Humanizer) | MIT | `5cc7d6ae53` | One project with many namespaces and localisation classes: the namespace-as-module path. |
| [NodaTime](https://github.com/nodatime/nodatime) | Apache-2.0 | `a0daa7be1d` | Struct-heavy numeric code with operators, generated data and benchmark and tool projects. |
| [CommunityToolkit](https://github.com/CommunityToolkit/dotnet) | MIT | `b135626dd5` | Incremental source generators, shared projects (.projitems) and unsafe code. |
| [BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet) | MIT | `a2905acba6` | Large multi-project tool with platform-specific code and templates containing C# that is not compiled. |
| [StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis) | MIT | `4b1f73368e` | Very large partial classes and long switch-heavy methods: complexity measurement. |
| [Scrutor](https://github.com/khellang/Scrutor) | MIT | `7f315dab5b` | Small library: a quick smoke run. |
| [CleanArchitecture](https://github.com/ardalis/CleanArchitecture) | MIT | `0c0517ffce` | Application template with Core, UseCases, Infrastructure and Web projects: layered module dependencies. |
| [eShop](https://github.com/dotnet/eShop) | MIT | `f75cb1d7f5` | Reference application of many services, with Razor and package-heavy code where most names are unbound. |
| [MassTransit](https://github.com/MassTransit/MassTransit) | Apache-2.0 | `42e28676e3` | Thousands of files across transports: a scale and memory check. |
| [EFCore](https://github.com/dotnet/efcore) | MIT | `8e5d0464da` | The largest tree here, with very large test projects: the upper bound for time and memory. Marked slow. |

## Runs

| Project | Result | Files | Lines | Projects (test) | Modules / edges | File dependencies | Functions | Max complexity | Names unbound | Parse errors | Findings | Extract s | Evaluate s |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Newtonsoft.Json | recorded | 951 | 197496 | 4 (1) | 3 / 2 | 4505 | 7374 | 54 | 17.1% | 0 | 101 | 18.5 | 0.2 |
| Dapper | recorded | 165 | 28839 | 11 (1) | 6 / 4 | 429 | 2033 | 83 | 12.8% | 0 | 22 | 5.7 | 0.0 |
| Polly | recorded | 803 | 106887 | 22 (4) | 18 / 19 | 3215 | 5099 | 30 | 50.9% | 0 | 24 | 13.2 | 0.2 |
| Serilog | recorded | 823 | 82364 | 75 (29) | 46 / 79 | 3759 | 4544 | 53 | 14.2% | 0 | 51 | 11.9 | 0.1 |
| FluentValidation | recorded | 219 | 26832 | 5 (1) | 4 / 2 | 1067 | 1723 | 62 | 6.3% | 0 | 69 | 5.5 | 0.0 |
| xunit | recorded | 1550 | 185865 | 63 (32) | 18 / 26 | 7347 | 10844 | 72 | 30.7% | 0 | 92 | 22.1 | 0.3 |
| NUnit | recorded | 1109 | 158569 | 15 (4) | 11 / 13 | 8117 | 11404 | 43 | 1.4% | 0 | 52 | 18.1 | 0.2 |
| System.CommandLine | recorded | 201 | 30947 | 14 (4) | 9 / 4 | 1076 | 1642 | 36 | 15.4% | 0 | 18 | 4.6 | 0.0 |
| Spectre.Console | recorded | 476 | 82352 | 9 (2) | 7 / 7 | 2070 | 3166 | 72 | 6.6% | 0 | 61 | 7.0 | 0.1 |
| Humanizer | recorded | 735 | 155528 | 145 (2) | 143 / 4 | 2206 | 6771 | 78 | 14.6% | 0 | 87 | 18.2 | 0.1 |
| NodaTime | recorded | 487 | 77226 | 16 (3) | 13 / 12 | 2971 | 5212 | 32 | 12.3% | 0 | 30 | 9.8 | 0.1 |
| CommunityToolkit | recorded | 385 | 90962 | 27 (13) | 5 / 0 | 740 | 3667 | 24 | 26.1% | 0 | 20 | 9.7 | 0.1 |
| BenchmarkDotNet | recorded | 1161 | 121182 | 29 (8) | 20 / 24 | 6830 | 8926 | 93 | 27.4% | 2 | 71 | 16.2 | 0.3 |
| StackExchange.Redis | recorded | 850 | 196114 | 27 (4) | 15 / 16 | 6664 | 11820 | 288 | 11.9% | 0 | 152 | 24.8 | 0.2 |
| Scrutor | recorded | 45 | 5437 | 2 (1) | 3 / 2 | 131 | 352 | 11 | 23.9% | 0 | 5 | 2.2 | 0.0 |
| CleanArchitecture | recorded | 365 | 11809 | 22 (7) | 15 / 12 | 812 | 586 | 11 | 42.0% | 0 | 10 | 3.3 | 0.0 |
| eShop | recorded | 547 | 26786 | 29 (0) | 29 / 38 | 1150 | 1358 | 17 | 36.1% | 0 | 24 | 5.8 | 0.1 |
| MassTransit | recorded | 5498 | 417904 | 59 (27) | 32 / 61 | 40039 | 26808 | 155 | 10.2% | 0 | 133 | 37.1 | 1.3 |
| EFCore | recorded | 5540 | 1696398 | 56 (14) | 37 / 127 | 28409 | 82344 | 183 | 31.6% | 2 | 989 | 110.9 | 2.1 |


## Findings by rule

- **Newtonsoft.Json:** complexity/function:info 52, complexity/function:warning 36, coupling/concentration:warning 10, coupling/import-cycle:info 2, coupling/internal-leak:info 1
- **Dapper:** complexity/function:info 8, complexity/function:warning 7, coupling/concentration:warning 2, coupling/import-cycle:info 4, coupling/internal-leak:info 1
- **Polly:** complexity/function:warning 1, coupling/concentration:info 1, coupling/concentration:warning 8, coupling/import-cycle:info 10, coupling/internal-leak:info 4
- **Serilog:** complexity/function:info 22, complexity/function:warning 3, coupling/concentration:info 1, coupling/import-cycle:info 18, coupling/internal-leak:info 7
- **FluentValidation:** complexity/function:info 3, complexity/function:warning 61, coupling/import-cycle:info 4, coupling/internal-leak:info 1
- **xunit:** complexity/function:info 41, complexity/function:warning 27, coupling/concentration:info 1, coupling/concentration:warning 2, coupling/cycle:info 1, coupling/import-cycle:info 16, coupling/internal-leak:info 4
- **NUnit:** complexity/function:info 26, complexity/function:warning 12, coupling/concentration:warning 2, coupling/import-cycle:info 10, coupling/internal-leak:info 2
- **System.CommandLine:** complexity/function:info 8, complexity/function:warning 6, coupling/concentration:warning 1, coupling/import-cycle:info 2, coupling/internal-leak:info 1
- **Spectre.Console:** complexity/function:info 18, complexity/function:warning 23, coupling/concentration:info 1, coupling/concentration:warning 1, coupling/import-cycle:info 16, coupling/internal-leak:info 2
- **Humanizer:** complexity/function:info 44, complexity/function:warning 28, coupling/concentration:warning 7, coupling/import-cycle:info 6, coupling/internal-leak:info 2
- **NodaTime:** complexity/function:info 18, complexity/function:warning 3, coupling/concentration:warning 2, coupling/import-cycle:info 6, coupling/internal-leak:info 1
- **CommunityToolkit:** complexity/function:info 8, coupling/concentration:warning 4, coupling/import-cycle:info 8
- **BenchmarkDotNet:** complexity/function:info 42, complexity/function:warning 21, coupling/concentration:warning 3, coupling/cycle:info 1, coupling/import-cycle:info 2, coupling/internal-leak:info 2
- **StackExchange.Redis:** complexity/function:info 78, complexity/function:warning 47, coupling/concentration:info 1, coupling/concentration:warning 14, coupling/import-cycle:info 9, coupling/internal-leak:info 3
- **Scrutor:** coupling/import-cycle:info 4, coupling/internal-leak:info 1
- **CleanArchitecture:** coupling/import-cycle:info 4, coupling/internal-leak:info 6
- **eShop:** complexity/function:info 2, coupling/concentration:info 1, coupling/import-cycle:info 6, coupling/internal-leak:info 15
- **MassTransit:** complexity/function:info 47, complexity/function:warning 6, coupling/concentration:info 1, coupling/concentration:warning 4, coupling/import-cycle:info 71, coupling/internal-leak:info 4
- **EFCore:** complexity/function:info 405, complexity/function:warning 231, coupling/concentration:info 1, coupling/concentration:warning 226, coupling/cycle:info 1, coupling/hub:warning 2, coupling/import-cycle:info 106, coupling/internal-leak:info 17
