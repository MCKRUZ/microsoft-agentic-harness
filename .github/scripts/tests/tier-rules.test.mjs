// Tests for tier-rules.mjs. The dangerous direction is a change classed too LOW, so most cases
// prove that something which could weaken a guard never lands in tier 0 or tier 1.
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { classify, normalizeFiles, isGated, isPlainDocPath, parseArgs } from '../tier-rules.mjs';

const SCRIPT = fileURLToPath(new URL('../tier-rules.mjs', import.meta.url));
const CODEOWNERS = fileURLToPath(new URL('../../CODEOWNERS', import.meta.url));

// One record shaped like GitHub's `pulls/{n}/files` response.
const api = (filename, over = {}) => ({ filename, status: 'modified', additions: 3, deletions: 1, patch: '@@ -1 +1 @@\n-a\n+b', ...over });
const tierOf = (records, opts) => classify(normalizeFiles(records), opts).tier;

test('plain documentation is tier 0', () => {
  assert.equal(tierOf([api('documentation/onboarding/chapter-03.md'), api('README.md'), api('documentation/architecture/index.html')]), 0);
});

test('a course folder whose name contains "agent" is still docs', () => {
  assert.equal(tierOf([api('documentation/agentic-harness-course/lesson-01.md'), api('documentation/agentic-harness-course/index.html')]), 0);
});

test('tests are never tier 0: a brand-new test file runs in CI once merged', () => {
  assert.equal(tierOf([api('src/Content/Tests/App.Tests/WidgetTests.cs', { status: 'added', deletions: 0 })]), 1);
  assert.equal(tierOf([api('src/Content/Tests/App.Tests/WidgetTests.cs')]), 1);
});

test('prompts, skills, agents, rules and templates Markdown are tier 1, never docs', () => {
  for (const p of ['skills/research/SKILL.md', 'agents/planner/AGENT.md', 'prompts/system.md', 'docs/my-prompt-notes.md',
    'notes/copilot-instructions.md', 'templates/pr.md', 'documentation/rules/x.md', '.claude/rules/review-cadence.md',
    '.claude/skills/pre-push-review/SKILL.md', '.claude/agents/planner.md']) {
    assert.equal(tierOf([api(p)]), 1, p);
  }
});

test('agent instruction files at any depth are tier 2', () => {
  for (const p of ['CLAUDE.md', 'AGENTS.md', 'src/Content/CLAUDE.md', 'documentation/agents.md', 'CLAUDE.local.md']) {
    assert.equal(tierOf([api(p)]), 2, p);
  }
});

test('docs-site scripts, styles and data are not plain docs', () => {
  for (const p of ['documentation/onboarding/assets/js/main.js', 'documentation/onboarding/assets/css/site.css', 'documentation/build.sh', 'documentation/reference/data.json', 'documentation/x/diagram.svg']) {
    assert.equal(tierOf([api(p)]), 1, p);
  }
});

test('docs-site HTML that adds something executable is not plain docs', () => {
  const p = 'documentation/onboarding/chapter-01.html';
  assert.equal(tierOf([api(p, { patch: '@@ -1 +1 @@\n+<p>text</p>' })]), 0);
  for (const bad of ['<script src="x.js"></script>', '<a href="javascript:alert(1)">x</a>', '<img src=x onerror="steal()">', '<iframe src="x">']) {
    assert.equal(tierOf([api(p, { patch: `@@ -1 +1 @@\n+${bad}` })]), 1, bad);
  }
});

test('HTML that GitHub sent no patch for is not plain docs (unread is never safe)', () => {
  const { patch, ...withoutPatch } = api('documentation/onboarding/chapter-01.html');
  assert.equal(tierOf([withoutPatch]), 1);
  assert.equal(tierOf([{ filename: 'documentation/old.html', status: 'removed', additions: 0, deletions: 40 }]), 1);
});

test('deleted docs HTML lines count: removing comment markers can switch on a script', () => {
  const p = 'documentation/onboarding/chapter-01.html';
  assert.equal(tierOf([api(p, { patch: '@@ -1,3 +1,1 @@\n-<!--\n <script src="x.js"></script>\n-->' })]), 1);
  assert.equal(tierOf([api(p, { patch: '@@ -1 +1 @@\n-<p>old</p>\n+<p>new</p>' })]), 0);
});

