import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { spawnSync } from 'node:child_process';
import { extractFacts, buildGraph, evaluateGraph, loadConfig } from '../lib/analysis.mjs';
import { schemaErrors } from '../extract/shared/schema.mjs';

// The helper is an F# script run by F# Interactive, which ships with the .NET SDK.
const sdk = spawnSync(process.env.ARCHIFY_DOTNET || 'dotnet', ['--version'], { encoding: 'utf8' });
const skip = sdk.status === 0 && Number.parseInt(sdk.stdout, 10) >= 10 ? false : 'requires the .NET 10 SDK';
// CI installs the SDK and sets this, so a missing SDK fails there and cannot pass as a skip.
test('F# facts: the required SDK is present', { skip: process.env.ARCHIFY_FS_REQUIRED !== '1' }, () => {
  assert.equal(skip, false, `ARCHIFY_FS_REQUIRED is set but the .NET 10 SDK is unavailable: ${sdk.error?.message || sdk.stdout || sdk.stderr}`);
});
const project = (files, references = [], extra = '') => `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
<ItemGroup>${files.map(f => `<Compile Include="${f}" />`).join('')}${references.map(r => `<ProjectReference Include="${r}" />`).join('')}${extra}</ItemGroup></Project>\n`;

function fixture(t, files) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'archify-fs-test-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  for (const [file, text] of Object.entries(files)) {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true }); fs.writeFileSync(path.join(root, file), text);
  }
  return root;
}

test('F# facts: typed file dependencies, roles, complexity and project modules', { skip }, t => {
  const root = fixture(t, {
    'src/Core/Core.fsproj': project(['Shapes.fsi', 'Shapes.fs', 'Pricing.fs']),
    'src/Core/Shapes.fsi': 'namespace Core\nmodule Shapes =\n    type Shape = Circle of float | Square of float\n    val area: Shape -> float\n',
    'src/Core/Shapes.fs': 'namespace Core\nmodule Shapes =\n    type Shape = Circle of float | Square of float\n    let area shape =\n        match shape with\n        | Circle r -> 3.14 * r * r\n        | Square side when side > 0.0 -> side * side\n        | _ -> 0.0\n',
    'src/Core/Pricing.fs': 'module Core.Pricing\nopen Core.Shapes\nopen Missing.Package\nlet price shapes = shapes |> List.sumBy area\nlet band total =\n    let label low = if low then "low" else "high"\n    if total > 1.0 && total < 5.0 then label true\n    elif total = 0.0 then "none"\n    else label false\ntype Till() =\n    member this.Ring(count) =\n        for i in 1..count do\n            if i > 2 then printfn "many"\n',
    'src/Core/Unlisted.fs': 'module Core.Unlisted\nlet unused = 1\n',
    'src/App/App.fsproj': project(['Program.fs'], ['..\\Core\\Core.fsproj']),
    'src/App/Program.fs': 'module App.Program\n[<EntryPoint>]\nlet main _ =\n    printfn "%f" (Core.Pricing.price [ Core.Shapes.Circle 2.0 ])\n    0\n',
    'tests/Core.Tests/Core.Tests.fsproj': project(['PricingTests.fs'], ['..\\..\\src\\Core\\Core.fsproj'], '<PackageReference Include="Expecto" Version="10.0.0" />'),
    'tests/Core.Tests/PricingTests.fs': 'module Core.Tests.PricingTests\nlet priced () = Core.Pricing.price []\n',
  });
  const config = loadConfig();
  const { facts } = extractFacts(root, { language: 'fs', config });
  assert.deepEqual(schemaErrors('raw-facts', facts), []);
  assert.equal(facts.repository.language, 'fs');
  assert.match(facts.repository.adapter, /^fsharp-compiler-service@\d/);

  const edges = facts.imports.filter(edge => edge.resolved).map(edge => `${edge.from} -> ${edge.to} [${edge.names}]`);
  assert.deepEqual(edges, [
    // Where a signature file declares a name, the dependency is on the implementation file.
    'src/App/Program.fs -> src/Core/Pricing.fs [Pricing,price]',
    'src/App/Program.fs -> src/Core/Shapes.fs [Circle,Shapes]',
    'src/Core/Pricing.fs -> src/Core/Shapes.fs [Shapes,area]',
    'tests/Core.Tests/PricingTests.fs -> src/Core/Pricing.fs [Pricing,price]',
  ]);
  assert.deepEqual(facts.imports.filter(edge => !edge.resolved).map(edge => [edge.from, edge.specifier, edge.line]), [['src/Core/Pricing.fs', 'Missing.Package', 3]]);
  assert.equal(facts.unresolved.external, 1);

  assert.deepEqual(Object.fromEntries(facts.files.map(file => [file.path, file.role])), {
    'src/App/Program.fs': 'source', 'src/Core/Pricing.fs': 'source', 'src/Core/Shapes.fs': 'source', 'src/Core/Shapes.fsi': 'source', 'tests/Core.Tests/PricingTests.fs': 'test',
  });
  // F# compiles only the files a project lists.
  assert.deepEqual(facts.languageScope.excludedFiles, [{ file: 'src/Core/Unlisted.fs', reason: 'not-in-a-project' }]);
  assert.equal(facts.languageScope.projects.find(p => p.name === 'Core').files.join(), 'src/Core/Shapes.fsi,src/Core/Shapes.fs,src/Core/Pricing.fs', 'files keep their compile order');

  const measured = Object.fromEntries(facts.functions.map(fn => [fn.qualname, [fn.complexity, fn.nesting, fn.line, fn.endLine]]));
  assert.deepEqual(measured, {
    // A function's range starts at its attributes.
    'App.Program.main': [1, 0, 2, 5],
    // 1 + two cases that are not wildcards + the guard.
    'Core.Shapes.area': [4, 1, 4, 8],
    'Core.Pricing.price': [1, 0, 4, 4],
    // 1 + if + && + elif; the elif stays at its if's depth, and the local function is measured on its own.
    'Core.Pricing.band': [4, 1, 5, 9],
    'Core.Pricing.band.<locals>.label': [2, 1, 6, 6],
    'Core.Pricing.Till.Ring': [3, 2, 11, 13],
    'Core.Tests.PricingTests.priced': [1, 0, 2, 2],
  });

  const graph = buildGraph(facts, config);
  assert.equal(graph.modules.length, 2, 'the two non-test projects are the modules');
  assert.equal(graph.edges.length, 1);
  assert.deepEqual(schemaErrors('findings', evaluateGraph(graph, config, facts, { root })), []);
});

