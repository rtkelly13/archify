import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { classifyRole, lineCount, listFiles, snapshotFiles } from '../shared/files.mjs';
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

// Build output is never source. obj is read only for source-generator output a build left on disk.
const BUILD_OUTPUT = ['bin', '.vs', '.idea', 'TestResults', 'artifacts'].map(name => `**/${name}/**`);
const isMetadata = file => file.endsWith('.csproj') || /(^|\/)Directory\.Build\.props$/.test(file);
const captured = file => (isSource(file) || isMetadata(file)) && (!/(^|\/)obj\//.test(file) || /\/generated\/.*\.cs$/.test(file));

// The helper is a .NET file-based program that the host SDK compiles. It is given the captured source text on
// stdin and opens no file of the analyzed tree: the target's projects are never restored, built or run.
export function extract(root, config) {
  // The adapter is only reached for C#, so its own patterns join the configured ones; exclude still narrows them.
  const snapshot = snapshotFiles(root, {
    ...config, include: [...(config.include || []), '**/*.cs', '**/*.csproj', '**/Directory.Build.props'], exclude: [...(config.exclude || []), ...BUILD_OUTPUT],
  }, captured);
  const sources = {}, undecodable = [], unread = [];
  for (const [file, bytes] of snapshot) {
    try {
      sources[file] = new TextDecoder('utf-8', { fatal: true }).decode(bytes);   // also drops a byte-order mark
    } catch {
      // As for the other adapters, the file keeps its record and contributes nothing else.
      if (!isSource(file)) continue;
      const sourceText = bytes.toString('utf8');
      unread.push({ path: file, sourceText, loc: lineCount(sourceText), role: classifyRole(file, config.roles) });
      undecodable.push({ path: file, message: 'C# source must be UTF-8; this file could not be decoded.' });
    }
  }
  const command = process.env.ARCHIFY_DOTNET || 'dotnet';
  // Run from the helper's own directory: the dotnet host reads global.json from the working directory, and one
  // in the analyzed tree could otherwise choose the SDK that compiles the helper.
  const result = spawnSync(command, ['run', script], { cwd: path.dirname(script), input: JSON.stringify(sources), encoding: 'utf8', timeout: 600000, maxBuffer: 1024 * 1024 * 1024 });
  if (result.error || result.status !== 0) fail(result.error?.code === 'ENOENT' ? 'extract/cs-unavailable' : 'extract/cs-failed', 'The Roslyn source helper could not run. The .NET 10 SDK or later is required.', {
    subject: { command }, evidence: { code: result.error?.code ?? null, exit: result.status, stderr: result.stderr?.trim().split('\n').slice(-8) },
    supportedFixes: ['install the .NET 10 SDK and put dotnet on PATH', 'set ARCHIFY_DOTNET to an installed dotnet executable'],
  });
  let facts;
  try { facts = JSON.parse(result.stdout); } catch { fail('extract/cs-output-invalid', 'The Roslyn helper returned invalid JSON.', { supportedFixes: ['report this analyzer failure'] }); }
  const parse_errors = [...undecodable, ...(facts.parse_errors || [])];
  const files = [...facts.files, ...unread].sort((a, b) => a.path < b.path ? -1 : 1);
  return { ...facts, repository: { ...describeRepository(root), ...facts.repository }, files, ...(parse_errors.length ? { parse_errors } : {}) };
}
