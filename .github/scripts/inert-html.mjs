// inert-html.mjs — can the HTML a change adds run anything? Used by tier-rules.mjs (#987): docs-site
// HTML is tier 0 only when every line it adds is inert.
//
// An allowlist, not a denylist. A list of bad patterns misses the next spelling (`<img/onerror=…>`,
// `&#106;avascript:`, `<meta http-equiv=refresh>`), and a miss here lets a change skip Matt's
// review. So every tag and attribute the added lines contain must be a known-inert one, every link
// must use a known-safe scheme, and anything the parser cannot account for (a tag left open or
// continued from an unchanged line) counts as not inert. A false "not inert" costs one tier-1 read;
// a false "inert" costs an unreviewed script on the published docs site.

const INERT_TAGS = new Set([
  'a', 'abbr', 'article', 'aside', 'b', 'blockquote', 'br', 'caption', 'cite', 'code', 'col', 'colgroup',
  'dd', 'del', 'details', 'div', 'dl', 'dt', 'em', 'figcaption', 'figure', 'footer', 'h1', 'h2', 'h3',
  'h4', 'h5', 'h6', 'header', 'hr', 'i', 'img', 'ins', 'kbd', 'li', 'main', 'mark', 'nav', 'ol', 'p',
  'pre', 'q', 's', 'section', 'small', 'span', 'strong', 'sub', 'summary', 'sup', 'table', 'tbody',
  'td', 'tfoot', 'th', 'thead', 'time', 'tr', 'u', 'ul',
]);
const INERT_ATTRIBUTES = new Set([
  'alt', 'class', 'colspan', 'dir', 'height', 'href', 'id', 'lang', 'name', 'open', 'rel', 'role',
  'rowspan', 'scope', 'src', 'start', 'style', 'target', 'title', 'width',
]);
const INERT_ATTRIBUTE_PREFIXES = ['aria-', 'data-'];
const URL_ATTRIBUTES = new Set(['href', 'src']);
const SAFE_SCHEMES = ['http:', 'https:', 'mailto:'];

const TAG = /<\/?([a-zA-Z][\w-]*)((?:[^>"']|"[^"]*"|'[^']*')*)>/g;
const ATTRIBUTE = /([^\s"'=<>/]+)(?:\s*=\s*("[^"]*"|'[^']*'|[^\s>]+))?/g;
// What is left once every whole tag is removed must not hold the start of another one. This also
// rejects comments (`<!`): browsers end a comment at `--!>` as well as `-->`, so stripping comments
// with a pattern would hide whatever a browser reads after the early end.
const STRAY_TAG_START = /<[a-zA-Z/!?]/;
// Once whole tags are removed, a line holding an `=` and then a `>` continues a tag opened on a
// line this change did not add, so its attributes cannot be read here.
const TAG_CONTINUATION = /^[^<]*=[^<]*>/;
// CSS that can reach a script or a URL fetch.
const ACTIVE_STYLE = /expression\s*\(|javascript:|vbscript:|url\s*\(/i;

function decodeEntities(value) {
  return value
    .replace(/&#x([0-9a-f]+);?/gi, (_, h) => String.fromCodePoint(parseInt(h, 16)))
    .replace(/&#(\d+);?/g, (_, d) => String.fromCodePoint(Number(d)))
    .replace(/&colon;/gi, ':').replace(/&tab;/gi, '\t').replace(/&newline;/gi, '\n');
}

function isSafeUrl(raw) {
  // Browsers decode entities and drop whitespace and control characters before reading a scheme.
  const url = decodeEntities(raw).replace(/[\u0000- \u007f]/g, '').toLowerCase();
  const scheme = /^([a-z][a-z0-9+.-]*):/.exec(url);
  return scheme === null || SAFE_SCHEMES.includes(`${scheme[1]}:`);
}

function unquote(value) {
  return /^["']/.test(value) ? value.slice(1, -1) : value;
}

function isInertAttribute(name, rawValue) {
  const key = name.toLowerCase();
  const known = INERT_ATTRIBUTES.has(key) || INERT_ATTRIBUTE_PREFIXES.some((p) => key.startsWith(p));
  if (!known) return false;
  const value = rawValue === undefined ? '' : unquote(rawValue);
  if (URL_ATTRIBUTES.has(key)) return isSafeUrl(value);
  if (key === 'style') return !ACTIVE_STYLE.test(decodeEntities(value));
  return true;
}

function isInertTag(name, attributeText) {
  if (!INERT_TAGS.has(name.toLowerCase())) return false;
  return [...attributeText.matchAll(ATTRIBUTE)].every((m) => isInertAttribute(m[1], m[2]));
}

/**
 * True when the added HTML (added lines joined by newlines, with or without their `+` markers)
 * contains only inert tags, attributes and link schemes.
 */
export function isInertHtml(addedText) {
  // Drop the diff's `+` markers, or a tag split over two added lines reads `+` as an attribute.
  const text = addedText.split('\n').map((line) => line.replace(/^\+/, '')).join('\n');
  for (const m of text.matchAll(TAG)) {
    if (!isInertTag(m[1], m[2])) return false;
  }
  // Whole tags (a tag split over added lines included) are accounted for; judge what is left.
  const rest = text.replace(TAG, '');
  if (STRAY_TAG_START.test(rest)) return false;
  return !rest.split('\n').some((line) => TAG_CONTINUATION.test(line));
}
