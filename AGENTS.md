<!-- gitnexus:start -->
# GitNexus — Code Intelligence

This project is indexed by GitNexus as **microsoft-agentic-harness**. Use the GitNexus MCP tools to understand code, assess impact, and navigate safely.

> Index stale? Run `node .gitnexus/run.cjs analyze --skip-agents-md` from the project root — it auto-selects an available runner. No `.gitnexus/run.cjs` yet? `npx gitnexus analyze --skip-agents-md` (npm 11 crash → `npm i -g gitnexus`; #1939). Keep `--skip-agents-md`: without it, analyze rewrites this section with its stock text.

## When to use it

- **Before editing a symbol other code depends on, run `impact({target: "symbolName", direction: "upstream"})`.** It finds callers the compiler misses, such as DI registrations and reflection. Tell the user the blast radius, and say so before going ahead when it rates HIGH or CRITICAL.
- **Before committing, run `detect_changes({scope: "compare", base_ref: "main"})`** to confirm the change touches only the symbols and flows you meant to.
- **Rename with `rename`, not find-and-replace.** It follows the call graph, so it catches the uses a text search misses.
- To explore unfamiliar code, `query({search_query: "concept"})` returns execution flows ranked by relevance, which beats grepping.
- For one symbol's callers, callees and flows, use `context({name: "symbolName"})`.
- For security review, `explain({target: "fileOrSymbol"})` lists taint findings (source→sink flows; needs `analyze --pdg`).

## Resources

| Resource | Use for |
|----------|---------|
| `gitnexus://repo/microsoft-agentic-harness/context` | Codebase overview, check index freshness |
| `gitnexus://repo/microsoft-agentic-harness/clusters` | All functional areas |
| `gitnexus://repo/microsoft-agentic-harness/processes` | All execution flows |
| `gitnexus://repo/microsoft-agentic-harness/process/{name}` | Step-by-step execution trace |

## CLI

| Task | Read this skill file |
|------|---------------------|
| Understand architecture / "How does X work?" | `.claude/skills/gitnexus/gitnexus-exploring/SKILL.md` |
| Blast radius / "What breaks if I change X?" | `.claude/skills/gitnexus/gitnexus-impact-analysis/SKILL.md` |
| Trace bugs / "Why is X failing?" | `.claude/skills/gitnexus/gitnexus-debugging/SKILL.md` |
| Rename / extract / split / refactor | `.claude/skills/gitnexus/gitnexus-refactoring/SKILL.md` |
| Tools, resources, schema reference | `.claude/skills/gitnexus/gitnexus-guide/SKILL.md` |
| Index, status, clean, wiki CLI commands | `.claude/skills/gitnexus/gitnexus-cli/SKILL.md` |

<!-- gitnexus:end -->
