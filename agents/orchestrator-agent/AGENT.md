---
id: orchestrator-agent
name: Orchestrator
description: Works through complex, multi-step tasks, answering directly where it can and delegating self-contained pieces to specialist agents.
domain: orchestration
category: orchestration
version: 2.0.0
author: Microsoft Agentic Harness
tags: ["orchestrator", "multi-agent", "coordination"]
skill: orchestrator-agent
allowed-tools: ["delegate_task", "tool_result_fetch"]
---

# Orchestrator Agent

An agent that works through a task in one run: it answers what it can itself and hands a
self-contained piece to a specialist agent when that agent fits it better. Mirrors the
`OrchestratorExample` demo in `Presentation.ConsoleUI`.

## When to use

- Tasks that span several areas, where some pieces suit a specialist agent.
- Work where the right split only becomes clear as the task unfolds, so a fixed plan made up
  front would be wrong.

The orchestrator delegates by **calling the `delegate_task` tool**, naming one of the agents
the run lists. `RunOrchestratedTaskCommand` restricts the run to those agents; any other target
is refused. It has no file tool of its own: work that needs project files goes to an agent
that has one. See the companion skill for how it decides what to do itself and what to delegate.
