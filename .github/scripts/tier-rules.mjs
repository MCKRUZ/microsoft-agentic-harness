#!/usr/bin/env node
//
// tier-rules.mjs — the risk tier of a pull request, computed from the change itself (#987).
//
// The change sets the tier, never the author: the PR's title and description are never read.
// Path rules adapted from Anthropic's pr-review-crew `triage.py` (MIT; see
// documentation/design/987-review-gate-proposal.md, "How triage.py sets the tier"):
//
//   tier 0 — plain documentation only. Markdown outside the never-docs areas, and docs-site HTML or
//            images under documentation/ whose added lines are inert (no script, handler or link
//            that can run code).
//   tier 1 — everything else: source, tests (new or edited: merged test code runs in CI), prompts,
//            skills, agents and rules Markdown (including .claude/rules, .claude/skills), lockfiles.
//   tier 2 — the factory and the locks: the CODEOWNERS paths (.github/, .claude/settings*.json,
//            .claude/hooks/, scripts/rails/, infra/, and auth, identity, security and migrations
//            folders outside documentation/), CLAUDE.md, AGENTS.md, .gitmodules, .env files; or a
//            file list GitHub cut short.
//
// Paths only, on purpose. security-gate-scope.sh's content signal is built to be broad (it decides
// whether the security reviewer looks); replayed over the 30 PRs merged up to #1131 (2026-12-13) it fired on 21,
// which would have put 23 of 30 in tier 2. A reviewer's finding may raise the tier later (#987
// step 3); nothing lowers it.
//
// Rules only ever raise the tier. A renamed file is judged by its old path as well as its new one,
// so moving a file out of a gated folder cannot lower the tier. Keep the gated paths in step with
// .github/CODEOWNERS.
//
// CLI (used by .github/workflows/review-gate.yml):
//   node .github/scripts/tier-rules.mjs --files <pulls-files.json> --changed-files <n>
//        [--floor <0|1|2>]
// <pulls-files.json> is `gh api --paginate --slurp repos/{repo}/pulls/{n}/files` output; <n> is the
// PR's `changed_files`. Prints `tier=<n>` and `reasons=<...>`; appends both to $GITHUB_OUTPUT when
// set. Exit 2 when the input cannot be read: callers must fail closed to tier 2.

import { appendFileSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { isInertHtml } from './inert-html.mjs';

// Every comparison below is case-insensitive: on Windows, where this repo is developed,
// `.Claude/Hooks/x.ps1` is the hooks folder. The prefixes and folder names are the CODEOWNERS paths
// (a test holds the two lists together); the file names and `.env*` are the crew's always-critical
// additions, and `Authentication/`, `Authorization/` the repo's other spellings of `Auth/`.
const GATED_PREFIXES = ['.github/', '.claude/hooks/', 'scripts/rails/', 'infra/'];
const GATED_NAMES = ['claude.md', 'claude.local.md', 'agents.md', 'codeowners', '.gitmodules'];
const GATED_NAME_PATTERNS = [/^\.claude\/settings[^/]*\.json$/, /(^|\/)\.env[^/]*$/];
// Directory names. Not applied under documentation/: `documentation/security/` is the security
// guide, not security code.
const GATED_SEGMENTS = ['auth', 'authentication', 'authorization', 'identity', 'security', 'securityattributes', 'migrations'];

// Markdown here instructs an agent or ships as code, so it is never "plain docs" (crew NEVER_DOCS).
// Matched as whole directory names, not substrings: `documentation/agentic-harness-course/` is docs.
const NEVER_DOCS_PREFIXES = ['.claude/', '.github/', 'src/', 'documentation/onboarding/assets/openapi/'];
const NEVER_DOCS_SEGMENTS = ['prompts', 'skills', 'agents', 'rules', 'templates'];
const NEVER_DOCS_NAMES = ['agent.md', 'skill.md', 'review.md'];
const NEVER_DOCS_NAME_FRAGMENTS = ['prompt', 'instructions'];

// Published to GitHub Pages as-is. Scripts, styles and data files are not plain docs; HTML is,
// when every line the change adds AND every line it deletes is inert (inert-html.mjs). Deleted
// lines count because deleting the `<!--` around an existing `<script>` switches the script on.
const DOCS_SITE_EXTENSIONS = ['.md', '.html', '.png', '.jpg', '.jpeg', '.gif', '.webp'];

const fileName = (path) => path.split('/').at(-1);
const directories = (path) => path.split('/').slice(0, -1);

/** True when a change to this path needs tier 2. */
export function isGated(original) {
  const path = original.toLowerCase();
  if (GATED_PREFIXES.some((p) => path.startsWith(p))) return true;
  if (GATED_NAMES.includes(fileName(path))) return true;
  if (GATED_NAME_PATTERNS.some((re) => re.test(path))) return true;
  if (path.startsWith('documentation/')) return false;
  return directories(path).some((s) => GATED_SEGMENTS.includes(s));
}

function isNeverDocs(original) {
  const path = original.toLowerCase();
  const name = fileName(path);
  if (NEVER_DOCS_PREFIXES.some((p) => path.startsWith(p))) return true;
  if (NEVER_DOCS_NAMES.includes(name)) return true;
  if (NEVER_DOCS_NAME_FRAGMENTS.some((f) => name.includes(f))) return true;
  return directories(path).some((s) => NEVER_DOCS_SEGMENTS.includes(s));
}

/**
 * True when this one path is plain documentation, given the lines the change adds and deletes
 * (null when GitHub sent no patch).
 */
export function isPlainDocPath(original, { addedText, deletedText }) {
  if (isNeverDocs(original)) return false;
  const path = original.toLowerCase();
  const name = fileName(path);
  if (!path.startsWith('documentation/')) return name.endsWith('.md');
  if (!DOCS_SITE_EXTENSIONS.some((e) => name.endsWith(e))) return false;
  if (!name.endsWith('.html')) return true;
  // GitHub omits the patch for very large files: unread HTML is never plain docs.
  if (addedText === null || deletedText === null) return false;
  return isInertHtml(addedText) && isInertHtml(deletedText);
}

function isPlainDoc(file) {
  return file.paths.every((p) => isPlainDocPath(p, file));
}

function summarise(label, paths) {
  const more = paths.length > 3 ? ` (+${paths.length - 3})` : '';
  return `${label}: ${paths.slice(0, 3).join(', ')}${more}`;
}

function tier2Reasons(files, { truncated }) {
  const gated = [...new Set(files.flatMap((f) => f.paths).filter(isGated))];
  return [
    gated.length ? summarise('gated path', gated) : null,
    truncated ? 'GitHub cut the changed-file list short' : null,
  ].filter(Boolean);
}

/**
 * files: normalized records from {@link normalizeFiles}.
 * floor: the highest tier this PR has held before; the result never drops below it.
 * Returns { tier, reasons }.
 */
export function classify(files, { truncated = false, floor = 0 } = {}) {
  const computed = computeTier(files, { truncated });
  if (floor > computed.tier) {
    return { tier: floor, reasons: [...computed.reasons, `held at tier ${floor}: a tier never falls across pushes`] };
  }
  return computed;
}

function computeTier(files, opts) {
  const reasons = tier2Reasons(files, opts);
  if (reasons.length) return { tier: 2, reasons };
  const notDocs = files.filter((f) => !isPlainDoc(f)).map((f) => f.paths[0]);
  if (notDocs.length) return { tier: 1, reasons: [summarise('not plain docs', notDocs)] };
  return { tier: 0, reasons: [files.length ? 'plain documentation only' : 'no changed files'] };
}

function patchLines(patch, marker) {
  if (typeof patch !== 'string') return null;
  return patch.split('\n').filter((l) => l.startsWith(marker)).map((l) => l.slice(1)).join('\n');
}

/**
 * Turns GitHub's `pulls/{n}/files` records (one page, or the array of pages that
 * `gh api --paginate --slurp` prints) into { paths, status, addedText, deletedText }.
 * `paths` holds the old name of a renamed or copied file as well as the new one.
 * The texts are null when GitHub sent no patch (binary, or too large to show); unread HTML is
 * never plain docs. A removed file is judged by its deleted lines like any other change.
 */
export function normalizeFiles(apiFiles) {
  return apiFiles.flat().map((f) => {
    if (typeof f?.filename !== 'string') throw new Error('a file record has no filename');
    const paths = f.previous_filename ? [f.filename, f.previous_filename] : [f.filename];
    return { paths, status: f.status, addedText: patchLines(f.patch, '+'), deletedText: patchLines(f.patch, '-') };
  });
}

/** Strict: an empty or non-numeric value is an error, never 0, so a failed lookup fails closed. */
export function parseArgs(argv) {
  const pairs = argv.flatMap((arg, i) => (i % 2 === 0 ? [[arg.replace(/^--/, ''), argv[i + 1]]] : []));
  const opts = { floor: '0', ...Object.fromEntries(pairs) };
  if (!opts.files) throw new Error('missing --files');
  if (!/^\d+$/.test(opts['changed-files'] ?? '')) throw new Error('missing or bad --changed-files');
  if (!/^[012]$/.test(opts.floor ?? '')) throw new Error('--floor must be 0, 1 or 2');
  return { files: opts.files, changedFiles: Number(opts['changed-files']), floor: Number(opts.floor) };
}

function main(argv) {
  const args = parseArgs(argv);
  const files = normalizeFiles(JSON.parse(readFileSync(args.files, 'utf8')));
  const truncated = files.length < args.changedFiles;
  const { tier, reasons } = classify(files, { truncated, floor: args.floor });
  const out = `tier=${tier}\nreasons=${reasons.join('; ').replace(/[\r\n]+/g, ' ')}\n`;
  process.stdout.write(out);
  if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, out);
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  try {
    main(process.argv.slice(2));
  } catch (err) {
    console.error(`tier-rules: ${err.message}`);
    process.exit(2); // callers must fail closed: unable to classify is never below tier 2
  }
}
