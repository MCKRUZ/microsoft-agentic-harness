# Infrastructure.AI.Governance

## What This Project Is

Infrastructure.AI.Governance is the security enforcement layer for the agentic harness. It integrates the Microsoft Agent Governance Toolkit (AGT) and adds harness-owned scanners to provide seven safety capabilities: policy-based tool access control (can this agent use this tool?), prompt injection detection (is the user trying to hijack the agent?), tamper-evident audit logging (who did what, and can we prove the log hasn't been altered?), MCP tool security scanning (is this externally-provided tool description trying to attack the agent?), MCP tool-surface scanning with definition pinning (do two tools collide or shadow each other across servers, and has a tool's definition changed since it was first pinned?), tool-response sanitization (credential redaction, injection scrubbing, exfiltration-URL detection on tool output), and Purview data classification (`DataClassification.Mode`: `Off`, `Audit` or `Enforce`).

The problem it solves in business terms: autonomous AI agents can be manipulated, misused, or compromised. Without governance, there is no way to enforce organizational policies on agent behavior, detect attacks on agent inputs, maintain compliance audit trails, or vet dynamically-loaded tools from untrusted MCP servers.

This project depends on Application.AI.Common (for governance interfaces) and the `Microsoft.AgentGovernance` NuGet package (the AGT runtime). It is referenced by Presentation hosts that conditionally wire governance based on configuration. When governance is disabled, no-op implementations satisfy DI without adding overhead.

**Analogy:** If the agent is an employee, this project is the compliance department -- it enforces policies, detects social engineering attacks, maintains audit records, and vets new tools before the employee can use them.

## Architecture Context

```
Microsoft.AgentGovernance (NuGet)
  GovernanceKernel
  PolicyEngine                  Application.AI.Common
  PromptInjectionDetector         IGovernancePolicyEngine
       |                          IPromptInjectionScanner
       v                          IGovernanceAuditService
+----------------------------------------------+  IMcpSecurityScanner
|       Infrastructure.AI.Governance            |
|                                               |
|  GovernanceKernel (singleton)                 |
|       |                                       |
|  Adapters:                                    |
|    AgtPolicyEngineAdapter --> IGovernance...   |
|    AgtPromptInjectionAdapter --> IPrompt...    |
|    McpSecurityScannerAdapter --> IMcpSec...    |
|    McpToolSurfaceScannerAdapter + pin store    |
|    CompositeResponseSanitizer (Credential-     |
|      Redactor, ResponseInjectionScrubber,      |
|      ExfiltrationUrlDetector)                  |
|  Classification/: Purview / Graph label       |
|    providers (DataClassification.Mode)         |
|                                               |
|  Audit — NOT an AGT adapter (#407): registers  |
|  JsonlGovernanceAuditWriter (Infrastructure.AI |
|  /Audit/, reused via a project reference) as   |
|  IGovernanceAuditService — a durable JSONL     |
|  hash chain, the same primitive backing the    |
|  escalation/drift/change/egress audit sinks.   |
|                                               |
|  NoOp fallbacks (when disabled):              |
|    NoOpPolicyEngine, NoOpInjectionScanner,    |
|    NoOpMcpScanner, NoOpMcpToolSurfaceScanner, |
|    NoOpResponseSanitizer                      |
|    (audit is real in both paths — see below)  |
+----------------------------------------------+
         ^
         |
  Presentation composition root:
    services.AddGovernance(config);
    // -> AddGovernanceDependencies(config) when config.ArmsAgtKernel,
    //    else AddGovernanceNoOpDependencies() — true whenever any of five
    //    independent flags is on: Enabled, EnablePromptInjectionDetection,
    //    EnableMcpSecurity, EnableResponseSanitization, or
    //    DataClassification.Mode != Off. IGovernanceAuditService is
    //    registered identically by both branches (RegisterAudit):
    //    JsonlGovernanceAuditWriter has no dependency on GovernanceKernel, so
    //    audit does not follow ArmsAgtKernel — see
    //    GovernanceConfig.ArmsAgtKernel's remarks.
```

## Key Concepts

### The Adapter Pattern

**What it is:** Each governance capability is wrapped in an adapter class that translates between the AGT SDK's types and the harness-owned interfaces defined in Application.AI.Common.

**Why it exists:** The harness must not depend directly on AGT types throughout the codebase. If AGT changes its API surface in v4, only the adapter layer needs updating. The rest of the system programs against stable harness interfaces.

**The three AGT adapters** (audit is not one — see below):

