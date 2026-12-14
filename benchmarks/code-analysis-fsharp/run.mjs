#!/usr/bin/env node
// Regression runs of the F# adapter over pinned public projects.
//
//   node benchmarks/code-analysis-fsharp/run.mjs                 run every project, compare with expected.json
//   node benchmarks/code-analysis-fsharp/run.mjs --only Dapper,Polly
//   node benchmarks/code-analysis-fsharp/run.mjs --skip-slow     leave out projects marked slow
//   node benchmarks/code-analysis-fsharp/run.mjs --update        record the results as expected.json and RESULTS.md
//   node benchmarks/code-analysis-fsharp/run.mjs --cache <dir>   keep the checkouts there (default: a temporary directory, removed afterwards)
//
// Needs git, network access to github.com and the .NET 10 SDK. Each project is fetched at its pinned commit and
// read as text: nothing in it is restored, built or run. Exit status is 1 when a run fails or differs.
import { spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { extractFacts, buildGraph, evaluateGraph, loadConfig } from '../../archify/modules/code-analysis/lib/analysis.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const args = process.argv.slice(2);
const flag = name => args.includes(name);
const option = name => args.includes(name) ? args[args.indexOf(name) + 1] : null;
const { projects, notInTheSet = [] } = JSON.parse(fs.readFileSync(path.join(here, 'projects.json'), 'utf8'));
const expectedFile = path.join(here, 'expected.json');
const expected = fs.existsSync(expectedFile) ? JSON.parse(fs.readFileSync(expectedFile, 'utf8')) : { environment: {}, projects: {} };
const only = option('--only')?.split(',');
const selected = projects.filter(p => only ? only.includes(p.name) : !(flag('--skip-slow') && p.slow));
const cache = option('--cache') ? path.resolve(option('--cache')) : fs.mkdtempSync(path.join(os.tmpdir(), 'archify-fs-regression-'));
const sha256 = value => crypto.createHash('sha256').update(typeof value === 'string' ? value : JSON.stringify(value)).digest('hex');

// A checkout is untrusted: no hooks, filters, symbolic links or submodules, and only the one pinned commit.
function checkout(project) {
  const dir = path.join(cache, project.name);
  const git = (...command) => {
    const result = spawnSync('git', ['-c', 'core.hooksPath=/dev/null', '-c', 'core.symlinks=false', '-c', 'core.fsmonitor=false', '-c', 'filter.lfs.smudge=', '-c', 'filter.lfs.process=',
      '-c', 'filter.lfs.required=false', '-c', 'advice.detachedHead=false', '-C', dir, ...command], { encoding: 'utf8', env: { ...process.env, GIT_TERMINAL_PROMPT: '0', GIT_LFS_SKIP_SMUDGE: '1' } });
    if (result.status !== 0) throw new Error(`git ${command[0]} failed: ${(result.stderr || result.error?.message || '').trim().split('\n').at(-1)}`);
    return result.stdout.trim();
  };
  if (fs.existsSync(path.join(dir, '.git')) && git('rev-parse', 'HEAD') === project.commit) return dir;
  fs.rmSync(dir, { recursive: true, force: true });
  fs.mkdirSync(dir, { recursive: true });
  git('init', '--quiet');
  git('fetch', '--quiet', '--depth', '1', '--no-tags', project.url, project.commit);
  git('checkout', '--quiet', '--detach', 'FETCH_HEAD');
  return dir;
}

function measure(project) {
  const started = Date.now();
  try {
    const root = checkout(project), fetched = Date.now(), config = loadConfig();
    const { facts } = extractFacts(root, { language: 'fs', config });
    const extracted = Date.now();
    const graph = buildGraph(facts, config);
    const findings = evaluateGraph(graph, config, facts, { root }).diagnostics;
    const count = (items, key) => Object.fromEntries([...items.reduce((m, item) => m.set(key(item), (m.get(key(item)) || 0) + 1), new Map())].sort());
    const scope = facts.languageScope;
    return {
      status: 'ok',
      seconds: { fetch: (fetched - started) / 1000, extract: (extracted - fetched) / 1000, evaluate: (Date.now() - extracted) / 1000 },
      measured: {
        files: facts.files.length, roles: count(facts.files, file => file.role), lines: facts.files.reduce((sum, file) => sum + file.loc, 0),
        projects: scope.projects.length, testProjects: scope.projects.filter(p => p.test).length,
        modules: graph.modules.length, moduleEdges: graph.edges.length,
        dependencies: facts.imports.filter(edge => edge.resolved).length, externalNamespaces: facts.unresolved.external,
        functions: facts.functions.length, maxComplexity: Math.max(0, ...facts.functions.map(fn => fn.complexity)), maxNesting: Math.max(0, ...facts.functions.map(fn => fn.nesting)),
        symbolUses: scope.typing.symbolUses, typeErrors: scope.typing.errors,
        excluded: count(scope.excludedFiles, file => file.reason), parseErrors: facts.parse_errors?.length || 0,
        findings: count(findings, finding => `${finding.code}:${finding.severity}`),
        // Any change to what the adapter reports changes these, whatever the counts above say.
        factsDigest: sha256({ files: facts.files.map(file => [file.path, file.role, file.loc]), imports: facts.imports, functions: facts.functions, scope }),
        findingsDigest: sha256(findings),
      },
    };
  } catch (error) {
    const diagnostic = error.diagnostics?.[0];
    return { status: 'failed', seconds: { total: (Date.now() - started) / 1000 }, error: diagnostic ? `${diagnostic.code}: ${[diagnostic.message, ...(diagnostic.evidence?.stderr || [])].join(' | ')}` : String(error.message || error) };
  }
}

const version = command => spawnSync(process.env.ARCHIFY_DOTNET || 'dotnet', command, { encoding: 'utf8', cwd: here }).stdout?.trim() || 'unavailable';
const environment = { dotnetSdk: version(['--version']), node: process.version, platform: `${process.platform}-${process.arch}` };
const differences = (before, after, prefix = '') => [...new Set([...Object.keys(before || {}), ...Object.keys(after || {})])].sort().flatMap(key => {
  const a = before?.[key], b = after?.[key];
  if (typeof a === 'object' || typeof b === 'object') return differences(a, b, `${prefix}${key}.`);
  return a === b ? [] : [`${prefix}${key}: ${a ?? 'none'} -> ${b ?? 'none'}`];
});

const results = {};
for (const project of selected) {
  process.stderr.write(`${project.name} @ ${project.commit.slice(0, 10)} ... `);
  const result = results[project.name] = { commit: project.commit, ...measure(project) };
  const known = expected.projects[project.name];
  result.verdict = result.status !== 'ok' ? 'failed' : !known || known.commit !== project.commit ? 'new' : differences(known.measured, result.measured).length ? 'changed' : 'same';
  result.changes = result.verdict === 'changed' ? differences(known.measured, result.measured) : [];
  process.stderr.write(`${result.verdict} (${Object.values(result.seconds).reduce((a, b) => a + b, 0).toFixed(1)}s)\n`);
  for (const line of [result.error, ...result.changes].filter(Boolean)) process.stderr.write(`    ${line}\n`);
}
if (!option('--cache')) fs.rmSync(cache, { recursive: true, force: true });

const percent = (part, whole) => whole ? `${(100 * part / whole).toFixed(1)}%` : '-';
const row = cells => `| ${cells.join(' | ')} |`;
const report = verdictOf => [
  '# F# adapter: regression runs', '',
  `Environment: .NET SDK ${environment.dotnetSdk}, Node ${environment.node}, ${environment.platform}. Run with \`node benchmarks/code-analysis-fsharp/run.mjs\`.`,
  'Framework types are bound against the running .NET runtime, so the type-error counts and digests belong to this SDK.', '',
  '## Projects', '',
  row(['Project', 'Licence', 'Commit', 'Why it is in the set']), row(['---', '---', '---', '---']),
  ...projects.map(p => row([`[${p.name}](${p.url})`, p.license, `\`${p.commit.slice(0, 10)}\``, p.value + (p.slow ? ' Marked slow.' : '')])), '',
  ...(notInTheSet.length ? ['Not in the set:', '', ...notInTheSet.map(p => `- [${p.name}](${p.url}) (${p.license}): ${p.reason}`), ''] : []),
  '## Runs', '',
  row(['Project', 'Result', 'Files', 'Lines', 'Projects (test)', 'Modules / edges', 'File dependencies', 'Functions', 'Max complexity', 'Type errors', 'Parse errors', 'Findings', 'Extract s', 'Evaluate s']),
  row(Array(14).fill('---')),
  ...selected.map(p => {
    const r = results[p.name], m = r.measured;
    return row(m ? [p.name, verdictOf(r), m.files, m.lines, `${m.projects} (${m.testProjects})`, `${m.modules} / ${m.moduleEdges}`, m.dependencies, m.functions, m.maxComplexity, m.typeErrors, m.parseErrors,
      Object.values(m.findings).reduce((a, b) => a + b, 0), r.seconds.extract.toFixed(1), r.seconds.evaluate.toFixed(1)] : [p.name, 'failed', ...Array(12).fill('')]);
  }), '',
  ...selected.filter(p => results[p.name].status !== 'ok').flatMap(p => [`- **${p.name} failed:** ${results[p.name].error}`]),
  ...selected.filter(p => verdictOf(results[p.name]) === 'changed').flatMap(p => [`- **${p.name} changed:**`, ...results[p.name].changes.map(change => `  - ${change}`)]), '',
  '## Findings by rule', '',
  ...selected.filter(p => results[p.name].measured).map(p => `- **${p.name}:** ${Object.entries(results[p.name].measured.findings).map(([rule, n]) => `${rule} ${n}`).join(', ') || 'none'}`), '',
].join('\n');
console.log(report(r => r.verdict));
if (option('--report')) fs.writeFileSync(path.resolve(option('--report')), report(r => r.verdict));
if (flag('--update')) {
  const kept = { ...expected.projects, ...Object.fromEntries(Object.entries(results).filter(([, r]) => r.status === 'ok').map(([name, r]) => [name, { commit: r.commit, measured: r.measured }])) };
  fs.writeFileSync(expectedFile, `${JSON.stringify({ environment, projects: Object.fromEntries(projects.filter(p => kept[p.name]).map(p => [p.name, kept[p.name]])) }, null, 2)}\n`);
  if (!only && !flag('--skip-slow')) fs.writeFileSync(path.join(here, 'RESULTS.md'), report(r => r.status === 'ok' ? 'recorded' : 'failed'));
}
process.exit(Object.values(results).some(r => r.verdict === 'failed' || (r.verdict === 'changed' && !flag('--update'))) ? 1 : 0);
