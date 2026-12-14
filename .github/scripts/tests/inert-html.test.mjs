// Tests for inert-html.mjs. A false "inert" lets a script reach the docs site without Matt's review,
// so most cases are known bypasses of a denylist that must all come back "not inert".
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isInertHtml } from '../inert-html.mjs';

const added = (...lines) => lines.join('\n');

test('ordinary docs markup is inert', () => {
  assert.equal(isInertHtml(added(
    '<h2 id="setup">Setup</h2>',
    '<p class="lead">Run <code>dotnet build</code> first. See <a href="https://example.com/x">the guide</a>.</p>',
    '<div class="card" data-step="2" aria-label="step two" style="margin: 0 4px"><strong>Note</strong></div>',
    '<table><thead><tr><th scope="col">A</th></tr></thead><tbody><tr><td colspan="2">1 &lt; 2</td></tr></tbody></table>',
    '<a href="#setup">back</a> <a href="../index.html">home</a> <a href="mailto:x@example.com">mail</a>',
    '<img src="assets/diagram.png" alt="diagram">',
    'Plain text line with no markup.',
  )), true);
});

test('text that only mentions tags, escaped, is inert', () => {
  assert.equal(isInertHtml(added('<pre><code>&lt;script&gt;alert(1)&lt;/script&gt;</code></pre>')), true);
});

test('script, style, link, meta, base, form, iframe, object, embed, svg and button are not inert', () => {
  for (const html of ['<script>x()</script>', '<SCRIPT src="x.js"></SCRIPT>', '<style>body{}</style>', '<link rel="stylesheet" href="x.css">',
    '<meta http-equiv="refresh" content="0;url=https://evil">', '<base href="https://evil/">', '<form action="https://evil"><p>x</p></form>',
    '<iframe srcdoc="x"></iframe>', '<object data="x"></object>', '<embed src="x">', '<svg onload="x()"></svg>', '<button>go</button>']) {
    assert.equal(isInertHtml(added(html)), false, html);
  }
});

test('every event-handler spelling is not inert', () => {
  for (const html of ['<img src=x onerror="steal()">', '<img/onerror=steal()>', '<p ONCLICK="x()">a</p>', '<div\tonmouseover=x()>a</div>', '<a href="#" onclick=\'x()\'>a</a>']) {
    assert.equal(isInertHtml(added(html)), false, html);
  }
});

test('script URLs are not inert, however they are spelled', () => {
  for (const href of ['javascript:x()', 'JaVaScRiPt:x()', ' javascript:x()', 'java\tscript:x()', '&#106;avascript:x()',
    '&#x6A;avascript:x()', 'javascript&colon;x()', 'vbscript:x', 'data:text/html,<script>x()</script>']) {
    assert.equal(isInertHtml(added(`<a href="${href}">a</a>`)), false, href);
  }
});

test('style that can run script or fetch a URL is not inert', () => {
  assert.equal(isInertHtml(added('<div style="width: expression(alert(1))">a</div>')), false);
  assert.equal(isInertHtml(added('<div style="background: url(https://evil/x)">a</div>')), false);
});

test('an unknown tag or attribute is not inert', () => {
  assert.equal(isInertHtml(added('<marquee>x</marquee>')), false);
  assert.equal(isInertHtml(added('<p draggable="true">x</p>')), false);
});

test('a tag continued from a line the change did not add is not inert', () => {
  // The tag opened on an unchanged line; only its attributes were added.
  assert.equal(isInertHtml(added('  onerror="steal()">')), false);
  assert.equal(isInertHtml(added('  class="x" onclick="y()">')), false);
});

test('an added comment is not inert: a browser may end it early', () => {
  assert.equal(isInertHtml(added('<!-- note -->')), false);
  assert.equal(isInertHtml(added('<!-- x --!><script>steal()</script> -->')), false);
  assert.equal(isInertHtml(added('<!--><img src=x onerror=steal()>-->')), false);
});

test('a tag left open at the end of the added lines is not inert', () => {
  assert.equal(isInertHtml(added('<p>ok</p><script')), false);
});

test('a tag split across added lines is still read whole', () => {
  assert.equal(isInertHtml(added('<img src="x.png"', '  onerror="steal()">')), false);
  assert.equal(isInertHtml(added('<img src="x.png"', '  alt="ok">')), true);
});

test('a tag closed on a line outside the change, or an attribute fragment, is not inert', () => {
  // Deleting `">` or `"` from the middle of a tag changes how the rest of the line is read.
  assert.equal(isInertHtml(added('">')), false);
  assert.equal(isInertHtml(added('  title="x"')), false);
  assert.equal(isInertHtml(added('-->')), false);
});

test('a quoted ">" inside an attribute does not end the tag early', () => {
  assert.equal(isInertHtml(added('<p title="a > b" onclick="x()">t</p>')), false);
});
