# F# adapter regression runs

`run.mjs` runs the Code Analysis F# adapter over public F# projects, each pinned to a commit, and compares what it
measures with `expected.json`. It exists to show what the adapter does on real code, and to catch a change in what
it reports.

```sh
node benchmarks/code-analysis-fsharp/run.mjs                    # every project
node benchmarks/code-analysis-fsharp/run.mjs --skip-slow        # without the projects marked slow
node benchmarks/code-analysis-fsharp/run.mjs --only Argu,Giraffe
node benchmarks/code-analysis-fsharp/run.mjs --cache ~/.cache/archify-fs    # keep the checkouts between runs
node benchmarks/code-analysis-fsharp/run.mjs --update           # record the results
```

It needs git, network access to github.com and the .NET 10 SDK. It prints a report and exits with 1 when a run
fails or differs from the recorded one.

| File | Contents |
|---|---|
| `projects.json` | The projects: URL, pinned commit, licence, and what each one exercises; and the projects tried and left out, with the reason. |
| `expected.json` | The recorded measurements for each project, and the environment that produced them. |
| `RESULTS.md` | The report of the last recorded full run. |

## What a run does

Each project is fetched at its pinned commit into a temporary directory, with hooks, filters, symbolic links and
submodules off. The adapter reads its source text; nothing in the project is restored, built or run. No project
source is stored in this repository, only counts and digests.

A run is compared on its counts (files, projects, modules, dependencies, functions, type errors, findings by
rule) and on two digests, one over the extracted facts and one over the findings. A digest changes with any change
in what the adapter reports, including one the counts do not show.

Framework types are bound against the running .NET runtime. A different SDK can therefore change the type-error counts
and the digests without any change to the adapter; `expected.json` records the SDK it was made with.

## Changing the set

Add a project to `projects.json` with a full commit ID, its SPDX licence and one sentence on what it exercises that
the others do not, then record it with `--only <name> --update`. Keep to projects under permissive licences. To move
a project to a newer commit, change the commit and record it again: the report marks it `new`, not `changed`.
