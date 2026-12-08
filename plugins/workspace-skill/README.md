# workspace-skill

Plugin pack providing a workspace-bound skill that lets an agent inspect a
sandbox-injected working copy and propose changes through the harness's
`ChangeProposal` pipeline. Mutations never bypass the gate + approval flow.

## What you get

- `skills/workspace/SKILL.md` — the skill manifest.
- Five keyed-DI tools registered by `Infrastructure.AI`:
  - `read_file` — reads from the working copy.
  - `write_file` — submits a `ChangeProposal`; **does not** write to disk.
  - `list_files` — lists files (with optional glob filter).
  - `run_tests` — runs the test suite inside the sandbox.
  - `run_lint` — runs lint inside the sandbox.

## Hard guarantees

- `denied-tools` blocks `shell_exec` and `raw_filesystem` for this skill — even
  if those tools are loaded for other skills, they are unreachable here.
- `sandbox-required: true` in the skill manifest is declarative; the skill loader
  does not enforce it. The guarantee comes from the tools themselves: each of the
  five refuses to run when no workspace scope is active.
- `egress.allowlist: []` in the skill manifest is declarative and is not a
  deny-all switch: a skill's egress allowlist only adds hosts to the harness-wide
  `AppConfig:AI:Egress:DefaultAllowlist`, and that check covers only traffic sent
  through the named `egress` HttpClient (`AI:Egress:Enabled` defaults to
  `false`). The five tools make no HTTP calls themselves. `run_tests` and
  `run_lint` do not request network access from the sandbox, so under
  `Container` isolation the container gets no network; under the default
  `Process` isolation the test or lint command has no network restriction.
- `write_file` cannot mutate disk directly — by construction it dispatches a
  `SubmitChangeProposalCommand` and returns the resulting proposal id. The
  mutation only happens after gates pass and an approver signs off.

## Wiring it up

Reference the plugin in your `appsettings.json`:

```jsonc
{
  "AppConfig": {
    "AI": {
      "Plugins": {
        "Packages": [
          {
            "Name": "workspace-skill",
            "Path": "plugins/workspace-skill",
            "Enabled": true,
            "AllowedTools": ["read_file", "write_file", "list_files", "run_tests", "run_lint"],
            "DeniedTools": ["shell_exec", "raw_filesystem"]
          }
        ]
      }
    }
  }
}
```

The harness reads `plugin.json`, picks up the `skills/` folder, parses the
SKILL.md, and surfaces the skill at runtime. The `IWorkspaceContextAccessor`
ambient flows the sandbox-injected working-copy path into every tool
invocation.
