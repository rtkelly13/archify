import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { spawnSync } from 'node:child_process';
import { extractFacts, buildGraph, evaluateGraph, loadConfig } from '../lib/analysis.mjs';
import { schemaErrors } from '../extract/shared/schema.mjs';

// The helper is a .NET file-based program, which needs the .NET 10 SDK or later.
const sdk = spawnSync(process.env.ARCHIFY_DOTNET || 'dotnet', ['--version'], { encoding: 'utf8' });
const skip = sdk.status === 0 && Number.parseInt(sdk.stdout, 10) >= 10 ? false : 'requires the .NET 10 SDK';
// CI installs the SDK and sets this, so a missing SDK fails there and cannot pass as a skip.
test('C# facts: the required SDK is present', { skip: process.env.ARCHIFY_CS_REQUIRED !== '1' }, () => {
  assert.equal(skip, false, `ARCHIFY_CS_REQUIRED is set but the .NET 10 SDK is unavailable: ${sdk.error?.message || sdk.stdout || sdk.stderr}`);
});
const project = references => `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
<ItemGroup>${references.map(r => `<ProjectReference Include="${r}" />`).join('')}</ItemGroup></Project>\n`;

function fixture(t, files) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'archify-cs-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  for (const [file, text] of Object.entries(files)) {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true }); fs.writeFileSync(path.join(root, file), text);
  }
  return root;
}

test('C# facts: semantic file dependencies, roles, complexity and project modules', { skip }, t => {
  const root = fixture(t, {
    'src/Core/Core.csproj': project([]),
    'src/Core/Order.cs': 'namespace Core;\npublic partial class Order\n{\n    public int Total(int[] lines)\n    {\n        var sum = 0;\n        foreach (var line in lines)\n        {\n            if (line > 0 && line < 100) sum += line;\n            else if (line == 0) continue;\n        }\n        return sum;\n    }\n}\n',
    'src/Core/Order.Tax.cs': 'namespace Core;\npublic partial class Order\n{\n    public decimal Tax() => Rates.Standard;\n}\n',
    'src/Core/Rates.cs': 'namespace Core;\npublic static class Rates\n{\n    public const decimal Standard = 0.2m;\n}\n',
    'src/App/App.csproj': project(['..\\Core\\Core.csproj']),
    'src/App/Program.cs': 'using Core;\nusing Missing.Package;\nvar order = new Order();\nSystem.Console.WriteLine(order.Tax());\n',
    'src/App/Generated.g.cs': 'namespace App;\npublic class Generated { }\n',
    'tests/Core.Tests/Core.Tests.csproj': project(['..\\..\\src\\Core\\Core.csproj']),
    'tests/Core.Tests/OrderTests.cs': 'namespace Core.Tests;\npublic class OrderTests\n{\n    public void Totals() => new Core.Order().Total([1]);\n}\n',
    // A package that only starts with a test framework's name, shared by every project, does not make them tests.
    'Directory.Build.props': '<Project><ItemGroup><PackageReference Include="xunit.analyzers" Version="1.0.0" /></ItemGroup></Project>\n',
    'tests/Checks/Checks.csproj': '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit.v3" Version="1.0.0" /></ItemGroup></Project>\n',
    'tests/Checks/Check.cs': 'namespace Checks;\npublic class Check { }\n',
    'tests/Helpers.Tests/Helpers.Tests.csproj': '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>\n',
    'tests/Helpers.Tests/Helper.cs': '#if NEVER_DEFINED\n#error not this configuration\n#endif\n#if !NET\n#error unknown framework\n#endif\nnamespace Helpers;\npublic class Helper { }\n',
  });
  const config = loadConfig();
  const { facts } = extractFacts(root, { language: 'cs', config });
  assert.deepEqual(schemaErrors('raw-facts', facts), []);
  assert.equal(facts.repository.language, 'cs');
  assert.match(facts.repository.adapter, /^roslyn@\d/);

  const edges = facts.imports.filter(edge => edge.resolved).map(edge => `${edge.from} -> ${edge.to} [${edge.names}]`);
  assert.deepEqual(edges, [
    // A member resolves to the file of the partial declaration that holds it; a bare type name to the file named after it.
    'src/App/Program.cs -> src/Core/Order.cs [Order]',
    'src/App/Program.cs -> src/Core/Order.Tax.cs [Tax]',
    'src/Core/Order.Tax.cs -> src/Core/Rates.cs [Rates,Standard]',
    'tests/Core.Tests/OrderTests.cs -> src/Core/Order.cs [Order,Total]',
  ]);
  assert.deepEqual(facts.imports.filter(edge => !edge.resolved).map(edge => [edge.from, edge.specifier, edge.line]), [['src/App/Program.cs', 'Missing.Package', 2]]);
  assert.equal(facts.unresolved.external, 1);

  assert.deepEqual(Object.fromEntries(facts.files.map(file => [file.path, file.role])), {
    'src/App/Generated.g.cs': 'generated', 'src/App/Program.cs': 'source', 'src/Core/Order.Tax.cs': 'source', 'src/Core/Order.cs': 'source',
    'src/Core/Rates.cs': 'source', 'tests/Checks/Check.cs': 'test', 'tests/Core.Tests/OrderTests.cs': 'test', 'tests/Helpers.Tests/Helper.cs': 'source',
  });

  const total = facts.functions.find(fn => fn.name === 'Total');
  // 1 + foreach + if + && + else-if; the else-if stays at its if's depth.
  assert.deepEqual([total.qualname, total.complexity, total.nesting, total.line, total.endLine], ['Order.Total(int[])', 5, 2, 4, 13]);
  assert.ok(facts.functions.some(fn => fn.qualname === '<top-level>' && fn.file === 'src/App/Program.cs'));

  const graph = buildGraph(facts, config);
  assert.equal(facts.parse_errors, undefined);
  assert.equal(graph.modules.length, 3, 'the three non-test projects are the modules');
  assert.equal(graph.edges.length, 1);
  assert.deepEqual(schemaErrors('findings', evaluateGraph(graph, config, facts, { root })), []);
});

