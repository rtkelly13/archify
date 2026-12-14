import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { listFiles, snapshotFiles } from '../shared/files.mjs';
import { describeRepository } from '../shared/git.mjs';
import { fail } from '../shared/diagnostics.mjs';

export const id = 'fs';
export const REVISION = 1;
// The shared default include is unchanged, so existing findings stay comparable. F# is chosen with
// --language fs, or detected when the configuration's include lists **/*.fs.
const isSource = file => file.endsWith('.fs') || file.endsWith('.fsi');
export const detect = (root, config, files = listFiles(root, config)) => files.some(isSource);
export const countSources = (root, config, files = listFiles(root, config)) => files.filter(isSource).length;
const script = fileURLToPath(new URL('./extract.fsx', import.meta.url));

// Build output is never source.
const BUILD_OUTPUT = ['bin', 'obj', '.vs', '.idea', '.ionide', '.fake', 'paket-files', 'TestResults', 'artifacts'].map(name => `**/${name}/**`);
const captured = file => isSource(file) || file.endsWith('.fsproj') || /(^|\/)Directory\.Build\.props$/.test(file);

// The helper is an F# script that the host SDK's F# Interactive runs. It is given the captured source text on
// stdin and opens no file of the analyzed tree: the target's projects are never restored, built or run.
export function extract(root, config) {
  // The adapter is only reached for F#, so its own patterns join the configured ones; exclude still narrows them.
  const snapshot = snapshotFiles(root, {
    ...config, include: [...(config.include || []), '**/*.fs', '**/*.fsi', '**/*.fsproj', '**/Directory.Build.props'], exclude: [...(config.exclude || []), ...BUILD_OUTPUT],
  }, captured);
  // As the F# compiler does, read a file that is not valid UTF-8 in a single-byte encoding instead of refusing it.
  const utf8 = new TextDecoder('utf-8', { fatal: true });   // also drops a byte-order mark
  const sources = {};
  for (const [file, bytes] of snapshot) {
    try { sources[file] = utf8.decode(bytes); } catch { sources[file] = bytes.toString('latin1'); }
  }
  const command = process.env.ARCHIFY_DOTNET || 'dotnet';
  // Run from the helper's own directory: the dotnet host reads global.json from the working directory, and one
  // in the analyzed tree could otherwise choose the SDK that runs the helper.
  const result = spawnSync(command, ['fsi', '--quiet', '--exec', script], { cwd: path.dirname(script), input: JSON.stringify(sources), encoding: 'utf8', timeout: 1800000, maxBuffer: 1024 * 1024 * 1024 });
  if (result.error || result.status !== 0) fail(result.error?.code === 'ENOENT' ? 'extract/fs-unavailable' : 'extract/fs-failed', 'The F# source helper could not run. The .NET 10 SDK or later is required.', {
    subject: { command }, evidence: { code: result.error?.code ?? null, exit: result.status, stderr: result.stderr?.trim().split('\n').slice(-8) },
    supportedFixes: ['install the .NET 10 SDK and put dotnet on PATH', 'set ARCHIFY_DOTNET to an installed dotnet executable'],
  });
  let facts;
  // Package restore may print notices before the facts; the facts are the last line.
  try { facts = JSON.parse(result.stdout.trimEnd().split('\n').at(-1)); } catch { fail('extract/fs-output-invalid', 'The F# helper returned invalid JSON.', { supportedFixes: ['report this analyzer failure'] }); }
  return { ...facts, repository: { ...describeRepository(root), ...facts.repository } };
}
