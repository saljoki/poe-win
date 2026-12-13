// Run with Node 22+. Exercise the parser embedded in the single-file distribution.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { runInNewContext } from 'node:vm';
import { spawnSync } from 'node:child_process';

const html = readFileSync(new URL('../../src/Poe.Portable/index.html', import.meta.url), 'utf8');
const source = html.slice(html.indexOf('function parseDiff('), html.indexOf('function renderDiff('));
const parse = runInNewContext(source + '\nparseDiff');

test('Git hunks count old and new line numbers separately, even for header-like content', () => {
  const patch = ['diff --git a/x b/x', '--- a/x', '+++ b/x', '@@ -4,2 +4,3 @@ start',
    ' common', '--- previous', '+++ replacement', '+extra', '\\ No newline at end of file',
    '@@ -100 +101 @@', '-old', '+new'].join('\r\n');
  const {files, incomplete} = parse(patch);
  assert.equal(incomplete, false);
  assert.equal(files.length, 1);
  const [f] = files;
  assert.equal(f.label, 'x');
  assert.equal(f.added, 3);
  assert.equal(f.removed, 2);
  assert.equal(f.rows[2].old, 5);
  assert.equal(f.rows[2].next, undefined);
  assert.equal(f.rows[3].next, 5);
  assert.equal(f.rows.at(-1).next, 101);
});

test('new, deleted, renamed and binary entries do not invent text hunks', () => {
  const patch = '--- /dev/null\n+++ b/new name.txt\n@@ -0,0 +1 @@\n+one\n' +
    '--- a/old.txt\n+++ /dev/null\n@@ -2 +0,0 @@\n-two\n' +
    'diff --git a/foo b/bar\nrename from foo\nrename to bar\n' +
    'diff --git a/img b/img\nBinary files a/img and b/img differ\n';
  const {files, incomplete} = parse(patch);
  assert.equal(incomplete, false);
  assert.equal(files.length, 4);
  assert.equal(files[0].label, 'new name.txt');
  assert.equal(files[1].label, 'old.txt');
  assert.equal(files[1].rows[1].old, 2);
  assert.equal(files[2].rows.length + files[3].rows.length, 0);
});

test('malformed or partial hunks cannot appear complete', () => {
  for (const hunk of ['@@ -2,2 +1 @@\n-x\n+y', '@@@ -1 +1 @@@', '@@ -1 +1 @@\n-a\n+b\n+extra']) {
    assert.equal(parse('--- a/x\n+++ b/x\n' + hunk).incomplete, true);
  }
  assert.equal(parse('not a diff').files.length, 0);
});

test('actual git output: additions and deletions agree with git numstat', () => {
  const dir = mkdtempSync(join(tmpdir(), 'poe-diff-'));
  try {
    writeFileSync(join(dir, 'first'), 'unchanged\nremove\nstable\n');
    writeFileSync(join(dir, 'second'), 'unchanged\nreplacement\nextra\nstable\n');
    const git = (...args) => {
      const r = spawnSync('git', ['diff', '--no-index', '--no-ext-diff', '--no-textconv', ...args, '--', 'first', 'second'],
        {cwd:dir, encoding:'utf8'});
      assert.equal(r.status, 1, r.stderr);
      return r.stdout;
    };
    const [added, removed] = git('--numstat').split('\t').map(Number);
    const {files, incomplete} = parse(git());
    assert.equal(incomplete, false);
    assert.equal(files[0].added, added);
    assert.equal(files[0].removed, removed);
  } finally { rmSync(dir, {recursive:true, force:true}); }
});

test('flags only added conflict markers and trailing whitespace', () => {
  const {files} = parse('--- a/code\n+++ b/code\n@@ -1,2 +1,4 @@\n-<<<<<<< old\n context \n+<<<<<<< next\n+ok\n+space\t');
  assert.deepEqual(Array.from(files[0].rows, row => row.warning ?? ''), [
    '', '', '', 'Possible merge marker', '', 'Trailing whitespace'
  ]);
});

test('offline page has matching inline hashes and no external assets', async () => {
  const { createHash } = await import('node:crypto');
  assert.ok(html.includes("default-src 'none'"));
  assert.ok(html.includes("connect-src 'none'"));
  assert.doesNotMatch(html, /<(?:script|link|img|iframe)\b[^>]*(?:src|href)\s*=/i);
  for (const tag of ['script','style']) {
    const code = html.split('<'+tag+'>')[1].split('</'+tag+'>')[0].replaceAll('\r\n','\n');
    const hash = createHash('sha256').update(code).digest('base64');
    assert.ok(html.includes(tag + "-src 'sha256-" + hash + "'"));
  }
});