test('a removed docs page of inert HTML stays tier 0', () => {
  assert.equal(tierOf([{ filename: 'documentation/old.html', status: 'removed', patch: '@@ -1 +0,0 @@\n-<p>gone</p>' }]), 0);
});

test('path checks ignore case: on Windows these are the gated folders', () => {
  for (const p of ['.Claude/Hooks/x.ps1', 'Scripts/Rails/run-gates.sh', '.GitHub/workflows/ci.yml', '.Claude/Settings.json', 'Claude.md']) {
    assert.equal(tierOf([api(p)]), 2, p);
  }
  assert.equal(tierOf([api('.Claude/Rules/x.md')]), 1);
});

test('every CODEOWNERS path is gated, so the two lists cannot drift apart', () => {
  const patterns = readFileSync(CODEOWNERS, 'utf8').split('\n')
    .map((l) => l.trim().split(/\s+/)[0])
    .filter((p) => p && !p.startsWith('#') && p !== '*');
  assert.ok(patterns.length >= 10, `read ${patterns.length} CODEOWNERS paths`);
  for (const pattern of patterns) {
    const sample = pattern.replace(/^\*\*\//, 'src/Content/').replace(/^\//, '').replace(/\/$/, '/x.cs');
    assert.equal(isGated(sample), true, `${pattern} -> ${sample}`);
  }
});

test('the published OpenAPI contract is not plain docs', () => {
  assert.equal(tierOf([api('documentation/onboarding/assets/openapi/bundle-api.yaml')]), 1);
});

test('ordinary source and lockfiles are tier 1', () => {
  assert.equal(tierOf([api('src/Content/Application/Widget.cs')]), 1);
  assert.equal(tierOf([api('src/Content/Presentation/Presentation.WebUI/package-lock.json')]), 1);
});

test('the factory and the locks are tier 2', () => {
  for (const p of ['.github/workflows/ci.yml', '.github/correctness-review-rubric.md', '.github/CODEOWNERS', '.claude/hooks/review-gate.ps1',
    '.claude/settings.json', '.claude/settings.local.json', 'scripts/rails/run-gates.sh', 'infra/main.bicep', '.gitmodules', '.env',
    'src/Presentation/.env.production', 'src/Content/Infrastructure/Auth/JwtOptions.cs', 'src/Content/Domain/Identity/User.cs', 'src/X/Migrations/0001_init.cs']) {
    assert.equal(tierOf([api(p)]), 2, p);
  }
});

test("the repo's other auth folder spellings are gated too", () => {
  for (const p of ['src/Content/Infrastructure/Infrastructure.AI.MCPServer/Authentication/JwtSetup.cs', 'src/Content/Infrastructure/Infrastructure.AI.MCPServer/Authorization/Policy.cs', 'src/Content/Presentation/Presentation.Dashboard/src/auth/token.ts']) {
    assert.equal(tierOf([api(p)]), 2, p);
  }
});

test('a gated segment must be a directory, not a file-name fragment', () => {
  assert.equal(isGated('src/Content/Domain/AuthorName.cs'), false);
  assert.equal(isGated('src/Content/Auth.cs'), false);
  assert.equal(isGated('documentation/security-guide.md'), false);
});

test('renaming a file out of a gated folder keeps tier 2: the old name counts too', () => {
  const rec = api('documentation/moved.md', { status: 'renamed', previous_filename: '.github/correctness-review-rubric.md' });
  assert.equal(tierOf([rec]), 2);
});

test('renaming a skill into docs is not tier 0', () => {
  const rec = api('documentation/notes.md', { status: 'renamed', previous_filename: 'skills/research/SKILL.md' });
  assert.equal(tierOf([rec]), 1);
});

test('ordinary source outside the gated folders stays tier 1 whatever it mentions', () => {
  assert.equal(tierOf([api('src/Content/Application/Runs/RunHandler.cs', { patch: '@@ -1 +1 @@\n+[Authorize] OwnerId' })]), 1);
});

test('a file list GitHub cut short is tier 2', () => {
  assert.equal(tierOf([api('README.md')], { truncated: true }), 2);
});

test('size alone never raises the tier: a large source change is tier 1, large docs tier 0', () => {
  assert.equal(tierOf([api('src/A.cs', { additions: 9000, deletions: 4000 })]), 1);
  assert.equal(tierOf([api('documentation/guide.md', { additions: 5000, deletions: 0 })]), 0);
});

test('the security guide under documentation/ is docs, not a gated security folder', () => {
  assert.equal(tierOf([api('documentation/security/08-data-protection.html', { patch: '@@ -1 +1 @@\n+<p>x</p>' })]), 0);
  assert.equal(isGated('documentation/security/index.md'), false);
});

test('one higher-tier file lifts the whole change', () => {
  assert.equal(tierOf([api('README.md'), api('.github/workflows/ci.yml')]), 2);
  assert.equal(tierOf([api('README.md'), api('src/A.cs')]), 1);
});

test('the floor holds a tier up across pushes and says so', () => {
  const { tier, reasons } = classify(normalizeFiles([api('README.md')]), { floor: 2 });
  assert.equal(tier, 2);
  assert.match(reasons.at(-1), /held at tier 2/);
});

test('a floor below the computed tier changes nothing', () => {
  assert.equal(tierOf([api('src/A.cs')], { floor: 0 }), 1);
});

test('reasons say why', () => {
  const { reasons } = classify(normalizeFiles([api('.github/workflows/ci.yml')]));
  assert.match(reasons[0], /gated path: \.github\/workflows\/ci\.yml/);
});

test('an empty change is tier 0 with a reason', () => {
  assert.deepEqual(classify([]), { tier: 0, reasons: ['no changed files'] });
});

test('gh --paginate --slurp output (an array of pages) is flattened', () => {
  const files = normalizeFiles([[api('README.md')], [api('src/A.cs')]]);
  assert.deepEqual(files.map((f) => f.paths[0]), ['README.md', 'src/A.cs']);
});

test('a record without a filename is rejected, so the caller fails closed', () => {
  assert.throws(() => normalizeFiles([{ status: 'modified' }]), /no filename/);
});

test('isPlainDocPath treats non-docs-site Markdown as docs and other files as not', () => {
  const text = { addedText: '', deletedText: '' };
  assert.equal(isPlainDocPath('README.md', text), true);
  assert.equal(isPlainDocPath('LICENSE', text), false);
  assert.equal(isPlainDocPath('docs/x.html', text), false);
});

test('parseArgs refuses an empty or non-numeric count, so a failed lookup never reads as 0', () => {
  assert.throws(() => parseArgs(['--files', 'f.json', '--changed-files', '']), /changed-files/);
  assert.throws(() => parseArgs(['--files', 'f.json', '--changed-files', 'x']), /changed-files/);
  assert.throws(() => parseArgs(['--files', 'f.json']), /changed-files/);
  assert.throws(() => parseArgs(['--files', 'f.json', '--changed-files', '3', '--floor', '']), /floor/);
  assert.throws(() => parseArgs(['--changed-files', '3']), /files/);
  assert.deepEqual(parseArgs(['--files', 'f.json', '--changed-files', '3']), { files: 'f.json', changedFiles: 3, floor: 0 });
});

function runCli(records, ...args) {
  const dir = mkdtempSync(join(tmpdir(), 'tier-rules-'));
  const file = join(dir, 'files.json');
  writeFileSync(file, JSON.stringify(records));
  const env = { ...process.env, GITHUB_OUTPUT: '' };
  try {
    return { code: 0, out: execFileSync(process.execPath, [SCRIPT, '--files', file, ...args], { encoding: 'utf8', env, stdio: 'pipe' }) };
  } catch (err) {
    return { code: err.status, out: err.stdout };
  }
}

test('the CLI prints the tier and fails with exit 2 on bad input (the workflow then uses tier 2)', () => {
  assert.match(runCli([[api('README.md')]], '--changed-files', '1').out, /^tier=0$/m);
  assert.match(runCli([[api('README.md')]], '--changed-files', '5000').out, /^tier=2$/m);
  assert.match(runCli([[api('README.md')]], '--changed-files', '1', '--floor', '1').out, /^tier=1$/m);
  assert.equal(runCli([[api('README.md')]], '--changed-files', '').code, 2);
  assert.equal(runCli([[{ status: 'modified' }]], '--changed-files', '1').code, 2);
});
