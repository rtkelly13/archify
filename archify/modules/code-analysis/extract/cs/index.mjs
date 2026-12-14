import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { listFiles } from '../shared/files.mjs';
import { describeRepository } from '../shared/git.mjs';
import { fail } from '../shared/diagnostics.mjs';

export const id = 'cs';
export const REVISION = 1;
// The shared default include is unchanged, so existing findings stay comparable. C# is chosen with
// --language cs, or detected when the configuration's include lists **/*.cs.
const isSource = file => file.endsWith('.cs');
export const detect = (root, config, files = listFiles(root, config)) => files.some(isSource);
export const countSources = (root, config, files = listFiles(root, config)) => files.filter(isSource).length;
const script = fileURLToPath(new URL('./extract.cs', import.meta.url));

// The helper is a .NET file-based program. It compiles itself with the host SDK and reads the analyzed tree
// as source text: the target's projects are never restored, built or run.
export function extract(root) {
  const command = process.env.ARCHIFY_DOTNET || 'dotnet';
  // Run from the helper's own directory: the dotnet host reads global.json from the working directory, and one
  // in the analyzed tree could otherwise choose the SDK that compiles the helper.
  const result = spawnSync(command, ['run', script, '--', path.resolve(root)], { cwd: path.dirname(script), encoding: 'utf8', timeout: 600000, maxBuffer: 1024 * 1024 * 1024 });
  if (result.error || result.status !== 0) fail(result.error?.code === 'ENOENT' ? 'extract/cs-unavailable' : 'extract/cs-failed', 'The Roslyn source helper could not run. The .NET 10 SDK or later is required.', {
    subject: { command }, evidence: { code: result.error?.code ?? null, exit: result.status, stderr: result.stderr?.trim().split('\n').slice(-8) },
    supportedFixes: ['install the .NET 10 SDK and put dotnet on PATH', 'set ARCHIFY_DOTNET to an installed dotnet executable'],
  });
  let facts;
  try { facts = JSON.parse(result.stdout); } catch { fail('extract/cs-output-invalid', 'The Roslyn helper returned invalid JSON.', { supportedFixes: ['report this analyzer failure'] }); }
  return { ...facts, repository: { ...describeRepository(root), ...facts.repository } };
}