test('C# facts: file and module cycles are structural, reported as info', { skip }, t => {
  // A linked file makes two projects name each other's types, which project references alone cannot.
  const root = fixture(t, {
    'A/A.csproj': '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="..\\B\\Shared.cs" /></ItemGroup></Project>\n',
    'A/One.cs': 'public class One { public Shared Shared; public Two Two; }\n',
    'A/Two.cs': 'public class Two { public One One; }\n',
    'B/B.csproj': project(['..\\A\\A.csproj']),
    'B/Shared.cs': 'public class Shared { }\n',
    'B/Uses.cs': 'public class Uses { public One One; }\n',
  });
  const config = loadConfig();
  const { facts } = extractFacts(root, { language: 'cs', config });
  const cycles = evaluateGraph(buildGraph(facts, config), config, facts, { root }).diagnostics.filter(d => d.code.startsWith('coupling/') && d.code.endsWith('cycle'));
  assert.deepEqual(cycles.map(d => `${d.code}:${d.severity}`).sort(), ['coupling/cycle:info', 'coupling/import-cycle:info']);
});

test('C# facts: a missing SDK is reported as a diagnostic', t => {
  const root = fixture(t, { 'A.cs': 'class A { }\n' });
  const previous = process.env.ARCHIFY_DOTNET;
  process.env.ARCHIFY_DOTNET = path.join(root, 'missing-dotnet');
  t.after(() => { if (previous === undefined) delete process.env.ARCHIFY_DOTNET; else process.env.ARCHIFY_DOTNET = previous; });
  assert.throws(() => extractFacts(root, { language: 'cs', config: loadConfig() }), error => error.diagnostics?.[0]?.code === 'extract/cs-unavailable');
});

test('C# facts: sources come from the shared inventory, without build output', { skip }, t => {
  const root = fixture(t, {
    'App/App.csproj': project([]),
    'App/Program.cs': 'System.Console.WriteLine(Made.Value + Old.Value);\n',
    'App/Legacy/Old.cs': 'static class Old { public const int Value = 1; }\n',
    'App/bin/Debug/Copied.cs': 'static class Copied { }\n',
    'App/obj/Debug/net10.0/App.AssemblyInfo.cs': 'static class Info { }\n',
    'App/obj/Debug/net10.0/generated/Gen/Made.g.cs': 'static class Made { public const int Value = 2; }\n',
    'node_modules/pkg/Vendored.cs': 'static class Vendored { }\n',
  });
  const paths = config => extractFacts(root, { language: 'cs', config }).facts.files.map(file => `${file.path}:${file.role}`);
  // obj is read only for source-generator output left by a build.
  assert.deepEqual(paths(loadConfig()), ['App/Legacy/Old.cs:source', 'App/Program.cs:source', 'App/obj/Debug/net10.0/generated/Gen/Made.g.cs:generated']);
  const narrowed = loadConfig();
  assert.deepEqual(paths({ ...narrowed, exclude: [...narrowed.exclude, '**/Legacy/**'] }), ['App/Program.cs:source', 'App/obj/Debug/net10.0/generated/Gen/Made.g.cs:generated']);
});

