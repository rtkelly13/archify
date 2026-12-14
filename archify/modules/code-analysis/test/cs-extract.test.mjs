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
    'src/Core/Rates.cs': 'source', 'tests/Core.Tests/OrderTests.cs': 'test',
  });

  const total = facts.functions.find(fn => fn.name === 'Total');
  // 1 + foreach + if + && + else-if; the else-if stays at its if's depth.
  assert.deepEqual([total.qualname, total.complexity, total.nesting, total.line, total.endLine], ['Order.Total(int[])', 5, 2, 4, 13]);
  assert.ok(facts.functions.some(fn => fn.qualname === '<top-level>' && fn.file === 'src/App/Program.cs'));

  const graph = buildGraph(facts, config);
  assert.equal(graph.modules.length, 2, 'the two non-test projects are the modules');
  assert.equal(graph.edges.length, 1);
  assert.deepEqual(schemaErrors('findings', evaluateGraph(graph, config, facts, { root })), []);
});

test('C# facts: a missing SDK is reported as a diagnostic', t => {
  const root = fixture(t, { 'A.cs': 'class A { }\n' });
  const previous = process.env.ARCHIFY_DOTNET;
  process.env.ARCHIFY_DOTNET = path.join(root, 'missing-dotnet');
  t.after(() => { if (previous === undefined) delete process.env.ARCHIFY_DOTNET; else process.env.ARCHIFY_DOTNET = previous; });
  assert.throws(() => extractFacts(root, { language: 'cs', config: loadConfig() }), error => error.diagnostics?.[0]?.code === 'extract/cs-unavailable');
});