test('F# facts: a missing SDK is reported as a diagnostic', t => {
  const root = fixture(t, { 'A.fs': 'module A\nlet a = 1\n' });
  const previous = process.env.ARCHIFY_DOTNET;
  process.env.ARCHIFY_DOTNET = path.join(root, 'missing-dotnet');
  t.after(() => { if (previous === undefined) delete process.env.ARCHIFY_DOTNET; else process.env.ARCHIFY_DOTNET = previous; });
  assert.throws(() => extractFacts(root, { language: 'fs', config: loadConfig() }), error => error.diagnostics?.[0]?.code === 'extract/fs-unavailable');
});

test('F# facts: sources without a project file, and build output, are handled', { skip }, t => {
  const root = fixture(t, {
    'A.fs': 'module A\nlet value = 1\n',
    'B.fs': 'module B\nlet twice = A.value * 2\n',
    'bin/Debug/Copied.fs': 'module Copied\n',
    'obj/Debug/net10.0/App.AssemblyInfo.fs': 'module Info\n',
  });
  const { facts } = extractFacts(root, { language: 'fs', config: loadConfig() });
  assert.deepEqual(facts.files.map(file => file.path), ['A.fs', 'B.fs']);
  assert.deepEqual(facts.imports.map(edge => `${edge.from} -> ${edge.to}`), ['B.fs -> A.fs']);
});

test('F# facts: hostile project files and sources cannot reach outside the analyzed tree', { skip }, t => {
  const outside = fixture(t, { 'Secret.fs': 'module Secret\nlet value = 41\n', 'Other/Other.fsproj': project(['Leak.fs']), 'Other/Leak.fs': 'module Leak\n' });
  const root = fixture(t, {
    'global.json': '{ "sdk": { "version": "1.0.0", "rollForward": "disable" } }\n',
    'App/App.fsproj': project([`${outside}/Secret.fs`, `../../../../../../../../${outside}/Secret.fs`, 'Program.fs', 'Missing.fs', '**/*.fs'], [`${outside}/Other/Other.fsproj`, '..\\Missing\\Missing.fsproj']),
    'App/Program.fs': 'module Program\nlet leaked = Secret.value\n',
    'Dtd/Dtd.fsproj': `<?xml version="1.0"?><!DOCTYPE p [<!ENTITY file SYSTEM "file://${outside}/Secret.fs">]><Project><ItemGroup><Compile Include="A.fs" /></ItemGroup><PropertyGroup><AssemblyName>&file;</AssemblyName></PropertyGroup></Project>\n`,
    'Dtd/A.fs': 'module Dtd.A\n',
    'Broken/Broken.fsproj': '<Project><ItemGroup>',
    'Bad/Bad.fsproj': project(['B.fs']),
    'Bad/B.fs': 'module Bad.B\nlet f ( = \n',
    'Cycle/One/One.fsproj': project(['One.fs'], ['..\\Two\\Two.fsproj']), 'Cycle/One/One.fs': 'module One\nlet one = 1\n',
    'Cycle/Two/Two.fsproj': project(['Two.fs'], ['..\\One\\One.fsproj']), 'Cycle/Two/Two.fs': 'module Two\nlet two = 2\n',
  });
  if (process.platform !== 'win32') fs.symlinkSync(path.join(outside, 'Secret.fs'), path.join(root, 'App', 'Linked.fs'));
  const { facts } = extractFacts(root, { language: 'fs', config: loadConfig() });
  assert.deepEqual(schemaErrors('raw-facts', facts), []);
  assert.deepEqual(facts.files.map(file => file.path), ['App/Program.fs', 'Bad/B.fs', 'Cycle/One/One.fs', 'Cycle/Two/Two.fs']);
  assert.ok(!JSON.stringify(facts).includes('value = 41'), 'no text from outside the tree is in the facts');
  assert.deepEqual(facts.imports.filter(edge => edge.resolved), []);
  assert.deepEqual(facts.parse_errors.map(error => error.path), ['Bad/B.fs']);
  // A refused project file lists nothing, so its sources are not compiled.
  assert.deepEqual(facts.languageScope.excludedFiles, [{ file: 'Dtd/A.fs', reason: 'not-in-a-project' }]);
});