test('C# facts: hostile project files and sources cannot reach outside the analyzed tree', { skip }, t => {
  const outside = fixture(t, { 'Secret.cs': 'public static class Secret { public const int Value = 1; }\n', 'Other/Other.csproj': project([]), 'Other/Leak.cs': 'public static class Leak { }\n' });
  const escape = path.relative('/tree/App', outside).split(path.sep).join('/');
  const root = fixture(t, {
    // A global.json naming an SDK that does not exist must not choose the SDK that compiles the helper.
    'global.json': '{ "sdk": { "version": "1.0.0", "rollForward": "disable" } }\n',
    'App/App.csproj': `<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>
<Compile Include="${outside}/Secret.cs" /><Compile Include="../../../../../../../../${outside}/Secret.cs" /><Compile Include="${escape}/Secret.cs" />
<ProjectReference Include="${outside}/Other/Other.csproj" /><ProjectReference Include="..\\..\\Missing\\Missing.csproj" />
<Compile Remove="**/../../*.cs;[;$(Undefined)/**" /></ItemGroup></Project>\n`,
    'App/Program.cs': 'System.Console.WriteLine(Secret.Value);\n',
    // A document type declaration is refused, so its entities are neither expanded nor fetched.
    'Dtd/Dtd.csproj': `<?xml version="1.0"?><!DOCTYPE p [<!ENTITY file SYSTEM "file://${outside}/Secret.cs"><!ENTITY big "&file;&file;">]><Project><PropertyGroup><AssemblyName>&big;</AssemblyName></PropertyGroup></Project>\n`,
    'Dtd/A.cs': 'class A { }\n',
    'Broken/Broken.csproj': '<Project><ItemGroup>',
    'Broken/B.cs': 'class B { void M( { \n',
    // Two projects in one directory: the second is left out, and a reference to it is dropped.
    'Pair/A.csproj': project([]), 'Pair/B.csproj': project([]), 'Pair/P.cs': 'public class P { }\n',
    'User/User.csproj': project(['..\\Pair\\B.csproj']), 'User/U.cs': 'class U { }\n',
    'Cycle/One/One.csproj': project(['..\\Two\\Two.csproj']), 'Cycle/One/One.cs': 'public class One { Two two; }\n',
    'Cycle/Two/Two.csproj': project(['..\\One\\One.csproj']), 'Cycle/Two/Two.cs': 'public class Two { One one; }\n',
  });
  // Not UTF-8: read in a single-byte encoding, as the compiler would, and parsed like any other file.
  fs.writeFileSync(path.join(root, 'App', 'Binary.cs'), Buffer.from([0x63, 0x6c, 0x61, 0x73, 0x73, 0x20, 0xff, 0xfe, 0x80]));
  fs.writeFileSync(path.join(root, 'App', 'Latin.cs'), Buffer.from('class Latin { string Era = "Bah\xe1\'\xed"; }\n', 'latin1'));
  if (process.platform !== 'win32') fs.symlinkSync(path.join(outside, 'Secret.cs'), path.join(root, 'App', 'Linked.cs'));
  const { facts } = extractFacts(root, { language: 'cs', config: loadConfig() });
  assert.deepEqual(schemaErrors('raw-facts', facts), []);
  assert.deepEqual(facts.files.map(file => file.path), ['App/Binary.cs', 'App/Latin.cs', 'App/Program.cs', 'Broken/B.cs', 'Cycle/One/One.cs', 'Cycle/Two/Two.cs', 'Dtd/A.cs', 'Pair/P.cs', 'User/U.cs']);
  assert.ok(!JSON.stringify(facts).includes('Secret { public'), 'no text from outside the tree is in the facts');
  assert.deepEqual(facts.imports.filter(edge => edge.resolved).map(edge => `${edge.from} -> ${edge.to}`), ['Cycle/One/One.cs -> Cycle/Two/Two.cs', 'Cycle/Two/Two.cs -> Cycle/One/One.cs']);
  assert.deepEqual(facts.parse_errors.map(error => error.path), ['App/Binary.cs', 'Broken/B.cs']);
  assert.equal(facts.languageScope.projects.find(p => p.directory === 'Dtd').name, 'Dtd', 'the refused project file contributes nothing but its location');
});