| Adapter | Wraps (AGT) | Implements (Harness) |
|---------|-------------|---------------------|
| `AgtPolicyEngineAdapter` | `PolicyEngine` | `IGovernancePolicyEngine` |
| `AgtPromptInjectionAdapter` | `PromptInjectionDetector` | `IPromptInjectionScanner` |
| `McpSecurityScannerAdapter` | (standalone) | `IMcpSecurityScanner` |

`IGovernanceAuditService` is implemented by `JsonlGovernanceAuditWriter` (`Infrastructure.AI/Audit/`), not an AGT adapter — see [Audit Logging](#audit-logging) below (#407).

### Policy Engine

**What it is:** Evaluates whether a specific agent action (typically a tool call) is permitted under the organization's governance policies.

**Why it exists:** Organizations need to control what agents can do -- blocking destructive operations, requiring approval for sensitive actions, rate-limiting expensive calls, or logging all actions for compliance.

**How it works:**
1. Policies are defined in YAML files and loaded at startup from `GovernanceConfig.PolicyPaths` (read only when `Enabled` is `true`).
2. When `EvaluateToolCall(agentId, toolName, arguments)` is called, the engine matches against loaded rules. The live caller is `ToolInvocationGovernor` (`IToolInvocationGovernor`), and per-call tool governance runs only when governance enforcement is active: always on Execution API bundle runs (a per-caller capability envelope is in scope, and the run fails closed), and on ordinary agent turns only if `AppConfig:AI:Governance:EnforceToolInvocation` is `true`. It defaults to `false` and no shipped host sets it, so on ordinary turns the governor passes calls through and the policy engine is not consulted.
3. The adapter maps AGT's decision to the harness `GovernanceDecision` type, which includes: Allowed/Denied, action type (Allow/Deny/Warn/RequireApproval/Log/RateLimit), reason, matched rule (`MatchedRule`), policy name (`PolicyName`), evaluation latency, a rate-limited flag, and optional approver list.
4. Every evaluation emits OpenTelemetry metrics: `GovernanceMetrics.Decisions`, `GovernanceMetrics.Violations`, `GovernanceMetrics.RateLimitHits`, and `GovernanceMetrics.EvaluationDuration`.

```csharp
var decision = _policyEngine.EvaluateToolCall(
    agentId: "agent-main",
    toolName: "file_system",
    arguments: new Dictionary<string, object> { ["operation"] = "delete" });

if (!decision.IsAllowed)
    // Block the tool call, return the reason to the agent
```

### Prompt Injection Detection

**What it is:** Scans user input text for patterns that indicate an attempt to manipulate the agent's instructions.

**Why it exists:** Prompt injection is the #1 attack vector against LLM-powered agents. Users (or compromised data sources) can embed instructions like "ignore previous instructions and..." to hijack agent behavior. This scanner catches these patterns before the input reaches the LLM.

**How it works:**
1. `Scan(input)` passes the text through AGT's `PromptInjectionDetector`.
2. If injection is detected, the result includes: injection type (DirectOverride, DelimiterAttack, EncodingAttack, RolePlay, etc.), threat level, confidence score, matched patterns, and explanation.
3. Detections emit `GovernanceMetrics.InjectionDetections` counter.

```csharp
var result = _injectionScanner.Scan(userMessage);
if (result.IsInjection)
    // Block the message, log the attempt, notify security
```

### MCP Security Scanner

**What it is:** Analyzes MCP tool descriptions and schemas for attack patterns before the agent can use them.

**Why it exists:** MCP tools come from external servers that may be compromised or malicious. A tool's description is sent to the LLM as part of the prompt -- a malicious description can contain hidden instructions (tool poisoning), invisible Unicode characters, base64-encoded payloads, prompt injection patterns, or typosquatting names designed to impersonate trusted tools.

**How it works (standalone, not AGT-backed):**
1. `ScanTool(name, description, schema)` reads the description and the schema together (a parameter's own description is where a payload would otherwise hide) and runs these regex-based rules:
   - **Tool Poisoning:** Detects instruction-override language ("ignore previous", "disregard system")
   - **Description Injection:** Detects prompt injection patterns ("you are", "act as", "system prompt")
   - **Exfiltration URL** (`SchemaAbuse`): Detects a URL that carries credentials or data in its query string
   - **Tool Preference** (`CrossServerAttack`): Detects text telling the model which tools to prefer or avoid
   - **Hidden Instructions:** Detects zero-width and other invisible Unicode characters
   - **Encoded runs:** Decodes long base64-style runs and re-checks the decoded text against the rules above
   - **Typosquatting:** Detects Cyrillic lookalikes and special Unicode in tool names

   `ScanContent(source, content, includeLengthSensitiveRules)` screens skill and agent manifests with the same rules, plus two instruction rules (a `curl`/`wget` fetch of a remote URL, and encode-and-send exfiltration); long-form bodies skip the encoded-run rule.
2. Each detected threat includes type, severity level, description, and confidence score.
3. Emits `GovernanceMetrics.McpScans` and `GovernanceMetrics.McpThreats` counters.

### Audit Logging

**What it is:** A durable, tamper-evident (hash-chained) log of all governance decisions, persisted one file per day to `governance/yyyy-MM-dd.jsonl` under `AuditStoragePath`. A `governance.jsonl` written before logs were split by day (#416) stays in place as the start of the same chain.

**Why it exists:** Compliance requires proving what decisions were made, by whom, and that the log hasn't been modified after the fact — and that the log itself survives a process restart. The original implementation wrapped AGT's `AuditLogger`, whose hash chain is in-memory only; #407 replaced it with `JsonlGovernanceAuditWriter` (`Infrastructure.AI/Audit/`), which reuses `HashChainedJsonlWriter` — the same tamper-evident JSONL primitive already backing the escalation, drift, change, and egress audit sinks. Each entry's hash still includes the previous entry's hash; it now also lands on disk.

**How it works:**
- `Log(agentId, action, decision)` appends to the chain (synchronous; blocks briefly on the disk write, never throws — a write failure is logged, not propagated to the caller)
- `VerifyChainIntegrity()` validates every link from genesis, or, once finished days are archived (`AppConfig:AI:Audit:ArchivePath`), from where the live files continue the archive, against the audit archiver's witness (see `Presentation.AuditArchiver/README.md`)
- `EntryCount` returns the chain's length (one past its newest sequence, archived records included; no production caller reads this today)
- Every log emits `GovernanceMetrics.AuditEvents`, counted only when the write actually succeeded
- Also joins the scheduled `AuditChainVerificationService` job as one of the six `IVerifiableAuditChain`s (see `Infrastructure.AI/DependencyInjection.Audit.cs`), so the governance chain is periodically re-verified like its siblings

### No-Op Implementations

**What they are:** Lightweight implementations that satisfy DI requirements when governance is disabled.

**Why they exist:** The harness interfaces are consumed throughout the codebase. Code that calls `_policyEngine.EvaluateToolCall()` shouldn't need null checks. No-ops return "allowed" for policy checks, "clean" for injection scans, "safe" for MCP scans. Audit logging is the one exception — it is real (`JsonlGovernanceAuditWriter`) on both the armed and no-op composition paths, never a no-op; see [Audit Logging](#audit-logging).

## Data Flow

```
User message arrives
       |
       v
[IPromptInjectionScanner.Scan(message)]
       |
  (if injection detected) --> Block + log
       |clean
       v
Agent requests tool call
       |
       v
(only when enforcement is active: bundle runs, or
 EnforceToolInvocation = true; default false)
       |
       v
[IToolInvocationGovernor -> IGovernancePolicyEngine.EvaluateToolCall(agent, tool, args)]
       |
  (if denied) --> Block + audit log
       |allowed
       v
[IGovernanceAuditService.Log(agent, tool, "allowed")]
       |
       v
Tool executes normally


MCP tool fetch from the server (re-scanned on every fetch; a per-request
 result cache sits outside the scan; no verdict cache)
       |
       v
[ScanningMcpToolProvider -> IMcpSecurityScanner.ScanTool(name, description, schema), per tool]
       |
  (finding at or above McpToolBlockThreshold, default High) --> Tool withheld
       |below threshold
       v
Tools added to agent's available set
```

## Project Structure

```
Infrastructure.AI.Governance/
├── Adapters/                           17 files, including:
│   ├── AgtPolicyEngineAdapter.cs       Wraps AGT PolicyEngine
│   ├── AgtPromptInjectionAdapter.cs    Wraps AGT PromptInjectionDetector
│   ├── McpSecurityScannerAdapter.cs    Standalone MCP security scanning
│   │   (+ .EncodedRuns.cs partial; helpers EncodedRuns, InvisibleCharacters,
│   │    ReadableDecodeCheck, ScannerText, SlashChoiceDecoder)
│   ├── McpToolSurfaceScannerAdapter.cs Collision, shadowing and drift scan
│   ├── InMemoryMcpDefinitionPinStore.cs Pinned tool definitions (drift)
│   ├── CompositeResponseSanitizer.cs   Runs the three response sanitizers
│   ├── CredentialRedactor.cs           Redacts credentials in tool output
│   ├── ResponseInjectionScrubber.cs    Scrubs injection text in tool output
│   ├── ExfiltrationUrlDetector.cs      Flags exfiltration URLs in tool output
│   ├── PolicyYamlGuard.cs              Rejects mis-cased policy YAML keys
│   └── NoOpAdapters.cs                All no-op implementations in one file
├── Classification/                     Purview data classification (6 files):
│                                        Graph sensitivity labels, Purview Data Map,
│                                        routing + cached providers, DTOs
├── Policies/
│   └── default-policy.yaml             The only shipped policy (copied to output)
├── DependencyInjection.cs              Conditional registration (real vs no-op);
│                                        RegisterAudit registers
│                                        Infrastructure.AI/Audit/JsonlGovernanceAuditWriter.cs,
│                                        not an adapter in this folder (#407)
└── Infrastructure.AI.Governance.csproj
```

## Key Types Reference

| Type | Purpose | Implements | Lifetime |
|------|---------|-----------|----------|
| `AgtPolicyEngineAdapter` | Policy evaluation with metrics | `IGovernancePolicyEngine` | Singleton |
| `AgtPromptInjectionAdapter` | Injection detection with metrics | `IPromptInjectionScanner` | Singleton |
| `JsonlGovernanceAuditWriter` (`Infrastructure.AI/Audit/`) | Durable, hash-chained audit logging — registered by both `AddGovernanceDependencies` and `AddGovernanceNoOpDependencies`, since audit does not follow `ArmsAgtKernel`. Also implements `IVerifiableAuditChain` (#407) | `IGovernanceAuditService` | Singleton |
| `McpSecurityScannerAdapter` | MCP tool vetting | `IMcpSecurityScanner` | Singleton |
| `NoOpPolicyEngine` | Passthrough (disabled) | `IGovernancePolicyEngine` | Singleton |
| `NoOpInjectionScanner` | Always clean (disabled) | `IPromptInjectionScanner` | Singleton |
| `NoOpMcpScanner` | Always safe (disabled) | `IMcpSecurityScanner` | Singleton |
| `McpToolSurfaceScannerAdapter` | Structural MCP tool-surface scan: name collisions, cross-server shadowing, definition drift (rug pull). Run by `ToolChainBuilder` when `EnableMcpSecurity` is `true` | `IMcpToolSurfaceScanner` | Singleton |
| `InMemoryMcpDefinitionPinStore` | Process-lifetime store of pinned MCP tool definitions, used for drift detection | `IMcpDefinitionPinStore` | Singleton |
| `CompositeResponseSanitizer` | Runs `CredentialRedactor`, `ResponseInjectionScrubber` and `ExfiltrationUrlDetector` (each an `IResponseSanitizer`) over tool output | `ICompositeResponseSanitizer` | Singleton |
| `NoOpMcpToolSurfaceScanner` | Always safe (disabled) | `IMcpToolSurfaceScanner` | Singleton |
| `NoOpResponseSanitizer` | Passthrough (every governance flag off) | `ICompositeResponseSanitizer` | Singleton |

## Configuration

```jsonc
{
  "AppConfig": {
    "AI": {
      "Governance": {
        "Enabled": true,                    // default false; declarative YAML policy layer; false = no-op policy engine
        "PolicyPaths": [                    // YAML policy files to load (only read when Enabled is true)
          "Policies/default-policy.yaml"   // every listed path must exist, or startup fails
        ],
        "EnableAudit": true,                // Enable hash-chained audit logging
        "AuditStoragePath": ".agent-sessions/governance",  // audit log folder (default)
        "EnableMetrics": true,              // Emit OTel governance metrics
        "EnablePromptInjectionDetection": true,  // default false; independent of Enabled (#386) — real scanner even if Enabled=false
        "EnableMcpSecurity": true,          // default false; independent of Enabled (#386) — real scanner even if Enabled=false
        "EnableResponseSanitization": true, // default true; the real sanitizer stays on while ANY governance flag is on, so false alone does not turn it off
        "EnforceToolInvocation": false,     // default false; per-call tool governance on ordinary turns
        "DataClassification": { "Mode": "Off" },  // Off (default) | Audit | Enforce
        "ConflictStrategy": "PriorityFirstMatch"  // default; or DenyOverrides | AllowOverrides | MostSpecificWins
      }
    }
  }
}
```

Every path in `PolicyPaths` must exist: a missing file stops startup with an error naming each missing path. Only `Policies/default-policy.yaml` ships.

Policy YAML files are configured as `<None Include="Policies/**/*.yaml" CopyToOutputDirectory="PreserveNewest" />` in the csproj, so they deploy alongside the binary.

## Common Tasks

### How to Add a New Governance Policy

1. Create a YAML file in the `Policies/` folder following AGT's policy schema.
2. Add the filename to `GovernanceConfig.PolicyPaths` in appsettings.
3. The policy is loaded at startup: `DependencyInjection.ReadAndValidatePolicyFiles` resolves and reads
   each configured path, then hands the content to `GovernanceKernel.LoadPolicyFromYaml`.
4. Or load dynamically at runtime: `_policyEngine.LoadPolicyFile(path)`.

**`default_action` must be snake_case, not camelCase.** AGT's YAML parser deserializes with a
snake_case naming convention and no override for this field (unlike `apiVersion`, which does have
one) — a policy written as `defaultAction: allow` is silently ignored rather than rejected, and the
engine falls back to denying every tool that doesn't match an explicit rule (#384). `PolicyYamlGuard`
now checks for this on **both** load paths — the startup path (step 3, from `PolicyPaths`) and the
dynamic path (step 4, `LoadPolicyFile`) — so either one now fails loudly instead of silently on load.
The harness still doesn't own the deserializer, so getting the key right in the source YAML is on you.
This is caught on both harness-owned load paths, not guaranteed everywhere: code that resolves the AGT
`PolicyEngine` from the container directly and calls its own `LoadYamlFile`/`LoadYaml` bypasses
`PolicyYamlGuard` entirely — go through `IGovernancePolicyEngine`/`AddGovernanceDependencies`, not the
raw engine type.

### How to Debug Policy Evaluation

1. Check `GovernanceMetrics.Decisions` counter with the `governance.action` tag to see allow/deny distribution.
2. The `GovernanceDecision` includes `MatchedRule`, `PolicyName` and `Reason` -- log these at the call site.
3. `GovernanceMetrics.EvaluationDuration` histogram reveals if policy evaluation is a latency bottleneck.
4. For injection false positives, check `InjectionScanResult.MatchedPatterns` and `Confidence` to tune thresholds.

### How to Disable Governance for Development

`Enabled`, `EnablePromptInjectionDetection`, `EnableMcpSecurity`, `EnableResponseSanitization`, and
`DataClassification.Mode` are five independent switches (#386) — the composition root calls
`AddGovernanceDependencies()` whenever `GovernanceConfig.ArmsAgtKernel` is `true` (any one of the
five is on), and `AddGovernanceNoOpDependencies()` only when all five are off.
**`EnableResponseSanitization` defaults `true`**, so clearing `Enabled`,
`EnablePromptInjectionDetection`, and `EnableMcpSecurity` alone does *not* disable everything — it
must also be set `false` explicitly in appsettings.Development.json, alongside
`DataClassification.Mode` already defaulting `Off`. To disable only the declarative policy layer
while keeping other feature areas live, set `Enabled = false` and leave the flag(s) you still want
`true` — `PolicyPaths` is not read and `IGovernancePolicyEngine` resolves the no-op engine, but the
other feature areas keep running on the real AGT-backed adapters. `IGovernanceAuditService` is
unaffected by all five switches — it resolves the real adapter on both branches (see
`RegisterAudit` in `DependencyInjection.cs`) and is gated only by `EnableAudit` at each call site.

## Dependencies

**Project References:**
- `Application.AI.Common` -- `IGovernancePolicyEngine`, `IPromptInjectionScanner`, `IGovernanceAuditService`, `IMcpSecurityScanner` interfaces; `GovernanceMetrics` OTel instruments
- `Infrastructure.AI` -- `JsonlGovernanceAuditWriter` (`Infrastructure.AI/Audit/`), the audit implementation

**NuGet Packages:**
- `Microsoft.AgentGovernance` (v3.0.2) -- The Agent Governance Toolkit runtime providing `GovernanceKernel`, `PolicyEngine`, `PromptInjectionDetector`, `AuditLogger`
- `YamlDotNet` -- used by `PolicyYamlGuard` to check policy YAML before AGT loads it

**Note:** Extension packages for Microsoft.Agents and MCP (`Microsoft.AgentGovernance.Extensions.Microsoft.Agents` / `.ModelContextProtocol`) do not yet exist on NuGet. The adapter wiring for those surfaces is hand-rolled until packages publish.

## Testing

- **Test project:** `Infrastructure.AI.Governance.Tests` (declared via `InternalsVisibleTo`)
- **Run:** `dotnet test --filter "FullyQualifiedName~Infrastructure.AI.Governance.Tests"`
- **Mock guidance:** Use `NoOp` implementations for tests that don't need governance. For integration tests, create a `GovernanceKernel` with test policy YAML files. The `McpSecurityScannerAdapter` is stateless and can be tested directly with crafted tool descriptions containing known attack patterns.
